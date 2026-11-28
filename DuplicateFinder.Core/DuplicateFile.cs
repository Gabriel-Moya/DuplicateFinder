namespace DuplicateFinder.Core;

/// <summary>
/// A single physical file that participates in a duplicate group.
/// </summary>
public sealed class DuplicateFile
{
    public required string FullPath { get; init; }
    public required long SizeBytes { get; init; }
    public required DateTime LastWriteTimeUtc { get; init; }
    public required DateTime CreationTimeUtc { get; init; }

    /// <summary>The verified full-content hash shared by every file in the group.</summary>
    public required string FullHash { get; init; }

    public string FileName => Path.GetFileName(FullPath);
    public string? DirectoryName => Path.GetDirectoryName(FullPath);
}
