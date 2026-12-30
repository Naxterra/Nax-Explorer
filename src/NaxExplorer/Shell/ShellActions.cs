using System.Runtime.InteropServices;
using System.Text;

namespace NaxExplorer.Shell;

/// <summary>
/// File operations and shell commands. Copy, move, delete and rename go through the Windows copy engine
/// (IFileOperation), with the app's own progress and conflict UI. Operations ask for administrator rights only when a
/// file needs them, can be undone with Ctrl+Z in Explorer, and normally delete to the Recycle Bin.
/// </summary>
internal static class ShellActions
{
    /// <summary>Opens a file with its default program, or an item of a shell place with its default command.</summary>
    public static bool Open(string path, IntPtr owner, string? verb = null)
    {
        if (Core.CompressedFolders.ShouldStageForOpen(path, verb) && Core.CompressedFolders.TryStageEntryForOpen(path, out string staged))
        {
            return LaunchFile(staged, owner, verb);
        }
        if (Core.PathTools.IsShellPlace(path))
        {
            if (Core.CompressedFolders.IsEntry(path) && !string.Equals(verb, "properties", StringComparison.OrdinalIgnoreCase))
            {
                if (InvokeZipEntryKeepingFolderAlive(path, owner, verb)) return true;
            }
            return InvokeShellItem(path, owner, verb);
        }
        return LaunchFile(path, owner, verb);
    }

    private static bool LaunchFile(string path, IntPtr owner, string? verb)
    {
        var info = new Native.SHELLEXECUTEINFO
        {
            cbSize = Marshal.SizeOf<Native.SHELLEXECUTEINFO>(),
            fMask = Native.SEE_MASK_ASYNCOK,
            hwnd = owner,
            lpVerb = verb,
            lpFile = path,
            lpDirectory = Path.GetDirectoryName(path),
            nShow = 1,
        };
        return Native.ShellExecuteEx(ref info);
    }

    public static void OpenWith(string path, IntPtr owner) => Open(path, owner, "openas");

    /// <summary>Shows the Windows properties dialog of one or more items.</summary>
    public static void ShowProperties(IReadOnlyList<string> paths, IntPtr owner)
    {
        if (paths.Count == 0) return;
        if (paths.Count == 1 && Core.PathTools.IsShellPlace(paths[0]))
        {
            InvokeShellItem(paths[0], owner, "properties");
            return;
        }
        if (paths.Count == 1)
        {
            var info = new Native.SHELLEXECUTEINFO
            {
                cbSize = Marshal.SizeOf<Native.SHELLEXECUTEINFO>(),
                fMask = Native.SEE_MASK_INVOKEIDLIST | Native.SEE_MASK_ASYNCOK,
                hwnd = owner,
                lpVerb = "properties",
                lpFile = paths[0],
                nShow = 1,
            };
            Native.ShellExecuteEx(ref info);
            return;
        }
        using var items = ShellItems.Create(paths);
        if (items.Array is null) return;
        Guid handler = Native.BHID_DataObject, riid = Native.IID_IDataObject;
        if (items.Array.BindToHandler(IntPtr.Zero, ref handler, ref riid, out IntPtr data) != 0 || data == IntPtr.Zero) return;
        object dataObject = Marshal.GetObjectForIUnknown(data);
        Marshal.Release(data);
        Native.SHMultiFileProperties(dataObject, 0);
        Native.Release(dataObject);
    }

    /// <summary>
    /// Runs a command on an item that has no path of its own, such as a deleted file in the Recycle Bin or a file on a
    /// phone, through the item's identity in the shell. Without <paramref name="verb"/> its default command runs.
    /// </summary>
    private static bool InvokeShellItem(string location, IntPtr owner, string? verb)
    {
        if (Native.SHParseDisplayName(location, IntPtr.Zero, out IntPtr pidl, 0, out _) != 0 || pidl == IntPtr.Zero) return false;
        try
        {
            var info = new Native.SHELLEXECUTEINFO
            {
                cbSize = Marshal.SizeOf<Native.SHELLEXECUTEINFO>(),
                fMask = Native.SEE_MASK_INVOKEIDLIST,
                hwnd = owner,
                lpVerb = verb,
                lpIDList = pidl,
                nShow = 1,
            };
            return Native.ShellExecuteEx(ref info);
        }
        finally
        {
            Native.ILFree(pidl);
        }
    }

