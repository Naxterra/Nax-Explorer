using System.Runtime.InteropServices;

namespace NaxExplorer.Shell;

/// <summary>The copy engine's progress callbacks, in vtable order.</summary>
[ComImport, Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IFileOperationProgressSink
{
    [PreserveSig] int StartOperations();
    [PreserveSig] int FinishOperations(int result);
    [PreserveSig] int PreRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string? newName);
    [PreserveSig] int PostRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string? newName, int result, IShellItem? created);
    [PreserveSig] int PreMoveItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? newName);
    [PreserveSig] int PostMoveItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? newName, int result, IShellItem? created);
    [PreserveSig] int PreCopyItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? newName);
    [PreserveSig] int PostCopyItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? newName, int result, IShellItem? created);
    [PreserveSig] int PreDeleteItem(uint flags, IShellItem item);
    [PreserveSig] int PostDeleteItem(uint flags, IShellItem item, int result, IShellItem? created);
    [PreserveSig] int PreNewItem(uint flags, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? newName);
    [PreserveSig] int PostNewItem(uint flags, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? newName, [MarshalAs(UnmanagedType.LPWStr)] string? template, uint attributes, int result, IShellItem? created);
    [PreserveSig] int UpdateProgress(uint total, uint done);
    [PreserveSig] int ResetTimer();
    [PreserveSig] int PauseTimer();
    [PreserveSig] int ResumeTimer();
}

/// <summary>One failed item of an operation and the reason Windows gave.</summary>
internal sealed record OperationFailure(
    string Name,
    string Message,
    string? Path = null,
    bool IsAccessDenied = false,
    string? SourcePath = null,
    IReadOnlyList<Core.LockingProcessInfo>? LockingProcesses = null);

/// <summary>
/// Follows one operation for the app's own progress window: the share done, the item being worked on and the items that
/// failed. A cancel request is answered at the engine's next callback, which stops the operation; what was already
/// copied stays, as with Windows' own Cancel button. The callbacks run on the operation's own thread.
/// </summary>
internal sealed class OperationProgress : IFileOperationProgressSink
{
    private sealed record PendingTransfer(string? ExpectedTarget, bool IsMove, bool ExistedBefore, bool RenameOnCollision, OperationFailure Failure);

    private const int Cancelled = unchecked((int)0x800704C7);
    private const int RequiresElevation = unchecked((int)0x80270002); // COPYENGINE_E_REQUIRES_ELEVATION
    private readonly List<OperationFailure> _failures = [];
    private readonly Dictionary<string, OperationFailure> _pendingDeleteElevation = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PendingTransfer> _pendingTransferElevation = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _targetExistedBefore = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _cancel;
    private volatile bool _hasPendingDeleteElevation;
    private volatile bool _hasPendingTransferElevation;
    private bool _batchMove;
    private bool _batchRenameOnCollision;
    private long _lastStepReport;

    /// <summary>Raised on the operation's thread with the share done, from 0 to 1, and the current item's name.</summary>
    public event Action<double, string?>? Changed;

    /// <summary>Raised once when the operation is cancelled.</summary>
    public event Action? CancelledChanged;

    public IReadOnlyList<OperationFailure> Failures
    {
        get
        {
            lock (_failures) return (OperationFailure[])[.. _failures, .. _pendingDeleteElevation.Values, .. _pendingTransferElevation.Values.Select(v => v.Failure)];
        }
    }

    public bool IsCancelled => _cancel;

    public void Cancel()
    {
        if (Interlocked.Exchange(ref _cancelNotified, 1) == 0)
        {
            _cancel = true;
            CancelledChanged?.Invoke();
        }
        else
        {
            _cancel = true;
        }
    }

    private int _cancelNotified;

    private string? _current;
    private double _share;

    /// <summary>The batches of one request run one after another; each covers its own part of the whole bar.</summary>
    public void BeginBatch(int index, int count, bool move = false, bool renameOnCollision = false)
    {
        _batchStart = count == 0 ? 0 : (double)index / count;
        _batchSize = count == 0 ? 1 : 1.0 / count;
        _batchMove = move;
        _batchRenameOnCollision = renameOnCollision;
        lock (_failures) _targetExistedBefore.Clear();
    }

