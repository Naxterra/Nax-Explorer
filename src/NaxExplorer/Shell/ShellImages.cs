using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace NaxExplorer.Shell;

/// <summary>Pixels of an icon or thumbnail in premultiplied BGRA order, ready for a WriteableBitmap.</summary>
internal sealed record ImagePixels(int Width, int Height, byte[] Bgra);

/// <summary>
/// Gets icons and thumbnails from Windows, the same ones Explorer shows, including thumbnails of videos, PDFs and
/// Office files. Icons run on a dedicated fast STA lane and thumbnails run on a separate multi-thread STA pool, newest
/// first, so slow video/PDF thumbnail handlers never starve Details-view icons and scrolled-past rows are skipped.
/// </summary>
internal static class ShellImages
{
    private sealed record Request(string Path, int Size, bool Thumbnail, Func<bool> StillWanted, Action<ImagePixels?> Done);

    private sealed class Lane
    {
        private readonly ConcurrentStack<Request> _pending = new();
        private readonly SemaphoreSlim _signal = new(0);
        private int _started;
        private readonly string _name;
        private readonly int _workers;
        private readonly ThreadPriority _priority;

        public Lane(string name, int workers, ThreadPriority priority)
        {
            _name = name;
            _workers = workers;
            _priority = priority;
        }

        public void Enqueue(Request request)
        {
            if (Interlocked.Exchange(ref _started, 1) == 0)
            {
                for (int i = 0; i < _workers; i++)
                {
                    var thread = new Thread(Work) { IsBackground = true, Name = $"{_name} {i}", Priority = _priority };
                    thread.SetApartmentState(ApartmentState.STA);
                    thread.Start();
                }
            }
            _pending.Push(request);
            _signal.Release();
        }

        private void Work()
        {
            while (true)
            {
                _signal.Wait();
                if (!_pending.TryPop(out Request? request)) continue;
                if (!request.StillWanted())
                {
                    // The row left the screen; the caller asks again when it comes back.
                    request.Done(null);
                    continue;
                }
                ImagePixels? pixels = null;
                try
                {
                    pixels = Get(request.Path, request.Size, request.Thumbnail);
                }
                catch (Exception ex) when (ex is COMException or ArgumentException or InvalidCastException or UnauthorizedAccessException)
                {
                    // A broken thumbnail handler gives no picture, never a crash.
                }
                request.Done(pixels);
            }
        }
    }

    private static readonly Lane IconLane = new("Shell icons", workers: 1, ThreadPriority.Normal);
    private static readonly Lane ThumbnailLane = new("Shell thumbnails", workers: Math.Clamp(Environment.ProcessorCount / 2, 2, 4), ThreadPriority.BelowNormal);

    public static void Enqueue(string path, int size, bool thumbnail, Func<bool> stillWanted, Action<ImagePixels?> done)
    {
        var request = new Request(path, size, thumbnail, stillWanted, done);
        (thumbnail ? ThumbnailLane : IconLane).Enqueue(request);
    }

    /// <summary>Gets one image on the calling thread, which must be an STA thread.</summary>
    public static ImagePixels? Get(string path, int size, bool thumbnail)
    {
        // Virtual archive entries do not exist on disk: get their extension or folder icon via SHGetFileInfo without touching disk.
        if (Core.PathTools.IsArchivePlace(path))
            return GetVirtualArchiveIcon(path, size);
        // Making a thumbnail of an online-only cloud file or a cloud folder could hydrate online files, so use its icon.
        if (thumbnail && ShouldAvoidThumbnail(path)) thumbnail = false;
        Guid riid = Native.IID_IShellItem;
        if (Native.SHCreateItemFromParsingName(path, IntPtr.Zero, ref riid, out IShellItem item) != 0) return null;
        try
        {
            if (item is not IShellItemImageFactory factory) return null;
            uint flags = thumbnail ? Native.SIIGBF_RESIZETOFIT : Native.SIIGBF_ICONONLY | Native.SIIGBF_BIGGERSIZEOK;
            if (factory.GetImage(new Native.SIZE { cx = size, cy = size }, flags, out IntPtr bitmap) != 0 || bitmap == IntPtr.Zero) return null;
            try
            {
                return Read(bitmap);
            }
            finally
            {
                Native.DeleteObject(bitmap);
            }
        }
        finally
        {
            Native.Release(item);
        }
    }