    /// <summary>
    /// Invokes a ZIP shell item through its parent IShellFolder on a dedicated STA thread that stays alive for one
    /// minute afterward, preventing Windows' zipfldr handler from deleting its temporary extraction folder before the
    /// launched program has started.
    /// </summary>
    private static bool InvokeZipEntryKeepingFolderAlive(string location, IntPtr owner, string? verb)
    {
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            IntPtr pidl = IntPtr.Zero;
            IShellFolder? folder = null;
            object? contextMenu = null;
            IntPtr menu = IntPtr.Zero;
            IntPtr verbAnsi = IntPtr.Zero;
            IntPtr verbWide = IntPtr.Zero;
            bool succeeded = false;
            try
            {
                if (Native.SHParseDisplayName(location, IntPtr.Zero, out pidl, 0, out _) != 0 || pidl == IntPtr.Zero) return;
                Guid folderId = Native.IID_IShellFolder;
                if (Native.SHBindToParent(pidl, ref folderId, out IntPtr folderPointer, out IntPtr childPidl) != 0) return;
                folder = (IShellFolder)Marshal.GetObjectForIUnknown(folderPointer);
                Marshal.Release(folderPointer);

                Guid menuId = Native.IID_IContextMenu;
                if (folder.GetUIObjectOf(owner, 1, [childPidl], ref menuId, IntPtr.Zero, out IntPtr menuPointer) != 0) return;
                contextMenu = Marshal.GetObjectForIUnknown(menuPointer);
                Marshal.Release(menuPointer);
                var context = (IContextMenu)contextMenu;

                var invoke = new Native.CMINVOKECOMMANDINFOEX
                {
                    cbSize = Marshal.SizeOf<Native.CMINVOKECOMMANDINFOEX>(),
                    fMask = Native.CMIC_MASK_UNICODE,
                    hwnd = owner,
                    lpDirectoryW = IntPtr.Zero,
                    nShow = 1,
                };
                if (string.IsNullOrEmpty(verb))
                {
                    menu = Native.CreatePopupMenu();
                    if (context.QueryContextMenu(menu, 0, 1, 0x7FFF, Native.CMF_DEFAULTONLY) < 0) return;
                    uint defaultId = Native.GetMenuDefaultItem(menu, 0, 0);
                    if (defaultId == 0xFFFFFFFF || defaultId < 1) return;
                    invoke.lpVerb = (IntPtr)(defaultId - 1);
                    invoke.lpVerbW = (IntPtr)(defaultId - 1);
                }
                else
                {
                    verbAnsi = Marshal.StringToHGlobalAnsi(verb);
                    verbWide = Marshal.StringToHGlobalUni(verb);
                    invoke.lpVerb = verbAnsi;
                    invoke.lpVerbW = verbWide;
                }

                // Signal before InvokeCommand so the UI thread never deadlocks if zipfldr shows a modal password
                // or executable-warning dialog parented to `owner`. An async failure in InvokeCommand is therefore
                // handled by Windows' own shell error UI rather than falling back to InvokeShellItem.
                ready.TrySetResult(true);
                succeeded = context.InvokeCommand(ref invoke) >= 0;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (ex is not (COMException or InvalidCastException)) CrashLog.Write(ex);
                succeeded = false;
            }
            finally
            {
                ready.TrySetResult(false);
                if (verbAnsi != IntPtr.Zero) Marshal.FreeHGlobal(verbAnsi);
                if (verbWide != IntPtr.Zero) Marshal.FreeHGlobal(verbWide);
                if (menu != IntPtr.Zero) Native.DestroyMenu(menu);
            }

            try
            {
                if (succeeded)
                {
                    long until = DateTime.UtcNow.AddMinutes(1).Ticks;
                    while (DateTime.UtcNow.Ticks < until)
                    {
                        while (Native.PeekMessage(out Native.MSG message, IntPtr.Zero, 0, 0, 1))
                        {
                            Native.TranslateMessage(ref message);
                            Native.DispatchMessage(ref message);
                        }
                        Thread.Sleep(30);
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                CrashLog.Write(ex);
            }
            finally
            {
                Native.Release(contextMenu);
                Native.Release(folder);
                if (pidl != IntPtr.Zero) Native.ILFree(pidl);
            }
        })
        {
            IsBackground = true,
            Name = "Zip shell open",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task.GetAwaiter().GetResult();
    }

    /// <summary>The folder a shortcut points to, or null when it points to a file or cannot be read.</summary>
    public static string? ShortcutFolder(string path)
    {
        object? link = null;
        try
        {
            link = Activator.CreateInstance(Type.GetTypeFromCLSID(Native.CLSID_ShellLink)!);
            if (link is not IPersistFile persist || persist.Load(path, 0) != 0) return null;
            var target = new StringBuilder(1024);
            if (((IShellLinkW)link).GetPath(target, target.Capacity, IntPtr.Zero, 0) != 0) return null;
            string result = target.ToString();
            return result.Length > 0 && Directory.Exists(result) ? result : null;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            return null;
        }
        finally
        {
            Native.Release(link);
        }
    }

    /// <summary>
    /// Runs the planned batches of a copy or move one after another (see <see cref="Core.TransferPlan"/>). Every batch
    /// is attempted even when an earlier one failed, and all failures are reported together.
    /// </summary>
    public static Task TransferAsync(IReadOnlyList<Core.TransferBatch> batches, bool move, IntPtr owner, OperationProgress progress) => RunOnSta(() =>
    {
        var errors = new List<COMException>();
        try
        {
            for (int i = 0; i < batches.Count && !progress.IsCancelled; i++)
            {
                Core.TransferBatch batch = batches[i];
                // A copy into the folder the items live in is always a copy, also as part of a move request.
                bool batchMove = move && !batch.Sources.All(s => Core.PathTools.SameLocation(Path.GetDirectoryName(s.TrimEnd('\\')) ?? "", batch.TargetFolder));
                bool renameOnCollision = (batch.Flags & Core.OperationFlags.RenameOnCollision) != 0;
                progress.BeginBatch(i, batches.Count, batchMove, renameOnCollision);
                Attempt(errors, () => Perform(owner, batch.Flags, progress, op => Transfer(op, batch.Sources, batch.TargetFolder, batchMove)));
            }
        }
        finally
        {
            progress.FinishTransfer();
        }
        if (errors.Count == 1) throw errors[0];
        if (errors.Count > 1) throw new COMException(string.Join(" ", errors.Select(e => e.Message).Distinct()), errors[0].ErrorCode);
    });

    private static void Attempt(List<COMException> errors, Action work)
    {
        try
        {
            work();
        }
        catch (COMException ex)
        {
            errors.Add(ex);
        }
    }

    private static int Transfer(IFileOperation operation, IReadOnlyList<string> sources, string folder, bool move)
    {
        using var items = ShellItems.Create(sources, requireAll: true);
        if (items.Array is null) return -1;
        if (Native.ParseShellItemPidl(folder, out IntPtr folderPidl) != 0 || folderPidl == IntPtr.Zero) return -1;
        IShellItem? destination = null;
        try
        {
            Guid riid = Native.IID_IShellItem;
            if (Native.SHCreateItemFromIDList(folderPidl, ref riid, out destination) != 0 || destination is null) return -1;
            return move ? operation.MoveItems(items.Array, destination) : operation.CopyItems(items.Array, destination);
        }
        finally
        {
            Native.Release(destination);
            Native.ILFree(folderPidl);
        }
    }

    /// <summary>
    /// Deletes to the Recycle Bin, or permanently with <paramref name="permanently"/>, after the user confirmed it in the
    /// app. Permanent deletion of local filesystem paths uses a fast direct Win32 pass (handling read-only files and
    /// long paths without traversing junctions or cloud placeholders) and falls back to Windows' IFileOperation for
    /// Recycle Bin deletes, cloud folders, shell places, and items requiring administrator elevation.
    /// </summary>
    public static Task DeleteAsync(IReadOnlyList<string> paths, IntPtr owner, bool permanently, OperationProgress progress, Func<string, bool>? isCloudPath = null)
    {
        if (!permanently)
        {
            return RunOnSta(() =>
            {
                try
                {
                    Perform(owner, Core.OperationFlags.ForDelete(permanently: false), progress, operation =>
                    {
                        using var items = ShellItems.Create(paths, requireAll: true);
                        return items.Array is null ? -1 : operation.DeleteItems(items.Array);
                    });
                }
                finally
                {
                    progress.FinishDelete();
                }
            });
        }

        return Task.Run(async () =>
        {
            try
            {
                Core.FastDeleteResult fast = Core.FastPermanentDelete.Delete(
                    paths,
                    isCloudPath,
                    () => progress.IsCancelled,
                    name => progress.Report(0, name));
                foreach (Core.FastDeleteFailure failure in fast.Failures)
                {
                    string message = OperationProgress.DescribeShellFailure(OperationProgress.HResultFromWin32(failure.Win32Error), failure.Path, null, out IReadOnlyList<Core.LockingProcessInfo>? locking);
                    progress.AddFailure(failure.Name, message, failure.Path, failure.Win32Error is 5 or 1314, locking);
                }
                if (!progress.IsCancelled && fast.FallbackToShell.Count > 0)
                {
                    await DeleteFallbackInShellAsync(fast.FallbackToShell, owner, progress);
                    // Reconcile any UAC-elevated items that succeeded before checking whether prior failures exist.
                    progress.FinishDelete();
                }
                if (!progress.IsCancelled && fast.DeferredParents.Count > 0)
                {
                    var (needsElevation, parentFailures) = Core.FastPermanentDelete.TryRemoveEmptyDirectories(
                        fast.DeferredParents,
                        priorFailuresExist: progress.Failures.Count > 0);
                    foreach (Core.FastDeleteFailure failure in parentFailures)
                    {
                        string message = OperationProgress.DescribeShellFailure(OperationProgress.HResultFromWin32(failure.Win32Error), failure.Path, null, out IReadOnlyList<Core.LockingProcessInfo>? locking);
                        progress.AddFailure(failure.Name, message, failure.Path, failure.Win32Error is 5 or 1314, locking);
                    }
                    if (!progress.IsCancelled && needsElevation.Count > 0)
                    {
                        await DeleteFallbackInShellAsync(needsElevation, owner, progress);
                    }
                }
            }
            finally
            {
                progress.FinishDelete();
            }
        });
    }

    /// <summary>
    /// Deletes shell-deferred permanent items individually so one unparseable or vanished path never blocks valid items.
    /// </summary>
    private static Task DeleteFallbackInShellAsync(IReadOnlyList<string> paths, IntPtr owner, OperationProgress progress) => RunOnSta(() =>
    {
        var parsed = new List<IntPtr>(paths.Count);
        try
        {
            foreach (string path in paths)
            {
                if (!Core.PathTools.IsShellPlace(path) && Core.FastPermanentDelete.HasTrailingDotOrSpaceSegment(path))
                {
                    if (!Core.FastPermanentDelete.ExistsExact(path)) continue;
                    string unsafeName = Path.GetFileName(path.TrimEnd('\\'));
                    progress.AddFailure(unsafeName.Length > 0 ? unsafeName : path, OperationProgress.DescribeShellFailure(OperationProgress.HResultFromWin32(50), path));
                    continue;
                }
                int hr = Native.ParseShellItemPidl(path, out IntPtr pidl);
                if (hr == 0 && pidl != IntPtr.Zero)
                {
                    parsed.Add(pidl);
                    continue;
                }
                // If the item already vanished between passes, treat it as deleted; otherwise report the failure.
                if (!Core.PathTools.IsShellPlace(path) && !Core.FastPermanentDelete.ExistsExact(path)) continue;
                string name = Path.GetFileName(path.TrimEnd('\\'));
                int failHr = hr != 0 ? hr : unchecked((int)0x80004005);
                progress.AddFailure(name.Length > 0 ? name : path, OperationProgress.DescribeShellFailure(failHr, path), path, OperationProgress.IsAccessDeniedResult(failHr));
            }
            if (parsed.Count == 0) return;
            IntPtr[] list = [.. parsed];
            Marshal.ThrowExceptionForHR(Native.SHCreateShellItemArrayFromIDLists((uint)list.Length, list, out IShellItemArray? array));
            if (array is null) return;
            try
            {
                Perform(owner, Core.OperationFlags.ForDelete(permanently: true), progress, operation => operation.DeleteItems(array));
            }
            finally
            {
                Native.Release(array);
            }
        }
        finally
        {
            foreach (IntPtr pidl in parsed) Native.ILFree(pidl);
        }
    });

    /// <summary>
    /// Launches a headless UAC-elevated pass of Nax-Explorer over a private named pipe to take ownership of ACL-locked
    /// folders (such as TrustedInstaller leftovers on secondary drives) and delete them permanently. Always waits for
    /// the elevated worker to exit (propagating Cancel over the pipe) before returning.
    /// </summary>
    public static Task ForceDeleteElevatedAsync(
        IReadOnlyList<string> paths,
        IntPtr owner,
        OperationProgress progress,
        IReadOnlyList<string>? extraCloudRoots = null) => RunOnSta(() =>
    {
        if (paths.Count == 0) return;
        string? exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
        {
            progress.AddFailure("Nax-Explorer", Loc.T("ForceDeleteElevationFailed"));
            return;
        }
        string pipeName = $"NaxExplorer.ForceDelete.{Guid.NewGuid():N}";
        var pipeSecurity = new System.IO.Pipes.PipeSecurity();
        if (System.Security.Principal.WindowsIdentity.GetCurrent().User is { } currentUser)
        {
            pipeSecurity.AddAccessRule(new System.IO.Pipes.PipeAccessRule(
                currentUser,
                System.IO.Pipes.PipeAccessRights.FullControl,
                System.Security.AccessControl.AccessControlType.Allow));
        }
        pipeSecurity.AddAccessRule(new System.IO.Pipes.PipeAccessRule(
            new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null),
            System.IO.Pipes.PipeAccessRights.FullControl,
            System.Security.AccessControl.AccessControlType.Allow));
        using System.IO.Pipes.NamedPipeServerStream server = System.IO.Pipes.NamedPipeServerStreamAcl.Create(
            pipeName,
            System.IO.Pipes.PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            System.IO.Pipes.PipeTransmissionMode.Byte,
            System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.FirstPipeInstance,
            inBufferSize: 0,
            outBufferSize: 0,
            pipeSecurity);
        using var connectCts = new CancellationTokenSource();
        Task connectTask = server.WaitForConnectionAsync(connectCts.Token);

        var info = new Native.SHELLEXECUTEINFO
        {
            cbSize = Marshal.SizeOf<Native.SHELLEXECUTEINFO>(),
            fMask = Native.SEE_MASK_NOCLOSEPROCESS,
            hwnd = owner,
            lpVerb = "runas",
            lpFile = exe,
            lpParameters = $"{Core.ElevatedForceDelete.WorkerSwitch} {pipeName}",
            nShow = 0, // SW_HIDE
        };
        if (!Native.ShellExecuteEx(ref info))
        {
            connectCts.Cancel();
            int err = Marshal.GetLastWin32Error();
            if (err == 1223 /* ERROR_CANCELLED */)
            {
                progress.Cancel();
                return;
            }
            progress.AddFailure(Path.GetFileName(paths[0].TrimEnd('\\')), Loc.T("ForceDeleteElevationFailed"));
            return;
        }

        IntPtr hProcess = info.hProcess;
        Core.ForceDeleteResponse? response = null;
        try
        {
            // Wait until the elevated helper connects to our pipe, exits unexpectedly, or times out.
            long connectDeadline = Environment.TickCount64 + 20_000;
            while (!connectTask.IsCompleted)
            {
                if (hProcess != IntPtr.Zero && Native.WaitForSingleObject(hProcess, 100) == 0)
                {
                    connectCts.Cancel();
                    break;
                }
                if (hProcess == IntPtr.Zero)
                {
                    if (progress.IsCancelled || Environment.TickCount64 >= connectDeadline)
                    {
                        connectCts.Cancel();
                        break;
                    }
                    Thread.Sleep(50);
                }
            }

            if (connectTask.IsCompletedSuccessfully && server.IsConnected)
            {
                var utf8NoBom = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                bool cancelledBeforeSend = progress.IsCancelled;
                var request = cancelledBeforeSend
                    ? new Core.ForceDeleteRequest([])
                    : new Core.ForceDeleteRequest(
                        [.. paths],
                        extraCloudRoots is null ? null : [.. extraCloudRoots],
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
                byte[] reqBytes = utf8NoBom.GetBytes(System.Text.Json.JsonSerializer.Serialize(request) + "\n");
                server.WriteAsync(reqBytes).AsTask().GetAwaiter().GetResult();
                server.FlushAsync().GetAwaiter().GetResult();

                var cancelGate = new Lock();
                bool pipeClosed = false;
                bool cancelSent = false;
                byte[] cancelBytes = utf8NoBom.GetBytes(Core.ElevatedForceDelete.CancelCommand + "\n");
                void SendCancel()
                {
                    lock (cancelGate)
                    {
                        if (pipeClosed || cancelSent) return;
                        cancelSent = true;
                        try
                        {
                            server.WriteAsync(cancelBytes).AsTask().Wait(TimeSpan.FromSeconds(2));
                            server.FlushAsync().Wait(TimeSpan.FromSeconds(1));
                        }
                        catch (AggregateException) { }
                        catch (IOException) { }
                        catch (ObjectDisposedException) { }
                        catch (InvalidOperationException) { }
                    }
                }

                progress.CancelledChanged += SendCancel;
                try
                {
                    if (progress.IsCancelled) SendCancel();
                    using var reader = new StreamReader(server, utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
                    string? resLine = reader.ReadLineAsync().GetAwaiter().GetResult();
                    if (!string.IsNullOrWhiteSpace(resLine))
                    {
                        try { response = System.Text.Json.JsonSerializer.Deserialize<Core.ForceDeleteResponse>(resLine); }
                        catch (System.Text.Json.JsonException) { }
                    }
                }
                finally
                {
                    progress.CancelledChanged -= SendCancel;
                    lock (cancelGate) pipeClosed = true;
                }
            }
        }
        catch (IOException)
        {
        }
        finally
        {
            connectCts.Cancel();
            // Always wait for the elevated worker process to exit so deletion never continues after the card or lease closes.
            if (hProcess != IntPtr.Zero)
            {
                Native.WaitForSingleObject(hProcess, unchecked((uint)-1));
                Native.CloseHandle(hProcess);
            }
        }

        if (response is null)
        {
            if (progress.IsCancelled) return;
            foreach (string path in paths)
            {
                if (Core.FastPermanentDelete.ExistsExact(path))
                    progress.AddFailure(Path.GetFileName(path.TrimEnd('\\')), Loc.T("OperationAccessDenied"), path, isAccessDenied: false);
            }
            return;
        }
        if (response.Cancelled)
        {
            progress.Cancel();
        }
        foreach (Core.ForceDeleteItemError error in response.Errors)
        {
            progress.AddFailure(error.Name, OperationProgress.DescribeForceDeleteError(error), error.Path, isAccessDenied: false);
        }
    });

    /// <summary>Renames one item. The caller checks first that the new name is free.</summary>
    public static Task RenameAsync(string path, string newName, IntPtr owner) => RunOnSta(() =>
    {
        Perform(owner, Core.OperationFlags.ForRename(), null, operation =>
        {
            if (Native.ParseShellItemPidl(path, out IntPtr pidl) != 0 || pidl == IntPtr.Zero) return -1;
            IShellItem? item = null;
            try
            {
                Guid riid = Native.IID_IShellItem;
                if (Native.SHCreateItemFromIDList(pidl, ref riid, out item) != 0 || item is null) return -1;
                return operation.RenameItem(item, newName, IntPtr.Zero);
            }
            finally
            {
                Native.Release(item);
                Native.ILFree(pidl);
            }
        });
    });

    /// <summary>
    /// Runs one operation with exactly the given flags (see <see cref="Core.OperationFlags"/>). With
    /// <paramref name="progress"/>, the app follows it for its own progress window and can cancel it. Items that failed
    /// are collected there; a failure of the whole operation is thrown.
    /// </summary>
    private static void Perform(IntPtr owner, uint flags, OperationProgress? progress, Func<IFileOperation, int> queue)
    {
        var operation = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(Native.CLSID_FileOperation)!)!;
        uint cookie = 0;
        bool advised = false;
        // The progress collects the failures of every batch of a request; only those of this run excuse its result.
        int failuresBefore = progress?.Failures.Count ?? 0;
        try
        {
            Marshal.ThrowExceptionForHR(operation.SetOwnerWindow(owner));
            Marshal.ThrowExceptionForHR(operation.SetOperationFlags(flags));
            if (progress is not null)
            {
                Marshal.ThrowExceptionForHR(operation.Advise(progress, out cookie));
                advised = true;
            }
            // A failure is reported to the caller, which shows it, instead of the operation silently doing nothing.
            int queued = queue(operation);
            if (queued != 0) throw new COMException(Loc.T("OperationNotStarted"), queued == -1 ? unchecked((int)0x80004005) : queued);
            int done = operation.PerformOperations();
            // Only a failure counts: the copy engine also returns success codes other than S_OK, for example when an
            // item was skipped. Failed items are already listed by the progress; anything else is thrown.
            bool listed = progress is not null && progress.Failures.Count > failuresBefore;
            // IFileOperation reports GetAnyOperationsAborted=true whenever an item failed under FOF_NOERRORUI, even
            // when the user never cancelled. Only treat aborted as user cancellation when no item failure was listed.
            if (progress is not null && (IsCancel(done) || (!listed && operation.GetAnyOperationsAborted(out bool aborted) == 0 && aborted))) progress.Cancel();
            if (done < 0 && !IsCancel(done) && !listed) throw new COMException(OperationProgress.DescribeShellFailure(done), done);
        }
        finally
        {
            if (advised) operation.Unadvise(cookie);
            Native.Release(operation);
        }
    }

    /// <summary>
    /// Safely closes user-confirmed locking processes: verifies each process is still non-protected and matches its
    /// recorded start timestamp (preventing PID-reuse races), tries CloseMainWindow first, and falls back to Kill.
    /// </summary>
    public static (bool AllClosed, List<string> FailedNames) CloseLockingProcesses(IReadOnlyList<Core.LockingProcessInfo> processes)
    {
        var failed = new List<string>();
        int selfPid = Environment.ProcessId;
        foreach (Core.LockingProcessInfo info in processes)
        {
            if (Core.LockingProcessGuard.IsProtectedProcess(info, selfPid))
            {
                failed.Add(info.AppName);
                continue;
            }
            try
            {
                using var proc = System.Diagnostics.Process.GetProcessById(info.Pid);
                if (proc.HasExited) continue;

                // Require a recorded start timestamp to guard against PID reuse between Restart Manager discovery and confirmation.
                if (info.StartTimeUtcFileTime == 0)
                {
                    failed.Add(info.AppName);
                    continue;
                }
                try
                {
                    long actualStart = proc.StartTime.ToFileTimeUtc();
                    if (Math.Abs(actualStart - info.StartTimeUtcFileTime) > 10_000_000L)
                        continue;
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    if (!TryIsExited(proc)) failed.Add(info.AppName);
                    continue;
                }

                string? liveExe = null;
                try { liveExe = proc.MainModule?.FileName; }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
                if (Core.LockingProcessGuard.IsProtectedProcess(info with { ProcessName = proc.ProcessName, ExecutablePath = liveExe ?? info.ExecutablePath }, selfPid))
                {
                    failed.Add(info.AppName);
                    continue;
                }

                if (proc.MainWindowHandle != IntPtr.Zero)
                {
                    proc.CloseMainWindow();
                    if (proc.WaitForExit(1500)) continue;
                }
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: false);
                    if (!proc.WaitForExit(3000) && !proc.HasExited)
                        failed.Add(info.AppName);
                }
            }
            catch (ArgumentException)
            {
                // Process already exited.
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                if (!IsPidGone(info.Pid)) failed.Add(info.AppName);
            }
        }
        return (failed.Count == 0, failed);
    }

    private static bool TryIsExited(System.Diagnostics.Process proc)
    {
        try { return proc.HasExited; }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    }

    private static bool IsPidGone(int pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return p.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>True for the results Windows gives when the user cancelled in its own dialog, which is no error.</summary>
    private static bool IsCancel(int hr) =>
        hr == unchecked((int)0x800704C7) // ERROR_CANCELLED
        || hr == unchecked((int)0x80270000); // COPYENGINE_E_USER_CANCELLED

    /// <summary>Runs shell work on its own STA thread, so a long copy never blocks the window.</summary>
    private static Task RunOnSta(Action work)
    {
        var done = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            try
            {
                work();
                done.SetResult();
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        })
        { IsBackground = true, Name = "File operation" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }
}

