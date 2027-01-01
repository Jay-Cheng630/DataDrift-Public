namespace DataDrift.Core;

public sealed class Scanner(IFileSystemProbe probe, string? stateRoot = null)
{
    public const int MaxFiles = 100_000, MaxDirectories = 100_000, MaxIssues = 200;
    public Task<ScanSnapshot> ScanAsync(MigrationRecord record, IProgress<ScanProgress>? progress, CancellationToken cancellation) => Task.Run(() =>
    {
        var started = DateTimeOffset.UtcNow;
        var first = probe.Inspect(record.OriginalPath);
        var second = probe.Inspect(record.TargetPath);
        if (Analysis.SameObject(first, second) && first.Kind is EndpointKind.Directory or EndpointKind.Junction or EndpointKind.SymbolicLink
            && second.Kind is EndpointKind.Directory or EndpointKind.Junction or EndpointKind.SymbolicLink)
        {
            try
            {
                using var targetGuard = probe.GuardDirectory(record.TargetPath, second.Identity!, true);
                var shared = ScanDirectory(record.OriginalPath, progress, cancellation);
                var end = probe.Inspect(record.TargetPath);
                bool stable = targetGuard.IsCurrent() && end.Identity == second.Identity
                    && end.LinkIdentity == second.LinkIdentity && end.LinkTarget == second.LinkTarget && end.Kind == second.Kind;
                var targetShared = stable ? new DirectorySnapshot(end, shared.Files, shared.Coverage, true)
                    : new(end, [], new(ScanState.Incomplete, 0, 0, 0, ["共享观察期间目标路径身份改变。"], false));
                return new ScanSnapshot(1, Guid.NewGuid(), record.Id, started, DateTimeOffset.UtcNow, shared, targetShared);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                // A failed alias guard is not evidence that both paths still match.
                // Fall back to separate, fully checked observations.
            }
        }
        var original = ScanDirectory(record.OriginalPath, progress, cancellation);
        // A cancelled attempt still produces a durable history entry.
        var target = ScanDirectory(record.TargetPath, progress, cancellation);
        return new ScanSnapshot(1, Guid.NewGuid(), record.Id, started, DateTimeOffset.UtcNow, original, target);
    });

