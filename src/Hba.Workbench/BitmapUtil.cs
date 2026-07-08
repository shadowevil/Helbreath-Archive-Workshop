using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace Hba.Workbench;

public static class BitmapUtil
{
    // The image formats we can extract an image / spritesheet entry to. Both preserve the
    // straight-alpha transparency the .hba payload carries; PNG is lossless, WebP is smaller.
    public static readonly string[] ImageFormats = { "png", "webp" };

    // Encodes raw straight-alpha RGBA8 pixels to a transparency-preserving image file. Returns
    // the encoded bytes; unknown format names fall back to PNG.
    public static byte[] EncodeRgba(byte[] rgba, int width, int height, string format)
    {
        if (width <= 0 || height <= 0 || rgba.Length < width * height * 4)
        {
            throw new System.ArgumentException("rgba buffer does not match the given dimensions");
        }

        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var image = SKImage.FromPixelCopy(info, rgba, width * 4);
        var skFormat = format.ToLowerInvariant() == "webp" ? SKEncodedImageFormat.Webp : SKEncodedImageFormat.Png;
        using var data = image.Encode(skFormat, 100);
        return data.ToArray();
    }

    // Normalizes a requested extract format to one we support (default png).
    public static string NormalizeImageFormat(string? format)
    {
        format = (format ?? "png").ToLowerInvariant();
        return System.Array.IndexOf(ImageFormats, format) >= 0 ? format : "png";
    }

    // Builds an Avalonia bitmap from raw straight-alpha RGBA8 pixels (the .hba image/sheet
    // payload). Avalonia wants BGRA, so the channels are swizzled straight into the locked
    // framebuffer in a single pass (no intermediate full-image copy).
    public static WriteableBitmap FromRgba(byte[] rgba, int width, int height)
    {
        if (width <= 0 || height <= 0 || rgba.Length < width * height * 4)
        {
            throw new System.ArgumentException("rgba buffer does not match the given dimensions");
        }

        var bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96),
            PixelFormat.Bgra8888, AlphaFormat.Unpremul);

        using var fb = bitmap.Lock();
        int srcStride = width * 4;
        unsafe
        {
            byte* dst = (byte*)fb.Address;
            for (int y = 0; y < height; y++)
            {
                int srcRow = y * srcStride;
                int dstRow = y * fb.RowBytes;
                for (int x = 0; x < width; x++)
                {
                    int s = srcRow + x * 4;
                    int d = dstRow + x * 4;
                    dst[d + 0] = rgba[s + 2]; // B
                    dst[d + 1] = rgba[s + 1]; // G
                    dst[d + 2] = rgba[s + 0]; // R
                    dst[d + 3] = rgba[s + 3]; // A
                }
            }
        }
        return bitmap;
    }

    // Decodes an encoded image file (png / webp / ...) to straight-alpha RGBA8 pixels plus its
    // pixel dimensions - the inverse of EncodeRgba, used when replacing an image/sheet entry.
    public static (byte[] rgba, int width, int height) DecodeRgba(byte[] imageBytes)
    {
        using var data = SKData.CreateCopy(imageBytes);
        using var codec = SKCodec.Create(data)
            ?? throw new System.IO.InvalidDataException("could not decode the image");
        int w = codec.Info.Width, h = codec.Info.Height;
        var info = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        var rgba = new byte[info.BytesSize];
        var handle = GCHandle.Alloc(rgba, GCHandleType.Pinned);
        try
        {
            var result = codec.GetPixels(info, handle.AddrOfPinnedObject());
            if (result != SKCodecResult.Success && result != SKCodecResult.IncompleteInput)
            {
                throw new System.IO.InvalidDataException($"decode failed: {result}");
            }
        }
        finally
        {
            handle.Free();
        }
        return (rgba, w, h);
    }
}