    internal void Report(double share, string? current)
    {
        _share = share;
        if (current is not null) _current = current;
        Changed?.Invoke(_share, _current);
    }

    internal void AddFailure(string name, string message, string? path = null, bool isAccessDenied = false, IReadOnlyList<Core.LockingProcessInfo>? lockingProcesses = null)
    {
        lock (_failures) _failures.Add(new OperationFailure(name, message, path, isAccessDenied, path, lockingProcesses));
    }

    internal static bool IsAccessDeniedResult(int result) => unchecked((uint)result) is
        0x80270002u or // COPYENGINE_E_REQUIRES_ELEVATION
        0x80270021u or // COPYENGINE_E_ACCESS_DENIED_SRC
        0x80270022u or // COPYENGINE_E_ACCESS_DENIED_DEST
        0x8027003Fu or // COPYENGINE_E_ACCESSDENIED_READONLY
        0x80070005u or // E_ACCESSDENIED
        0x80070522u;   // ERROR_PRIVILEGE_NOT_HELD

    internal static string DescribeForceDeleteError(Core.ForceDeleteItemError error) => error.BlockKind switch
    {
        Core.ForceDeleteBlockKind.SystemProtected => Loc.T("ForceDeleteSystemProtected"),
        Core.ForceDeleteBlockKind.CloudPath => Loc.T("ForceDeleteCloudBlocked"),
        Core.ForceDeleteBlockKind.AppxVolumeHasPackages => !string.IsNullOrWhiteSpace(error.Detail)
            ? Loc.F("ForceDeleteAppxHasPackages", error.Detail)
            : Loc.T("ForceDeleteAppxNotEmpty"),
        Core.ForceDeleteBlockKind.AppxVolumeNotEmpty => Loc.T("ForceDeleteAppxNotEmpty"),
        Core.ForceDeleteBlockKind.NotElevated => Loc.T("OperationRequiresAdministrator"),
        Core.ForceDeleteBlockKind.UnsupportedPath => Loc.T("OperationNotSupported"),
        _ => DescribeShellFailure(HResultFromWin32(error.Win32Error), error.Path),
    };

    internal static int HResultFromWin32(int win32Error) => unchecked((int)(0x80070000u | ((uint)win32Error & 0xFFFFu)));

    private double _batchStart;
    private double _batchSize = 1;

    private int Step(IShellItem? item, bool force = false)
    {
        Action<double, string?>? handler = Changed;
        if (handler is not null)
        {
            long now = Environment.TickCount64;
            if (force || _lastStepReport == 0 || now - _lastStepReport >= 100)
            {
                _lastStepReport = now;
                if (item is not null) _current = NameOf(item);
                handler(_share, _current);
            }
        }
        return _cancel ? Cancelled : 0;
    }

    private int After(IShellItem item, int result, string? lockingPath = null, string? fallbackLockingPath = null, string? failureSourcePath = null)
    {
        // Success codes such as "skipped" are no failure, and a cancel is not reported per item.
        if (result < 0 && result != Cancelled && result != unchecked((int)0x80270000))
        {
            string? path = lockingPath ?? NameOf(item, 0x80058000 /* SIGDN_FILESYSPATH */);
            string? source = failureSourcePath ?? NameOf(item, 0x80058000 /* SIGDN_FILESYSPATH */) ?? NameOf(item, 0x80028001 /* SIGDN_DESKTOPABSOLUTEPARSING */);
            string message = DescribeShellFailure(result, path, fallbackLockingPath, out IReadOnlyList<Core.LockingProcessInfo>? locking);
            lock (_failures) _failures.Add(new OperationFailure(NameOf(item) ?? "?", message, path, IsAccessDeniedResult(result), source, locking));
        }
        return _cancel ? Cancelled : 0;
    }

    internal static string DescribeShellFailure(int result, string? path = null, string? fallbackPath = null) =>
        DescribeShellFailure(result, path, fallbackPath, out _);