    private static bool ShouldAvoidThumbnail(string path)
    {
        if (Core.PathTools.IsShellPlace(path)) return false;
        try
        {
            FileAttributes attributes = File.GetAttributes(path);
            if (Core.CloudFiles.IsOnlineOnly(attributes)) return true;
            if ((attributes & FileAttributes.Directory) != 0)
            {
                // Avoid folder thumbnails on reparse points (cloud sync folders and junctions) as well as known cloud roots.
                if ((attributes & FileAttributes.ReparsePoint) != 0) return true;
                return Core.CloudFiles.IsUnfetchedFolder(attributes) || Services.CloudRoots.Contains(path);
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return true;
        }
    }

    /// <summary>The pixels of a bitmap handle, for shell images and the bitmaps of shell menu items.</summary>
    internal static ImagePixels? Read(IntPtr bitmap)
    {
        if (Native.GetObject(bitmap, Marshal.SizeOf<Native.BITMAP>(), out Native.BITMAP info) == 0) return null;
        int width = info.bmWidth, height = Math.Abs(info.bmHeight);
        if (width <= 0 || height <= 0 || width > 4096 || height > 4096) return null;
        var header = new Native.BITMAPINFOHEADER
        {
            biSize = Marshal.SizeOf<Native.BITMAPINFOHEADER>(),
            biWidth = width,
            biHeight = -height,
            biPlanes = 1,
            biBitCount = 32,
        };
        byte[] pixels = new byte[width * height * 4];
        IntPtr dc = Native.GetDC(IntPtr.Zero);
        try
        {
            if (Native.GetDIBits(dc, bitmap, 0, (uint)height, pixels, ref header, 0) == 0) return null;
        }
        finally
        {
            Native.ReleaseDC(IntPtr.Zero, dc);
        }
        Core.BgraPixels.Normalize(pixels);
        return new ImagePixels(width, height, pixels);
    }

    /// <summary>The type name Windows shows for a file name, such as "Text Document", without touching the disk.</summary>
    public static string TypeName(string nameOrExtension, bool folder)
    {
        var info = new Native.SHFILEINFO();
        uint attributes = folder ? 0x10u /* FILE_ATTRIBUTE_DIRECTORY */ : 0x80u /* FILE_ATTRIBUTE_NORMAL */;
        Native.SHGetFileInfo(nameOrExtension, attributes, ref info, (uint)Marshal.SizeOf<Native.SHFILEINFO>(), Native.SHGFI_TYPENAME | Native.SHGFI_USEFILEATTRIBUTES);
        return info.szTypeName ?? "";
    }

    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_SMALLICON = 0x000000001;

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public int fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private static ImagePixels? GetVirtualArchiveIcon(string archiveLocation, int size)
    {
        string inner = Core.ArchiveBrowser.TrySplit(archiveLocation, out _, out string rel) ? rel : "";
        string ext = Path.GetExtension(inner);
        bool isFolder = string.IsNullOrEmpty(ext);
        string probe = isFolder ? "folder" : "file" + ext;
        uint attributes = isFolder ? 0x10u : 0x80u;
        uint flags = SHGFI_ICON | Native.SHGFI_USEFILEATTRIBUTES | (size <= 20 ? SHGFI_SMALLICON : 0u);
        var info = new Native.SHFILEINFO();
        if (Native.SHGetFileInfo(probe, attributes, ref info, (uint)Marshal.SizeOf<Native.SHFILEINFO>(), flags) == IntPtr.Zero || info.hIcon == IntPtr.Zero)
            return null;
        try
        {
            if (!GetIconInfo(info.hIcon, out ICONINFO iconInfo)) return null;
            try
            {
                return iconInfo.hbmColor != IntPtr.Zero ? Read(iconInfo.hbmColor) : null;
            }
            finally
            {
                if (iconInfo.hbmColor != IntPtr.Zero) Native.DeleteObject(iconInfo.hbmColor);
                if (iconInfo.hbmMask != IntPtr.Zero) Native.DeleteObject(iconInfo.hbmMask);
            }
        }
        finally
        {
            DestroyIcon(info.hIcon);
        }
    }
}
