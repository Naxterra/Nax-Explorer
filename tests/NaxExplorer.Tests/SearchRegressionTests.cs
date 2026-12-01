using NaxExplorer.Search;

namespace NaxExplorer.Tests;

internal static class SearchRegressionTests
{
    public static IEnumerable<(string, string, Action)> All()
    {
        yield return ("smart_filename_patterns_return_only_matching_files", "ZIP, image and question-mark filename patterns keep their literal meaning and never load the semantic model or return documents merely mentioning an extension.", () =>
        {
            using var store = NewStore();
            store.SaveNamesOnly([(@"C:\files\archive.ZIP", 1, 1), (@"C:\files\photo.png", 1, 1), (@"C:\files\scan.jpg", 1, 1), (@"C:\files\part1.bin", 1, 1)]);
            store.Save(@"C:\files\notes.txt", 1, 1, FileState.Indexed, [Chunk("zip png jpg archive notes")]);
            using var host = UnusedModel();
            var search = new HybridSearch(store, host);
            Check.Sequence([@"C:\files\archive.ZIP"], search.Search("*.zip", null, 100).Select(h => h.Path));
            Check.Sequence([@"C:\files\scan.jpg", @"C:\files\photo.png"], search.Search("*.jpg;*.png", null, 100).Select(h => h.Path));
            Check.Sequence([@"C:\files\part1.bin"], search.Search("part?.bin", null, 100).Select(h => h.Path));
            Check.Equal(0, search.Search("missing*.zip", null, 100).Count);
        });
        yield return ("quoted_filename_phrases_match_separators_and_exclude_guesses", "A quoted filename phrase matches spaces, underscores, periods and hyphens consistently, while an absent quoted phrase returns no semantic guesses.", () =>
        {
            using var store = NewStore();
            store.SaveNamesOnly([(@"C:\files\Example_Setup-v2.4.zip", 1, 1)]);
            store.Save(@"C:\files\unrelated.txt", 1, 1, FileState.Indexed, [Chunk("generic setup information")]);
            using var host = UnusedModel();
            var search = new HybridSearch(store, host);
            var hits = search.Search("\"Example Setup v2 4\"", null, 100);
            Check.Sequence([@"C:\files\Example_Setup-v2.4.zip"], hits.Select(h => h.Path));
            Check.That(hits[0].Kinds.HasFlag(MatchKind.Name), "normalized filename was not a name match");
            Check.Equal(0, search.Search("\"missing exact phrase\"", null, 100).Count);
        });
        yield return ("smart_names_accept_apostrophe_and_unicode_variants", "Straight and typographic apostrophes, omitted apostrophes, and composed or decomposed accents find the same filename.", () =>
        {
            using var store = NewStore();
            store.SaveNamesOnly([(@"C:\files\Baldur's Gate 3.url", 1, 1), (@"C:\files\München Übersicht.pdf", 1, 1)]);
            var search = new HybridSearch(store, null);
            foreach (string query in new[] { "Baldur’s Gate 3", "baldurs gate 3", "Baldur's Gate 3" })
                Check.Equal(@"C:\files\Baldur's Gate 3.url", search.Search(query, null, 10).Single().Path);
            foreach (string query in new[] { "München Übersicht", "Mu\u0308nchen U\u0308bersicht", "Munchen Ubersicht" })
                Check.Equal(@"C:\files\München Übersicht.pdf", search.Search(query, null, 10).Single().Path);
        });
        yield return ("exact_filename_stays_above_broader_name_with_content_matches", "A short exact filename stays ahead of a longer filename even when the latter also repeats the query in its contents.", () =>
        {
            using var store = NewStore();
            store.SaveNamesOnly([(@"C:\files\Budget.xlsx", 1, 1)]);
            store.Save(@"C:\files\Budget appendix.txt", 1, 1, FileState.Indexed, [Chunk("budget budget budget appendix")]);
            var hits = new HybridSearch(store, null).Search("budget", null, 100);
            Check.Equal(@"C:\files\Budget.xlsx", hits[0].Path);
        });
        yield return ("full_query_content_matches_do_not_turn_into_any_word_matches", "Searching several words without meaning returns documents containing all query words instead of adding files that contain only one common word.", () =>
        {
            using var store = NewStore();
            store.Save(@"C:\files\complete.txt", 1, 1, FileState.Indexed, [Chunk("invoice tax statement")]);
            store.Save(@"C:\files\partial.txt", 1, 1, FileState.Indexed, [Chunk("invoice invoice invoice")]);
            var hits = new HybridSearch(store, null).Search("invoice tax", null, 100, meaning: false);
            Check.Sequence([@"C:\files\complete.txt"], hits.Select(h => h.Path));
        });
        yield return ("full_text_file_limit_is_not_consumed_by_one_documents_chunks", "A long document cannot consume every full-text candidate slot with its own chunks and hide another matching document.", () =>
        {
            using var store = NewStore();
            store.Save(@"C:\files\long.txt", 1, 1, FileState.Indexed, Enumerable.Range(0, 420).Select(_ => Chunk("needle")).ToList());
            store.Save(@"C:\files\short.txt", 1, 1, FileState.Indexed, [Chunk("needle among other words in a short note")]);
            var hits = store.FullText(["needle"], false, 2, distinctFiles: true);
            Check.Equal(2, hits.Select(h => h.FileId).Distinct().Count());
            Check.Equal(2, new HybridSearch(store, null).Search("needle", null, 10, meaning: false).Count);
        });
        yield return ("empty_identifiers_cancelled_queries_and_questions_are_distinct", "Punctuation and missing identifiers return no guesses, cancellation is honored before reading the index, and a natural-language question retains semantic search.", () =>
        {
            using var store = NewStore();
            store.Save(@"C:\files\record.txt", 1, 1, FileState.Indexed, [Chunk("document information")]);
            using var unused = UnusedModel();
            var search = new HybridSearch(store, unused);
            foreach (string query in new[] { "!!!", "", "   ", "missing7429", "\"qzxvprmtn\"" }) Check.Equal(0, search.Search(query, null, 10).Count);
            Check.Equal(0, search.Search("record", null, 0).Count);
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            bool stopped = false;
            try { search.Search("anything", null, 10, cancelled.Token); }
            catch (OperationCanceledException) { stopped = true; }
            Check.That(stopped, "cancelled query was not stopped");
            using var host = new EmbedderHost(() => new ConstantEmbedder());
            Check.That(new HybridSearch(store, host).Search("Where are my invoices?", null, 10).Any(h => h.Kinds.HasFlag(MatchKind.Meaning)), "question mark was mistaken for a filename wildcard");
        });
        yield return ("semantic_document_limit_and_background_ignore_duplicate_chunks", "A long catalog's repeated chunks neither crowd another relevant document out of the semantic candidate budget nor distort the relevance background.", () =>
        {
            using var store = NewStore();
            store.Save(@"C:\files\catalog.txt", 1, 1, FileState.Indexed, Enumerable.Range(0, 1000).Select(_ => Chunk("catalog records")).ToList());
            store.Save(@"C:\files\guide.txt", 1, 1, FileState.Indexed, [Chunk("maintenance instructions")]);
            using var host = new EmbedderHost(() => new ConstantEmbedder());
            var hits = new HybridSearch(store, host).Search("technical recovery", null, 10);
            Check.Equal(2, hits.Count);
            Check.That(hits.All(h => h.Kinds.HasFlag(MatchKind.Meaning)), "semantic match lost");
        });
        yield return ("semantic_matches_use_filename_context_without_claiming_a_full_name_match", "A partial but relevant filename provides supporting evidence for a semantic result, while query filler words do not count as filename evidence.", () =>
        {
            using var store = NewStore();
            store.Save(@"C:\files\Employment certificate.txt", 1, 1, FileState.Indexed, [new StoredChunk("this certifies the holder works here", VectorMath.Quantize(AtSimilarity(.84f)))]);
            store.Save(@"C:\files\generic.txt", 1, 1, FileState.Indexed, [new StoredChunk("general administrative information", VectorMath.Quantize(AtSimilarity(.86f)))]);
            using var host = new EmbedderHost(() => new ConstantEmbedder());
            var hits = new HybridSearch(store, host).Search("proof of employment", null, 10);
            Check.Equal(@"C:\files\Employment certificate.txt", hits[0].Path);
            Check.That(hits[0].Kinds.HasFlag(MatchKind.Meaning) && !hits[0].Kinds.HasFlag(MatchKind.Name), "partial filename evidence mislabelled as a full name match");
            Check.Equal(0f, new SearchQuery("Where are my documents?").NameSupport("where are my notes.txt"));
        });
        yield return ("single_word_synonyms_remain_searchable_by_meaning", "A single descriptive word with no literal match still searches document meaning rather than silently disabling the model.", () =>
        {
            using var store = NewStore();
            store.Save(@"C:\files\contract.txt", 1, 1, FileState.Indexed, [Chunk("apartment lease agreement")]);
            using var host = new EmbedderHost(() => new ConstantEmbedder());
            var hits = new HybridSearch(store, host).Search("tenancy", null, 10);
            Check.Equal(@"C:\files\contract.txt", hits.Single().Path);
            Check.Equal(MatchKind.Meaning, hits[0].Kinds);
        });
        yield return ("semantic_background_cannot_reject_every_strong_match", "A collection of similarly relevant documents cannot raise the background threshold above its best document, while weak collections still respect the minimum similarity.", () =>
        {
            float[] scores = Enumerable.Range(0, 250).Select(i => i % 2 == 0 ? .88f : .90f).ToArray();
            Check.That(HybridSearch.MeaningFloor(scores, .90f) <= .90f, "background rejected the strongest result");
            Check.That(HybridSearch.MeaningFloor(Enumerable.Repeat(.70f, 250).ToArray(), .70f) >= HybridSearch.MinSimilarity, "weak background lowered the minimum similarity");
        });
        yield return ("semantic_background_rejects_weak_noise_in_large_mixed_index", "In a large mixed index with low average similarity, weak extreme-value noise below the statistical floor is rejected instead of clamping the floor down to the best random document.", () =>
        {
            var scores = new float[5000];
            var random = new Random(13);
            for (int i = 0; i < scores.Length; i++) scores[i] = 0.72f + (float)random.NextDouble() * 0.06f;
            float bestNoise = 0.785f;
            float floor = HybridSearch.MeaningFloor(scores, bestNoise);
            Check.That(floor > bestNoise, $"expected floor above weak noise {bestNoise:F3}, got {floor:F3}");
        });
        yield return ("filename_with_extension_query_finds_path_and_content_matches_without_semantic_guesses", "Searching a concrete filename plus context word finds parent-folder and content matches, never loads the semantic model, and returns no semantic guesses when absent.", () =>
        {
            using var store = NewStore();
            const string exactName = @"C:\files\gemini_instructions.md";
            const string inGeminiFolder = @"C:\files\.gemini\rules\instructions.md";
            const string unrelatedInGemini = @"C:\files\.gemini\rules\other.txt";
            const string contentMention = @"C:\files\notes\instructions.md";
            const string junk = @"C:\files\downloads\conversations.json";
            store.SaveNamesOnly([(exactName, 1, 1), (inGeminiFolder, 1, 1), (unrelatedInGemini, 1, 1)]);
            store.Save(contentMention, 1, 1, FileState.Indexed, [Chunk("guidelines for gemini workflows")]);
            store.Save(junk, 1, 1, FileState.Indexed, [Chunk("unrelated json payload")]);
            using var unused = UnusedModel();
            var search = new HybridSearch(store, unused);

            var hits = search.Search("instructions.md gemini", null, 20);
            Check.Sequence([exactName, inGeminiFolder, contentMention], hits.Select(h => h.Path));
            Check.That(hits[0].Kinds.HasFlag(MatchKind.Name), "exact name match missing Name flag");
            Check.That(hits[1].Kinds.HasFlag(MatchKind.Name), "path+filename match missing Name flag");
            Check.That(hits[2].Kinds.HasFlag(MatchKind.Name) && hits[2].Kinds.HasFlag(MatchKind.Words), "filename+content match missing combined flags");

            Check.Equal(0, search.Search("missing.md gemini", null, 20).Count);
        });
        yield return ("filename_plus_content_lookup_preserves_bm25_order_beyond_200_candidates", "When hundreds of files share a filename alongside hundreds of unrelated content hits, filename-plus-content lookup still finds and ranks the strongest BM25 match without batch or global truncation.", () =>
        {
            using var store = NewStore();
            // 420 unrelated notes that contain "migration" so global ListDepth (400) would crowd out readme.md.
            for (int i = 0; i < 420; i++)
                store.Save($@"C:\files\unrelated_{i:D3}.txt", 1, 1, FileState.Indexed, [Chunk("migration migration migration migration")]);
            // 255 files named readme.md (beyond the 200-ID IN-clause threshold); the best match sits at index 254.
            for (int i = 0; i < 254; i++)
                store.Save($@"C:\files\pkg_{i:D3}\readme.md", 1, 1, FileState.Indexed, [Chunk("general overview without target keyword")]);
            const string bestReadme = @"C:\files\pkg_254\readme.md";
            store.Save(bestReadme, 1, 1, FileState.Indexed, [Chunk("database migration checklist and migration verification steps")]);

            using var unused = UnusedModel();
            var hits = new HybridSearch(store, unused).Search("readme.md migration", null, 10);
            Check.Equal(bestReadme, hits.Single().Path, "best readme.md was truncated or missed");
            Check.That(hits[0].Kinds.HasFlag(MatchKind.Name) && hits[0].Kinds.HasFlag(MatchKind.Words), "combined flags missing");
        });
        yield return ("version_numbers_and_abbreviations_are_not_mistaken_for_filenames", "Queries containing numeric version dots or abbreviations still run semantic search.", () =>
        {
            Check.That(SearchQuery.IsFilenameToken("instructions.md"), "instructions.md should be a filename token");
            Check.That(SearchQuery.IsFilenameToken("archive.7z"), "archive.7z should be a filename token");
            Check.That(SearchQuery.IsFilenameToken("main.c"), "main.c should be a filename token");
            Check.That(!SearchQuery.IsFilenameToken("19.3"), "version 19.3 must not be a filename token");
            Check.That(!SearchQuery.IsFilenameToken("v2.4"), "version v2.4 must not be a filename token");
            Check.That(!SearchQuery.IsFilenameToken("Dr."), "abbreviation Dr. must not be a filename token");
            Check.That(!SearchQuery.IsFilenameToken("u.s.a"), "initialism u.s.a must not be a filename token");

            using var store = NewStore();
            store.Save(@"C:\files\runbook.txt", 1, 1, FileState.Indexed, [Chunk("database upgrade guide")]);
            using var host = new EmbedderHost(() => new ConstantEmbedder());
            var hits = new HybridSearch(store, host).Search("oracle 19.3 upgrade", null, 10);
            Check.That(hits.Any(h => h.Kinds.HasFlag(MatchKind.Meaning)), "numeric version blocked semantic search");
        });
    }

    private static IndexStore NewStore() => IndexStore.Open(Path.Combine(Fixtures.TempFolder("search-regressions"), "index.db"), "test-model");
    private static EmbedderHost UnusedModel() => new(() => throw new Exception("Literal query attempted to load the model."));
    private static StoredChunk Chunk(string text) => new(text, VectorMath.Quantize(ConstantEmbedder.Vector()));
    private static float[] AtSimilarity(float similarity) { var v = new float[EmbeddingModel.Dimensions]; v[0] = similarity; v[1] = MathF.Sqrt(1 - similarity * similarity); return v; }
    private sealed class ConstantEmbedder : IEmbedder
    {
        public int Dimensions => EmbeddingModel.Dimensions;
        public string Device => "test";
        public static float[] Vector() { var v = new float[EmbeddingModel.Dimensions]; v[0] = 1; return v; }
        public float[][] Embed(IReadOnlyList<string> texts, CancellationToken token = default) => texts.Select(_ => Vector()).ToArray();
        public void Dispose() { }
    }
}
