namespace DuplicateFinder.Core;

/// <summary>
/// The engine. Finds duplicate files using a 3-stage funnel optimized for large
/// mechanical drives:
///
///   1. Group by exact size            — O(1) per file, no disk reads of content.
///   2. Partial hash (first 1 MB)      — cheap pre-filter, one short read per file.
///   3. Full hash (chunked streaming)  — definitive comparison, full read per file.
///
/// All disk I/O is strictly sequential (no I/O multithreading) so the read head on
/// an HDD is never forced to seek between concurrent files. Progress is surfaced via
/// <see cref="IProgress{T}"/> and the whole operation honors a CancellationToken.
/// </summary>
public sealed class DuplicateScanner
{
    /// <summary>
    /// Runs the full funnel and returns groups of confirmed duplicates
    /// (each group has 2+ files). Never throws on per-file permission/lock errors —
    /// those files are silently skipped.
    /// </summary>
    public async Task<IReadOnlyList<DuplicateGroup>> ScanAsync(
        ScanOptions options,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        // Optional persistent hash cache. Disposed (and flushed) even on cancel/error,
        // so hashes computed so far are kept and the next scan resumes from them.
        using HashCache? cache = string.IsNullOrWhiteSpace(options.HashCachePath)
            ? null
            : HashCache.Open(options.HashCachePath);

        // Never treat the cache's own files as scan candidates.
        var ignoredPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (cache is not null)
            ignoredPaths.UnionWith(HashCache.GetDatabaseFiles(cache.DatabasePath));

        // ---- Stage 1a: enumerate metadata only (size + timestamps). -------------
        var candidates = EnumerateCandidates(options, ignoredPaths, progress, cancellationToken);

        // ---- Stage 1b: group by exact size. Singletons cannot be duplicates. ----
        progress?.Report(new ScanProgress
        {
            Phase = ScanPhase.GroupingBySize,
            Message = "Agrupando por tamanho exato...",
            IsIndeterminate = true
        });

        var bySize = candidates
            .GroupBy(f => f.SizeBytes)
            .Where(g => g.Count() > 1)
            .ToList();

        cancellationToken.ThrowIfCancellationRequested();

        // ---- Stage 2: partial hash (first 1 MB) within each size bucket. --------
        var partialSurvivors = await FilterByPartialHashAsync(
            bySize, cache, progress, cancellationToken);

        // ---- Stage 3: full hash to confirm true duplicates. --------------------
        var groups = await ConfirmByFullHashAsync(
            partialSurvivors, cache, progress, cancellationToken);

        progress?.Report(new ScanProgress
        {
            Phase = ScanPhase.Completed,
            Message = $"Concluído. {groups.Count} grupo(s) de duplicatas encontrado(s).",
            IsIndeterminate = false,
            Current = groups.Count,
            Total = groups.Count
        });

        return groups;
    }

    // -------------------------------------------------------------------------
    // Stage 1: metadata enumeration
    // -------------------------------------------------------------------------
    private static List<FileMetadata> EnumerateCandidates(
        ScanOptions options,
        HashSet<string> ignoredPaths,
        IProgress<ScanProgress>? progress,
        CancellationToken cancellationToken)
    {
        var extensionFilter = BuildExtensionFilter(options.Extensions);
        var result = new List<FileMetadata>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        progress?.Report(new ScanProgress
        {
            Phase = ScanPhase.EnumeratingMetadata,
            Message = "Lendo metadados...",
            IsIndeterminate = true
        });

        foreach (var directory in options.Directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                continue;

            foreach (var path in EnumerateFilesSafe(directory, options.Recursive))
            {
                cancellationToken.ThrowIfCancellationRequested();

                // De-dupe overlapping input directories so a file is counted once.
                if (!seenPaths.Add(path))
                    continue;

                if (extensionFilter is not null &&
                    !extensionFilter.Contains(Path.GetExtension(path)))
                    continue;

                if (ignoredPaths.Count > 0 && ignoredPaths.Contains(Path.GetFullPath(path)))
                    continue;

                FileMetadata? meta = TryReadMetadata(path);
                if (meta is null)
                    continue; // permission/lock/IO — skip silently.

                if (meta.SizeBytes < options.MinimumFileSizeBytes)
                    continue;

                result.Add(meta);

                if (result.Count % 200 == 0)
                {
                    progress?.Report(new ScanProgress
                    {
                        Phase = ScanPhase.EnumeratingMetadata,
                        Message = $"Lendo metadados... {result.Count} arquivo(s) candidato(s)",
                        IsIndeterminate = true
                    });
                }
            }
        }

        return result;
    }

