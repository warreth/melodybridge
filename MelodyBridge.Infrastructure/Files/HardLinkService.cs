using System.Runtime.InteropServices;
using MelodyBridge.Core;

namespace MelodyBridge.Infrastructure.Files;

/// <summary>
/// Native OS hard links through one interface. There is no master pool:
/// every hard link points at a normal file inside some playlist's folder,
/// so the folder structure stays exactly what the user chose.
///
/// The managed File.CreateHardLink API only ships with .NET 11; this app
/// targets net8.0, so the same call goes to the OS entry points directly:
/// link(2) on Unix (errno EXDEV when the paths sit on different
/// filesystems) and CreateHardLinkW on Windows (ERROR_NOT_SAME_DEVICE).
/// ponytail: swap both branches for File.CreateHardLink once the app
/// moves to .NET 11 or later.
/// </summary>
public sealed class HardLinkService : IHardLinkService
{
    public bool IsSupported
        => OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    public void Create(string linkPath, string targetPath)
    {
        if (!IsSupported)
            throw new PlatformNotSupportedException("hard links need Windows, Linux or macOS");

        // Hard links cannot cross filesystems. Fail fast with the honest
        // error instead of a cryptic OS code, so the caller can fall back.
        if (!SameFileSystem(
                Path.GetDirectoryName(Path.GetFullPath(linkPath)) ?? linkPath,
                Path.GetDirectoryName(Path.GetFullPath(targetPath)) ?? targetPath))
            throw new IOException(
                $"cross-device link: '{linkPath}' and '{targetPath}' are on different filesystems");

        if (OperatingSystem.IsWindows())
            CreateWindows(linkPath, targetPath);
        else
            CreateUnix(linkPath, targetPath);
    }

    private static void CreateUnix(string linkPath, string targetPath)
    {
        // link(2): existing path first, new link name second.
        if (link(targetPath, linkPath) != 0)
        {
            var errno = Marshal.GetLastWin32Error();
            throw new IOException(
                $"hard link failed (errno {errno}): {Strerror(errno)}", errno);
        }
    }

    private static void CreateWindows(string linkPath, string targetPath)
    {
        if (!CreateHardLinkW(linkPath, targetPath, IntPtr.Zero))
        {
            var error = Marshal.GetLastWin32Error();
            throw new IOException(
                $"CreateHardLink failed (win32 {error})", error);
        }
    }

    /// <summary>
    /// True when both paths sit on the same filesystem. Unix compares the
    /// device id from stat(2); Windows compares drive letters, which is
    /// the practical hard link boundary there.
    /// </summary>
    public bool SameFileSystem(string pathA, string pathB)
    {
        if (!IsSupported) return false;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                static char Drive(string p)
                {
                    var root = Path.GetPathRoot(Path.GetFullPath(p));
                    return char.ToUpperInvariant(root?.TrimEnd('\\', '/').FirstOrDefault() ?? '\\');
                }
                return Drive(pathA) == Drive(pathB);
            }

