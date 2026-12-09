using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using NaxExplorer.Core;
using NaxExplorer.Shell;

namespace NaxExplorer.Services;

/// <summary>
/// Sets a picture as the Windows desktop background. Formats not natively accepted by SPI_SETDESKWALLPAPER (such as
/// HEIC, AVIF, WebP, or camera RAW), temporary archive-staged files, and pictures with an active viewer turn or flip
/// are rendered to a persistent local PNG first so the wallpaper remains valid across restarts and never mutates the
/// user's original file.
/// </summary>
internal static class WallpaperService
{
    public static async Task SetDesktopBackgroundAsync(
        string sourcePath,
        WallpaperStyle style,
        PictureTransform transform,
        CancellationToken token)
    {
        if (CloudFiles.IsOnlineOnly(sourcePath))
        {
            throw new IOException(Loc.T("OnlineOnlyNote"));
        }

        string targetPath = sourcePath;
        if (WallpaperSupport.NeedsTranscode(sourcePath, transform))
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            targetPath = WallpaperSupport.CachePath(localAppData);
            await ImageLoader.SaveTransformedAsync(sourcePath, targetPath, transform, token);
        }

        await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            object? previousStyle = null;
            object? previousTile = null;
            bool styleWritten = false;
            if (WallpaperSupport.RegistryValues(style) is { } values)
            {
                using RegistryKey? desktop = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop", writable: true);
                if (desktop is not null)
                {
                    previousStyle = desktop.GetValue("WallpaperStyle");
                    previousTile = desktop.GetValue("TileWallpaper");
                    desktop.SetValue("WallpaperStyle", values.WallpaperStyle, RegistryValueKind.String);
                    desktop.SetValue("TileWallpaper", values.TileWallpaper, RegistryValueKind.String);
                    styleWritten = true;
                }
            }
            if (!Native.SystemParametersInfoW(
                Native.SPI_SETDESKWALLPAPER,
                0,
                targetPath,
                Native.SPIF_UPDATEINIFILE | Native.SPIF_SENDCHANGE))
            {
                int err = Marshal.GetLastWin32Error();
                if (styleWritten)
                {
                    using RegistryKey? desktop = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop", writable: true);
                    if (desktop is not null)
                    {
                        if (previousStyle is not null) desktop.SetValue("WallpaperStyle", previousStyle);
                        else desktop.DeleteValue("WallpaperStyle", throwOnMissingValue: false);
                        if (previousTile is not null) desktop.SetValue("TileWallpaper", previousTile);
                        else desktop.DeleteValue("TileWallpaper", throwOnMissingValue: false);
                    }
                }
                throw new Win32Exception(err);
            }
        }, token);
    }
}
