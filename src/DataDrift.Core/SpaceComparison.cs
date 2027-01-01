namespace DataDrift.Core;

public sealed record SpaceChange(string RelativePath, string Kind, long Before, long After, DateTime? ModifiedUtc)
{
    public long Delta => After - Before;
}

public sealed record SpaceComparison(Guid From, Guid To, string Root, string Summary, SpaceChange[] Changes)
{
    public static SpaceComparison Between(ScanSnapshot first, ScanSnapshot last, bool target)
    {
        var a = target ? first.Target : first.Original;
        var b = target ? last.Target : last.Original;
        if (first.RecordId != last.RecordId || first.Id == last.Id || first.Finished > last.Started ||
            !Analysis.Reliable(first) || !Analysis.Reliable(last) || Analysis.Changes(a, b) is not { } counts)
            throw new InvalidOperationException("两次扫描需完整、时间不重叠，且所选目录的路径和身份相同。");

        // Size belongs to the object. Prefer a surviving name when several hard links refer to it.
        var old = a.Files.ToDictionary(f => f.RelativePath, StringComparer.OrdinalIgnoreCase);
        var current = b.Files.ToDictionary(f => f.RelativePath, StringComparer.OrdinalIgnoreCase);
        var previousIds = new HashSet<FileSystemIdentity>();
        var currentIds = new HashSet<FileSystemIdentity>();
        var changes = new List<SpaceChange>();
        var folders = new Dictionary<string, (long Before, long After)>(StringComparer.OrdinalIgnoreCase);

        void Visit(FileEntry? left, FileEntry? right)
        {
            string path = (right ?? left!).RelativePath;
            long before = left != null && previousIds.Add(left.Identity!) ? left.Length : 0;
            long after = right != null && currentIds.Add(right.Identity!) ? right.Length : 0;
            var parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parent))
            {
                var pair = folders.GetValueOrDefault(parent);
                folders[parent] = (checked(pair.Before + before), checked(pair.After + after));
            }
            if (left == right) return;
            string kind = left == null ? "新增" : right == null ? "减少" :
                left.Identity != right.Identity ? "身份变化" : "元数据变化";
            changes.Add(new(path, kind, before, after, (right ?? left!).LastWriteUtc));
        }

        foreach (var f in b.Files)
            if (old.TryGetValue(f.RelativePath, out var same) && same.Identity == f.Identity)
                Visit(same, f);
        foreach (var f in b.Files)
        {
            var prev = old.GetValueOrDefault(f.RelativePath);
            if (prev?.Identity != f.Identity) Visit(prev, f);
        }
        foreach (var f in a.Files)
            if (!current.ContainsKey(f.RelativePath)) Visit(f, null);
        foreach (var (path, pair) in folders)
            if (pair.After != pair.Before) changes.Add(new(path, "子目录", pair.Before, pair.After, null));

        long delta = b.Coverage.UniqueLogicalBytes - a.Coverage.UniqueLogicalBytes;
        string summary = $"{first.Finished.ToLocalTime():G} → {last.Finished.ToLocalTime():G}    " +
            $"新增 {counts.Added:N0}    减少 {counts.Removed:N0}    变化 {counts.Changed:N0}    去重变化 {delta:+#,0;-#,0;0} B";
        return new(first.Id, last.Id, b.Endpoint.Path, summary, changes.ToArray());
    }
}