    // -------------------------------------------------------------------------
    // Stage 2: partial-hash filter
    // -------------------------------------------------------------------------
    private static async Task<List<List<FileMetadata>>> FilterByPartialHashAsync(
        List<IGrouping<long, FileMetadata>> sizeGroups,
        HashCache? cache,
        IProgress<ScanProgress>? progress,
        CancellationToken cancellationToken)
    {
        int total = sizeGroups.Sum(g => g.Count());
        int done = 0;
        int fromCache = 0;
        var survivors = new List<List<FileMetadata>>();

        foreach (var sizeGroup in sizeGroups)
        {
            // Group files of identical size by the hash of their first 1 MB.
            var byPartial = new Dictionary<string, List<FileMetadata>>();

            foreach (var file in sizeGroup)
            {
                cancellationToken.ThrowIfCancellationRequested();
                done++;

                string? partial;
                bool hit = false;
                if (cache is not null &&
                    cache.TryGet(file.FullPath, file.SizeBytes, file.LastWriteTimeUtc,
                        out var cachedPartial, out _) &&
                    cachedPartial is not null)
                {
                    partial = cachedPartial;
                    hit = true;
                    fromCache++;
                }
                else
                {
                    partial = await TryHashAsync(
                        () => FileHasher.ComputePartialHashAsync(file.FullPath, cancellationToken));
                    if (partial is not null)
                        cache?.SetPartial(file.FullPath, file.SizeBytes, file.LastWriteTimeUtc, partial);
                }

                if (partial is not null)
                {
                    if (!byPartial.TryGetValue(partial, out var bucket))
                        byPartial[partial] = bucket = [];
                    bucket.Add(file);
                }

                // Cache hits are near-instant; throttle reports so the UI isn't flooded.
                if (!hit || done % 100 == 0 || done == total)
                {
                    progress?.Report(new ScanProgress
                    {
                        Phase = ScanPhase.PartialHashing,
                        Message = $"Hash parcial (1 MB) {done}/{total}" + CacheSuffix(fromCache),
                        Current = done,
                        Total = total
                    });
                }
            }

            // Only buckets with collisions need a full hash.
            foreach (var bucket in byPartial.Values)
                if (bucket.Count > 1)
                    survivors.Add(bucket);
        }

        return survivors;
    }

