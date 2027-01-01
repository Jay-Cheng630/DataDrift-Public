namespace DataDrift.Core;

public enum EndpointKind
{
    Directory,
    Junction,
    SymbolicLink,
    VolumeMount,
    UnsupportedReparse,
    Missing,
    AccessDenied,
    Unknown
}
public enum ScanState
{
    Complete,
    Incomplete,
    Cancelled,
    Failed
}
public enum FindingKind
{
    NoBaseline,
    Normal,
    LinkTargetChanged,
    BrokenLink,
    OriginalRecreated,
    SuspectedBackflow,
    IndependentGrowth,
    ContentFork,
    TargetMissing,
    Incomplete,
    AccessDenied,
    Unknown
}
public enum DifferenceKind
{
    OriginalOnly,
    TargetOnly,
    MetadataEqual,
    MetadataDifferent,
    HashEqual,
    HashDifferent,
    Unverifiable
}
public enum MigrationMethod
{
    Junction,
    SymbolicLink,
    Manual
}
public sealed record FileSystemIdentity(
    uint VolumeSerial,
    ulong FileId,
    string? Id128 = null,
    ulong? Volume128 = null)
{
    public string QuerySource => Id128 is null ? "ByHandleFileInformation64" : "FileIdInfo128";
}
public sealed record DirectoryEndpoint(
    string Path,
    EndpointKind Kind,
    string? LinkTarget = null,
    FileSystemIdentity? Identity = null,
    string? Error = null,
    FileSystemIdentity? LinkIdentity = null,
    int? ErrorCode = null,
    string? ResolvedPath = null);
public sealed record MigrationRecord(
    Guid Id,
    string Name,
    string OriginalPath,
    string TargetPath,
    MigrationMethod Method = MigrationMethod.Junction,
    bool Paused = false,
    string[]? BackupPaths = null,
    bool AutoMonitor = false);
public sealed record FileEntry(
    string RelativePath,
    long Length,
    DateTime LastWriteUtc,
    FileAttributes Attributes,
    FileSystemIdentity? Identity);
public sealed record ScanCoverage(
    ScanState State,
    long Files,
    long LogicalBytes,
    long UniqueLogicalBytes,
    string[] Limitations,
    bool Stable = true);
public sealed record DirectorySnapshot(
    DirectoryEndpoint Endpoint,
    FileEntry[] Files,
    ScanCoverage Coverage,
    bool SharedWithOriginal = false);
public sealed record ScanSnapshot(
    int SchemaVersion,
    Guid Id,
    Guid RecordId,
    DateTimeOffset Started,
    DateTimeOffset Finished,
    DirectorySnapshot Original,
    DirectorySnapshot Target);
public sealed record BaselineSnapshot(ScanSnapshot Snapshot, DateTimeOffset ConfirmedAt);
public sealed record Evidence(string Baseline, string Current, string Basis);
public sealed record DriftFinding(
    FindingKind Kind,
    DateTimeOffset ObservedAt,
    string Path,
    Evidence Evidence,
    string[] Limitations,
    string ManualCheck,
    DateTimeOffset? FirstObservedAt = null);
public sealed record Assessment(DriftFinding[] Findings);
public sealed record FileDifference(
    string RelativePath,
    DifferenceKind Kind,
    FileEntry? Original,
    FileEntry? Target);
public sealed record ContentCheck(
    string RelativePath,
    DifferenceKind Result,
    DateTimeOffset ObservedAt,
    Guid? SnapshotId = null,
    FileEntry? Original = null,
    FileEntry? Target = null);
public sealed record HistoryCursor(DateTimeOffset Started, Guid ScanId);
public sealed record HistoryPage(HistoryEntry[] Entries, HistoryCursor? Next);
public sealed record HashProgress(long BytesRead, long TotalBytes);
public sealed record HistoryEntry(
    MigrationRecord Record,
    ScanSnapshot Snapshot,
    Assessment Assessment,
    ContentCheck[]? ContentChecks = null);
public sealed record ScanProgress(string Phase, long Files, string CurrentPath);

public interface IFileSystemProbe
{
    DirectoryEndpoint Inspect(string path);
    FileSystemIdentity? Identity(string path, bool follow);
    IDirectoryGuard GuardDirectory(string path, FileSystemIdentity expected, bool allowRootLink);
    FileEntry ReadFile(string path, string relativePath);
}

public interface IDirectoryGuard : IDisposable
{
    bool IsCurrent();
}

public static class PathPolicy
{
    public static string LocalDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.IndexOf(':', 2) >= 0)
            throw new ArgumentException("仅接受本地磁盘绝对路径，不接受 UNC、设备路径或备用数据流。");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (full.Length <= 3)
            throw new ArgumentException("请选择具体目录，不能扫描整个磁盘。");
        return full;
    }
}
