namespace DataDrift.Core;

public static class Analysis
{
    public static bool Unchanged(ScanSnapshot previous, ScanSnapshot current)
    {
        static bool Same(DirectorySnapshot a, DirectorySnapshot b) => a.Endpoint == b.Endpoint &&
            a.Files.AsSpan().SequenceEqual(b.Files);
        return previous.RecordId == current.RecordId && Reliable(previous) && Reliable(current) &&
            Same(previous.Original, current.Original) && Same(previous.Target, current.Target);
    }

    public static Assessment WithFirstObserved(Assessment current, IEnumerable<HistoryEntry> history)
    {
        var previous = history.SelectMany(x => x.Assessment.Findings).ToArray();
        return new(current.Findings.Select(f => f with
        {
            FirstObservedAt = previous
                .Where(p => p.Kind == f.Kind && string.Equals(p.Path, f.Path, StringComparison.OrdinalIgnoreCase))
                .Select(p => p.FirstObservedAt ?? p.ObservedAt)
                .Append(f.ObservedAt).Min()
        }).ToArray());
    }
    public static bool SameObject(DirectoryEndpoint a, DirectoryEndpoint b) => a.Identity is not null && a.Identity == b.Identity;
    public static bool Reliable(ScanSnapshot s) =>
        Complete(s.Original) && Complete(s.Target) && s.Original.Endpoint.Identity != null && s.Target.Endpoint.Identity != null;

    public static (int Added, int Removed, int Changed, long Bytes)? Changes(DirectorySnapshot before, DirectorySnapshot after)
    {
        if (!Complete(before) || !Complete(after) || !SameObject(before.Endpoint, after.Endpoint)
            || !string.Equals(before.Endpoint.Path, after.Endpoint.Path, StringComparison.OrdinalIgnoreCase))
            return null;
        var files = new Dictionary<string, FileEntry>(before.Files.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var file in before.Files)
            if (file.Identity is null || !files.TryAdd(file.RelativePath, file))
                return null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int added = 0, changed = 0;
        foreach (var file in after.Files)
        {
            if (file.Identity is null || !seen.Add(file.RelativePath))
                return null;
            if (!files.Remove(file.RelativePath, out var old))
                added++;
            else if (old.Identity!.QuerySource != file.Identity.QuerySource)
                return null;
            else if (old != file)
                changed++;
        }
        return (added, files.Count, changed, after.Coverage.LogicalBytes - before.Coverage.LogicalBytes);
    }

