using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace NaxExplorer.Core;

public sealed record ArchiveItem(string RelativePath, bool IsDirectory, long Size, DateTime ModifiedUtc);

public sealed record StagedArchiveTransfer(bool Succeeded, string? StageDirectory, IReadOnlyList<string> ItemPaths, string? ErrorMessage);

/// <summary>
/// Virtual in-pane browser for archives handled by installed WinRAR (UnRAR.exe / Rar.exe) or 7-Zip (7z.exe).
/// Parses the full archive listing once per file timestamp/size and caches it in memory so navigating subfolders
/// inside .rar, .7z, .tar, .iso, etc. is instant without depending on Windows Explorer.
/// </summary>
public static partial class ArchiveBrowser
{
    private const int CacheLimit = 16;
    private static readonly Lock CacheLock = new();
    private static readonly LinkedList<(string Key, List<ArchiveItem> Items)> CacheOrder = new();
    private static readonly Dictionary<string, LinkedListNode<(string Key, List<ArchiveItem> Items)>> CacheMap = new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> RarExtensions = new(StringComparer.OrdinalIgnoreCase) { ".rar" };
    private static readonly HashSet<string> SevenZipBrowseExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".7z", ".rar", ".tar", ".gz", ".tgz", ".bz2", ".xz", ".iso", ".cab", ".wim",
    };

    private static int _codePagesRegistered;

    public static string DefaultTempRoot => Path.Combine(Path.GetTempPath(), "Nax-Explorer", "archive-open");

    /// <summary>Builds a virtual archive location: "archive:C:\path\file.rar" or "archive:C:\path\file.rar|sub\dir".</summary>
    public static string Location(string archivePath, string innerPath = "")
    {
        string normalizedArchive = archivePath.TrimEnd('\\', '/');
        string normalizedInner = NormalizeInner(innerPath);
        return normalizedInner.Length == 0
            ? PathTools.ArchivePrefix + normalizedArchive
            : PathTools.ArchivePrefix + normalizedArchive + "|" + normalizedInner;
    }

    /// <summary>Splits an "archive:" location into its backing archive file path and normalized inner path.</summary>
    public static bool TrySplit(string location, out string archivePath, out string innerPath)
    {
        archivePath = "";
        innerPath = "";
        if (!PathTools.IsArchivePlace(location)) return false;
        string rest = location[PathTools.ArchivePrefix.Length..];
        int bar = rest.IndexOf('|');
        if (bar < 0)
        {
            archivePath = rest.TrimEnd('\\', '/');
            return archivePath.Length > 0;
        }
        archivePath = rest[..bar].TrimEnd('\\', '/');
        innerPath = NormalizeInner(rest[(bar + 1)..]);
        return archivePath.Length > 0;
    }

    public static bool IsEntry(string location) => TrySplit(location, out _, out string inner) && inner.Length > 0;

    /// <summary>
    /// True when <paramref name="path"/> can be opened directly inside a Nax Explorer pane using the active archive
    /// engine (WinRAR's UnRAR/Rar for .rar, or 7-Zip for .7z/.rar/.tar/.gz/.iso/.cab/.wim). ZIP files continue to use
    /// CompressedFolders unless opened through 7-Zip/WinRAR tools.
    /// </summary>
    public static bool CanBrowse(string path, ArchiveEngineKind kind, ArchiveEngineAvailability? availability = null)
    {
        if (string.IsNullOrWhiteSpace(path) || PathTools.IsShellPlace(path) || PathTools.IsArchivePlace(path)) return false;
        string ext = Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext)) return false;
        ArchiveEngineAvailability detected = availability ?? ArchiveEngine.Detect();
        if (kind == ArchiveEngineKind.WinRar && detected.HasWinRar)
        {
            if (RarExtensions.Contains(ext) && FindUnRar(detected.WinRarExecutable) is not null) return true;
            if (SevenZipBrowseExtensions.Contains(ext) && detected.HasSevenZip) return true;
            return false;
        }
        if (kind == ArchiveEngineKind.SevenZip && detected.HasSevenZip)
            return SevenZipBrowseExtensions.Contains(ext);
        return false;
    }

    public static string? FindUnRar(string? winRarExecutable)
    {
        if (string.IsNullOrWhiteSpace(winRarExecutable)) return null;
        string? dir = Path.GetDirectoryName(winRarExecutable);
        if (string.IsNullOrEmpty(dir)) return null;
        string unrar = Path.Combine(dir, "UnRAR.exe");
        if (File.Exists(unrar)) return unrar;
        string rar = Path.Combine(dir, "Rar.exe");
        return File.Exists(rar) ? rar : null;
    }

    /// <summary>Lists immediate child folders and files of a virtual archive location.</summary>
    public static List<FileEntry> ReadDirectory(
        string location,
        ArchiveEngineKind kind,
        ArchiveEngineAvailability? availability = null,
        CancellationToken token = default)
    {
        if (!TrySplit(location, out string archivePath, out string innerPath))
            throw new ArgumentException("Not an archive location.", nameof(location));
        if (!File.Exists(archivePath))
            throw new FileNotFoundException("Archive file was not found.", archivePath);

        List<ArchiveItem> all = GetCachedItems(archivePath, kind, availability ?? ArchiveEngine.Detect(), token);
        return BuildDirectoryEntries(archivePath, innerPath, all);
    }

    internal static List<FileEntry> BuildDirectoryEntries(string archivePath, string innerPath, IReadOnlyList<ArchiveItem> all)
    {
        string prefix = innerPath.Length == 0 ? "" : innerPath + "\\";
        var folders = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        var files = new List<FileEntry>();

        foreach (ArchiveItem item in all)
        {
            string rel = NormalizeInner(item.RelativePath);
            if (rel.Length == 0) continue;
            if (prefix.Length > 0)
            {
                if (!rel.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                rel = rel[prefix.Length..];
                if (rel.Length == 0) continue;
            }
            int slash = rel.IndexOf('\\');
            if (slash >= 0)
            {
                string folderName = rel[..slash];
                if (folderName.Length > 0 && !folders.ContainsKey(folderName))
                    folders[folderName] = item.ModifiedUtc;
                continue;
            }
            if (item.IsDirectory)
            {
                folders[rel] = item.ModifiedUtc;
                continue;
            }
            string childInner = prefix + rel;
            files.Add(new FileEntry
            {
                Name = rel,
                FullPath = Location(archivePath, childInner),
                Kind = EntryKind.File,
                Size = item.Size,
                ModifiedUtc = item.ModifiedUtc,
                CreatedUtc = item.ModifiedUtc,
                Attributes = FileAttributes.ReadOnly,
            });
        }

        var result = new List<FileEntry>(folders.Count + files.Count);
        foreach (KeyValuePair<string, DateTime> folder in folders)
        {
            string childInner = prefix + folder.Key;
            result.Add(new FileEntry
            {
                Name = folder.Key,
                FullPath = Location(archivePath, childInner),
                Kind = EntryKind.Folder,
                Size = 0,
                ModifiedUtc = folder.Value,
                CreatedUtc = folder.Value,
                Attributes = FileAttributes.Directory,
            });
        }
        result.AddRange(files);
        return result;
    }

    /// <summary>
    /// Extracts a single file entry from an archive into a unique read-only temp path so it can be opened in the
    /// built-in image viewer or its default Windows application without locking the source archive.
    /// </summary>
    public static async Task<ArchiveOperationResult> StageEntryForOpenAsync(
        string entryLocation,
        ArchiveEngineKind kind,
        ArchiveEngineAvailability? availability = null,
        string? tempRoot = null,
        CancellationToken token = default)
    {
        if (!TrySplit(entryLocation, out string archivePath, out string innerPath) || innerPath.Length == 0)
            return new(false, null, "Not an archive entry.");
        if (!File.Exists(archivePath))
            return new(false, null, "Archive file was not found.");

        string leafName = Path.GetFileName(innerPath);
        if (string.IsNullOrWhiteSpace(leafName) || !IsSafeLeafName(leafName))
            return new(false, null, "Archive entry has an unsafe filename.");

        string root = tempRoot ?? DefaultTempRoot;
        string stageDir = Path.Combine(root, Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(stageDir);

        ArchiveEngineAvailability detected = availability ?? ArchiveEngine.Detect();
        ArchiveOperationResult extracted = await ExtractSpecificAsync(archivePath, [innerPath], stageDir, flatten: true, kind, detected, token);
        if (!extracted.Succeeded)
        {
            TryDeleteDirectory(stageDir);
            return new(false, null, extracted.ErrorMessage ?? "Could not extract archive entry.");
        }

        string stagedFile = Path.Combine(stageDir, leafName);
        if (!File.Exists(stagedFile))
        {
            // Fallback: find the single extracted file if case differed.
            stagedFile = Directory.EnumerateFiles(stageDir).FirstOrDefault() ?? "";
            if (stagedFile.Length == 0)
            {
                TryDeleteDirectory(stageDir);
                return new(false, null, "Archive entry was not extracted.");
            }
        }

        PropagateZoneIdentifier(archivePath, stagedFile);
        try { File.SetAttributes(stagedFile, FileAttributes.ReadOnly); } catch { }
        return new(true, stagedFile, null);
    }

    /// <summary>
    /// Extracts one or more selected archive entries into a unique temporary staging directory so the caller can hand
    /// the staged leaf files and folders directly to Windows IFileOperation (preserving conflict confirmation, UAC
    /// elevation for protected folders like Program Files, and stripping ancestor archive subfolders).
    /// </summary>
    public static async Task<StagedArchiveTransfer> StageEntriesForTransferAsync(
        IReadOnlyList<string> entryLocations,
        ArchiveEngineKind kind,
        ArchiveEngineAvailability? availability = null,
        string? tempRoot = null,
        CancellationToken token = default)
    {
        if (entryLocations.Count == 0) return new(false, null, [], "No items selected.");
        if (!TrySplit(entryLocations[0], out string archivePath, out _))
            return new(false, null, [], "Not an archive location.");
        if (!File.Exists(archivePath))
            return new(false, null, [], "Archive file was not found.");

        var innerPaths = new List<string>(entryLocations.Count);
        foreach (string loc in entryLocations)
        {
            if (TrySplit(loc, out string a, out string inner)
                && PathTools.SameLocation(a, archivePath)
                && inner.Length > 0)
            {
                innerPaths.Add(inner);
            }
        }

        string root = tempRoot ?? DefaultTempRoot;
        string stageDir = Path.Combine(root, Guid.NewGuid().ToString("N")[..12]);
        string fullStageDir = Path.GetFullPath(stageDir);
        string stagePrefix = fullStageDir.EndsWith(Path.DirectorySeparatorChar)
            ? fullStageDir
            : fullStageDir + Path.DirectorySeparatorChar;

        foreach (string inner in innerPaths)
        {
            string candidate = Path.GetFullPath(Path.Combine(fullStageDir, inner));
            if (!candidate.StartsWith(stagePrefix, StringComparison.OrdinalIgnoreCase))
                return new(false, null, [], "Archive entry has an unsafe path.");
        }

        Directory.CreateDirectory(fullStageDir);
        ArchiveEngineAvailability detected = availability ?? ArchiveEngine.Detect();
        ArchiveOperationResult extracted = innerPaths.Count > 0
            ? await ExtractSpecificAsync(archivePath, innerPaths, fullStageDir, flatten: false, kind, detected, token)
            : await ArchiveEngine.ExtractAsync(archivePath, fullStageDir, kind, detected, token);

        if (!extracted.Succeeded)
        {
            TryDeleteDirectory(fullStageDir);
            return new(false, null, [], extracted.ErrorMessage ?? "Could not extract archive entries.");
        }

        var stagedItems = new List<string>(innerPaths.Count > 0 ? innerPaths.Count : 8);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (innerPaths.Count > 0)
        {
            foreach (string inner in innerPaths)
            {
                string candidate = Path.GetFullPath(Path.Combine(fullStageDir, inner));
                if (!candidate.StartsWith(stagePrefix, StringComparison.OrdinalIgnoreCase)) continue;
                if ((File.Exists(candidate) || Directory.Exists(candidate)) && seen.Add(candidate))
                    stagedItems.Add(candidate);
            }
        }
        else
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(fullStageDir))
            {
                if (seen.Add(entry)) stagedItems.Add(entry);
            }
        }

        if (stagedItems.Count == 0)
        {
            TryDeleteDirectory(fullStageDir);
            return new(false, null, [], "Archive entries were not extracted.");
        }

        PropagateZoneIdentifierRecursive(archivePath, stagedItems);
        return new(true, fullStageDir, stagedItems, null);
    }

    /// <summary>Deletes a temporary staging directory created by <see cref="StageEntriesForTransferAsync"/>.</summary>
    public static void CleanupStageDirectory(string? stageDirectory)
    {
        if (!string.IsNullOrWhiteSpace(stageDirectory) && Directory.Exists(stageDirectory))
            TryDeleteDirectory(stageDirectory);
    }

    /// <summary>Extracts one or more archive entries (files or subfolders) into <paramref name="destinationDirectory"/> without silent overwrites.</summary>
    public static async Task<ArchiveOperationResult> ExtractEntriesAsync(
        IReadOnlyList<string> entryLocations,
        string destinationDirectory,
        ArchiveEngineKind kind,
        ArchiveEngineAvailability? availability = null,
        CancellationToken token = default)
    {
        if (entryLocations.Count == 0) return new(false, null, "No items selected.");
        if (!TrySplit(entryLocations[0], out string archivePath, out _))
            return new(false, null, "Not an archive location.");

        var innerPaths = new List<string>(entryLocations.Count);
        foreach (string loc in entryLocations)
        {
            if (TrySplit(loc, out string a, out string inner)
                && PathTools.SameLocation(a, archivePath)
                && inner.Length > 0)
            {
                innerPaths.Add(inner);
            }
        }
        if (innerPaths.Count == 0)
            return await ArchiveEngine.ExtractAsync(archivePath, destinationDirectory, kind, availability, token);

        Directory.CreateDirectory(destinationDirectory);
        return await ExtractSpecificAsync(archivePath, innerPaths, destinationDirectory, flatten: false, kind, availability ?? ArchiveEngine.Detect(), token);
    }

    private static async Task<ArchiveOperationResult> ExtractSpecificAsync(
        string archivePath,
        IReadOnlyList<string> innerPaths,
        string destinationDirectory,
        bool flatten,
        ArchiveEngineKind kind,
        ArchiveEngineAvailability detected,
        CancellationToken token)
    {
        string ext = Path.GetExtension(archivePath);
        string outputDir = ArchiveEngine.FormatOutputDirectory(destinationDirectory);

        if (RarExtensions.Contains(ext) && FindUnRar(detected.WinRarExecutable) is { } unrar)
        {
            // -or auto-renames collisions instead of silently overwriting existing files; -p- never hangs on passwords.
            // -op<dir> avoids passing a trailing backslash through ProcessStartInfo.ArgumentList (which doubles it when quoted).
            var args = new List<string> { flatten ? "e" : "x", "-or", "-p-", $"-op{outputDir}", archivePath };
            args.AddRange(innerPaths);
            (ArchiveOperationResult res, int exitCode) = await RunProcessWithCodeAsync(unrar, args, destinationDirectory, oemEncoding: true, token);
            // Exit code 11 = wrong/missing password: let WinRAR's GUI prompt for the password interactively.
            if (!res.Succeeded && exitCode == 11 && detected.HasWinRar)
            {
                var guiArgs = new List<string> { flatten ? "e" : "x", "-or", $"-op{outputDir}", archivePath };
                guiArgs.AddRange(innerPaths);
                (res, _) = await RunProcessWithCodeAsync(detected.WinRarExecutable!, guiArgs, destinationDirectory, oemEncoding: true, token);
            }
            return res;
        }

        if (detected.HasSevenZip)
        {
            var args = new List<string> { flatten ? "e" : "x", "-aou", "-p", $"-o{outputDir}", archivePath };
            args.AddRange(innerPaths);
            return await RunProcessOutputAsync(detected.SevenZipExecutable!, args, destinationDirectory, oemEncoding: false, token);
        }

        if (detected.HasWinRar)
        {
            var args = new List<string> { flatten ? "e" : "x", "-or", "-p-", "-ibck", $"-op{outputDir}", archivePath };
            args.AddRange(innerPaths);
            return await RunProcessOutputAsync(detected.WinRarExecutable!, args, destinationDirectory, oemEncoding: true, token);
        }

        return new(false, null, "No archive engine is available to extract this archive.");
    }

    private static List<ArchiveItem> GetCachedItems(string archivePath, ArchiveEngineKind kind, ArchiveEngineAvailability detected, CancellationToken token)
    {
        var fi = new FileInfo(archivePath);
        string cacheKey = $"{archivePath}|{fi.LastWriteTimeUtc.Ticks}|{fi.Length}|{(int)kind}";
        lock (CacheLock)
        {
            if (CacheMap.TryGetValue(cacheKey, out var existing))
            {
                CacheOrder.Remove(existing);
                CacheOrder.AddFirst(existing);
                return existing.Value.Items;
            }
        }

        List<ArchiveItem> parsed = ParseArchive(archivePath, kind, detected, token);
        lock (CacheLock)
        {
            if (!CacheMap.ContainsKey(cacheKey))
            {
                var node = CacheOrder.AddFirst((cacheKey, parsed));
                CacheMap[cacheKey] = node;
                while (CacheOrder.Count > CacheLimit)
                {
                    CacheMap.Remove(CacheOrder.Last!.Value.Key);
                    CacheOrder.RemoveLast();
                }
            }
        }
        return parsed;
    }

    private static List<ArchiveItem> ParseArchive(string archivePath, ArchiveEngineKind kind, ArchiveEngineAvailability detected, CancellationToken token)
    {
        string ext = Path.GetExtension(archivePath);
        if ((kind == ArchiveEngineKind.WinRar || !detected.HasSevenZip)
            && RarExtensions.Contains(ext)
            && FindUnRar(detected.WinRarExecutable) is { } unrar)
        {
            string output = RunAndCaptureStdout(unrar, ["vt", "-c-", "-p-", archivePath], oemEncoding: true, token);
            return ParseUnRarTechnicalOutput(output);
        }

        if (detected.HasSevenZip)
        {
            string output = RunAndCaptureStdout(detected.SevenZipExecutable!, ["l", "-slt", "-ba", "-p", "-sccUTF-8", archivePath], oemEncoding: false, token);
            return ParseSevenZipTechnicalOutput(output);
        }

        throw new InvalidOperationException("No archive listing tool is installed for this format.");
    }

    /// <summary>
    /// Language-independent parser for UnRAR.exe / Rar.exe "vt" output. Matches "Name:" headers, "D"/"d" inside the
    /// RAR attribute flags, ISO timestamps (YYYY-MM-DD HH:MM:SS), and the first pure-integer size value per block.
    /// </summary>
    public static List<ArchiveItem> ParseUnRarTechnicalOutput(string output)
    {
        var items = new List<ArchiveItem>();
        string? name = null;
        long size = 0;
        bool hasSize = false;
        bool isDir = false;
        DateTime modified = DateTime.MinValue;

        void Flush()
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            items.Add(new ArchiveItem(NormalizeInner(name), isDir, isDir ? 0 : size, modified));
            name = null;
            size = 0;
            hasSize = false;
            isDir = false;
            modified = DateTime.MinValue;
        }

        using var reader = new StringReader(output);
        while (reader.ReadLine() is { } line)
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                Flush();
                continue;
            }
            int colon = trimmed.IndexOf(':');
            if (colon <= 0) continue;
            string key = trimmed[..colon].Trim();
            string value = trimmed[(colon + 1)..].Trim();

            if (string.Equals(key, "Name", StringComparison.OrdinalIgnoreCase))
            {
                Flush();
                name = value;
                continue;
            }
            if (name is null) continue;

            if (key.StartsWith("Attrib", StringComparison.OrdinalIgnoreCase))
            {
                if (value.Contains('D') || value.StartsWith('d')) isDir = true;
                continue;
            }
            if (modified == DateTime.MinValue && IsoTimestampRegex().Match(value) is { Success: true } m
                && DateTime.TryParseExact(m.Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out DateTime parsedTime))
            {
                modified = parsedTime.ToUniversalTime();
                continue;
            }
            if (!hasSize && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedSize) && parsedSize >= 0)
            {
                size = parsedSize;
                hasSize = true;
            }
        }
        Flush();
        return items;
    }

    /// <summary>Parser for 7z.exe "l -slt -ba -sccUTF-8" output.</summary>
    public static List<ArchiveItem> ParseSevenZipTechnicalOutput(string output)
    {
        var items = new List<ArchiveItem>();
        string? path = null;
        long size = 0;
        bool isDir = false;
        DateTime modified = DateTime.MinValue;

        void Flush()
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            items.Add(new ArchiveItem(NormalizeInner(path), isDir, isDir ? 0 : size, modified));
            path = null;
            size = 0;
            isDir = false;
            modified = DateTime.MinValue;
        }

        using var reader = new StringReader(output);
        while (reader.ReadLine() is { } line)
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                Flush();
                continue;
            }
            int eq = trimmed.IndexOf(" = ", StringComparison.Ordinal);
            if (eq <= 0) continue;
            string key = trimmed[..eq].Trim();
            string value = trimmed[(eq + 3)..].Trim();
            if (string.Equals(key, "Path", StringComparison.OrdinalIgnoreCase))
            {
                Flush();
                path = value;
            }
            else if (string.Equals(key, "Folder", StringComparison.OrdinalIgnoreCase))
            {
                isDir = value == "+";
            }
            else if (string.Equals(key, "Attributes", StringComparison.OrdinalIgnoreCase) && value.StartsWith('D'))
            {
                isDir = true;
            }
            else if (string.Equals(key, "Size", StringComparison.OrdinalIgnoreCase) && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long s))
            {
                size = Math.Max(0, s);
            }
            else if (string.Equals(key, "Modified", StringComparison.OrdinalIgnoreCase)
                && IsoTimestampRegex().Match(value) is { Success: true } m
                && DateTime.TryParseExact(m.Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out DateTime t))
            {
                modified = t.ToUniversalTime();
            }
        }
        Flush();
        return items;
    }

    public static void CleanupStagedFiles(string? tempRoot = null, TimeSpan? maxAge = null)
    {
        string root = tempRoot ?? DefaultTempRoot;
        if (!Directory.Exists(root)) return;
        DateTime cutoff = DateTime.UtcNow - (maxAge ?? TimeSpan.FromHours(12));
        foreach (string dir in Directory.EnumerateDirectories(root))
        {
            try
            {
                if (Directory.GetLastWriteTimeUtc(dir) < cutoff)
                    TryDeleteDirectory(dir);
            }
            catch { }
        }
    }

    private static string RunAndCaptureStdout(string executable, IReadOnlyList<string> arguments, bool oemEncoding, CancellationToken token)
    {
        Process? process = null;
        try
        {
            Encoding encoding = oemEncoding ? GetOemEncoding() : new UTF8Encoding(false);
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = encoding,
                StandardErrorEncoding = encoding,
            };
            foreach (string arg in arguments) start.ArgumentList.Add(arg);
            process = Process.Start(start) ?? throw new IOException("Could not start archive tool.");
            process.StandardInput.Close();
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(token);
            string stdout = process.StandardOutput.ReadToEndAsync(token).GetAwaiter().GetResult();
            process.WaitForExitAsync(token).GetAwaiter().GetResult();
            string stderr = stderrTask.GetAwaiter().GetResult().Trim();
            if (process.ExitCode != 0 && string.IsNullOrWhiteSpace(stdout))
                throw new IOException(string.IsNullOrEmpty(stderr) ? $"Archive tool exited with code {process.ExitCode}." : stderr);
            return stdout;
        }
        catch (OperationCanceledException)
        {
            try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static async Task<ArchiveOperationResult> RunProcessOutputAsync(string executable, IReadOnlyList<string> arguments, string outputPath, bool oemEncoding, CancellationToken token)
    {
        (ArchiveOperationResult res, _) = await RunProcessWithCodeAsync(executable, arguments, outputPath, oemEncoding, token);
        return res;
    }

    private static async Task<(ArchiveOperationResult Result, int ExitCode)> RunProcessWithCodeAsync(string executable, IReadOnlyList<string> arguments, string outputPath, bool oemEncoding, CancellationToken token)
    {
        Process? process = null;
        try
        {
            Encoding encoding = oemEncoding ? GetOemEncoding() : new UTF8Encoding(false);
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = encoding,
                StandardErrorEncoding = encoding,
            };
            foreach (string arg in arguments) start.ArgumentList.Add(arg);
            process = Process.Start(start);
            if (process is null) return (new(false, null, "Could not start archive tool."), -1);
            process.StandardInput.Close();
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(token);
            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);
            string stderr = (await stderrTask).Trim();
            string stdout = (await stdoutTask).Trim();
            if (process.ExitCode == 0)
                return (new(true, outputPath, null), 0);
            string detail = !string.IsNullOrEmpty(stderr) ? stderr : !string.IsNullOrEmpty(stdout) ? stdout : $"Archive tool exited with code {process.ExitCode}.";
            // Keep InfoBar message compact (last 2 non-empty lines).
            string[] lines = detail.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            string compact = lines.Length > 2 ? string.Join(" ", lines[^2..]) : string.Join(" ", lines);
            return (new(false, null, compact), process.ExitCode);
        }
        catch (OperationCanceledException)
        {
            try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); } catch { }
            return (new(false, null, "Operation cancelled."), -1);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            return (new(false, null, ex.Message), -1);
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static Encoding GetOemEncoding()
    {
        if (Interlocked.Exchange(ref _codePagesRegistered, 1) == 0)
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        try
        {
            return Encoding.GetEncoding((int)GetOEMCP());
        }
        catch
        {
            return Encoding.UTF8;
        }
    }

    private static string NormalizeInner(string inner) =>
        inner.Replace('/', '\\').Trim('\\');

    private static bool IsSafeLeafName(string name) =>
        NameRules.Check(name) == NameProblem.None;

    private static void PropagateZoneIdentifier(string sourceArchive, string targetFile)
    {
        try
        {
            string sourceAds = sourceArchive + ":Zone.Identifier";
            if (!File.Exists(sourceAds)) return;
            File.WriteAllText(targetFile + ":Zone.Identifier", File.ReadAllText(sourceAds));
        }
        catch { }
    }

    private static void PropagateZoneIdentifierRecursive(string sourceArchive, IReadOnlyList<string> stagedItems)
    {
        try
        {
            string sourceAds = sourceArchive + ":Zone.Identifier";
            if (!File.Exists(sourceAds)) return;
            string adsContent = File.ReadAllText(sourceAds);
            foreach (string item in stagedItems)
            {
                if (File.Exists(item))
                {
                    try { File.WriteAllText(item + ":Zone.Identifier", adsContent); } catch { }
                }
                else if (Directory.Exists(item))
                {
                    foreach (string file in Directory.EnumerateFiles(item, "*", SearchOption.AllDirectories))
                        try { File.WriteAllText(file + ":Zone.Identifier", adsContent); } catch { }
                }
            }
        }
        catch { }
    }

    private static void TryDeleteDirectory(string dir)
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
            Directory.Delete(dir, recursive: true);
        }
        catch { }
    }

    [GeneratedRegex(@"\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}")]
    private static partial Regex IsoTimestampRegex();

    [DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();
}
