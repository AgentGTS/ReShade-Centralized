using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ReShadeCentralized;

public static class LocalFiles {
    private static readonly SearchValues<char> InvalidFileNameCharacters =
        SearchValues.Create(Path.GetInvalidFileNameChars());

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    internal static extern SafeFileHandle CreateFileW(
        string path, uint access, FileShare share, nint security, FileMode disposition, uint flags, nint template);

    public static string HashText(string text) => HashBytes(Encoding.UTF8.GetBytes(text));

    internal static string HashBytes(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    public static string Hash(string path, CancellationToken cancellationToken = default) {
        using FileStream stream = File.OpenRead(path);
        string hash = HashChunks(stream, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return hash;
    }

    internal static string HashChunks(Stream input, CancellationToken cancellationToken, Stream? output = null) {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[128 * 1024];
        int count;
        while ((count = input.Read(buffer, 0, buffer.Length)) != 0) {
            cancellationToken.ThrowIfCancellationRequested();
            output?.Write(buffer, 0, count);
            hash.AppendData(buffer, 0, count);
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public static string? Link(string path) => new FileInfo(path).LinkTarget;

    public static bool Exists(string path) => File.Exists(path) || Link(path) != null;

    internal static bool Occupied(string path) => Directory.Exists(path) || Exists(path);

    internal static byte[] ReadLimitedBytes(FileStream stream, int maximumBytes, string sizeError) {
        long length = stream.Length;
        if (length > maximumBytes)
            throw new InvalidDataException(sizeError);

        byte[] bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    public static bool Same(string firstPath, string secondPath) =>
        StringComparer.OrdinalIgnoreCase.Equals(NormalizePath(firstPath), NormalizePath(secondPath));

    internal static string NormalizePath(string path) => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);

    internal static bool IsBelow(string path, string directory) {
        ReadOnlySpan<char> prefix = directory.AsSpan().TrimEnd(Path.DirectorySeparatorChar);
        return path.Length > prefix.Length && path[prefix.Length] == Path.DirectorySeparatorChar
            && path.AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    internal static string ContainedPath(string root, string path) => Contained(root, Path.GetRelativePath(root, path));

    internal static string ContainedAbsolutePath(string path) {
        path = path.Replace('/', '\\');
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\?\", StringComparison.Ordinal)
            || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new InvalidDataException("Choose an absolute path on a drive or network share.");

        string root = Path.GetPathRoot(path)!;
        // A UNC root omits the final separator. Check the original components before resolving any '..'.
        string relative = path[root.Length..].TrimStart('\\');
        if (relative.Length == 0)
            throw new InvalidDataException("Choose a path below the drive or share root.");

        return Contained(root, relative);
    }

    public static string Contained(string root, string relative) {
        if (Path.IsPathRooted(relative))
            throw new InvalidDataException("Absolute archive/file entry rejected.");

        foreach (string part in relative.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries)) {
            ReadOnlySpan<char> device = part.AsSpan();
            int dot = device.IndexOf('.');
            if (dot >= 0)
                device = device[..dot];
            device = device.TrimEnd(' ');
            bool numberedDevice = device.Length == 4
                && (device.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                    || device.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
                && (device[3] is >= '1' and <= '9' or '\u00b9' or '\u00b2' or '\u00b3');
            if (part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ')
                || part.AsSpan().ContainsAny(InvalidFileNameCharacters)
                || numberedDevice || device.Equals("CON", StringComparison.OrdinalIgnoreCase)
                || device.Equals("PRN", StringComparison.OrdinalIgnoreCase)
                || device.Equals("AUX", StringComparison.OrdinalIgnoreCase)
                || device.Equals("NUL", StringComparison.OrdinalIgnoreCase)
                || device.Equals("CONIN$", StringComparison.OrdinalIgnoreCase)
                || device.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Unsafe archive/file entry: " + relative);
        }

        string path = Path.GetFullPath(Path.Combine(root, relative));
        if (!IsBelow(path, Path.GetFullPath(root)))
            throw new InvalidDataException("Path escapes its destination.");

        return path;
    }

    public static void CheckParents(string path) {
        for (DirectoryInfo? parent = Directory.GetParent(Path.GetFullPath(path)); parent != null; parent = parent.Parent) {
            if (AttributesIfPresent(parent.FullName) is { } attributes && attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("A destination parent is a reparse point: " + parent.FullName);
        }
    }

    internal static FileAttributes? AttributesIfPresent(string path) {
        try {
            return File.GetAttributes(path);
        } catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) {
            return null;
        }
    }

    internal static bool RequireRegularFileIfPresent(string path, string errorMessage) {
        CheckParents(path);
        if (AttributesIfPresent(path) is not { } attributes)
            return false;
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException(errorMessage);
        return true;
    }

    internal static bool IsPathError(Exception error) => error is IOException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException or System.Security.SecurityException;

    internal static void CheckDirectory(string path) => CheckParents(Path.Combine(path, "check"));

    internal static void CreateDirectory(string path) {
        CheckDirectory(path);
        Directory.CreateDirectory(path);
    }

    internal static void EnsureSingleLink(SafeFileHandle handle) {
        if (!GetFileInformationByHandleEx(handle, 1, out FileStandardInformation information,
                (uint)Marshal.SizeOf<FileStandardInformation>())) {
            throw new IOException("Cannot verify the file's hard-link count.",
                new Win32Exception(Marshal.GetLastWin32Error()));
        }

        if (information.NumberOfLinks != 1 || information.Directory != 0)
            throw new IOException("A file with multiple hard links or an invalid link count cannot be modified safely.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileStandardInformation {
        public long AllocationSize;
        public long EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending;
        public byte Directory;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle file,
        int informationClass,
        out FileStandardInformation information,
        uint size);

    internal static void AtomicMove(string source, string target) {
        try {
            MoveWithRetry(source, target, overwrite: true);
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
            throw new IOException("Could not replace " + target +
                ". Close affected games and check write permissions.", error);
        }
    }

    internal static void MoveWithRetry(string source, string target, bool overwrite) {
        for (int attempt = 0; ; attempt++) {
            try {
                File.Move(source, target, overwrite);
                return;
            } catch (Exception error) when (attempt < 5
                && (error is IOException or UnauthorizedAccessException)
                && (error.HResult & 0xffff) is 5 or 32 or 33) {
                Thread.Sleep(25 << attempt);
            }
        }
    }
}
