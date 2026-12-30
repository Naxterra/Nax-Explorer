using System.Reflection;
using System.Runtime.InteropServices;
using NaxExplorer.Core;
using NaxExplorer.Shell;

namespace NaxExplorer.Tests;

internal static class ShellTests
{
    public static IEnumerable<(string, string, Action)> All()
    {
        yield return ("file_drag_prepares_mixed_storage_items_without_changing_payload", "Files and folders, including Unicode names, become a complete ordered native drag payload while their contents and timestamps stay unchanged.", () =>
        {
            string root = Fixtures.TempFolder("drag-payload");
            string file = Fixtures.Write(root, "Ünicode note.txt", "drag payload");
            string child = Fixtures.Write(root, @"folder\child.txt", "nested payload");
            string folder = Path.GetDirectoryName(child)!;
            DateTime stamp = File.GetLastWriteTimeUtc(file);
            string[] paths = [file, folder, child];
            var items = FileDragPayload.ReadAsync(paths).GetAwaiter().GetResult();
            Check.Sequence(paths, items.Select(item => item.Path));
            Check.That(items[0] is Windows.Storage.StorageFile && items[1] is Windows.Storage.StorageFolder, "native drag types were lost");
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage
            {
                RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy,
            };
            package.SetStorageItems(items, readOnly: false);
            var view = package.GetView();
            Check.That(view.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems), "storage format was not ready when the drag began");
            Check.Sequence(paths, view.GetStorageItemsAsync().AsTask().GetAwaiter().GetResult().Select(item => item.Path));
            Check.Equal("drag payload", File.ReadAllText(file));
            Check.Equal("nested payload", File.ReadAllText(child));
            Check.Equal(stamp, File.GetLastWriteTimeUtc(file));
        });
        yield return ("file_drag_rejects_incomplete_or_cancelled_payloads", "A missing selected file cannot silently become a partial drag, and cancellation prevents preparation from proceeding.", () =>
        {
            string root = Fixtures.TempFolder("drag-missing");
            string file = Fixtures.Write(root, "present.txt", "keep me");
            bool rejected = false;
            try { FileDragPayload.ReadAsync([file, Path.Combine(root, "missing.txt")]).GetAwaiter().GetResult(); }
            catch (Exception ex) when (ex is FileNotFoundException or System.Runtime.InteropServices.COMException) { rejected = true; }
            Check.That(rejected, "missing file silently produced a partial payload");
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            bool stopped = false;
            try { FileDragPayload.ReadAsync([file], cancelled.Token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { stopped = true; }
            Check.That(stopped, "cancelled drag preparation continued");
            Check.Equal("keep me", File.ReadAllText(file));
        });
        yield return ("file_drag_items_that_take_too_long_are_left_for_later_but_missing_ones_still_fail", "Storage items resolved within the time limit come back complete and in order; when the limit runs out the answer is 'later' instead of an error, and a missing file still fails instead of being left out.", () =>
        {
            string root = Fixtures.TempFolder("drag-budget");
            string first = Fixtures.Write(root, "first.txt", "one");
            string second = Fixtures.Write(root, "second.txt", "two");
            var items = FileDragPayload.ReadWithinAsync([first, second], TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
            Check.Sequence(new[] { first, second }, items!.Select(item => item.Path));
            Check.That(FileDragPayload.ReadWithinAsync([first, second], TimeSpan.Zero).GetAwaiter().GetResult() is null, "an exhausted time limit was not reported as 'later'");
            bool rejected = false;
            try { FileDragPayload.ReadWithinAsync([first, Path.Combine(root, "missing.txt")], TimeSpan.FromSeconds(30)).GetAwaiter().GetResult(); }
            catch (Exception ex) when (ex is FileNotFoundException or System.Runtime.InteropServices.COMException) { rejected = true; }
            Check.That(rejected, "a missing file was silently left out");
            Check.Equal("one", File.ReadAllText(first));
        });
        yield return ("file_drag_time_limit_holds_even_when_a_check_blocks_and_ignores_cancellation", "Work stuck in a call that ignores cancellation, as on a stalled network share, still gets the answer 'later' at the end of the time limit instead of holding the drag until the call returns.", () =>
        {
            using var release = new ManualResetEventSlim();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            string? result = FileDragPayload.WithinAsync<string>(_ =>
            {
                release.Wait(TimeSpan.FromSeconds(10)); // blocks without looking at the token
                return Task.FromResult("too late");
            }, TimeSpan.FromMilliseconds(200)).GetAwaiter().GetResult();
            clock.Stop();
            release.Set();
            Check.That(result is null, "the stuck work was waited for");
            Check.That(clock.Elapsed < TimeSpan.FromSeconds(3), $"the answer took {clock.Elapsed.TotalSeconds:0.0} s instead of about 0.2 s");
            Check.Equal("in time", FileDragPayload.WithinAsync<string>(_ => Task.FromResult("in time"), TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
        });
        yield return ("native_rename_preserves_payload_and_unrelated_siblings", "Renaming a generated file and folder through the Windows shell changes their names while sibling contents and modification times remain intact.", () =>
        {
            string root = Fixtures.TempFolder("native-rename");
            string source = Fixtures.Write(root, "before.txt", "rename payload");
            string sibling = Fixtures.Write(root, "sibling.txt", "unrelated payload");
            DateTime stamp = File.GetLastWriteTimeUtc(sibling);
            ShellActions.RenameAsync(source, "after.txt", IntPtr.Zero).GetAwaiter().GetResult();
            Check.That(!File.Exists(source), "old file name remained");
            Check.Equal("rename payload", File.ReadAllText(Path.Combine(root, "after.txt")));
            Fixtures.Write(root, @"old-folder\nested.txt", "nested payload");
            ShellActions.RenameAsync(Path.Combine(root, "old-folder"), "new-folder", IntPtr.Zero).GetAwaiter().GetResult();
            Check.Equal("nested payload", File.ReadAllText(Path.Combine(root, @"new-folder\nested.txt")));
            Check.Equal("unrelated payload", File.ReadAllText(sibling));
            Check.Equal(stamp, File.GetLastWriteTimeUtc(sibling));
        });

        yield return ("virtual_navigation_revokes_the_previous_folder_registration", "After a registered folder window navigates to This PC, Show in folder cannot find it under its old filesystem path.", () => OnSta(() =>
        {
            IntPtr window = Native.CreateWindowEx(0, "STATIC", "Folder registration test", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            Check.That(window != IntPtr.Zero, "hidden test window could not be created");
            try
            {
                using var registration = new ShellWindowRegistration(window, (_, _) => { });
                registration.Navigated(Fixtures.TempFolder("registered-folder"));
                object entry = typeof(ShellWindowRegistration).GetField("_fromPath", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(registration)!;
                int Cookie() => (int)entry.GetType().GetProperty("Cookie")!.GetValue(entry)!;
                Check.That(Cookie() != 0, "filesystem registration failed");
                registration.Navigated(PathTools.ThisPc);
                Check.Equal(0, Cookie(), "old filesystem registration remained active");
            }
            finally { Native.DestroyWindow(window); }
        }));

        yield return ("native_copy_move_and_cancel_report_progress", "The actual Windows copy engine copies and moves temporary files with progress callbacks; cancellation retains the source.", () =>
        {
            string root = Fixtures.TempFolder("native-transfer");
            string source = Fixtures.Write(root, @"from\note.txt", "sample content");
            string copied = Path.Combine(root, "copied"), moved = Path.Combine(root, "moved"), cancelled = Path.Combine(root, "cancelled");
            Directory.CreateDirectory(copied);
            Directory.CreateDirectory(moved);
            Directory.CreateDirectory(cancelled);
            var progress = new OperationProgress();
            int callbacks = 0;
            progress.Changed += (_, _) => Interlocked.Increment(ref callbacks);
            ShellActions.TransferAsync(TransferPlan.Plan([source], copied, false, null), false, IntPtr.Zero, progress).GetAwaiter().GetResult();
            Check.Equal("sample content", File.ReadAllText(Path.Combine(copied, "note.txt")));
            Check.That(callbacks > 0 && progress.Failures.Count == 0 && !progress.IsCancelled, "native copy did not report success through its sink");
            ShellActions.TransferAsync(TransferPlan.Plan([source], moved, true, null), true, IntPtr.Zero, new OperationProgress()).GetAwaiter().GetResult();
            Check.That(!File.Exists(source) && File.Exists(Path.Combine(moved, "note.txt")), "native move failed");
            var cancel = new OperationProgress();
            cancel.Changed += (_, _) => cancel.Cancel();
            string cancelSource = Path.Combine(moved, "note.txt");
            ShellActions.TransferAsync(TransferPlan.Plan([cancelSource], cancelled, true, null), true, IntPtr.Zero, cancel).GetAwaiter().GetResult();
            Check.That(cancel.IsCancelled && File.Exists(cancelSource) && !File.Exists(Path.Combine(cancelled, "note.txt")), "cancelled move did not retain its source");
        });

        yield return ("delete_elevation_retry_is_cleared_only_for_the_item_that_was_removed", "Repeated elevation callbacks count once per path. When the retry removes one item, it clears only that item's error even if another item has the same name.", () => OnSta(() =>
        {
            string root = Fixtures.TempFolder("delete-retry");
            string first = Fixtures.Write(root, @"one\Cleanup.dat", "first generated fixture");
            string second = Fixtures.Write(root, @"two\Cleanup.dat", "second generated fixture");
            Guid iid = Native.IID_IShellItem;
            Marshal.ThrowExceptionForHR(Native.SHCreateItemFromParsingName(first, IntPtr.Zero, ref iid, out IShellItem firstItem));
            try
            {
                Marshal.ThrowExceptionForHR(Native.SHCreateItemFromParsingName(second, IntPtr.Zero, ref iid, out IShellItem secondItem));
                try
                {
                    const int needsElevation = unchecked((int)0x80270002);
                    var progress = new OperationProgress();
                    progress.PostDeleteItem(0, firstItem, needsElevation, null);
                    progress.PostDeleteItem(0, firstItem, needsElevation, null);
                    progress.PostDeleteItem(0, secondItem, needsElevation, null);
                    Check.Equal(2, progress.Failures.Count, "repeated callback was counted or same-named paths were merged");

                    // Exercise the real delete completion path after simulating the intermediate shell callbacks.
                    ShellActions.DeleteAsync([first], IntPtr.Zero, permanently: true, progress).GetAwaiter().GetResult();
                    Check.That(!File.Exists(first) && File.Exists(second), "only the selected fixture should have been removed");
                    Check.Equal(1, progress.Failures.Count, "completed retry reported a failure, or the remaining failure was hidden");
                    Check.Equal(Loc.T("OperationRequiresAdministrator"), progress.Failures[0].Message, "wrong message for the copy engine's elevation result");
                }
                finally { Native.Release(secondItem); }
            }
            finally { Native.Release(firstItem); }
        }));

        yield return ("transfer_elevation_retry_clears_only_the_completed_item_and_cancel_clears_pending", "Elevated copy callbacks deduplicate per path, clear when a new copy reaches the destination, keep failed items including pre-existing targets, and clear pending elevation failures on user cancellation.", () => OnSta(() =>
        {
            string root = Fixtures.TempFolder("transfer-retry");
            string first = Fixtures.Write(root, @"src\first.txt", "alpha");
            string second = Fixtures.Write(root, @"src\second.txt", "beta");
            string replaceSource = Fixtures.Write(root, @"src\existing.txt", "new");
            string dest = Path.Combine(root, "dest");
            Directory.CreateDirectory(dest);
            Fixtures.Write(dest, "existing.txt", "old");
            Guid iid = Native.IID_IShellItem;
            Marshal.ThrowExceptionForHR(Native.SHCreateItemFromParsingName(first, IntPtr.Zero, ref iid, out IShellItem firstItem));
            Marshal.ThrowExceptionForHR(Native.SHCreateItemFromParsingName(second, IntPtr.Zero, ref iid, out IShellItem secondItem));
            Marshal.ThrowExceptionForHR(Native.SHCreateItemFromParsingName(replaceSource, IntPtr.Zero, ref iid, out IShellItem replaceItem));
            Marshal.ThrowExceptionForHR(Native.SHCreateItemFromParsingName(dest, IntPtr.Zero, ref iid, out IShellItem destItem));
            try
            {
                const int needsElevation = unchecked((int)0x80270002);
                var progress = new OperationProgress();
                progress.PreCopyItem(0, firstItem, destItem, null);
                progress.PostCopyItem(0, firstItem, destItem, null, needsElevation, null);
                progress.PostCopyItem(0, firstItem, destItem, null, needsElevation, null);
                progress.PreCopyItem(0, secondItem, destItem, null);
                progress.PostCopyItem(0, secondItem, destItem, null, needsElevation, null);
                progress.PreCopyItem(0, replaceItem, destItem, null);
                progress.PostCopyItem(0, replaceItem, destItem, null, needsElevation, null);
                Check.Equal(3, progress.Failures.Count, "expected three unique pending elevation entries");

                File.Copy(first, Path.Combine(dest, "first.txt"));
                progress.FinishTransfer();
                Check.Equal(2, progress.Failures.Count, "new completed copy should clear while missing copy and pre-existing target remain");

                progress.Cancel();
                progress.FinishTransfer();
                Check.Equal(0, progress.Failures.Count, "cancelled UAC elevation should not remain as a failure");
            }
            finally
            {
                Native.Release(destItem);
                Native.Release(replaceItem);
                Native.Release(secondItem);
                Native.Release(firstItem);
            }
        }));

        yield return ("native_transfer_reports_an_unresolvable_source", "A requested source that vanishes before the shell parses it is reported as an error instead of silently dropping it from the batch.", () =>
        {
            string root = Fixtures.TempFolder("missing-source");
            string source = Fixtures.Write(root, @"from\exists.txt", "keep me");
            string missing = Path.Combine(root, @"from\missing.txt");
            string target = Path.Combine(root, "target");
            Directory.CreateDirectory(target);
            bool failed = false;
            try
            {
                ShellActions.TransferAsync(TransferPlan.Plan([source, missing], target, true, null), true, IntPtr.Zero, new OperationProgress()).GetAwaiter().GetResult();
            }
            catch (COMException) { failed = true; }
            Check.That(failed, "missing source was silently omitted");
            Check.That(File.Exists(source), "a batch with an unresolved source partly moved files without reporting it first");
        });

        yield return ("native_copy_reports_a_locked_source_without_replacing_the_target", "A source held exclusively by another program fails visibly through the operation result or progress sink and leaves the destination empty.", () =>
        {
            string root = Fixtures.TempFolder("locked-source");
            string source = Fixtures.Write(root, "locked.txt", "locked content");
            string target = Path.Combine(root, "target");
            Directory.CreateDirectory(target);
            var progress = new OperationProgress();
            bool failed = false;
            using (var locked = new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                try { ShellActions.TransferAsync(TransferPlan.Plan([source], target, false, null), false, IntPtr.Zero, progress).GetAwaiter().GetResult(); }
                catch (COMException) { failed = true; }
            }
            Check.That(failed || progress.Failures.Count > 0, "locked source was reported as successful");
            Check.That(File.Exists(source) && Directory.GetFileSystemEntries(target).Length == 0, "failed copy changed a source or left a partial destination");
        });

        yield return ("shell_bitmap_premultiplies_straight_alpha_and_preserves_opaque_and_premultiplied", "Straight-alpha shell bitmaps with white transparent corners are premultiplied for WinUI, while opaque thumbnails and already-premultiplied PARGB32 bitmaps keep their intended colors.", () =>
        {
            byte[] straight =
            [
                255, 255, 255, 0,
                240, 251, 255, 16,
                115, 218, 255, 255,
            ];
            BgraPixels.Normalize(straight);
            Check.Sequence<byte>([0, 0, 0, 0, 15, 16, 16, 16, 115, 218, 255, 255], straight, "straight-alpha premultiplication");

            byte[] opaque = [10, 20, 30, 0, 40, 50, 60, 0];
            BgraPixels.Normalize(opaque);
            Check.Sequence<byte>([10, 20, 30, 255, 40, 50, 60, 255], opaque, "opaque bitmap alpha fill");

            byte[] premultiplied = [32, 64, 96, 128, 0, 0, 0, 0];
            BgraPixels.Normalize(premultiplied);
            Check.Sequence<byte>([32, 64, 96, 128, 0, 0, 0, 0], premultiplied, "already-premultiplied bitmap preserved");
        });

        yield return ("copy_engine_error_codes_produce_localized_messages_and_identify_locking_process", "Windows shell copy-engine error codes map to readable localized explanations instead of raw hex, and sharing violations safely check Restart Manager for the locking app.", () =>
        {
            Check.Equal(Loc.T("OperationFileInUse"), OperationProgress.DescribeShellFailure(unchecked((int)0x80270028)), "sharing violation dest");
            Check.Equal(Loc.T("OperationFileInUse"), OperationProgress.DescribeShellFailure(unchecked((int)0x80270027)), "sharing violation src");
            Check.Equal(Loc.T("OperationAccessDenied"), OperationProgress.DescribeShellFailure(unchecked((int)0x80270021)), "access denied");
            Check.Equal(Loc.T("OperationPathNotFound"), OperationProgress.DescribeShellFailure(unchecked((int)0x80270023)), "path not found");
            Check.Equal(Loc.T("OperationDiskFull"), OperationProgress.DescribeShellFailure(unchecked((int)0x80270032)), "disk full");
            Check.Equal(Loc.T("OperationTooLargeForRecycleBin"), OperationProgress.DescribeShellFailure(unchecked((int)0x80270037)), "too large for recycle bin");
            Check.Equal(Loc.T("OperationPathTooLong"), OperationProgress.DescribeShellFailure(unchecked((int)0x8027001D)), "path too long");
            Check.Equal(Loc.T("OperationDirNotEmpty"), OperationProgress.DescribeShellFailure(unchecked((int)0x8027003D)), "dir not empty");

            string root = Fixtures.TempFolder("rm-lock");
            string file = Fixtures.Write(root, "locked.bin", "payload");
            using (var stream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                string message = OperationProgress.DescribeShellFailure(unchecked((int)0x80270028), file);
                Check.That(!message.Contains("0x8027", StringComparison.OrdinalIgnoreCase), $"unexpected raw hex message: {message}");
                Check.That(message != Loc.T("OperationFileInUse"), $"Restart Manager should identify the locking process, got generic fallback: {message}");
            }

            // A destination sharing violation during copy must query Restart Manager on the destination file, not the unlocked source.
            string srcFile = Fixtures.Write(root, @"src\report.txt", "new content");
            string destDir = Path.Combine(root, "dest");
            Directory.CreateDirectory(destDir);
            string destFile = Fixtures.Write(destDir, "report.txt", "locked target");
            OnSta(() =>
            {
                Guid iid = Native.IID_IShellItem;
                Marshal.ThrowExceptionForHR(Native.SHCreateItemFromParsingName(srcFile, IntPtr.Zero, ref iid, out IShellItem srcItem));
                Marshal.ThrowExceptionForHR(Native.SHCreateItemFromParsingName(destDir, IntPtr.Zero, ref iid, out IShellItem destItem));
                try
                {
                    using var destLock = new FileStream(destFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    var progress = new OperationProgress();
                    progress.PostCopyItem(0, srcItem, destItem, null, unchecked((int)0x80270028), null);
                    Check.Equal(1, progress.Failures.Count, "expected one sharing violation failure");
                    Check.That(progress.Failures[0].Message != Loc.T("OperationFileInUse"), $"destination lock should name the locking process, got: {progress.Failures[0].Message}");
                }
                finally
                {
                    Native.Release(destItem);
                    Native.Release(srcItem);
                }
            });

            // Verify real IFileOperation.PerformOperations against a locked destination does NOT falsely set IsCancelled
            // when GetAnyOperationsAborted returns true on item failure (which previously hid the Retry button).
            string liveDest = Fixtures.Write(destDir, "live-locked.txt", "locked live target");
            string liveSrc = Fixtures.Write(root, @"src\live-locked.txt", "replacement");
            using (var liveLock = new FileStream(liveDest, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var liveProgress = new OperationProgress();
                IReadOnlyList<TransferBatch> liveBatches = TransferPlan.Plan([liveSrc], destDir, move: false, ConflictChoice.Replace, [liveSrc]);
                try { ShellActions.TransferAsync(liveBatches, move: false, IntPtr.Zero, liveProgress).GetAwaiter().GetResult(); }
                catch (COMException) { }
                Check.That(!liveProgress.IsCancelled, "a locked destination failure must not falsely mark OperationProgress.IsCancelled");
                Check.Equal(1, liveProgress.Failures.Count, "live locked destination should record one failure");
                Check.That(liveProgress.Failures[0].Message != Loc.T("OperationFileInUse"), $"live locked destination should name the locking process, got: {liveProgress.Failures[0].Message}");
                IReadOnlyList<LockingProcessInfo>? locks = liveProgress.Failures[0].LockingProcesses;
                Check.That(locks is { Count: > 0 } && locks.Any(p => p.Pid == Environment.ProcessId && p.StartTimeUtcFileTime != 0), "Restart Manager should capture locking PID and start timestamp");
                Check.That(!OperationProgress.IsProtectedRestartManagerType(5), "RmConsole (5) must not be treated as a protected system type");
                Check.That(OperationProgress.IsProtectedRestartManagerType(1000), "RmCritical (1000) must be treated as a protected system type");
                Check.That(OperationProgress.IsProtectedRestartManagerType(3) && OperationProgress.IsProtectedRestartManagerType(4), "RmService (3) and RmExplorer (4) must be protected");
                (bool selfClosed, List<string> selfFailed) = ShellActions.CloseLockingProcesses(locks!);
                Check.That(!selfClosed && selfFailed.Count > 0, "CloseLockingProcesses must refuse to terminate the current process");
            }

            // A destination sharing violation during copy from a virtual ZIP shell item (whose SIGDN_FILESYSPATH is null)
            // must still resolve the destination file for Restart Manager and map back to the shell source for Retry.
            string zipPath = Path.Combine(root, "ModFinder_2.zip");
            using (var archive = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Create))
            {
                System.IO.Compression.ZipArchiveEntry entry = archive.CreateEntry("ModFinder/report.txt");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("new zip content");
            }
            string zipEntryLocation = CompressedFolders.Location(Path.Combine(zipPath, @"ModFinder\report.txt"));
            OnSta(() =>
            {
                Guid iid = Native.IID_IShellItem;
                Marshal.ThrowExceptionForHR(Native.ParseShellItemPidl(zipEntryLocation, out IntPtr zipPidl));
                Marshal.ThrowExceptionForHR(Native.SHCreateItemFromIDList(zipPidl, ref iid, out IShellItem zipItem));
                Marshal.ThrowExceptionForHR(Native.SHCreateItemFromParsingName(destDir, IntPtr.Zero, ref iid, out IShellItem destItem));
                try
                {
                    using var destLock = new FileStream(destFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    var progress = new OperationProgress();
                    progress.PostCopyItem(0, zipItem, destItem, null, unchecked((int)0x80270028), null);
                    progress.PostCopyItem(0, zipItem, destItem, null, unchecked((int)0x80070020), null);
                    Check.Equal(2, progress.Failures.Count, "expected two sharing violation failures from ZIP source");
                    Check.That(progress.Failures[0].Message != Loc.T("OperationFileInUse"), $"ZIP destination lock (0x80270028) should name the locking process, got: {progress.Failures[0].Message}");
                    Check.That(progress.Failures[1].Message != Loc.T("OperationFileInUse"), $"ZIP destination lock (0x80070020) should name the locking process, got: {progress.Failures[1].Message}");
                    List<string> retryPaths = OperationRetry.SelectFailedSources(
                        [CompressedFolders.Location(Path.Combine(zipPath, @"ModFinder\other.txt")), zipEntryLocation],
                        progress.Failures.Select(f => (f.Name, f.Path, f.SourcePath)).ToArray());
                    Check.Sequence([zipEntryLocation], retryPaths, "ZIP copy failure maps back to the failed shell entry for retry");
                }
                finally
                {
                    Native.Release(destItem);
                    Native.Release(zipItem);
                    Native.ILFree(zipPidl);
                }
            });
        });

        yield return ("shell_filesystem_bind_parse_resolves_deletable_filesystem_item_and_notimpl_localizes", "Pure filesystem bind-data parsing builds a deletable SFGAO_FILESYSTEM shell item for existing folders while rejecting missing or trailing-dot paths, and E_NOTIMPL maps to a localized message.", () =>
        {
            string root = Fixtures.TempFolder("fs-bind");
            string folder = Directory.CreateDirectory(Path.Combine(root, "OrphanedFolder")).FullName;
            string sibling = Fixtures.Write(root, "doc", "keep");
            string trailingDot = Path.Combine(root, "doc.");
            Check.Equal(Loc.T("OperationNotSupported"), OperationProgress.DescribeShellFailure(unchecked((int)0x80004001)), "E_NOTIMPL must localize");
            Check.Equal(Loc.T("OperationNotSupported"), OperationProgress.DescribeShellFailure(unchecked((int)0x80070032)), "ERROR_NOT_SUPPORTED must localize");

            OnSta(() =>
            {
                Check.That(Native.TryParsePureFileSystemPidl(folder, out IntPtr pidl) && pidl != IntPtr.Zero, "pure filesystem PIDL was not created for existing folder");
                try
                {
                    Guid riid = Native.IID_IShellItem;
                    Check.Equal(0, Native.SHCreateItemFromIDList(pidl, ref riid, out IShellItem item), "SHCreateItemFromIDList failed");
                    try
                    {
                        Check.Equal(0, item.GetAttributes(Native.SFGAO_FILESYSTEM | Native.SFGAO_CANDELETE, out uint attrs), "GetAttributes failed");
                        Check.That((attrs & Native.SFGAO_FILESYSTEM) != 0, "expected SFGAO_FILESYSTEM");
                        Check.That((attrs & Native.SFGAO_CANDELETE) != 0, "expected SFGAO_CANDELETE");
                    }
                    finally
                    {
                        Native.Release(item);
                    }
                }
                finally
                {
                    Native.ILFree(pidl);
                }

                Check.That(!Native.TryParsePureFileSystemPidl(Path.Combine(root, "missing"), out IntPtr missingPidl) && missingPidl == IntPtr.Zero, "missing path must not produce a filesystem PIDL");
                Check.That(!Native.TryParsePureFileSystemPidl(trailingDot, out IntPtr dotPidl) && dotPidl == IntPtr.Zero, "trailing-dot path must be refused");
                Check.Equal(unchecked((int)0x80070032), Native.ParseShellItemPidl(trailingDot, out IntPtr parsedDotPidl), "ParseShellItemPidl must refuse trailing-dot path before calling SHParseDisplayName");
                Check.Equal(IntPtr.Zero, parsedDotPidl, "ParseShellItemPidl must leave pidl zero on trailing-dot refusal");
                Check.That(!Native.TryParsePureFileSystemPidl(folder, out IntPtr cloudPidl, _ => true) && cloudPidl == IntPtr.Zero, "active cloud root path must not bypass shell namespace via pure-filesystem bind data");
                Check.That(File.Exists(sibling), "sibling must stay untouched");
            });
        });

        yield return ("native_same_folder_copy_duplicates_file_without_replacing_original", "Copying a file into its own folder creates a uniquely named duplicate while leaving the original file, its content, and its timestamp untouched; overlapping same-folder copy read leases still block delete or move on the source and folder.", () =>
        {
            string root = Fixtures.TempFolder("native-same-folder-copy");
            string source = Fixtures.Write(root, "report.txt", "original payload");
            DateTime stamp = File.GetLastWriteTimeUtc(source);

            Check.Equal(TransferProblem.None, TransferCheck.Check([source], root, move: false), "same-folder copy was blocked");
            Check.Equal(TransferProblem.AlreadyThere, TransferCheck.Check([source], root, move: true), "same-folder move was not rejected");
            Check.That(!TransferPlan.FindConflicts([source], root).Any, "same-folder copy reported a conflict");

            var progress1 = new OperationProgress();
            ShellActions.TransferAsync(TransferPlan.Plan([source], root, move: false, choice: null), move: false, IntPtr.Zero, progress1).GetAwaiter().GetResult();
            Check.Equal(0, progress1.Failures.Count, "first same-folder copy failed");

            var progress2 = new OperationProgress();
            ShellActions.TransferAsync(TransferPlan.Plan([source], root, move: false, choice: null), move: false, IntPtr.Zero, progress2).GetAwaiter().GetResult();
            Check.Equal(0, progress2.Failures.Count, "second same-folder copy failed");

            string[] files = Directory.GetFiles(root);
            Check.Equal(3, files.Length, $"expected original plus two copies, found {files.Length}");
            Check.Equal("original payload", File.ReadAllText(source));
            Check.Equal(stamp, File.GetLastWriteTimeUtc(source));
            foreach (string file in files) Check.Equal("original payload", File.ReadAllText(file));

            // Shared read leases for concurrent same-folder copies overlap safely while blocking destructive mutations.
            var tracker = new ActiveMutationTracker();
            Check.That(tracker.TryBegin([], out ActiveMutationLease? lease1, [source], targetContainer: root), "first same-folder copy lease failed");
            Check.That(tracker.TryBegin([], out ActiveMutationLease? lease2, [source], targetContainer: root), "second concurrent same-folder copy lease was blocked");
            Check.That(!tracker.TryBegin([source], out _), "delete/move on source was allowed during same-folder copy");
            Check.That(!tracker.TryBegin([root], out _), "delete/move on folder was allowed during same-folder copy");
            tracker.End(lease1);
            tracker.End(lease2);
            Check.That(tracker.TryBegin([source], out ActiveMutationLease? deleteLease), "source remained locked after copy leases ended");
            tracker.End(deleteLease);
        });

        yield return ("force_delete_error_descriptions_and_access_denied_detection_localize", "Access-denied copy-engine HRESULTs are distinguished from sharing violations, and force-delete block reasons format into readable localized messages.", () =>
        {
            Check.That(OperationProgress.IsAccessDeniedResult(unchecked((int)0x80270021)), "COPYENGINE_E_ACCESS_DENIED_SRC must be flagged as access denied");
            Check.That(OperationProgress.IsAccessDeniedResult(unchecked((int)0x80270002)), "COPYENGINE_E_REQUIRES_ELEVATION must be flagged as access denied");
            Check.That(OperationProgress.IsAccessDeniedResult(unchecked((int)0x80070005)), "E_ACCESSDENIED must be flagged as access denied");
            Check.That(!OperationProgress.IsAccessDeniedResult(unchecked((int)0x80270027)), "sharing violation must not be treated as access denied");

            Check.Equal(Loc.T("ForceDeleteSystemProtected"), OperationProgress.DescribeForceDeleteError(new ForceDeleteItemError(@"C:\Windows", "Windows", 5, ForceDeleteBlockKind.SystemProtected)), "system-protected message");
            Check.Equal(Loc.T("ForceDeleteCloudBlocked"), OperationProgress.DescribeForceDeleteError(new ForceDeleteItemError(@"D:\Cloud", "Cloud", 50, ForceDeleteBlockKind.CloudPath)), "cloud-blocked message");
            Check.Equal(Loc.F("ForceDeleteAppxHasPackages", "Sample.App"), OperationProgress.DescribeForceDeleteError(new ForceDeleteItemError(@"E:\WindowsApps", "WindowsApps", 5, ForceDeleteBlockKind.AppxVolumeHasPackages, "Sample.App")), "Appx package detail message");
            Check.Equal(Loc.T("ForceDeleteAppxNotEmpty"), OperationProgress.DescribeForceDeleteError(new ForceDeleteItemError(@"E:\WindowsApps", "WindowsApps", 5, ForceDeleteBlockKind.AppxVolumeNotEmpty)), "Appx volume not empty message");
        });
    }

    private static void OnSta(Action body)
    {
        Exception? error = null;
        var thread = new Thread(() => { try { body(); } catch (Exception ex) { error = ex; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Check.That(thread.Join(TimeSpan.FromSeconds(15)), "shell test did not finish");
        if (error is not null) throw error;
    }
}
