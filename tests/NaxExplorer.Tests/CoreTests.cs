using System.Diagnostics;
using System.Globalization;
using System.Text;
using NaxExplorer.Core;

namespace NaxExplorer.Tests;

internal static class CoreTests
{
    public static IEnumerable<(string, string, Action)> All()
    {
        yield return ("natural_sort_puts_file2_before_file10", "Names with numbers sort by the value of the numbers, ignoring case.", () =>
        {
            var names = new List<string> { "file10.txt", "File2.txt", "file1.txt", "file02b.txt", "alpha" };
            names.Sort(NaturalComparer.Instance);
            Check.Sequence(["alpha", "file1.txt", "File2.txt", "file02b.txt", "file10.txt"], names);
        });

        yield return ("folders_stay_before_files_in_both_sort_directions", "Folders come first whether the list is sorted up or down.", () =>
        {
            var entries = new List<FileEntry>
            {
                Entry("b.txt", EntryKind.File, 10), Entry("zeta", EntryKind.Folder, 0), Entry("a.txt", EntryKind.File, 99), Entry("alpha", EntryKind.Folder, 0),
            };
            EntrySorter.Sort(entries, SortColumn.Name, descending: false);
            Check.Sequence(["alpha", "zeta", "a.txt", "b.txt"], entries.Select(e => e.Name));
            EntrySorter.Sort(entries, SortColumn.Size, descending: true);
            Check.Sequence(["zeta", "alpha", "a.txt", "b.txt"], entries.Select(e => e.Name));
        });

        yield return ("history_back_and_forward_return_to_earlier_places", "Back and forward walk the visited folders in order.", () =>
        {
            var history = new NavigationHistory();
            history.Visit(@"C:\a");
            history.Visit(@"C:\b");
            history.Visit(@"C:\c");
            Check.Equal(@"C:\b", history.GoBack());
            Check.Equal(@"C:\a", history.GoBack());
            Check.Equal(@"C:\b", history.GoForward());
            Check.That(history.CanGoForward, "forward should still be possible");
        });

        yield return ("history_new_visit_after_back_clears_forward", "Visiting a new folder after going back drops the forward list, and revisiting the current folder changes nothing.", () =>
        {
            var history = new NavigationHistory();
            history.Visit(@"C:\a");
            history.Visit(@"C:\b");
            history.GoBack();
            history.Visit(@"C:\x");
            Check.That(!history.CanGoForward, "forward list should be empty");
            history.Visit(@"c:\X\");
            Check.Equal(1, history.BackEntries.Count, "back entries");
        });

        yield return ("address_bar_input_with_quotes_and_variables_resolves", "Typed paths lose their quotes, expand variables and resolve relative to the current folder.", () =>
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Check.Equal(profile, PathTools.Normalize("\"%USERPROFILE%\"", null));
            Check.Equal(@"C:\Windows\System32", PathTools.Normalize("System32", @"C:\Windows"));
            Check.Equal(@"C:\", PathTools.Normalize("..", @"C:\Windows"));
            Check.Equal(null, PathTools.Normalize("relative", PathTools.ThisPc));
        });

        yield return ("address_bar_bare_drive_letter_opens_drive_root", "Typing \"d:\" opens the root of drive D.", () =>
        {
            Check.Equal(@"D:\", PathTools.Normalize("d:", @"C:\Windows"));
        });

        yield return ("breadcrumb_lists_this_pc_drive_and_each_folder", "The address bar shows This PC, the drive and every folder of a path, and a network share as one root.", () =>
        {
            var segments = PathTools.Segments(@"C:\Users\Nax\Docs", "This PC");
            Check.Sequence(["This PC", "C:", "Users", "Nax", "Docs"], segments.Select(s => s.Label));
            Check.Equal(@"C:\Users\Nax", segments[3].Location);
            var share = PathTools.Segments(@"\\server\share\folder", "This PC");
            Check.Sequence(["This PC", @"\\server\share", "folder"], share.Select(s => s.Label));
        });

        yield return ("going_up_from_a_drive_root_shows_this_pc", "The parent of C:\\ is This PC, and This PC has no parent.", () =>
        {
            Check.Equal(PathTools.ThisPc, PathTools.Parent(@"C:\"));
            Check.Equal(@"C:\Users", PathTools.Parent(@"C:\Users\Nax"));
            Check.Equal(null, PathTools.Parent(PathTools.ThisPc));
        });

        yield return ("names_windows_forbids_are_rejected", "Empty names, forbidden characters, reserved device names and trailing dots are refused.", () =>
        {
            Check.Equal(NameProblem.None, NameRules.Check("Report 2026.docx"));
            Check.Equal(NameProblem.Empty, NameRules.Check("  "));
            Check.Equal(NameProblem.InvalidCharacters, NameRules.Check("a:b"));
            Check.Equal(NameProblem.ReservedName, NameRules.Check("con.txt"));
            Check.Equal(NameProblem.ReservedName, NameRules.Check("LPT1"));
            Check.Equal(NameProblem.EndsWithDotOrSpace, NameRules.Check("name."));
        });

        yield return ("new_item_name_gets_a_number_before_the_extension", "A taken name becomes \"name (2).ext\", and folders keep dots in their names.", () =>
        {
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "New Text.txt", "New Text (2).txt", "v1.0" };
            Check.Equal("New Text (3).txt", NameRules.Unused("New Text.txt", isFolder: false, taken.Contains));
            Check.Equal("v1.0 (2)", NameRules.Unused("v1.0", isFolder: true, taken.Contains));
            Check.Equal("free.txt", NameRules.Unused("free.txt", isFolder: false, taken.Contains));
        });

        yield return ("sizes_are_shown_in_binary_units", "Byte counts read as B, KB, MB and GB with at most one decimal.", () =>
        {
            var culture = CultureInfo.InvariantCulture;
            Check.Equal("512 B", SizeFormat.Format(512, culture));
            Check.Equal("1.5 KB", SizeFormat.Format(1536, culture));
            Check.Equal("120 MB", SizeFormat.Format(120L * 1024 * 1024, culture));
            Check.Equal("2 GB", SizeFormat.Format(2L * 1024 * 1024 * 1024, culture));
        });

        yield return ("text_encodings_are_recognized_from_the_first_bytes", "UTF-16 without a byte order mark, UTF-8 and Windows-1252 text are told apart, and binary data is refused.", () =>
        {
            Check.Equal(Encoding.Unicode.WebName, TextSniffer.Detect(Encoding.Unicode.GetBytes("Hello world, plain text"))?.WebName);
            Check.Equal(Encoding.UTF8.WebName, TextSniffer.Detect(Encoding.UTF8.GetBytes("Grüße aus Köln"))?.WebName);
            Check.Equal(TextSniffer.Legacy.WebName, TextSniffer.Detect(TextSniffer.Legacy.GetBytes("Grüße aus Köln"))?.WebName);
            Check.Equal(null, TextSniffer.Detect([0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00, 0x04, 0x00, 0x00, 0x00, 0xFF, 0xFF, 0x00, 0x00]));
        });

        yield return ("listing_hides_hidden_and_protected_files_unless_asked", "Hidden files appear only when asked, and hidden system files only when protected files are shown too.", () =>
        {
            string folder = Fixtures.TempFolder("listing");
            Fixtures.Write(folder, "visible.txt", "a");
            string hidden = Fixtures.Write(folder, "hidden.txt", "b");
            string system = Fixtures.Write(folder, "desktop.ini", "c");
            File.SetAttributes(hidden, FileAttributes.Hidden);
            File.SetAttributes(system, FileAttributes.Hidden | FileAttributes.System);
            Check.Sequence(["visible.txt"], DirectoryReader.Read(folder, new ListingOptions(false)).Select(e => e.Name));
            Check.Sequence(["hidden.txt", "visible.txt"], DirectoryReader.Read(folder, new ListingOptions(true)).Select(e => e.Name).Order());
            Check.Equal(3, DirectoryReader.Read(folder, new ListingOptions(true, true)).Count, "with protected files");
        });

        yield return ("folder_changes_report_added_removed_and_changed_items", "Comparing two listings names exactly the items that appeared, vanished or changed.", () =>
        {
            var before = new List<FileEntry> { Entry("a", EntryKind.File, 1), Entry("b", EntryKind.File, 2), Entry("c", EntryKind.File, 3) };
            var after = new List<FileEntry> { Entry("a", EntryKind.File, 1), Entry("b", EntryKind.File, 20), Entry("d", EntryKind.File, 4) };
            FolderChanges changes = FolderChanges.Compute(before, after);
            Check.Sequence(["c"], changes.Removed.Select(e => e.Name));
            Check.Sequence(["d"], changes.Added.Select(e => e.Name));
            Check.Sequence(["b"], changes.Changed.Select(e => e.Name));
        });

        yield return ("moving_a_folder_into_its_own_subfolder_is_refused", "A copy or move into the folder itself or one of its subfolders never starts.", () =>
        {
            string folder = Fixtures.TempFolder("transfer");
            string inner = Path.Combine(folder, "inner");
            Directory.CreateDirectory(inner);
            Check.Equal(TransferProblem.IntoItself, TransferCheck.Check([folder], inner, move: true));
            Check.Equal(TransferProblem.IntoItself, TransferCheck.Check([folder], folder, move: false));
        });

        yield return ("moving_items_to_their_own_folder_is_nothing_to_do", "Moving files to the folder they are already in does nothing, while copying there is allowed.", () =>
        {
            string folder = Fixtures.TempFolder("same");
            string file = Fixtures.Write(folder, "a.txt", "x");
            Check.Equal(TransferProblem.AlreadyThere, TransferCheck.Check([file], folder, move: true));
            Check.Equal(TransferProblem.None, TransferCheck.Check([file], folder, move: false));
        });

        yield return ("permanent_delete_never_allows_undo_and_is_only_asked_by_the_app", "Shift+Delete, after the app's own question, hands Windows a delete without undo or Recycle Bin and without Windows' own windows.", () =>
        {
            uint flags = OperationFlags.ForDelete(permanently: true);
            Check.That((flags & OperationFlags.AllowUndo) == 0, "permanent delete allows undo, so it would go to the Recycle Bin");
            Check.That((flags & OperationFlags.RecycleOnDelete) == 0, "permanent delete asks for the Recycle Bin");
            Check.That((flags & OperationFlags.Silent) != 0, "Windows' progress window still shows");
        });

        yield return ("normal_delete_goes_to_the_recycle_bin_and_warns_before_destroying", "Delete without Shift goes to the Recycle Bin and can be undone, and an item that cannot go there still brings up Windows' warning instead of vanishing.", () =>
        {
            uint flags = OperationFlags.ForDelete(permanently: false);
            Check.That((flags & OperationFlags.AllowUndo) != 0 && (flags & OperationFlags.RecycleOnDelete) != 0, "delete does not use the Recycle Bin");
            Check.That((flags & OperationFlags.WantNukeWarning) != 0, "an item that cannot be recycled would be deleted for good without warning");
            Check.That((OperationFlags.ForTransfer(false) & OperationFlags.AllowUndo) != 0, "copy cannot be undone");
            Check.That((OperationFlags.ForRename() & OperationFlags.AllowUndo) != 0, "rename cannot be undone");
        });

        yield return ("copy_replaces_without_asking_only_when_the_user_chose_replace", "Only a copy the user chose to replace runs with Windows' 'replace without asking'; every other copy keeps Windows' question for a conflict that appears later.", () =>
        {
            Check.That((OperationFlags.ForTransfer(false) & OperationFlags.NoConfirmation) == 0, "a plain copy replaces without asking");
            Check.That((OperationFlags.ForTransfer(true) & OperationFlags.NoConfirmation) == 0, "keep both replaces without asking");
            Check.That((OperationFlags.ForTransfer(true) & OperationFlags.RenameOnCollision) != 0, "keep both does not pick a free name");
            Check.That((OperationFlags.ForTransfer(false, replace: true) & OperationFlags.NoConfirmation) != 0, "replace still asks");
            Check.That((OperationFlags.ForTransfer(false) & OperationFlags.Silent) != 0, "Windows' progress window still shows");
        });

        yield return ("shell_places_keep_their_windows_name_and_control_panel_stays_with_explorer", "A place such as the Recycle Bin is told apart from a folder path and handed to Windows by its own name, named places keep their prefix, and only Control Panel is left to Explorer.", () =>
        {
            string bin = PathTools.ShellPlace("::{645FF040-5081-101B-9F08-00AA002F954E}");
            Check.That(PathTools.IsShellPlace(bin) && !PathTools.IsShellPlace(@"C:\Users"), "a shell place and a folder path are confused");
            Check.Equal("::{645FF040-5081-101B-9F08-00AA002F954E}", PathTools.ParsingName(bin), "parsing name of the Recycle Bin");
            Check.Equal(@"\\SERVER", PathTools.ParsingName(PathTools.ShellPlace(@"\\SERVER")), "parsing name of a computer");
            Check.Equal("shell:RecycleBinFolder", PathTools.ParsingName("shell:RecycleBinFolder"), "a named place lost its prefix");
            Check.Equal(@"C:\Users", PathTools.ParsingName(@"C:\Users"), "a folder path was changed");
            Check.Equal(PathTools.ThisPc, PathTools.Parent(bin), "the way up from a shell place");
            Check.That(ShellPlaces.OnlyExplorerShows("::{26EE0668-A00A-44D7-9371-BEB064C98683}\\0"), "Control Panel would be opened in the app");
            Check.That(!ShellPlaces.OnlyExplorerShows("::{645FF040-5081-101B-9F08-00AA002F954E}"), "the Recycle Bin would be left to Explorer");
        });

        yield return ("a_drag_from_another_program_copies_unless_shift_is_held", "A drop whose items the app did not start dragging itself is decided without their paths, as the pointer was, so it copies unless Shift is held; the app's own drag on one drive moves.", () =>
        {
            Check.That(!DropPolicy.Moves(control: false, shift: false, sources: null, @"C:\Target"), "a drag from another program moves without Shift");
            Check.That(DropPolicy.Moves(control: false, shift: true, sources: null, @"C:\Target"), "Shift does not move a drag from another program");
            Check.That(DropPolicy.Moves(control: false, shift: false, sources: [@"C:\Source\a.txt"], @"C:\Target"), "the app's own drag on the same drive copies");
            Check.That(!DropPolicy.Moves(control: true, shift: false, sources: [@"C:\Source\a.txt"], @"C:\Target"), "Ctrl does not copy");
        });

        yield return ("folder_sizes_are_kept_for_a_while_forgotten_on_change_and_skipped_below_a_drive_root", "A counted folder size is reused within its lifetime and not after it, a change forgets the folder and the folders above it but keeps the folders inside it, a removed folder takes its contents along, a count overtaken by a change is not kept, and the folders right below a drive root are not counted automatically.", () =>
        {
            var cache = new FolderSizeCache(TimeSpan.FromMinutes(10));
            var start = new DateTime(2026, 11, 9, 12, 0, 0, DateTimeKind.Utc);
            cache.Remember(@"C:\Data\Photos", new FolderSizeResult(1234, false), start, cache.Stamp);
            cache.Remember(@"C:\Data", new FolderSizeResult(9999, false), start, cache.Stamp);
            Check.That(cache.TryGet(@"c:\data\photos", start.AddMinutes(5), out FolderSizeResult? kept) && kept?.Bytes == 1234, "a size counted five minutes ago is counted again");
            Check.That(!cache.TryGet(@"C:\Data\Photos", start.AddMinutes(11), out _), "a size older than its lifetime is still used");
            cache.Remember(@"C:\Data\Photos\2026\Trip", new FolderSizeResult(50, false), start, cache.Stamp);
            cache.Forget(@"C:\Data\Photos\2026");
            Check.That(!cache.TryGet(@"C:\Data\Photos", start, out _) && !cache.TryGet(@"C:\Data", start, out _), "a folder above a change keeps its old size");
            Check.That(cache.TryGet(@"C:\Data\Photos\2026\Trip", start, out _), "a file changing in a folder throws away the sizes of the folders inside it");
            cache.Remember(@"C:\Old\A", new FolderSizeResult(5, false), start, cache.Stamp);
            cache.ForgetWithContents(@"C:\Old");
            Check.That(!cache.TryGet(@"C:\Old\A", start, out _), "a folder inside a removed folder keeps its old size");
            long before = cache.Stamp;
            cache.Forget(@"C:\Busy\Sub");
            cache.Remember(@"C:\Busy\Sub", new FolderSizeResult(3, false), start, before);
            cache.Remember(@"C:\Elsewhere", new FolderSizeResult(4, false), start, before);
            Check.That(!cache.TryGet(@"C:\Busy\Sub", start, out _), "a count that a copy into the folder overtook is kept");
            Check.That(cache.TryGet(@"C:\Elsewhere", start, out _), "a change in another folder drops an unrelated count");
            cache.Remember(@"C:\Locked", null, start, cache.Stamp);
            cache.Remember(@"C:\Partly", new FolderSizeResult(7, true), start, cache.Stamp);
            Check.That(!cache.TryGet(@"C:\Locked", start, out _) && !cache.TryGet(@"C:\Partly", start, out _), "a failed or partial count is kept");
            Check.That(!FolderSizeCache.CountsIn(@"C:\"), "the folders of a whole drive are counted automatically");
            Check.That(FolderSizeCache.CountsIn(@"C:\Users"), "the folders of an ordinary folder are not counted");
        });

        yield return ("a_conflict_that_appears_after_the_check_is_never_replaced_without_asking", "When no conflict was found and the user was not asked, an item whose name became taken in the meantime runs without 'replace', so Windows asks.", () =>
        {
            string from = Fixtures.TempFolder("late-from"), to = Fixtures.TempFolder("late-to");
            string source = Fixtures.Write(from, "late.txt", "new");
            Check.That(!TransferPlan.FindConflicts([source], to).Any, "a conflict was found before the name was taken");
            Fixtures.Write(to, "late.txt", "written by another program meanwhile");
            var batches = TransferPlan.Plan([source], to, move: false, choice: null);
            Check.That(batches.All(b => (b.Flags & OperationFlags.NoConfirmation) == 0), "the late conflict is replaced without asking");
        });

        yield return ("recycle_bin_query_matches_the_64_bit_layout_and_finds_the_system_drive", "The question whether a drive has a Recycle Bin uses Windows' 24-byte layout for 64-bit programs, finds the system drive's bin, and treats a network path as having none.", () =>
        {
            Check.Equal(24, RecycleBins.QueryInfoSize, "size of SHQUERYRBINFO handed to Windows");
            string system = Path.GetPathRoot(Environment.SystemDirectory)!;
            Check.That(RecycleBins.HasRecycleBin(Path.Combine(system, "some-file.txt")), "the system drive is said to have no Recycle Bin, so every delete would be asked as permanent");
            Check.That(!RecycleBins.HasRecycleBin(@"\\server\share\file.txt"), "a network path is said to have a Recycle Bin");
        });

        yield return ("skip_merges_folders_and_never_touches_an_existing_file", "With Skip, a folder of the same name only gets the files it is missing, and no batch names a file that already exists in the target.", () =>
        {
            string from = Fixtures.TempFolder("skip-from"), to = Fixtures.TempFolder("skip-to");
            Fixtures.Write(from, @"Pics\a.jpg", "new a");
            Fixtures.Write(from, @"Pics\b.jpg", "new b");
            Fixtures.Write(from, @"Pics\Sub\c.jpg", "new c");
            Fixtures.Write(from, "note.txt", "new note");
            Fixtures.Write(from, "fresh.txt", "fresh");
            Fixtures.Write(to, @"Pics\a.jpg", "old a");
            Fixtures.Write(to, @"Pics\Sub\keep.jpg", "old keep");
            Fixtures.Write(to, "note.txt", "old note");
            string[] sources = [Path.Combine(from, "Pics"), Path.Combine(from, "note.txt"), Path.Combine(from, "fresh.txt")];
            TransferConflicts conflicts = TransferPlan.FindConflicts(sources, to);
            Check.Equal(2, conflicts.Items.Count, "conflicting top-level items");
            Check.Equal(2, conflicts.FilesReplaced, "files Replace would overwrite (Pics\\a.jpg and note.txt)");
            var batches = TransferPlan.Plan(sources, to, move: false, ConflictChoice.Skip);
            var planned = batches.SelectMany(b => b.Sources.Select(s => (Source: s, Into: b.TargetFolder))).ToList();
            Check.That(planned.Contains((Path.Combine(from, "fresh.txt"), to)), "the new file is not copied");
            Check.That(planned.Contains((Path.Combine(from, @"Pics\b.jpg"), Path.Combine(to, "Pics"))), "the missing file is not added to the merged folder");
            Check.That(planned.Contains((Path.Combine(from, @"Pics\Sub\c.jpg"), Path.Combine(to, @"Pics\Sub"))), "the missing file deeper down is not added");
            foreach ((string source, string into) in planned)
            {
                Check.That(!File.Exists(Path.Combine(into, Path.GetFileName(source))), $"{source} would land on an existing item");
            }
            Check.That(batches.All(b => (b.Flags & OperationFlags.NoConfirmation) == 0), "a skip batch replaces without asking");
        });

        yield return ("replace_and_keep_both_only_flag_the_conflicting_items", "Replace and Keep both apply their flags only to the items that conflict; items without a conflict run as a plain copy, and a copy into the items' own folder always keeps both.", () =>
        {
            string from = Fixtures.TempFolder("replace-from"), to = Fixtures.TempFolder("replace-to");
            string clash = Fixtures.Write(from, "same.txt", "new");
            string free = Fixtures.Write(from, "free.txt", "new");
            Fixtures.Write(to, "same.txt", "old");
            var replace = TransferPlan.Plan([clash, free], to, move: true, ConflictChoice.Replace);
            Check.That(replace.Single(b => b.Sources.Contains(clash)).Flags is var r && (r & OperationFlags.NoConfirmation) != 0, "the conflicting item is not replaced");
            Check.That((replace.Single(b => b.Sources.Contains(free)).Flags & OperationFlags.NoConfirmation) == 0, "the free item runs with replace");
            var keep = TransferPlan.Plan([clash, free], to, move: false, ConflictChoice.KeepBoth);
            Check.That((keep.Single(b => b.Sources.Contains(clash)).Flags & OperationFlags.RenameOnCollision) != 0, "keep both does not rename");
            var same = TransferPlan.Plan([clash], from, move: false, ConflictChoice.Replace);
            Check.That(same.Count == 1 && (same[0].Flags & OperationFlags.RenameOnCollision) != 0 && (same[0].Flags & OperationFlags.NoConfirmation) == 0, "a copy into its own folder replaces itself");
            Check.Equal(0, TransferPlan.Plan([clash], from, move: true, ConflictChoice.Replace).Count, "a move into its own folder does something");
        });

        yield return ("customized_folder_shows_its_localized_name", "A folder whose desktop.ini names a localized name shows that name, as Explorer shows \"Bilder\" for Pictures.", () =>
        {
            string parent = Fixtures.TempFolder("localized");
            string folder = Path.Combine(parent, "Pictures-Test");
            Directory.CreateDirectory(folder);
            string ini = Fixtures.Write(folder, "desktop.ini", "[.ShellClassInfo]\r\nLocalizedResourceName=Meine Bilder\r\n", System.Text.Encoding.Unicode);
            File.SetAttributes(ini, FileAttributes.Hidden | FileAttributes.System);
            File.SetAttributes(folder, FileAttributes.ReadOnly | FileAttributes.Directory);
            try
            {
                FileEntry entry = DirectoryReader.Read(parent, new ListingOptions(false)).Single();
                Check.Equal("Pictures-Test", entry.Name, "file system name");
                Check.Equal("Meine Bilder", entry.DisplayName, "shown name");
            }
            finally
            {
                File.SetAttributes(folder, FileAttributes.Directory);
                File.SetAttributes(ini, FileAttributes.Normal);
            }
        });

        yield return ("drives_show_windows_name_with_their_letter", "Drives carry the name Windows shows for them, which ends with their letter, such as \"Lokaler Datenträger (C:)\".", () =>
        {
            string systemRoot = Path.GetPathRoot(Environment.SystemDirectory)!;
            FileEntry system = DirectoryReader.ReadDrives().First(d => string.Equals(d.FullPath, systemRoot, StringComparison.OrdinalIgnoreCase));
            Check.That(system.DisplayName.Contains($"({system.Name})"), $"unexpected drive name: {system.DisplayName}");
        });

        yield return ("drive_name_follows_a_replaced_or_renamed_drive", "When a drive letter gets another medium or a new label, the drive shows its current name, not the one stored earlier.", () =>
        {
            string root = Path.GetPathRoot(Environment.SystemDirectory)!;
            ShellNames.Store(root, "OLD STICK (X:)");
            string name = ShellNames.Of(root);
            Check.That(name != "OLD STICK (X:)" && name.Contains($"({root.TrimEnd('\\')})"), $"stale drive name: {name}");
            Check.Equal(name, ShellNames.Known(root), "stored name");
        });

        yield return ("address_bar_asks_the_system_drive_every_time_and_a_known_share_never_again", "The address bar gets the current name of the system drive even when an old one is stored, while a network share whose name is already known is not asked again, because it can take seconds to answer.", () =>
        {
            string root = Path.GetPathRoot(Environment.SystemDirectory)!;
            Check.That(ShellNames.IsLocalDrive(root), $"{root} should count as a drive in this PC");
            Check.That(!ShellNames.IsLocalDrive(@"\\server\share\"), "a network share counted as a drive in this PC");
            ShellNames.Store(root, "OLD DISC (X:)");
            string name = ShellNames.OfDrive(root);
            Check.That(name != "OLD DISC (X:)" && name.Contains($"({root.TrimEnd('\\')})"), $"stale drive name: {name}");
            const string share = @"\\server\share\";
            ShellNames.Store(share, @"share (\\server)");
            Check.Equal(@"share (\\server)", ShellNames.OfDrive(share), "a known share name was asked again");
        });

        yield return ("failed_name_lookup_is_not_stored_so_it_is_tried_again", "When Windows gives no name, for example for a share that does not answer, the plain name is shown but not stored, so the next step asks again.", () =>
        {
            string missing = Path.Combine(Fixtures.TempFolder("names"), "Missing Folder");
            Check.Equal("Missing Folder", ShellNames.Of(missing), "plain name for a failed lookup");
            Check.That(!ShellNames.IsStored(missing), "a failed lookup was stored and would never be tried again");
        });

        yield return ("plain_folder_keeps_its_name_and_the_name_store_stays_bounded", "A folder without the read-only or system attribute keeps its own name, and the store of names never grows past its limit during big searches.", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(Fixtures.TempFolder("names"), "Plain Folder")).FullName;
            Check.Equal("Plain Folder", ShellNames.OfFolder(folder), "plain folder");
            for (int i = 0; i <= ShellNames.MaxStored; i++) ShellNames.Store($@"X:\store-test\{i}", "name");
            Check.That(ShellNames.StoredCount <= ShellNames.MaxStored, $"the store grew to {ShellNames.StoredCount} names");
        });

        yield return ("title_path_uses_the_folder_names_windows_shows", "The path in the title reads C:\\Benutzer\\Anna for C:\\Users\\Anna, and a share keeps its server and share name.", () =>
        {
            var shown = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [@"C:\Users"] = "Benutzer",
                [@"\\server\share\Users"] = "Benutzer",
            };
            string ShownName(string path) => shown.TryGetValue(path, out string? name) ? name : "";
            Check.Equal(@"C:\Benutzer\Anna", PathTools.DisplayPath(@"C:\Users\Anna\", ShownName), "local path");
            Check.Equal(@"C:\", PathTools.DisplayPath(@"C:\", ShownName), "drive root");
            Check.Equal(@"\\server\share\Benutzer\x", PathTools.DisplayPath(@"\\server\share\Users\x", ShownName), "network share");
            Check.Equal(@"C:\Benutzer\Anna\ModFinder.zip\ModFinder", PathTools.DisplayPath(@"shell:C:\Users\Anna\ModFinder.zip\ModFinder", ShownName), "shell zip path strips shell prefix");
            Check.Equal("shell:::{645FF040-5081-101B-9F08-00AA002F954E}", PathTools.DisplayPath("shell:::{645FF040-5081-101B-9F08-00AA002F954E}", ShownName), "shell GUID stays intact");
            Check.Equal(PathTools.ThisPc, PathTools.DisplayPath(PathTools.ThisPc, ShownName), "This PC");
        });

        yield return ("operation_retry_selects_only_failed_sources_for_files_zips_and_folders", "Retrying a failed copy, move, or delete selects only the original source paths that failed across filesystem files, shell ZIP entries, nested folder files, and whole-operation errors.", () =>
        {
            string[] zipSources =
            [
                @"shell:C:\Downloads\ModFinder_2.zip\ModFinder\Markdig.dll",
                @"shell:C:\Downloads\ModFinder_2.zip\ModFinder\ModFinder.exe",
                @"shell:C:\Downloads\ModFinder_2.zip\ModFinder\ModFinder.dll",
                @"shell:C:\Downloads\ModFinder_2.zip\ModFinder\ModFinder.pdb",
            ];
            List<string> zipRetry = OperationRetry.SelectFailedSources(zipSources,
            [
                ("ModFinder.exe", @"G:\Mods\ModFinder\ModFinder.exe", @"C:\Downloads\ModFinder_2.zip\ModFinder\ModFinder.exe"),
                ("ModFinder.dll", @"G:\Mods\ModFinder\ModFinder.dll", null),
            ]);
            Check.Sequence(
                [@"shell:C:\Downloads\ModFinder_2.zip\ModFinder\ModFinder.exe", @"shell:C:\Downloads\ModFinder_2.zip\ModFinder\ModFinder.dll"],
                zipRetry,
                "shell ZIP failures map back to exact shell source entries");

            string[] folderSources = [@"C:\src\Keep", @"C:\src\ModFinder"];
            List<string> folderRetry = OperationRetry.SelectFailedSources(folderSources,
            [
                ("ModFinder.exe", @"G:\Mods\ModFinder\ModFinder.exe", @"C:\src\ModFinder\ModFinder.exe"),
            ]);
            Check.Sequence([@"C:\src\ModFinder"], folderRetry, "nested file failure maps back to its parent source folder");

            List<string> wholeOpFallback = OperationRetry.SelectFailedSources(folderSources, []);
            Check.Sequence(folderSources, wholeOpFallback, "whole-operation failure retries all original sources");

            List<string> partialUnmatchedFallback = OperationRetry.SelectFailedSources(
                [@"C:\src\a.txt", @"C:\src\b.txt"],
                [("a.txt", @"G:\dest\a.txt", @"C:\src\a.txt"), ("?", null, null)]);
            Check.Sequence([@"C:\src\a.txt", @"C:\src\b.txt"], partialUnmatchedFallback, "any unmatched failure falls back to all original sources instead of dropping it");
        });

        yield return ("locking_process_guard_blocks_self_system_windows_dir_and_mixed_protected_sets", "LockingProcessGuard blocks closing Nax-Explorer itself, system/service/Explorer processes, and anything under the Windows folder, while allowing and deduplicating user-space apps.", () =>
        {
            const int selfPid = 4242;
            const string winDir = @"C:\Windows";
            var modFinder = new LockingProcessInfo(16320, "ModFinder", "ModFinder", @"G:\Spiele\Mods\ModFinder\ModFinder.exe");
            var modFinderDup = new LockingProcessInfo(16320, "ModFinder", "ModFinder", @"G:\Spiele\Mods\ModFinder\ModFinder.exe");
            var self = new LockingProcessInfo(selfPid, "Nax-Explorer", "Nax-Explorer", @"C:\Users\Test\AppData\Local\Programs\Nax-Explorer\Nax-Explorer.exe");
            var system = new LockingProcessInfo(4, "System", "System");
            var explorer = new LockingProcessInfo(2000, "Windows Explorer", "explorer", @"C:\Windows\explorer.exe");
            var winBinary = new LockingProcessInfo(3000, "Helper", "customhelper", @"C:\Windows\System32\customhelper.exe");
            var service = new LockingProcessInfo(4000, "SomeService", "somesvc", @"C:\Program Files\Vendor\svc.exe", IsProtectedType: true);

            Check.That(!LockingProcessGuard.IsProtectedProcess(modFinder, selfPid, winDir), "user-space ModFinder must be closable");
            Check.That(LockingProcessGuard.IsProtectedProcess(self, selfPid, winDir), "current process must be protected");
            Check.That(LockingProcessGuard.IsProtectedProcess(system, selfPid, winDir), "PID 4 System must be protected");
            Check.That(LockingProcessGuard.IsProtectedProcess(explorer, selfPid, winDir), "explorer.exe must be protected");
            Check.That(LockingProcessGuard.IsProtectedProcess(winBinary, selfPid, winDir), "binaries inside Windows directory must be protected");
            Check.That(LockingProcessGuard.IsProtectedProcess(service, selfPid, winDir), "Restart Manager service/critical types must be protected");

            List<LockingProcessInfo> allowed = LockingProcessGuard.FilterClosableProcesses([modFinder, modFinderDup], selfPid, out bool hasProtected, winDir);
            Check.That(!hasProtected, "user-space app list should not flag protected");
            Check.Equal(1, allowed.Count, "duplicate PIDs should deduplicate to one entry");
            Check.Equal(16320, allowed[0].Pid, "closable PID matches");

            List<LockingProcessInfo> mixed = LockingProcessGuard.FilterClosableProcesses([modFinder, service], selfPid, out bool mixedProtected, winDir);
            Check.That(mixedProtected, "mixed set with a protected service must flag protected");
            Check.Equal(0, mixed.Count, "mixed set with a protected process must return empty");
        });

        yield return ("search_results_keep_their_order_until_a_column_is_chosen", "Search results stay in the order found, which is the relevance, until a column is chosen; then they sort by name, date or size in either direction.", () =>
        {
            var found = new List<FileEntry>
            {
                new() { Name = "c.pdf", DisplayName = "c.pdf", FullPath = @"C:\docs\c.pdf", Kind = EntryKind.File, Size = 200, ModifiedUtc = new DateTime(2024, 1, 1) },
                new() { Name = "a.pdf", DisplayName = "a.pdf", FullPath = @"C:\docs\a.pdf", Kind = EntryKind.File, Size = 300, ModifiedUtc = new DateTime(2022, 1, 1) },
                new() { Name = "b.pdf", DisplayName = "b.pdf", FullPath = @"C:\docs\b.pdf", Kind = EntryKind.File, Size = 100, ModifiedUtc = new DateTime(2023, 1, 1) },
            };
            string Names(SortColumn? column, bool descending) => string.Join(",", EntrySorter.Order(found, e => e, column, descending).Select(e => e.Name));
            Check.Equal("c.pdf,a.pdf,b.pdf", Names(null, false), "order found");
            Check.Equal("a.pdf,b.pdf,c.pdf", Names(SortColumn.Name, false), "by name");
            Check.Equal("c.pdf,b.pdf,a.pdf", Names(SortColumn.Modified, true), "newest first");
            Check.Equal("a.pdf,c.pdf,b.pdf", Names(SortColumn.Size, true), "largest first");
        });

        yield return ("folder_totals_count_everything_below_and_never_follow_a_junction", "Counting a folder finds every subfolder and file below it, hidden ones too, adds up their sizes, and does not walk into a junction that points back to the folder.", () =>
        {
            string root = Fixtures.TempFolder("totals");
            Fixtures.Write(root, "a.txt", new string('a', 10));
            Fixtures.Write(root, @"sub\b.txt", new string('b', 20));
            string hidden = Fixtures.Write(root, @"sub\deeper\c.txt", new string('c', 5));
            File.SetAttributes(hidden, FileAttributes.Hidden);
            string link = Path.Combine(root, "loop");
            var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{root}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
            mklink.WaitForExit();
            try
            {
                bool junction = Directory.Exists(link);
                FolderTotals totals = FolderStats.Measure([root], CancellationToken.None);
                Check.Equal(junction ? 3L : 2L, totals.Folders, "folders (sub, deeper and the junction itself)");
                Check.Equal(3L, totals.Files, "files");
                Check.Equal(35L, totals.Bytes, "bytes");
                Check.That(totals.Complete, "the count did not finish");
                FolderTotals selection = FolderStats.Measure([Path.Combine(root, "a.txt"), Path.Combine(root, "sub")], CancellationToken.None);
                Check.Equal(1L, selection.Folders, "folders below the selection");
                Check.Equal(3L, selection.Files, "a.txt plus the two files below sub");
                Check.Equal(35L, selection.Bytes, "bytes of the selection");
            }
            finally
            {
                if (Directory.Exists(link)) Directory.Delete(link);
                File.SetAttributes(hidden, FileAttributes.Normal);
            }
        });

        yield return ("quick_access_can_be_added_to_reordered_trimmed_and_reset", "Quick access starts with Windows' folders and the folders pinned before; a folder is added once, entries move and go away, the order survives saving, and reset brings the list back as it came.", () =>
        {
            var settings = new AppSettings { Pinned = [@"C:\Work"] };
            Check.Sequence([.. QuickAccessList.Defaults, @"C:\Work"], QuickAccessList.Current(settings));
            QuickAccessList.Add(settings, @"c:\work\");
            QuickAccessList.Add(settings, @"D:\Projects");
            QuickAccessList.Remove(settings, QuickAccessList.Music);
            QuickAccessList.Move(settings, @"D:\Projects", -100);
            QuickAccessList.Move(settings, QuickAccessList.Home, 1);
            List<string> list = QuickAccessList.Current(settings);
            Check.Equal(@"D:\Projects", list[0], "moved to the top");
            Check.Equal(QuickAccessList.Desktop, list[1], "Desktop above Home after Home moved down");
            Check.Equal(QuickAccessList.Home, list[2], "Home one step down");
            Check.That(!list.Contains(QuickAccessList.Music), "Music was not removed");
            Check.Equal(1, list.Count(e => e.Equals(@"C:\Work", StringComparison.OrdinalIgnoreCase)), "the pinned folder appears once");
            Check.Equal(0, settings.Pinned.Count, "the old pinned list was not taken over");
            string path = Path.Combine(Fixtures.TempFolder("quick"), "settings.json");
            settings.Save(path);
            Check.Sequence(list, QuickAccessList.Current(AppSettings.Load(path)));
            QuickAccessList.Reset(settings);
            Check.Sequence(QuickAccessList.Defaults, QuickAccessList.Current(settings));
        });

        yield return ("explorer_replacement_takes_over_folders_and_win_e_and_gives_everything_back", "Turning folder opening over to the app points folders, drives and Win+E at it, and turning it off puts back a default verb and a Win+E command that were there before and leaves no key of its own behind.", () =>
        {
            const string scratch = @"Software\NaxExplorerTests";
            string name = Guid.NewGuid().ToString("N");
            using Microsoft.Win32.RegistryKey parent = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(scratch, writable: true);
            try
            {
                using Microsoft.Win32.RegistryKey classes = parent.CreateSubKey(name, writable: true);
                // What another program set before: a default verb for drives and its own Win+E command.
                using (Microsoft.Win32.RegistryKey drive = classes.CreateSubKey(@"Drive\shell", writable: true)) drive.SetValue("", "otherverb");
                string winE = $@"CLSID\{ExplorerReplacement.WinEClsid}\shell\opennewwindow\command";
                using (Microsoft.Win32.RegistryKey command = classes.CreateSubKey(winE, writable: true)) command.SetValue("", "other.exe");
                var replacement = new ExplorerReplacement(classes);
                Check.Equal(null, replacement.RegisteredProgram(), "nothing registered yet");
                replacement.TurnOn(@"C:\Apps\Nax-Explorer.exe", "Open in Nax-Explorer");
                replacement.TurnOn(@"C:\Apps\Nax-Explorer.exe", "Open in Nax-Explorer");
                Check.Equal(@"C:\Apps\Nax-Explorer.exe", replacement.RegisteredProgram(), "registered program");
                foreach (string type in new[] { "Directory", "Drive" })
                {
                    using Microsoft.Win32.RegistryKey verb = classes.OpenSubKey($@"{type}\shell\{ExplorerReplacement.Verb}\command")!;
                    Check.Equal("\"C:\\Apps\\Nax-Explorer.exe\" \"%1\"", verb.GetValue("") as string, type);
                }
                using (Microsoft.Win32.RegistryKey command = classes.OpenSubKey(winE)!)
                {
                    Check.Equal("\"C:\\Apps\\Nax-Explorer.exe\"", command.GetValue("") as string, "Win+E command");
                    Check.Equal("", command.GetValue("DelegateExecute") as string, "Win+E runs the command");
                }
                replacement.TurnOff();
                Check.Equal(null, replacement.RegisteredProgram(), "still registered after turning off");
                using (Microsoft.Win32.RegistryKey drive = classes.OpenSubKey(@"Drive\shell")!) Check.Equal("otherverb", drive.GetValue("") as string, "the drive verb set before");
                Check.That(classes.OpenSubKey(@"Directory") is null, "an empty Directory key was left behind");
                using (Microsoft.Win32.RegistryKey command = classes.OpenSubKey(winE)!)
                {
                    Check.Equal("other.exe", command.GetValue("") as string, "the Win+E command set before");
                    Check.Equal(null, command.GetValue("DelegateExecute"), "a DelegateExecute that was not there before");
                }
                using (Microsoft.Win32.RegistryKey open = classes.OpenSubKey($@"CLSID\{ExplorerReplacement.WinEClsid}\shell\opennewwindow")!)
                {
                    Check.Equal(0, open.ValueCount, "the app's notes on the Win+E key");
                }
                // Without anything set before, turning off removes every key the app made.
                using Microsoft.Win32.RegistryKey clean = parent.CreateSubKey(name + "-clean", writable: true);
                var fresh = new ExplorerReplacement(clean);
                fresh.TurnOn(@"C:\Apps\Nax-Explorer.exe", "Open in Nax-Explorer");
                fresh.TurnOff();
                Check.Equal(0, clean.SubKeyCount, "keys left behind");
            }
            finally
            {
                parent.DeleteSubKeyTree(name, throwOnMissingSubKey: false);
                parent.DeleteSubKeyTree(name + "-clean", throwOnMissingSubKey: false);
                using Microsoft.Win32.RegistryKey software = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Software", writable: true)!;
                if (parent.SubKeyCount == 0) software.DeleteSubKey("NaxExplorerTests", throwOnMissingSubKey: false);
            }
        });

        yield return ("explorer_replacement_takes_over_special_places_and_gives_them_back", "Turning on also points Windows' general folder commands, which open Home, This PC and other special places, at the app; turning off removes them and puts back a command another program had there before.", () =>
        {
            const string scratch = @"Software\NaxExplorerTests";
            string name = Guid.NewGuid().ToString("N");
            using Microsoft.Win32.RegistryKey parent = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(scratch, writable: true);
            try
            {
                using Microsoft.Win32.RegistryKey classes = parent.CreateSubKey(name, writable: true);
                using (Microsoft.Win32.RegistryKey command = classes.CreateSubKey(@"Folder\shell\explore\command", writable: true))
                {
                    command.SetValue("", "otherfm.exe \"%1\"");
                    command.SetValue("DelegateExecute", "{11dbb47c-a525-400b-9e80-a54615a090c0}");
                }
                var replacement = new ExplorerReplacement(classes);
                Check.That(replacement.TurnOn(@"C:\Apps\Nax-Explorer.exe", "Open in Nax-Explorer"), "the first turn-on writes the entries");
                Check.That(!replacement.TurnOn(@"C:\Apps\Nax-Explorer.exe", "Open in Nax-Explorer"), "a second turn-on with everything in place wrote something");
                foreach (string verb in new[] { "open", "explore" })
                {
                    using Microsoft.Win32.RegistryKey command = classes.OpenSubKey($@"Folder\shell\{verb}\command")!;
                    Check.Equal("\"C:\\Apps\\Nax-Explorer.exe\" \"%1\"", command.GetValue("") as string, $"folder {verb} command");
                    Check.Equal("", command.GetValue("DelegateExecute") as string, $"folder {verb} runs the command");
                }
                replacement.TurnOff();
                Check.That(classes.OpenSubKey(@"Folder\shell\open") is null, "the open command the app made was left behind");
                using (Microsoft.Win32.RegistryKey command = classes.OpenSubKey(@"Folder\shell\explore\command")!)
                {
                    Check.Equal("otherfm.exe \"%1\"", command.GetValue("") as string, "the explore command from before");
                    Check.Equal("{11dbb47c-a525-400b-9e80-a54615a090c0}", command.GetValue("DelegateExecute") as string, "the explore handler from before");
                }
                using (Microsoft.Win32.RegistryKey verb = classes.OpenSubKey(@"Folder\shell\explore")!) Check.Equal(0, verb.ValueCount, "the app's notes on the explore key");
            }
            finally
            {
                parent.DeleteSubKeyTree(name, throwOnMissingSubKey: false);
                using Microsoft.Win32.RegistryKey software = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Software", writable: true)!;
                if (parent.SubKeyCount == 0) software.DeleteSubKey("NaxExplorerTests", throwOnMissingSubKey: false);
            }
        });

        yield return ("special_places_from_windows_go_to_the_app_or_back_to_explorer", "Home and the Win+E folder start the app, This PC opens in the app, and the Recycle Bin, Control Panel and named shell folders go to Explorer, while ordinary paths are no special places.", () =>
        {
            Check.Equal(ShellPlace.Start, ShellPlaces.Classify("::{F874310E-B6B7-47DC-BC84-B9E6B38F5903}"), "Home");
            Check.Equal(ShellPlace.Start, ShellPlaces.Classify("\"::{52205fd8-5dfb-447d-801a-d0b52f2e83e1}\""), "the Win+E folder of earlier versions");
            Check.Equal(ShellPlace.ThisPc, ShellPlaces.Classify("::{20d04fe0-3aea-1069-a2d8-08002b30309d}"), "This PC");
            Check.Equal(ShellPlace.ThisPc, ShellPlaces.Classify("shell:::{20D04FE0-3AEA-1069-A2D8-08002B30309D}"), "This PC as a shell name");
            Check.Equal(ShellPlace.Explorer, ShellPlaces.Classify("::{645FF040-5081-101B-9F08-00AA002F954E}"), "Recycle Bin");
            Check.Equal(ShellPlace.Explorer, ShellPlaces.Classify(@"::{26EE0668-A00A-44D7-9371-BEB064C98683}\0"), "Control Panel");
            Check.Equal(ShellPlace.Explorer, ShellPlaces.Classify("shell:RecycleBinFolder"), "named shell folder");
            Check.Equal(ShellPlace.None, ShellPlaces.Classify(@"C:\Windows"), "ordinary folder");
            Check.Equal(ShellPlace.None, ShellPlaces.Classify(""), "nothing");
        });

        yield return ("only_places_explorer_alone_can_show_go_to_explorer_and_a_loop_stops", "A computer under Network and a folder inside a zip file go to Explorer, while folders, files such as programs, offline folders, the app's own switches and empty arguments stay with the app; opening the same place a few times is fine, but a fifth hand-off of one place within half a minute is refused as a loop.", () =>
        {
            Func<string, bool> files = path => path.Equals(@"C:\Archiv.zip", StringComparison.OrdinalIgnoreCase) || path.Equals(@"C:\Tools\setup.exe", StringComparison.OrdinalIgnoreCase);
            Func<string, bool> folders = path => files(path) || path.Equals(@"C:\", StringComparison.OrdinalIgnoreCase) || path.Equals(@"C:\Windows", StringComparison.OrdinalIgnoreCase) || path.Equals(@"\\server\share", StringComparison.OrdinalIgnoreCase);
            Check.Equal(ShellPlace.Explorer, ShellPlaces.Route(@"\\SERVER", folders, files), "a computer under Network");
            Check.Equal(ShellPlace.Explorer, ShellPlaces.Route(@"\\wsl.localhost\", folders, files), "the WSL computer");
            Check.Equal(ShellPlace.Explorer, ShellPlaces.Route(@"C:\Archiv.zip\Ordner", folders, files), "a folder inside a zip file");
            Check.Equal(ShellPlace.Explorer, ShellPlaces.Route(@"C:\Archiv.zip\a.1\b.2\Ordner", folders, files), "a folder deep inside a zip file, below folders with dots in their names");
            Check.Equal(ShellPlace.None, ShellPlaces.Route(@"C:\Tools\setup.exe", folders, files), "a program, which must never be run");
            Check.Equal(ShellPlace.None, ShellPlaces.Route(@"C:\Archiv.zip", folders, files), "a zip file itself");
            Check.Equal(ShellPlace.None, ShellPlaces.Route(@"Z:\Projekte", folders, files), "an offline network drive");
            Check.Equal(ShellPlace.None, ShellPlaces.Route("\"C:\\Windows\"", folders, files), "an ordinary folder");
            Check.Equal(ShellPlace.None, ShellPlaces.Route(@"\\server\share", folders, files), "a share");
            Check.Equal(ShellPlace.None, ShellPlaces.Route("--settings", folders, files), "a switch of the app");
            Check.Equal(ShellPlace.None, ShellPlaces.Route("", folders, files), "nothing");
            Check.Equal(ShellPlace.Start, ShellPlaces.Route("::{F874310E-B6B7-47DC-BC84-B9E6B38F5903}", folders, files), "Home");

            string state = Path.Combine(Fixtures.TempFolder("handoff"), "handoff.txt");
            var now = new DateTime(2026, 11, 4, 14, 0, 0, DateTimeKind.Utc);
            for (int i = 0; i < ShellPlaces.HandOffLimit; i++) Check.That(ShellPlaces.MayHandOff(@"\\SERVER", state, now.AddSeconds(i)), $"hand-off {i + 1} of the same place");
            Check.That(!ShellPlaces.MayHandOff(@"\\SERVER", state, now.AddSeconds(5)), "the fifth hand-off of the same place within half a minute");
            Check.That(ShellPlaces.MayHandOff("::{645FF040-5081-101B-9F08-00AA002F954E}", state, now.AddSeconds(6)), "another place");
            Check.That(ShellPlaces.MayHandOff(@"\\SERVER", state, now.AddSeconds(40)), "the same place again much later");
        });

        yield return ("an_offline_network_folder_is_asked_about_at_most_twice_at_start", "A deep folder on a share that does not answer costs one question when no parent has a dot in its name, and two, the folder and its drive, when all its parents have one, so starting the app for it never waits for the network once per folder level.", () =>
        {
            var asked = new List<string>();
            Func<string, bool> offline = path =>
            {
                asked.Add(path);
                return false;
            };
            Check.Equal(ShellPlace.None, ShellPlaces.Route(@"\\server\share\Projekte\2026\Kunden\A", offline, offline), "an offline share");
            Check.Equal(1, asked.Count, "questions for a deep folder without dotted parents on an offline share");
            asked.Clear();
            Check.Equal(ShellPlace.None, ShellPlaces.Route(@"Z:\a.1\b.2\c.3\d.4\e", offline, offline), "an offline drive with dotted folder names");
            Check.Equal(2, asked.Count, "questions for a deep folder with dotted parents on an offline drive");
            Check.Equal(@"Z:\", asked[1], "the second question is about the drive itself");
        });

        yield return ("a_handoff_marker_counts_only_for_the_same_place_and_only_for_a_moment", "The marker the app sets on the Explorer it starts is recognized for the same place even in another spelling, but not for another place, not when it is older than half a minute, and not when it is garbled.", () =>
        {
            var now = new DateTime(2026, 11, 4, 14, 0, 0, DateTimeKind.Utc);
            string marker = ShellPlaces.MarkerValue(@"\\SERVER", now);
            Check.That(ShellPlaces.IsOwnHandOff(marker, @"\\SERVER", now.AddSeconds(2)), "the same place a moment later");
            Check.That(ShellPlaces.IsOwnHandOff(marker, "\"\\\\server\\\"", now.AddSeconds(2)), "the same place in quotes, lower case and with a trailing backslash");
            Check.That(!ShellPlaces.IsOwnHandOff(marker, @"\\OTHER", now.AddSeconds(2)), "another place");
            Check.That(!ShellPlaces.IsOwnHandOff(marker, @"\\SERVER", now.AddMinutes(10)), "the same place much later, from an Explorer that lived on");
            Check.That(!ShellPlaces.IsOwnHandOff(@"\\SERVER", @"\\SERVER", now), "a marker without a time");
            Check.That(!ShellPlaces.IsOwnHandOff(null, @"\\SERVER", now), "no marker");
            Check.Equal(@"C:\", ShellPlaces.PlaceKey(@"c:\"), "a drive root keeps its backslash");
            Check.Equal(@"\\SERVER", ShellPlaces.PlaceKey(@" ""\\server\\"" "), "quotes, spaces and trailing backslashes go");
        });

        yield return ("explorer_replacement_repair_at_start_leaves_a_drive_verb_another_program_set", "The routine repair at start writes missing entries but never takes the drive verb back from a program that made it its own after the app.", () =>
        {
            const string scratch = @"Software\NaxExplorerTests";
            string name = Guid.NewGuid().ToString("N");
            using Microsoft.Win32.RegistryKey parent = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(scratch, writable: true);
            try
            {
                using Microsoft.Win32.RegistryKey classes = parent.CreateSubKey(name, writable: true);
                var replacement = new ExplorerReplacement(classes);
                replacement.TurnOn(@"C:\Apps\Nax-Explorer.exe", "Open in Nax-Explorer");
                using (Microsoft.Win32.RegistryKey drive = classes.OpenSubKey(@"Drive\shell", writable: true)!) drive.SetValue("", "otherfm");
                replacement.TurnOn(@"C:\Apps\Nax-Explorer.exe", "Open in Nax-Explorer", repair: true);
                using (Microsoft.Win32.RegistryKey drive = classes.OpenSubKey(@"Drive\shell")!) Check.Equal("otherfm", drive.GetValue("") as string, "the drive verb another program set");
                Check.That(replacement.IsDefault(), "folders still open in the app");
            }
            finally
            {
                parent.DeleteSubKeyTree(name, throwOnMissingSubKey: false);
                using Microsoft.Win32.RegistryKey software = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Software", writable: true)!;
                if (parent.SubKeyCount == 0) software.DeleteSubKey("NaxExplorerTests", throwOnMissingSubKey: false);
            }
        });

        yield return ("explorer_replacement_leaves_a_newer_choice_of_another_program_alone", "When another file manager takes folder opening and Win+E after the app, turning the app's setting off keeps that program's entries, removes only the app's own, and removes a command key the app created.", () =>
        {
            const string scratch = @"Software\NaxExplorerTests";
            string name = Guid.NewGuid().ToString("N");
            using Microsoft.Win32.RegistryKey parent = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(scratch, writable: true);
            try
            {
                using Microsoft.Win32.RegistryKey classes = parent.CreateSubKey(name, writable: true);
                string open = $@"CLSID\{ExplorerReplacement.WinEClsid}\shell\opennewwindow";
                // The Win+E key existed before, but without a command.
                classes.CreateSubKey(open, writable: true).Dispose();
                var replacement = new ExplorerReplacement(classes);
                replacement.TurnOn(@"C:\Apps\Nax-Explorer.exe", "Open in Nax-Explorer");
                Check.That(replacement.IsDefault(), "the app's verb is the default after turning on");
                replacement.TurnOff();
                Check.That(classes.OpenSubKey(open + @"\command") is null, "the command key the app created was left behind");
                using (Microsoft.Win32.RegistryKey key = classes.OpenSubKey(open)!) Check.Equal(0, key.ValueCount, "the app's notes on the Win+E key");

                replacement.TurnOn(@"C:\Apps\Nax-Explorer.exe", "Open in Nax-Explorer");
                // Another file manager takes over afterwards.
                using (Microsoft.Win32.RegistryKey shell = classes.OpenSubKey(@"Directory\shell", writable: true)!) shell.SetValue("", "otherfm");
                using (Microsoft.Win32.RegistryKey command = classes.OpenSubKey(open + @"\command", writable: true)!) command.SetValue("", "\"otherfm.exe\"");
                Check.That(!replacement.IsDefault(), "another program's verb was taken for the app's");
                replacement.TurnOff();
                using (Microsoft.Win32.RegistryKey shell = classes.OpenSubKey(@"Directory\shell")!)
                {
                    Check.Equal("otherfm", shell.GetValue("") as string, "the other program's folder verb");
                    Check.That(shell.OpenSubKey(ExplorerReplacement.Verb) is null, "the app's verb was left behind");
                }
                using (Microsoft.Win32.RegistryKey command = classes.OpenSubKey(open + @"\command")!) Check.Equal("\"otherfm.exe\"", command.GetValue("") as string, "the other program's Win+E command");
                using (Microsoft.Win32.RegistryKey key = classes.OpenSubKey(open)!) Check.Equal(0, key.ValueCount, "the app's notes after letting go");
            }
            finally
            {
                parent.DeleteSubKeyTree(name, throwOnMissingSubKey: false);
                using Microsoft.Win32.RegistryKey software = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Software", writable: true)!;
                if (parent.SubKeyCount == 0) software.DeleteSubKey("NaxExplorerTests", throwOnMissingSubKey: false);
            }
        });

        yield return ("folder_count_skips_links_unfetched_cloud_folders_and_waits_for_network_folders", "Counting walks into ordinary folders but not into links or cloud folders whose file list is not on this device, and a folder on a share is recognized so it is counted only on request.", () =>
        {
            Check.That(FolderStats.Enters(FileAttributes.Directory), "ordinary folder");
            Check.That(!FolderStats.Enters(FileAttributes.Directory | FileAttributes.ReparsePoint), "junction or link");
            Check.That(!FolderStats.Enters(FileAttributes.Directory | CloudFiles.RecallOnOpen), "cloud folder not fetched yet");
            Check.That(FolderStats.IsNetworkPath(@"\\server\share\Projekte"), "folder on a share");
            Check.That(!FolderStats.IsNetworkPath(Environment.SystemDirectory), "folder on the system drive");
            Check.That(!FolderStats.IsNetworkPath(@"\\?\C:\Windows"), "long local path");
            Check.That(FolderStats.IsNetworkPath(@"\\?\UNC\server\share\Projekte"), "long form of a share");
            Check.That(FolderStats.IsNetworkPath(@"\\.\UNC\server\share\Projekte"), "device form of a share");
            Check.That(CloudFiles.IsUnfetchedFolder(FileAttributes.Directory | CloudFiles.RecallOnOpen), "cloud folder whose list is not fetched");
            Check.That(!CloudFiles.IsUnfetchedFolder(FileAttributes.Directory), "ordinary folder seen as unfetched");
            Check.That(!CloudFiles.IsUnfetchedFolder(CloudFiles.RecallOnDataAccess), "a file seen as an unfetched folder");
        });

        yield return ("explorer_replacement_recognizes_an_older_build_and_keeps_a_later_win_e_choice", "Win+E entries written by an earlier build without the app's note are still given back on turning off; turning on again, as the start-up repair does, finishes a takeover that stopped halfway but never overwrites a Win+E command another program wrote later, even its own earlier one.", () =>
        {
            const string scratch = @"Software\NaxExplorerTests";
            string name = Guid.NewGuid().ToString("N");
            using Microsoft.Win32.RegistryKey parent = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(scratch, writable: true);
            try
            {
                using Microsoft.Win32.RegistryKey classes = parent.CreateSubKey(name, writable: true);
                string open = $@"CLSID\{ExplorerReplacement.WinEClsid}\shell\opennewwindow";
                using (Microsoft.Win32.RegistryKey command = classes.CreateSubKey(open + @"\command", writable: true)) command.SetValue("", "other.exe");
                var replacement = new ExplorerReplacement(classes);
                replacement.TurnOn(@"C:\Apps\Nax-Explorer.exe", "Open in Nax-Explorer");
                // An earlier build wrote the same entries but no note of its own command.
                using (Microsoft.Win32.RegistryKey key = classes.OpenSubKey(open, writable: true)!) key.DeleteValue("NaxExplorerCommand");
                replacement.TurnOff();
                using (Microsoft.Win32.RegistryKey command = classes.OpenSubKey(open + @"\command")!)
                {
                    Check.Equal("other.exe", command.GetValue("") as string, "the Win+E command from before the earlier build");
                    Check.Equal(null, command.GetValue("DelegateExecute"), "a DelegateExecute that was not there before");
                }

                // A takeover that stopped after the app's notes but before the command was written is finished by the
                // next turn-on, as the start-up repair does.
                replacement.TurnOn(@"C:\Apps\Nax-Explorer.exe", "Open in Nax-Explorer");
                using (Microsoft.Win32.RegistryKey command = classes.OpenSubKey(open + @"\command", writable: true)!) command.SetValue("", "other.exe");
                // After a finished takeover, the earlier program taking Win+E back with its old command keeps it.
                replacement.TurnOn(@"C:\Apps\Nax-Explorer.exe", "Open in Nax-Explorer");
                using (Microsoft.Win32.RegistryKey command = classes.OpenSubKey(open + @"\command")!) Check.Equal("other.exe", command.GetValue("") as string, "the earlier program's reclaim of Win+E");
                // A takeover that stopped before it finished leaves no "finished" note and is completed.
                using (Microsoft.Win32.RegistryKey key = classes.OpenSubKey(open, writable: true)!) key.DeleteValue("NaxExplorerFinished");
                replacement.TurnOn(@"C:\Apps\Nax-Explorer.exe", "Open in Nax-Explorer");
                using (Microsoft.Win32.RegistryKey command = classes.OpenSubKey(open + @"\command")!) Check.Equal("\"C:\\Apps\\Nax-Explorer.exe\"", command.GetValue("") as string, "the interrupted takeover was finished");

                using (Microsoft.Win32.RegistryKey command = classes.OpenSubKey(open + @"\command", writable: true)!) command.SetValue("", "\"otherfm.exe\"");
                replacement.TurnOn(@"D:\Moved\Nax-Explorer.exe", "Open in Nax-Explorer");
                Check.Equal(@"D:\Moved\Nax-Explorer.exe", replacement.RegisteredProgram(), "the folder verb follows the moved app");
                using (Microsoft.Win32.RegistryKey command = classes.OpenSubKey(open + @"\command")!) Check.Equal("\"otherfm.exe\"", command.GetValue("") as string, "the later Win+E choice of another program");
            }
            finally
            {
                parent.DeleteSubKeyTree(name, throwOnMissingSubKey: false);
                using Microsoft.Win32.RegistryKey software = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Software", writable: true)!;
                if (parent.SubKeyCount == 0) software.DeleteSubKey("NaxExplorerTests", throwOnMissingSubKey: false);
            }
        });

        yield return ("cloud_folders_of_this_user_are_found_with_names_people_know", "Sync folders registered for this user are found with the app's name, two folders of one app are told apart by folder name, other users' folders are left out, and a path inside a cloud folder is recognized.", () =>
        {
            const string scratch = @"Software\NaxExplorerTests";
            string name = Guid.NewGuid().ToString("N");
            using Microsoft.Win32.RegistryKey parent = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(scratch, writable: true);
            try
            {
                using Microsoft.Win32.RegistryKey roots = parent.CreateSubKey(name, writable: true);
                void Root(string id, string sid, string path, string? display = null)
                {
                    using Microsoft.Win32.RegistryKey root = roots.CreateSubKey(id, writable: true);
                    if (display is not null) root.SetValue("DisplayNameResource", display);
                    using Microsoft.Win32.RegistryKey users = root.CreateSubKey("UserSyncRoots", writable: true);
                    users.SetValue(sid, path);
                }
                Root("Nextcloud!S-1-5-21-1!account1!1", "S-1-5-21-1", @"D:\NC1\");
                Root("Nextcloud!S-1-5-21-1!account2!1", "S-1-5-21-1", @"E:\NC2");
                Root("OneDrive!S-1-5-21-1!Personal|1", "S-1-5-21-1", @"C:\Users\Anna\OneDrive", @"@C:\Windows\onedrive.dll,-1");
                Root("Acme!S-1-5-21-1!x", "S-1-5-21-1", @"C:\Acme", "Acme Cloud");
                Root("ProtonDrive!S-1-5-21-2!x", "S-1-5-21-2", @"C:\Users\Ben\Proton Drive");
                List<CloudFolder> found = CloudFolders.FromSyncRoots(roots, "S-1-5-21-1");
                Check.Sequence(["Acme Cloud", "Nextcloud (NC1)", "Nextcloud (NC2)", "OneDrive"], found.Select(f => f.Name));
                Check.Equal(@"D:\NC1", found[1].Path, "path without its last backslash");
                Check.That(CloudFolders.Contains(found, @"D:\NC1\Steuer\2024.pdf"), "a file inside a cloud folder");
                Check.That(!CloudFolders.Contains(found, @"D:\NC10\x.txt"), "a folder that only starts with the same name");
                Check.Equal("Proton Drive", CloudFolders.NameOf("ProtonDrive", null), "Proton Drive name");
            }
            finally
            {
                parent.DeleteSubKeyTree(name, throwOnMissingSubKey: false);
                using Microsoft.Win32.RegistryKey software = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Software", writable: true)!;
                if (parent.SubKeyCount == 0) software.DeleteSubKey("NaxExplorerTests", throwOnMissingSubKey: false);
            }
        });

        yield return ("cloud_status_tells_online_only_from_on_device_and_always_kept", "A cloud file shows whether it is only online, on this device or always kept there; files outside cloud folders and folders whose contents are unknown show nothing.", () =>
        {
            Check.Equal(CloudState.OnlineOnly, CloudFiles.StateOf(CloudFiles.RecallOnDataAccess | FileAttributes.Archive, inCloudFolder: true), "placeholder");
            Check.Equal(CloudState.OnDevice, CloudFiles.StateOf(FileAttributes.Archive, inCloudFolder: true), "downloaded file");
            Check.Equal(CloudState.AlwaysOnDevice, CloudFiles.StateOf(CloudFiles.Pinned | FileAttributes.Archive, inCloudFolder: true), "pinned file");
            Check.Equal(CloudState.None, CloudFiles.StateOf(FileAttributes.Archive, inCloudFolder: false), "ordinary file");
            Check.Equal(CloudState.None, CloudFiles.StateOf(FileAttributes.Directory, inCloudFolder: true), "folder");
            Check.Equal(CloudState.AlwaysOnDevice, CloudFiles.StateOf(FileAttributes.Directory | CloudFiles.Pinned, inCloudFolder: true), "pinned folder");
        });

        yield return ("folder_totals_tell_how_much_lives_only_online", "Counting a folder in a cloud folder also tells how many files and bytes live only online, without opening any file.", () =>
        {
            string root = Fixtures.TempFolder("onlinetotals");
            string online = Fixtures.Write(root, "online.txt", new string('o', 10));
            Fixtures.Write(root, "local.txt", new string('l', 20));
            File.SetAttributes(online, FileAttributes.Offline);
            try
            {
                FolderTotals totals = FolderStats.Measure([root], CancellationToken.None);
                Check.Equal(2L, totals.Files, "files");
                Check.Equal(30L, totals.Bytes, "bytes");
                Check.Equal(1L, totals.OnlineFiles, "files only online");
                Check.Equal(10L, totals.OnlineBytes, "bytes only online");
            }
            finally
            {
                File.SetAttributes(online, FileAttributes.Normal);
            }
        });

        yield return ("folders_sort_by_the_name_windows_shows", "Sorting by name uses the shown names, so \"Bilder\" (Pictures) comes before \"Dokumente\" (Documents), as in Explorer.", () =>
        {
            var entries = new List<FileEntry>
            {
                new() { Name = "Pictures", DisplayName = "Bilder", FullPath = @"C:\home\Pictures", Kind = EntryKind.Folder },
                new() { Name = "Documents", DisplayName = "Dokumente", FullPath = @"C:\home\Documents", Kind = EntryKind.Folder },
                new() { Name = "Contacts", DisplayName = "Kontakte", FullPath = @"C:\home\Contacts", Kind = EntryKind.Folder },
            };
            EntrySorter.Sort(entries, SortColumn.Name, descending: false);
            Check.Sequence(["Bilder", "Dokumente", "Kontakte"], entries.Select(e => e.DisplayName));
        });

        yield return ("explorer_view_is_taken_over_only_without_a_settings_file", "Without a settings file the app shows hidden items and extensions as Explorer does; a saved file, even one from an earlier version, keeps the app's own choices.", () =>
        {
            string folder = Fixtures.TempFolder("settings");
            string path = Path.Combine(folder, "settings.json");
            ExplorerView explorer = ExplorerView.From(hidden: 1, superHidden: 0, hideExtensions: 0);
            AppSettings first = AppSettings.Load(path, explorer);
            Check.That(first.ShowHidden && first.ShowExtensions && !first.ShowProtectedFiles, "Explorer's view was not taken over");
            first.ShowHidden = false;
            first.Save(path);
            Check.That(!AppSettings.Load(path, explorer).ShowHidden, "the app's own choice was overwritten by Explorer's");
            string older = Fixtures.Write(folder, "older.json", "{ \"ShowHidden\": false, \"ShowExtensions\": false, \"ViewVersion\": 1 }");
            AppSettings kept = AppSettings.Load(older, explorer);
            Check.That(!kept.ShowHidden && !kept.ShowExtensions, "a settings file from an earlier version lost its own choices");
        });

        yield return ("start_folder_setting_names_the_place_a_pane_opens", "An empty setting restores the last session; home, This PC and an existing folder open there; a vanished folder restores the last session.", () =>
        {
            string folder = Fixtures.TempFolder("start");
            const string home = @"C:\home";
            Check.Equal(null, AppSettings.StartPlace("", home));
            Check.Equal(home, AppSettings.StartPlace(AppSettings.StartHome, home));
            Check.Equal(PathTools.ThisPc, AppSettings.StartPlace(PathTools.ThisPc, home));
            Check.Equal(folder, AppSettings.StartPlace(folder, home));
            Check.Equal(null, AppSettings.StartPlace(Path.Combine(folder, "gone"), home));
        });

        yield return ("damaged_settings_file_gives_default_settings", "A settings file that is not valid JSON never stops the app; the defaults are used.", () =>
        {
            string folder = Fixtures.TempFolder("settings");
            string path = Fixtures.Write(folder, "settings.json", "{ this is not json");
            AppSettings settings = AppSettings.Load(path, ExplorerView.From(null, null, 0));
            Check.That(settings.DualPane && settings.ShowExtensions, "defaults expected");
        });

        yield return ("saved_settings_round_trip_and_leave_no_temporary_file", "Saving writes through a temporary file that is gone afterwards, and the values load back unchanged.", () =>
        {
            string folder = Fixtures.TempFolder("settings");
            string path = Path.Combine(folder, "settings.json");
            var settings = new AppSettings { DualPane = false, Pinned = [@"C:\Work"], IndexedFolders = [@"D:\Docs"] };
            settings.Left.Sort = SortColumn.Size;
            settings.Save(path);
            Check.That(!File.Exists(path + ".tmp"), "temporary file left behind");
            AppSettings loaded = AppSettings.Load(path);
            Check.Equal(false, loaded.DualPane, "dual pane");
            Check.Equal(@"C:\Work", loaded.Pinned.Single(), "pinned");
            Check.Equal(SortColumn.Size, loaded.Left.Sort, "sort");
        });

        yield return ("partially_damaged_settings_keep_valid_choices_and_repair_invalid_values", "Null strings, lists and entries and unsupported view values are repaired before the UI uses them, preserving valid choices.", () =>
        {
            string folder = Fixtures.TempFolder("settings");
            string path = Fixtures.Write(folder, "settings.json", """
                { "Language": null, "Theme": null, "DualPane": false,
                  "Left": { "Tabs": null, "View": null, "Sort": 999 },
                  "Right": { "Tabs": [null, "", "C:\\Work"], "View": "invalid" },
                  "Pinned": [null, "", "D:\\Docs"], "QuickAccess": [null, "::Home"],
                  "IndexedFolders": [null, "", "D:\\Docs"] }
                """);
            AppSettings settings = AppSettings.Load(path);
            Check.Equal("", settings.Language);
            Check.Equal("system", settings.Theme);
            Check.That(!settings.DualPane, "valid choice was lost");
            Check.Equal(0, settings.Left.Tabs.Count);
            Check.Equal("details", settings.Left.View);
            Check.Equal(SortColumn.Name, settings.Left.Sort);
            Check.Equal("details", settings.Right.View);
            Check.Sequence([@"C:\Work"], settings.Right.Tabs);
            Check.Sequence([@"D:\Docs"], settings.Pinned);
            Check.Sequence(["::Home"], settings.QuickAccess!);
            Check.Sequence([@"D:\Docs"], settings.IndexedFolders);
            File.WriteAllText(path, """{ "Language": "not_a_culture!", "Theme": "invalid" }""");
            settings = AppSettings.Load(path);
            Check.Equal("", settings.Language);
            Check.Equal("system", settings.Theme);
        });

        yield return ("folder_sort_is_remembered_per_folder_across_restarts", "Each folder keeps its own sort column and direction across saves, ignoring case and trailing slashes, while default Name ascending clears the override and This PC is not stored.", () =>
        {
            string folder = Fixtures.TempFolder("folder-sorts");
            string path = Path.Combine(folder, "settings.json");
            var settings = new AppSettings();
            Check.Equal((SortColumn.Name, false), settings.GetFolderSort(@"C:\Users\Nax\Downloads"));
            Check.That(settings.SetFolderSort(@"C:\Users\Nax\Downloads\", SortColumn.Modified, descending: true), "Downloads sort should record a change");
            Check.That(settings.SetFolderSort(@"D:\Photos", SortColumn.Size, descending: false), "Photos sort should record a change");
            Check.That(!settings.SetFolderSort(PathTools.ThisPc, SortColumn.Modified, descending: true), "This PC should never store a sort override");
            settings.Save(path);

            AppSettings loaded = AppSettings.Load(path);
            Check.Equal((SortColumn.Modified, true), loaded.GetFolderSort(@"c:\users\nax\downloads"));
            Check.Equal((SortColumn.Size, false), loaded.GetFolderSort(@"d:\photos\"));
            Check.Equal((SortColumn.Name, false), loaded.GetFolderSort(@"C:\Users\Nax\Documents"));
            Check.Equal((SortColumn.Name, false), loaded.GetFolderSort(PathTools.ThisPc));

            Check.That(loaded.SetFolderSort(@"C:\Users\Nax\Downloads", SortColumn.Name, descending: false), "resetting to Name ascending should clear the override");
            loaded.Save(path);
            AppSettings reloaded = AppSettings.Load(path);
            Check.Equal((SortColumn.Name, false), reloaded.GetFolderSort(@"C:\Users\Nax\Downloads"));
            Check.Equal(1, reloaded.FolderSorts.Count, "only Photos override should remain");
        });

        yield return ("folder_sort_repairs_invalid_entries_and_caps_count", "Damaged or duplicate per-folder sort entries are cleaned on load, and the stored table stays bounded to MaxFolderSorts most recent folders.", () =>
        {
            string folder = Fixtures.TempFolder("folder-sorts-repair");
            string path = Fixtures.Write(folder, "settings.json", """
                {
                  "FolderSorts": {
                    "": { "Sort": "Modified", "Descending": true },
                    "::ThisPC": { "Sort": "Modified", "Descending": true },
                    "C:\\Bad": { "Sort": 999, "Descending": true },
                    "C:\\Default": { "Sort": "Name", "Descending": false },
                    "C:\\Work\\": { "Sort": "Modified", "Descending": true },
                    "c:\\work": { "Sort": "Type", "Descending": false }
                  }
                }
                """);
            AppSettings loaded = AppSettings.Load(path);
            Check.Equal(1, loaded.FolderSorts.Count, "only one normalized valid non-default entry should remain");
            Check.Equal((SortColumn.Type, false), loaded.GetFolderSort(@"C:\Work"));

            for (int i = 0; i < AppSettings.MaxFolderSorts + 25; i++)
                loaded.SetFolderSort($@"C:\Folder{i}", SortColumn.Modified, descending: true);
            Check.Equal(AppSettings.MaxFolderSorts, loaded.FolderSorts.Count, "stored folder sorts must not exceed cap");
            Check.Equal((SortColumn.Name, false), loaded.GetFolderSort(@"C:\Folder0"), "oldest folder should have been evicted");
            Check.Equal((SortColumn.Modified, true), loaded.GetFolderSort($@"C:\Folder{AppSettings.MaxFolderSorts + 24}"), "newest folder should be kept");
        });

        yield return ("reading_a_file_never_blocks_other_programs", "While the app reads a file, other programs can still write to it and delete it.", () =>
        {
            string folder = Fixtures.TempFolder("share");
            string path = Fixtures.Write(folder, "busy.txt", "content");
            using (FileStream reading = TextSniffer.OpenShared(path))
            {
                using (var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) writer.WriteByte(65);
                File.Delete(path);
            }
            Check.That(!File.Exists(path), "the file should be deleted");
        });

        yield return ("google_drive_volumes_and_drivefs_preferences_are_recognized", "Google Drive volumes with account labels, DriveFS format names, and DriveFS registry preferences are all recognized as Google Drive cloud roots.", () =>
        {
            CloudFolder? plain = CloudFolders.MatchGoogleDriveVolume(@"G:\", "Google Drive", "FAT32");
            Check.That(plain is not null && plain.Name == "Google Drive" && plain.Path == @"G:\", "plain Google Drive volume");

            CloudFolder? account = CloudFolders.MatchGoogleDriveVolume(@"H:\", "alice@example.com - Google Drive", "NTFS");
            Check.That(account is not null && account.Name == "Google Drive (alice@example.com)" && account.Path == @"H:\", "account-labeled Google Drive volume");

            CloudFolder? byFormat = CloudFolders.MatchGoogleDriveVolume(@"I:\", "Cloud", "GoogleDriveFS");
            Check.That(byFormat is not null && byFormat.Provider == "GoogleDrive" && byFormat.Path == @"I:\", "DriveFS filesystem format");

            Check.Equal(null, CloudFolders.MatchGoogleDriveVolume(@"C:\", "Local Disk", "NTFS"), "ordinary disk should not match");
            Check.Equal("Google Drive", CloudFolders.NameOf("com.google.drivefs", null), "DriveFS sync root id");
            Check.Equal("Google Drive", CloudFolders.NameOf("CustomProvider", "Google Drive - Work"), "display name containing Google Drive");

            string json = """{"per_account_preferences":[{"key":"123","value":{"mount_point_path":"g:/","mirror_root_path":"C:/Users/Demo/My Drive/"}}]}""";
            string driveFsCache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "DriveFS");
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"G:\", @"C:\Users\Demo\My Drive", @"J:\", driveFsCache };
            List<CloudFolder> parsed = CloudFolders.ParseDriveFsPaths(json, [@"j:\\", driveFsCache, @"Z:\Missing"], existing.Contains);
            Check.Sequence([@"G:\", @"C:\Users\Demo\My Drive", @"J:\"], parsed.Select(f => f.Path));
            Check.Equal(0, CloudFolders.ParseDriveFsPaths("{broken json", [], _ => true).Count, "malformed JSON should not throw");
        });

        yield return ("cloud_folder_traversal_enters_local_folders_and_skips_unfetched_ones", "Path-aware traversal enters regular folders while refusing unfetched cloud folders without fetching them.", () =>
        {
            string folder = Fixtures.TempFolder("cloud-traversal");
            Check.That(CloudFiles.CanEnterFolder(folder, FileAttributes.Directory), "ordinary folder");
            Check.That(!CloudFiles.CanEnterFolder(folder, FileAttributes.Directory | CloudFiles.RecallOnOpen), "unfetched cloud folder with RecallOnOpen");
            Check.That(!CloudFiles.CanEnterFolder(folder, FileAttributes.Directory | CloudFiles.RecallOnDataAccess), "unfetched cloud folder with RecallOnDataAccess");
            Check.That(CloudFiles.CanEnterFolder(folder, FileAttributes.Directory | FileAttributes.ReparsePoint), "locally populated cloud reparse folder with no link target");
        });

        yield return ("concurrent_settings_saves_leave_no_temporary_files", "Saving settings from multiple threads concurrently completes cleanly and leaves no temporary files behind.", () =>
        {
            string folder = Fixtures.TempFolder("settings-concurrent");
            string path = Path.Combine(folder, "settings.json");
            Task[] writers = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
            {
                for (int i = 0; i < 10; i++)
                {
                    var settings = new AppSettings { DualPane = true, ShowHidden = true, SidebarWidth = 200 + worker * 10 + i };
                    settings.Save(path);
                }
            })).ToArray();
            Task.WhenAll(writers).GetAwaiter().GetResult();
            Check.Equal(0, Directory.GetFiles(folder, "*.tmp").Length, "temporary file left behind");
            Check.That(AppSettings.Load(path).ShowHidden, "saved setting not read back");
        });

        yield return ("folder_tree_reads_sorted_subfolders_respects_visibility_and_detects_children", "The folder tree lists direct subfolders in natural order, skips files, respects hidden and protected system visibility, and detects whether each subfolder has children.", () =>
        {
            string root = Fixtures.TempFolder("tree-children");
            string f10 = Directory.CreateDirectory(Path.Combine(root, "Folder 10")).FullName;
            string f2 = Directory.CreateDirectory(Path.Combine(root, "Folder 2")).FullName;
            Directory.CreateDirectory(Path.Combine(f2, "Nested"));
            string hidden = Directory.CreateDirectory(Path.Combine(root, "Secret")).FullName;
            File.SetAttributes(hidden, FileAttributes.Directory | FileAttributes.Hidden);
            string protectedDir = Directory.CreateDirectory(Path.Combine(root, "Protected")).FullName;
            File.SetAttributes(protectedDir, FileAttributes.Directory | FileAttributes.Hidden | FileAttributes.System);
            Fixtures.Write(root, "plain.txt", "ignore files");

            List<FolderTreeItem> normal = FolderTreeReader.ReadChildren(root, showHidden: false, showProtected: false);
            Check.Sequence(["Folder 2", "Folder 10"], normal.Select(i => i.Name), "default visibility natural order");
            Check.That(normal[0].HasSubfolders && !normal[1].HasSubfolders, "child subfolder detection");

            List<FolderTreeItem> withHidden = FolderTreeReader.ReadChildren(root, showHidden: true, showProtected: false);
            Check.Sequence(["Folder 2", "Folder 10", "Secret"], withHidden.Select(i => i.Name), "hidden visible without protected");

            List<FolderTreeItem> withProtected = FolderTreeReader.ReadChildren(root, showHidden: true, showProtected: true);
            Check.Sequence(["Folder 2", "Folder 10", "Protected", "Secret"], withProtected.Select(i => i.Name), "hidden and protected visible");

            _ = f10;
        });

        yield return ("folder_tree_skips_unfetched_cloud_folders_and_defers_network_probes", "Folder tree probing never enters unfetched cloud folders or shell places, and treats network paths as expandable on demand without contacting the share.", () =>
        {
            string root = Fixtures.TempFolder("tree-cloud");
            Directory.CreateDirectory(Path.Combine(root, "Child"));
            Check.That(!FolderTreeReader.HasSubfolders(root, FileAttributes.Directory | CloudFiles.RecallOnOpen, false, false), "unfetched RecallOnOpen folder");
            Check.That(!FolderTreeReader.HasSubfolders(root, FileAttributes.Directory | CloudFiles.RecallOnDataAccess, false, false), "unfetched RecallOnDataAccess folder");
            Check.That(!FolderTreeReader.HasSubfolders(PathTools.ShellPlace("::{F02C1A0D-BE21-4350-88B0-7367FC96EF3C}"), FileAttributes.Directory, false, false), "shell place");
            Check.That(FolderTreeReader.HasSubfolders(@"\\offline-server.invalid\share\folder", FileAttributes.Directory, false, false), "network path defers probing until expand");
        });

        yield return ("folder_tree_resolves_best_root_and_ancestor_chain_including_zip_paths", "Tree synchronization picks the deepest matching cloud or drive root, walks every intermediate folder in order, and maps ZIP archive views to the archive's parent folder.", () =>
        {
            string[] roots = [@"C:\", @"C:\Users\Demo\OneDrive", @"G:\", PathTools.ShellPlace("::{F02C1A0D-BE21-4350-88B0-7367FC96EF3C}")];
            Check.Equal(@"C:\Users\Demo\OneDrive", FolderTreeReader.BestRoot(roots, @"C:\Users\Demo\OneDrive\Work\2026"), "prefers cloud root over C:");
            Check.Equal(@"C:\", FolderTreeReader.BestRoot(roots, @"C:\Windows\System32"), "matches drive root");
            Check.Equal(null, FolderTreeReader.BestRoot(roots, PathTools.ThisPc), "This PC has no tree target");

            Check.Sequence(
                [@"C:\Users\Demo\OneDrive\Work", @"C:\Users\Demo\OneDrive\Work\2026"],
                FolderTreeReader.AncestorsUnder(@"C:\Users\Demo\OneDrive", @"C:\Users\Demo\OneDrive\Work\2026"),
                "ancestors under cloud root");
            string zipLocation = CompressedFolders.Location(@"C:\Users\Demo\Downloads\archive.zip\nested\dir");
            Check.Equal(@"C:\", FolderTreeReader.BestRoot(roots, zipLocation), "ZIP location resolves to its containing drive root");
            Check.Sequence(
                [@"C:\Users", @"C:\Users\Demo", @"C:\Users\Demo\Downloads"],
                FolderTreeReader.AncestorsUnder(@"C:\", zipLocation),
                "ZIP path resolves to archive parent folder");
            Check.Equal(0, FolderTreeReader.AncestorsUnder(@"G:\", @"G:\").Count, "root itself has no sub-ancestors");
        });

        yield return ("fast_permanent_delete_removes_nested_readonly_trees_and_spares_junction_targets", "Fast permanent deletion removes nested trees including read-only files and large batches, deletes a directory junction without touching its target, and defers cloud and shell paths to the shell fallback.", () =>
        {
            string root = Fixtures.TempFolder("fast-delete");
            string tree = Path.Combine(root, "tree");
            Directory.CreateDirectory(Path.Combine(tree, "sub"));
            for (int i = 0; i < 48; i++)
            {
                string file = Fixtures.Write(tree, $"file-{i:D2}.txt", "payload");
                if (i % 5 == 0) File.SetAttributes(file, FileAttributes.ReadOnly);
            }
            string nestedReadOnly = Fixtures.Write(tree, @"sub\pack.idx", "git object");
            File.SetAttributes(nestedReadOnly, FileAttributes.ReadOnly);

            string outsideTarget = Path.Combine(root, "outside");
            string keepFile = Fixtures.Write(outsideTarget, "precious.txt", "do not touch");
            string junction = Path.Combine(tree, "link-to-outside");
            var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{outsideTarget}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
            mklink.WaitForExit();
            Check.That(Directory.Exists(junction), "junction fixture was not created");

            string cloudFile = Fixtures.Write(root, @"cloud\doc.txt", "cloud");
            string shellPlace = PathTools.ShellPlace("::{645FF040-5081-101B-9F08-00AA002F954E}");

            FastDeleteResult result = FastPermanentDelete.Delete(
                [tree, cloudFile, shellPlace],
                isCloudPath: p => PathTools.IsSameOrInside(p, Path.Combine(root, "cloud")),
                isCancelled: () => false);

            Check.That(!result.Cancelled, "should not be cancelled");
            Check.Equal(0, result.Failures.Count, "unexpected failures");
            Check.That(!Directory.Exists(tree), "tree should be deleted");
            Check.That(File.Exists(keepFile), "symlink target contents must remain untouched");
            Check.Sequence([cloudFile, shellPlace], result.FallbackToShell, "cloud and shell paths must defer to IFileOperation");
        });

        yield return ("fast_permanent_delete_reports_locked_file_and_preserves_parent", "When a nested file is locked open by another process, fast permanent deletion records its Win32 sharing error without throwing and leaves its parent folder intact.", () =>
        {
            string root = Fixtures.TempFolder("fast-delete-locked");
            string folder = Path.Combine(root, "work");
            string locked = Fixtures.Write(folder, "busy.bin", "locked");
            Fixtures.Write(folder, "free.txt", "removable");

            FastDeleteResult result;
            using (var stream = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                result = FastPermanentDelete.Delete([folder], isCloudPath: null, isCancelled: () => false);
            }
            Check.Equal(1, result.Failures.Count, "locked file should be reported");
            Check.Equal(32, result.Failures[0].Win32Error, "expected ERROR_SHARING_VIOLATION (32)");
            Check.That(File.Exists(locked) && Directory.Exists(folder), "locked file and parent must stay");
            Check.That(!File.Exists(Path.Combine(folder, "free.txt")), "unlocked sibling should be removed");
        });

        yield return ("fast_permanent_delete_preserves_trailing_dot_siblings_readonly_on_failure_and_nested_cloud_roots", "Fast permanent deletion preserves trailing-dot paths without touching siblings or handing them to shell normalization, restores ReadOnly attributes if deletion fails, defers nested cloud roots, and never escalates non-empty deferred parents.", () =>
        {
            string root = Fixtures.TempFolder("fast-delete-safety");
            string sibling = Fixtures.Write(root, "notes", "keep sibling");
            string trailingDot = Path.Combine(root, "notes.");
            Check.That(FastPermanentDelete.TryToExtendedPath(trailingDot, out string extTrailing) && extTrailing.EndsWith("notes.", StringComparison.Ordinal), "extended path must preserve trailing dot");
            Check.That(FastPermanentDelete.HasTrailingDotOrSpaceSegment(trailingDot), "trailing dot segment must be detected");
            Check.That(FastPermanentDelete.HasTrailingDotOrSpaceSegment(@"C:\Work\dir \child.txt"), "trailing space parent segment must be detected");
            Check.That(FastPermanentDelete.HasTrailingDotOrSpaceSegment(@"\\server\share\notes."), "UNC trailing dot segment must be detected");
            Check.That(!FastPermanentDelete.HasTrailingDotOrSpaceSegment(@"C:\Work\notes.txt"), "normal path must not be flagged");
            Check.That(!FastPermanentDelete.ExistsExact(trailingDot) && FastPermanentDelete.ExistsExact(sibling), "ExistsExact must distinguish trailing-dot path from sibling");

            FastDeleteResult dotResult = FastPermanentDelete.Delete([trailingDot], isCloudPath: null, isCancelled: () => false);
            Check.Equal(0, dotResult.Failures.Count, "missing trailing-dot target should not fail");
            Check.Equal(0, dotResult.FallbackToShell.Count, "missing trailing-dot target must not defer to shell");
            Check.That(File.Exists(sibling), "sibling without trailing dot must never be deleted");

            // Even when matched by isCloudPath, a trailing-dot path must never be handed to SHParseDisplayName.
            FastDeleteResult cloudDotResult = FastPermanentDelete.Delete([trailingDot], isCloudPath: _ => true, isCancelled: () => false);
            Check.Equal(0, cloudDotResult.FallbackToShell.Count, "trailing-dot path must never be added to shell fallback");
            Check.Equal(1, cloudDotResult.Failures.Count, "trailing-dot path deferred by cloud filter must record a failure");

            // A read-only locked file must keep its ReadOnly attribute when deletion fails.
            string lockedReadOnly = Fixtures.Write(root, "ro-locked.txt", "protected");
            File.SetAttributes(lockedReadOnly, FileAttributes.ReadOnly);
            using (var stream = new FileStream(lockedReadOnly, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                FastDeleteResult roResult = FastPermanentDelete.Delete([lockedReadOnly], isCloudPath: null, isCancelled: () => false);
                Check.Equal(1, roResult.Failures.Count, "locked read-only file should fail");
            }
            Check.That((File.GetAttributes(lockedReadOnly) & FileAttributes.ReadOnly) != 0, "ReadOnly attribute must be restored on failed delete");
            File.SetAttributes(lockedReadOnly, FileAttributes.Normal);

            // A nested cloud sync root inside a regular parent must defer to IFileOperation.
            string parent = Path.Combine(root, "sync-parent");
            string nestedCloud = Path.Combine(parent, "GoogleDriveMirror");
            string nestedCloudFile = Fixtures.Write(nestedCloud, "cloud.txt", "stay");
            FastDeleteResult cloudResult = FastPermanentDelete.Delete(
                [parent],
                isCloudPath: p => PathTools.IsSameOrInside(p, nestedCloud),
                isCancelled: () => false);
            Check.Sequence([nestedCloud], cloudResult.FallbackToShell, "nested cloud root must defer to shell");
            Check.Sequence([parent], cloudResult.DeferredParents, "parent of deferred cloud root must be recorded");
            Check.That(File.Exists(nestedCloudFile), "nested cloud root contents must not be deleted directly");

            // Non-empty deferred parents must never escalate to shell elevation and must report ERROR_DIR_NOT_EMPTY when no prior failures exist.
            var (elevNoPrior, failNoPrior) = FastPermanentDelete.TryRemoveEmptyDirectories([parent], priorFailuresExist: false);
            Check.Equal(0, elevNoPrior.Count, "non-empty parent must not be queued for shell elevation");
            Check.Equal(1, failNoPrior.Count, "non-empty parent without prior failure must report error");
            Check.Equal(145, failNoPrior[0].Win32Error, "expected ERROR_DIR_NOT_EMPTY (145)");

            var (elevWithPrior, failWithPrior) = FastPermanentDelete.TryRemoveEmptyDirectories([parent], priorFailuresExist: true);
            Check.Equal(0, elevWithPrior.Count, "non-empty parent with prior failure must not escalate");
            Check.Equal(0, failWithPrior.Count, "duplicate ERROR_DIR_NOT_EMPTY should be suppressed when prior failure exists");
        });

        yield return ("active_mutation_tracker_blocks_overlapping_paths_and_allows_siblings", "An active delete, move, copy, or rename blocks colliding operations across filesystem and ZIP paths while allowing upward moves, unrelated transfers into ancestor folders, and concurrent reads.", () =>
        {
            var tracker = new ActiveMutationTracker();
            Check.That(tracker.TryBegin([@"D:\Work\Alpha"], out ActiveMutationLease? first), "initial mutation claim failed");
            Check.That(tracker.Overlaps(@"D:\Work\Alpha"), "exact path must overlap");
            Check.That(tracker.Overlaps(@"D:\Work\Alpha\Sub\file.txt"), "child inside active folder must overlap");
            Check.That(tracker.Overlaps(@"D:\Work"), "ancestor of active folder must overlap");
            Check.That(!tracker.Overlaps(@"D:\Work\Beta"), "unrelated sibling must not overlap");

            Check.That(!tracker.TryBegin([@"D:\Work\Alpha"], out ActiveMutationLease? dup) && dup is null, "duplicate claim on same path must be blocked");
            Check.That(!tracker.TryBegin([@"D:\Work\Alpha\Sub"], out _), "overlapping child claim must be blocked");
            Check.That(!tracker.TryBegin([@"D:\Work"], out _), "overlapping parent claim must be blocked");

            // Copying or moving an unrelated file into an ancestor folder (D:\Work or D:\) of an active delete must succeed.
            Check.That(tracker.TryBegin([@"D:\Work\photo.jpg"], out ActiveMutationLease? ancestorCopy, readPaths: [@"C:\Inbox\photo.jpg"], targetContainer: @"D:\Work"), "copy into ancestor folder of active delete must be allowed");
            Check.That(tracker.TryBegin([@"D:\photo2.jpg"], out ActiveMutationLease? rootCopy, readPaths: [@"C:\Inbox\photo.jpg"], targetContainer: @"D:\"), "second concurrent read of same source to distinct target must be allowed");
            Check.That(!tracker.TryBegin([@"C:\Inbox\photo.jpg"], out _), "deleting a file actively being copied must be blocked");
            Check.That(!tracker.TryBegin([@"D:\Work\photo.jpg"], out _), "deleting an active copy destination must be blocked");
            Check.That(!tracker.TryBegin([@"D:\Work\Alpha\Sub\incoming.txt"], out _, readPaths: [@"C:\Inbox\incoming.txt"], targetContainer: @"D:\Work\Alpha\Sub"), "copying inside a folder being deleted must be blocked");

            // Upward move (moving a file from a subfolder into its parent folder) must never self-block.
            Check.That(tracker.TryBegin([@"D:\Work\Beta\Sub\doc.txt", @"D:\Work\Beta\doc.txt"], out ActiveMutationLease? upwardMove, targetContainer: @"D:\Work\Beta"), "upward move into parent folder must succeed");

            // Shell places match by exact shell identity, while ZIP entries overlap their archive and nested entries.
            Check.That(tracker.TryBegin(["shell:RecycleBinFolder\\item1"], out ActiveMutationLease? shellBatch), "shell place claim failed");
            Check.That(!tracker.TryBegin(["shell:RecycleBinFolder\\item1"], out _), "duplicate shell place claim must be blocked");
            Check.That(tracker.TryBegin(["shell:RecycleBinFolder\\item2"], out ActiveMutationLease? shellOther), "distinct shell place claim must succeed");

            Check.That(tracker.TryBegin([@"shell:D:\Archives\pack.zip\docs"], out ActiveMutationLease? zipLease), "ZIP entry claim failed");
            Check.That(!tracker.TryBegin([@"shell:D:\Archives\pack.zip\docs\readme.txt"], out _), "nested ZIP entry claim must be blocked");
            Check.That(!tracker.TryBegin([@"shell:D:\Archives\pack.zip\images"], out _), "concurrent write to sibling entry in the same ZIP archive must be blocked");
            Check.That(!tracker.TryBegin([@"D:\Archives\pack.zip"], out _), "deleting parent ZIP file while deleting its entry must be blocked");
            Check.That(tracker.TryBegin([@"shell:D:\Archives\other.zip\images"], out ActiveMutationLease? zipOtherArchive), "writing to a different ZIP archive must succeed");

            tracker.End(zipLease);
            tracker.End(zipOtherArchive);
            Check.That(tracker.TryBegin([@"D:\Out\a"], out ActiveMutationLease? zipReadA, readPaths: [@"shell:D:\Archives\pack.zip\docs"]), "first read out of ZIP must succeed");
            Check.That(tracker.TryBegin([@"D:\Out\b"], out ActiveMutationLease? zipReadB, readPaths: [@"shell:D:\Archives\pack.zip\images"]), "concurrent read of sibling entry in same ZIP must succeed");
            Check.That(!tracker.TryBegin([@"shell:D:\Archives\pack.zip\other"], out _), "writing to ZIP while another copy is reading from it must be blocked");

            tracker.End(first);
            tracker.End(ancestorCopy);
            tracker.End(rootCopy);
            tracker.End(upwardMove);
            tracker.End(shellBatch);
            tracker.End(shellOther);
            tracker.End(zipReadA);
            tracker.End(zipReadB);
            Check.That(!tracker.Overlaps(@"D:\Work\Alpha"), "released path must no longer overlap");
            Check.That(tracker.TryBegin([@"D:\Work\Alpha"], out ActiveMutationLease? retry), "re-claiming after release must succeed");
            tracker.End(retry);
        });

        yield return ("recycle_bin_policy_parses_volume_guid_nuke_flag_and_capacity", "BitBucket volume policy reads NukeOnDelete, NoRecycleFiles, and MiB MaxCapacity accurately, and parses volume GUIDs from Win32 volume names.", () =>
        {
            Check.Equal("{00000000-1111-2222-3333-444444444444}", RecycleBins.ParseVolumeGuid(@"\\?\Volume{00000000-1111-2222-3333-444444444444}\"), "volume GUID extraction");
            Check.Equal(null, RecycleBins.ParseVolumeGuid(@"C:\"), "drive root without GUID must return null");

            RecycleBinVolumeInfo normal = RecycleBins.ReadBitBucketPolicy(nukeOnDeleteValue: 0, maxCapacityMbValue: 93619, noRecyclePolicy: false);
            Check.That(normal.HasRecycleBin, "normal volume must have Recycle Bin");
            Check.Equal(93619L * 1024L * 1024L, normal.MaxCapacityBytes, "MaxCapacity must convert MiB to bytes");

            RecycleBinVolumeInfo nuked = RecycleBins.ReadBitBucketPolicy(nukeOnDeleteValue: 1, maxCapacityMbValue: 93619, noRecyclePolicy: false);
            Check.That(!nuked.HasRecycleBin && nuked.MaxCapacityBytes is null, "NukeOnDelete=1 must disable Recycle Bin");

            RecycleBinVolumeInfo policyOff = RecycleBins.ReadBitBucketPolicy(nukeOnDeleteValue: 0, maxCapacityMbValue: 50000, noRecyclePolicy: true);
            Check.That(!policyOff.HasRecycleBin, "NoRecycleFiles policy must disable Recycle Bin");

            RecycleBinVolumeInfo unset = RecycleBins.ReadBitBucketPolicy(nukeOnDeleteValue: null, maxCapacityMbValue: 0, noRecyclePolicy: false);
            Check.That(unset.HasRecycleBin && unset.MaxCapacityBytes is null, "unset or zero MaxCapacity must leave capacity unknown");

            int highBitMb = unchecked((int)0x80000001u);
            RecycleBinVolumeInfo huge = RecycleBins.ReadBitBucketPolicy(nukeOnDeleteValue: 0, maxCapacityMbValue: highBitMb, noRecyclePolicy: false);
            Check.Equal((long)0x80000001u * 1024L * 1024L, huge.MaxCapacityBytes, "high-bit DWORD MaxCapacity must decode unsigned");

            string system = Path.GetPathRoot(Environment.SystemDirectory)!;
            RecycleBinVolumeInfo sysInfo = RecycleBins.GetVolumeInfo(Path.Combine(system, "some-file.txt"));
            Check.That(sysInfo.HasRecycleBin, "system drive should report Recycle Bin available");
            Check.That(!RecycleBins.GetVolumeInfo(@"\\server\share\file.txt").HasRecycleBin, "UNC path must report no Recycle Bin");
        });

        yield return ("recycle_bin_plan_routes_oversized_items_to_permanent_and_respects_links_and_cloud_roots", "Delete planning routes items larger than the volume's Recycle Bin quota to permanent delete with confirmation while keeping small items in the Recycle Bin, without following junctions, entering cloud roots, or measuring trailing-dot siblings.", () =>
        {
            string root = Fixtures.TempFolder("recycle-plan");
            string smallFile = Fixtures.Write(root, "small.txt", new string('a', 100));
            string bigFile = Fixtures.Write(root, "big.bin", new string('b', 4096));
            string bigFolder = Path.Combine(root, "big-folder");
            Fixtures.Write(bigFolder, @"sub\one.dat", new string('c', 1500));
            Fixtures.Write(bigFolder, @"sub\two.dat", new string('d', 1500));
            string smallFolder = Path.Combine(root, "small-folder");
            Fixtures.Write(smallFolder, "tiny.txt", new string('e', 50));

            Func<string, RecycleBinVolumeInfo> limit2000 = _ => new RecycleBinVolumeInfo(true, 2000);
            Func<string, RecycleBinVolumeInfo> noBin = _ => new RecycleBinVolumeInfo(false, null);

            DeletePlan fits = RecycleBins.PlanDelete([smallFile, smallFolder], false, null, CancellationToken.None, limit2000);
            Check.Sequence([smallFile, smallFolder], fits.RecyclePaths, "fitting items must stay in RecyclePaths");
            Check.Equal(0, fits.PermanentPaths.Count, "fitting items must not go permanent");
            Check.Equal(null, fits.ConfirmationReason, "fitting items must not need permanent confirmation");

            DeletePlan oversizedOnly = RecycleBins.PlanDelete([bigFolder], false, null, CancellationToken.None, limit2000);
            Check.Equal(0, oversizedOnly.RecyclePaths.Count, "oversized folder must not go to RecyclePaths");
            Check.Sequence([bigFolder], oversizedOnly.PermanentPaths, "oversized folder must go to PermanentPaths");
            Check.Equal(PermanentDeleteReason.TooLargeForRecycleBin, oversizedOnly.ConfirmationReason, "oversized reason expected");

            DeletePlan mixed = RecycleBins.PlanDelete([smallFile, bigFile, bigFolder], false, null, CancellationToken.None, limit2000);
            Check.Sequence([smallFile], mixed.RecyclePaths, "small sibling in mixed batch must still recycle");
            Check.Sequence([bigFile, bigFolder], mixed.PermanentPaths, "oversized items in mixed batch must go permanent");
            Check.Equal(PermanentDeleteReason.TooLargeForRecycleBin, mixed.ConfirmationReason, "mixed batch must request TooLargeForRecycleBin confirmation");

            DeletePlan unavailable = RecycleBins.PlanDelete([smallFile], false, null, CancellationToken.None, noBin);
            Check.Sequence([smallFile], unavailable.PermanentPaths, "no-bin volume must go permanent");
            Check.Equal(PermanentDeleteReason.NoRecycleBin, unavailable.ConfirmationReason, "no-bin reason expected");

            DeletePlan explicitPerm = RecycleBins.PlanDelete([smallFile], true, null, CancellationToken.None, limit2000);
            Check.Sequence([smallFile], explicitPerm.PermanentPaths, "Shift+Delete must go permanent");
            Check.Equal(PermanentDeleteReason.UserRequested, explicitPerm.ConfirmationReason, "Shift+Delete reason expected");

            DeletePlan cloudPlan = RecycleBins.PlanDelete([bigFolder], false, p => PathTools.IsSameOrInside(p, bigFolder), CancellationToken.None, limit2000);
            Check.Sequence([bigFolder], cloudPlan.RecyclePaths, "cloud root must stay with shell Recycle Bin");
            Check.Equal(0, cloudPlan.PermanentPaths.Count, "cloud root must not route to direct permanent delete");

            string sibling = Fixtures.Write(root, "doc", new string('z', 4096));
            string trailingDot = Path.Combine(root, "doc.");
            Check.That(!RecycleBins.ExceedsCapacity(trailingDot, 2000, null, CancellationToken.None), "trailing-dot path must never measure sibling");
            Check.That(File.Exists(sibling), "sibling must remain untouched");

            string linkHost = Path.Combine(root, "link-host");
            Directory.CreateDirectory(linkHost);
            string junction = Path.Combine(linkHost, "to-big");
            using (Process mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{bigFolder}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!)
            {
                mklink.WaitForExit();
            }
            Check.That(Directory.Exists(junction), "junction fixture was not created");
            try
            {
                Check.That(!RecycleBins.ExceedsCapacity(junction, 2000, null, CancellationToken.None), "top-level junction must not follow target");
                Check.That(!RecycleBins.ExceedsCapacity(linkHost, 2000, null, CancellationToken.None), "nested junction must not be entered during capacity check");
            }
            finally
            {
                if (Directory.Exists(junction)) Directory.Delete(junction);
            }

            using var cts = new CancellationTokenSource();
            cts.Cancel();
            bool cancelled = false;
            try { RecycleBins.PlanDelete([bigFolder], false, null, cts.Token, limit2000); }
            catch (OperationCanceledException) { cancelled = true; }
            Check.That(cancelled, "user cancellation must abort delete planning");
        });

        yield return ("elevated_force_delete_blocks_system_paths_clouds_and_maps_nested_failures", "Force delete refuses drive roots, core OS folders, system-drive WindowsApps, System Volume Information, Recycle Bin folders, cloud roots, network paths, and trailing-dot paths while allowing secondary-drive leftover folders and mapping nested failures back to requested roots.", () =>
        {
            Check.Equal(32, ElevatedForceDelete.TrusteeStructSize, "x64 TRUSTEE_W struct size");
            Check.Equal(48, ElevatedForceDelete.ExplicitAccessStructSize, "x64 EXPLICIT_ACCESS_W struct size");

            var env = new ElevatedForceDelete.ProtectedEnvironment(
                SystemDriveRoot: @"C:\",
                WindowsDir: @"C:\Windows",
                ProgramFilesDir: @"C:\Program Files",
                ProgramFilesX86Dir: @"C:\Program Files (x86)",
                ProgramDataDir: @"C:\ProgramData",
                UsersDir: @"C:\Users",
                UserProfileDirs: [@"C:\Users\SampleUser", @"C:\Users\OtherUser"]);

            string[] blockedSystem =
            [
                @"C:\", @"E:\",
                @"C:\Windows", @"C:\Windows\System32", @"C:\Windows\System32\drivers",
                @"C:\Program Files", @"C:\Program Files (x86)", @"C:\ProgramData",
                @"C:\Users", @"C:\Users\SampleUser", @"C:\Users\OtherUser",
                @"C:\Program Files\WindowsApps", @"C:\Program Files\WindowsApps\SomeApp",
                @"C:\Program Files\ModifiableWindowsApps", @"C:\Program Files\ModifiableWindowsApps\Game",
                @"C:\Recovery", @"C:\Recovery\WindowsRE",
                @"C:\EFI", @"C:\EFI\Microsoft\Boot",
                @"C:\Boot", @"C:\Boot\BCD",
                @"E:\System Volume Information", @"E:\System Volume Information\tracking.log",
                @"E:\$Recycle.Bin", @"E:\$Recycle.Bin\S-1-5-21-0",
            ];
            foreach (string guarded in blockedSystem)
            {
                Check.That(!ElevatedForceDelete.IsEligible(guarded, null, env, out ForceDeleteBlockKind why) && why == ForceDeleteBlockKind.SystemProtected, $"system path '{guarded}' must be hard-blocked");
            }

            // Extended/device prefixes and forward-slash UNC/extended paths must be rejected at the API boundary.
            Check.That(!ElevatedForceDelete.IsEligible(@"\\?\C:\Windows", null, env, out _), "extended prefix path must be rejected");
            Check.That(!ElevatedForceDelete.IsEligible(@"\\.\C:\Windows", null, env, out _), "device prefix path must be rejected");
            Check.That(!ElevatedForceDelete.IsEligible("//?/C:/Windows/Locked", null, env, out _), "forward-slash extended prefix path must be rejected");
            Check.That(!ElevatedForceDelete.IsEligible("//server/share/folder", null, env, out _), "forward-slash UNC path must be rejected");

            // Ancestor junction pointing to C:\Windows must be caught by canonical path resolution (both existing and non-existent/unopenable children).
            string juncHost = Fixtures.TempFolder("force-delete-canon");
            string toWindows = Path.Combine(juncHost, "win-link");
            using (Process mkWin = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{toWindows}\" \"{Environment.GetFolderPath(Environment.SpecialFolder.Windows)}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!)
            {
                mkWin.WaitForExit();
            }
            if (Directory.Exists(toWindows))
            {
                try
                {
                    Check.That(!ElevatedForceDelete.IsEligible(Path.Combine(toWindows, "System32"), null, out ForceDeleteBlockKind juncWhy) && juncWhy == ForceDeleteBlockKind.SystemProtected, "path traversing junction into Windows must be blocked");
                    Check.That(!ElevatedForceDelete.IsEligible(Path.Combine(toWindows, "UnopenableChild"), null, out ForceDeleteBlockKind ancWhy) && ancWhy == ForceDeleteBlockKind.SystemProtected, "non-existent or unopenable child directly under Windows junction must be blocked via ancestor resolution");
                }
                finally
                {
                    Directory.Delete(toWindows);
                }
            }

            // Reparse classification must distinguish cloud tags from non-cloud special reparse points.
            Check.Equal(ForceDeleteBlockKind.CloudPath, ElevatedForceDelete.ClassifyForbiddenItem(FileAttributes.ReparsePoint, 0x9000001Au, out _), "cloud reparse tag must classify as CloudPath");
            Check.Equal(ForceDeleteBlockKind.UnsupportedPath, ElevatedForceDelete.ClassifyForbiddenItem(FileAttributes.ReparsePoint, 0x8000001Bu, out _), "AppExecLink reparse tag must classify as UnsupportedPath");
            Check.Equal(ForceDeleteBlockKind.None, ElevatedForceDelete.ClassifyForbiddenItem(FileAttributes.ReparsePoint | FileAttributes.Directory, FastPermanentDelete.IoReparseTagMountPoint, out bool isMountLink), "mount-point junction must be allowed as link");
            Check.That(isMountLink, "mount-point junction must report isLink=true");

            Check.That(!ElevatedForceDelete.IsEligible(@"D:\Cloud\Folder", p => PathTools.IsSameOrInside(p, @"D:\Cloud"), env, out ForceDeleteBlockKind cloudWhy) && cloudWhy == ForceDeleteBlockKind.CloudPath, "active cloud root must be blocked");
            Check.That(!ElevatedForceDelete.IsEligible(@"\\server\share\dir", null, env, out _), "UNC path must be blocked");
            Check.That(!ElevatedForceDelete.IsEligible("shell:RecycleBinFolder", null, env, out _), "shell place must be blocked");
            Check.That(!ElevatedForceDelete.IsEligible(@"D:\Work\notes.", null, env, out _), "trailing-dot path must be blocked");

            string[] allowed =
            [
                @"E:\Program Files",
                @"E:\Program Files\ModifiableWindowsApps",
                @"E:\WindowsApps",
                @"D:\Work\OldLockedFolder",
                @"C:\Program Files\OldLeftoverApp",
                @"C:\Users\SampleUser\OldTempFolder",
            ];
            foreach (string ok in allowed)
            {
                Check.That(ElevatedForceDelete.IsEligible(ok, null, env, out ForceDeleteBlockKind why) && why == ForceDeleteBlockKind.None, $"secondary or leftover path '{ok}' should be eligible");
            }

            List<string> mapped = ElevatedForceDelete.MapEligibleFailurePaths(
                [@"E:\Program Files", @"C:\Windows"],
                [
                    (@"E:\Program Files\ModifiableWindowsApps", true),
                    (@"E:\Program Files\ModifiableWindowsApps\sub", true),
                    (@"E:\Other\locked.txt", false),
                    (@"C:\Windows\System32", true),
                ],
                null);
            Check.Sequence([@"E:\Program Files"], mapped, "nested Access Denied failure must map once to eligible requested parent and drop system paths and non-AccessDenied errors");
        });

        yield return ("elevated_force_delete_respects_junctions_cloud_roots_and_appx_guard", "Force delete blocks when an Appx volume still has packages, removes a junction without touching its target, preserves nested cloud roots, and deletes read-only nested trees cleanly.", () =>
        {
            string root = Fixtures.TempFolder("force-delete");
            string appxFolder = Path.Combine(root, "FakeWindowsApps");
            string appxFile = Fixtures.Write(appxFolder, "marker.txt", "keep");
            ForceDeleteResponse appxBlocked = ElevatedForceDelete.TakeOwnershipAndDelete(
                [appxFolder],
                isCloudPath: null,
                appxVolumeGuard: p => new ForceDeleteItemError(p, "FakeWindowsApps", 5, ForceDeleteBlockKind.AppxVolumeHasPackages, "SampleGame.App"));
            Check.Equal(1, appxBlocked.Errors.Count, "blocked Appx volume must report error");
            Check.Equal(ForceDeleteBlockKind.AppxVolumeHasPackages, appxBlocked.Errors[0].BlockKind, "expected AppxVolumeHasPackages block kind");
            Check.Equal("SampleGame.App", appxBlocked.Errors[0].Detail, "blocking package name must be preserved");
            Check.That(File.Exists(appxFile), "blocked Appx folder must remain untouched");

            string outsideTarget = Path.Combine(root, "outside");
            string precious = Fixtures.Write(outsideTarget, "precious.txt", "safe");
            string tree = Path.Combine(root, "locked-tree");
            string roFile = Fixtures.Write(tree, @"sub\readonly.txt", "remove me");
            File.SetAttributes(roFile, FileAttributes.ReadOnly);
            string junction = Path.Combine(tree, "to-outside");
            using (Process mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{outsideTarget}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!)
            {
                mklink.WaitForExit();
            }
            Check.That(Directory.Exists(junction), "junction fixture was not created");

            ForceDeleteResponse removed = ElevatedForceDelete.TakeOwnershipAndDelete([tree], isCloudPath: null, appxVolumeGuard: _ => null);
            Check.Equal(0, removed.Errors.Count, "eligible tree with junction and read-only file should delete cleanly");
            Check.That(!Directory.Exists(tree), "target tree must be deleted");
            Check.That(File.Exists(precious), "junction target outside tree must remain completely untouched");

            string cloudHost = Path.Combine(root, "cloud-host");
            string nestedCloud = Path.Combine(cloudHost, "CloudSync");
            string cloudDoc = Fixtures.Write(nestedCloud, "online.txt", "stay");
            ForceDeleteResponse cloudBlocked = ElevatedForceDelete.TakeOwnershipAndDelete(
                [cloudHost],
                isCloudPath: p => PathTools.IsSameOrInside(p, nestedCloud),
                appxVolumeGuard: _ => null);
            Check.That(cloudBlocked.Errors.Any(e => e.BlockKind == ForceDeleteBlockKind.CloudPath), "nested cloud root must be refused with CloudPath block kind");
            Check.That(File.Exists(cloudDoc), "nested cloud file must never be deleted");
        });
    }

    private static FileEntry Entry(string name, EntryKind kind, long size) => new()
    {
        Name = name,
        FullPath = @"C:\test\" + name,
        Kind = kind,
        Size = size,
        ModifiedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
    };
}
