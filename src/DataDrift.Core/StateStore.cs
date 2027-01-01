using System.Text.Json;
using System.Text.Json.Serialization;

namespace DataDrift.Core;

public sealed class StateStore
{
    public const long MaxStateBytes = 64L * 1024 * 1024;
    public static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    private static readonly JsonSerializerOptions Compact = new(JsonOptions) { WriteIndented = false };
    public string Root
    {
        get;
    }
    public FileStream AcquireSession() => new(StatePath("session.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    public StateStore(string root)
    {
        Root = PathPolicy.LocalDirectory(root);
        for (var dir = new DirectoryInfo(Root); dir is not null; dir = dir.Parent)
            if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("状态目录不能经过重解析点。");
        Directory.CreateDirectory(Root);
    }
    private string StatePath(string name)
    {
        for (var dir = new DirectoryInfo(Root); dir is not null; dir = dir.Parent)
            if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("状态路径缺失或已变为重解析点。");
        if (Path.GetFileName(name) != name)
            throw new ArgumentException("非法状态文件名。");
        string path = Path.Combine(Root, name);
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("状态文件不能是重解析点。");
        return path;
    }
    private T? Read<T>(string name)
    {
        string path = StatePath(name);
        if (!File.Exists(path))
            return default;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaxStateBytes)
            throw new InvalidDataException("状态文件超过 64 MiB 读取预算。");
        return JsonSerializer.Deserialize<T>(stream, JsonOptions) ?? throw new InvalidDataException("状态文件为空。");
    }
    private void Write<T>(string name, T value)
    {
        string path = StatePath(name), temp = StatePath($"{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using var bounded = new BoundedWriter(stream);
                JsonSerializer.Serialize(bounded, value, Compact);
                stream.Flush(true);
            }
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    private sealed class BoundedWriter(Stream inner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.Position; set => throw new NotSupportedException();
        }
        public override void Flush() => inner.Flush();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (inner.Position + buffer.Length > MaxStateBytes)
                throw new InvalidDataException("状态写入超过 64 MiB 上限，原文件保持不变。");
            inner.Write(buffer);
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
    public MigrationRecord[] LoadRecords()
    {
        var records = Read<MigrationRecord[]>("records.json") ?? [];
        foreach (var r in records)
        {
            if (r is null || r.Id == Guid.Empty || string.IsNullOrWhiteSpace(r.Name))
                throw new InvalidDataException("登记结构或名称无效；原文件保留。");
            ValidateMonitoredPath(r.OriginalPath);
            ValidateMonitoredPath(r.TargetPath);
        }
        if (records.Select(r => r.Id).Distinct().Count() != records.Length)
            throw new InvalidDataException("记录 ID 重复。");
        return records;
    }
    public void SaveRecords(IEnumerable<MigrationRecord> records)
    {
        var items = records.ToArray();
        foreach (var r in items)
        {
            if (r is null || r.Id == Guid.Empty || string.IsNullOrWhiteSpace(r.Name))
                throw new InvalidDataException("登记结构或名称无效。");
            ValidateMonitoredPath(r.OriginalPath);
            ValidateMonitoredPath(r.TargetPath);
        }
        if (items.Select(r => r.Id).Distinct().Count() != items.Length)
            throw new InvalidDataException("记录 ID 重复。");
        Write("records.json", items);
    }
    public BaselineSnapshot? LoadBaseline(Guid id)
    {
        var baseline = Read<BaselineSnapshot>($"baseline-{id:N}.json");
        if (baseline is not null)
            Validate(baseline.Snapshot, id);
        return baseline;
    }
    public void SaveBaseline(ScanSnapshot snapshot)
    {
        Validate(snapshot, snapshot.RecordId);
        if (!Analysis.Reliable(snapshot))
            throw new InvalidOperationException("仅完整且身份稳定的快照可以建立或替换基线。");
        Write($"baseline-{snapshot.RecordId:N}.json", new BaselineSnapshot(snapshot, DateTimeOffset.UtcNow));
    }
    public void SaveHistory(HistoryEntry entry)
    {
        ValidateHistory(entry, entry.Record.Id);
        Write($"scan-{entry.Record.Id:N}-{entry.Snapshot.Id:N}.json", entry);
    }
    public HistoryEntry[] LoadHistory(Guid id, int limit = 20) => LoadHistoryPage(id, null, limit).Entries;

    public HistoryPage LoadHistoryPage(Guid id, HistoryCursor? before = null, int limit = 20)
    {
        if (limit is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(limit));
        var entries = new List<HistoryEntry>();
        long budget = 0;
        var buffer = new byte[65536];
        var headers = new DirectoryInfo(Root).EnumerateFiles($"scan-{id:N}-*.json")
            .Select(file => (File: file, Cursor: ReadHistoryCursor(file.Name, id, buffer)))
            .Where(h => before is null || h.Cursor.Started < before.Started || h.Cursor.Started == before.Started && h.Cursor.ScanId.CompareTo(before.ScanId) < 0)
            .OrderByDescending(h => h.Cursor.Started).ThenByDescending(h => h.Cursor.ScanId).Take(limit + 1).ToArray();
        foreach (var header in headers.Take(limit))
        {
            var file = header.File;
            budget += file.Length;
            if (budget > MaxStateBytes)
            {
                if (entries.Count == 0)
                    throw new InvalidDataException("最新历史超过 64 MiB 加载预算。");
                break;
            }
            var entry = Read<HistoryEntry>(file.Name) ?? throw new InvalidDataException("空扫描记录。");
            ValidateHistory(entry, id);
            if (entry.Snapshot.Id != header.Cursor.ScanId || entry.Snapshot.Started != header.Cursor.Started)
                throw new InvalidDataException("读取期间历史头部变化；请重新加载。");
            entries.Add(entry);
        }
        var last = entries.LastOrDefault()?.Snapshot;
        return new(entries.ToArray(), headers.Length > entries.Count && last is not null ? new(last.Started, last.Id) : null);
    }
    private HistoryCursor ReadHistoryCursor(string name, Guid id, byte[] buffer)
    {
        using var stream = new FileStream(StatePath(name), FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaxStateBytes)
            throw new InvalidDataException("历史超过单文件读取预算。");
        int count = stream.ReadAtLeast(buffer, (int)Math.Min(stream.Length, buffer.Length), false);
        var reader = new Utf8JsonReader(buffer.AsSpan(0, count), count == stream.Length, default);
        bool snapshot = false;
        Guid scanId = Guid.Empty, recordId = Guid.Empty;
        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
                continue;
            if (reader.CurrentDepth == 1 && reader.ValueTextEquals("Snapshot"))
            {
                snapshot = true;
                continue;
            }
            if (!snapshot || reader.CurrentDepth != 2)
                continue;
            string property = reader.GetString()!;
            if (!reader.Read())
                break;
            if (property == "Id")
                scanId = reader.GetGuid();
            if (property == "RecordId")
                recordId = reader.GetGuid();
            if (property == "Started")
            {
                if (scanId == Guid.Empty || recordId != id || !name.Equals($"scan-{id:N}-{scanId:N}.json", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("历史文件名或头部身份不符。");
                return new(reader.GetDateTimeOffset(), scanId);
            }
        }
        throw new InvalidDataException("历史头部损坏或超过 64 KiB 预算；保留文件，不静默跳过。");
    }
    private static void ValidateHistory(HistoryEntry entry, Guid id)
    {
        if (entry.Record is null || entry.Record.Id != id || entry.Assessment?.Findings is null || entry.Assessment.Findings.Any(f => f is null))
            throw new InvalidDataException("历史登记或发现结构无效。");
        Validate(entry.Snapshot, id);
        if (!entry.Record.OriginalPath.Equals(entry.Snapshot.Original.Endpoint.Path, StringComparison.OrdinalIgnoreCase)
            || !entry.Record.TargetPath.Equals(entry.Snapshot.Target.Endpoint.Path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("历史登记路径与观察不符。");
        var checks = entry.ContentChecks ?? [];
        if (checks.Any(c => c is null || c.SnapshotId is { } scanId && scanId != entry.Snapshot.Id)
            || checks.Select(c => c.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != checks.Length)
            throw new InvalidDataException("内容校验记录重复或关联到其他扫描。");
    }
    private static void Validate(ScanSnapshot s, Guid id)
    {
        if (s is null || s.SchemaVersion != 1 || s.RecordId != id)
            throw new InvalidDataException("不支持的快照版本或记录身份不符；保留原文件，不自动转换。");
        foreach (var directory in new[] { s.Original, s.Target })
        {
            if (directory is null || directory.Files is null || directory.Coverage is null || directory.Endpoint is null)
                throw new InvalidDataException("快照结构不完整。");
            if (directory.Files.Length > Scanner.MaxFiles || directory.Files.Any(f => f is null) || directory.Files.Select(f => f.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != directory.Files.Length)
                throw new InvalidDataException("文件数量超限、条目为空或相对路径重复。");
            foreach (var f in directory.Files)
                if (f is null || f.Length < 0 || string.IsNullOrWhiteSpace(f.RelativePath) || f.RelativePath.Contains(':') || Path.IsPathRooted(f.RelativePath) || f.RelativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(x => x == ".."))
                    throw new InvalidDataException("快照含非法文件路径或大小。");
        }
    }
    public void ValidateMonitoredPath(string path)
    {
        path = PathPolicy.LocalDirectory(path);
        if (ContainsPath(path, Root) || ContainsPath(Root, path))
            throw new ArgumentException("监测目录不能包含状态目录，也不能位于状态目录内。");
    }
    public static bool ContainsPath(string root, string path) => path.Equals(root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
