using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using NaxExplorer.Core;
using NaxExplorer.Shell;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace NaxExplorer.Services;

/// <summary>
/// A decoded picture. <see cref="Width"/> and <see cref="Height"/> are the decoded pixels, which can be fewer than the
/// file holds; <see cref="OriginalWidth"/> and <see cref="OriginalHeight"/> are the picture's own size. Both are as shown,
/// after the camera's orientation tag and any turn in the viewer.
/// </summary>
internal sealed record LoadedImage(ImageSource Source, int Width, int Height, int OriginalWidth, int OriginalHeight, bool Animated, long FileBytes = 0);

/// <summary>Read-only file and EXIF photo details displayed in the viewer's info panel.</summary>
internal sealed record ImageMetadata(
    string FileName,
    string FolderPath,
    long FileBytes,
    int Width,
    int Height,
    DateTimeOffset? DateTaken,
    DateTimeOffset Modified,
    DateTimeOffset Created,
    string? Camera,
    string? Exposure,
    string? ColorInfo);

/// <summary>
/// Decodes pictures with the Windows imaging codecs: JPEG, PNG, GIF, BMP, TIFF, ICO and WebP always, and HEIC, AVIF,
/// JPEG XL and camera RAW files when their free codecs from the Microsoft Store are installed. Photos are turned the
/// way the camera recorded, and colours are converted to sRGB. The file is opened for reading only.
/// </summary>
internal static class ImageLoader
{
    private const long MaxAnimatedGifBytes = 64L * 1024 * 1024;
    private const int ClipboardDecodeLimit = 8192;

    /// <summary>
    /// Loads a picture no larger than <paramref name="maxSide"/> pixels on its longer side (0 for full size, capped at
    /// 16384 pixels). GIF files keep their animation when untransformed. Call on the UI thread.
    /// </summary>
    public static async Task<LoadedImage> LoadAsync(string path, int maxSide, CancellationToken token, PictureTransform transform = default)
    {
        // Opening a network or cold local file can block even when later reads are
        // asynchronous. A selection must never wait for that open on the UI thread.
        await using FileStream file = await Task.Run(() => TextSniffer.OpenShared(path, 1 << 16), token);
        long fileBytes = file.Length;
        token.ThrowIfCancellationRequested();
        if (string.Equals(Path.GetExtension(path), ".gif", StringComparison.OrdinalIgnoreCase) && maxSide == 0 && transform.IsIdentity && fileBytes <= MaxAnimatedGifBytes)
        {
            // An animation reads its frames while it plays, so it gets a copy in memory that lives as long as the image.
            var memory = new InMemoryRandomAccessStream();
            try
            {
                await RandomAccessStream.CopyAsync(file.AsInputStream(), memory).AsTask(token);
                memory.Seek(0);
                var gif = new BitmapImage();
                await gif.SetSourceAsync(memory).AsTask(token);
                token.ThrowIfCancellationRequested();
                return new LoadedImage(gif, gif.PixelWidth, gif.PixelHeight, gif.PixelWidth, gif.PixelHeight, Animated: true, FileBytes: fileBytes);
            }
            catch
            {
                memory.Dispose();
                throw;
            }
        }
        using IRandomAccessStream stream = file.AsRandomAccessStream();
        BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
        token.ThrowIfCancellationRequested();
        int width = (int)decoder.OrientedPixelWidth, height = (int)decoder.OrientedPixelHeight;
        (int originalWidth, int originalHeight) = transform.SwapsDimensions ? (height, width) : (width, height);
        int limit = maxSide > 0 ? maxSide : 16384;
        // Turning or flipping in the viewer only changes how the picture is shown; the file is never changed.
        BitmapTransform bitmapTransform = BuildTransform(decoder, transform, limit);
        using SoftwareBitmap bitmap = await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, bitmapTransform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        token.ThrowIfCancellationRequested();
        // Own the copied pixels directly, so retiring a picture cannot leave a
        // SoftwareBitmapSource operation with a closed native image source.
        var source = new WriteableBitmap(bitmap.PixelWidth, bitmap.PixelHeight);
        bitmap.CopyToBuffer(source.PixelBuffer);
        source.Invalidate();
        return new LoadedImage(source, bitmap.PixelWidth, bitmap.PixelHeight, originalWidth, originalHeight, Animated: false, FileBytes: fileBytes);
    }

