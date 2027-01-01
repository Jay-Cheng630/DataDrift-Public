using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using DataDrift.Core;
using Microsoft.Win32.SafeHandles;

namespace DataDrift.Windows;

public sealed class WindowsProbe : IFileSystemProbe
{
    private const uint OpenReparse = 0x00200000, BackupSemantics = 0x02000000, OpenNoRecall = 0x00100000;
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string path,
        uint access,
        uint share,
        IntPtr security,
        uint disposition,
        uint flags,
        IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out HandleInfo info);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle file,
        uint control,
        IntPtr input,
        uint inputSize,
        byte[] output,
        uint outputSize,
        out uint returned,
        IntPtr overlapped);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle file,
        StringBuilder path,
        uint size,
        uint flags);
    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "GetFileInformationByHandleEx")]
    private static extern bool GetFileIdInfo(
        SafeFileHandle file,
        int infoClass,
        out FileIdInfo info,
        uint size);
    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "GetFileInformationByHandleEx")]
    private static extern bool GetCaseInfo(SafeFileHandle file, int infoClass, out uint flags, uint size);
    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong Volume, Low, High;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct HandleInfo
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh, Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    private static string Extended(string path) => path.StartsWith(@"\\?\") ? path : @"\\?\" + Path.GetFullPath(path);
    internal static SafeFileHandle Open(string path, bool follow, bool content = false, uint share = 7)
    {
        var h = CreateFileW(Extended(path), content ? 0x80000000u : 0u, share, IntPtr.Zero, 3,
            BackupSemantics | OpenNoRecall | (follow ? 0u : OpenReparse), IntPtr.Zero);
        if (h.IsInvalid)
        {
            int code = Marshal.GetLastWin32Error();
            h.Dispose();
            throw new Win32Exception(code);
        }
        return h;
    }
    internal static FileSystemIdentity ReadIdentity(SafeFileHandle h)
    {
        if (!GetFileInformationByHandle(h, out var info))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return IdentityFrom(h, info);
    }
    private static FileSystemIdentity IdentityFrom(SafeFileHandle h, HandleInfo legacy)
    {
        ulong legacyId = ((ulong)legacy.IndexHigh << 32) | legacy.IndexLow;
        if (GetFileIdInfo(h, 18, out var extended, 24))
            return new(legacy.Volume, legacyId, $"{extended.High:X16}{extended.Low:X16}", extended.Volume);
        int code = Marshal.GetLastWin32Error();
        if (code is not (1 or 50 or 87))
            throw new Win32Exception(code);
        return new(legacy.Volume, legacyId);
    }
    internal static FileEntry Metadata(SafeFileHandle h, string relativePath, FileSystemIdentity? heldIdentity = null)
    {
        if (!GetFileInformationByHandle(h, out var info))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        long size = checked((long)(((ulong)info.SizeHigh << 32) | info.SizeLow));
        long write = ((long)info.WriteHigh << 32) | info.WriteLow;
        // A held handle cannot change its object identity. Metadata is still queried again.
        if (heldIdentity is not null && (heldIdentity.VolumeSerial != info.Volume
            || heldIdentity.FileId != (((ulong)info.IndexHigh << 32) | info.IndexLow)))
            throw new IOException("句柄身份与已核实对象不符。");
        return new(relativePath, size, DateTime.FromFileTimeUtc(write), (FileAttributes)info.Attributes,
            heldIdentity ?? IdentityFrom(h, info));
    }
    public FileEntry ReadFile(string path, string relativePath)
    {
        using var h = Open(path, false, share: 3);
        if (!SafeContentHandle(h))
            throw new IOException("文件为重解析点、占位项或非本地对象。");
        var first = Metadata(h, relativePath);
        if ((first.Attributes & FileAttributes.Directory) != 0 || Metadata(h, relativePath, first.Identity) != first || Identity(path, false) != first.Identity)
            throw new IOException("文件对象或元数据不稳定。");
        return first;
    }
    public IDirectoryGuard GuardDirectory(string path, FileSystemIdentity expected, bool allowRootLink) => new DirectoryGuard(this, path, expected, allowRootLink);
    private sealed class DirectoryGuard : IDirectoryGuard
    {
        private readonly WindowsProbe probe;
        private readonly string path;
        private readonly FileSystemIdentity expected;
        private readonly List<SafeFileHandle> handles = [];
        private readonly FileSystemIdentity self;
        public DirectoryGuard(WindowsProbe probe, string path, FileSystemIdentity expected, bool allowRootLink)
        {
            this.probe = probe;
            this.path = path;
            this.expected = expected;
            try
            {
                // Deny deletion of the opened directory entries while enumerating.
                var own = Open(path, false, share: 3);
                handles.Add(own);
                var metadata = Metadata(own, "");
                self = metadata.Identity!;
                if ((metadata.Attributes & FileAttributes.Directory) == 0 || (!allowRootLink && (metadata.Attributes & FileAttributes.ReparsePoint) != 0))
                    throw new IOException("目录类型发生变化。");
                var followed = Open(path, true, share: 3);
                handles.Add(followed);
                if (!SafeLocalHandle(followed) || ReadIdentity(followed) != expected)
                    throw new IOException("目录身份变化或不在本地磁盘。");
                if (GetCaseInfo(followed, 23, out uint flags, 4))
                {
                    if ((flags & 1) != 0)
                        throw new IOException("大小写敏感目录暂不支持安全比较；未将其视为完整扫描。");
                }
                else
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error is not (1 or 50 or 87))
                        throw new Win32Exception(error, "无法核实目录大小写规则。");
                }
                if (!IsCurrent())
                    throw new IOException("目录路径不稳定。");
            }
            catch { Dispose(); throw; }
        }
        public bool IsCurrent()
        {
            try
            {
                using var own = Open(path, false);
                if (!SafeLocalHandle(own) || !GetFileInformationByHandle(own, out var info)
                    || IdentityFrom(own, info) != self) return false;
                // Only a reparse point can redirect the final component.
                return (info.Attributes & (uint)FileAttributes.ReparsePoint) == 0
                    ? self == expected : probe.Identity(path, true) == expected;
            }
            catch (Win32Exception) { return false; }
        }
        public void Dispose()
        {
            foreach (var h in handles)
                h.Dispose();
            handles.Clear();
        }
    }
    // Most checks only need the volume prefix. Keep normalized path resolution but
    // avoid allocating two strings and a StringBuilder on every identity check.
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint FinalPath(SafeFileHandle file, [Out] char[] buffer, uint size, uint flags);

    [ThreadStatic] private static char[]? pathBuffer;
    internal static bool SafeLocalHandle(SafeFileHandle h)
    {
        var buffer = pathBuffer ??= new char[512];
        uint length = FinalPath(h, buffer, (uint)buffer.Length, 0);
        if (length >= buffer.Length) return LocalPath(h) is not null;
        var prefix = buffer.AsSpan();
        return length > 6 && prefix.StartsWith(@"\\?\") && char.IsAsciiLetter(prefix[4]) && prefix[5] == ':';
    }
    private static string? LocalPath(SafeFileHandle h)
    {
        var path = new StringBuilder(512);
        uint length = GetFinalPathNameByHandleW(h, path, (uint)path.Capacity, 0);
        if (length >= path.Capacity && length < 32768)
        {
            path.EnsureCapacity((int)length + 1);
            length = GetFinalPathNameByHandleW(h, path, (uint)path.Capacity, 0);
        }
        if (length == 0 || length >= path.Capacity)
            return null;
        string p = path.ToString();
        return p.Length > 6 && p.StartsWith(@"\\?\") && char.IsAsciiLetter(p[4]) && p[5] == ':' ? p[4..] : null;
    }
    internal static bool SafeContentHandle(SafeFileHandle h)
    {
        if (!GetFileInformationByHandle(h, out var info))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return (info.Attributes & (0x400u | 0x1000u | 0x40000u | 0x400000u)) == 0 && SafeLocalHandle(h);
    }
    public string? ResolvedLocalPath(string path)
    {
        try
        {
            using var h = Open(path, true);
            return LocalPath(h);
        }
        catch (Win32Exception) { return null; }
    }
    public string? ResolveExistingAncestor(string path)
    {
        path = PathPolicy.LocalDirectory(path);
        var ancestor = new DirectoryInfo(path);
        while (!ancestor.Exists && ancestor.Parent is not null)
            ancestor = ancestor.Parent;
        string? resolved = ResolvedLocalPath(ancestor.FullName);
        return resolved is null ? null : Path.GetFullPath(Path.Combine(resolved, Path.GetRelativePath(ancestor.FullName, path)));
    }
    public void ValidateStateBoundary(string path, StateStore store)
    {
        store.ValidateMonitoredPath(path);
        string? actual = ResolveExistingAncestor(path);
        string? state = ResolvedLocalPath(store.Root);
        if (actual is null || state is null)
            throw new IOException("无法核实目录别名及本地边界。");
        if (StateStore.ContainsPath(actual, state) || StateStore.ContainsPath(state, actual))
            throw new IOException("实际目录与软件状态目录重叠，不能登记或扫描。");
    }
    public FileSystemIdentity? Identity(string path, bool follow)
    {
        try
        {
            using var h = Open(path, follow);
            return SafeLocalHandle(h) ? ReadIdentity(h) : null;
        }
        catch (Win32Exception) { return null; }
    }
    public DirectoryEndpoint Inspect(string path)
    {
        path = PathPolicy.LocalDirectory(path);
        try
        {
            using var h = Open(path, false);
            if (!GetFileInformationByHandle(h, out var info))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if ((info.Attributes & (uint)FileAttributes.Directory) == 0)
                return new(path, EndpointKind.Unknown, Error: "不是目录。");
            if ((info.Attributes & (uint)FileAttributes.ReparsePoint) == 0)
            {
                string? resolved = LocalPath(h);
                return new(path, EndpointKind.Directory, Identity: resolved is not null ? IdentityFrom(h, info) : null,
                    Error: resolved is not null ? null : "最终位置不是可核实的本地磁盘。", ResolvedPath: resolved);
            }
            byte[] buffer = new byte[16384];
            if (!DeviceIoControl(h, 0x000900A8, IntPtr.Zero, 0, buffer, (uint)buffer.Length, out uint count, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (count < 8)
                return new(path, EndpointKind.UnsupportedReparse, Error: "重解析数据长度无效。");
            uint tag = BitConverter.ToUInt32(buffer, 0);
            bool mount = tag == 0xA0000003, symlink = tag == 0xA000000C;
            if (!mount && !symlink)
                return new(path, EndpointKind.UnsupportedReparse, Error: $"未支持标签 0x{tag:X8}；不跟随。");
            int start = symlink ? 20 : 16;
            if (count < start)
                return new(path, EndpointKind.Unknown, Error: "截断重解析数据。");
            int offset = BitConverter.ToUInt16(buffer, 8), length = BitConverter.ToUInt16(buffer, 10);
            if (start + offset + length > count || length % 2 != 0)
                return new(path, EndpointKind.Unknown, Error: "非法重解析目标偏移。");
            string target = Encoding.Unicode.GetString(buffer, start + offset, length);
            var kind = symlink ? EndpointKind.SymbolicLink : target.StartsWith(@"\??\Volume{", StringComparison.OrdinalIgnoreCase) ? EndpointKind.VolumeMount : EndpointKind.Junction;
            // Unknown/network reparse destinations are not followed automatically.
            bool localTarget = target.StartsWith(@"\??\", StringComparison.Ordinal) && target.Length > 6 && char.IsAsciiLetter(target[4]) && target[5] == ':';
            bool relativeSymbolic = symlink && (BitConverter.ToUInt32(buffer, 16) & 1) != 0 && !Path.IsPathRooted(target);
            var followed = (localTarget || relativeSymbolic) && kind != EndpointKind.VolumeMount ? Identity(path, true) : null;
            return new(path, kind, target, followed, followed is null ? "目标无法安全解析；可能缺失、循环、非本地或权限不足。" : null,
                IdentityFrom(h, info), ResolvedPath: followed is null ? null : ResolvedLocalPath(path));
        }
        catch (Win32Exception e)
        {
            var kind = e.NativeErrorCode switch
            {
                2 or 3 => EndpointKind.Missing,
                5 => EndpointKind.AccessDenied,
                _ => EndpointKind.Unknown
            };
            return new(path, kind, Error: $"Win32 {e.NativeErrorCode}: {e.Message}", ErrorCode: e.NativeErrorCode);
        }
    }
}
