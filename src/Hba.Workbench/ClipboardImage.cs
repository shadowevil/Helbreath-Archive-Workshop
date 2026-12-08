using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Hba.Workbench;

// What the clipboard holds, for verification (get_clipboard). Formats are the clipboard's format names
// in enumeration order: the standard ones by their CF_* name (CF_UNICODETEXT, CF_DIB, CF_DIBV5, ...),
// registered ones by their registered name ("PNG"), anything else as "#<id>". Text is the unicode
// text if present. Image* come from the bitmap if present (the PNG format first, else CF_DIBV5, else
// CF_DIB); ImageRgbaSha256 is the lowercase hex SHA-256 of the decoded straight-alpha RGBA bytes
// (row-major, top row first, no padding), comparable with an extracted frame's pixels. FromWorkbench
// is true while the clipboard is still what the Workbench itself last put there (its sequence number
// is unchanged since that write), so a caller can withhold text another app copied (a password, a
// token). TextSha256 (lowercase hex SHA-256 of the text's UTF-8 bytes) and TextLength (UTF-16 chars)
// are set only when FromWorkbench is true (a hash and length of foreign text can leak a short
// secret); they and Text are null when there is no text.
public sealed record ClipboardContent(string[] Formats, string? Text, int? ImageWidth, int? ImageHeight, string? ImageRgbaSha256,
    bool FromWorkbench, string? TextSha256, int? TextLength);

// Which entries copy as text, free of any window state: the cheap menu check (no payload read) and
// the copy-time decode that refuses binary.
internal static class ClipboardText
{
    // Extensions that are text by convention; the menu offers Copy for these without reading bytes.
    private static readonly string[] TextExtensions =
    {
        ".json", ".txt", ".xml", ".csv", ".tsv", ".ini", ".cfg", ".conf", ".md", ".lua", ".yaml", ".yml",
        ".log", ".html", ".htm", ".css", ".js", ".ts", ".glsl", ".hlsl", ".shader", ".toml", ".svg",
    };

    // Extensions that are never text (fonts, audio, encoded images, archives).
    private static readonly string[] BinaryExtensions =
    {
        ".ttf", ".otf", ".wav", ".ogg", ".mp3", ".flac", ".opus", ".png", ".webp", ".bmp", ".jpg", ".jpeg",
        ".gif", ".zip", ".hba", ".bin", ".dat", ".exe", ".dll",
    };

    // Above this size an entry with no known text extension is not offered Copy.
    public const ulong UnknownExtensionLimit = 1 << 20;

