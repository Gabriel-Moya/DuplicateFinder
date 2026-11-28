using System.Runtime.InteropServices;

namespace DuplicateFinder.Core;

/// <summary>
/// Maps a full path to a (volume id, path relative to the volume root) pair so cache
/// entries survive a drive-letter change on external disks (E:\ today, F:\ tomorrow).
/// The volume id is the filesystem serial number; when it can't be read we fall back
/// to the volume root string itself. Results are memoized per directory and per root,
/// so the Win32 calls happen once per folder, not once per file.
/// </summary>
internal sealed class VolumeIdentity
{
    private readonly Dictionary<string, string> _rootByDirectory = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _idByRoot = new(StringComparer.OrdinalIgnoreCase);

    public (string VolumeId, string RelativePath) Resolve(string fullPath)
    {
        string directory = Path.GetDirectoryName(fullPath) ?? fullPath;

        if (!_rootByDirectory.TryGetValue(directory, out var root))
            _rootByDirectory[directory] = root = GetVolumeRoot(fullPath);

        if (!_idByRoot.TryGetValue(root, out var id))
            _idByRoot[root] = id = GetVolumeId(root);

        string relative = fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            ? fullPath[root.Length..]
            : fullPath; // unexpected shape — keep the whole path so keys stay unique.

        return (id, relative);
    }

    private static string GetVolumeRoot(string fullPath)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var buffer = new char[Math.Max(fullPath.Length + 2, 261)];
                if (GetVolumePathNameW(fullPath, buffer, (uint)buffer.Length))
                {
                    string root = new string(buffer).TrimEnd('\0');
                    if (root.Length > 0)
                        return EnsureTrailingSeparator(root);
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                // fall through to the portable fallback.
            }
        }

        return EnsureTrailingSeparator(Path.GetPathRoot(fullPath) ?? string.Empty);
    }

    private static string GetVolumeId(string root)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                if (GetVolumeInformationW(root, null, 0, out uint serial,
                        out _, out _, null, 0))
                    return serial.ToString("X8");
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                // fall through.
            }
        }

        return root.ToUpperInvariant();
    }

    private static string EnsureTrailingSeparator(string path) =>
        path.Length == 0 || path.EndsWith(Path.DirectorySeparatorChar)
            ? path
            : path + Path.DirectorySeparatorChar;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNameW(
        string lpszFileName, [Out] char[] lpszVolumePathName, uint cchBufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationW(
        string lpRootPathName,
        [Out] char[]? lpVolumeNameBuffer, uint nVolumeNameSize,
        out uint lpVolumeSerialNumber,
        out uint lpMaximumComponentLength,
        out uint lpFileSystemFlags,
        [Out] char[]? lpFileSystemNameBuffer, uint nFileSystemNameSize);
}
