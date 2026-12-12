using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Jellyfin.Plugin.PodcastRSS;

public sealed record OpenMedia(Stream Stream, string ContentType, DateTimeOffset LastModified, string ETag);

internal enum OpenOutcome
{
    Opened,
    Ineligible,
    StorageFailure
}

public sealed class MediaFileService
{
    private const long MaximumArtworkBytes = 10 * 1024 * 1024;

    internal OpenMedia? Open(string? path, IReadOnlyList<string> roots, string? contentType, bool artwork) =>
        Open(path, roots, contentType, artwork, out _);

    internal OpenMedia? Open(string? path, IReadOnlyList<string> roots, string? contentType, bool artwork, out OpenOutcome outcome)
    {
        outcome = OpenOutcome.Ineligible;
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
        {
            return null;
        }

        try
        {
            var fullPath = Path.GetFullPath(path);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!roots.Any(root => IsContained(fullPath, root, comparison)))
            {
                return null;
            }

            var handle = SafeRegularFile.Open(fullPath, out var storageFailure);
            if (handle is null)
            {
                if (storageFailure) { outcome = OpenOutcome.StorageFailure; }
                return null;
            }

            FileStream? stream = null;
            try
            {
                stream = new FileStream(handle, FileAccess.Read);
                var length = stream.Length;
                if (length <= 0 || (artwork && length > MaximumArtworkBytes))
                {
                    stream.Dispose();
                    return null;
                }

                if (artwork)
                {
                    Span<byte> signature = stackalloc byte[8];
                    var bytesRead = stream.Read(signature);
                    stream.Position = 0;
                    contentType = bytesRead >= 3 && signature[0] == 0xff && signature[1] == 0xd8 && signature[2] == 0xff
                        ? "image/jpeg"
                        : bytesRead == 8 && signature.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
                            ? "image/png" : null;
                    if (contentType is null)
                    {
                        stream.Dispose();
                        return null;
                    }
                }

                var modified = new DateTimeOffset(File.GetLastWriteTimeUtc(handle));
                var etag = string.Create(CultureInfo.InvariantCulture, $"W/\"{length:x}-{modified.UtcTicks:x}\"");
                outcome = OpenOutcome.Opened;
                return new OpenMedia(stream, contentType!, modified, etag);
            }
            catch
            {
                if (stream is null) handle.Dispose(); else stream.Dispose();
                throw;
            }
        }
        catch (FileNotFoundException) { outcome = OpenOutcome.StorageFailure; return null; }
        catch (DirectoryNotFoundException) { outcome = OpenOutcome.StorageFailure; return null; }
        catch (UnauthorizedAccessException) { outcome = OpenOutcome.StorageFailure; return null; }
        catch (ArgumentException) { return null; }
        catch (NotSupportedException) { return null; }
    }

    private static bool IsContained(string path, string root, StringComparison comparison)
    {
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root)) return false;
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (path.Equals(fullRoot, comparison)) return false;
        var prefix = Path.EndsInDirectorySeparator(fullRoot) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, comparison);
    }
}

// Unix traversal opens every component relative to its already-open parent with
// O_NOFOLLOW, and verifies the final handle's file type before using it. Windows
// rejects reparse points at every component and verifies the opened handle is a
// disk file. Concurrent replacement is not an OS sandbox on Windows: the library
// and its ancestors must not be writable by untrusted local users.
internal static class SafeRegularFile
{
    private const uint StatxType = 0x1;
    private const ushort FileTypeMask = 0xf000;
    private const ushort RegularFile = 0x8000;

