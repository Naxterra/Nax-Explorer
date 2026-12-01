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
        if (!TryValidLeafName(entry, out string leafName)) return false;

        string root = string.IsNullOrWhiteSpace(tempRoot) ? DefaultTempRoot : tempRoot;
        string? stageDir = null;
        try
        {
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
                source.CopyTo(destination);
            }

            CopyZoneIdentifier(archive, target);
            ApplyEntryTimestamp(match, target);
            File.SetAttributes(target, FileAttributes.ReadOnly);
            stagedPath = target;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            if (stageDir is not null) DeleteStageDirectory(stageDir);
            return false;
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

    private static bool TryValidLeafName(string entry, out string leafName)
    {
        leafName = "";
        string[] parts = entry.Split('/');
        if (parts.Length == 0) return false;
        char[] invalid = Path.GetInvalidFileNameChars();
        foreach (string part in parts)
        {
            if (part.Length == 0 || part is "." or ".." || part.Contains(':') || part.IndexOfAny(invalid) >= 0) return false;
        }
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