    /// <summary>
    /// Reads file attributes and EXIF/photo metadata without modifying the file or hydrating online-only cloud files.
    /// </summary>
    public static Task<ImageMetadata> LoadMetadataAsync(string path, CancellationToken token) => Task.Run(async () =>
    {
        var info = new FileInfo(path);
        long fileBytes = info.Exists ? info.Length : 0;
        DateTimeOffset modified = info.Exists ? info.LastWriteTime : DateTimeOffset.MinValue;
        DateTimeOffset created = info.Exists ? info.CreationTime : DateTimeOffset.MinValue;
        int width = 0, height = 0;
        DateTimeOffset? dateTaken = null;
        string? camera = null;
        string? exposure = null;
        string? colorInfo = null;

        await using FileStream file = TextSniffer.OpenShared(path, 1 << 16);
        token.ThrowIfCancellationRequested();
        using IRandomAccessStream stream = file.AsRandomAccessStream();
        BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
        token.ThrowIfCancellationRequested();
        width = (int)decoder.OrientedPixelWidth;
        height = (int)decoder.OrientedPixelHeight;
        colorInfo = $"{decoder.BitmapPixelFormat}, {decoder.BitmapAlphaMode}";

        try
        {
            string[] keys =
            [
                "System.Photo.DateTaken",
                "System.Photo.CameraManufacturer",
                "System.Photo.CameraModel",
                "System.Photo.FNumber",
                "System.Photo.ExposureTime",
                "System.Photo.ISOSpeed",
                "System.Photo.FocalLength",
            ];
            var props = await decoder.BitmapProperties.GetPropertiesAsync(keys).AsTask(token);
            if (props.TryGetValue("System.Photo.DateTaken", out BitmapTypedValue? dt) && dt.Value is DateTimeOffset dto)
            {
                dateTaken = dto;
            }
            string? maker = props.TryGetValue("System.Photo.CameraManufacturer", out BitmapTypedValue? mk) ? mk.Value?.ToString()?.Trim() : null;
            string? model = props.TryGetValue("System.Photo.CameraModel", out BitmapTypedValue? md) ? md.Value?.ToString()?.Trim() : null;
            camera = FormatCamera(maker, model);

            var parts = new List<string>(4);
            if (props.TryGetValue("System.Photo.FNumber", out BitmapTypedValue? fn) && TryToDouble(fn.Value, out double fNumber) && fNumber > 0)
            {
                parts.Add($"f/{fNumber.ToString("0.#", CultureInfo.CurrentCulture)}");
            }
            if (props.TryGetValue("System.Photo.ExposureTime", out BitmapTypedValue? et) && TryToDouble(et.Value, out double exp) && exp > 0)
            {
                parts.Add(FormatExposureTime(exp));
            }
            if (props.TryGetValue("System.Photo.ISOSpeed", out BitmapTypedValue? iso) && TryToDouble(iso.Value, out double isoVal) && isoVal > 0)
            {
                parts.Add($"ISO {Math.Round(isoVal)}");
            }
            if (props.TryGetValue("System.Photo.FocalLength", out BitmapTypedValue? fl) && TryToDouble(fl.Value, out double focal) && focal > 0)
            {
                parts.Add($"{focal.ToString("0.#", CultureInfo.CurrentCulture)} mm");
            }
            if (parts.Count > 0) exposure = string.Join("   ·   ", parts);
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or NotSupportedException)
        {
            // Formats without EXIF/property support (for example BMP, ICO, or some WebP/AVIF files) still show basic dimensions.
        }

        return new ImageMetadata(
            Path.GetFileName(path),
            Path.GetDirectoryName(path) ?? "",
            fileBytes,
            width,
            height,
            dateTaken,
            modified,
            created,
            camera,
            exposure,
            colorInfo);
    }, token);

    /// <summary>
    /// Decodes <paramref name="sourcePath"/> read-only, applies <paramref name="transform"/>, and encodes it atomically
    /// to <paramref name="destinationPath"/> using a temporary file in the destination folder.
    /// </summary>
    public static Task SaveTransformedAsync(string sourcePath, string destinationPath, PictureTransform transform, CancellationToken token) => Task.Run(async () =>
    {
        string? directory = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        string tempPath = Path.Combine(directory ?? Path.GetTempPath(), $".{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            SoftwareBitmap bitmap;
            await using (FileStream source = TextSniffer.OpenShared(sourcePath, 1 << 16))
            {
                token.ThrowIfCancellationRequested();
                using IRandomAccessStream sourceStream = source.AsRandomAccessStream();
                BitmapDecoder decoder = await BitmapDecoder.CreateAsync(sourceStream);
                token.ThrowIfCancellationRequested();
                BitmapTransform bitmapTransform = BuildTransform(decoder, transform, limit: 16384);
                bitmap = await decoder.GetSoftwareBitmapAsync(
                    BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, bitmapTransform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
            }
            using (bitmap)
            {
                token.ThrowIfCancellationRequested();
                Guid encoderId = EncoderIdForExtension(Path.GetExtension(destinationPath));
                await using var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.Asynchronous);
                using IRandomAccessStream outputStream = output.AsRandomAccessStream();
                BitmapEncoder encoder = await BitmapEncoder.CreateAsync(encoderId, outputStream);
                encoder.SetSoftwareBitmap(bitmap);
                await encoder.FlushAsync().AsTask(token);
                await output.FlushAsync(token);
            }
            token.ThrowIfCancellationRequested();
            File.Move(tempPath, destinationPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }, token);

    /// <summary>
    /// Decodes the picture (with any active viewer turn or flip) into both a standard CF_DIB bitmap and a PNG byte
    /// array so pasting works across classic Win32 apps and modern transparency-aware apps.
    /// </summary>
    public static Task<(byte[] Dib, byte[] Png)> RenderForClipboardAsync(string sourcePath, PictureTransform transform, CancellationToken token) => Task.Run(async () =>
    {
        await using FileStream source = TextSniffer.OpenShared(sourcePath, 1 << 16);
        token.ThrowIfCancellationRequested();
        using IRandomAccessStream sourceStream = source.AsRandomAccessStream();
        BitmapDecoder decoder = await BitmapDecoder.CreateAsync(sourceStream);
        token.ThrowIfCancellationRequested();
        BitmapTransform bitmapTransform = BuildTransform(decoder, transform, ClipboardDecodeLimit);
        using SoftwareBitmap bitmap = await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, bitmapTransform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        token.ThrowIfCancellationRequested();

        int width = bitmap.PixelWidth;
        int height = bitmap.PixelHeight;
        int stride = checked(width * 4);
        byte[] pixels = new byte[checked(stride * height)];
        bitmap.CopyToBuffer(pixels.AsBuffer());

        // Build a 32-bit BI_RGB bottom-up DIB (40-byte BITMAPINFOHEADER + rows).
        byte[] dib = new byte[checked(40 + pixels.Length)];
        BitConverter.TryWriteBytes(dib.AsSpan(0, 4), 40); // biSize
        BitConverter.TryWriteBytes(dib.AsSpan(4, 4), width); // biWidth
        BitConverter.TryWriteBytes(dib.AsSpan(8, 4), height); // biHeight (positive = bottom-up)
        BitConverter.TryWriteBytes(dib.AsSpan(12, 2), (short)1); // biPlanes
        BitConverter.TryWriteBytes(dib.AsSpan(14, 2), (short)32); // biBitCount
        BitConverter.TryWriteBytes(dib.AsSpan(16, 4), 0); // biCompression = BI_RGB
        BitConverter.TryWriteBytes(dib.AsSpan(20, 4), pixels.Length); // biSizeImage
        for (int y = 0; y < height; y++)
        {
            System.Buffer.BlockCopy(pixels, (height - 1 - y) * stride, dib, 40 + y * stride, stride);
        }

        // Also encode PNG for modern apps that preserve alpha and crisp metadata.
        using var pngStream = new InMemoryRandomAccessStream();
        BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, pngStream);
        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync().AsTask(token);
        byte[] png = new byte[checked((int)pngStream.Size)];
        pngStream.Seek(0);
        await pngStream.ReadAsync(png.AsBuffer(), (uint)png.Length, InputStreamOptions.None).AsTask(token);

        return (dib, png);
    }, token);

    /// <summary>Places both CF_DIB and PNG representations of an image on the Windows clipboard.</summary>
    public static bool TrySetClipboardImage(IntPtr owner, byte[] dib, byte[] png)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (Native.OpenClipboard(owner))
            {
                try
                {
                    if (!Native.EmptyClipboard()) return false;
                    bool dibOk = PutClipboardFormat(Native.CF_DIB, dib);
                    uint pngFormat = Native.RegisterClipboardFormat("PNG");
                    bool pngOk = pngFormat != 0 && PutClipboardFormat(pngFormat, png);
                    return dibOk || pngOk;
                }
                finally
                {
                    Native.CloseClipboard();
                }
            }
            Thread.Sleep(25);
        }
        return false;
    }

    private static bool PutClipboardFormat(uint format, byte[] data)
    {
        IntPtr global = Native.GlobalAlloc(Native.GMEM_MOVEABLE, (UIntPtr)data.Length);
        if (global == IntPtr.Zero) return false;
        IntPtr ptr = Native.GlobalLock(global);
        if (ptr == IntPtr.Zero)
        {
            Native.GlobalFree(global);
            return false;
        }
        try
        {
            Marshal.Copy(data, 0, ptr, data.Length);
        }
        finally
        {
            Native.GlobalUnlock(global);
        }
        if (Native.SetClipboardData(format, global) == IntPtr.Zero)
        {
            Native.GlobalFree(global);
            return false;
        }
        // Ownership transferred to the clipboard on success.
        return true;
    }

    private static BitmapTransform BuildTransform(BitmapDecoder decoder, PictureTransform transform, int limit)
    {
        int width = (int)decoder.OrientedPixelWidth, height = (int)decoder.OrientedPixelHeight;
        var result = new BitmapTransform
        {
            InterpolationMode = BitmapInterpolationMode.Fant,
            Flip = transform.FlipHorizontal ? BitmapFlip.Horizontal : BitmapFlip.None,
            Rotation = transform.QuarterTurns switch
            {
                1 => BitmapRotation.Clockwise90Degrees,
                2 => BitmapRotation.Clockwise180Degrees,
                3 => BitmapRotation.Clockwise270Degrees,
                _ => BitmapRotation.None,
            },
        };
        if (width > limit || height > limit)
        {
            double scale = (double)limit / Math.Max(width, height);
            result.ScaledWidth = (uint)Math.Max(1, Math.Round(decoder.PixelWidth * scale));
            result.ScaledHeight = (uint)Math.Max(1, Math.Round(decoder.PixelHeight * scale));
        }
        return result;
    }

    private static Guid EncoderIdForExtension(string extension) => extension.ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => BitmapEncoder.JpegEncoderId,
        ".bmp" => BitmapEncoder.BmpEncoderId,
        ".tif" or ".tiff" => BitmapEncoder.TiffEncoderId,
        ".gif" => BitmapEncoder.GifEncoderId,
        _ => BitmapEncoder.PngEncoderId,
    };

