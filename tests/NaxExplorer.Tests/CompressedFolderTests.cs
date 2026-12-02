using NaxExplorer.Core;
using NaxExplorer.Shell;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace NaxExplorer.Tests;

internal static class CompressedFolderTests
{
    public static IEnumerable<(string Name, string Scenario, Action Body)> All()
    {
        yield return ("zip_folder_drag_reaches_extraction_engine", "An explicit ZIP directory with spaces uses the same drag decision as the panes, extracts its complete subtree on copy, and removes it only for a Shift move.", () =>
        {
            string root = Fixtures.TempFolder("zip-folder-drag");
            string zip = Path.Combine(root, "Game-Alternative-ISO-Version.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                archive.CreateEntry("Game ISO/");
                foreach ((string name, string payload) in new[] { ("Game ISO/Game - Gorgon's Alliance.nfo", "game information"), ("Game ISO/Game.BIN", "generated disc payload"), ("Game ISO/Game.CUE", "generated cue") })
                {
                    using var text = new StreamWriter(archive.CreateEntry(name).Open());
                    text.Write(payload);
                }
            }
            var listing = ShellFolderReader.ReadAsync(CompressedFolders.Location(zip), true, default).GetAwaiter().GetResult();
            string folder = listing.Entries.Single().FullPath;
            string target = Directory.CreateDirectory(Path.Combine(root, "Copied")).FullName;
            var drag = new FileDragSession([folder]);
            drag.Hover(target, false, false);
            Check.That(drag.Release(false, false) is { Move: false }, "pane drag never reached extraction");
            RunDrop(drag);
            Check.Equal("generated disc payload", File.ReadAllText(Path.Combine(target, @"Game ISO\Game.BIN")));
            Check.Equal("game information", File.ReadAllText(Path.Combine(target, @"Game ISO\Game - Gorgon's Alliance.nfo")));
            Check.That(CompressedFolders.EntryExists(folder), "plain drag removed the source ZIP folder");
            string moved = Directory.CreateDirectory(Path.Combine(root, "Moved")).FullName;
            drag = new FileDragSession([folder]);
            drag.Hover(moved, true, false);
            drag.Hover(moved, false, true);
            Check.That(drag.Release(false, true) is { Move: true }, "Shift release did not choose move");
            RunDrop(drag);
            Check.Equal("generated disc payload", File.ReadAllText(Path.Combine(moved, @"Game ISO\Game.BIN")));
            Check.Equal("generated cue", File.ReadAllText(Path.Combine(moved, @"Game ISO\Game.CUE")));
            using (var archive = ZipFile.OpenRead(zip))
                Check.That(archive.Entries.All(e => e.FullName.EndsWith('/')), "Shift drag left moved file payload in the archive");

            static void RunDrop(FileDragSession drag)
            {
                var drop = drag.Choice!.Value;
                var progress = new OperationProgress();
                ShellActions.TransferAsync(TransferPlan.Plan(drag.Sources, drop.Target, drop.Move, null), drop.Move, IntPtr.Zero, progress).GetAwaiter().GetResult();
                Check.That(!progress.IsCancelled && progress.Failures.Count == 0, "archive drag transfer failed");
            }
        });
        yield return ("zip_open_routes_directly_and_restores_previous_handler", "Folder replacement sends the Windows ZIP handler directly to Nax Explorer, restores its prior command and DelegateExecute on disable, and preserves newer app choices.", () =>
        {
            string scratch = @"Software\NaxExplorerTests\" + Guid.NewGuid().ToString("N");
            using var classes = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(scratch, writable: true);
            try
            {
                const string key = @"CompressedFolder\shell\open\command";
                using (var command = classes.CreateSubKey(key))
                {
                    command.SetValue("", @"C:\Windows\explorer.exe /idlist,%I,%L");
                    command.SetValue("DelegateExecute", "original-delegate");
                }
                using (var winrar = classes.CreateSubKey(@"WinRAR.ZIP\shell\open\command")) winrar.SetValue("", "winrar.exe %1");
                var replacement = new ExplorerReplacement(classes);
                replacement.TurnOn(@"C:\Apps\Nax-Explorer.exe", "Open in Nax Explorer");
                using (var command = classes.OpenSubKey(key)!)
                {
                    Check.Equal("\"C:\\Apps\\Nax-Explorer.exe\" \"%1\"", command.GetValue("") as string);
                    Check.Equal("", command.GetValue("DelegateExecute") as string);
                }
                Check.That(!replacement.TurnOn(@"C:\Apps\Nax-Explorer.exe", "Open in Nax Explorer", repair: true), "unchanged integration was rewritten");
                replacement.TurnOff();
                using (var command = classes.OpenSubKey(key)!)
                {
                    Check.Equal(@"C:\Windows\explorer.exe /idlist,%I,%L", command.GetValue("") as string);
                    Check.Equal("original-delegate", command.GetValue("DelegateExecute") as string);
                }
                replacement.TurnOn(@"C:\Apps\Nax-Explorer.exe", "Open in Nax Explorer");
                using (var command = classes.OpenSubKey(key, writable: true)!) command.SetValue("", "new-handler.exe %1");
                replacement.TurnOn(@"C:\Apps\Nax-Explorer.exe", "Open in Nax Explorer", repair: true);
                replacement.TurnOff();
                using (var command = classes.OpenSubKey(key)!) Check.Equal("new-handler.exe %1", command.GetValue("") as string);
                using (var winrar = classes.OpenSubKey(@"WinRAR.ZIP\shell\open\command")!) Check.Equal("winrar.exe %1", winrar.GetValue("") as string);
            }
            finally { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(scratch, false); }
        });
        yield return ("zip_native_copy_and_move_extract_contents", "Copying a ZIP file and nested directory extracts their payloads; moving removes only the successfully transferred entries.", () =>
        {
            string root = Fixtures.TempFolder("zip-transfer");
            string zip = Path.Combine(root, "Example.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                using (var text = new StreamWriter(archive.CreateEntry("root.txt").Open())) text.Write("root payload");
                using (var text = new StreamWriter(archive.CreateEntry("Nested/readme.txt").Open())) text.Write("nested payload");
            }
            string target = Directory.CreateDirectory(Path.Combine(root, "target")).FullName;
            string[] sources = [CompressedFolders.Location(zip + @"\root.txt"), CompressedFolders.Location(zip + @"\Nested")];
            var progress = new OperationProgress();
            ShellActions.TransferAsync(TransferPlan.Plan(sources, target, false, null), false, IntPtr.Zero, progress).GetAwaiter().GetResult();
            Check.Equal(0, progress.Failures.Count);
            Check.That(!progress.IsCancelled, "ZIP copy cancelled");
            Check.Equal("root payload", File.ReadAllText(Path.Combine(target, "root.txt")));
            Check.Equal("nested payload", File.ReadAllText(Path.Combine(target, @"Nested\readme.txt")));
            using (var archive = ZipFile.OpenRead(zip)) Check.Equal(2, archive.Entries.Count);
            string moved = Directory.CreateDirectory(Path.Combine(root, "moved")).FullName;
            progress = new OperationProgress();
            var cut = new CutPasteCompletion(sources, 1);
            Check.That(!cut.AllMoved(true), "cut ZIP selection cleared before moving");
            ShellActions.TransferAsync(TransferPlan.Plan(sources, moved, true, null), true, IntPtr.Zero, progress).GetAwaiter().GetResult();
            Check.Equal(0, progress.Failures.Count);
            Check.That(!progress.IsCancelled, "ZIP move cancelled");
            Check.Equal("root payload", File.ReadAllText(Path.Combine(moved, "root.txt")));
            Check.Equal("nested payload", File.ReadAllText(Path.Combine(moved, @"Nested\readme.txt")));
            using (var archive = ZipFile.OpenRead(zip)) Check.That(archive.Entries.All(e => e.FullName.EndsWith('/')), "moved files remain in ZIP");
            Check.That(cut.AllMoved(true), "completed ZIP cut did not clear");
        });
        foreach (ConflictChoice choice in Enum.GetValues<ConflictChoice>())
        {
            yield return ($"zip_conflicts_{choice}", "ZIP folder conflicts merge safely for Replace and Skip, or keep a separate folder for KeepBoth; skipped move sources remain available.", () =>
            {
                string root = Fixtures.TempFolder("zip-conflict");
                string zip = CreateZip(root);
                string folder = CompressedFolders.Location(zip + @"\Nested");
                string target = Directory.CreateDirectory(Path.Combine(root, "target")).FullName;
                Fixtures.Write(target, @"Nested\readme.txt", "original");
                Fixtures.Write(target, @"Nested\unrelated.txt", "leave alone");
                var conflicts = TransferPlan.FindConflicts([folder], target);
                Check.Equal(1, conflicts.FilesReplaced);
                var batches = TransferPlan.Plan([folder], target, true, choice, conflicts.Items);
                var progress = new OperationProgress();
                ShellActions.TransferAsync(batches, true, IntPtr.Zero, progress).GetAwaiter().GetResult();
                Check.Equal(0, progress.Failures.Count);
                Check.That(!progress.IsCancelled, "ZIP conflict transfer cancelled");
                string[] folders = Directory.GetDirectories(target);
                Check.Equal(choice == ConflictChoice.KeepBoth ? 2 : 1, folders.Length, "destination folder count: " + string.Join(", ", folders));
                string name = choice == ConflictChoice.KeepBoth ? Path.GetFileName(folders.Single(p => Path.GetFileName(p) != "Nested")) : "Nested";
                if (choice == ConflictChoice.KeepBoth) Check.Equal("original", File.ReadAllText(Path.Combine(target, @"Nested\readme.txt")));
                Check.Equal(choice == ConflictChoice.Skip ? "original" : "nested payload", File.ReadAllText(Path.Combine(target, name, "readme.txt")));
                Check.Equal("new payload", File.ReadAllText(Path.Combine(target, name, "new.txt")));
                Check.Equal("leave alone", File.ReadAllText(Path.Combine(target, @"Nested\unrelated.txt")));
                using var archive = ZipFile.OpenRead(zip);
                Check.That(archive.GetEntry("root.txt") is not null, "unselected ZIP entry was removed");
                Check.Equal(choice == ConflictChoice.Skip, archive.GetEntry("Nested/readme.txt") is not null);
                Check.Equal(choice != ConflictChoice.Skip, new CutPasteCompletion([folder], 1).AllMoved(true));
            });
        }
        yield return ("zip_cancelled_move_retains_archive", "Cancelling before extraction leaves the source archive and existing destination data unchanged.", () =>
        {
            string root = Fixtures.TempFolder("zip-cancel");
            string zip = CreateZip(root);
            byte[] before = File.ReadAllBytes(zip);
            string target = Directory.CreateDirectory(Path.Combine(root, "target")).FullName;
            var progress = new OperationProgress();
            progress.Cancel();
            string source = CompressedFolders.Location(zip + @"\Nested");
            ShellActions.TransferAsync(TransferPlan.Plan([source], target, true, null), true, IntPtr.Zero, progress).GetAwaiter().GetResult();
            Check.Sequence(before, File.ReadAllBytes(zip));
            Check.Equal(0, Directory.GetFileSystemEntries(target).Length);
            Check.That(!new CutPasteCompletion([source], 1).AllMoved(false), "cancelled cut was cleared");
            File.Move(zip, zip + ".bak");
            Check.That(!new CutPasteCompletion([source], 1).AllMoved(true), "inaccessible ZIP mistaken for completed cut");
            File.WriteAllText(zip, "invalid archive");
            Check.That(!new CutPasteCompletion([source], 1).AllMoved(true), "corrupt ZIP mistaken for completed cut");
        });
        yield return ("zip_clipboard_shell_identities_round_trip", "The standard shell clipboard payload retains ZIP file and directory identities without extracting their contents or publishing invalid filesystem paths.", () =>
        {
            string root = Fixtures.TempFolder("zip-clipboard");
            string zip = CreateZip(root);
            string[] sources = [CompressedFolders.Location(zip + @"\root.txt"), CompressedFolders.Location(zip + @"\Nested")];
            byte[] before = File.ReadAllBytes(zip);
            Exception? error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    byte[] encoded = ShellClipboardIds.Encode(sources);
                    IntPtr buffer = Marshal.AllocHGlobal(encoded.Length);
                    try
                    {
                        Marshal.Copy(encoded, 0, buffer, encoded.Length);
                        Check.Sequence(sources, ShellClipboardIds.Decode(buffer, encoded.Length)!);
                        Check.That(ShellClipboardIds.Decode(buffer, 8) is null, "truncated header accepted");
                        Marshal.WriteInt32(buffer, 4, int.MaxValue);
                        Check.That(ShellClipboardIds.Decode(buffer, encoded.Length) is null, "invalid PIDL offset accepted");
                    }
                    finally { Marshal.FreeHGlobal(buffer); }
                }
                catch (Exception ex) { error = ex; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (error is not null) throw error;
            Check.Sequence(before, File.ReadAllBytes(zip));
            Check.Equal(1, Directory.GetFileSystemEntries(root).Length);
            Check.That(!CompressedFolders.IsEntry(PathTools.ShellPlace(root + @"\not.zip.txt\child")), "non-ZIP shell item accepted");
            Check.That(!CompressedFolders.IsEntry("shell:RecycleBinFolder"), "Recycle Bin accepted as ZIP");
        });
        yield return ("zip_move_failure_keeps_source_payload", "A ZIP move to an invalid destination reports failure while leaving every source entry intact.", () =>
        {
            string root = Fixtures.TempFolder("zip-failed-move");
            string zip = CreateZip(root);
            byte[] before = File.ReadAllBytes(zip);
            string target = Fixtures.Write(root, "not-a-folder.txt", "keep target");
            var progress = new OperationProgress();
            bool failed = false;
            try
            {
                ShellActions.TransferAsync([new TransferBatch([CompressedFolders.Location(zip + @"\root.txt")], target, OperationFlags.ForTransfer(false))], true, IntPtr.Zero, progress).GetAwaiter().GetResult();
            }
            catch (COMException) { failed = true; }
            Check.That(failed || progress.Failures.Count > 0 || progress.IsCancelled, "failed move reported success");
            Check.Sequence(before, File.ReadAllBytes(zip));
            Check.Equal("keep target", File.ReadAllText(target));
        });
        yield return ("zip_move_cancellation_at_copy_callback_keeps_source", "A cancellation received from the live copy engine before a ZIP file transfers leaves the archive entry available for retry.", () =>
        {
            string root = Fixtures.TempFolder("zip-callback-cancel");
            string zip = CreateZip(root);
            byte[] before = File.ReadAllBytes(zip);
            string target = Directory.CreateDirectory(Path.Combine(root, "target")).FullName;
            var progress = new OperationProgress();
            progress.Changed += (_, _) => progress.Cancel();
            ShellActions.TransferAsync([new TransferBatch([CompressedFolders.Location(zip + @"\root.txt")], target, OperationFlags.ForTransfer(false))], true, IntPtr.Zero, progress).GetAwaiter().GetResult();
            Check.That(progress.IsCancelled, "no cancellation callback");
            Check.Sequence(before, File.ReadAllBytes(zip));
            Check.That(CompressedFolders.EntryExists(CompressedFolders.Location(zip + @"\root.txt")), "cancelled move removed source");
        });
        yield return ("zip_shell_navigation_lists_root_nested_folder_and_parent", "A real ZIP resolves as a folder despite its stream attribute; root and nested entries can be listed with shell identities, and Up returns to the archive.", () =>
        {
            string root = Fixtures.TempFolder("zip-navigation");
            string zip = Path.Combine(root, "Example.ZIP");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                using (var text = new StreamWriter(archive.CreateEntry("root.txt").Open())) text.Write("root payload");
                using (var text = new StreamWriter(archive.CreateEntry("Nested/readme.txt").Open())) text.Write("nested payload");
            }
            Check.That(CompressedFolders.IsZip(zip) && !CompressedFolders.IsZip(zip + ".txt"), "ZIP classification");
            string? location = ShellFolderReader.ResolveAsync(zip).GetAwaiter().GetResult();
            Check.That(location is not null && PathTools.IsShellPlace(location), "ZIP did not resolve as a virtual folder");
            var listing = ShellFolderReader.ReadAsync(location!, true, default).GetAwaiter().GetResult();
            Check.Equal(2, listing.Entries.Count);
            FileEntry nested = listing.Entries.Single(entry => entry.Kind == EntryKind.Folder);
            Check.That(PathTools.IsShellPlace(nested.FullPath), "archive child mistaken for a physical directory");
            var child = ShellFolderReader.ReadAsync(nested.FullPath, true, default).GetAwaiter().GetResult();
            Check.Equal(1, child.Entries.Count);
            Check.That(child.Entries.Single().Name.StartsWith("readme", StringComparison.OrdinalIgnoreCase), "nested file missing");
            Check.That(PathTools.SameLocation(location!, child.Parent), "Up left the archive unexpectedly");
            Check.That(PathTools.SameLocation(root, listing.Parent), "archive parent is not its real folder");
            Check.That(ShellFolderReader.ResolveAsync(Path.Combine(root, "missing.zip")).GetAwaiter().GetResult() is null, "missing archive resolved");
        });
        yield return ("zip_stage_entry_for_open_extracts_read_only_copy_without_locking_archive", "Staging a ZIP entry extracts an intact read-only copy with Zone.Identifier preserved, leaves the source archive unlocked and unchanged, and rejects invalid or missing entries.", () =>
        {
            string root = Fixtures.TempFolder("zip-stage-open");
            string tempRoot = Path.Combine(root, "staged");
            string zip = CreateZip(root);
            byte[] before = File.ReadAllBytes(zip);
            File.WriteAllText(zip + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");

            string rootEntry = CompressedFolders.Location(zip + @"\root.txt");
            string nestedEntry = CompressedFolders.Location(zip + @"\Nested\readme.txt");
            Check.That(CompressedFolders.TryStageEntryForOpen(rootEntry, out string stagedRoot, tempRoot), "root entry staging failed");
            Check.That(CompressedFolders.TryStageEntryForOpen(nestedEntry, out string stagedNested, tempRoot), "nested entry staging failed");

            Check.Equal("root payload", File.ReadAllText(stagedRoot));
            Check.Equal("nested payload", File.ReadAllText(stagedNested));
            Check.That((File.GetAttributes(stagedRoot) & FileAttributes.ReadOnly) != 0, "staged root file is not read-only");
            Check.That((File.GetAttributes(stagedNested) & FileAttributes.ReadOnly) != 0, "staged nested file is not read-only");
            Check.Equal("root.txt", Path.GetFileName(stagedRoot));
            Check.Equal("readme.txt", Path.GetFileName(stagedNested));
            Check.That(File.Exists(stagedRoot + ":Zone.Identifier"), "Zone.Identifier stream was not copied to staged file");
            Check.That(File.ReadAllText(stagedRoot + ":Zone.Identifier").Contains("ZoneId=3", StringComparison.Ordinal), "ZoneId=3 missing from staged ADS");
            Check.Sequence(before, File.ReadAllBytes(zip));

            // Source archive remains unlocked so another writer can open it while staging runs.
            using (var writerCheck = new FileStream(zip, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            {
                Check.That(CompressedFolders.TryStageEntryForOpen(rootEntry, out string concurrentStage, tempRoot), "staging blocked by concurrent archive handle");
                Check.Equal("root payload", File.ReadAllText(concurrentStage));
            }

            // Missing, directory, traversal, and reserved-device entries fail cleanly without leaving directories behind.
            int dirsBefore = Directory.GetDirectories(tempRoot).Length;
            Check.That(!CompressedFolders.TryStageEntryForOpen(CompressedFolders.Location(zip + @"\missing.txt"), out _, tempRoot), "missing entry staged");
            Check.That(!CompressedFolders.TryStageEntryForOpen(CompressedFolders.Location(zip + @"\Nested"), out _, tempRoot), "directory entry staged");
            Check.That(!CompressedFolders.TryStageEntryForOpen(CompressedFolders.Location(zip + @"\..\escape.txt"), out _, tempRoot), "traversal entry staged");
            Check.That(!CompressedFolders.TryStageEntryForOpen(CompressedFolders.Location(zip + @"\CON.txt"), out _, tempRoot), "reserved device name staged");
            Check.That(!CompressedFolders.TryStageEntryForOpen(CompressedFolders.Location(zip + @"\CON.tar.gz"), out _, tempRoot), "multi-extension reserved device name staged");
            Check.That(!CompressedFolders.TryStageEntryForOpen(CompressedFolders.Location(zip + @"\CON .txt"), out _, tempRoot), "space-padded reserved device name staged");
            Check.Equal(dirsBefore, Directory.GetDirectories(tempRoot).Length);
        });
        yield return ("zip_stage_for_open_policy_and_cleanup_respect_verbs_executables_and_age", "Staging policy defers default-verb executables and properties to Windows while staging documents and OpenWith/Edit, and cleanup removes only expired read-only staging folders.", () =>
        {
            string root = Fixtures.TempFolder("zip-stage-policy");
            string zip = CreateZip(root);
            string doc = CompressedFolders.Location(zip + @"\root.txt");
            string exe = CompressedFolders.Location(zip + @"\Setup.exe");
            string bat = CompressedFolders.Location(zip + @"\run.bat");

            Check.That(CompressedFolders.ShouldStageForOpen(doc, null), "document default open should stage");
            Check.That(CompressedFolders.ShouldStageForOpen(doc, "open"), "document open verb should stage");
            Check.That(CompressedFolders.ShouldStageForOpen(doc, "openas"), "document openas verb should stage");
            Check.That(CompressedFolders.ShouldStageForOpen(doc, "edit"), "document edit verb should stage");
            Check.That(!CompressedFolders.ShouldStageForOpen(doc, "properties"), "properties verb should not stage");
            Check.That(!CompressedFolders.ShouldStageForOpen(exe, null), "exe default open should defer to zipfldr");
            Check.That(!CompressedFolders.ShouldStageForOpen(bat, "open"), "bat open verb should defer to zipfldr");
            Check.That(CompressedFolders.ShouldStageForOpen(bat, "edit"), "bat edit verb should stage");
            Check.That(CompressedFolders.ShouldStageForOpen(bat, "openas"), "bat openas verb should stage");
            Check.That(!CompressedFolders.ShouldStageForOpen(CompressedFolders.Location(zip), null), "archive root should not stage");

            string tempRoot = Path.Combine(root, "cleanup");
            Check.That(CompressedFolders.TryStageEntryForOpen(doc, out string oldFile, tempRoot), "old file staging failed");
            Check.That(CompressedFolders.TryStageEntryForOpen(doc, out string freshFile, tempRoot), "fresh file staging failed");
            string oldDir = Path.GetDirectoryName(oldFile)!;
            string freshDir = Path.GetDirectoryName(freshFile)!;
            Directory.SetCreationTimeUtc(oldDir, DateTime.UtcNow.AddHours(-48));

            CompressedFolders.CleanupStagedFiles(tempRoot, TimeSpan.FromHours(24));
            Check.That(!Directory.Exists(oldDir), "expired read-only staging folder was not removed");
            Check.That(File.Exists(freshFile), "fresh staging folder was removed prematurely");
            Check.That(Directory.Exists(freshDir), "fresh staging directory missing");
        });
        yield return ("nested_zip_navigation_stages_lists_multilevel_and_preserves_parent_chain", "Opening a ZIP inside a ZIP (including three-level nesting and direct path resolution) stages cached read-only copies with Zone.Identifier propagated, lists entries without E_NOTIMPL, keeps logical paths and parent navigation intact, and never modifies or locks the outer archive.", () =>
        {
            string root = Fixtures.TempFolder("zip-nested-nav");
            string outer = CreateNestedZipHierarchy(root);
            byte[] outerBefore = File.ReadAllBytes(outer);
            File.WriteAllText(outer + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");

            string outerLoc = CompressedFolders.Location(outer);
            var outerListing = ShellFolderReader.ReadAsync(outerLoc, true, default).GetAwaiter().GetResult();
            FileEntry innerEntry = outerListing.Entries.Single(e => e.Name.Equals("Inner.zip", StringComparison.OrdinalIgnoreCase));
            Check.Equal(EntryKind.File, innerEntry.Kind);
            Check.That(!CompressedFolders.IsStagedLocation(outerLoc), "outer archive mistaken for staged copy");
            Check.That(!CompressedFolders.IsStagedLocation(innerEntry.FullPath), "outer archive entry mistaken for staged copy");

            var innerListing = ShellFolderReader.ReadAsync(innerEntry.FullPath, true, default).GetAwaiter().GetResult();
            Check.That(innerListing.ResolvedLocation is not null, "nested ZIP did not resolve to a staged location");
            string stagedInner = innerListing.ResolvedLocation!;
            Check.That(CompressedFolders.IsStagedLocation(stagedInner), "staged nested ZIP not marked staged");
            Check.That(PathTools.SameLocation(outerLoc, innerListing.Parent), "nested ZIP parent did not point to outer archive");
            Check.That(CompressedFolders.TryGetStagedArchiveOrigin(stagedInner, out string origin) && PathTools.SameLocation(innerEntry.FullPath, origin), "nested ZIP origin mismatch");
            Check.That(PathTools.SameLocation(innerEntry.FullPath, CompressedFolders.LogicalLocation(stagedInner)), "logical location exposed temp path");
            Check.That(PathTools.SameLocation(outer + @"\Inner.zip", CompressedFolders.LogicalParsingName(stagedInner)), "logical parsing name mismatch");
            Check.That(CompressedFolders.TrySplit(stagedInner, out string stagedInnerFile, out _), "staged inner archive path split failed");
            Check.That(PathTools.SameLocation(outer, CompressedFolders.OriginalArchive(stagedInnerFile)), "original archive mismatch");
            Check.That(PathTools.SameLocation(root, FolderTreeReader.SyncTarget(stagedInner)!), "folder tree synced to temp folder instead of outer folder");
            Check.That(File.Exists(stagedInnerFile + ":Zone.Identifier"), "Zone.Identifier missing on staged nested ZIP");
            Check.That(innerListing.Entries.Any(e => e.Name.Equals("hello.txt", StringComparison.OrdinalIgnoreCase)), "hello.txt missing inside nested ZIP");

            FileEntry subEntry = innerListing.Entries.Single(e => e.Kind == EntryKind.Folder && e.Name.Equals("Sub", StringComparison.OrdinalIgnoreCase));
            Check.That(CompressedFolders.IsStagedLocation(subEntry.FullPath), "staged nested ZIP child not marked staged");
            var subListing = ShellFolderReader.ReadAsync(subEntry.FullPath, true, default).GetAwaiter().GetResult();
            Check.That(PathTools.SameLocation(stagedInner, subListing.Parent), "subfolder parent did not return to staged nested ZIP");
            Check.That(PathTools.SameLocation(outer + @"\Inner.zip\Sub", CompressedFolders.LogicalParsingName(subEntry.FullPath)), "subfolder logical path mismatch");

            FileEntry deepEntry = subListing.Entries.Single(e => e.Name.Equals("Deep.zip", StringComparison.OrdinalIgnoreCase));
            var deepListing = ShellFolderReader.ReadAsync(deepEntry.FullPath, true, default).GetAwaiter().GetResult();
            Check.That(deepListing.ResolvedLocation is not null, "third-level nested ZIP did not resolve");
            string stagedDeep = deepListing.ResolvedLocation!;
            Check.That(PathTools.SameLocation(subEntry.FullPath, deepListing.Parent), "third-level nested ZIP parent mismatch");
            Check.That(PathTools.SameLocation(outer + @"\Inner.zip\Sub\Deep.zip", CompressedFolders.LogicalParsingName(stagedDeep)), "third-level logical path mismatch");
            Check.That(CompressedFolders.TrySplit(stagedDeep, out string stagedDeepFile, out _), "staged deep archive split failed");
            Check.That(PathTools.SameLocation(outer, CompressedFolders.OriginalArchive(stagedDeepFile)), "third-level original archive mismatch");
            Check.That(File.Exists(stagedDeepFile + ":Zone.Identifier"), "Zone.Identifier missing on third-level nested ZIP");

            FileEntry leaf = deepListing.Entries.Single(e => e.Name.Equals("leaf.txt", StringComparison.OrdinalIgnoreCase));
            Check.That(CompressedFolders.TryStageEntryForOpen(leaf.FullPath, out string stagedLeaf), "opening file inside third-level nested ZIP failed");
            Check.Equal("deep payload", File.ReadAllText(stagedLeaf));
            Check.That(File.Exists(stagedLeaf + ":Zone.Identifier"), "Zone.Identifier missing on file opened from third-level nested ZIP");

            string? directResolved = ShellFolderReader.ResolveAsync(outer + @"\Inner.zip\Sub").GetAwaiter().GetResult();
            Check.That(directResolved is not null && PathTools.SameLocation(subEntry.FullPath, directResolved), "direct address-bar resolution of nested ZIP subfolder failed");

            // Outer archive stays completely untouched and unlocked.
            using (var lockCheck = new FileStream(outer, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            {
                Check.Equal(outerBefore.Length, lockCheck.Length);
            }
            Check.Sequence(outerBefore, File.ReadAllBytes(outer));
        });
        yield return ("nested_zip_extraction_copy_works_and_forces_read_only_drop_policy", "Copying entries out of a staged nested ZIP extracts their payloads cleanly, while DropPolicy and FileDragSession always force copy even with Shift held.", () =>
        {
            string root = Fixtures.TempFolder("zip-nested-extract");
            string outer = CreateNestedZipHierarchy(root);
            byte[] outerBefore = File.ReadAllBytes(outer);
            string innerLoc = CompressedFolders.Location(outer + @"\Inner.zip");
            var innerListing = ShellFolderReader.ReadAsync(innerLoc, true, default).GetAwaiter().GetResult();
            FileEntry hello = innerListing.Entries.Single(e => e.Name.Equals("hello.txt", StringComparison.OrdinalIgnoreCase));
            FileEntry sub = innerListing.Entries.Single(e => e.Kind == EntryKind.Folder && e.Name.Equals("Sub", StringComparison.OrdinalIgnoreCase));

            string target = Directory.CreateDirectory(Path.Combine(root, "Extracted")).FullName;
            Check.That(!DropPolicy.Moves(control: false, shift: true, [hello.FullPath], target), "Shift drag from staged nested ZIP unexpectedly chose move");
            var drag = new FileDragSession([hello.FullPath]);
            drag.Hover(target, control: false, shift: true);
            Check.That(drag.Release(control: false, shift: true) is { Move: false }, "FileDragSession allowed move from staged nested ZIP");

            var progress = new OperationProgress();
            ShellActions.TransferAsync(TransferPlan.Plan([hello.FullPath, sub.FullPath], target, false, null), false, IntPtr.Zero, progress).GetAwaiter().GetResult();
            Check.Equal(0, progress.Failures.Count);
            Check.That(!progress.IsCancelled, "nested ZIP copy cancelled");
            Check.Equal("inner payload", File.ReadAllText(Path.Combine(target, "hello.txt")));
            Check.That(File.Exists(Path.Combine(target, @"Sub\Deep.zip")), "nested subfolder entry was not extracted");
            Check.Sequence(outerBefore, File.ReadAllBytes(outer));
        });
        yield return ("nested_zip_cache_reuses_staged_copy_and_invalidates_on_outer_change", "Resolving the same nested ZIP reuses its cached staged file, invalidates when the outer archive changes, and re-stages if the temporary copy disappears.", () =>
        {
            string root = Fixtures.TempFolder("zip-nested-cache");
            string tempRoot = Path.Combine(root, "staged");
            string outer = CreateNestedZipHierarchy(root);
            string innerLoc = CompressedFolders.Location(outer + @"\Inner.zip");

            Check.That(CompressedFolders.TryResolveNestedLocation(innerLoc, out string first, tempRoot), "first nested resolve failed");
            Check.That(CompressedFolders.TryResolveNestedLocation(innerLoc, out string second, tempRoot), "second nested resolve failed");
            Check.Equal(first, second);
            Check.Equal(1, Directory.GetDirectories(tempRoot).Length);

            // Rewrite outer archive with updated nested content so length and timestamp change.
            string inner2 = Path.Combine(root, "InnerUpdated.zip");
            using (var archive = ZipFile.Open(inner2, ZipArchiveMode.Create))
            {
                using var text = new StreamWriter(archive.CreateEntry("updated.txt").Open());
                text.Write("updated inner archive payload");
            }
            File.Delete(outer);
            using (var archive = ZipFile.Open(outer, ZipArchiveMode.Create))
            {
                archive.CreateEntryFromFile(inner2, "Inner.zip");
            }
            File.SetLastWriteTimeUtc(outer, DateTime.UtcNow.AddSeconds(5));

            Check.That(CompressedFolders.TryResolveNestedLocation(innerLoc, out string third, tempRoot), "post-update nested resolve failed");
            Check.That(!PathTools.SameLocation(first, third), "stale staged archive reused after outer archive changed");
            var updatedListing = ShellFolderReader.ReadAsync(third, true, default).GetAwaiter().GetResult();
            Check.That(updatedListing.Entries.Any(e => e.Name.Equals("updated.txt", StringComparison.OrdinalIgnoreCase)), "updated nested entry missing");

            // Refreshing an old staged handle after the outer archive changed refreshes automatically instead of reading stale temp data.
            var refreshedFromOldHandle = ShellFolderReader.ReadAsync(first, true, default).GetAwaiter().GetResult();
            Check.That(refreshedFromOldHandle.ResolvedLocation is not null, "stale handle did not re-resolve to updated archive");
            Check.That(refreshedFromOldHandle.Entries.Any(e => e.Name.Equals("updated.txt", StringComparison.OrdinalIgnoreCase)), "stale handle served outdated entries after outer archive update");

            // Removing the staged file externally triggers automatic re-staging and preserves reverse lookup for sibling tabs/history.
            string liveStaged = refreshedFromOldHandle.ResolvedLocation!;
            string liveSub = liveStaged + @"\Sub";
            Check.That(CompressedFolders.TrySplit(liveStaged, out string liveStagedFile, out _), "split live staged path failed");
            File.SetAttributes(liveStagedFile, FileAttributes.Normal);
            File.Delete(liveStagedFile);
            var recovered = ShellFolderReader.ReadAsync(liveStaged, true, default).GetAwaiter().GetResult();
            Check.That(recovered.ResolvedLocation is not null && recovered.Entries.Any(e => e.Name.Equals("updated.txt", StringComparison.OrdinalIgnoreCase)), "deleted staged archive did not re-stage cleanly");
            Check.That(PathTools.SameLocation(innerLoc, CompressedFolders.LogicalLocation(liveStaged)), "prior staged path lost its logical mapping after eviction");
            Check.That(PathTools.SameLocation(innerLoc + @"\Sub", CompressedFolders.LogicalLocation(liveSub)), "prior staged subfolder path lost its logical mapping after eviction");

            // Deleting the outer archive causes refreshing a staged handle to fail instead of returning stale temp contents.
            File.Delete(outer);
            bool missingOuterFailed = false;
            try
            {
                ShellFolderReader.ReadAsync(recovered.ResolvedLocation!, true, default).GetAwaiter().GetResult();
            }
            catch (IOException) { missingOuterFailed = true; }
            Check.That(missingOuterFailed, "refreshing a staged nested ZIP succeeded after outer archive was deleted");
        });
        yield return ("nested_zip_directory_named_dot_zip_lists_natively_and_hosts_inner_zip", "A real directory named Dir.zip inside a ZIP lists natively through Windows while a nested Real.zip file inside that directory still stages and opens cleanly.", () =>
        {
            string root = Fixtures.TempFolder("zip-dir-named-zip");
            string realInner = Path.Combine(root, "Real.zip");
            using (var inner = ZipFile.Open(realInner, ZipArchiveMode.Create))
            {
                using var text = new StreamWriter(inner.CreateEntry("inside.txt").Open());
                text.Write("from real inner zip");
            }
            string outer = Path.Combine(root, "Outer.zip");
            using (var archive = ZipFile.Open(outer, ZipArchiveMode.Create))
            {
                archive.CreateEntry("Dir.zip/");
                using (var text = new StreamWriter(archive.CreateEntry("Dir.zip/note.txt").Open())) text.Write("dir note");
                archive.CreateEntryFromFile(realInner, "Dir.zip/Real.zip");
            }

            string dirLoc = CompressedFolders.Location(outer + @"\Dir.zip");
            var dirListing = ShellFolderReader.ReadAsync(dirLoc, true, default).GetAwaiter().GetResult();
            Check.That(dirListing.ResolvedLocation is null, "directory named Dir.zip was unnecessarily staged");
            Check.That(dirListing.Entries.Any(e => e.Name.Equals("note.txt", StringComparison.OrdinalIgnoreCase)), "note.txt missing from Dir.zip folder");
            FileEntry nested = dirListing.Entries.Single(e => e.Name.Equals("Real.zip", StringComparison.OrdinalIgnoreCase));

            var nestedListing = ShellFolderReader.ReadAsync(nested.FullPath, true, default).GetAwaiter().GetResult();
            Check.That(nestedListing.ResolvedLocation is not null, "Real.zip inside Dir.zip folder did not stage");
            Check.That(PathTools.SameLocation(dirLoc, nestedListing.Parent), "Real.zip parent did not return to Dir.zip folder");
            Check.That(nestedListing.Entries.Any(e => e.Name.Equals("inside.txt", StringComparison.OrdinalIgnoreCase)), "inside.txt missing from Real.zip");
        });
        yield return ("nested_zip_rejects_corrupt_missing_traversal_and_cleans_up_on_cancel", "Corrupt, missing, traversal, and reserved-name nested ZIP paths fail cleanly without leaking temporary directories, and cancellation removes partial staging folders.", () =>
        {
            string root = Fixtures.TempFolder("zip-nested-errors");
            string tempRoot = Path.Combine(root, "staged");
            string outer = Path.Combine(root, "Outer.zip");
            using (var archive = ZipFile.Open(outer, ZipArchiveMode.Create))
            {
                using (var text = new StreamWriter(archive.CreateEntry("Broken.zip").Open())) text.Write("not a valid zip file");
                using (var text = new StreamWriter(archive.CreateEntry("Good.zip").Open())) text.Write("placeholder");
            }

            Check.That(!CompressedFolders.TryResolveNestedLocation(CompressedFolders.Location(outer + @"\Missing.zip"), out _, tempRoot), "missing nested ZIP resolved");
            Check.That(!CompressedFolders.TryResolveNestedLocation(CompressedFolders.Location(outer + @"\..\escape.zip"), out _, tempRoot), "traversal nested ZIP resolved");
            Check.That(!CompressedFolders.TryResolveNestedLocation(CompressedFolders.Location(outer + @"\CON.zip"), out _, tempRoot), "reserved device nested ZIP resolved");
            Check.That(!CompressedFolders.TryResolveNestedLocation(CompressedFolders.Location(outer + @"\CON .zip"), out _, tempRoot), "space-padded reserved nested ZIP resolved");
            Check.That(!Directory.Exists(tempRoot) || Directory.GetDirectories(tempRoot).Length == 0, "rejected nested ZIP created temp directories");

            using var cts = new CancellationTokenSource();
            cts.Cancel();
            bool cancelled = false;
            try
            {
                CompressedFolders.TryResolveNestedLocation(CompressedFolders.Location(outer + @"\Good.zip"), out _, tempRoot, cts.Token);
            }
            catch (OperationCanceledException) { cancelled = true; }
            Check.That(cancelled, "cancelled nested ZIP resolve did not throw OperationCanceledException");
            Check.That(!Directory.Exists(tempRoot) || Directory.GetDirectories(tempRoot).Length == 0, "cancelled nested ZIP left staging directory behind");

            bool failed = false;
            try
            {
                ShellFolderReader.ReadAsync(CompressedFolders.Location(outer + @"\Broken.zip"), true, default).GetAwaiter().GetResult();
            }
            catch (IOException) { failed = true; }
            Check.That(failed, "corrupt nested ZIP unexpectedly succeeded");

            // Valid outer + valid inner followed by traversal tails or deeper invalid/corrupt/reserved .zip targets must be rejected.
            string validHierarchy = CreateNestedZipHierarchy(Directory.CreateDirectory(Path.Combine(root, "deep-guards")).FullName);
            string innerWithBroken = Path.Combine(root, "InnerWithBroken.zip");
            using (var inner = ZipFile.Open(innerWithBroken, ZipArchiveMode.Create))
            {
                using var text = new StreamWriter(inner.CreateEntry("BrokenDeep.zip").Open());
                text.Write("not a valid nested zip");
            }
            string outerWithBrokenDeep = Path.Combine(root, "OuterWithBrokenDeep.zip");
            using (var archive = ZipFile.Open(outerWithBrokenDeep, ZipArchiveMode.Create))
            {
                archive.CreateEntryFromFile(innerWithBroken, "Inner.zip");
            }

            Check.That(!CompressedFolders.TryResolveNestedLocation(CompressedFolders.Location(validHierarchy + @"\Inner.zip\..\.."), out _, tempRoot), "traversal tail after valid nested ZIP resolved");
            Check.That(!CompressedFolders.TryResolveNestedLocation(CompressedFolders.Location(validHierarchy + @"\Inner.zip\..\escape.zip"), out _, tempRoot), "traversal .zip tail after valid nested ZIP resolved");
            Check.That(!CompressedFolders.TryResolveNestedLocation(CompressedFolders.Location(validHierarchy + @"\Inner.zip\CON.zip"), out _, tempRoot), "reserved deeper .zip tail resolved");
            Check.That(!CompressedFolders.TryResolveNestedLocation(CompressedFolders.Location(validHierarchy + @"\Inner.zip\MissingDeep.zip"), out _, tempRoot), "missing deeper .zip tail resolved");
            Check.That(!CompressedFolders.TryResolveNestedLocation(CompressedFolders.Location(outerWithBrokenDeep + @"\Inner.zip\BrokenDeep.zip"), out _, tempRoot), "corrupt deeper .zip tail resolved");
            Check.That(ShellFolderReader.ResolveAsync(validHierarchy + @"\Inner.zip\..\..").GetAwaiter().GetResult() is null, "ResolveAsync escaped staged archive via traversal tail");
            Check.That(ShellFolderReader.ResolveAsync(outerWithBrokenDeep + @"\Inner.zip\BrokenDeep.zip").GetAwaiter().GetResult() is null, "ResolveAsync accepted corrupt deeper nested ZIP");
        });
    }

    private static string CreateNestedZipHierarchy(string root)
    {
        string deep = Path.Combine(root, "Deep.zip");
        using (var archive = ZipFile.Open(deep, ZipArchiveMode.Create))
        {
            using var text = new StreamWriter(archive.CreateEntry("leaf.txt").Open());
            text.Write("deep payload");
        }
        string inner = Path.Combine(root, "Inner.zip");
        using (var archive = ZipFile.Open(inner, ZipArchiveMode.Create))
        {
            using (var text = new StreamWriter(archive.CreateEntry("hello.txt").Open())) text.Write("inner payload");
            archive.CreateEntryFromFile(deep, "Sub/Deep.zip");
        }
        string outer = Path.Combine(root, "Outer.zip");
        using (var archive = ZipFile.Open(outer, ZipArchiveMode.Create))
        {
            archive.CreateEntryFromFile(inner, "Inner.zip");
        }
        File.Delete(deep);
        File.Delete(inner);
        return outer;
    }

    private static string CreateZip(string root)
    {
        string zip = Path.Combine(root, "Example.zip");
        using var archive = ZipFile.Open(zip, ZipArchiveMode.Create);
        foreach ((string name, string value) in new[] { ("root.txt", "root payload"), ("Nested/readme.txt", "nested payload"), ("Nested/new.txt", "new payload") })
        {
            using var text = new StreamWriter(archive.CreateEntry(name).Open());
            text.Write(value);
        }
        return zip;
    }
}
