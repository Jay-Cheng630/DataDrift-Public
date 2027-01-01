using System.Security.Cryptography;
using DataDrift.Core;
using Microsoft.Win32.SafeHandles;
namespace DataDrift.Windows;

public static class ContentVerifier
{
    public const long MaxFileBytes = 64L * 1024 * 1024 * 1024;
    public static async Task<DifferenceKind> VerifyAsync(string originalRoot, string targetRoot, FileDifference difference, long maxBytes, CancellationToken ct, IProgress<HashProgress>? progress = null)
    {
        if (difference.Original is null || difference.Target is null || maxBytes < 0)
            return DifferenceKind.Unverifiable;
        maxBytes = Math.Min(maxBytes, MaxFileBytes);
        var left = difference.Original;
        var right = difference.Target;
        if (left.Length < 0 || right.Length < 0 || left.Length > maxBytes || right.Length > maxBytes || left.Identity is null || right.Identity is null)
            return DifferenceKind.Unverifiable;
        string Resolve(string root, string relative)
        {
            root = PathPolicy.LocalDirectory(root);
            if (Path.IsPathRooted(relative) || relative.Contains(':'))
                throw new IOException("相对路径无效。");
            string path = Path.GetFullPath(Path.Combine(root, relative));
            if (!StateStore.ContainsPath(root, path) || path.Equals(root, StringComparison.OrdinalIgnoreCase))
                throw new IOException("文件越过目录边界。");
            for (var dir = new DirectoryInfo(Path.GetDirectoryName(path)!); dir is not null && !dir.FullName.Equals(root, StringComparison.OrdinalIgnoreCase); dir = dir.Parent)
                if ((dir.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | (FileAttributes)0x440000)) != 0)
                    throw new IOException("文件祖先为重解析或占位目录。");
            return path;
        }
        bool Matches(SafeFileHandle h, FileEntry expected, bool verifiedHandle = false) => WindowsProbe.SafeContentHandle(h)
            && WindowsProbe.Metadata(h, expected.RelativePath, verifiedHandle ? expected.Identity : null) == expected;
        long readBytes = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long totalBytes = checked(left.Length + right.Length);
        progress?.Report(new(0, totalBytes));
        async Task<byte[]?> Hash(FileStream stream, FileEntry expected)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[65536];
            long total = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int read = await stream.ReadAsync(buffer, ct);
                if (read == 0)
                    break;
                total += read;
                if (total > maxBytes || total > expected.Length)
                    return null;
                hash.AppendData(buffer, 0, read);
                readBytes += read;
                if (readBytes == read || clock.ElapsedMilliseconds >= 150)
                {
                    progress?.Report(new(readBytes, totalBytes));
                    clock.Restart();
                }
            }
            return total == expected.Length ? hash.GetHashAndReset() : null;
        }
        try
        {
            ct.ThrowIfCancellationRequested();
            var probe = new WindowsProbe();
            var aRoot = probe.Inspect(originalRoot);
            var bRoot = probe.Inspect(targetRoot);
            if (aRoot.Identity is null || bRoot.Identity is null)
                return DifferenceKind.Unverifiable;
            using var aGuard = probe.GuardDirectory(originalRoot, aRoot.Identity, true);
            using var bGuard = probe.GuardDirectory(targetRoot, bRoot.Identity, true);
            string aPath = Resolve(originalRoot, left.RelativePath), bPath = Resolve(targetRoot, right.RelativePath);
            // Both handles remain open; incompatible existing writers yield Unverifiable.
            using var a = WindowsProbe.Open(aPath, false, true, 1);
            using var b = WindowsProbe.Open(bPath, false, true, 1);
            if (!Matches(a, left) || !Matches(b, right))
                return DifferenceKind.Unverifiable;
            using var aStream = new FileStream(a, FileAccess.Read, 65536, false);
            using var bStream = new FileStream(b, FileAccess.Read, 65536, false);
            var aHash = await Hash(aStream, left);
            var bHash = await Hash(bStream, right);
            if (aHash is null || bHash is null || !Matches(a, left, true) || !Matches(b, right, true) || !aGuard.IsCurrent() || !bGuard.IsCurrent() || probe.Identity(aPath, false) != left.Identity || probe.Identity(bPath, false) != right.Identity)
                return DifferenceKind.Unverifiable;
            progress?.Report(new(readBytes, totalBytes));
            ct.ThrowIfCancellationRequested();
            return aHash.SequenceEqual(bHash) ? DifferenceKind.HashEqual : DifferenceKind.HashDifferent;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or ArgumentException) { return DifferenceKind.Unverifiable; }
    }
}
