namespace NaxExplorer.Core;

/// <summary>
/// Pure filtering and placement rules for Windows shell context-menu entries merged into Nax Explorer's own menu.
/// Removes duplicate verbs that Nax Explorer already provides, hides "Create shortcut" ("link"), collapses stray
/// separators, and promotes Windows' usable "Open with" entry into the app's Open With slot right after Open.
/// </summary>
public static class ContextMenuFilter
{
    /// <summary>
    /// Commands the app's own menu already provides, commands that open Explorer windows, and "Create shortcut"
    /// ("link"), which is intentionally omitted.
    /// </summary>
    private static readonly HashSet<string> ExcludedVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "open", "opennew", "explore", "opennewwindow", "opennewprocess", "opennewtab", "cut", "copy", "paste", "delete",
        "rename", "properties", "copyaspath", "pintohome", "find", "refresh", "undo", "redo", "link",
        ExplorerReplacement.Verb,
    };

    public static bool IsExcludedVerb(string? verb, bool hideWindowsStartPin, bool hideWindowsExtract, bool hideArchiveExtensions = false)
    {
        if (string.IsNullOrEmpty(verb)) return false;
        if (ExcludedVerbs.Contains(verb)) return true;
        if (hideWindowsStartPin && string.Equals(verb, "pintostartscreen", StringComparison.OrdinalIgnoreCase)) return true;
        if (hideWindowsExtract && (string.Equals(verb, "extract", StringComparison.OrdinalIgnoreCase)
            || string.Equals(verb, "extractall", StringComparison.OrdinalIgnoreCase)
            || string.Equals(verb, "Windows.CompressedFolder.extract", StringComparison.OrdinalIgnoreCase))) return true;
        if (hideArchiveExtensions && IsArchiveExtensionVerb(verb)) return true;
        return false;
    }

    private static bool IsArchiveExtensionVerb(string verb) =>
        verb.StartsWith("WinRAR", StringComparison.OrdinalIgnoreCase)
        || verb.StartsWith("7-Zip", StringComparison.OrdinalIgnoreCase)
        || verb.StartsWith("SevenZip", StringComparison.OrdinalIgnoreCase)
        || string.Equals(verb, "Windows.CompressToZip", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when a merged shell menu entry belongs to WinRAR's or 7-Zip's shell extension and would duplicate
    /// Nax Explorer's own compact Archive submenu.
    /// </summary>
    public static bool IsArchiveExtensionEntry(string? verb, string text, bool hasChildren)
    {
        if (!string.IsNullOrEmpty(verb) && IsArchiveExtensionVerb(verb)) return true;
        string clean = text.Replace("&", "", StringComparison.Ordinal).Trim();
        if (clean.Length == 0) return false;
        if (hasChildren && (string.Equals(clean, "WinRAR", StringComparison.OrdinalIgnoreCase)
            || string.Equals(clean, "7-Zip", StringComparison.OrdinalIgnoreCase)))
            return true;
        // WinRAR non-cascaded flat shell extension items (English and German).
        return clean.StartsWith("Add to archive", StringComparison.OrdinalIgnoreCase)
            || clean.StartsWith("Zum Archiv hinzufügen", StringComparison.OrdinalIgnoreCase)
            || clean.StartsWith("Extract files", StringComparison.OrdinalIgnoreCase)
            || clean.StartsWith("Dateien entpacken", StringComparison.OrdinalIgnoreCase)
            || string.Equals(clean, "Extract Here", StringComparison.OrdinalIgnoreCase)
            || string.Equals(clean, "Hier entpacken", StringComparison.OrdinalIgnoreCase)
            || clean.StartsWith("Extract to ", StringComparison.OrdinalIgnoreCase)
            || clean.StartsWith("Entpacken nach ", StringComparison.OrdinalIgnoreCase)
            || ((clean.StartsWith("Add to \"", StringComparison.OrdinalIgnoreCase)
                || clean.StartsWith("Zu \"", StringComparison.OrdinalIgnoreCase)
                || clean.StartsWith("Compress and email", StringComparison.OrdinalIgnoreCase)
                || clean.StartsWith("Packen und als E-Mail", StringComparison.OrdinalIgnoreCase))
                && (clean.Contains(".rar", StringComparison.OrdinalIgnoreCase)
                    || clean.Contains(".zip", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// Filters a tree of shell menu entries, optionally pulling out Windows' usable "Open with" entry (a single
    /// enabled "openas" command or a submenu containing one) so the caller can place it directly after "Open".
    /// </summary>
    public static (T? PromotedOpenWith, List<T> Remaining) FilterAndExtractOpenWith<T>(
        IEnumerable<T> entries,
        Func<T, bool> isSeparator,
        Func<T, string?> getVerb,
        Func<T, string> getText,
        Func<T, bool> isEnabled,
        Func<T, IReadOnlyList<T>> getChildren,
        Func<T, IReadOnlyList<T>, T> withChildren,
        bool promoteOpenWith,
        bool hideWindowsStartPin,
        bool hideWindowsExtract,
        bool hideArchiveExtensions = false) where T : class
    {
        T? promoted = null;
        List<T> filtered = FilterLevel(
            entries,
            isTopLevel: true,
            isSeparator,
            getVerb,
            getText,
            isEnabled,
            getChildren,
            withChildren,
            promoteOpenWith,
            hideWindowsStartPin,
            hideWindowsExtract,
            hideArchiveExtensions,
            ref promoted);
        return (promoted, filtered);
    }

    private static List<T> FilterLevel<T>(
        IEnumerable<T> entries,
        bool isTopLevel,
        Func<T, bool> isSeparator,
        Func<T, string?> getVerb,
        Func<T, string> getText,
        Func<T, bool> isEnabled,
        Func<T, IReadOnlyList<T>> getChildren,
        Func<T, IReadOnlyList<T>, T> withChildren,
        bool promoteOpenWith,
        bool hideWindowsStartPin,
        bool hideWindowsExtract,
        bool hideArchiveExtensions,
        ref T? promoted) where T : class
    {
        var result = new List<T>();
        foreach (T entry in entries)
        {
            if (isSeparator(entry))
            {
                if (result.Count > 0 && !isSeparator(result[^1])) result.Add(entry);
                continue;
            }
            string? verb = getVerb(entry);
            string text = getText(entry);
            if (IsExcludedVerb(verb, hideWindowsStartPin, hideWindowsExtract, hideArchiveExtensions)) continue;
            if (text.Length == 0) continue;

            IReadOnlyList<T> rawChildren = getChildren(entry);
            if (hideArchiveExtensions && isTopLevel && IsArchiveExtensionEntry(verb, text, rawChildren.Count > 0))
                continue;
            T candidate = entry;
            if (rawChildren.Count > 0)
            {
                T? ignored = null;
                List<T> keptChildren = FilterLevel(
                    rawChildren,
                    isTopLevel: false,
                    isSeparator,
                    getVerb,
                    getText,
                    isEnabled,
                    getChildren,
                    withChildren,
                    promoteOpenWith: false,
                    hideWindowsStartPin,
                    hideWindowsExtract,
                    hideArchiveExtensions,
                    ref ignored);
                if (keptChildren.Count == 0) continue;
                candidate = withChildren(entry, keptChildren);
            }

            if (isTopLevel && promoteOpenWith && ContainsOpenAs(candidate, isSeparator, getVerb, getChildren))
            {
                if (promoted is null && ContainsEnabledOpenAs(candidate, isSeparator, getVerb, isEnabled, getChildren))
                {
                    promoted = candidate;
                }
                // Drop disabled or duplicate Open With entries from the lower shell section so the app's top Open With
                // slot is never duplicated by a greyed-out Windows Open With entry.
                continue;
            }

            result.Add(candidate);
        }
        while (result.Count > 0 && isSeparator(result[^1])) result.RemoveAt(result.Count - 1);
        return result;
    }

    private static bool ContainsOpenAs<T>(
        T entry,
        Func<T, bool> isSeparator,
        Func<T, string?> getVerb,
        Func<T, IReadOnlyList<T>> getChildren)
    {
        if (isSeparator(entry)) return false;
        IReadOnlyList<T> children = getChildren(entry);
        if (children.Count == 0)
            return string.Equals(getVerb(entry), "openas", StringComparison.OrdinalIgnoreCase);
        foreach (T child in children)
        {
            if (ContainsOpenAs(child, isSeparator, getVerb, getChildren)) return true;
        }
        return false;
    }

    private static bool ContainsEnabledOpenAs<T>(
        T entry,
        Func<T, bool> isSeparator,
        Func<T, string?> getVerb,
        Func<T, bool> isEnabled,
        Func<T, IReadOnlyList<T>> getChildren)
    {
        if (isSeparator(entry)) return false;
        IReadOnlyList<T> children = getChildren(entry);
        if (children.Count == 0)
            return isEnabled(entry) && string.Equals(getVerb(entry), "openas", StringComparison.OrdinalIgnoreCase);
        if (!isEnabled(entry)) return false;
        foreach (T child in children)
        {
            if (ContainsEnabledOpenAs(child, isSeparator, getVerb, isEnabled, getChildren)) return true;
        }
        return false;
    }
}
