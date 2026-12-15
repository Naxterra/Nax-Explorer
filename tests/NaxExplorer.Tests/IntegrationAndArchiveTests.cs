using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Pipes;
using System.Text;
using NaxExplorer.Core;

namespace NaxExplorer.Tests;

internal static class IntegrationAndArchiveTests
{
    private sealed record FakeEntry(string Text, string? Verb = null, bool Enabled = true, bool Separator = false, IReadOnlyList<FakeEntry>? Children = null)
    {
        public IReadOnlyList<FakeEntry> ChildList => Children ?? [];
    }

    public static IEnumerable<(string, string, Action)> All()
    {
        yield return ("nax_copy_handoff_serializes_and_completes_two_way_named_pipe_handshake",
            "Nax-Copy handoff sends a valid NXC1 frame with ConfirmsAnswerFlag over a named pipe, reads the accept byte, sends the final confirmation byte, and returns false when no server listens.", () =>
        {
            string pipeName = "NaxExplorerTestCopy-" + Guid.NewGuid().ToString("N");
            bool noServer = NaxCopyHandoff.TrySendAsync(pipeName, NaxCopyMode.Copy, @"C:\Dest", [@"C:\Src\a.txt"], TimeSpan.FromMilliseconds(150)).GetAwaiter().GetResult();
            Check.That(!noServer, "expected false when no server listens");

            uint receivedMagic = 0;
            uint receivedMode = 0;
            string receivedDest = "";
            var receivedSources = new List<string>();
            byte receivedConfirm = 0;

            using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            Task serverTask = Task.Run(async () =>
            {
                await server.WaitForConnectionAsync();
                byte[] lenBuf = new byte[4];
                await server.ReadExactlyAsync(lenBuf);
                uint len = BinaryPrimitives.ReadUInt32LittleEndian(lenBuf);
                byte[] body = new byte[len];
                await server.ReadExactlyAsync(body);

                int offset = 0;
                uint ReadU32() { uint v = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(offset, 4)); offset += 4; return v; }
                string ReadStr() { int chars = (int)ReadU32(); string s = Encoding.Unicode.GetString(body, offset, chars * 2); offset += chars * 2; return s; }

                receivedMagic = ReadU32();
                receivedMode = ReadU32();
                receivedDest = ReadStr();
                uint count = ReadU32();
                for (uint i = 0; i < count; i++) receivedSources.Add(ReadStr());

                await server.WriteAsync(new byte[] { 1 });
                await server.FlushAsync();

                byte[] confirm = new byte[1];
                await server.ReadExactlyAsync(confirm);
                receivedConfirm = confirm[0];
            });

            bool sent = NaxCopyHandoff.TrySendAsync(pipeName, NaxCopyMode.Move, @"C:\Dest", [@"C:\Src\a.txt", @"C:\Src\b.txt"], TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            serverTask.GetAwaiter().GetResult();

            Check.That(sent, "expected handoff to succeed");
            Check.Equal(NaxCopyHandoff.MagicTransfer, receivedMagic);
            Check.Equal((uint)NaxCopyMode.Move | NaxCopyHandoff.ConfirmsAnswerFlag, receivedMode);
            Check.Equal(@"C:\Dest", receivedDest);
            Check.Equal(2, receivedSources.Count);
            Check.Equal(@"C:\Src\a.txt", receivedSources[0]);
            Check.Equal(@"C:\Src\b.txt", receivedSources[1]);
            Check.Equal((byte)1, receivedConfirm);
        });

        yield return ("nax_copy_handoff_guards_block_shell_places_archives_same_folder_copy_and_into_self",
            "Nax-Copy handoff eligibility blocks shell places, archive paths, copy/move into self, same-folder duplicate copies, and cloud roots.", () =>
        {
            Check.That(NaxCopyHandoff.CanHandOffTransfer([@"C:\A\file.txt"], @"C:\B", move: false), "cross-folder copy should be eligible");
            Check.That(NaxCopyHandoff.CanHandOffTransfer([@"C:\A\file.txt"], @"C:\B", move: true), "cross-folder move should be eligible");
            Check.That(!NaxCopyHandoff.CanHandOffTransfer([@"C:\A\file.txt"], @"C:\A", move: false), "same-folder copy must stay in Nax-Explorer");
            Check.That(!NaxCopyHandoff.CanHandOffTransfer([@"C:\A\file.txt"], @"C:\A", move: true), "same-folder move no-op must not hand off");
            Check.That(!NaxCopyHandoff.CanHandOffTransfer([@"C:\A"], @"C:\A\Sub", move: false), "copy into self must be blocked");
            Check.That(!NaxCopyHandoff.CanHandOffTransfer([@"C:\A"], @"C:\A\Sub", move: true), "move into self must be blocked");
            Check.That(!NaxCopyHandoff.CanHandOffTransfer([@"shell:C:\A\arch.zip\file.txt"], @"C:\B", move: false), "shell place source must be blocked");
            Check.That(!NaxCopyHandoff.CanHandOffTransfer([@"C:\A\file.txt"], PathTools.ThisPc, move: false), "This PC target must be blocked");
            Check.That(NaxCopyHandoff.CanHandOffPermanentDelete([@"C:\Temp\a.txt"], _ => false), "local permanent delete should be eligible");
            Check.That(!NaxCopyHandoff.CanHandOffPermanentDelete([@"C:\Cloud"], p => p == @"C:\Cloud"), "cloud root must be blocked");
            Check.That(!NaxCopyHandoff.CanHandOffPermanentDelete([@"shell:C:\A\arch.zip\file.txt"], _ => false), "shell place delete must be blocked");
        });

        yield return ("archive_engine_resolves_preferences_and_falls_back_cleanly_when_tool_missing",
            "ArchiveEngine prefers WinRAR then 7-Zip then Windows in auto mode, respects explicit choices, and falls back to Windows when a chosen external tool is missing.", () =>
        {
            var both = new ArchiveEngineAvailability(@"C:\7z.exe", @"C:\WinRAR.exe");
            var only7z = new ArchiveEngineAvailability(@"C:\7z.exe", null);
            var none = new ArchiveEngineAvailability(null, null);

            Check.Equal(ArchiveEngineKind.WinRar, ArchiveEngine.ResolveActive(new AppSettings { ArchiveEngine = "" }, both));
            Check.Equal(ArchiveEngineKind.SevenZip, ArchiveEngine.ResolveActive(new AppSettings { ArchiveEngine = "" }, only7z));
            Check.Equal(ArchiveEngineKind.Windows, ArchiveEngine.ResolveActive(new AppSettings { ArchiveEngine = "" }, none));
            Check.Equal(ArchiveEngineKind.SevenZip, ArchiveEngine.ResolveActive(new AppSettings { ArchiveEngine = "7zip" }, both));
            Check.Equal(ArchiveEngineKind.Windows, ArchiveEngine.ResolveActive(new AppSettings { ArchiveEngine = "winrar" }, only7z));
            Check.Equal(ArchiveEngineKind.Windows, ArchiveEngine.ResolveActive(new AppSettings { ArchiveEngine = "windows" }, both));
        });

        yield return ("archive_engine_builtin_zip_compress_and_extract_never_overwrite_existing_files",
            "Built-in ZIP compression picks unique names without overwriting existing archives, and extraction blocks Zip Slip traversal and preserves existing files.", () =>
        {
            string dir = Fixtures.TempFolder("archive-zip");
            string src = Path.Combine(dir, "note.txt");
            File.WriteAllText(src, "original content");

            var first = ArchiveEngine.CompressAsync([src], dir, "note", ".zip", ArchiveEngineKind.Windows, new(null, null)).GetAwaiter().GetResult();
            Check.That(first.Succeeded, first.ErrorMessage ?? "first compress failed");
            Check.That(File.Exists(first.OutputPath!), "first archive missing");

            var second = ArchiveEngine.CompressAsync([src], dir, "note", ".zip", ArchiveEngineKind.Windows, new(null, null)).GetAwaiter().GetResult();
            Check.That(second.Succeeded, second.ErrorMessage ?? "second compress failed");
            Check.That(!string.Equals(first.OutputPath, second.OutputPath, StringComparison.OrdinalIgnoreCase), "second archive must have unique name");
            Check.That(File.Exists(second.OutputPath!), "second archive missing");

            string slipZip = Path.Combine(dir, "slip.zip");
            using (ZipArchive z = ZipFile.Open(slipZip, ZipArchiveMode.Create))
            {
                ZipArchiveEntry bad = z.CreateEntry("../escaped.txt");
                using (var w = new StreamWriter(bad.Open())) w.Write("bad");
                ZipArchiveEntry good = z.CreateEntry("inside.txt");
                using (var w = new StreamWriter(good.Open())) w.Write("good");
                ZipArchiveEntry noExt = z.CreateEntry("README");
                using (var w = new StreamWriter(noExt.Open())) w.Write("readme2");
                ZipArchiveEntry dirCollision = z.CreateEntry("foldername");
                using (var w = new StreamWriter(dirCollision.Open())) w.Write("file colliding with dir");
            }
            string extractDir = Path.Combine(dir, "out");
            Directory.CreateDirectory(extractDir);
            File.WriteAllText(Path.Combine(extractDir, "inside.txt"), "keep me");
            File.WriteAllText(Path.Combine(extractDir, "README"), "keep readme");
            Directory.CreateDirectory(Path.Combine(extractDir, "foldername"));

            var extracted = ArchiveEngine.ExtractAsync(slipZip, extractDir, ArchiveEngineKind.Windows, new(null, null)).GetAwaiter().GetResult();
            Check.That(extracted.Succeeded, extracted.ErrorMessage ?? "extract failed");
            Check.That(!File.Exists(Path.Combine(dir, "escaped.txt")), "Zip Slip entry must not escape destination");
            Check.Equal("keep me", File.ReadAllText(Path.Combine(extractDir, "inside.txt")));
            Check.That(File.Exists(Path.Combine(extractDir, "inside (2).txt")), "colliding file should extract with unique name");
            Check.Equal("keep readme", File.ReadAllText(Path.Combine(extractDir, "README")));
            Check.That(File.Exists(Path.Combine(extractDir, "README (2)")), "extensionless colliding file must not get trailing dot");
            Check.That(File.Exists(Path.Combine(extractDir, "foldername (2)")), "file colliding with existing directory should extract with unique name");
        });

        yield return ("archive_engine_winrar_local_roundtrip_when_installed",
            "When WinRAR is installed on this PC, ArchiveEngine creates a real .rar archive and extracts it back with matching contents.", () =>
        {
            ArchiveEngineAvailability detected = ArchiveEngine.Detect();
            if (!detected.HasWinRar) throw new SkipException("WinRAR is not installed on this machine.");

            string dir = Fixtures.TempFolder("archive-winrar");
            string src = Path.Combine(dir, "payload.txt");
            File.WriteAllText(src, "winrar roundtrip ok");

            var compressed = ArchiveEngine.CompressAsync([src], dir, "payload", ".rar", ArchiveEngineKind.WinRar, detected).GetAwaiter().GetResult();
            Check.That(compressed.Succeeded, compressed.ErrorMessage ?? "compress failed");
            Check.That(File.Exists(compressed.OutputPath!), "rar output missing");

            string outDir = Path.Combine(dir, "unpacked");
            var extracted = ArchiveEngine.ExtractAsync(compressed.OutputPath!, outDir, ArchiveEngineKind.WinRar, detected).GetAwaiter().GetResult();
            Check.That(extracted.Succeeded, extracted.ErrorMessage ?? "extract failed");
            Check.Equal("winrar roundtrip ok", File.ReadAllText(Path.Combine(outDir, "payload.txt")));

            // Verify WinRAR .zip creation uses -afzip so standard System.IO.Compression.ZipFile can read it.
            var zipped = ArchiveEngine.CompressAsync([src], dir, "payload", ".zip", ArchiveEngineKind.WinRar, detected).GetAwaiter().GetResult();
            Check.That(zipped.Succeeded, zipped.ErrorMessage ?? "winrar zip failed");
            using (ZipArchive opened = ZipFile.OpenRead(zipped.OutputPath!))
                Check.That(opened.Entries.Any(e => string.Equals(e.Name, "payload.txt", StringComparison.OrdinalIgnoreCase)), "WinRAR .zip must be a valid ZIP archive");
        });

        yield return ("context_menu_filter_hides_winrar_and_seven_zip_duplicates_while_keeping_google_drive",
            "When hideArchiveExtensions is enabled, cascaded and flat WinRAR and 7-Zip shell menu entries are suppressed without touching Google Drive or leaving stray separators.", () =>
        {
            var raw = new List<FakeEntry>
            {
                new("WinRAR", Children: [new("Zum Archiv hinzufügen...")]),
                new("7-Zip", Children: [new("Extract Here")]),
                new("Hier entpacken"),
                new("Add to \"sample.rar\""),
                new("", Separator: true),
                new("Mit Google Drive öffnen"),
                new("In Google Drive freigeben"),
                new("", Separator: true),
                new("Extract All...", "extractall"),
            };

            var (_, remaining) = ContextMenuFilter.FilterAndExtractOpenWith(
                raw,
                e => e.Separator,
                e => e.Verb,
                e => e.Text,
                e => e.Enabled,
                e => e.ChildList,
                (e, children) => e with { Children = children },
                promoteOpenWith: false,
                hideWindowsStartPin: false,
                hideWindowsExtract: true,
                hideArchiveExtensions: true);

            Check.Equal(2, remaining.Count);
            Check.Equal("Mit Google Drive öffnen", remaining[0].Text);
            Check.Equal("In Google Drive freigeben", remaining[1].Text);
        });

        yield return ("archive_browser_navigates_breadcrumbs_parent_and_parses_unrar_and_seven_zip_listings",
            "ArchiveBrowser builds archive: locations with parent/breadcrumb navigation and parses both localized UnRAR vt and 7z slt listings including implicit subfolders.", () =>
        {
            string loc = ArchiveBrowser.Location(@"C:\Downloads\game.rar", @"sub\deep");
            Check.That(PathTools.IsArchivePlace(loc), "must be archive place");
            Check.Equal("deep", PathTools.TabTitle(loc, "This PC"));
            Check.Equal(ArchiveBrowser.Location(@"C:\Downloads\game.rar", "sub"), PathTools.Parent(loc));
            Check.Equal(ArchiveBrowser.Location(@"C:\Downloads\game.rar"), PathTools.Parent(ArchiveBrowser.Location(@"C:\Downloads\game.rar", "sub")));
            Check.Equal(@"C:\Downloads", PathTools.Parent(ArchiveBrowser.Location(@"C:\Downloads\game.rar")));

            List<PathSegment> crumbs = PathTools.Segments(loc, "This PC");
            Check.Equal("game.rar", crumbs[^3].Label);
            Check.Equal("sub", crumbs[^2].Label);
            Check.Equal("deep", crumbs[^1].Label);

            string sampleUnRar = """
                        Name: sub\deep\leaf.txt
                         Art: Datei
                       Größe: 42
                    Geändert: 2026-12-05 22:06:57,343410600
                   Attribute: ..A....

                        Name: root.txt
                         Art: Datei
                       Größe: 10
                    Geändert: 2026-12-05 22:06:57,343410600
                   Attribute: ..A....

                        Name: QO
                         Art: Service
                       Größe: 58
                   Attribute: .B

                        Name: Service
                         Art: Datei
                       Größe: 7
                    Geändert: 2026-12-05 22:06:57,343410600
                   Attribute: ..A....
                """;
            List<ArchiveItem> parsedRar = ArchiveBrowser.ParseUnRarTechnicalOutput(sampleUnRar);
            Check.Equal(3, parsedRar.Count);
            Check.That(!parsedRar.Any(i => string.Equals(i.RelativePath, "QO", StringComparison.OrdinalIgnoreCase)), "RAR5 Quick Open service block QO must be filtered out");
            Check.That(parsedRar.Any(i => string.Equals(i.RelativePath, "Service", StringComparison.OrdinalIgnoreCase) && i.Size == 7), "regular file named Service must still be listed");
            List<FileEntry> rootEntries = ArchiveBrowser.BuildDirectoryEntries(@"C:\Downloads\game.rar", "", parsedRar);
            Check.Equal(3, rootEntries.Count);
            Check.That(rootEntries.Any(e => e.Kind == EntryKind.Folder && e.Name == "sub"), "implicit folder sub should be synthesized");
            Check.That(rootEntries.Any(e => e.Kind == EntryKind.File && e.Name == "root.txt" && e.Size == 10), "root file should match");

            string sample7z = """
                Path = alpha\beta.txt
                Size = 128
                Modified = 2026-12-05 22:00:00
                Folder = -
                """;
            List<ArchiveItem> parsed7z = ArchiveBrowser.ParseSevenZipTechnicalOutput(sample7z);
            Check.Equal(1, parsed7z.Count);
            Check.Equal(@"alpha\beta.txt", parsed7z[0].RelativePath);
            Check.Equal(128L, parsed7z[0].Size);
        });

        yield return ("archive_browser_live_winrar_browse_stage_and_extract_entry_when_installed",
            "When WinRAR is installed on this PC, ArchiveBrowser lists folders/files inside a real .rar archive, stages a nested file read-only for opening, and extracts selected entries without overwriting.", () =>
        {
            ArchiveEngineAvailability detected = ArchiveEngine.Detect();
            if (!detected.HasWinRar || ArchiveBrowser.FindUnRar(detected.WinRarExecutable) is null)
                throw new SkipException("WinRAR / UnRAR is not installed on this machine.");

            string dir = Fixtures.TempFolder("archive-browse-rar");
            string sub = Path.Combine(dir, "docs");
            Directory.CreateDirectory(sub);
            string nestedFile = Path.Combine(sub, "readme.txt");
            File.WriteAllText(nestedFile, "inside rar docs");

            var created = ArchiveEngine.CompressAsync([sub], dir, "bundle", ".rar", ArchiveEngineKind.WinRar, detected).GetAwaiter().GetResult();
            Check.That(created.Succeeded, created.ErrorMessage ?? "compress failed");

            List<FileEntry> root = ArchiveBrowser.ReadDirectory(ArchiveBrowser.Location(created.OutputPath!), ArchiveEngineKind.WinRar, detected);
            Check.That(root.Any(e => e.Kind == EntryKind.Folder && e.Name == "docs"), "docs folder should appear at archive root");

            List<FileEntry> insideDocs = ArchiveBrowser.ReadDirectory(ArchiveBrowser.Location(created.OutputPath!, "docs"), ArchiveEngineKind.WinRar, detected);
            FileEntry? readme = insideDocs.FirstOrDefault(e => e.Kind == EntryKind.File && e.Name == "readme.txt");
            Check.That(readme is not null, "readme.txt should appear inside docs");

            string stageRoot = Fixtures.TempFolder("archive-stage");
            ArchiveOperationResult stagedResult = ArchiveBrowser.StageEntryForOpenAsync(readme!.FullPath, ArchiveEngineKind.WinRar, detected, stageRoot).GetAwaiter().GetResult();
            Check.That(stagedResult.Succeeded && stagedResult.OutputPath is not null && File.Exists(stagedResult.OutputPath), stagedResult.ErrorMessage ?? "staged file should exist");
            Check.Equal("inside rar docs", File.ReadAllText(stagedResult.OutputPath!));
            Check.That((File.GetAttributes(stagedResult.OutputPath!) & FileAttributes.ReadOnly) != 0, "staged file must be read-only");

            string extractOut = Fixtures.TempFolder("archive-extract-entry");
            var extracted = ArchiveBrowser.ExtractEntriesAsync([readme.FullPath], extractOut, ArchiveEngineKind.WinRar, detected).GetAwaiter().GetResult();
            Check.That(extracted.Succeeded, extracted.ErrorMessage ?? "entry extract failed");
            Check.Equal("inside rar docs", File.ReadAllText(Path.Combine(extractOut, "docs", "readme.txt")));
        });

        yield return ("archive_engine_formats_output_directory_without_trailing_backslash_for_non_root_paths",
            "ArchiveEngine.FormatOutputDirectory strips trailing backslashes from non-root folders with spaces while preserving drive roots.", () =>
        {
            Check.Equal(@"C:\Program Files\App Folder", ArchiveEngine.FormatOutputDirectory(@"C:\Program Files\App Folder\"));
            Check.Equal(@"C:\Program Files\App Folder", ArchiveEngine.FormatOutputDirectory(@"C:\Program Files\App Folder"));
            Check.Equal(@"C:\", ArchiveEngine.FormatOutputDirectory(@"C:\"));
        });

        yield return ("archive_browser_extracts_to_spaced_folder_and_stages_nested_entries_without_ancestor_prefix",
            "When WinRAR is installed, extracting to a folder with spaces succeeds without double-backslash errors, staging nested entries yields leaf item paths without ancestor prefixes, and traversal paths are rejected.", () =>
        {
            ArchiveEngineAvailability detected = ArchiveEngine.Detect();
            if (!detected.HasWinRar || ArchiveBrowser.FindUnRar(detected.WinRarExecutable) is null)
                throw new SkipException("WinRAR / UnRAR is not installed on this machine.");

            string dir = Fixtures.TempFolder("archive-spaced-stage");
            string nestedRoot = Path.Combine(dir, "Outer");
            string subDir = Path.Combine(nestedRoot, "Sub");
            Directory.CreateDirectory(subDir);
            File.WriteAllText(Path.Combine(nestedRoot, "one.txt"), "first");
            File.WriteAllText(Path.Combine(subDir, "two.txt"), "second");

            var created = ArchiveEngine.CompressAsync([nestedRoot], dir, "spaced", ".rar", ArchiveEngineKind.WinRar, detected).GetAwaiter().GetResult();
            Check.That(created.Succeeded, created.ErrorMessage ?? "compress failed");

            string spacedFullOut = Path.Combine(dir, "Target With Spaces");
            Directory.CreateDirectory(spacedFullOut);
            var fullExtracted = ArchiveEngine.ExtractAsync(created.OutputPath!, spacedFullOut + "\\", ArchiveEngineKind.WinRar, detected).GetAwaiter().GetResult();
            Check.That(fullExtracted.Succeeded, fullExtracted.ErrorMessage ?? "full extract to spaced folder failed");
            Check.Equal("first", File.ReadAllText(Path.Combine(spacedFullOut, "Outer", "one.txt")));

            string oneLoc = ArchiveBrowser.Location(created.OutputPath!, @"Outer\one.txt");
            string subLoc = ArchiveBrowser.Location(created.OutputPath!, @"Outer\Sub");
            string stageRoot = Path.Combine(dir, "Stage With Spaces");
            StagedArchiveTransfer staged = ArchiveBrowser.StageEntriesForTransferAsync([oneLoc, subLoc], ArchiveEngineKind.WinRar, detected, stageRoot).GetAwaiter().GetResult();
            try
            {
                Check.That(staged.Succeeded, staged.ErrorMessage ?? "stage entries failed");
                Check.Equal(2, staged.ItemPaths.Count);
                Check.That(staged.ItemPaths.Any(p => string.Equals(Path.GetFileName(p), "one.txt", StringComparison.OrdinalIgnoreCase) && File.Exists(p)), "staged leaf file should exist");
                Check.That(staged.ItemPaths.Any(p => string.Equals(Path.GetFileName(p), "Sub", StringComparison.OrdinalIgnoreCase) && Directory.Exists(p) && File.Exists(Path.Combine(p, "two.txt"))), "staged subfolder should preserve its own subtree");
            }
            finally
            {
                ArchiveBrowser.CleanupStageDirectory(staged.StageDirectory);
            }
            Check.That(staged.StageDirectory is null || !Directory.Exists(staged.StageDirectory), "stage directory should be cleaned up");

            string badLoc = ArchiveBrowser.Location(created.OutputPath!, @"..\escape.txt");
            StagedArchiveTransfer rejected = ArchiveBrowser.StageEntriesForTransferAsync([badLoc], ArchiveEngineKind.WinRar, detected, stageRoot).GetAwaiter().GetResult();
            Check.That(!rejected.Succeeded, "traversal inner path must be rejected");
        });

        yield return ("archive_progress_parser_reads_unrar_rar_and_seven_zip_progress_without_misreading_filenames",
            "ArchiveProgressParser extracts percentages and filenames from chunked UnRAR, Rar, and 7-Zip -bsp1 output without mistaking percent signs inside filenames for progress.", () =>
        {
            var events = new List<ArchiveProgress>();
            var parser = new ArchiveProgressParser(events.Add);

            string unrarStream =
                "UNRAR 7.30 x64 Freeware\r\n" +
                "Entpacke aus C:\\Downloads\\movie.rar\r\n" +
                "Entpacke    C:\\Out\\clip 100% cut.mkv     \b\b\b\b 41%\b\b\b\b 85%\b\b\b\b100%\b\b\b\b\b  OK \r\n";
            for (int i = 0; i < unrarStream.Length; i += 3)
                parser.Feed(unrarStream.AsSpan(i, Math.Min(3, unrarStream.Length - i)));
            parser.Complete();

            Check.Equal(3, events.Count);
            Check.That(Math.Abs(events[0].Share - 0.41) < 0.001 && events[0].CurrentItem == "clip 100% cut.mkv", $"unexpected first event: {events[0]}");
            Check.That(Math.Abs(events[1].Share - 0.85) < 0.001 && events[1].CurrentItem == "clip 100% cut.mkv", $"unexpected second event: {events[1]}");
            Check.That(Math.Abs(events[2].Share - 1.00) < 0.001 && events[2].CurrentItem == "clip 100% cut.mkv", $"unexpected third event: {events[2]}");

            events.Clear();
            var sevenZipParser = new ArchiveProgressParser(events.Add);
            string sevenZipStream = "  25% - sub\\alpha.bin\r  75% 2 - sub\\beta.bin\r\b\b\b  12% - clip 100% cut.mkv\b\b\b  40% + clip 100% cut.mkv\b\b\b";
            sevenZipParser.Feed(sevenZipStream.AsSpan());
            sevenZipParser.Complete();

            Check.That(events.Any(e => Math.Abs(e.Share - 0.25) < 0.001 && e.CurrentItem == "alpha.bin"), "expected 25% alpha.bin");
            Check.That(events.Any(e => Math.Abs(e.Share - 0.75) < 0.001 && e.CurrentItem == "beta.bin"), "expected 75% beta.bin");
            Check.That(events.Any(e => Math.Abs(e.Share - 0.12) < 0.001 && e.CurrentItem == "clip 100% cut.mkv"), "expected 12% clip 100% cut.mkv");
            Check.That(events.Any(e => Math.Abs(e.Share - 0.40) < 0.001 && e.CurrentItem == "clip 100% cut.mkv"), "expected 40% clip 100% cut.mkv");
            Check.That(!events.Any(e => e.Share >= 0.99), "percent sign inside 7-Zip filename must not trigger 100% progress");
        });

        yield return ("archive_engine_builtin_zip_reports_byte_progress_for_compress_and_extract",
            "Built-in ZIP compression and extraction report progressive completion shares and item names through IProgress.", () =>
        {
            string dir = Fixtures.TempFolder("archive-zip-progress");
            string fileA = Path.Combine(dir, "alpha.bin");
            string fileB = Path.Combine(dir, "beta.bin");
            byte[] payload = new byte[200_000];
            new Random(7).NextBytes(payload);
            File.WriteAllBytes(fileA, payload);
            File.WriteAllBytes(fileB, payload);

            var compressEvents = new List<ArchiveProgress>();
            IProgress<ArchiveProgress> compressProgress = new SyncProgress<ArchiveProgress>(compressEvents.Add);
            var compressed = ArchiveEngine.CompressAsync([fileA, fileB], dir, "bundle", ".zip", ArchiveEngineKind.Windows, new(null, null), default, compressProgress).GetAwaiter().GetResult();
            Check.That(compressed.Succeeded, compressed.ErrorMessage ?? "zip compress failed");
            Check.That(compressEvents.Any(e => e.CurrentItem == "alpha.bin"), "expected alpha.bin in compress progress");
            Check.That(compressEvents.Any(e => e.CurrentItem == "beta.bin"), "expected beta.bin in compress progress");
            Check.That(compressEvents.Last().Share >= 0.99, $"expected compress progress to reach 100%, got {compressEvents.Last().Share}");

            string outDir = Path.Combine(dir, "out");
            var extractEvents = new List<ArchiveProgress>();
            IProgress<ArchiveProgress> extractProgress = new SyncProgress<ArchiveProgress>(extractEvents.Add);
            var extracted = ArchiveEngine.ExtractAsync(compressed.OutputPath!, outDir, ArchiveEngineKind.Windows, new(null, null), default, extractProgress).GetAwaiter().GetResult();
            Check.That(extracted.Succeeded, extracted.ErrorMessage ?? "zip extract failed");
            Check.That(extractEvents.Any(e => e.CurrentItem == "alpha.bin"), "expected alpha.bin in extract progress");
            Check.That(extractEvents.Any(e => e.CurrentItem == "beta.bin"), "expected beta.bin in extract progress");
            Check.That(extractEvents.Last().Share >= 0.99, $"expected extract progress to reach 100%, got {extractEvents.Last().Share}");
            Check.Equal(payload.Length, (int)new FileInfo(Path.Combine(outDir, "alpha.bin")).Length);
        });

        yield return ("archive_engine_and_browser_report_live_winrar_progress_when_installed",
            "When WinRAR, Rar.exe, and UnRAR.exe are installed, compressing, extracting, and staging a .rar archive emit live percentage and filename progress updates.", () =>
        {
            ArchiveEngineAvailability detected = ArchiveEngine.Detect();
            if (!detected.HasWinRar || ArchiveBrowser.FindUnRar(detected.WinRarExecutable) is null || ArchiveEngine.FindRar(detected.WinRarExecutable) is null)
                throw new SkipException("WinRAR / Rar.exe / UnRAR.exe is not installed on this machine.");

            string dir = Fixtures.TempFolder("archive-winrar-progress");
            string fileA = Path.Combine(dir, "partA.bin");
            string fileB = Path.Combine(dir, "partB.bin");
            byte[] data = new byte[2 * 1024 * 1024];
            new Random(99).NextBytes(data);
            File.WriteAllBytes(fileA, data);
            File.WriteAllBytes(fileB, data);

            var compressEvents = new List<ArchiveProgress>();
            var compressed = ArchiveEngine.CompressAsync([fileA, fileB], dir, "stream", ".rar", ArchiveEngineKind.WinRar, detected, default, new SyncProgress<ArchiveProgress>(compressEvents.Add)).GetAwaiter().GetResult();
            Check.That(compressed.Succeeded, compressed.ErrorMessage ?? "rar compress failed");
            Check.That(compressEvents.Any(e => e.Share > 0 && !string.IsNullOrEmpty(e.CurrentItem)), "expected live Rar.exe progress events");
            Check.That(compressEvents.Any(e => e.Share >= 0.99), "expected Rar.exe progress to reach 100%");

            string outDir = Path.Combine(dir, "out");
            var extractEvents = new List<ArchiveProgress>();
            var extracted = ArchiveEngine.ExtractAsync(compressed.OutputPath!, outDir, ArchiveEngineKind.WinRar, detected, default, new SyncProgress<ArchiveProgress>(extractEvents.Add)).GetAwaiter().GetResult();
            Check.That(extracted.Succeeded, extracted.ErrorMessage ?? "rar extract failed");
            Check.That(extractEvents.Any(e => e.Share > 0 && !string.IsNullOrEmpty(e.CurrentItem)), "expected live UnRAR.exe progress events");
            Check.That(extractEvents.Any(e => e.Share >= 0.99), "expected UnRAR.exe progress to reach 100%");

            string stageRoot = Path.Combine(dir, "stage");
            var stageEvents = new List<ArchiveProgress>();
            string locA = ArchiveBrowser.Location(compressed.OutputPath!, "partA.bin");
            StagedArchiveTransfer staged = ArchiveBrowser.StageEntriesForTransferAsync([locA], ArchiveEngineKind.WinRar, detected, stageRoot, default, new SyncProgress<ArchiveProgress>(stageEvents.Add)).GetAwaiter().GetResult();
            try
            {
                Check.That(staged.Succeeded, staged.ErrorMessage ?? "rar stage failed");
                Check.That(stageEvents.Any(e => e.Share > 0 && e.CurrentItem == "partA.bin"), "expected live UnRAR.exe staging progress for partA.bin");
            }
            finally
            {
                ArchiveBrowser.CleanupStageDirectory(staged.StageDirectory);
            }
        });
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }
}