    private DirectorySnapshot ScanDirectory(string root, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        var endpoint = probe.Inspect(root);
        var files = new List<FileEntry>();
        var issues = new List<string>();
        long logical = 0, unique = 0, pathCharacters = 0;
        int visitedCount = 0, queuedDirectories = 1;
        var state = ScanState.Complete;
        bool stable = true;
        void Issue(string text)
        {
            state = ScanState.Incomplete;
            if (issues.Count < MaxIssues)
                issues.Add(text);
        }
        if (stateRoot is not null)
        {
            string? statePath = probe.Inspect(stateRoot).ResolvedPath;
            if (statePath is null || endpoint.ResolvedPath is { } resolved &&
                (StateStore.ContainsPath(statePath, resolved) || StateStore.ContainsPath(resolved, statePath)))
                return new(endpoint, [], new(ScanState.Failed, 0, 0, 0, ["实际监测位置与状态目录重叠，或无法核实状态目录。"], false));
        }
        if (endpoint.Identity is null || endpoint.Kind is not (EndpointKind.Directory or EndpointKind.Junction or EndpointKind.SymbolicLink))
        {
            Issue(endpoint.Error ?? "端点无法安全遍历；卷挂载点及未知重解析点不扫描。");
            return new(endpoint, [], new(ct.IsCancellationRequested ? ScanState.Cancelled : state, 0, 0, 0, issues.ToArray()));
        }
        var directories = new Stack<(string Path, int Depth, FileSystemIdentity Expected)>();
        directories.Push((root, 0, endpoint.Identity));
        var seenDirectories = new HashSet<FileSystemIdentity>();
        var seenFiles = new HashSet<FileSystemIdentity>();
        var relativePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            ct.ThrowIfCancellationRequested();
            if ((File.GetAttributes(root) & (FileAttributes)(0x1000 | 0x40000 | 0x400000)) != 0)
                throw new IOException("根目录为离线或召回占位项，未自动读取。");
            using var rootGuard = probe.GuardDirectory(root, endpoint.Identity, true);
            while (directories.TryPop(out var current))
            {
                ct.ThrowIfCancellationRequested();
                if (++visitedCount > MaxDirectories)
                {
                    Issue("目录数超过安全上限。");
                    break;
                }
                if (current.Depth > 128)
                {
                    Issue("跳过超过 128 层的目录。");
                    continue;
                }
                if (!rootGuard.IsCurrent())
                {
                    stable = false;
                    throw new IOException("扫描期间根路径身份改变，丢弃该端点文件结论。");
                }
                var identity = current.Depth == 0 ? endpoint.Identity : probe.Identity(current.Path, false);
                if (identity != current.Expected)
                {
                    stable = false;
                    Issue($"排队后目录身份变化：{current.Path}");
                    continue;
                }
                if (!seenDirectories.Add(identity))
                {
                    Issue($"重复目录对象：{current.Path}");
                    continue;
                }
                if (current.Depth > 0 && (File.GetAttributes(current.Path) & FileAttributes.ReparsePoint) != 0)
                {
                    Issue($"目录已变为重解析点：{current.Path}");
                    continue;
                }
                try
                {
                    using var childGuard = current.Depth == 0 ? null : probe.GuardDirectory(current.Path, current.Expected, false);
                    var guard = childGuard ?? rootGuard;
                    bool Current() => rootGuard.IsCurrent() && (childGuard is null || childGuard.IsCurrent());
                    foreach (string entry in Directory.EnumerateFileSystemEntries(current.Path))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!Current())
                        {
                            stable = false;
                            throw new IOException("枚举期间目录路径不稳定。");
                        }
                        try
                        {
                            var attrs = File.GetAttributes(entry);
                            const FileAttributes noRecall = (FileAttributes)(0x1000 | 0x40000 | 0x400000);
                            if ((attrs & (FileAttributes.ReparsePoint | noRecall)) != 0)
                            {
                                Issue($"跳过重解析点或占位文件：{entry}");
                                continue;
                            }
                            pathCharacters += entry.Length;
                            if (pathCharacters > 16_000_000)
                            {
                                Issue("达到路径字符预算，结果截断。");
                                directories.Clear();
                                break;
                            }
                            if ((attrs & FileAttributes.Directory) != 0)
                            {
                                if (++queuedDirectories > MaxDirectories)
                                {
                                    Issue("达到待扫描目录总数上限。");
                                    continue;
                                }
                                var directoryId = probe.Identity(entry, false);
                                if (directoryId is null)
                                {
                                    Issue($"目录身份未知：{entry}");
                                    continue;
                                }
                                directories.Push((entry, current.Depth + 1, directoryId));
                                continue;
                            }
                            if (files.Count >= MaxFiles)
                            {
                                Issue($"达到 {MaxFiles} 文件上限；结果截断。");
                                directories.Clear();
                                break;
                            }
                            var file = probe.ReadFile(entry, Path.GetRelativePath(root, entry));
                            if (!Current())
                            {
                                stable = false;
                                throw new IOException("读取文件期间父目录身份变化。");
                            }
                            if (!relativePaths.Add(file.RelativePath))
                            {
                                stable = false;
                                Issue("存在仅大小写不同的相对路径；当前比较规则无法安全区分，停止该端点。");
                                break;
                            }
                            files.Add(file);
                            logical = checked(logical + file.Length);
                            if (file.Identity is not null && seenFiles.Add(file.Identity))
                                unique = checked(unique + file.Length);
                            if (clock.ElapsedMilliseconds >= 150)
                            {
                                progress?.Report(new("枚举元数据", files.Count, entry));
                                clock.Restart();
                            }
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { Issue($"{entry}: {ex.Message}"); }
                    }
                    if (!guard.IsCurrent())
                    {
                        stable = false;
                        Issue($"目录枚举后身份变化：{current.Path}");
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { Issue($"{current.Path}: {ex.Message}"); }
                if (!stable)
                    break;
            }
            var end = probe.Inspect(root);
            if (!rootGuard.IsCurrent() || end.Identity != endpoint.Identity || end.LinkIdentity != endpoint.LinkIdentity || end.LinkTarget != endpoint.LinkTarget || end.Kind != endpoint.Kind)
            {
                stable = false;
                Issue("扫描期间根目录或链接关系发生变化。");
            }
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (probe.ReadFile(Path.Combine(root, file.RelativePath), file.RelativePath) != file)
                    {
                        stable = false;
                        Issue($"扫描复核发现文件变化：{file.RelativePath}");
                        break;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                {
                    stable = false;
                    Issue($"文件复核失败：{file.RelativePath}: {ex.Message}");
                    break;
                }
            }
            if (!rootGuard.IsCurrent())
            {
                stable = false;
                Issue("扫描复核后根身份不稳定。");
            }
        }
        catch (OperationCanceledException) { state = ScanState.Cancelled; issues.Add("用户取消；仅保留已观察范围。"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException or System.ComponentModel.Win32Exception) { state = ScanState.Failed; issues.Add(ex.Message); }
        if (!stable)
        {
            files.Clear();
            logical = 0;
            unique = 0;
            if (state == ScanState.Complete)
                state = ScanState.Incomplete;
        }
        progress?.Report(new("端点完成", files.Count, root));
        return new(endpoint, files.ToArray(), new(state, files.Count, logical, unique, issues.ToArray(), stable));
    }
}
