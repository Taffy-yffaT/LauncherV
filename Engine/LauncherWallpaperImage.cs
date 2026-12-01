using System.IO;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace LauncherVI.Engine;

/// <summary>
/// Decodes a wallpaper for the launcher backdrop and, when the user asks for a
/// blur, applies it here instead of at draw time. WinUI has no built-in image
/// blur and Win2D is not referenced, so the pixels are box-blurred (three passes
/// approximate a Gaussian) and re-encoded as a PNG in memory.
/// </summary>
internal static class LauncherWallpaperImage
{
    /// <summary>Longest edge kept after downscaling. A blurred backdrop cannot show more detail.</summary>
    private const int MaxEdge = 1280;

    /// <summary>Blur radii are expressed against this width, matching the source launcher's CSS pixels.</summary>
    private const double BlurReference = 1600;

    /// <summary>
    /// Load <paramref name="file"/> as a backdrop image. A zero blur decodes the file
    /// directly so an unblurred wallpaper keeps every pixel.
    /// </summary>
    internal static async Task<BitmapImage?> LoadAsync(string file, int blur)
    {
        if (blur <= 0)
            return await LoadPlainAsync(file);

        try
        {
            var storageFile = await StorageFile.GetFileFromPathAsync(file);
            using IRandomAccessStream input = await storageFile.OpenAsync(FileAccessMode.Read);
            var decoder = await BitmapDecoder.CreateAsync(input);

            uint sourceWidth = decoder.PixelWidth, sourceHeight = decoder.PixelHeight;
            if (sourceWidth == 0 || sourceHeight == 0)
                return await LoadPlainAsync(file);

            double scale = Math.Min(1d, MaxEdge / (double)Math.Max(sourceWidth, sourceHeight));
            uint width = (uint)Math.Max(1, Math.Round(sourceWidth * scale));
            uint height = (uint)Math.Max(1, Math.Round(sourceHeight * scale));
            var transform = new BitmapTransform
            {
                ScaledWidth = width,
                ScaledHeight = height,
                InterpolationMode = BitmapInterpolationMode.Linear,
            };
            var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            byte[] pixels = data.DetachPixelData();

            // The slider is in display pixels; translate to this smaller buffer.
            int radius = (int)Math.Round(blur * Math.Min(width, height) / BlurReference);
            radius = Math.Clamp(radius, 1, Math.Max(1, Math.Min((int)width, (int)height) / 2));
            int w = (int)width, h = (int)height;
            pixels = await Task.Run(() => Blur(pixels, w, h, radius));

            return await EncodeAsync(pixels, width, height);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or FileNotFoundException or InvalidOperationException
                                          or NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            LauncherLog.Write("wallpaper", $"模糊 {Path.GetFileName(file)} 失败：{error.Message}");
            return await LoadPlainAsync(file);
        }
    }

    private static async Task<BitmapImage?> LoadPlainAsync(string file)
    {
        try
        {
            var bitmap = new BitmapImage();
            using var stream = File.OpenRead(file);
            await bitmap.SetSourceAsync(stream.AsRandomAccessStream());
            return bitmap;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            LauncherLog.Write("wallpaper", $"读取 {Path.GetFileName(file)} 失败：{error.Message}");
            return null;
        }
    }

    /// <summary>Re-encode raw BGRA pixels so BitmapImage can display the blurred buffer.</summary>
    private static async Task<BitmapImage?> EncodeAsync(byte[] pixels, uint width, uint height)
    {
        var buffer = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, buffer);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, width, height, 96, 96, pixels);
        await encoder.FlushAsync();
        buffer.Seek(0);

        var bitmap = new BitmapImage();
        await bitmap.SetSourceAsync(buffer);
        buffer.Dispose();
        return bitmap;
    }

    private static byte[] Blur(byte[] source, int width, int height, int radius)
    {
        if (radius <= 0 || width < 2 || height < 2)
            return source;

        var current = (byte[])source.Clone();
        var scratch = new byte[source.Length];
        // Three box passes converge on a Gaussian closely enough for a backdrop.
        for (var pass = 0; pass < 3; pass++)
        {
            BoxHorizontal(current, scratch, width, height, radius);
            BoxVertical(scratch, current, width, height, radius);
        }
        return current;
    }

    private static void BoxHorizontal(byte[] source, byte[] target, int width, int height, int radius)
    {
        int span = radius * 2 + 1;
        for (var y = 0; y < height; y++)
        {
            int row = y * width * 4;
            int b = 0, g = 0, r = 0, a = 0;
            for (var i = -radius; i <= radius; i++)
            {
                int p = row + Math.Clamp(i, 0, width - 1) * 4;
                b += source[p]; g += source[p + 1]; r += source[p + 2]; a += source[p + 3];
            }
            for (var x = 0; x < width; x++)
            {
                int o = row + x * 4;
                target[o] = (byte)(b / span);
                target[o + 1] = (byte)(g / span);
                target[o + 2] = (byte)(r / span);
                target[o + 3] = (byte)(a / span);
                int leaving = row + Math.Clamp(x - radius, 0, width - 1) * 4;
                int entering = row + Math.Clamp(x + radius + 1, 0, width - 1) * 4;
                b += source[entering] - source[leaving];
                g += source[entering + 1] - source[leaving + 1];
                r += source[entering + 2] - source[leaving + 2];
                a += source[entering + 3] - source[leaving + 3];
            }
        }
    }

    private static void BoxVertical(byte[] source, byte[] target, int width, int height, int radius)
    {
        int span = radius * 2 + 1;
        int stride = width * 4;
        for (var x = 0; x < width; x++)
        {
            int column = x * 4;
            int b = 0, g = 0, r = 0, a = 0;
            for (var i = -radius; i <= radius; i++)
            {
                int p = column + Math.Clamp(i, 0, height - 1) * stride;
                b += source[p]; g += source[p + 1]; r += source[p + 2]; a += source[p + 3];
            }
            for (var y = 0; y < height; y++)
            {
                int o = column + y * stride;
                target[o] = (byte)(b / span);
                target[o + 1] = (byte)(g / span);
                target[o + 2] = (byte)(r / span);
                target[o + 3] = (byte)(a / span);
                int leaving = column + Math.Clamp(y - radius, 0, height - 1) * stride;
                int entering = column + Math.Clamp(y + radius + 1, 0, height - 1) * stride;
                b += source[entering] - source[leaving];
                g += source[entering + 1] - source[leaving + 1];
                r += source[entering + 2] - source[leaving + 2];
                a += source[entering + 3] - source[leaving + 3];
            }
        }
    }
}