/// <summary>A shell item array built from paths, with the PIDLs it needs freed afterwards.</summary>
internal sealed class ShellItems : IDisposable
{
    private readonly List<IntPtr> _pidls;

    public IShellItemArray? Array { get; }

    public IReadOnlyList<IntPtr> Pidls => _pidls;

    private ShellItems(List<IntPtr> pidls, IShellItemArray? array)
    {
        _pidls = pidls;
        Array = array;
    }

    public static ShellItems Create(IEnumerable<string> paths, bool requireAll = false)
    {
        var pidls = new List<IntPtr>();
        try
        {
            foreach (string path in paths)
            {
                int parsed = Native.ParseShellItemPidl(path, out IntPtr pidl);
                if (parsed == 0 && pidl != IntPtr.Zero) pidls.Add(pidl);
                else if (pidl != IntPtr.Zero) Native.ILFree(pidl);
                if (requireAll && (parsed != 0 || pidl == IntPtr.Zero))
                    throw new COMException(Loc.T("OperationNotStarted"), parsed < 0 ? parsed : unchecked((int)0x80004005));
            }
            IShellItemArray? array = null;
            if (pidls.Count > 0)
            {
                int created = Native.SHCreateShellItemArrayFromIDLists((uint)pidls.Count, [.. pidls], out IShellItemArray items);
                if (created == 0) array = items;
                else if (requireAll) throw new COMException(Loc.T("OperationNotStarted"), created);
            }
            return new ShellItems(pidls, array);
        }
        catch
        {
            foreach (IntPtr pidl in pidls) Native.ILFree(pidl);
            throw;
        }
    }

