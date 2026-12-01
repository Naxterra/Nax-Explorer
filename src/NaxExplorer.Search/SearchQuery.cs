using System.Globalization;
using System.Text;
using NaxExplorer.Core;

namespace NaxExplorer.Search;

/// <summary>Filename syntax stays literal; natural-language searches can also use document meaning.</summary>
internal sealed class SearchQuery
{
    private readonly record struct TermInfo(string Raw, string Normalized, bool IsFilename, bool IsStopWord);

    private static readonly HashSet<string> SingleCharExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "c", "h", "m", "r", "s", "z",
    };

    private readonly NameMatcher? _pattern;
    private readonly TermInfo[] _matchTerms;
    private readonly string[] _contextTerms;
    public IReadOnlyList<string> Terms { get; }
    public IReadOnlyList<string> FilenameTerms { get; }
    public IReadOnlyList<string> NonFilenameTerms { get; }
    public string Phrase { get; }
    public bool IsPattern { get; }
    public bool Literal { get; }
    public bool Identifier { get; }
    public bool HasFilenameToken => FilenameTerms.Count > 0;
    public bool IsEmpty => !IsPattern && _matchTerms.Length == 0;

    public SearchQuery(string text)
    {
        Terms = QueryTerms.Split(text);
        string plain = text.Replace("\"", "").Trim();
        IsPattern = plain.Contains('*') || plain.Contains('?') && !plain.Any(char.IsWhiteSpace)
            && (plain.Contains('.') || plain.All(c => c == '?'));
        if (IsPattern) _pattern = new NameMatcher(plain);
        Literal = IsPattern || text.Contains('"');
        Identifier = Terms.Count == 1 && (plain.Any(char.IsDigit) || plain.IndexOfAny(['\\', '/', '@']) >= 0);

        var matchTerms = new List<TermInfo>(Terms.Count);
        var filenameTerms = new List<string>();
        var nonFilenameTerms = new List<string>();
        foreach (string term in Terms)
        {
            string normalized = NormalizeName(term);
            if (normalized.Length == 0) continue;
            bool isFilename = !IsPattern && IsFilenameToken(term);
            bool isStopWord = !isFilename && ContextStopWords.Contains(normalized);
            matchTerms.Add(new TermInfo(term, normalized, isFilename, isStopWord));
            if (isFilename) filenameTerms.Add(term);
            else nonFilenameTerms.Add(term);
        }
        _matchTerms = [.. matchTerms];
        FilenameTerms = filenameTerms;
        NonFilenameTerms = nonFilenameTerms;
        Phrase = NormalizeName(plain);
        _contextTerms = Phrase.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(t => t.Length > 2 && !ContextStopWords.Contains(t)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static bool IsFilenameToken(string term)
    {
        if (term.Length < 3 || term.Contains(' ')) return false;
        int dot = term.LastIndexOf('.');
        if (dot <= 0 || dot >= term.Length - 1) return false;
        ReadOnlySpan<char> stem = term.AsSpan(0, dot);
        ReadOnlySpan<char> ext = term.AsSpan(dot + 1);
        if (ext.Length is < 1 or > 10) return false;
        bool stemHasAlnum = false;
        foreach (char c in stem)
        {
            if (char.IsLetterOrDigit(c)) { stemHasAlnum = true; break; }
        }
        if (!stemHasAlnum) return false;
        bool extHasLetter = false;
        foreach (char c in ext)
        {
            if (!char.IsAsciiLetterOrDigit(c)) return false;
            if (char.IsAsciiLetter(c)) extHasLetter = true;
        }
        if (!extHasLetter) return false;
        if (ext.Length == 1 && !SingleCharExtensions.Contains(ext.ToString())) return false;
        if (stem.Contains('.') && stem.Length <= 3 && !stem.ContainsAnyInRange('0', '9'))
        {
            bool allSingle = true;
            foreach (Range part in stem.Split('.'))
            {
                if (part.End.Value - part.Start.Value > 1) { allSingle = false; break; }
            }
            if (allSingle) return false;
        }
        return true;
    }

    private static bool TermMatchesName(TermInfo term, string rawName, string normalizedName) =>
        term.IsFilename
            ? rawName.Contains(term.Raw, StringComparison.OrdinalIgnoreCase)
            : normalizedName.Contains(term.Normalized, StringComparison.OrdinalIgnoreCase);

    public bool MatchesName(string name)
    {
        if (_pattern is not null) return _pattern.Matches(name);
        if (_matchTerms.Length == 0) return false;
        string normalized = NormalizeName(name);
        foreach (TermInfo term in _matchTerms)
        {
            if (!TermMatchesName(term, name, normalized)) return false;
        }
        return true;
    }

    /// <summary>
    /// True when the file's own name matches all filename-with-extension terms (and at least one meaningful term),
    /// while the remaining query words match its folder path. Keeps multi-word queries such as "instructions.md gemini"
    /// working when "gemini" is the parent folder rather than part of the file name.
    /// </summary>
    public bool MatchesPath(string path, string? scope = null)
    {
        if (_pattern is not null || Literal || _matchTerms.Length < 2) return false;
        string name = Path.GetFileName(path);
        string? directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(directory)) return false;

        string searchableDir = ScopeDirectory(directory, scope);
        if (searchableDir.Length == 0) return false;

        string normalizedName = NormalizeName(name);
        string? normalizedDir = null;
        bool hasNonStopWord = _matchTerms.Any(t => !t.IsStopWord);
        bool nameContributed = false;

        foreach (TermInfo term in _matchTerms)
        {
            if (TermMatchesName(term, name, normalizedName))
            {
                if (!hasNonStopWord || !term.IsStopWord) nameContributed = true;
                continue;
            }
            // An explicit filename-with-extension token must match the file's own name, not merely an ancestor folder.
            if (term.IsFilename) return false;
            normalizedDir ??= NormalizeName(searchableDir);
            if (!normalizedDir.Contains(term.Normalized, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return nameContributed;
    }

    /// <summary>True when the file's own name matches every explicit filename-with-extension token in the query.</summary>
    public bool MatchesFilenameTokens(string name)
    {
        if (!HasFilenameToken) return false;
        foreach (TermInfo term in _matchTerms)
        {
            if (term.IsFilename && !name.Contains(term.Raw, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    private static string ScopeDirectory(string directory, string? scope)
    {
        if (string.IsNullOrEmpty(scope)) return directory;
        string trimmedScope = scope.TrimEnd('\\', '/');
        if (trimmedScope.Length <= 2) return directory;
        string scopeName = Path.GetFileName(trimmedScope);
        if (directory.Equals(trimmedScope, StringComparison.OrdinalIgnoreCase)) return scopeName;
        if (directory.StartsWith(trimmedScope + "\\", StringComparison.OrdinalIgnoreCase))
        {
            string relative = directory[(trimmedScope.Length + 1)..];
            return scopeName.Length > 0 ? scopeName + "\\" + relative : relative;
        }
        return directory;
    }

    public int NameTier(string name)
    {
        if (NormalizeName(name).Equals(Phrase, StringComparison.OrdinalIgnoreCase)) return 0;
        string stem = NormalizeName(Path.GetFileNameWithoutExtension(name));
        if (stem.Equals(Phrase, StringComparison.OrdinalIgnoreCase)) return 1;
        return stem.Contains(Phrase, StringComparison.OrdinalIgnoreCase) ? 2 : 3;
    }

    /// <summary>Partial filename evidence supports a semantic match, without claiming that every query word matched.</summary>
    public float NameSupport(string name)
    {
        if (_contextTerms.Length == 0) return 0;
        string[] words = NormalizeName(Path.GetFileNameWithoutExtension(name)).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int matched = _contextTerms.Count(term => words.Any(word => word.StartsWith(term, StringComparison.OrdinalIgnoreCase)));
        return (float)matched / _contextTerms.Length;
    }

    private static readonly HashSet<string> ContextStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "with", "from", "are", "was", "were", "what", "where", "which", "find", "show", "please",
        "der", "die", "das", "den", "dem", "des", "ein", "eine", "einer", "eines", "und", "oder", "ist", "sind", "mit", "von", "fur", "welche", "suche", "finde", "zeige", "mir", "mein", "meine", "bitte",
    };

    /// <summary>Compare composed and decomposed accents, apostrophes and filename separators consistently.</summary>
    public static string NormalizeName(string name)
    {
        var result = new StringBuilder(name.Length);
        foreach (char c in name.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark || c is '\'' or '\u2018' or '\u2019' or '\u02BC') continue;
            if (char.IsLetterOrDigit(c)) result.Append(c);
            else if (result.Length > 0 && result[^1] != ' ') result.Append(' ');
        }
        return result.ToString().Trim();
    }
}
