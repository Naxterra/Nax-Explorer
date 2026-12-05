using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace NaxExplorer.Core;

public enum NaxCopyMode : uint
{
    Copy = 0,
    Move = 1,
    PermanentDelete = 2,
}

/// <summary>
/// Client for Nax-Copy's per-session named-pipe handoff protocol. Hands off real local filesystem copies, moves and
/// already-confirmed permanent deletes to an installed Nax-Copy instance, verifying that the pipe server runs as the
/// current user before sending any paths. Falls back cleanly (returns false) whenever Nax-Copy is unavailable or refuses.
/// </summary>
public static class NaxCopyHandoff
{
    public const uint MagicTransfer = 0x3143584E; // "NXC1"
    public const uint MagicDelete = 0x3243584E;   // "NXC2"
    public const uint ConfirmsAnswerFlag = 0x100;

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;

    public static string DefaultPipeName =>
        $"NaxCopy-{Process.GetCurrentProcess().SessionId}{Environment.GetEnvironmentVariable("NAXCOPY_PIPE_SUFFIX")}";

    /// <summary>Finds an installed Nax-Copy.exe without executing anything.</summary>
    public static string? FindExecutable()
    {
        foreach (string candidate in CandidatePaths())
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private static IEnumerable<string> CandidatePaths()
    {
        if (ReadAppPath(Registry.CurrentUser) is { } hkcu) yield return hkcu;
        if (ReadAppPath(Registry.LocalMachine) is { } hklm) yield return hklm;
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrEmpty(programFiles))
            yield return Path.Combine(programFiles, "Nax-Copy", "Nax-Copy.exe");
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
            yield return Path.Combine(localAppData, "Programs", "Nax-Copy", "Nax-Copy.exe");
    }

