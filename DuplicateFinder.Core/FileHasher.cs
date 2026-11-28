using System.Security.Cryptography;

namespace DuplicateFinder.Core;

/// <summary>
/// Streaming hash helpers tuned for spinning disks: large sequential reads,
/// a single buffer reused per call, no random seeking beyond the partial prefix.
/// </summary>
internal static class FileHasher
{
    /// <summary>How many bytes the partial hash reads from the start of a file.</summary>
    public const int PartialHashLength = 1 * 1024 * 1024; // 1 MB

    /// <summary>
    /// Buffer used for sequential reads. 1 MB strikes a good balance for HDDs:
    /// big enough to amortize seeks, small enough to stay friendly to memory.
    /// </summary>
    private const int ChunkSize = 1 * 1024 * 1024; // 1 MB

    /// <summary>
    /// Stage 2 of the funnel: hash only the first <see cref="PartialHashLength"/>
    /// bytes. Cheap pre-filter that eliminates most non-duplicates after the size
    /// grouping without paying for a full read.
    /// </summary>
    public static async Task<string> ComputePartialHashAsync(
        string path, CancellationToken cancellationToken)
    {
        await using var stream = OpenSequentialRead(path);

        var buffer = new byte[PartialHashLength];
        int totalRead = 0;
        int read;
        while (totalRead < PartialHashLength &&
               (read = await stream.ReadAsync(
                   buffer.AsMemory(totalRead, PartialHashLength - totalRead),
                   cancellationToken)) > 0)
        {
            totalRead += read;
        }

        var hash = SHA256.HashData(buffer.AsSpan(0, totalRead));
        return Convert.ToHexString(hash);
    }

    /// <summary>
    /// Stage 3 of the funnel: hash the entire file by streaming fixed-size chunks
    /// into an incremental SHA-256. Strictly sequential, single buffer.
    /// </summary>
    public static async Task<string> ComputeFullHashAsync(
        string path, CancellationToken cancellationToken)
    {
        await using var stream = OpenSequentialRead(path);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        var buffer = new byte[ChunkSize];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            sha.AppendData(buffer, 0, read);
        }

        return Convert.ToHexString(sha.GetHashAndReset());
    }

    /// <summary>
    /// Opens a read-only, shared stream with the SequentialScan hint so the OS
    /// read-ahead is optimized for linear access — important on mechanical drives.
    /// </summary>
    private static FileStream OpenSequentialRead(string path) => new(
        path,
        new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.Read,
            BufferSize = ChunkSize,
            Options = FileOptions.SequentialScan | FileOptions.Asynchronous
        });
}
