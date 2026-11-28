namespace DuplicateFinder.Core;

/// <summary>
/// The funnel stages the engine moves through. Reported so the UI can switch
/// the progress bar between indeterminate (enumeration) and determinate (hashing).
/// </summary>
public enum ScanPhase
{
    EnumeratingMetadata,
    GroupingBySize,
    PartialHashing,
    FullHashing,
    Completed
}

/// <summary>
/// A single progress snapshot pushed through <see cref="IProgress{T}"/>.
/// Pure data — no UI types. Safe to marshal to any thread.
/// </summary>
public sealed class ScanProgress
{
    public required ScanPhase Phase { get; init; }

    /// <summary>Human-readable status, e.g. "Calculando hash 10/50".</summary>
    public required string Message { get; init; }

    /// <summary>
    /// True while the total amount of work is unknown (phase 1 enumeration).
    /// The UI should show an indeterminate/marquee bar.
    /// </summary>
    public bool IsIndeterminate { get; init; }

    /// <summary>Items processed so far in the current phase.</summary>
    public int Current { get; init; }

    /// <summary>Total items to process in the current phase (0 when indeterminate).</summary>
    public int Total { get; init; }

    public double Percentage => Total > 0 ? (double)Current / Total * 100.0 : 0.0;
}