    internal static string DescribeShellFailure(int result, string? path, string? fallbackPath, out IReadOnlyList<Core.LockingProcessInfo>? lockingProcesses)
    {
        lockingProcesses = null;
        switch (unchecked((uint)result))
        {
            case 0x80270002u: // COPYENGINE_E_REQUIRES_ELEVATION
                return Loc.T("OperationRequiresAdministrator");
            case 0x80270003u: // COPYENGINE_E_SAME_FILE
                return Loc.T("OperationSameFile");
            case 0x80270009u: // COPYENGINE_E_DEST_SUBTREE
            case 0x8027000Au: // COPYENGINE_E_DEST_SAME_TREE
                return Loc.T("OperationDestSubtree");
            case 0x8027000Du: // COPYENGINE_E_FILE_TOO_LARGE
                return Loc.T("OperationFileTooLarge");
            case 0x8027000Eu: // COPYENGINE_E_REMOVABLE_FULL
            case 0x80270032u: // COPYENGINE_E_DISK_FULL
            case 0x80270033u: // COPYENGINE_E_DISK_FULL_CLEAN
                return Loc.T("OperationDiskFull");
            case 0x8027001Du: // COPYENGINE_E_PATH_TOO_DEEP_SRC
            case 0x8027001Eu: // COPYENGINE_E_PATH_TOO_DEEP_DEST
            case 0x80270038u: // COPYENGINE_E_RECYCLE_PATH_TOO_LONG
            case 0x8027003Bu: // COPYENGINE_E_NEWFILE_NAME_TOO_LONG
            case 0x8027003Cu: // COPYENGINE_E_NEWFOLDER_NAME_TOO_LONG
                return Loc.T("OperationPathTooLong");
            case 0x80270021u: // COPYENGINE_E_ACCESS_DENIED_SRC
            case 0x80270022u: // COPYENGINE_E_ACCESS_DENIED_DEST
            case 0x8027003Fu: // COPYENGINE_E_ACCESSDENIED_READONLY
                return Loc.T("OperationAccessDenied");
            case 0x80270023u: // COPYENGINE_E_PATH_NOT_FOUND_SRC
            case 0x80270024u: // COPYENGINE_E_PATH_NOT_FOUND_DEST
            case 0x80270035u: // COPYENGINE_E_CANT_REACH_SOURCE
                return Loc.T("OperationPathNotFound");
            case 0x80270025u: // COPYENGINE_E_NET_DISCONNECT_SRC
            case 0x80270026u: // COPYENGINE_E_NET_DISCONNECT_DEST
                return Loc.T("OperationNetworkUnavailable");
            case 0x80270027u: // COPYENGINE_E_SHARING_VIOLATION_SRC
            case 0x80270028u: // COPYENGINE_E_SHARING_VIOLATION_DEST
            case 0x80070020u: // ERROR_SHARING_VIOLATION
            {
                IReadOnlyList<Core.LockingProcessInfo> found = FindLockingProcesses(path);
                if (found.Count == 0 && fallbackPath is not null) found = FindLockingProcesses(fallbackPath);
                if (found.Count > 0)
                {
                    lockingProcesses = found;
                    List<string> names = found.Select(p => p.AppName).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToList();
                    if (names.Count > 0) return Loc.F("OperationFileInUseBy", string.Join(", ", names));
                }
                return Loc.T("OperationFileInUse");
            }
            case 0x80270029u: // COPYENGINE_E_ALREADY_EXISTS_NORMAL
            case 0x8027002Au: // COPYENGINE_E_ALREADY_EXISTS_READONLY
            case 0x8027002Bu: // COPYENGINE_E_ALREADY_EXISTS_SYSTEM
            case 0x8027002Cu: // COPYENGINE_E_ALREADY_EXISTS_FOLDER
                return Loc.T("OperationAlreadyExists");
            case 0x80270037u: // COPYENGINE_E_RECYCLE_SIZE_TOO_BIG
                return Loc.T("OperationTooLargeForRecycleBin");
            case 0x8027003Du: // COPYENGINE_E_DIR_NOT_EMPTY
                return Loc.T("OperationDirNotEmpty");
            case 0x80004001u: // E_NOTIMPL
            case 0x80070032u: // ERROR_NOT_SUPPORTED
                return Loc.T("OperationNotSupported");
            default:
                return Marshal.GetExceptionForHR(result)?.Message ?? $"0x{result:X8}";
        }
    }