            return Stat(pathA, out var a) == 0 && Stat(pathB, out var b) == 0
                && a.Device == b.Device;
        }
        catch
        {
            // A path that cannot be stat'ed (missing folder) cannot be
            // judged either way: report false so callers fall back.
            return false;
        }
    }

    /// <summary>
    /// True when both paths name the same inode. A pending row can find
    /// its own file already in place, or a previous pass can have made
    /// the exact link this one wants; creating it again can only fail
    /// with EEXIST.
    /// </summary>
    public bool SameFile(string pathA, string pathB)
    {
        if (!IsSupported) return false;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return TryReadWindowsFileId(pathA, out var volumeA, out var indexA)
                    && TryReadWindowsFileId(pathB, out var volumeB, out var indexB)
                    && volumeA == volumeB && indexA == indexB;
            }

            return Stat(pathA, out var a) == 0 && Stat(pathB, out var b) == 0
                && a.Device == b.Device && a.Inode == b.Inode;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>The filesystem identity of one file (device plus inode,
    /// or volume plus file index on Windows): two paths with the same
    /// identity are the same file, the same fact <see cref="SameFile"/>
    /// proves pairwise. Null when the file cannot be read. Lets a caller
    /// index a whole set of files once instead of comparing pairs.</summary>
    public readonly record struct FileIdentity(long Device, ulong Inode);

    public FileIdentity? IdentityOf(string path)
    {
        if (!IsSupported) return null;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return TryReadWindowsFileId(path, out var volume, out var index)
                    ? new FileIdentity(volume, index)
                    : null;
            }

            return Stat(path, out var s) == 0 ? new FileIdentity(s.Device, s.Inode) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Hard link count of the file, null when it cannot be read.</summary>
    public int? LinkCount(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var handle = CreateFileW(path, 0x80000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                if (handle.IsInvalid) return null;
                if (!GetFileInformationByHandle(handle, out var info)) return null;
                return (int)info.nNumberOfLinks;
            }

            return Stat(path, out var s) == 0 && s.LinkCount > 0 ? (int)s.LinkCount : null;
        }
        catch
        {
            return null;
        }
    }

    // ---- Unix interop ----

    // The full glibc/macOS struct stat must be declared, not a prefix:
    // stat(2) writes the whole struct, and a short buffer would corrupt
    // the memory behind it. Both layouts are 144 bytes on x64/arm64 but
    // their field widths differ, so each OS gets its own shape.
    private static unsafe int Stat(string path, out UnixStat st)
    {
        // The fields this class needs live in the first 24 bytes on every
        // layout; the rest is padding the kernel also writes.
        var buf = stackalloc byte[256];
        var r = stat(path, buf);
        st = ParseUnixStat(new ReadOnlySpan<byte>(buf, 256), CurrentLayout);
        return r;
    }

    /// <summary>The struct stat layout of the platform this process runs on.</summary>
    internal static UnixStatLayout CurrentLayout =>
        OperatingSystem.IsMacOS()
            ? UnixStatLayout.MacOS
            : RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? UnixStatLayout.LinuxArm64
                : UnixStatLayout.LinuxX64;

    /// <summary>
    /// Reads device, inode and link count out of a raw struct stat. The
    /// layouts differ: Darwin has st_nlink (uint16) at offset 6 and
    /// st_ino at 8; glibc aarch64 has st_mode at 16 and st_nlink (uint32)
    /// at 20; glibc x86_64 has st_nlink (uint64) at 16. Reading the wrong
    /// offset yielded a user id or a file mode, which silently broke the
    /// dedup stale-link cleanup on macOS and arm64 Linux. All supported
    /// platforms are little-endian, so BitConverter reads are correct.
    /// </summary>
    internal static UnixStat ParseUnixStat(ReadOnlySpan<byte> buffer, UnixStatLayout layout)
    {
        long device;
        ulong inode;
        ulong links;
        switch (layout)
        {
            case UnixStatLayout.MacOS:
                device = BitConverter.ToInt32(buffer[..4]);
                inode = BitConverter.ToUInt64(buffer.Slice(8, 8));
                links = BitConverter.ToUInt16(buffer.Slice(6, 2));
                break;
            case UnixStatLayout.LinuxArm64:
                device = BitConverter.ToInt64(buffer[..8]);
                inode = BitConverter.ToUInt64(buffer.Slice(8, 8));
                links = BitConverter.ToUInt32(buffer.Slice(20, 4));
                break;
            default:
                device = BitConverter.ToInt64(buffer[..8]);
                inode = BitConverter.ToUInt64(buffer.Slice(8, 8));
                links = BitConverter.ToUInt64(buffer.Slice(16, 8));
                break;
        }
        return new UnixStat(device, inode, links);
    }

    internal enum UnixStatLayout
    {
        LinuxX64,
        LinuxArm64,
        MacOS,
    }

    internal readonly record struct UnixStat(long Device, ulong Inode, ulong LinkCount);

    [DllImport("libc", SetLastError = true)]
    private static extern unsafe int link(string oldpath, string newpath);

    [DllImport("libc", SetLastError = true)]
    private static extern unsafe int stat(string path, void* buffer);

    [DllImport("libc", SetLastError = true)]
    private static extern IntPtr strerror(int errnum);

    private static string Strerror(int errno)
    {
        var ptr = strerror(errno);
        return ptr == IntPtr.Zero ? $"errno {errno}" : Marshal.PtrToStringAnsi(ptr) ?? $"errno {errno}";
    }

    // ---- Windows interop ----
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    private static bool TryReadWindowsFileId(string path, out uint volume, out ulong index)
    {
        volume = 0;
        index = 0;
        using var handle = CreateFileW(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid) return false;
        if (!GetFileInformationByHandle(handle, out var info)) return false;
        volume = info.dwVolumeSerialNumber;
        index = ((ulong)info.dwFileIndexHigh << 32) | info.dwFileIndexLow;
        return true;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition,
        uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(
        Microsoft.Win32.SafeHandles.SafeFileHandle hFile, out ByHandleFileInformation lpFileInformation);

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint dwFileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
        public uint dwVolumeSerialNumber;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint nNumberOfLinks;
        public uint dwFileIndexHigh;
        public uint dwFileIndexLow;
    }
}