    public static FileDifference[] Compare(ScanSnapshot s, ContentCheck[]? contentChecks = null)
    {
        bool complete = Reliable(s);
        if (complete && SameObject(s.Original.Endpoint, s.Target.Endpoint))
            return [];
        var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, FileEntry> Index(FileEntry[] files)
        {
            var result = new Dictionary<string, FileEntry>(files.Length, StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
                if (!result.TryAdd(file.RelativePath, file))
                    ambiguous.Add(file.RelativePath);
            return result;
        }
        var a = Index(s.Original.Files);
        var b = Index(s.Target.Files);
        var checks = (contentChecks ?? []).GroupBy(x => x.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        return a.Keys.Concat(b.Keys.Where(p => !a.ContainsKey(p))).Order(StringComparer.OrdinalIgnoreCase).Select(p =>
        {
            a.TryGetValue(p, out var left);
            b.TryGetValue(p, out var right);
            var kind = left is null ? DifferenceKind.TargetOnly : right is null ? DifferenceKind.OriginalOnly :
                left.Length == right.Length && left.LastWriteUtc == right.LastWriteUtc ? DifferenceKind.MetadataEqual : DifferenceKind.MetadataDifferent;
            if ((left is null && s.Original.Coverage.State != ScanState.Complete) || (right is null && s.Target.Coverage.State != ScanState.Complete))
                kind = DifferenceKind.Unverifiable;
            if (checks.TryGetValue(p, out var check))
                kind = left?.Identity != null && right?.Identity != null && check.SnapshotId == s.Id && check.Original == left && check.Target == right
                    ? check.Result : DifferenceKind.Unverifiable;
            if (!complete || ambiguous.Contains(p))
                kind = DifferenceKind.Unverifiable;
            return new FileDifference(p, kind, left, right);
        }).ToArray();
    }

    public static Assessment Assess(ScanSnapshot s, BaselineSnapshot? baseline, ScanSnapshot? previous = null)
    {
        var findings = new List<DriftFinding>();
        var a = s.Original.Endpoint;
        var b = s.Target.Endpoint;
        var old = baseline?.Snapshot;
        if (old is not null && (!Reliable(old) || old.RecordId != s.RecordId))
            old = null;
        var limits = s.Original.Coverage.Limitations.Concat(s.Target.Coverage.Limitations).ToArray();
        void Add(FindingKind kind, string basis) => findings.Add(new(kind, s.Finished, a.Path,
            new(old is null ? "无历史基线" : $"{old.Finished:O}: {UserText.Kind(old.Original.Endpoint.Kind)}; 身份 {old.Original.Endpoint.Identity}",
                $"{UserText.Kind(a.Kind)}; 原身份 {a.Identity}; 目标身份 {b.Identity}", basis), limits,
            "人工核实目录来源及应用当前使用位置；观察时间不是实际发生时间，未归因到写入进程。"));
        if (old is null)
            Add(FindingKind.NoBaseline, "尚无完整稳定的有效基线，不能推断历史变化。");
        if (a.Kind is EndpointKind.Junction or EndpointKind.SymbolicLink && a.Identity is not null && b.Identity is not null && !SameObject(a, b))
            Add(FindingKind.LinkTargetChanged, "当前链接最终对象不符合登记的预期目标；没有历史证据时不推断何时或为何变化。");
        if (b.Kind == EndpointKind.Missing)
            Add(FindingKind.TargetMissing, "预期目标不存在。");
        if (a.Kind == EndpointKind.AccessDenied || b.Kind == EndpointKind.AccessDenied)
            Add(FindingKind.AccessDenied, "无法读取端点。");
        if (a.Kind is EndpointKind.Junction or EndpointKind.SymbolicLink && a.Identity is null)
            Add(FindingKind.BrokenLink, "读取了链接本身，但无法核实跟随后的身份；可能失效、循环或权限限制。");
        bool currentComplete = Reliable(s);
        if (old is not null && currentComplete)
        {
            if (old.Original.Endpoint.Kind is EndpointKind.Junction or EndpointKind.SymbolicLink && a.Kind == EndpointKind.Directory)
                Add(FindingKind.OriginalRecreated, "基线链接已被普通目录替代。");
            if (!findings.Any(f => f.Kind == FindingKind.LinkTargetChanged) && old.Original.Endpoint.LinkTarget is not null && a.LinkTarget is not null && !string.Equals(old.Original.Endpoint.LinkTarget, a.LinkTarget, StringComparison.OrdinalIgnoreCase))
                Add(FindingKind.LinkTargetChanged, "链接中记录的目标发生变化。");
            if (SameObject(old.Original.Endpoint, old.Target.Endpoint) && a.Identity is not null && b.Identity is not null && !SameObject(a, b) && s.Original.Files.Length > 0)
                Add(FindingKind.SuspectedBackflow, "基线原目标同一对象，当前原位置存在独立文件；无法证明原因或写入者。");
        }
        if (previous is not null && previous.RecordId == s.RecordId && currentComplete && Reliable(previous) && a.Identity is not null && b.Identity is not null && !SameObject(a, b) &&
            previous.Original.Endpoint.Identity == a.Identity &&
            s.Original.Coverage.LogicalBytes > previous.Original.Coverage.LogicalBytes)
            Add(FindingKind.IndependentGrowth, "同一独立原目录在两次完整扫描间逻辑字节数增加。");
        if (s.Original.Coverage.State != ScanState.Complete || s.Target.Coverage.State != ScanState.Complete)
            Add(FindingKind.Incomplete, "本次扫描存在缺失、跳过、异常或取消。");
        if (a.Identity is null || b.Identity is null)
            Add(FindingKind.Unknown, "无法确认目录对象身份。");
        if (!s.Original.Coverage.Stable || !s.Target.Coverage.Stable)
            Add(FindingKind.Unknown, "扫描期间身份不稳定，禁止形成确定的迁移变化结论。");
        if (findings.Count == 0)
            Add(SameObject(a, b) ? FindingKind.Normal : FindingKind.Unknown, SameObject(a, b) ? "已检查范围内原目录与预期目标为同一对象。" : "当前为独立对象；元数据差异不能证明历史回流或内容差异。");
        return new(findings.ToArray());
    }
    public static bool Complete(DirectorySnapshot directory) => directory.Coverage.Stable && directory.Coverage.State == ScanState.Complete;
}
