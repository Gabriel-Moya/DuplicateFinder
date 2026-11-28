namespace DuplicateFinder.Core;

/// <summary>
/// A set of two or more files proven to have identical content
/// (same size AND same full-content hash).
/// </summary>
public sealed class DuplicateGroup
{
    public required string Hash { get; init; }
    public required long SizeBytes { get; init; }
    public required IReadOnlyList<DuplicateFile> Files { get; init; }

    /// <summary>Number of files in the group (always >= 2).</summary>
    public int Count => Files.Count;

    /// <summary>
    /// Bytes that could be reclaimed if all but one copy were deleted.
    /// </summary>
    public long ReclaimableBytes => SizeBytes * (Count - 1);
}