    internal static SafeFileHandle? Open(string path, out bool storageFailure)
    {
        storageFailure = false;
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) return OpenUnix(path, out storageFailure);
        if (OperatingSystem.IsWindows()) return OpenWindows(path);
        return null;
    }

    private static SafeFileHandle? OpenUnix(string path, out bool storageFailure)
    {
        storageFailure = false;
        var linux = OperatingSystem.IsLinux();
        // Linux ARM uses different open(2) bits for O_NOFOLLOW and O_DIRECTORY.
        var (noFollow, directory) = !linux ? (0x100, 0x100000)
            : RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.Arm or Architecture.Armv6
                ? (0x8000, 0x4000)
                : (0x20000, 0x10000);
        var nonBlock = linux ? 0x800 : 0x4;
        var closeOnExec = linux ? 0x80000 : 0x1000000;
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        var parent = open("/", directory | closeOnExec, 0);
        if (parent < 0) return OpenFailure(out storageFailure);
        try
        {
            for (var i = 0; i < parts.Length; i++)
            {
                var flags = noFollow | closeOnExec | (i == parts.Length - 1 ? nonBlock : directory);
                var fd = openat(parent, parts[i], flags, 0);
                if (fd < 0) return OpenFailure(out storageFailure);
                close(parent);
                parent = fd;
            }

            if (!IsRegularUnix(parent, linux)) return null;
            var handle = new SafeFileHandle((IntPtr)parent, ownsHandle: true);
            parent = -1;
            return handle;
        }
        finally
        {
            if (parent >= 0) close(parent);
        }
    }

    private static SafeFileHandle? OpenFailure(out bool storageFailure)
    {
        var error = Marshal.GetLastPInvokeError();
        // Missing and inaccessible files are storage failures; non-directory,
        // symlink-loop and over-long paths are individually ineligible. Other
        // errors indicate unexpected I/O and surface as unavailable.
        storageFailure = error is 1 or 2 or 13;
        if (error is 1 or 2 or 13 or 20 or 40 or 62) return null;
        throw new IOException("Unable to access local media storage.");
    }

    private static bool IsRegularUnix(int fd, bool linux)
    {
        // statx has a fixed, architecture-independent layout. Darwin's stat64
        // places st_mode at offset four on supported 64-bit macOS architectures.
        var buffer = Marshal.AllocHGlobal(256);
        try
        {
            if (linux)
            {
                if (statx(fd, "", 0x1000, StatxType, buffer) != 0)
                    throw new IOException("Unable to inspect local media storage.");
                var mask = (uint)Marshal.ReadInt32(buffer, 0);
                return (mask & StatxType) != 0 && ((ushort)Marshal.ReadInt16(buffer, 28) & FileTypeMask) == RegularFile;
            }

            // Intel Darwin keeps plain fstat for the legacy 32-bit inode layout.
            if (IntPtr.Size != 8 || (RuntimeInformation.ProcessArchitecture == Architecture.X64
                ? FStatInode64(fd, buffer)
                : fstat(fd, buffer)) != 0)
                throw new IOException("Unable to inspect local media storage.");
            return ((ushort)Marshal.ReadInt16(buffer, 4) & FileTypeMask) == RegularFile;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static SafeFileHandle? OpenWindows(string path)
    {
        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\.\", StringComparison.Ordinal) || root.StartsWith(@"\\?\", StringComparison.Ordinal)) return null;
        var current = root;
        var parts = path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            var attributes = File.GetAttributes(current);
            if ((attributes & FileAttributes.ReparsePoint) != 0) return null;
            if (i == parts.Length - 1 && (attributes & FileAttributes.Directory) != 0) return null;
        }

        var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (GetFileType(handle) == 1 && (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0) return handle;
        handle.Dispose();
        return null;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int open(string path, int flags, int mode);
    [DllImport("libc", SetLastError = true)]
    private static extern int openat(int fd, string path, int flags, int mode);
    [DllImport("libc", SetLastError = true)]
    private static extern int fstat(int fd, IntPtr buffer);
    [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static extern int FStatInode64(int fd, IntPtr buffer);
    [DllImport("libc", SetLastError = true)]
    private static extern int statx(int fd, string path, int flags, uint mask, IntPtr buffer);
    [DllImport("libc")]
    private static extern int close(int fd);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle handle);
}
