using System.Diagnostics;
using System.IO.Compression;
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
    /// existing files silently: WinRAR prompts on collision, 7-Zip auto-renames collisions (-aou), and Windows ZIP
    /// extraction skips/renames safely into a clean destination.
    /// </summary>
    public static async Task<ArchiveOperationResult> ExtractAsync(
        string archivePath,
        string destinationDirectory,
        ArchiveEngineKind kind,
        ArchiveEngineAvailability? availability = null,
        CancellationToken token = default)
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
            return await RunProcessAsync(
                detected.WinRarExecutable!,
                ["x", "-ibck", $"-op{outputDir}", archivePath],
                destinationDirectory,
                token);
        }

        if (kind == ArchiveEngineKind.SevenZip && detected.HasSevenZip)
        {
            return await RunProcessAsync(
                detected.SevenZipExecutable!,
                ["x", "-aou", "-p", $"-o{outputDir}", archivePath],
                destinationDirectory,
                token);
        }

        return await Task.Run(() => ExtractZipBuiltIn(archivePath, destinationDirectory, token), token);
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
        CancellationToken token = default)
    {
        if (sourcePaths.Count == 0)
            return new(false, null, "No items selected.");
        if (string.IsNullOrWhiteSpace(destinationDirectory) || !Directory.Exists(destinationDirectory))
            return new(false, null, "Destination folder was not found.");

        string archivePath = UniqueArchivePath(destinationDirectory, baseName, extension);
        ArchiveEngineAvailability detected = availability ?? Detect();

        if (kind == ArchiveEngineKind.WinRar && detected.HasWinRar)
        {
            var args = new List<string> { "a", "-ep1", "-r", "-ibck" };
            if (string.Equals(extension, ".zip", StringComparison.OrdinalIgnoreCase)
                || string.Equals(extension, "zip", StringComparison.OrdinalIgnoreCase))
                args.Add("-afzip");
            args.Add(archivePath);
            args.AddRange(sourcePaths);
            return await RunProcessAsync(detected.WinRarExecutable!, args, archivePath, token);
        }

        if (kind == ArchiveEngineKind.SevenZip && detected.HasSevenZip)
        {
            var args = new List<string> { "a", archivePath };
            args.AddRange(sourcePaths);
            return await RunProcessAsync(detected.SevenZipExecutable!, args, archivePath, token);
        }

        return await Task.Run(() => CompressZipBuiltIn(sourcePaths, archivePath, token), token);
    }

    private static ArchiveOperationResult ExtractZipBuiltIn(string archivePath, string destinationDirectory, CancellationToken token)
    {
        try
        {
            string fullDest = Path.GetFullPath(destinationDirectory);
            if (!fullDest.EndsWith(Path.DirectorySeparatorChar)) fullDest += Path.DirectorySeparatorChar;
            using ZipArchive archive = ZipFile.OpenRead(archivePath);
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
                entry.ExtractToFile(finalPath, overwrite: false);
            }
            return new(true, destinationDirectory, null);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException)
        {
            return new(false, null, ex.Message);
        }
    }

    private static ArchiveOperationResult CompressZipBuiltIn(IReadOnlyList<string> sourcePaths, string archivePath, CancellationToken token)
    {
        try
        {
            using ZipArchive archive = ZipFile.Open(archivePath, ZipArchiveMode.Create);
            foreach (string source in sourcePaths)
            {
                token.ThrowIfCancellationRequested();
                if (File.Exists(source))
                {
                    archive.CreateEntryFromFile(source, Path.GetFileName(source), CompressionLevel.Optimal);
                }
                else if (Directory.Exists(source))
                {
                    string rootName = Path.GetFileName(source.TrimEnd('\\', '/'));
                    AddDirectoryToZip(archive, source, rootName, token);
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

    private static void AddDirectoryToZip(ZipArchive archive, string directory, string prefix, CancellationToken token)
    {
        bool any = false;
        foreach (string file in Directory.EnumerateFiles(directory))
        {
            token.ThrowIfCancellationRequested();
            any = true;
            archive.CreateEntryFromFile(file, $"{prefix}/{Path.GetFileName(file)}", CompressionLevel.Optimal);
        }
        foreach (string sub in Directory.EnumerateDirectories(directory))
        {
            token.ThrowIfCancellationRequested();
            any = true;
            // Never follow junctions or symlinks into external trees.
            if (CloudFiles.IsLink(sub, File.GetAttributes(sub))) continue;
            AddDirectoryToZip(archive, sub, $"{prefix}/{Path.GetFileName(sub)}", token);
        }
        if (!any) archive.CreateEntry($"{prefix}/");
    }

    private static async Task<ArchiveOperationResult> RunProcessAsync(string executable, IReadOnlyList<string> arguments, string outputPath, CancellationToken token)
    {
        Process? process = null;
        try
        {
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            foreach (string arg in arguments) start.ArgumentList.Add(arg);
            process = Process.Start(start);
            if (process is null) return new(false, null, "Could not start archive tool.");
            // Close stdin immediately so console archive tools never hang invisibly waiting for interactive input.
            process.StandardInput.Close();
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(token);
            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);
            string stderr = (await stderrTask).Trim();
            _ = await stdoutTask;
            if (process.ExitCode == 0)
                return new(true, outputPath, null);
            return new(false, null, string.IsNullOrEmpty(stderr) ? $"Archive tool exited with code {process.ExitCode}." : stderr);
        }
        catch (OperationCanceledException)
        {
            try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); } catch { }
            return new(false, null, "Operation cancelled.");
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            return new(false, null, ex.Message);
        }
        finally
        {
            process?.Dispose();
        }
    }
}
