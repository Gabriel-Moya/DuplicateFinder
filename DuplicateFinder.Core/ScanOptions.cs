namespace DuplicateFinder.Core;

/// <summary>
/// Immutable set of parameters that drive a single scan.
/// </summary>
public sealed class ScanOptions
{
    /// <summary>Root directories to scan (recursively). N directories supported.</summary>
    public required IReadOnlyList<string> Directories { get; init; }

    /// <summary>
    /// Minimum file size in bytes. Files smaller than this are ignored entirely.
    /// Defaults to 10 MB which is a sensible floor for "worth deduplicating".
    /// </summary>
    public long MinimumFileSizeBytes { get; init; } = 10L * 1024 * 1024;

    /// <summary>
    /// Optional whitelist of extensions (e.g. ".mp4", ".mkv"). Case-insensitive.
    /// When empty, every extension is considered.
    /// </summary>
    public IReadOnlyList<string> Extensions { get; init; } = [];

    /// <summary>Whether to descend into subdirectories. Defaults to true.</summary>
    public bool Recursive { get; init; } = true;

    /// <summary>
    /// Path of the SQLite hash cache. When set, hashes of unchanged files (same size and
    /// last-write time) are reused instead of re-read from disk, and new hashes are saved
    /// as the scan goes. <c>null</c> disables the cache entirely.
    /// </summary>
    public string? HashCachePath { get; init; }
}
