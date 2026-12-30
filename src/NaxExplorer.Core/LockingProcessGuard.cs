namespace NaxExplorer.Core;

/// <summary>One process reported by Windows Restart Manager as holding an open handle to a target file.</summary>
/// <param name="Pid">Windows process ID.</param>
/// <param name="AppName">Friendly application name from Restart Manager (or process name fallback).</param>
/// <param name="ProcessName">Short process image name without extension when known.</param>
/// <param name="ExecutablePath">Full executable path when readable.</param>
/// <param name="StartTimeUtcFileTime">64-bit FILETIME start timestamp from RM_UNIQUE_PROCESS to guard against PID reuse.</param>
/// <param name="IsProtectedType">True when Restart Manager classified the entry as a Windows service, Explorer shell, or critical process.</param>
public sealed record LockingProcessInfo(
    int Pid,
    string AppName,
    string? ProcessName = null,
    string? ExecutablePath = null,
    long StartTimeUtcFileTime = 0,
    bool IsProtectedType = false);

/// <summary>
/// Safety gate deciding which locking processes Nax-Explorer may offer to close on the user's behalf.
/// Never allows terminating Nax-Explorer itself, Windows services, Explorer, or any binary under the Windows directory.
/// </summary>
public static class LockingProcessGuard
{
    private static readonly HashSet<string> ProtectedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "system", "idle", "registry", "smss", "csrss", "wininit", "services", "lsass", "lsaiso",
        "svchost", "winlogon", "fontdrvhost", "dwm", "sihost", "explorer", "ctfmon", "conhost",
        "runtimebroker", "searchindexer", "searchhost", "startmenuexperiencehost", "shellexperiencehost",
        "textinputhost", "msmpeng", "nissrv", "securityhealthservice", "sgrmbroker", "audiodg",
        "spoolsv", "wmiprvse", "dllhost", "taskhostw", "useroobebroker", "lockapp", "logonui",
        "werfault", "msiexec", "tiworker", "trustedinstaller", "memory compression", "vmmem", "vmmemwsl",
    };

    /// <summary>True when closing <paramref name="process"/> must be refused for safety.</summary>
    public static bool IsProtectedProcess(LockingProcessInfo process, int currentPid, string? windowsDirectory = null)
    {
        if (process.Pid <= 4 || process.Pid == currentPid || process.IsProtectedType) return true;

        if (IsProtectedName(process.ProcessName) || IsProtectedName(process.AppName)) return true;

        if (!string.IsNullOrWhiteSpace(process.ExecutablePath))
        {
            string exeName = Path.GetFileNameWithoutExtension(process.ExecutablePath);
            if (IsProtectedName(exeName)) return true;

            string winDir = string.IsNullOrWhiteSpace(windowsDirectory)
                ? Environment.GetFolderPath(Environment.SpecialFolder.Windows)
                : windowsDirectory;
            if (!string.IsNullOrWhiteSpace(winDir) && PathTools.IsSameOrInside(process.ExecutablePath, winDir))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Deduplicates <paramref name="processes"/> by PID and returns the safe-to-close list only when every locking
    /// process is closable. If any locking process is protected, sets <paramref name="hasProtected"/> and returns empty
    /// so Nax-Explorer never promises to unlock a file that a protected Windows process still holds.
    /// </summary>
    public static List<LockingProcessInfo> FilterClosableProcesses(
        IEnumerable<LockingProcessInfo> processes,
        int currentPid,
        out bool hasProtected,
        string? windowsDirectory = null)
    {
        hasProtected = false;
        var seen = new HashSet<int>();
        var closable = new List<LockingProcessInfo>();
        foreach (LockingProcessInfo proc in processes)
        {
            if (!seen.Add(proc.Pid)) continue;
            if (IsProtectedProcess(proc, currentPid, windowsDirectory))
            {
                hasProtected = true;
                continue;
            }
            closable.Add(proc);
        }
        return hasProtected ? [] : closable;
    }

    private static bool IsProtectedName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string trimmed = name.Trim();
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^4];
        return ProtectedNames.Contains(trimmed);
    }
}