    internal static IReadOnlyList<Core.LockingProcessInfo> FindLockingProcesses(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || Core.PathTools.IsShellPlace(path) || !File.Exists(path)) return [];
        try
        {
            var sessionKey = new char[33]; // CCH_RM_SESSION_KEY + 1
            if (RmStartSession(out uint handle, 0, sessionKey) != 0) return [];
            try
            {
                if (RmRegisterResources(handle, 1, [path], 0, IntPtr.Zero, 0, null) != 0) return [];
                uint needed = 0, count = 0, reasons = 0;
                int status = RmGetList(handle, out needed, ref count, null, ref reasons);
                if (status != 234 /* ERROR_MORE_DATA */ || needed == 0) return [];
                var info = new RM_PROCESS_INFO[needed];
                count = needed;
                if (RmGetList(handle, out needed, ref count, info, ref reasons) != 0 || count == 0) return [];
                var result = new List<Core.LockingProcessInfo>((int)count);
                var seen = new HashSet<int>();
                for (int i = 0; i < count; i++)
                {
                    RM_PROCESS_INFO entry = info[i];
                    int pid = entry.Process.dwProcessId;
                    if (pid <= 0 || !seen.Add(pid)) continue;
                    string? procName = null;
                    string? exePath = null;
                    try
                    {
                        using var proc = System.Diagnostics.Process.GetProcessById(pid);
                        procName = proc.ProcessName;
                        try { exePath = proc.MainModule?.FileName; }
                        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
                    }
                    catch (Exception ex) when (ex is ArgumentException or System.ComponentModel.Win32Exception or InvalidOperationException) { }

                    string appName = entry.strAppName?.Trim() ?? "";
                    if (string.IsNullOrEmpty(appName)) appName = procName ?? $"PID {pid}";
                    long startFileTime = ((long)entry.Process.ProcessStartTime.dwHighDateTime << 32) | (uint)entry.Process.ProcessStartTime.dwLowDateTime;
                    bool isProtectedType = IsProtectedRestartManagerType(entry.ApplicationType);
                    result.Add(new Core.LockingProcessInfo(pid, appName, procName, exePath, startFileTime, isProtectedType));
                }
                return result;
            }
            finally
            {
                RmEndSession(handle);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException or ExternalException)
        {
            return [];
        }
    }

