using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Microsoft.Win32;

namespace NaxExplorer.Core;

public enum ArchiveEngineKind
{
    Windows = 0,
    SevenZip = 1,
    WinRar = 2,
}

public sealed record ArchiveEngineAvailability(
    string? SevenZipExecutable,
    string? WinRarExecutable)
{
    public bool HasSevenZip => !string.IsNullOrEmpty(SevenZipExecutable);
    public bool HasWinRar => !string.IsNullOrEmpty(WinRarExecutable);
}

public sealed record ArchiveOperationResult(bool Succeeded, string? OutputPath, string? ErrorMessage);

public sealed record ArchiveProgress(double Share, string? CurrentItem);

/// <summary>
/// Pluggable archive engine supporting Windows built-in ZIP, an installed 7-Zip, or an installed licensed WinRAR.
/// External tools are auto-detected on the local machine; no third-party binaries or license keys are bundled.
/// </summary>
public static class ArchiveEngine
{
    private static readonly HashSet<string> WindowsExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip",
    };

    private static readonly HashSet<string> SevenZipExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".7z", ".zip", ".rar", ".tar", ".gz", ".tgz", ".bz2", ".xz", ".iso", ".cab", ".wim",
    };

    private static readonly HashSet<string> WinRarExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".rar", ".zip", ".7z", ".tar", ".gz", ".tgz", ".bz2", ".xz", ".iso", ".cab",
    };

    public static ArchiveEngineKind ParseKind(string? setting) => setting?.Trim().ToLowerInvariant() switch
    {
        "7zip" => ArchiveEngineKind.SevenZip,
        "winrar" => ArchiveEngineKind.WinRar,
        _ => ArchiveEngineKind.Windows,
    };

    public static string ToSettingValue(ArchiveEngineKind kind) => kind switch
    {
        ArchiveEngineKind.SevenZip => "7zip",
        ArchiveEngineKind.WinRar => "winrar",
        _ => "windows",
    };

    /// <summary>Detects installed 7-Zip and WinRAR executables on the local PC without running them.</summary>
    public static ArchiveEngineAvailability Detect(string? customSevenZipPath = null, string? customWinRarPath = null) =>
        new(FindSevenZip(customSevenZipPath), FindWinRar(customWinRarPath));

    /// <summary>
    /// Resolves the active archive engine from user settings and local tool availability. Falls back to Windows
    /// built-in ZIP when a chosen external engine is not installed.
    /// </summary>
    public static ArchiveEngineKind ResolveActive(AppSettings settings, ArchiveEngineAvailability? availability = null)
    {
        ArchiveEngineAvailability detected = availability ?? Detect(settings.SevenZipPath, settings.WinRarPath);
        if (string.IsNullOrWhiteSpace(settings.ArchiveEngine))
        {
            if (detected.HasWinRar) return ArchiveEngineKind.WinRar;
            if (detected.HasSevenZip) return ArchiveEngineKind.SevenZip;
            return ArchiveEngineKind.Windows;
        }
        return ParseKind(settings.ArchiveEngine) switch
        {
            ArchiveEngineKind.WinRar when detected.HasWinRar => ArchiveEngineKind.WinRar,
            ArchiveEngineKind.SevenZip when detected.HasSevenZip => ArchiveEngineKind.SevenZip,
            _ => ArchiveEngineKind.Windows,
        };
    }

    public static bool IsSupportedArchive(string path, ArchiveEngineKind kind)
    {
        string ext = Path.GetExtension(PathTools.ParsingName(path));
        if (string.IsNullOrEmpty(ext)) return false;
        return kind switch
        {
            ArchiveEngineKind.WinRar => WinRarExtensions.Contains(ext),
            ArchiveEngineKind.SevenZip => SevenZipExtensions.Contains(ext),
            _ => WindowsExtensions.Contains(ext),
        };
    }

    public static string DefaultArchiveExtension(ArchiveEngineKind kind) => kind switch
    {
        ArchiveEngineKind.WinRar => ".rar",
        ArchiveEngineKind.SevenZip => ".7z",
        _ => ".zip",
    };

    public static string? FindWinRar(string? customPath = null)
    {
        foreach (string? candidate in WinRarCandidates(customPath))
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    public static string? FindSevenZip(string? customPath = null)
    {
        foreach (string? candidate in SevenZipCandidates(customPath))
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    internal static string? FindRar(string? winRarExecutable)
    {
        if (string.IsNullOrWhiteSpace(winRarExecutable)) return null;
        string? dir = Path.GetDirectoryName(winRarExecutable);
        if (string.IsNullOrEmpty(dir)) return null;
        string rar = Path.Combine(dir, "Rar.exe");
        return File.Exists(rar) ? rar : null;
    }

    private static IEnumerable<string?> WinRarCandidates(string? customPath)
    {
        yield return customPath;
        yield return ReadRegistryDefault(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\App Paths\WinRAR.exe");
        yield return ReadRegistryDefault(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\WinRAR.exe");
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrEmpty(pf)) yield return Path.Combine(pf, "WinRAR", "WinRAR.exe");
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrEmpty(pf86)) yield return Path.Combine(pf86, "WinRAR", "WinRAR.exe");
    }

    private static IEnumerable<string?> SevenZipCandidates(string? customPath)
    {
        yield return customPath;
        if (ReadRegistryValue(Registry.LocalMachine, @"SOFTWARE\7-Zip", "Path64") is { } path64)
            yield return Path.Combine(path64, "7z.exe");
        if (ReadRegistryValue(Registry.LocalMachine, @"SOFTWARE\7-Zip", "Path") is { } path)
            yield return Path.Combine(path, "7z.exe");
        if (ReadRegistryValue(Registry.CurrentUser, @"Software\7-Zip", "Path64") is { } userPath64)
            yield return Path.Combine(userPath64, "7z.exe");
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrEmpty(pf)) yield return Path.Combine(pf, "7-Zip", "7z.exe");
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrEmpty(pf86)) yield return Path.Combine(pf86, "7-Zip", "7z.exe");
    }

    private static string? ReadRegistryDefault(RegistryKey root, string subKey) => ReadRegistryValue(root, subKey, "");

    private static string? ReadRegistryValue(RegistryKey root, string subKey, string name)
    {
        try
        {
            using RegistryKey? key = root.OpenSubKey(subKey);
            return key?.GetValue(name) as string;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    /// <summary>Returns a non-colliding file path in <paramref name="directory"/> so compression never overwrites an existing archive.</summary>
    public static string UniqueArchivePath(string directory, string baseName, string extension)
    {
        string ext = string.IsNullOrEmpty(extension) ? "" : (extension.StartsWith('.') ? extension : "." + extension);
        string cleanBase = string.IsNullOrWhiteSpace(baseName) ? "Archive" : baseName;
        string first = Path.Combine(directory, cleanBase + ext);
        if (!File.Exists(first) && !Directory.Exists(first)) return first;
        for (int i = 2; i < 10_000; i++)
        {
            string candidate = Path.Combine(directory, $"{cleanBase} ({i}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
        return Path.Combine(directory, $"{cleanBase}-{Guid.NewGuid():N}{ext}");
    }

    /// <summary>Returns a non-colliding folder path in <paramref name="directory"/> for "Extract to folder".</summary>
    public static string UniqueFolderPath(string directory, string baseName)
    {
        string cleanBase = string.IsNullOrWhiteSpace(baseName) ? "Extracted" : baseName;
        string first = Path.Combine(directory, cleanBase);
        if (!Directory.Exists(first) && !File.Exists(first)) return first;
        for (int i = 2; i < 10_000; i++)
        {
            string candidate = Path.Combine(directory, $"{cleanBase} ({i})");
            if (!Directory.Exists(candidate) && !File.Exists(candidate)) return candidate;
        }
        return Path.Combine(directory, $"{cleanBase}-{Guid.NewGuid():N}");
    }

    /// <summary>
    /// Formats a destination directory for archive CLI switches (-op for WinRAR/UnRAR, -o for 7-Zip) without a
    /// trailing backslash on non-root folders. Passing a trailing backslash inside ProcessStartInfo.ArgumentList
    /// for a path containing spaces doubles the backslash before the closing quote, which WinRAR/UnRAR rejects
    /// with ERROR_INVALID_NAME on extended-length paths.
    /// </summary>
    internal static string FormatOutputDirectory(string destinationDirectory)
    {
        string full = Path.GetFullPath(destinationDirectory);
        string? root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            return root;
        return full.TrimEnd('\\', '/');
    }

    /// <summary>
    /// Extracts an archive to <paramref name="destinationDirectory"/> using the selected engine. Never overwrites
    /// existing files silently: UnRAR/WinRAR auto-rename collisions (-or), 7-Zip auto-renames collisions (-aou), and
    /// Windows ZIP extraction renames safely into a clean destination.
    /// </summary>
    public static async Task<ArchiveOperationResult> ExtractAsync(
        string archivePath,
        string destinationDirectory,
        ArchiveEngineKind kind,
        ArchiveEngineAvailability? availability = null,
        CancellationToken token = default,
        IProgress<ArchiveProgress>? progress = null)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
            return new(false, null, "Archive file was not found.");
        if (string.IsNullOrWhiteSpace(destinationDirectory))
            return new(false, null, "Destination folder is empty.");

        Directory.CreateDirectory(destinationDirectory);
        ArchiveEngineAvailability detected = availability ?? Detect();
        string outputDir = FormatOutputDirectory(destinationDirectory);

        if (kind == ArchiveEngineKind.WinRar && detected.HasWinRar)
        {
            if (string.Equals(Path.GetExtension(archivePath), ".rar", StringComparison.OrdinalIgnoreCase)
                && ArchiveBrowser.FindUnRar(detected.WinRarExecutable) is { } unrar)
            {
                (ArchiveOperationResult res, int exitCode) = await RunProcessWithProgressAsync(
                    unrar,
                    ["x", "-or", "-p-", $"-op{outputDir}", archivePath],
                    destinationDirectory,
                    oemEncoding: true,
                    progress,
                    token);
                // Exit code 11 = wrong/missing password: let WinRAR's GUI prompt for the password interactively.
                if (!res.Succeeded && exitCode == 11 && !token.IsCancellationRequested)
                {
                    (res, _) = await RunProcessWithProgressAsync(
                        detected.WinRarExecutable!,
                        ["x", "-or", $"-op{outputDir}", archivePath],
                        destinationDirectory,
                        oemEncoding: true,
                        progress: null,
                        token);
                }
                return res;
            }

            (ArchiveOperationResult winRarRes, _) = await RunProcessWithProgressAsync(
                detected.WinRarExecutable!,
                ["x", "-ibck", "-or", $"-op{outputDir}", archivePath],
                destinationDirectory,
                oemEncoding: true,
                progress: null,
                token);
            return winRarRes;
        }

        if (kind == ArchiveEngineKind.SevenZip && detected.HasSevenZip)
        {
            (ArchiveOperationResult sevenZipRes, _) = await RunProcessWithProgressAsync(
                detected.SevenZipExecutable!,
                ["x", "-aou", "-p", "-bsp1", $"-o{outputDir}", archivePath],
                destinationDirectory,
                oemEncoding: false,
                progress,
                token);
            return sevenZipRes;
        }

        return await Task.Run(() => ExtractZipBuiltIn(archivePath, destinationDirectory, progress, token), token);
    }

    /// <summary>
    /// Creates a new archive in <paramref name="destinationDirectory"/> containing <paramref name="sourcePaths"/>.
    /// Always picks a unique archive filename so an existing archive is never overwritten.
    /// </summary>
    public static async Task<ArchiveOperationResult> CompressAsync(
        IReadOnlyList<string> sourcePaths,
        string destinationDirectory,
        string baseName,
        string extension,
        ArchiveEngineKind kind,
        ArchiveEngineAvailability? availability = null,
        CancellationToken token = default,
        IProgress<ArchiveProgress>? progress = null)
    {
        if (sourcePaths.Count == 0)
            return new(false, null, "No items selected.");
        if (string.IsNullOrWhiteSpace(destinationDirectory) || !Directory.Exists(destinationDirectory))
            return new(false, null, "Destination folder was not found.");

        string archivePath = UniqueArchivePath(destinationDirectory, baseName, extension);
        ArchiveEngineAvailability detected = availability ?? Detect();

        if (kind == ArchiveEngineKind.WinRar && detected.HasWinRar)
        {
            bool isZip = string.Equals(extension, ".zip", StringComparison.OrdinalIgnoreCase)
                || string.Equals(extension, "zip", StringComparison.OrdinalIgnoreCase);
            ArchiveOperationResult res;
            if (!isZip && FindRar(detected.WinRarExecutable) is { } rar)
            {
                var args = new List<string> { "a", "-ep1", "-r", archivePath };
                args.AddRange(sourcePaths);
                (res, _) = await RunProcessWithProgressAsync(rar, args, archivePath, oemEncoding: true, progress, token);
            }
            else
            {
                var args = new List<string> { "a", "-ep1", "-r", "-ibck" };
                if (isZip) args.Add("-afzip");
                args.Add(archivePath);
                args.AddRange(sourcePaths);
                (res, _) = await RunProcessWithProgressAsync(detected.WinRarExecutable!, args, archivePath, oemEncoding: true, progress: null, token);
            }
            if (!res.Succeeded)
                CleanupPartialArchive(archivePath);
            return res;
        }

        if (kind == ArchiveEngineKind.SevenZip && detected.HasSevenZip)
        {
            var args = new List<string> { "a", "-bsp1", archivePath };
            args.AddRange(sourcePaths);
            (ArchiveOperationResult res, _) = await RunProcessWithProgressAsync(detected.SevenZipExecutable!, args, archivePath, oemEncoding: false, progress, token);
            if (!res.Succeeded)
                CleanupPartialArchive(archivePath);
            return res;
        }

        return await Task.Run(() => CompressZipBuiltIn(sourcePaths, archivePath, progress, token), token);
    }

    private static ArchiveOperationResult ExtractZipBuiltIn(string archivePath, string destinationDirectory, IProgress<ArchiveProgress>? progress, CancellationToken token)
    {
        try
        {
            string fullDest = Path.GetFullPath(destinationDirectory);
            if (!fullDest.EndsWith(Path.DirectorySeparatorChar)) fullDest += Path.DirectorySeparatorChar;
            using ZipArchive archive = ZipFile.OpenRead(archivePath);
            long totalBytes = 0;
            int totalFiles = 0;
            foreach (ZipArchiveEntry e in archive.Entries)
            {
                if (e.FullName.EndsWith('/') || e.FullName.EndsWith('\\')) continue;
                totalBytes += Math.Max(0L, e.Length);
                totalFiles++;
            }
            long doneBytes = 0;
            int doneFiles = 0;
            byte[] buffer = new byte[81920];
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                token.ThrowIfCancellationRequested();
                string relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
                if (string.IsNullOrEmpty(relative)) continue;
                string targetPath = Path.GetFullPath(Path.Combine(fullDest, relative));
                if (!targetPath.StartsWith(fullDest, StringComparison.OrdinalIgnoreCase))
                    continue; // Block Zip Slip path traversal.
                if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                {
                    Directory.CreateDirectory(targetPath);
                    continue;
                }
                if (Path.GetDirectoryName(targetPath) is { } parent) Directory.CreateDirectory(parent);
                string finalPath = (File.Exists(targetPath) || Directory.Exists(targetPath))
                    ? UniqueArchivePath(Path.GetDirectoryName(targetPath)!, Path.GetFileNameWithoutExtension(targetPath), Path.GetExtension(targetPath))
                    : targetPath;
                string displayName = Path.GetFileName(finalPath);
                progress?.Report(new ArchiveProgress(ComputeShare(doneBytes, totalBytes, doneFiles, totalFiles), displayName));
                bool completed = false;
                try
                {
                    using (Stream src = entry.Open())
                    using (var dst = new FileStream(finalPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer.Length))
                    {
                        int read;
                        while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            token.ThrowIfCancellationRequested();
                            dst.Write(buffer, 0, read);
                            doneBytes += read;
                            if (totalBytes > 0)
                                progress?.Report(new ArchiveProgress(ComputeShare(doneBytes, totalBytes, doneFiles, totalFiles), displayName));
                        }
                    }
                    try { File.SetLastWriteTimeUtc(finalPath, entry.LastWriteTime.UtcDateTime); } catch { }
                    completed = true;
                }
                finally
                {
                    if (!completed)
                        try { if (File.Exists(finalPath)) File.Delete(finalPath); } catch { }
                }
                doneFiles++;
                progress?.Report(new ArchiveProgress(ComputeShare(doneBytes, totalBytes, doneFiles, totalFiles), displayName));
            }
            return new(true, destinationDirectory, null);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException)
        {
            return new(false, null, ex.Message);
        }
    }

    private static ArchiveOperationResult CompressZipBuiltIn(IReadOnlyList<string> sourcePaths, string archivePath, IProgress<ArchiveProgress>? progress, CancellationToken token)
    {
        try
        {
            var filesToAdd = new List<(string SourcePath, string EntryName, long Length)>();
            var emptyDirs = new List<string>();
            long totalBytes = 0;
            foreach (string source in sourcePaths)
            {
                token.ThrowIfCancellationRequested();
                if (File.Exists(source))
                {
                    long len = TryGetFileLength(source);
                    filesToAdd.Add((source, Path.GetFileName(source), len));
                    totalBytes += len;
                }
                else if (Directory.Exists(source))
                {
                    string rootName = Path.GetFileName(source.TrimEnd('\\', '/'));
                    CollectDirectoryForZip(source, rootName, filesToAdd, emptyDirs, ref totalBytes, token);
                }
            }

            long doneBytes = 0;
            int doneFiles = 0;
            int totalFiles = filesToAdd.Count;
            byte[] buffer = new byte[81920];
            using (ZipArchive archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                foreach (string emptyDir in emptyDirs)
                {
                    token.ThrowIfCancellationRequested();
                    archive.CreateEntry(emptyDir);
                }
                foreach (var (sourceFile, entryName, _) in filesToAdd)
                {
                    token.ThrowIfCancellationRequested();
                    string displayName = Path.GetFileName(sourceFile);
                    progress?.Report(new ArchiveProgress(ComputeShare(doneBytes, totalBytes, doneFiles, totalFiles), displayName));
                    ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
                    try { entry.LastWriteTime = File.GetLastWriteTimeUtc(sourceFile); } catch { }
                    using (var src = new FileStream(sourceFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, buffer.Length))
                    using (Stream dst = entry.Open())
                    {
                        int read;
                        while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            token.ThrowIfCancellationRequested();
                            dst.Write(buffer, 0, read);
                            doneBytes += read;
                            if (totalBytes > 0)
                                progress?.Report(new ArchiveProgress(ComputeShare(doneBytes, totalBytes, doneFiles, totalFiles), displayName));
                        }
                    }
                    doneFiles++;
                    progress?.Report(new ArchiveProgress(ComputeShare(doneBytes, totalBytes, doneFiles, totalFiles), displayName));
                }
            }
            return new(true, archivePath, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            try { if (File.Exists(archivePath)) File.Delete(archivePath); } catch { }
            return new(false, null, ex.Message);
        }
    }

    private static void CollectDirectoryForZip(
        string directory,
        string prefix,
        List<(string SourcePath, string EntryName, long Length)> files,
        List<string> emptyDirs,
        ref long totalBytes,
        CancellationToken token)
    {
        bool any = false;
        foreach (string file in Directory.EnumerateFiles(directory))
        {
            token.ThrowIfCancellationRequested();
            any = true;
            long len = TryGetFileLength(file);
            files.Add((file, $"{prefix}/{Path.GetFileName(file)}", len));
            totalBytes += len;
        }
        foreach (string sub in Directory.EnumerateDirectories(directory))
        {
            token.ThrowIfCancellationRequested();
            any = true;
            // Never follow junctions or symlinks into external trees.
            if (CloudFiles.IsLink(sub, File.GetAttributes(sub))) continue;
            CollectDirectoryForZip(sub, $"{prefix}/{Path.GetFileName(sub)}", files, emptyDirs, ref totalBytes, token);
        }
        if (!any) emptyDirs.Add($"{prefix}/");
    }

    private static void CleanupPartialArchive(string archivePath)
    {
        try { if (File.Exists(archivePath)) File.Delete(archivePath); } catch { }
        try { if (File.Exists(archivePath + ".tmp")) File.Delete(archivePath + ".tmp"); } catch { }
    }

    private static long TryGetFileLength(string path)
    {
        try { return Math.Max(0L, new FileInfo(path).Length); }
        catch { return 0L; }
    }

    private static double ComputeShare(long doneBytes, long totalBytes, int doneFiles, int totalFiles)
    {
        if (totalBytes > 0) return Math.Clamp((double)doneBytes / totalBytes, 0.0, 1.0);
        if (totalFiles > 0) return Math.Clamp((double)doneFiles / totalFiles, 0.0, 1.0);
        return 0.0;
    }

    internal static async Task<(ArchiveOperationResult Result, int ExitCode)> RunProcessWithProgressAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string outputPath,
        bool oemEncoding,
        IProgress<ArchiveProgress>? progress,
        CancellationToken token)
    {
        Process? process = null;
        try
        {
            Encoding encoding = oemEncoding ? ArchiveBrowser.GetOemEncoding() : new UTF8Encoding(false);
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = encoding,
                StandardErrorEncoding = encoding,
            };
            foreach (string arg in arguments) start.ArgumentList.Add(arg);
            process = Process.Start(start);
            if (process is null) return (new(false, null, "Could not start archive tool."), -1);
            // Close stdin immediately so console archive tools never hang invisibly waiting for interactive input.
            process.StandardInput.Close();
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(token);
            Task<string> stdoutTask = progress is not null
                ? ReadStdoutWithProgressAsync(process.StandardOutput, progress, token)
                : process.StandardOutput.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);
            string stderr = (await stderrTask).Trim();
            string stdout = (await stdoutTask).Trim();
            if (process.ExitCode == 0)
                return (new(true, outputPath, null), 0);
            string detail = !string.IsNullOrEmpty(stderr) ? stderr : !string.IsNullOrEmpty(stdout) ? stdout : $"Archive tool exited with code {process.ExitCode}.";
            // Keep error messages compact (last 2 non-empty lines).
            string[] lines = detail.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            string compact = lines.Length > 2 ? string.Join(" ", lines[^2..]) : string.Join(" ", lines);
            return (new(false, null, compact), process.ExitCode);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (process is { HasExited: false })
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(3000);
                }
            }
            catch { }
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

    private static async Task<string> ReadStdoutWithProgressAsync(StreamReader reader, IProgress<ArchiveProgress> progress, CancellationToken token)
    {
        const int MaxTailChars = 8192;
        var parser = new ArchiveProgressParser(progress.Report);
        var tail = new StringBuilder(1024);
        char[] buffer = new char[1024];
        while (true)
        {
            int read = await reader.ReadAsync(buffer.AsMemory(), token);
            if (read == 0) break;
            ReadOnlySpan<char> span = buffer.AsSpan(0, read);
            parser.Feed(span);
            tail.Append(span);
            if (tail.Length > MaxTailChars * 2)
                tail.Remove(0, tail.Length - MaxTailChars);
        }
        parser.Complete();
        return tail.ToString();
    }
}

