using System.IO.Compression;

namespace NaxExplorer.Core;

public static class CompressedFolders
{
    public static bool IsZip(string path) => Path.GetExtension(PathTools.ParsingName(path)).Equals(".zip", StringComparison.OrdinalIgnoreCase);
    public static string Location(string path) => PathTools.ShellPlace(PathTools.ParsingName(path));

    /// <summary>ZIP children have shell identities, not filesystem paths. Other virtual places remain separate.</summary>
    public static bool IsEntry(string path) => TrySplit(path, out _, out string entry) && entry.Length > 0;

    public static bool TrySplit(string location, out string archive, out string entry)
    {
        archive = entry = "";
        if (!PathTools.IsShellPlace(location)) return false;
        string path = PathTools.ParsingName(location).Replace('/', '\\');
        if (!Path.IsPathFullyQualified(path)) return false;
        int start = 0;
        while ((start = path.IndexOf(".zip", start, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            int end = start + 4;
            if (end == path.Length || path[end] == '\\')
            {
                archive = path[..end];
                entry = path[end..].Trim('\\').Replace('\\', '/');
                return true;
            }
            start = end;
        }
        return false;
    }

    /// <summary>Immediate children for conflict planning. Null means a file; an empty list means an empty folder.</summary>
    public static IReadOnlyList<string>? Children(string location)
    {
        if (!TrySplit(location, out string file, out string entry)) return null;
        using var zip = ZipFile.OpenRead(file);
        string prefix = entry.Length == 0 ? "" : entry + "/";
        var children = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool folder = entry.Length == 0;
        foreach (var item in zip.Entries)
        {
            string name = item.FullName.Replace('\\', '/');
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            folder = true;
            string rest = name[prefix.Length..];
            if (rest.Length == 0) continue;
            string child = rest.Split('/')[0];
            // An empty child would have the same shell identity as its parent.
            if (child.Length == 0 || child is "." or ".." || child.Contains(':'))
                throw new InvalidDataException("Invalid ZIP entry name.");
            children.Add(Location(file + "\\" + prefix.Replace('/', '\\') + child));
        }
        return folder ? children.ToList() : null;
    }

    /// <summary>A missing archive is not proof that a cut entry moved; callers keep the clipboard on read errors.</summary>
    public static bool EntryExists(string location)
    {
        if (!TrySplit(location, out string file, out string entry)) return false;
        using var zip = ZipFile.OpenRead(file);
        return zip.Entries.Any(item => item.FullName.Replace('\\', '/').TrimEnd('/').Equals(entry, StringComparison.OrdinalIgnoreCase)
            || item.FullName.Replace('\\', '/').StartsWith(entry + "/", StringComparison.OrdinalIgnoreCase));
    }

    private const int MaxNestedZipDepth = 16;

    private sealed record StagedArchiveKey(string OuterArchive, long OuterWriteTicks, long OuterLength, string Entry, string TempRoot);

    private sealed record StagedArchiveInfo(string StagedPath, string OriginLocation, string ParentLocation, string RootArchive, string LogicalParsingPath);

    private sealed class StagedArchiveKeyComparer : IEqualityComparer<StagedArchiveKey>
    {
        public static readonly StagedArchiveKeyComparer Instance = new();

        public bool Equals(StagedArchiveKey? x, StagedArchiveKey? y)
        {
            if (ReferenceEquals(x, y)) return true;
            if (x is null || y is null) return false;
            return x.OuterWriteTicks == y.OuterWriteTicks
                && x.OuterLength == y.OuterLength
                && string.Equals(x.OuterArchive, y.OuterArchive, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.Entry, y.Entry, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.TempRoot, y.TempRoot, StringComparison.OrdinalIgnoreCase);
        }

        public int GetHashCode(StagedArchiveKey obj)
        {
            var hash = new HashCode();
            hash.Add(obj.OuterArchive, StringComparer.OrdinalIgnoreCase);
            hash.Add(obj.OuterWriteTicks);
            hash.Add(obj.OuterLength);
            hash.Add(obj.Entry, StringComparer.OrdinalIgnoreCase);
            hash.Add(obj.TempRoot, StringComparer.OrdinalIgnoreCase);
            return hash.ToHashCode();
        }
    }

    private static readonly Lock StagedGate = new();
    private static readonly Dictionary<StagedArchiveKey, StagedArchiveInfo> StagedByKey = new(StagedArchiveKeyComparer.Instance);
    private static readonly Dictionary<string, StagedArchiveInfo> StagedByPath = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Folder under the user's temporary directory where opened ZIP entries are staged.</summary>
    public static string DefaultTempRoot => Path.Combine(Path.GetTempPath(), "Nax-Explorer", "zip-open");

    private static readonly HashSet<string> DeferredExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".msix", ".msixbundle", ".appx", ".com", ".scr", ".cpl", ".bat", ".cmd",
    };

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// True when opening this ZIP entry should stage a read-only copy into Nax Explorer's own temporary folder instead of
    /// relying on Windows' zipfldr handler, whose temporary copy disappears as soon as its COM folder object is released.
    /// Executables launched with the default verb keep Windows' handler so its dependency warning still applies.
    /// </summary>
    public static bool ShouldStageForOpen(string location, string? verb)
    {
        if (!TrySplit(location, out _, out string entry) || entry.Length == 0) return false;
        if (verb is null || verb.Equals("open", StringComparison.OrdinalIgnoreCase))
        {
            string ext = Path.GetExtension(entry);
            return !DeferredExecutableExtensions.Contains(ext);
        }
        return verb.Equals("openas", StringComparison.OrdinalIgnoreCase)
            || verb.Equals("edit", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Extracts one file entry from a ZIP archive into a unique read-only temporary path without locking the source
    /// archive. Returns false and cleans up any partial folder if the archive cannot be read or the entry is missing.
    /// </summary>
    public static bool TryStageEntryForOpen(string location, out string stagedPath, string? tempRoot = null)
    {
        stagedPath = "";
        if (!TrySplit(location, out string archive, out string entry) || entry.Length == 0) return false;
        string root = string.IsNullOrWhiteSpace(tempRoot) ? DefaultTempRoot : tempRoot;
        return TryExtractEntryToTemp(archive, entry, root, out stagedPath, CancellationToken.None);
    }

    /// <summary>
    /// Resolves a location pointing to or inside one or more nested ZIP file entries by staging each nested archive
    /// into a cached read-only temporary file under <paramref name="tempRoot"/> (or <see cref="DefaultTempRoot"/>).
    /// Returns false when <paramref name="location"/> does not traverse a nested ZIP file entry or cannot be staged.
    /// </summary>
    public static bool TryResolveNestedLocation(string location, out string resolvedLocation, string? tempRoot = null, CancellationToken token = default)
    {
        resolvedLocation = "";
        if (string.IsNullOrWhiteSpace(location)) return false;
        string parsing = PathTools.ParsingName(location).Replace('/', '\\');
        if (!Path.IsPathFullyQualified(parsing)) return false;

        if (!TryFindExistingOuterArchive(parsing, out string currentArchive, out string remaining) || remaining.Length == 0)
            return false;

        string root = Path.GetFullPath(string.IsNullOrWhiteSpace(tempRoot) ? DefaultTempRoot : tempRoot);
        bool stagedAny = false;
        for (int depth = 0; depth < MaxNestedZipDepth && remaining.Length > 0; depth++)
        {
            token.ThrowIfCancellationRequested();
            bool matchedLevel = false;
            int search = 0;
            while ((search = remaining.IndexOf(".zip", search, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                int end = search + 4;
                if (end == remaining.Length || remaining[end] == '/')
                {
                    string candidate = remaining[..end];
                    if (TryStageNestedArchive(currentArchive, candidate, root, out string stagedArchive, token))
                    {
                        stagedAny = true;
                        matchedLevel = true;
                        currentArchive = stagedArchive;
                        remaining = remaining[end..].TrimStart('/');
                        break;
                    }
                }
                search = end;
            }
            if (!matchedLevel) break;
        }

        if (!stagedAny) return false;
        if (remaining.Length > 0)
        {
            if (!HasValidEntrySegments(remaining)) return false;
            if (!AllRemainingZipSegmentsAreDirectories(currentArchive, remaining)) return false;
        }
        resolvedLocation = remaining.Length == 0
            ? Location(currentArchive)
            : Location(currentArchive + "\\" + remaining.Replace('/', '\\'));
        return true;
    }

    /// <summary>True when <paramref name="location"/> points to or inside a staged temporary nested ZIP copy.</summary>
    public static bool IsStagedLocation(string location)
    {
        if (!TrySplit(location, out string archive, out _)) return false;
        string fullArchive;
        try { fullArchive = Path.GetFullPath(archive); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        lock (StagedGate)
        {
            if (StagedByPath.ContainsKey(fullArchive)) return true;
        }
        string defaultRoot = Path.GetFullPath(DefaultTempRoot).TrimEnd('\\') + "\\";
        return fullArchive.StartsWith(defaultRoot, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// For the root of a staged nested ZIP archive, returns the shell location of its containing parent and the entry
    /// location inside that parent so Up navigation returns to the outer archive and selects the nested ZIP.
    /// </summary>
    public static bool TryGetStagedArchiveParent(string location, out string parentLocation, out string originLocation)
    {
        parentLocation = originLocation = "";
        if (!TrySplit(location, out string archive, out string entry) || entry.Length > 0) return false;
        if (!TryGetStagedInfo(archive, out StagedArchiveInfo? info)) return false;
        parentLocation = info.ParentLocation;
        originLocation = info.OriginLocation;
        return true;
    }

    /// <summary>For the root of a staged nested ZIP archive, returns its entry location inside the outer archive.</summary>
    public static bool TryGetStagedArchiveOrigin(string location, out string originLocation) =>
        TryGetStagedArchiveParent(location, out _, out originLocation);

    /// <summary>Resolves a staged nested archive path back to the real outermost ZIP file on disk.</summary>
    public static string OriginalArchive(string archivePath) =>
        TryGetStagedInfo(archivePath, out StagedArchiveInfo? info) ? info.RootArchive : archivePath;

    /// <summary>Maps a staged nested ZIP location back to its logical nested shell location without exposing temp paths.</summary>
    public static string LogicalLocation(string location)
    {
        if (!TrySplit(location, out string archive, out string entry)) return location;
        if (!TryGetStagedInfo(archive, out StagedArchiveInfo? info)) return location;
        return entry.Length == 0
            ? Location(info.LogicalParsingPath)
            : Location(info.LogicalParsingPath + "\\" + entry.Replace('/', '\\'));
    }

    /// <summary>Maps a staged nested ZIP location back to its logical display/parsing path without the shell prefix.</summary>
    public static string LogicalParsingName(string location) => PathTools.ParsingName(LogicalLocation(location));

    private static bool TryGetStagedInfo(string archivePath, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out StagedArchiveInfo? info)
    {
        info = null;
        string full;
        try { full = Path.GetFullPath(archivePath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        lock (StagedGate)
        {
            return StagedByPath.TryGetValue(full, out info);
        }
    }

    private static bool TryFindExistingOuterArchive(string parsingPath, out string archive, out string remaining)
    {
        archive = remaining = "";
        int start = 0;
        while ((start = parsingPath.IndexOf(".zip", start, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            int end = start + 4;
            if (end == parsingPath.Length || parsingPath[end] == '\\')
            {
                string candidate = parsingPath[..end];
                if (File.Exists(candidate))
                {
                    archive = Path.GetFullPath(candidate);
                    remaining = parsingPath[end..].Trim('\\').Replace('\\', '/');
                    return true;
                }
                if (!Directory.Exists(candidate)) return false;
            }
            start = end;
        }
        return false;
    }

    private static bool TryStageNestedArchive(string outerArchive, string entry, string root, out string stagedArchive, CancellationToken token)
    {
        stagedArchive = "";
        if (!TryValidLeafName(entry, out _)) return false;

        string fullOuter;
        long writeTicks;
        long length;
        try
        {
            fullOuter = Path.GetFullPath(outerArchive);
            var fileInfo = new FileInfo(fullOuter);
            if (!fileInfo.Exists) return false;
            writeTicks = fileInfo.LastWriteTimeUtc.Ticks;
            length = fileInfo.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }

        var key = new StagedArchiveKey(fullOuter, writeTicks, length, entry, root);
        lock (StagedGate)
        {
            if (StagedByKey.TryGetValue(key, out StagedArchiveInfo? cached))
            {
                if (File.Exists(cached.StagedPath))
                {
                    stagedArchive = cached.StagedPath;
                    return true;
                }
                // Evict only the forward cache key; keep StagedByPath so other tabs or history entries holding the prior
                // staged path can still map back to their logical nested location and re-stage on demand.
                StagedByKey.Remove(key);
            }
        }

        if (!TryExtractEntryToTemp(fullOuter, entry, root, out string newlyStaged, token)) return false;

        if (!IsReadableZipFile(newlyStaged))
        {
            if (Path.GetDirectoryName(newlyStaged) is { } invalidDir) DeleteStageDirectory(invalidDir);
            return false;
        }

        string originLocation = Location(fullOuter + "\\" + entry.Replace('/', '\\'));
        int lastSlash = entry.LastIndexOf('/');
        string parentLocation = lastSlash < 0
            ? Location(fullOuter)
            : Location(fullOuter + "\\" + entry[..lastSlash].Replace('/', '\\'));

        string? duplicateDir = null;
        lock (StagedGate)
        {
            if (StagedByKey.TryGetValue(key, out StagedArchiveInfo? existing) && File.Exists(existing.StagedPath))
            {
                stagedArchive = existing.StagedPath;
                duplicateDir = Path.GetDirectoryName(newlyStaged);
            }
            else
            {
                StagedByPath.TryGetValue(fullOuter, out StagedArchiveInfo? outerInfo);
                string rootArchive = outerInfo?.RootArchive ?? fullOuter;
                string logicalParsingPath = (outerInfo?.LogicalParsingPath ?? fullOuter) + "\\" + entry.Replace('/', '\\');
                var info = new StagedArchiveInfo(newlyStaged, originLocation, parentLocation, rootArchive, logicalParsingPath);
                StagedByKey[key] = info;
                StagedByPath[newlyStaged] = info;
                stagedArchive = newlyStaged;
            }
        }

        if (duplicateDir is not null) DeleteStageDirectory(duplicateDir);
        return true;
    }

    private static bool TryExtractEntryToTemp(string archive, string entry, string root, out string stagedPath, CancellationToken token)
    {
        stagedPath = "";
        if (!TryValidLeafName(entry, out string leafName)) return false;

        string? stageDir = null;
        try
        {
            token.ThrowIfCancellationRequested();
            using var stream = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            ZipArchiveEntry? match = FindFileEntry(zip, entry);
            if (match is null) return false;

            stageDir = Path.Combine(root, Guid.NewGuid().ToString("N")[..12]);
            Directory.CreateDirectory(stageDir);
            string fullStageDir = Path.GetFullPath(stageDir);
            string target = Path.GetFullPath(Path.Combine(fullStageDir, leafName));
            if (!target.StartsWith(fullStageDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                DeleteStageDirectory(stageDir);
                return false;
            }

            using (Stream source = match.Open())
            using (var destination = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                CopyWithCancellation(source, destination, token);
            }

            CopyZoneIdentifier(archive, target);
            ApplyEntryTimestamp(match, target);
            File.SetAttributes(target, FileAttributes.ReadOnly);
            stagedPath = target;
            return true;
        }
        catch (OperationCanceledException)
        {
            if (stageDir is not null) DeleteStageDirectory(stageDir);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            if (stageDir is not null) DeleteStageDirectory(stageDir);
            return false;
        }
    }

    private static bool IsReadableZipFile(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            _ = zip.Entries.Count;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            return false;
        }
    }

    private static void CopyWithCancellation(Stream source, Stream destination, CancellationToken token)
    {
        byte[] buffer = new byte[81920];
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            token.ThrowIfCancellationRequested();
            destination.Write(buffer, 0, read);
        }
    }

    /// <summary>Removes expired staged ZIP-open directories while skipping reparse points and files still in use.</summary>
    public static void CleanupStagedFiles(string? tempRoot = null, TimeSpan? maxAge = null)
    {
        string root = string.IsNullOrWhiteSpace(tempRoot) ? DefaultTempRoot : tempRoot;
        if (!Directory.Exists(root)) return;
        TimeSpan age = maxAge ?? TimeSpan.FromHours(24);
        DateTime cutoff = DateTime.UtcNow - age;
        try
        {
            foreach (string dir in Directory.EnumerateDirectories(root))
            {
                try
                {
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                    if (Directory.GetCreationTimeUtc(dir) > cutoff) continue;
                    DeleteStageDirectory(dir);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static ZipArchiveEntry? FindFileEntry(ZipArchive zip, string entry)
    {
        ZipArchiveEntry? insensitive = null;
        foreach (ZipArchiveEntry item in zip.Entries)
        {
            string normalized = item.FullName.Replace('\\', '/');
            if (normalized.EndsWith('/')) continue;
            if (string.Equals(normalized, entry, StringComparison.Ordinal)) return item;
            if (insensitive is null && string.Equals(normalized, entry, StringComparison.OrdinalIgnoreCase)) insensitive = item;
        }
        return insensitive;
    }

    private static bool HasValidEntrySegments(string entry)
    {
        string[] parts = entry.Split('/');
        if (parts.Length == 0) return false;
        char[] invalid = Path.GetInvalidFileNameChars();
        foreach (string part in parts)
        {
            if (part.Length == 0 || part is "." or ".." || part.Contains(':') || part.IndexOfAny(invalid) >= 0) return false;
        }
        return true;
    }

    private static bool AllRemainingZipSegmentsAreDirectories(string archivePath, string remaining)
    {
        int search = 0;
        List<string>? zipPrefixes = null;
        while ((search = remaining.IndexOf(".zip", search, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            int end = search + 4;
            if (end == remaining.Length || remaining[end] == '/')
            {
                zipPrefixes ??= [];
                zipPrefixes.Add(remaining[..end]);
            }
            search = end;
        }
        if (zipPrefixes is null) return true;

        try
        {
            using var stream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            foreach (string prefix in zipPrefixes)
            {
                string dirPrefix = prefix + "/";
                bool hasDir = false;
                bool hasFile = false;
                foreach (ZipArchiveEntry item in zip.Entries)
                {
                    string normalized = item.FullName.Replace('\\', '/');
                    if (normalized.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase)) hasDir = true;
                    else if (!normalized.EndsWith('/') && string.Equals(normalized, prefix, StringComparison.OrdinalIgnoreCase)) hasFile = true;
                }
                if (!hasDir || hasFile) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool TryValidLeafName(string entry, out string leafName)
    {
        leafName = "";
        if (!HasValidEntrySegments(entry)) return false;
        string[] parts = entry.Split('/');
        string leaf = parts[^1];
        if (leaf.EndsWith('.') || leaf.EndsWith(' ')) return false;
        int firstDot = leaf.IndexOf('.');
        string stem = (firstDot >= 0 ? leaf[..firstDot] : leaf).TrimEnd(' ');
        if (ReservedDeviceNames.Contains(stem)) return false;
        leafName = leaf;
        return true;
    }

    private static void CopyZoneIdentifier(string archivePath, string targetPath)
    {
        try
        {
            string sourceAds = archivePath + ":Zone.Identifier";
            if (!File.Exists(sourceAds)) return;
            byte[] zone = File.ReadAllBytes(sourceAds);
            File.WriteAllBytes(targetPath + ":Zone.Identifier", zone);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
        }
    }

    private static void ApplyEntryTimestamp(ZipArchiveEntry entry, string targetPath)
    {
        try
        {
            DateTime utc = entry.LastWriteTime.UtcDateTime;
            if (utc.Year is >= 1980 and <= 2100) File.SetLastWriteTimeUtc(targetPath, utc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
        }
    }

    private static void DeleteStageDirectory(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return;
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                try
                {
                    FileAttributes attrs = File.GetAttributes(file);
                    if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                    if ((attrs & FileAttributes.ReadOnly) != 0) File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                    File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
            Directory.Delete(dir, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
