namespace NaxExplorer.Core;

public enum WallpaperStyle
{
    Current,
    Fill,
    Fit,
    Stretch,
    Tile,
    Center,
    Span,
}

/// <summary>
/// Pure rules for setting a picture as the Windows desktop background and choosing a default Save As file name.
/// </summary>
public static class WallpaperSupport
{
    private static readonly HashSet<string> DirectWallpaperExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".bmp",
    };

    private static readonly HashSet<string> EncodableSaveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff",
    };

    /// <summary>
    /// Maps a chosen wallpaper fit mode to the HKCU\Control Panel\Desktop WallpaperStyle and TileWallpaper values, or
    /// null when the user's current Windows setting should be left unchanged.
    /// </summary>
    public static (string WallpaperStyle, string TileWallpaper)? RegistryValues(WallpaperStyle style) => style switch
    {
        WallpaperStyle.Fill => ("10", "0"),
        WallpaperStyle.Fit => ("6", "0"),
        WallpaperStyle.Stretch => ("2", "0"),
        WallpaperStyle.Tile => ("0", "1"),
        WallpaperStyle.Center => ("0", "0"),
        WallpaperStyle.Span => ("22", "0"),
        _ => null,
    };

    /// <summary>
    /// True when the picture must be rendered to a persistent local PNG before passing it to Windows' wallpaper API:
    /// when a viewer turn/flip is active, when the format is not natively accepted by SPI_SETDESKWALLPAPER (for
    /// example HEIC, AVIF, WebP, or camera RAW), or when the file lives in a temporary archive-open staging folder.
    /// </summary>
    public static bool NeedsTranscode(string path, PictureTransform transform)
    {
        if (!transform.IsIdentity) return true;
        string extension = Path.GetExtension(path);
        if (!DirectWallpaperExtensions.Contains(extension)) return true;
        return IsTemporaryStagedPath(path);
    }

    public static bool IsTemporaryStagedPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string normalized = path.Replace('/', '\\');
        return normalized.Contains(@"\Nax-Explorer\zip-open\", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains(@"\Nax-Explorer\archive-open\", StringComparison.OrdinalIgnoreCase);
    }

    public static string CachePath(string localAppData) =>
        Path.Combine(localAppData, "Nax-Explorer", "wallpaper.png");

    /// <summary>
    /// Picks a clean default file name for Save As, keeping the source extension when Windows Imaging can encode it
    /// directly and falling back to PNG for camera RAW, HEIC, AVIF, WebP, GIF, or ICO sources.
    /// </summary>
    public static string SuggestedSaveAsName(string sourcePath)
    {
        string stem = Path.GetFileNameWithoutExtension(sourcePath);
        if (string.IsNullOrWhiteSpace(stem)) stem = "image";
        string extension = Path.GetExtension(sourcePath);
        string targetExtension = EncodableSaveExtensions.Contains(extension) ? extension.ToLowerInvariant() : ".png";
        return stem + targetExtension;
    }
}
