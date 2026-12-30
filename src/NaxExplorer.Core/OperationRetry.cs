namespace NaxExplorer.Core;

/// <summary>
/// Maps failed items reported by an operation back to the subset of original source paths that need to be retried.
/// </summary>
public static class OperationRetry
{
    /// <summary>
    /// Returns the original source paths (in their original order) that correspond to <paramref name="failures"/>.
    /// Falls back to all <paramref name="originalSources"/> when no per-item failure was recorded (whole-operation error)
    /// or when none of the failures can be matched to a specific source.
    /// </summary>
    public static List<string> SelectFailedSources(
        IReadOnlyList<string> originalSources,
        IReadOnlyList<(string Name, string? Path, string? SourcePath)> failures)
    {
        if (originalSources.Count == 0) return [];
        if (failures.Count == 0) return [.. originalSources];

        var matched = new bool[originalSources.Count];
        string[] normalizedSources = new string[originalSources.Count];
        string[] sourceNames = new string[originalSources.Count];
        for (int i = 0; i < originalSources.Count; i++)
        {
            string normalized = NormalizeForMatch(originalSources[i]);
            normalizedSources[i] = normalized;
            sourceNames[i] = Path.GetFileName(normalized);
        }

        int matchedCount = 0;
        foreach ((string name, string? path, string? sourcePath) in failures)
        {
            bool itemMatched = false;

            // 1. Prefer exact or descendant match on SourcePath (or Path for delete operations where SourcePath is null).
            string? candidatePath = !string.IsNullOrWhiteSpace(sourcePath) ? sourcePath : path;
            if (!string.IsNullOrWhiteSpace(candidatePath))
            {
                string normalizedCandidate = NormalizeForMatch(candidatePath);
                for (int i = 0; i < originalSources.Count; i++)
                {
                    if (PathTools.IsSameOrInside(normalizedCandidate, normalizedSources[i]))
                    {
                        if (!matched[i]) { matched[i] = true; matchedCount++; }
                        itemMatched = true;
                    }
                }
            }

            // 2. Fallback to filename match (for virtual shell items whose parsing path was unavailable).
            if (!itemMatched && !string.IsNullOrWhiteSpace(name))
            {
                string trimmedName = name.Trim();
                for (int i = 0; i < originalSources.Count; i++)
                {
                    if (string.Equals(sourceNames[i], trimmedName, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!matched[i]) { matched[i] = true; matchedCount++; }
                        itemMatched = true;
                    }
                }
            }

            // Never silently drop a failed item when its path or name cannot be mapped back to an original source.
            if (!itemMatched) return [.. originalSources];
        }

        if (matchedCount == 0) return [.. originalSources];

        var result = new List<string>(matchedCount);
        for (int i = 0; i < originalSources.Count; i++)
        {
            if (matched[i]) result.Add(originalSources[i]);
        }
        return result;
    }

    private static string NormalizeForMatch(string path)
    {
        string parsed = PathTools.ParsingName(path);
        return parsed.Length > 3 ? parsed.TrimEnd('\\', '/') : parsed;
    }
}