    public void Dispose()
    {
        Native.Release(Array);
        foreach (IntPtr pidl in _pidls) Native.ILFree(pidl);
        _pidls.Clear();
    }
}

/// <summary>
/// The Windows context menu of files and folders ("Show more options"), with every shell extension such as 7-Zip or
/// "Open with". Submenus like "Send to" are filled only when the window forwards menu messages, which the main window
/// does through <see cref="TryHandleMessage"/>.
/// </summary>
internal static class ShellContextMenu
{
    private static object? s_active;

    /// <summary>Shows the menu at a screen point. "rename" is handed back to the app, which renames in place.</summary>
    public static void Show(IntPtr owner, IReadOnlyList<string> paths, Native.POINT screen, Action renameInPlace)
    {
        if (paths.Count == 0) return;
        // Every item must share the folder of the first one; others are left out, as the shell menu needs one folder.
        string parent = Path.GetDirectoryName(paths[0].TrimEnd('\\')) ?? "";
        var sameFolder = paths.Where(p => string.Equals(Path.GetDirectoryName(p.TrimEnd('\\')) ?? "", parent, StringComparison.OrdinalIgnoreCase)).ToList();
        using var items = ShellItems.Create(sameFolder);
        if (items.Pidls.Count == 0) return;
        Guid folderId = Native.IID_IShellFolder;
        if (Native.SHBindToParent(items.Pidls[0], ref folderId, out IntPtr folderPointer, out _) != 0) return;
        IShellFolder? folder = (IShellFolder)Marshal.GetObjectForIUnknown(folderPointer);
        Marshal.Release(folderPointer);
        IntPtr menu = Native.CreatePopupMenu();
        object? contextMenu = null;
        try
        {
            IntPtr[] children = items.Pidls.Select(Native.ILFindLastID).ToArray();
            Guid menuId = Native.IID_IContextMenu;
            if (folder.GetUIObjectOf(owner, (uint)children.Length, children, ref menuId, IntPtr.Zero, out IntPtr menuPointer) != 0) return;
            contextMenu = Marshal.GetObjectForIUnknown(menuPointer);
            Marshal.Release(menuPointer);
            var context = (IContextMenu)contextMenu;
            uint flags = Native.CMF_NORMAL | Native.CMF_EXPLORE | Native.CMF_CANRENAME;
            if (Native.IsKeyDown(0x10)) flags |= Native.CMF_EXTENDEDVERBS;
            if (context.QueryContextMenu(menu, 0, 1, 0x7FFF, flags) < 0) return;
            s_active = contextMenu;
            Native.SetForegroundWindow(owner);
            uint command = Native.TrackPopupMenuEx(menu, Native.TPM_RETURNCMD | Native.TPM_RIGHTBUTTON, screen.X, screen.Y, owner, IntPtr.Zero);
            Native.PostMessage(owner, Native.WM_NULL, IntPtr.Zero, IntPtr.Zero);
            s_active = null;
            if (command == 0) return;
            if (Verb(context, command - 1) is "rename")
            {
                renameInPlace();
                return;
            }
            var invoke = new Native.CMINVOKECOMMANDINFOEX
            {
                cbSize = Marshal.SizeOf<Native.CMINVOKECOMMANDINFOEX>(),
                fMask = Native.CMIC_MASK_UNICODE | Native.CMIC_MASK_PTINVOKE,
                hwnd = owner,
                lpVerb = (IntPtr)(command - 1),
                lpVerbW = (IntPtr)(command - 1),
                lpDirectoryW = IntPtr.Zero,
                nShow = 1,
                ptInvoke = screen,
            };
            context.InvokeCommand(ref invoke);
            // Windows' zipfldr handler deletes its extracted temporary file as soon as its IShellFolder is released.
            // Keep the COM objects alive on the UI thread for one minute so the target program has time to open it.
            if (sameFolder.Count > 0 && Core.CompressedFolders.IsEntry(sameFolder[0]) && SynchronizationContext.Current is { } syncContext)
            {
                object? deferredMenu = contextMenu;
                IShellFolder? deferredFolder = folder;
                contextMenu = null;
                folder = null;
                _ = Task.Delay(TimeSpan.FromMinutes(1)).ContinueWith(_ => syncContext.Post(_ =>
                {
                    Native.Release(deferredMenu);
                    Native.Release(deferredFolder);
                }, null), TaskScheduler.Default);
            }
        }
        catch (COMException)
        {
        }
        finally
        {
            s_active = null;
            Native.DestroyMenu(menu);
            Native.Release(contextMenu);
            Native.Release(folder);
        }
    }