/// <summary>
/// Language-independent streaming progress parser for UnRAR.exe, Rar.exe, and 7z.exe (-bsp1) stdout.
/// Handles in-place backspace (\b) percentage updates used by UnRAR/Rar and carriage-return/backspace progress lines
/// emitted by 7-Zip without misinterpreting percent signs inside filenames.
/// </summary>
internal sealed class ArchiveProgressParser
{
    private readonly Action<ArchiveProgress> _onProgress;
    private readonly StringBuilder _line = new();
    private readonly StringBuilder _afterBackspace = new();
    private bool _seenBackspace;
    private string? _currentItem;

    public ArchiveProgressParser(Action<ArchiveProgress> onProgress) => _onProgress = onProgress;

    public void Feed(ReadOnlySpan<char> chunk)
    {
        for (int i = 0; i < chunk.Length; i++)
        {
            char c = chunk[i];
            if (c == '\n' || c == '\r')
            {
                FlushSegment();
                _line.Clear();
                _afterBackspace.Clear();
                _seenBackspace = false;
                continue;
            }
            if (c == '\b')
            {
                if (!_seenBackspace)
                {
                    _seenBackspace = true;
                    string prefix = _line.ToString();
                    if (!TryParseSevenZipSegment(prefix, emit: true) && TryExtractRarItemName(prefix) is { } item)
                        _currentItem = item;
                }
                else if (_afterBackspace.Length > 0)
                {
                    // Emit 7-Zip item names that appear after the percent sign (" 42% - file.bin").
                    TryParseSevenZipSegment(_afterBackspace.ToString(), emit: true, requireItemName: true);
                    _afterBackspace.Clear();
                }
                continue;
            }
            if (_seenBackspace)
            {
                if (_afterBackspace.Length < 512) _afterBackspace.Append(c);
                if (c == '%')
                {
                    string seg = _afterBackspace.ToString();
                    if (!seg.Contains(" - ", StringComparison.Ordinal)
                        && !seg.Contains(" + ", StringComparison.Ordinal)
                        && TryParseTrailingPercent(seg, out int pct))
                    {
                        _onProgress(new ArchiveProgress(Math.Clamp(pct / 100.0, 0.0, 1.0), _currentItem));
                    }
                }
            }
            else
            {
                if (_line.Length < 1024) _line.Append(c);
            }
        }
    }

