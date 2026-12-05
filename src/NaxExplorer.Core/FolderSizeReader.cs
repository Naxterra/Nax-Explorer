using System.IO.Enumeration;

namespace NaxExplorer.Core;

/// <summary>A metadata-only size; partial totals are lower bounds rather than exact sizes.</summary>
public sealed record FolderSizeResult(long Bytes, bool IsPartial);

public static class FolderSizeReader
{
    /// <summary>Counts a local folder without following links or fetching online-only directory listings.</summary>
    public static FolderSizeResult? Measure(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (FolderStats.IsNetworkPath(path)) return null;
        try
        {
            FileAttributes rootAttributes = File.GetAttributes(path);
            if (!FolderStats.Enters(path, rootAttributes)) return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }

        var pending = new Stack<string>();
        pending.Push(path);
        long bytes = 0;
        bool partial = false;
        bool atRoot = true;
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false };
        while (pending.TryPop(out string? folder))
        {
            token.ThrowIfCancellationRequested();
            bool isRoot = atRoot;
            atRoot = false;
            try
            {
                // Only allocate full path strings for subdirectories; files only contribute their byte length.
                var entries = new FileSystemEnumerable<(string? Path, bool Directory, long Size, FileAttributes Attributes)>(folder,
                    (ref FileSystemEntry entry) => entry.IsDirectory
                        ? (entry.ToFullPath(), true, 0L, entry.Attributes)
                        : (null, false, entry.Length, entry.Attributes),
                    options);
                foreach (var entry in entries)
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.Directory)
                    {
                        if (entry.Path is not null && FolderStats.Enters(entry.Path, entry.Attributes)) pending.Push(entry.Path);
                        else partial = true;
                    }
                    else bytes = checked(bytes + entry.Size);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                if (isRoot) return null;
                partial = true;
            }
        }
        return new(bytes, partial);
    }
}