    private static string? ReadAppPath(RegistryKey root)
    {
        try
        {
            using RegistryKey? key = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths\Nax-Copy.exe");
            return key?.GetValue("") as string;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// True when a copy or move can be safely handed off to Nax-Copy. Rejects shell places, archives, staged entries,
    /// copy/move into self, and same-folder transfers (same-folder copies auto-rename in Nax Explorer and same-folder
    /// moves are no-ops).
    /// </summary>
    public static bool CanHandOffTransfer(IReadOnlyList<string> sources, string target, bool move)
    {
        if (sources.Count == 0 || string.IsNullOrWhiteSpace(target)) return false;
        if (!IsRealFilesystemPath(target)) return false;

        foreach (string source in sources)
        {
            if (!IsRealFilesystemPath(source)) return false;
            if (PathTools.IsSameOrInside(target, source)) return false;
            if (Path.GetDirectoryName(source.TrimEnd('\\', '/')) is { } parent && PathTools.SameLocation(parent, target))
                return false;
        }
        return true;
    }

    /// <summary>
    /// True when an already-confirmed permanent delete can be safely handed off to Nax-Copy. Keeps Recycle Bin deletes,
    /// shell places, archives, cloud roots and online-only cloud placeholders inside Nax-Explorer.
    /// </summary>
    public static bool CanHandOffPermanentDelete(IReadOnlyList<string> paths, Func<string, bool>? isCloudRoot = null)
    {
        if (paths.Count == 0) return false;
        foreach (string path in paths)
        {
            if (!IsRealFilesystemPath(path)) return false;
            if (isCloudRoot?.Invoke(path) == true) return false;
            if (CloudFiles.IsOnlineOnly(path)) return false;
        }
        return true;
    }

    private static bool IsRealFilesystemPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (PathTools.IsThisPc(path) || PathTools.IsShellPlace(path) || PathTools.IsArchivePlace(path)) return false;
        if (CompressedFolders.IsStagedLocation(path) || CompressedFolders.TrySplit(path, out _, out _)) return false;
        return Path.IsPathFullyQualified(path);
    }

    /// <summary>Serializes a handoff frame matching Nax-Copy's HandoffProtocol wire format.</summary>
    public static byte[] Serialize(NaxCopyMode mode, string destination, IReadOnlyList<string> sources, bool confirmAnswer)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.Unicode);
        writer.Write(0u); // length placeholder
        writer.Write(mode == NaxCopyMode.PermanentDelete ? MagicDelete : MagicTransfer);
        writer.Write((uint)mode | (confirmAnswer ? ConfirmsAnswerFlag : 0u));
        WriteString(writer, destination);
        writer.Write((uint)sources.Count);
        foreach (string source in sources)
            WriteString(writer, source);
        byte[] bytes = stream.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)(bytes.Length - 4));
        return bytes;
    }

    private static void WriteString(BinaryWriter writer, string text)
    {
        writer.Write((uint)text.Length);
        writer.Write(Encoding.Unicode.GetBytes(text));
    }

    /// <summary>
    /// Sends a request to a running Nax-Copy instance, starting Nax-Copy in background mode if it is installed and not
    /// yet listening. Returns true only when Nax-Copy accepted and confirmed the handoff.
    /// </summary>
    public static async Task<bool> TryHandOffAsync(
        NaxCopyMode mode,
        string destination,
        IReadOnlyList<string> sources,
        string? pipeName = null,
        string? executablePath = null,
        CancellationToken cancellationToken = default)
    {
        string pipe = pipeName ?? DefaultPipeName;
        if (await TrySendAsync(pipe, mode, destination, sources, TimeSpan.FromMilliseconds(350), cancellationToken))
            return true;

        string? exe = executablePath ?? FindExecutable();
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
            return false;

        try
        {
            using Process? started = Process.Start(new ProcessStartInfo(exe, "--background")
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
            });
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        while (!deadline.IsCancellationRequested)
        {
            if (await TrySendAsync(pipe, mode, destination, sources, TimeSpan.FromMilliseconds(400), deadline.Token))
                return true;
            try { await Task.Delay(100, deadline.Token); }
            catch (OperationCanceledException) { break; }
        }
        return false;
    }

    /// <summary>Sends one handoff request over the named pipe without launching any process.</summary>
    public static async Task<bool> TrySendAsync(
        string pipeName,
        NaxCopyMode mode,
        string destination,
        IReadOnlyList<string> sources,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        try
        {
            bool? first = await SendOnceAsync(pipeName, mode, destination, sources, confirm: true, timeoutCts.Token);
            if (first is not null) return first.Value;
            return await SendOnceAsync(pipeName, mode, destination, sources, confirm: false, timeoutCts.Token) == true;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task<bool?> SendOnceAsync(
        string pipeName,
        NaxCopyMode mode,
        string destination,
        IReadOnlyList<string> sources,
        bool confirm,
        CancellationToken cancellationToken)
    {
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(cancellationToken);
        if (!ServerIsCurrentUser(pipe))
            return false;

        byte[] payload = Serialize(mode, destination, sources, confirm);
        await pipe.WriteAsync(payload, cancellationToken);
        await pipe.FlushAsync(cancellationToken);

        byte[] ack = new byte[1];
        if (await pipe.ReadAsync(ack, cancellationToken) != 1)
            return null;
        if (ack[0] != 1)
            return false;

        if (confirm)
        {
            await pipe.WriteAsync(new byte[] { 1 }, cancellationToken);
            await pipe.FlushAsync(cancellationToken);
        }
        return true;
    }

    private static bool ServerIsCurrentUser(NamedPipeClientStream pipe)
    {
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint processId))
            return false;
        using SafeProcessHandle process = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (process.IsInvalid || !OpenProcessToken(process, TokenQuery, out SafeAccessTokenHandle token))
            return false;
        using (token)
        {
            using var identity = new WindowsIdentity(token.DangerousGetHandle());
            using var current = WindowsIdentity.GetCurrent();
            return identity.User is { } user && user == current.User;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle processHandle, uint desiredAccess, out SafeAccessTokenHandle tokenHandle);
}
