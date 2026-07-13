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

    // Guards that a straight-alpha RGBA8 buffer is large enough for the given dimensions.
    private static void ValidateRgba(byte[] rgba, int width, int height)
    {
        if (width <= 0 || height <= 0 || rgba.Length < width * height * 4)
        {
            throw new System.ArgumentException("rgba buffer does not match the given dimensions");
        }
    }

    // Encodes raw straight-alpha RGBA8 pixels to a transparency-preserving image file. Returns
    // the encoded bytes; unknown format names fall back to PNG.
    public static byte[] EncodeRgba(byte[] rgba, int width, int height, string format)
    {
        ValidateRgba(rgba, width, height);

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

    // Builds an IMMUTABLE Avalonia bitmap from raw straight-alpha RGBA8 pixels (the .hba image/sheet
    // payload). Avalonia wants BGRA, so the channels are swizzled into a buffer the Bitmap ctor copies.
    // Immutable is deliberate: a WriteableBitmap is treated as dynamic, so the renderer re-uploads its
    // GPU texture every frame (crippling for a large sheet - ~6 fps on 8K), whereas an immutable Bitmap
    // uploads once and stays cached. Use this for every write-once display image. The one extra swizzle
    // buffer is a build-time cost, not per frame.
    public static Bitmap FromRgbaImmutable(byte[] rgba, int width, int height)
    {
        ValidateRgba(rgba, width, height);

        var bgra = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            int p = i * 4;
            bgra[p + 0] = rgba[p + 2]; // B
            bgra[p + 1] = rgba[p + 1]; // G
            bgra[p + 2] = rgba[p + 0]; // R
            bgra[p + 3] = rgba[p + 3]; // A
        }
        var handle = GCHandle.Alloc(bgra, GCHandleType.Pinned);
        try
        {
            return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Unpremul, handle.AddrOfPinnedObject(),
                new PixelSize(width, height), new Vector(96, 96), width * 4);
        }
        finally
        {
            handle.Free();
        }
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