    private static string? Verb(IContextMenu menu, uint offset)
    {
        IntPtr buffer = Marshal.AllocHGlobal(512);
        try
        {
            if (menu.GetCommandString((UIntPtr)offset, Native.GCS_VERBW, IntPtr.Zero, buffer, 256) != 0) return null;
            return Marshal.PtrToStringUni(buffer);
        }
        catch (COMException)
        {
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public static bool TryHandleMessage(int message, IntPtr wParam, IntPtr lParam, out IntPtr result)
    {
        result = IntPtr.Zero;
        object? active = s_active;
        if (active is null || message is not (Native.WM_INITMENUPOPUP or Native.WM_DRAWITEM or Native.WM_MEASUREITEM or Native.WM_MENUCHAR)) return false;
        try
        {
            if (active is IContextMenu3 menu3) return menu3.HandleMenuMsg2((uint)message, wParam, lParam, out result) == 0;
            if (active is IContextMenu2 menu2) return menu2.HandleMenuMsg((uint)message, wParam, lParam) == 0;
        }
        catch (COMException)
        {
        }
        return false;
    }
}

/// <summary>Files on the Windows clipboard in the format Explorer uses, so copy and paste work between both apps.</summary>
internal static class FileClipboard
{
    private static readonly uint DropEffectFormat = Native.RegisterClipboardFormat("Preferred DropEffect");
    private static readonly uint ShellIdFormat = Native.RegisterClipboardFormat(ShellClipboardIds.Format);

    public static bool Put(IReadOnlyList<string> paths, bool cut, IntPtr owner)
    {
        if (paths.Count == 0) return false;
        byte[]? shellIds = null;
        if (paths.Any(Core.PathTools.IsShellPlace))
        {
            try { shellIds = ShellClipboardIds.Encode(paths); }
            catch (Exception ex) when (ex is COMException or IOException or ArgumentException) { return false; }
        }
        if (!Open(owner)) return false;
        try
        {
            Native.EmptyClipboard();
            // Filesystem paths use HDROP; ZIP entries use shell identities, never nonexistent paths in HDROP.
            string list = string.Join('\0', paths) + "\0\0";
            int header = Marshal.SizeOf<Native.DROPFILES>();
            int bytes = shellIds?.Length ?? header + list.Length * 2;
            IntPtr drop = Native.GlobalAlloc(Native.GMEM_MOVEABLE | Native.GMEM_ZEROINIT, (UIntPtr)bytes);
            if (drop == IntPtr.Zero) return false;
            IntPtr target = Native.GlobalLock(drop);
            if (target == IntPtr.Zero) { Native.GlobalFree(drop); return false; }
            if (shellIds is not null) Marshal.Copy(shellIds, 0, target, shellIds.Length);
            else
            {
                Marshal.StructureToPtr(new Native.DROPFILES { pFiles = header, fWide = 1 }, target, false);
                Marshal.Copy(list.ToCharArray(), 0, target + header, list.Length);
            }
            Native.GlobalUnlock(drop);
            if (Native.SetClipboardData(shellIds is null ? Native.CF_HDROP : ShellIdFormat, drop) == IntPtr.Zero)
            {
                Native.GlobalFree(drop);
                return false;
            }
            IntPtr effect = Native.GlobalAlloc(Native.GMEM_MOVEABLE, 4);
            if (effect != IntPtr.Zero)
            {
                IntPtr effectPtr = Native.GlobalLock(effect);
                if (effectPtr != IntPtr.Zero)
                {
                    Marshal.WriteInt32(effectPtr, (int)(cut ? Native.DROPEFFECT_MOVE : Native.DROPEFFECT_COPY));
                    Native.GlobalUnlock(effect);
                    if (Native.SetClipboardData(DropEffectFormat, effect) == IntPtr.Zero) Native.GlobalFree(effect);
                }
                else
                {
                    Native.GlobalFree(effect);
                }
            }
            return true;
        }
        finally
        {
            Native.CloseClipboard();
        }
    }

    /// <summary>The files on the clipboard and whether they were cut, or null when it holds no files.</summary>
    public static (List<string> Paths, bool Cut, Core.CutPasteCompletion Completion)? Get(IntPtr owner)
    {
        if (!HasFiles || !Open(owner)) return null;
        try
        {
            IntPtr drop = Native.GetClipboardData(Native.CF_HDROP);
            List<string> paths;
            if (drop == IntPtr.Zero)
            {
                IntPtr ids = Native.GetClipboardData(ShellIdFormat);
                if (ids == IntPtr.Zero || Native.GlobalSize(ids).ToUInt64() is not (> 0 and <= int.MaxValue)) return null;
                IntPtr buffer = Native.GlobalLock(ids);
                if (buffer == IntPtr.Zero) return null;
                try
                {
                    if (ShellClipboardIds.Decode(buffer, (int)Native.GlobalSize(ids)) is not { } decoded) return null;
                    paths = decoded;
                }
                finally { Native.GlobalUnlock(ids); }
            }
            else
            {
                uint count = Native.DragQueryFile(drop, 0xFFFFFFFF, null, 0);
                paths = new List<string>((int)count);
                for (uint i = 0; i < count; i++)
                {
                    uint length = Native.DragQueryFile(drop, i, null, 0);
                    var builder = new StringBuilder((int)length + 1);
                    Native.DragQueryFile(drop, i, builder, length + 1);
                    paths.Add(builder.ToString());
                }
            }
            bool cut = false;
            IntPtr effect = Native.GetClipboardData(DropEffectFormat);
            if (effect != IntPtr.Zero)
            {
                IntPtr value = Native.GlobalLock(effect);
                if (value != IntPtr.Zero)
                {
                    cut = (Marshal.ReadInt32(value) & Native.DROPEFFECT_MOVE) != 0;
                    Native.GlobalUnlock(effect);
                }
            }
            return (paths, cut, new Core.CutPasteCompletion(paths, Native.GetClipboardSequenceNumber()));
        }
        finally
        {
            Native.CloseClipboard();
        }
    }

    public static bool HasFiles => Native.IsClipboardFormatAvailable(Native.CF_HDROP) || Native.IsClipboardFormatAvailable(ShellIdFormat);

    /// <summary>Empties the clipboard after cut files were pasted, as Explorer does.</summary>
    public static bool ClearIfUnchanged(IntPtr owner, Core.CutPasteCompletion completion)
    {
        if (!Open(owner)) return false;
        try
        {
            return completion.OwnsClipboard(Native.GetClipboardSequenceNumber()) && Native.EmptyClipboard();
        }
        finally { Native.CloseClipboard(); }
    }

    private static bool Open(IntPtr owner)
    {
        // Another program may hold the clipboard for a moment.
        for (int attempt = 0; attempt < 10; attempt++)
        {
            if (Native.OpenClipboard(owner)) return true;
            Thread.Sleep(15);
        }
        return false;
    }
}