    // -------------------------------------------------------------------------
    // Stage 3: full-hash confirmation
    // -------------------------------------------------------------------------
    private static async Task<List<DuplicateGroup>> ConfirmByFullHashAsync(
        List<List<FileMetadata>> partialSurvivors,
        HashCache? cache,
        IProgress<ScanProgress>? progress,
        CancellationToken cancellationToken)
    {
        int total = partialSurvivors.Sum(g => g.Count);
        int done = 0;
        int fromCache = 0;
        var groups = new List<DuplicateGroup>();

        foreach (var candidateBucket in partialSurvivors)
        {
            var byFull = new Dictionary<string, List<DuplicateFile>>();

            foreach (var file in candidateBucket)
            {
                cancellationToken.ThrowIfCancellationRequested();
                done++;

                string? full;
                bool hit = false;
                if (cache is not null &&
                    cache.TryGet(file.FullPath, file.SizeBytes, file.LastWriteTimeUtc,
                        out _, out var cachedFull) &&
                    cachedFull is not null)
                {
                    full = cachedFull;
                    hit = true;
                    fromCache++;
                }
                else
                {
                    full = await TryHashAsync(
                        () => FileHasher.ComputeFullHashAsync(file.FullPath, cancellationToken));
                    if (full is not null)
                        cache?.SetFull(file.FullPath, file.SizeBytes, file.LastWriteTimeUtc, full);
                }

                if (full is not null)
                {
                    if (!byFull.TryGetValue(full, out var bucket))
                        byFull[full] = bucket = [];

                    bucket.Add(new DuplicateFile
                    {
                        FullPath = file.FullPath,
                        SizeBytes = file.SizeBytes,
                        LastWriteTimeUtc = file.LastWriteTimeUtc,
                        CreationTimeUtc = file.CreationTimeUtc,
                        FullHash = full
                    });
                }

                if (!hit || done % 100 == 0 || done == total)
                {
                    progress?.Report(new ScanProgress
                    {
                        Phase = ScanPhase.FullHashing,
                        Message = $"Calculando hash completo {done}/{total}" + CacheSuffix(fromCache),
                        Current = done,
                        Total = total
                    });
                }
            }

            foreach (var (hash, files) in byFull)
            {
                if (files.Count > 1)
                {
                    groups.Add(new DuplicateGroup
                    {
                        Hash = hash,
                        SizeBytes = files[0].SizeBytes,
                        Files = files
                    });
                }
            }
        }

        // Biggest wins first — most reclaimable space at the top.
        return groups
            .OrderByDescending(g => g.ReclaimableBytes)
            .ToList();
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    /// <summary>Lightweight metadata record used through the early funnel stages.</summary>
    private sealed record FileMetadata(
        string FullPath, long SizeBytes, DateTime LastWriteTimeUtc, DateTime CreationTimeUtc);

    private static string CacheSuffix(int fromCache) =>
        fromCache > 0 ? $" · {fromCache} do cache" : string.Empty;

    private static FileMetadata? TryReadMetadata(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            return new FileMetadata(
                info.FullName, info.Length, info.LastWriteTimeUtc, info.CreationTimeUtc);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or
                                         System.Security.SecurityException)
        {
            return null; // ignore silently per requirement.
        }
    }

    private static async Task<string?> TryHashAsync(Func<Task<string>> hashFunc)
    {
        try
        {
            return await hashFunc();
        }
        catch (OperationCanceledException)
        {
            throw; // cancellation must propagate.
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or
                                         System.Security.SecurityException)
        {
            return null; // locked/permission — skip silently.
        }
    }

    /// <summary>
    /// Enumerates files without ever throwing for inaccessible subtrees. We walk
    /// the tree manually so a single denied folder doesn't abort the whole scan.
    /// </summary>
    private static IEnumerable<string> EnumerateFilesSafe(string root, bool recursive)
    {
        var pending = new Stack<string>();
        pending.Push(root);

        while (pending.Count > 0)
        {
            string current = pending.Pop();

            string[] files;
            try
            {
                files = Directory.GetFiles(current);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or
                                             DirectoryNotFoundException or IOException)
            {
                continue;
            }

            foreach (var f in files)
                yield return f;

            if (!recursive)
                continue;

            string[] subdirs;
            try
            {
                subdirs = Directory.GetDirectories(current);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or
                                             DirectoryNotFoundException or IOException)
            {
                continue;
            }

            foreach (var d in subdirs)
                pending.Push(d);
        }
    }

    private static HashSet<string>? BuildExtensionFilter(IReadOnlyList<string> extensions)
    {
        if (extensions is null || extensions.Count == 0)
            return null;

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in extensions)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var ext = raw.Trim().TrimStart('*'); // accept "*.mp4"
            if (!ext.StartsWith('.')) ext = "." + ext;
            set.Add(ext);
        }
        return set.Count == 0 ? null : set;
    }
}