    private static string? FormatCamera(string? maker, string? model)
    {
        if (string.IsNullOrWhiteSpace(maker)) return string.IsNullOrWhiteSpace(model) ? null : model;
        if (string.IsNullOrWhiteSpace(model)) return maker;
        return model.StartsWith(maker, StringComparison.OrdinalIgnoreCase) ? model : $"{maker} {model}";
    }

    private static string FormatExposureTime(double seconds)
    {
        if (seconds >= 1) return $"{seconds.ToString("0.#", CultureInfo.CurrentCulture)} s";
        int denom = Math.Max(1, (int)Math.Round(1.0 / seconds));
        return $"1/{denom} s";
    }

    private static bool TryToDouble(object? value, out double number)
    {
        switch (value)
        {
            case double d: number = d; return double.IsFinite(d);
            case float f: number = f; return float.IsFinite(f);
            case ushort us: number = us; return true;
            case uint ui: number = ui; return true;
            case int i: number = i; return true;
            case long l: number = l; return true;
            case ulong ul: number = ul; return true;
            default: number = 0; return false;
        }
    }

    /// <summary>A message for a picture that could not be decoded, naming the Store codec when one is known to help.</summary>
    public static string ErrorText(string path, Exception error)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        return extension switch
        {
            ".heic" or ".heif" => Loc.T("CodecHeif"),
            ".avif" => Loc.T("CodecAv1"),
            ".jxl" => Loc.T("CodecJxl"),
            ".dng" or ".cr2" or ".cr3" or ".nef" or ".arw" or ".orf" or ".rw2" or ".raf" or ".srw" or ".pef" => Loc.T("CodecRaw"),
            _ => Loc.F("PictureFailed", error.Message),
        };
    }
}