    public void Complete()
    {
        FlushSegment();
        _line.Clear();
        _afterBackspace.Clear();
        _seenBackspace = false;
    }

    private void FlushSegment()
    {
        if (_seenBackspace)
        {
            if (_afterBackspace.Length > 0)
                TryParseSevenZipSegment(_afterBackspace.ToString(), emit: true, requireItemName: true);
        }
        else if (_line.Length > 0)
        {
            TryParseSevenZipSegment(_line.ToString(), emit: true);
        }
    }

    private bool TryParseSevenZipSegment(string segment, bool emit, bool requireItemName = false)
    {
        ReadOnlySpan<char> s = segment.AsSpan().TrimStart();
        int digits = 0;
        while (digits < s.Length && digits < 3 && char.IsAsciiDigit(s[digits])) digits++;
        if (digits == 0 || digits >= s.Length || s[digits] != '%') return false;
        if (!int.TryParse(s[..digits], out int pct) || pct < 0 || pct > 100) return false;

        ReadOnlySpan<char> tail = s[(digits + 1)..];
        string? item = null;
        int sep = tail.IndexOf(" - ".AsSpan(), StringComparison.Ordinal);
        if (sep < 0) sep = tail.IndexOf(" + ".AsSpan(), StringComparison.Ordinal);
        if (sep >= 0)
        {
            string raw = tail[(sep + 3)..].Trim().ToString();
            if (raw.Length > 0)
            {
                string leaf = Path.GetFileName(raw.TrimEnd('\\', '/'));
                item = string.IsNullOrWhiteSpace(leaf) ? raw : leaf;
                _currentItem = item;
            }
        }
        if (requireItemName && item is null) return true;
        if (emit) _onProgress(new ArchiveProgress(Math.Clamp(pct / 100.0, 0.0, 1.0), _currentItem));
        return true;
    }

    private static bool TryParseTrailingPercent(string text, out int pct)
    {
        pct = 0;
        ReadOnlySpan<char> s = text.AsSpan().TrimEnd();
        if (s.Length < 2 || s[^1] != '%') return false;
        int end = s.Length - 1;
        int start = end;
        while (start > 0 && end - start < 3 && char.IsAsciiDigit(s[start - 1])) start--;
        if (start == end) return false;
        if (start > 0 && !char.IsWhiteSpace(s[start - 1])) return false;
        return int.TryParse(s[start..end], out pct) && pct >= 0 && pct <= 100;
    }

    private static string? TryExtractRarItemName(string line)
    {
        string trimmed = line.Trim();
        if (trimmed.Length == 0) return null;
        int sp = trimmed.IndexOfAny([' ', '\t']);
        if (sp <= 0) return null;
        string rest = trimmed[(sp + 1)..].Trim();
        if (rest.Length == 0) return null;
        string leaf = Path.GetFileName(rest.TrimEnd('\\', '/'));
        return string.IsNullOrWhiteSpace(leaf) ? rest : leaf;
    }
}