    // RM_APP_TYPE values from RestartManager.h: RmService=3, RmExplorer=4, RmConsole=5, RmCritical=1000.
    internal static bool IsProtectedRestartManagerType(int applicationType) =>
        applicationType is 3 or 4 or 1000;

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public int dwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string strServiceShortName;
        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, [Out] char[] strSessionKey);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint dwSessionHandle, uint nFiles, string[] rgsFileNames, uint nApplications, IntPtr rgApplications, uint nServices, string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint dwSessionHandle, out uint pnProcInfoNeeded, ref uint pnProcInfo, [In, Out] RM_PROCESS_INFO[]? rgAffectedApps, ref uint lpdwRebootReasons);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint dwSessionHandle);

    // The shell can report this result more than once while arranging an elevated retry. Keep one entry for the
    // exact path and decide whether it was a failure only after Windows has finished the delete.
    public int PostDeleteItem(uint flags, IShellItem item, int result, IShellItem? created)
    {
        if (result == RequiresElevation && NameOf(item, 0x80058000 /* SIGDN_FILESYSPATH */) is { } path)
        {
            lock (_failures)
            {
                _pendingDeleteElevation.TryAdd(path, new OperationFailure(NameOf(item) ?? path, DescribeShellFailure(result), path, IsAccessDenied: true));
                _hasPendingDeleteElevation = true;
            }
            return _cancel ? Cancelled : 0;
        }
        if (result >= 0)
        {
            if (_hasPendingDeleteElevation && NameOf(item, 0x80058000 /* SIGDN_FILESYSPATH */) is { } okPath)
            {
                lock (_failures)
                {
                    _pendingDeleteElevation.Remove(okPath);
                    _hasPendingDeleteElevation = _pendingDeleteElevation.Count > 0;
                }
            }
            return _cancel ? Cancelled : 0;
        }
        return After(item, result);
    }

    private int BeforeTransfer(IShellItem item, IShellItem destination, string? newName)
    {
        // Only copies need to remember whether the target pre-existed (moves confirm via source disappearance).
        if (!_batchMove && NameOf(item, 0x80058000 /* SIGDN_FILESYSPATH */) is { } sourcePath
            && ExpectedTargetOf(item, sourcePath, destination, newName) is { } expectedTarget)
        {
            lock (_failures) _targetExistedBefore.TryAdd(sourcePath, Path.Exists(expectedTarget));
        }
        return Step(item);
    }

    private static string? ExpectedTargetOf(IShellItem item, string? sourcePath, IShellItem destination, string? newName)
    {
        string? targetFolder = NameOf(destination, 0x80058000 /* SIGDN_FILESYSPATH */);
        string? itemName = !string.IsNullOrEmpty(newName)
            ? newName
            : !string.IsNullOrEmpty(sourcePath)
                ? Path.GetFileName(sourcePath.TrimEnd('\\'))
                : NameOf(item, 0x80018001 /* SIGDN_PARENTRELATIVEPARSING */) ?? NameOf(item, 0 /* SIGDN_NORMALDISPLAY */);
        return !string.IsNullOrEmpty(targetFolder) && !string.IsNullOrEmpty(itemName)
            ? Path.Combine(targetFolder, itemName)
            : null;
    }

    private int AfterTransfer(IShellItem item, IShellItem destination, string? newName, int result, IShellItem? created, bool isMove)
    {
        if (result >= 0 && !_hasPendingTransferElevation && _batchMove)
        {
            return _cancel ? Cancelled : 0;
        }
        string? sourcePath = NameOf(item, 0x80058000 /* SIGDN_FILESYSPATH */);
        string? failureSourcePath = sourcePath ?? NameOf(item, 0x80028001 /* SIGDN_DESKTOPABSOLUTEPARSING */);
        if (result == RequiresElevation && sourcePath is not null)
        {
            string? expectedTarget = ExpectedTargetOf(item, sourcePath, destination, newName);
            lock (_failures)
            {
                bool existedBefore = _targetExistedBefore.TryGetValue(sourcePath, out bool existed)
                    ? existed
                    : expectedTarget is not null && Path.Exists(expectedTarget);
                _pendingTransferElevation.TryAdd(sourcePath,
                    new PendingTransfer(expectedTarget, isMove, existedBefore, _batchRenameOnCollision,
                        new OperationFailure(NameOf(item) ?? sourcePath, DescribeShellFailure(result), sourcePath, IsAccessDenied: true, SourcePath: sourcePath)));
                _hasPendingTransferElevation = true;
            }
            return _cancel ? Cancelled : 0;
        }
        if (sourcePath is not null && !_batchMove)
        {
            lock (_failures) _targetExistedBefore.Remove(sourcePath);
        }
        if (result >= 0)
        {
            if (_hasPendingTransferElevation && sourcePath is not null)
            {
                lock (_failures)
                {
                    _pendingTransferElevation.Remove(sourcePath);
                    _hasPendingTransferElevation = _pendingTransferElevation.Count > 0;
                }
            }
            return _cancel ? Cancelled : 0;
        }
        // For destination or generic sharing violations during copy/move (including virtual ZIP/shell sources whose
        // SIGDN_FILESYSPATH is null), resolve the destination file path so Restart Manager names the locking app.
        uint code = unchecked((uint)result);
        string? expectedDest = code is 0x80270028u or 0x80070020u or 0x80270027u
            ? ExpectedTargetOf(item, sourcePath, destination, newName)
            : null;
        string? lockingPath = code switch
        {
            0x80270028u or 0x80070020u => expectedDest ?? sourcePath,
            0x80270027u => sourcePath ?? expectedDest,
            _ => null,
        };
        string? fallbackLockingPath = code switch
        {
            0x80070020u => sourcePath,
            0x80270027u => expectedDest,
            _ => null,
        };
        return After(item, result, lockingPath, fallbackLockingPath, failureSourcePath);
    }

    internal void FinishDelete()
    {
        if (_cancel)
        {
            lock (_failures)
            {
                _pendingDeleteElevation.Clear();
                _hasPendingDeleteElevation = false;
            }
            return;
        }
        if (!_hasPendingDeleteElevation) return;
        string[] paths;
        lock (_failures) paths = [.. _pendingDeleteElevation.Keys];
        foreach (string path in paths)
        {
            if (IsConfirmedMissing(path))
            {
                lock (_failures)
                {
                    _pendingDeleteElevation.Remove(path);
                    _hasPendingDeleteElevation = _pendingDeleteElevation.Count > 0;
                }
            }
        }
    }

    internal void FinishTransfer()
    {
        if (_cancel)
        {
            lock (_failures)
            {
                _pendingTransferElevation.Clear();
                _hasPendingTransferElevation = false;
            }
            return;
        }
        if (!_hasPendingTransferElevation) return;
        KeyValuePair<string, PendingTransfer>[] pending;
        lock (_failures) pending = [.. _pendingTransferElevation];
        foreach (var (sourcePath, entry) in pending)
        {
            // For a move, the source vanishing confirms the elevated retry ran. For a copy into a free target name,
            // the target appearing confirms it. When a target already existed (Replace or KeepBoth), rely on the
            // shell's success callback rather than Path.Exists alone so a failed elevation is never hidden.
            bool succeeded = entry.IsMove
                ? IsConfirmedMissing(sourcePath) && (entry.ExpectedTarget is null || Path.Exists(entry.ExpectedTarget))
                : !entry.ExistedBefore && !entry.RenameOnCollision && entry.ExpectedTarget is not null && Path.Exists(entry.ExpectedTarget);
            if (succeeded)
            {
                lock (_failures)
                {
                    _pendingTransferElevation.Remove(sourcePath);
                    _hasPendingTransferElevation = _pendingTransferElevation.Count > 0;
                }
            }
        }
    }

    private static bool IsConfirmedMissing(string path)
    {
        try { _ = File.GetAttributes(path); }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return Directory.Exists(Path.GetPathRoot(path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return false;
    }

    private static string? NameOf(IShellItem item, uint format = 0 /* SIGDN_NORMALDISPLAY */)
    {
        if (item.GetDisplayName(format, out IntPtr name) != 0 || name == IntPtr.Zero) return null;
        try
        {
            return Marshal.PtrToStringUni(name);
        }
        finally
        {
            Marshal.FreeCoTaskMem(name);
        }
    }

    public int StartOperations() => _cancel ? Cancelled : 0;
    public int FinishOperations(int result) => 0;
    public int PreRenameItem(uint flags, IShellItem item, string? newName) => Step(item);
    public int PostRenameItem(uint flags, IShellItem item, string? newName, int result, IShellItem? created) => After(item, result);
    public int PreMoveItem(uint flags, IShellItem item, IShellItem destination, string? newName) => BeforeTransfer(item, destination, newName);
    public int PostMoveItem(uint flags, IShellItem item, IShellItem destination, string? newName, int result, IShellItem? created) => AfterTransfer(item, destination, newName, result, created, isMove: true);
    public int PreCopyItem(uint flags, IShellItem item, IShellItem destination, string? newName) => BeforeTransfer(item, destination, newName);
    public int PostCopyItem(uint flags, IShellItem item, IShellItem destination, string? newName, int result, IShellItem? created) => AfterTransfer(item, destination, newName, result, created, isMove: false);
    public int PreDeleteItem(uint flags, IShellItem item) => Step(item);
    public int PreNewItem(uint flags, IShellItem destination, string? newName) => _cancel ? Cancelled : 0;
    public int PostNewItem(uint flags, IShellItem destination, string? newName, string? template, uint attributes, int result, IShellItem? created) => 0;

    public int UpdateProgress(uint total, uint done)
    {
        _share = _batchStart + (total == 0 ? 0 : Math.Clamp((double)done / total, 0, 1)) * _batchSize;
        return Step(null, force: total > 0 && done >= total);
    }

    public int ResetTimer() => 0;
    public int PauseTimer() => 0;
    public int ResumeTimer() => 0;
}