    // The context-menu check, from the path and size alone (never the payload): a known text extension
    // is offered; a known binary one is not; anything else is offered up to UnknownExtensionLimit, and
    // the copy itself refuses bytes that are not text.
    public static bool MayBeText(string path, ulong rawSize)
    {
        string ext = System.IO.Path.GetExtension(path);
        if (Array.Exists(TextExtensions, x => x.Equals(ext, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        if (Array.Exists(BinaryExtensions, x => x.Equals(ext, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }
        return rawSize <= UnknownExtensionLimit;
    }

    // The text a payload copies as: strict UTF-8 with a leading BOM dropped. Null, with the reason,
    // for a font, for audio by content, and for bytes that are not valid UTF-8.
    public static string? Decode(byte[] raw, string path, out string why)
    {
        why = "";
        if (ArchiveTree.IsFontPath(path))
        {
            why = $"{path} is a font, not text.";
            return null;
        }
        if (AudioProbe.Detect(raw, path) is not null)
        {
            why = $"{path} is audio, not text.";
            return null;
        }
        try
        {
            string text = new System.Text.UTF8Encoding(false, true).GetString(raw);
            return text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
        }
        catch (Exception)
        {
            why = $"{path} holds binary data, not text.";
            return null;
        }
    }
}

// The Windows bitmap clipboard. Avalonia 11.2.1 has no bitmap clipboard API, so a copied image goes
// through Win32 directly: a registered "PNG" format (browsers, Discord, Office, Photoshop) plus
// CF_DIBV5 and CF_DIB (Paint and the classic editors). The DIB encode / decode is pure and tested;
// the Win32 layer on top only moves bytes. Every Win32 call here runs on the UI thread, and the
// clipboard is never held open across an await.
internal static class ClipboardImage
{
    // --- pure DIB encode / decode -----------------------------------------------------

    private const int BI_RGB = 0;
    private const int BI_BITFIELDS = 3;
    private const int BI_ALPHABITFIELDS = 6;
    private const int LCS_sRGB = 0x73524742;
    private const int LCS_GM_IMAGES = 4;

    // Straight RGBA -> 32bpp BGRA rows, bottom-up (the row order every paste target accepts).
    private static void WriteBottomUpBgra(byte[] dst, int offset, byte[] rgba, int w, int h)
    {
        int stride = w * 4;
        for (int y = 0; y < h; y++)
        {
            int src = y * stride;
            int row = offset + (h - 1 - y) * stride;
            for (int x = 0; x < w; x++)
            {
                int s = src + x * 4, d = row + x * 4;
                dst[d + 0] = rgba[s + 2]; // B
                dst[d + 1] = rgba[s + 1]; // G
                dst[d + 2] = rgba[s + 0]; // R
                dst[d + 3] = rgba[s + 3]; // A (straight)
            }
        }
    }

    private static void ValidateRgba(byte[] rgba, int w, int h)
    {
        if (w <= 0 || h <= 0 || rgba.Length < (long)w * h * 4)
        {
            throw new ArgumentException("rgba buffer does not match the given dimensions");
        }
    }

    // CF_DIB: BITMAPINFOHEADER (40 bytes), BI_RGB, 32bpp, bottom-up, straight alpha in the 4th byte.
    public static byte[] EncodeDib(byte[] rgba, int w, int h)
    {
        ValidateRgba(rgba, w, h);
        const int header = 40;
        int image = w * h * 4;
        var dib = new byte[header + image];
        BitConverter.TryWriteBytes(dib.AsSpan(0), header);
        BitConverter.TryWriteBytes(dib.AsSpan(4), w);
        BitConverter.TryWriteBytes(dib.AsSpan(8), h); // positive: bottom-up
        BitConverter.TryWriteBytes(dib.AsSpan(12), (short)1);
        BitConverter.TryWriteBytes(dib.AsSpan(14), (short)32);
        BitConverter.TryWriteBytes(dib.AsSpan(16), BI_RGB);
        BitConverter.TryWriteBytes(dib.AsSpan(20), image);
        BitConverter.TryWriteBytes(dib.AsSpan(24), 2835); // 72 dpi
        BitConverter.TryWriteBytes(dib.AsSpan(28), 2835);
        WriteBottomUpBgra(dib, header, rgba, w, h);
        return dib;
    }

    // CF_DIBV5: BITMAPV5HEADER (124 bytes), BI_BITFIELDS with the BGRA masks, sRGB, bottom-up,
    // straight alpha. The masks live in the V5 header, so the pixels follow it directly.
    public static byte[] EncodeDibV5(byte[] rgba, int w, int h)
    {
        ValidateRgba(rgba, w, h);
        const int header = 124;
        int image = w * h * 4;
        var dib = new byte[header + image];
        BitConverter.TryWriteBytes(dib.AsSpan(0), header);
        BitConverter.TryWriteBytes(dib.AsSpan(4), w);
        BitConverter.TryWriteBytes(dib.AsSpan(8), h); // positive: bottom-up
        BitConverter.TryWriteBytes(dib.AsSpan(12), (short)1);
        BitConverter.TryWriteBytes(dib.AsSpan(14), (short)32);
        BitConverter.TryWriteBytes(dib.AsSpan(16), BI_BITFIELDS);
        BitConverter.TryWriteBytes(dib.AsSpan(20), image);
        BitConverter.TryWriteBytes(dib.AsSpan(24), 2835);
        BitConverter.TryWriteBytes(dib.AsSpan(28), 2835);
        BitConverter.TryWriteBytes(dib.AsSpan(40), 0x00FF0000u); // red mask
        BitConverter.TryWriteBytes(dib.AsSpan(44), 0x0000FF00u); // green mask
        BitConverter.TryWriteBytes(dib.AsSpan(48), 0x000000FFu); // blue mask
        BitConverter.TryWriteBytes(dib.AsSpan(52), 0xFF000000u); // alpha mask
        BitConverter.TryWriteBytes(dib.AsSpan(56), LCS_sRGB);
        BitConverter.TryWriteBytes(dib.AsSpan(108), LCS_GM_IMAGES);
        WriteBottomUpBgra(dib, header, rgba, w, h);
        return dib;
    }

    // One channel through a bit mask, scaled to 8 bits (a 0 mask reads as 0).
    private static byte Channel(uint px, uint mask)
    {
        if (mask == 0)
        {
            return 0;
        }
        int shift = System.Numerics.BitOperations.TrailingZeroCount(mask);
        uint v = (px & mask) >> shift;
        uint max = mask >> shift;
        return max == 255 ? (byte)v : (byte)((v * 255 + max / 2) / max);
    }

    // A packed DIB (CF_DIB / CF_DIBV5 payload, as written by us or any other app) -> straight RGBA,
    // top row first. Handles 40/108/124-byte headers, BI_RGB and BI_BITFIELDS (masks after a 40-byte
    // header or inside a V4/V5 one), bottom-up and top-down rows, 24bpp padded rows and 32bpp. A 32bpp
    // BI_RGB image whose alpha bytes are all zero is the classic "no alpha" DIB and reads as opaque.
    // Returns null for a layout it does not read (palettes, RLE, 16bpp).
    public static (byte[] Rgba, int W, int H)? DecodeDib(byte[] dib)
    {
        // The header comes from another process: a size that overflows or runs past the buffer is
        // "not readable", never an exception out of a clipboard read.
        try
        {
            return DecodeDibUnchecked(dib);
        }
        catch (System.Exception ex) when (ex is ArgumentException or OverflowException or IndexOutOfRangeException or OutOfMemoryException)
        {
            return null;
        }
    }

    private static (byte[] Rgba, int W, int H)? DecodeDibUnchecked(byte[] dib)
    {
        if (dib.Length < 40)
        {
            return null;
        }
        int headerSize = BitConverter.ToInt32(dib, 0);
        if (headerSize < 40 || headerSize > dib.Length)
        {
            return null;
        }
        int w = BitConverter.ToInt32(dib, 4);
        int rawH = BitConverter.ToInt32(dib, 8);
        int bpp = BitConverter.ToInt16(dib, 14);
        int compression = BitConverter.ToInt32(dib, 16);
        int colorsUsed = BitConverter.ToInt32(dib, 32);
        bool topDown = rawH < 0;
        int h = Math.Abs(rawH);
        if (w <= 0 || h <= 0 || (bpp != 32 && bpp != 24))
        {
            return null;
        }
        uint rMask = 0x00FF0000, gMask = 0x0000FF00, bMask = 0x000000FF, aMask = bpp == 32 ? 0xFF000000 : 0;
        int pixels = headerSize;
        if (compression is BI_BITFIELDS or BI_ALPHABITFIELDS)
        {
            if (bpp != 32)
            {
                return null;
            }
            if (headerSize >= 56 || (headerSize >= 52 && compression == BI_BITFIELDS))
            {
                rMask = BitConverter.ToUInt32(dib, 40);
                gMask = BitConverter.ToUInt32(dib, 44);
                bMask = BitConverter.ToUInt32(dib, 48);
                aMask = headerSize >= 56 ? BitConverter.ToUInt32(dib, 52) : 0;
            }
            else
            {
                // A 40-byte header: the masks follow it (3 for BI_BITFIELDS, 4 for BI_ALPHABITFIELDS).
                int masks = compression == BI_ALPHABITFIELDS ? 4 : 3;
                if (dib.Length < headerSize + masks * 4)
                {
                    return null;
                }
                rMask = BitConverter.ToUInt32(dib, headerSize);
                gMask = BitConverter.ToUInt32(dib, headerSize + 4);
                bMask = BitConverter.ToUInt32(dib, headerSize + 8);
                aMask = masks == 4 ? BitConverter.ToUInt32(dib, headerSize + 12) : 0;
                pixels += masks * 4;
            }
        }
        else if (compression != BI_RGB)
        {
            return null;
        }
        // A colour table is allowed (and ignored) above 8bpp.
        long pixelsAt = pixels + (long)Math.Clamp(colorsUsed, 0, 256) * 4;
        long strideL = ((long)w * bpp + 31) / 32 * 4;
        if (colorsUsed < 0 || colorsUsed > 256 || pixelsAt + strideL * h > dib.Length || (long)w * h * 4 > int.MaxValue)
        {
            return null;
        }
        pixels = (int)pixelsAt;
        int stride = (int)strideL;
        var rgba = new byte[w * h * 4];
        bool anyAlpha = false;
        for (int y = 0; y < h; y++)
        {
            int row = pixels + (topDown ? y : h - 1 - y) * stride;
            for (int x = 0; x < w; x++)
            {
                int d = (y * w + x) * 4;
                if (bpp == 24)
                {
                    int s = row + x * 3;
                    rgba[d] = dib[s + 2];
                    rgba[d + 1] = dib[s + 1];
                    rgba[d + 2] = dib[s];
                    rgba[d + 3] = 255;
                    continue;
                }
                uint px = BitConverter.ToUInt32(dib, row + x * 4);
                rgba[d] = Channel(px, rMask);
                rgba[d + 1] = Channel(px, gMask);
                rgba[d + 2] = Channel(px, bMask);
                rgba[d + 3] = aMask == 0 ? (byte)255 : Channel(px, aMask);
                anyAlpha |= rgba[d + 3] != 0;
            }
        }
        if (bpp == 32 && aMask != 0 && !anyAlpha && compression == BI_RGB)
        {
            for (int i = 3; i < rgba.Length; i += 4)
            {
                rgba[i] = 255;
            }
        }
        return (rgba, w, h);
    }

    // Lowercase hex SHA-256 of straight RGBA bytes.
    public static string RgbaSha256(byte[] rgba) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(rgba)).ToLowerInvariant();

    // Everything a bitmap copy puts on the clipboard, built off the UI thread (an 8K sheet is a
    // quarter-gigabyte of pixels per format).
    public sealed record ImagePayload(byte[] Png, byte[] DibV5, byte[] Dib);

    public static ImagePayload BuildPayload(byte[] rgba, int w, int h) =>
        new(BitmapUtil.EncodeRgba(rgba, w, h, "png"), EncodeDibV5(rgba, w, h), EncodeDib(rgba, w, h));

    // --- Win32 -------------------------------------------------------------------------

    private const uint CF_UNICODETEXT = 13;
    private const uint CF_DIB = 8;
    private const uint CF_DIBV5 = 17;
    private const uint CF_LOCALE = 16;
    private const uint CF_TEXT = 1;
    private const uint CF_OEMTEXT = 7;
    private const uint CP_ACP = 0;
    private const uint CP_OEMCP = 1;
    private const uint LOCALE_IDEFAULTCODEPAGE = 0x0B;     // OEM code page
    private const uint LOCALE_IDEFAULTANSICODEPAGE = 0x1004;
    private const uint GMEM_MOVEABLE = 0x0002;

    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr hWndNewOwner);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr GetClipboardData(uint uFormat);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint EnumClipboardFormats(uint format);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern IntPtr GetKeyboardLayout(uint idThread);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern int GetLocaleInfoW(uint locale, uint lcType, char[] lpLCData, int cchData);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int WideCharToMultiByte(uint codePage, uint flags, string wide, int wideLen, byte[]? multi, int multiLen, IntPtr defaultChar, IntPtr usedDefault);
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormatW(string lpszFormat);
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern int GetClipboardFormatNameW(uint format, char[] lpszFormatName, int cchMaxCount);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalLock(IntPtr hMem);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalUnlock(IntPtr hMem);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern UIntPtr GlobalSize(IntPtr hMem);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalFree(IntPtr hMem);

    private static readonly Dictionary<uint, string> StandardNames = new()
    {
        [1] = "CF_TEXT", [2] = "CF_BITMAP", [3] = "CF_METAFILEPICT", [4] = "CF_SYLK", [5] = "CF_DIF",
        [6] = "CF_TIFF", [7] = "CF_OEMTEXT", [8] = "CF_DIB", [9] = "CF_PALETTE", [10] = "CF_PENDATA",
        [11] = "CF_RIFF", [12] = "CF_WAVE", [13] = "CF_UNICODETEXT", [14] = "CF_ENHMETAFILE",
        [15] = "CF_HDROP", [16] = "CF_LOCALE", [17] = "CF_DIBV5",
    };

    // Opens the clipboard, retrying briefly while another process holds it (clipboard managers and
    // remote-desktop clients open it on every change). The await is between attempts, never while
    // it is open.
    private static async Task<bool> OpenWithRetryAsync(IntPtr owner)
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            if (OpenClipboard(owner))
            {
                return true;
            }
            await Task.Delay(25);
        }
        return false;
    }

    // The clipboard sequence number at the end of the Workbench's own last successful write (0: none).
    // Win32 bumps the number on every change, so while it is unchanged the clipboard still holds
    // exactly what the Workbench put there. UI thread only.
    private static uint _ownSequence;

    // Records the Workbench's write. Called while the clipboard is still open (before CloseClipboard),
    // so no other application can write between the write and the number taken for it.
    private static void RecordOwnWriteWhileOpen() => _ownSequence = GetClipboardSequenceNumber();

    // Whether the clipboard still holds the Workbench's own last write.
    private static bool IsOwnContent() =>
        OperatingSystem.IsWindows() && _ownSequence != 0 && GetClipboardSequenceNumber() == _ownSequence;

    // Copies bytes into a movable global block for SetClipboardData. Zero on failure, with the
    // Win32 error captured right after the failing call.
    private static IntPtr ToGlobal(byte[] bytes, out int error)
    {
        error = 0;
        IntPtr h = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)(uint)Math.Max(1, bytes.Length));
        if (h == IntPtr.Zero)
        {
            error = Marshal.GetLastWin32Error();
            return IntPtr.Zero;
        }
        IntPtr p = GlobalLock(h);
        if (p == IntPtr.Zero)
        {
            error = Marshal.GetLastWin32Error();
            GlobalFree(h);
            return IntPtr.Zero;
        }
        Marshal.Copy(bytes, 0, p, bytes.Length);
        GlobalUnlock(h);
        return h;
    }

    // Puts one format on the open clipboard; 0 on success, else the Win32 error of the failing call.
    // The system owns the block once SetClipboardData succeeds; it is freed here only on failure.
    private static int SetFormat(uint format, byte[] bytes)
    {
        IntPtr h = ToGlobal(bytes, out int allocError);
        if (h == IntPtr.Zero)
        {
            return allocError == 0 ? -1 : allocError;
        }
        if (SetClipboardData(format, h) == IntPtr.Zero)
        {
            int error = Marshal.GetLastWin32Error();
            GlobalFree(h);
            return error == 0 ? -1 : error;
        }
        return 0;
    }

    // Replaces the clipboard with the image: PNG first (the richest format, picked first by readers
    // that take enumeration order), then CF_DIBV5, then CF_DIB. `owner` must be a real window handle:
    // with a null owner EmptyClipboard leaves SetClipboardData documented to fail. Null on success,
    // else the reason.
    public static async Task<string?> SetImageAsync(IntPtr owner, ImagePayload payload)
    {
        if (!OperatingSystem.IsWindows())
        {
            return "copying a bitmap to the clipboard is supported on Windows only.";
        }
        if (owner == IntPtr.Zero)
        {
            return "no window handle to own the clipboard.";
        }
        uint png = RegisterClipboardFormatW("PNG");
        if (!await OpenWithRetryAsync(owner))
        {
            return "the clipboard is in use by another application; try again.";
        }
        string? result;
        try
        {
            if (!EmptyClipboard())
            {
                int clearError = Marshal.GetLastWin32Error();
                return $"could not clear the clipboard (error {clearError}).";
            }
            int pngError = png != 0 ? SetFormat(png, payload.Png) : -1;
            int v5Error = SetFormat(CF_DIBV5, payload.DibV5);
            int dibError = SetFormat(CF_DIB, payload.Dib);
            result = pngError == 0 || v5Error == 0 || dibError == 0
                ? null
                : $"could not put the image on the clipboard (errors: PNG {pngError}, CF_DIBV5 {v5Error}, CF_DIB {dibError}).";
            if (result is null)
            {
                RecordOwnWriteWhileOpen();
            }
        }
        finally
        {
            CloseClipboard();
        }
        return result;
    }

    // Replaces the clipboard with unicode text (CF_UNICODETEXT), with the same ownership rules as the
    // image. Windows only: the caller falls back to Avalonia's text clipboard elsewhere. Null on
    // success, else the reason.
    public static async Task<string?> SetTextAsync(IntPtr owner, string text)
    {
        if (!OperatingSystem.IsWindows())
        {
            return "the Win32 text clipboard is Windows only.";
        }
        if (owner == IntPtr.Zero)
        {
            return "no window handle to own the clipboard.";
        }
        byte[] bytes = EncodeUnicodeText(text);
        if (!await OpenWithRetryAsync(owner))
        {
            return "the clipboard is in use by another application; try again.";
        }
        try
        {
            if (!EmptyClipboard())
            {
                int clearError = Marshal.GetLastWin32Error();
                return $"could not clear the clipboard (error {clearError}).";
            }
            int error = SetFormat(CF_UNICODETEXT, bytes);
            if (error != 0)
            {
                return $"could not put the text on the clipboard (error {error}).";
            }
            // CloseClipboard adds every text format it can synthesize that is missing (CF_LOCALE,
            // CF_TEXT, CF_OEMTEXT), and each addition bumps the sequence number after ours was taken
            // (WB-0067, measured: +3 at close for CF_UNICODETEXT alone, +2 with CF_LOCALE, 0 with all
            // four). So all four are put here, as Windows would synthesize them: the input locale, and
            // the text in that locale's ANSI and OEM code pages. Best effort: the unicode text alone is
            // still a good copy (it would then just read as foreign).
            uint lcid = (uint)(GetKeyboardLayout(0).ToInt64() & 0xFFFF);
            SetFormat(CF_LOCALE, BitConverter.GetBytes(lcid));
            if (ToCodePage(text, LocaleCodePage(lcid, LOCALE_IDEFAULTANSICODEPAGE, CP_ACP)) is { } ansi)
            {
                SetFormat(CF_TEXT, ansi);
            }
            if (ToCodePage(text, LocaleCodePage(lcid, LOCALE_IDEFAULTCODEPAGE, CP_OEMCP)) is { } oem)
            {
                SetFormat(CF_OEMTEXT, oem);
            }
            RecordOwnWriteWhileOpen(); // the last call before CloseClipboard
            return null;
        }
        finally
        {
            CloseClipboard();
        }
    }

    // The clipboard's bitmap from whichever formats it held: the PNG first, then CF_DIBV5, then
    // CF_DIB, each one the fallback when the one before is absent or does not decode.
    public static (byte[] Rgba, int W, int H)? DecodeImage(byte[]? png, byte[]? dibV5, byte[]? dib)
    {
        if (png is not null)
        {
            try
            {
                var (rgba, w, h) = BitmapUtil.DecodeRgba(png);
                return (rgba, w, h);
            }
            catch
            {
                // an unreadable PNG: fall back to the DIB formats
            }
        }
        return (dibV5 is not null ? DecodeDib(dibV5) : null) ?? (dib is not null ? DecodeDib(dib) : null);
    }

    // A locale's default ANSI (LOCALE_IDEFAULTANSICODEPAGE) or OEM (LOCALE_IDEFAULTCODEPAGE) code
    // page; `fallback` (CP_ACP / CP_OEMCP) when the locale does not say.
    private static uint LocaleCodePage(uint lcid, uint type, uint fallback)
    {
        var buf = new char[8];
        int n = GetLocaleInfoW(lcid, type, buf, buf.Length);
        return n > 1 && uint.TryParse(new string(buf, 0, n - 1), out uint cp) && cp != 0 ? cp : fallback;
    }

    // Text in a Windows code page, NUL-terminated (CF_TEXT / CF_OEMTEXT); unmappable characters
    // become the code page's default character, as in Windows' own synthesis. Null on failure.
    private static byte[]? ToCodePage(string text, uint codePage)
    {
        string z = text + "\0";
        int n = WideCharToMultiByte(codePage, 0, z, z.Length, null, 0, IntPtr.Zero, IntPtr.Zero);
        if (n <= 0)
        {
            return null;
        }
        var bytes = new byte[n];
        return WideCharToMultiByte(codePage, 0, z, z.Length, bytes, n, IntPtr.Zero, IntPtr.Zero) == n ? bytes : null;
    }

    // CF_UNICODETEXT payload: UTF-16LE with the terminating NUL the format requires.
    public static byte[] EncodeUnicodeText(string text)
    {
        var bytes = new byte[(text.Length + 1) * 2];
        System.Text.Encoding.Unicode.GetBytes(text, 0, text.Length, bytes, 0);
        return bytes;
    }

    // CF_UNICODETEXT payload -> text, up to the first NUL (the global block may be larger than the
    // string; an odd trailing byte is ignored).
    public static string DecodeUnicodeText(byte[] bytes)
    {
        string s = System.Text.Encoding.Unicode.GetString(bytes, 0, bytes.Length & ~1);
        int nul = s.IndexOf('\0');
        return nul >= 0 ? s[..nul] : s;
    }

    // The text fields a read reports: the text and its SHA-256 (of the UTF-8 bytes) and length only
    // when the clipboard is still the Workbench's own write; for anything another application copied
    // (a password, a token) the hash and length are withheld too, since they can leak a short secret.
    // Text itself is withheld by the automation layer.
    public static (string? TextSha256, int? TextLength) DescribeText(string? text, bool fromWorkbench) =>
        text is null || !fromWorkbench
            ? (null, null)
            : (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant(), text.Length);

    // A format's bytes from the open clipboard, or null.
    private static byte[]? GetFormatBytes(uint format)
    {
        IntPtr h = GetClipboardData(format);
        if (h == IntPtr.Zero)
        {
            return null;
        }
        long size = (long)(ulong)GlobalSize(h);
        IntPtr p = GlobalLock(h);
        if (p == IntPtr.Zero || size <= 0 || size > int.MaxValue)
        {
            if (p != IntPtr.Zero) { GlobalUnlock(h); }
            return null;
        }
        try
        {
            var bytes = new byte[size];
            Marshal.Copy(p, bytes, 0, (int)size);
            return bytes;
        }
        finally
        {
            GlobalUnlock(h);
        }
    }

    private static string FormatName(uint format)
    {
        if (StandardNames.TryGetValue(format, out var name))
        {
            return name;
        }
        var buf = new char[256];
        int n = GetClipboardFormatNameW(format, buf, buf.Length);
        return n > 0 ? new string(buf, 0, n) : $"#{format}";
    }

    // Reads the clipboard for verification: its format names, unicode text, and the bitmap (PNG
    // first, else CF_DIBV5, else CF_DIB) decoded to straight RGBA and hashed. The raw bytes are
    // copied out while the clipboard is open; the decoding happens after it is closed, off the UI
    // thread. Throws InvalidOperationException when the clipboard stays busy.
    public static async Task<ClipboardContent> ReadAsync(IntPtr owner)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new ClipboardContent(Array.Empty<string>(), null, null, null, null, false, null, null);
        }
        uint pngFormat = RegisterClipboardFormatW("PNG");
        if (!await OpenWithRetryAsync(owner))
        {
            throw new InvalidOperationException("the clipboard is in use by another application; try again.");
        }
        var formats = new List<string>();
        string? text = null;
        byte[]? png = null, dibV5 = null, dib = null;
        bool fromWorkbench;
        try
        {
            fromWorkbench = IsOwnContent(); // taken with the clipboard open, so it matches what is read
            bool hasPng = false, hasV5 = false, hasDib = false, hasText = false;
            for (uint f = EnumClipboardFormats(0); f != 0; f = EnumClipboardFormats(f))
            {
                formats.Add(FormatName(f));
                hasPng |= f == pngFormat;
                hasV5 |= f == CF_DIBV5;
                hasDib |= f == CF_DIB;
                hasText |= f == CF_UNICODETEXT;
            }
            if (hasText && GetFormatBytes(CF_UNICODETEXT) is { } t)
            {
                text = DecodeUnicodeText(t);
            }
            if (hasPng)
            {
                png = GetFormatBytes(pngFormat);
            }
            // Both DIBs are read too: the fallbacks should the PNG (then the CF_DIBV5) not decode.
            if (hasV5)
            {
                dibV5 = GetFormatBytes(CF_DIBV5);
            }
            if (hasDib)
            {
                dib = GetFormatBytes(CF_DIB);
            }
        }
        finally
        {
            CloseClipboard();
        }
        var (textSha, textLength) = DescribeText(text, fromWorkbench);
        var image = await Task.Run(() => DecodeImage(png, dibV5, dib));
        return image is { } img
            ? new ClipboardContent(formats.ToArray(), text, img.W, img.H, RgbaSha256(img.Rgba), fromWorkbench, textSha, textLength)
            : new ClipboardContent(formats.ToArray(), text, null, null, null, fromWorkbench, textSha, textLength);
    }
}
