using Xunit;

namespace Hba.Workbench.Tests;

// The pure half of the bitmap clipboard: RGBA <-> DIB (ours and the layouts other apps put there),
// and the PNG path the hash is taken from. The live Win32 clipboard is never touched here: it is the
// user's.
public sealed class ClipboardImageTests
{
    // A non-square image with a distinct value in every channel of every pixel, so a row flip, a
    // column flip or a channel swap all show up. Pixel 0 is alpha 0 with non-zero RGB.
    private static byte[] Distinct(int w, int h)
    {
        var rgba = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            rgba[i * 4] = (byte)(i * 7 + 1);
            rgba[i * 4 + 1] = (byte)(i * 11 + 2);
            rgba[i * 4 + 2] = (byte)(i * 13 + 3);
            rgba[i * 4 + 3] = (byte)(i * 17 + 40);
        }
        rgba[3] = 0;
        return rgba;
    }

    [Theory]
    [InlineData(3, 2)]
    [InlineData(1, 5)]
    [InlineData(7, 1)]
    public void Dib_round_trips_exactly(int w, int h)
    {
        var rgba = Distinct(w, h);
        var decoded = ClipboardImage.DecodeDib(ClipboardImage.EncodeDib(rgba, w, h));
        Assert.NotNull(decoded);
        Assert.Equal((w, h), (decoded!.Value.W, decoded.Value.H));
        Assert.Equal(rgba, decoded.Value.Rgba);
    }

    [Fact]
    public void DibV5_round_trips_exactly_and_is_bottom_up_bgra()
    {
        const int w = 3, h = 2;
        var rgba = Distinct(w, h);
        var dib = ClipboardImage.EncodeDibV5(rgba, w, h);
        Assert.Equal(124, System.BitConverter.ToInt32(dib, 0));
        Assert.Equal(h, System.BitConverter.ToInt32(dib, 8)); // positive height: bottom-up
        // The first stored row is the image's bottom row; its first pixel is BGRA.
        int bottomLeft = (h - 1) * w * 4;
        Assert.Equal(new[] { rgba[bottomLeft + 2], rgba[bottomLeft + 1], rgba[bottomLeft], rgba[bottomLeft + 3] }, dib[124..128]);
        var decoded = ClipboardImage.DecodeDib(dib);
        Assert.Equal(rgba, decoded!.Value.Rgba);
    }

    [Fact]
    public void A_fully_transparent_V5_image_stays_transparent()
    {
        var rgba = new byte[2 * 2 * 4]; // all zero
        var decoded = ClipboardImage.DecodeDib(ClipboardImage.EncodeDibV5(rgba, 2, 2));
        Assert.Equal(rgba, decoded!.Value.Rgba);
    }

    // What Windows synthesizes as CF_DIB from a CF_DIBV5: a 40-byte header, BI_BITFIELDS, and three
    // masks after the header before the pixels. Built here top-down to cover negative heights.
    [Fact]
    public void Header40_bitfields_with_trailing_masks_top_down_decodes()
    {
        const int w = 2, h = 2;
        var dib = new byte[40 + 12 + w * h * 4];
        System.BitConverter.TryWriteBytes(dib.AsSpan(0), 40);
        System.BitConverter.TryWriteBytes(dib.AsSpan(4), w);
        System.BitConverter.TryWriteBytes(dib.AsSpan(8), -h);
        System.BitConverter.TryWriteBytes(dib.AsSpan(12), (short)1);
        System.BitConverter.TryWriteBytes(dib.AsSpan(14), (short)32);
        System.BitConverter.TryWriteBytes(dib.AsSpan(16), 3); // BI_BITFIELDS
        System.BitConverter.TryWriteBytes(dib.AsSpan(40), 0x00FF0000u);
        System.BitConverter.TryWriteBytes(dib.AsSpan(44), 0x0000FF00u);
        System.BitConverter.TryWriteBytes(dib.AsSpan(48), 0x000000FFu);
        // Top row: red, green; bottom row: blue, white (BGRX; no alpha mask -> opaque).
        byte[] px = { 0, 0, 255, 0, 0, 255, 0, 0, 255, 0, 0, 0, 255, 255, 255, 0 };
        px.CopyTo(dib, 52);
        var decoded = ClipboardImage.DecodeDib(dib);
        Assert.Equal(new byte[] { 255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 255, 255, 255, 255 }, decoded!.Value.Rgba);
    }

    [Fact]
    public void Rgb24_with_row_padding_decodes_opaque()
    {
        const int w = 1, h = 2; // stride 4 bytes: 3 pixel + 1 padding
        var dib = new byte[40 + 4 * h];
        System.BitConverter.TryWriteBytes(dib.AsSpan(0), 40);
        System.BitConverter.TryWriteBytes(dib.AsSpan(4), w);
        System.BitConverter.TryWriteBytes(dib.AsSpan(8), h); // bottom-up
        System.BitConverter.TryWriteBytes(dib.AsSpan(12), (short)1);
        System.BitConverter.TryWriteBytes(dib.AsSpan(14), (short)24);
        new byte[] { 1, 2, 3, 0, 4, 5, 6, 0 }.CopyTo(dib, 40); // stored bottom row first
        var decoded = ClipboardImage.DecodeDib(dib);
        Assert.Equal(new byte[] { 6, 5, 4, 255, 3, 2, 1, 255 }, decoded!.Value.Rgba);
    }

    [Fact]
    public void Rgb32_with_all_zero_alpha_reads_as_opaque()
    {
        var rgba = new byte[] { 10, 20, 30, 0, 40, 50, 60, 0 };
        var decoded = ClipboardImage.DecodeDib(ClipboardImage.EncodeDib(rgba, 2, 1));
        Assert.Equal(new byte[] { 10, 20, 30, 255, 40, 50, 60, 255 }, decoded!.Value.Rgba);
    }

    [Fact]
    public void Unsupported_layouts_give_null()
    {
        Assert.Null(ClipboardImage.DecodeDib(new byte[10]));
        var dib = ClipboardImage.EncodeDib(new byte[4], 1, 1);
        System.BitConverter.TryWriteBytes(dib.AsSpan(14), (short)8); // palettised
        Assert.Null(ClipboardImage.DecodeDib(dib));
    }

    // Headers from another process: sizes that overflow or run past the buffer give null, not a throw.
    [Theory]
    [InlineData(int.MaxValue, 1)]
    [InlineData(1, int.MinValue)]
    [InlineData(65536, 65536)]
    public void Hostile_sizes_give_null(int w, int h)
    {
        var dib = ClipboardImage.EncodeDib(new byte[4], 1, 1);
        System.BitConverter.TryWriteBytes(dib.AsSpan(4), w);
        System.BitConverter.TryWriteBytes(dib.AsSpan(8), h);
        Assert.Null(ClipboardImage.DecodeDib(dib));
    }

    // The hash readers compare comes from the PNG format: it must keep straight alpha byte-exact,
    // including the RGB of a fully transparent pixel.
    [Fact]
    public void Png_payload_round_trips_straight_alpha_exactly()
    {
        const int w = 3, h = 2;
        var rgba = Distinct(w, h);
        var payload = ClipboardImage.BuildPayload(rgba, w, h);
        var (back, bw, bh) = BitmapUtil.DecodeRgba(payload.Png);
        Assert.Equal((w, h), (bw, bh));
        Assert.Equal(rgba, back);
        Assert.Equal(ClipboardImage.RgbaSha256(rgba), ClipboardImage.RgbaSha256(back));
    }

    // --- the image read's fallback order -------------------------------------------------

    [Fact]
    public void Png_is_preferred_when_it_decodes()
    {
        var a = Distinct(2, 2);
        var b = new byte[2 * 2 * 4];
        var img = ClipboardImage.DecodeImage(ClipboardImage.BuildPayload(a, 2, 2).Png, ClipboardImage.EncodeDibV5(b, 2, 2), null);
        Assert.Equal(a, img!.Value.Rgba);
    }

    [Fact]
    public void A_bad_png_falls_back_to_dibv5_and_a_bad_dibv5_to_dib()
    {
        var rgba = Distinct(3, 2);
        byte[] junk = { 1, 2, 3, 4, 5 };
        var fromV5 = ClipboardImage.DecodeImage(junk, ClipboardImage.EncodeDibV5(rgba, 3, 2), junk);
        Assert.Equal(rgba, fromV5!.Value.Rgba);
        var fromDib = ClipboardImage.DecodeImage(junk, junk, ClipboardImage.EncodeDib(rgba, 3, 2));
        Assert.Equal(rgba, fromDib!.Value.Rgba);
        Assert.Null(ClipboardImage.DecodeImage(junk, junk, junk));
        Assert.Null(ClipboardImage.DecodeImage(null, null, null));
    }

    // --- text: the CF_UNICODETEXT payload and what a read may reveal ------------------------

    [Theory]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("{\n  \"frames\": []\n}")]
    [InlineData("héllo wörld \U0001F600")]
    public void Unicode_text_round_trips_with_a_nul_terminator(string text)
    {
        byte[] bytes = ClipboardImage.EncodeUnicodeText(text);
        Assert.Equal((text.Length + 1) * 2, bytes.Length);
        Assert.Equal(new byte[] { 0, 0 }, bytes[^2..]);
        Assert.Equal(text, ClipboardImage.DecodeUnicodeText(bytes));
    }

    [Fact]
    public void Decode_stops_at_the_first_nul_and_ignores_slack()
    {
        // A global block is often larger than the string: text, NUL, then leftovers and an odd byte.
        byte[] bytes = ClipboardImage.EncodeUnicodeText("abc").Concat(System.Text.Encoding.Unicode.GetBytes("junk")).Concat(new byte[] { 7 }).ToArray();
        Assert.Equal("abc", ClipboardImage.DecodeUnicodeText(bytes));
        Assert.Equal("xy", ClipboardImage.DecodeUnicodeText(System.Text.Encoding.Unicode.GetBytes("xy"))); // no NUL at all
    }

    [Fact]
    public void Text_hash_and_length_only_for_the_workbench_own_write()
    {
        var (sha, len) = ClipboardImage.DescribeText("abc", fromWorkbench: true);
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", sha);
        Assert.Equal(3, len);
        Assert.Equal((null, null), ClipboardImage.DescribeText("hunter2", fromWorkbench: false));
        Assert.Equal((null, null), ClipboardImage.DescribeText(null, fromWorkbench: true));
    }

    [Fact]
    public void Hash_is_lowercase_hex_sha256()
    {
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", ClipboardImage.RgbaSha256(System.Array.Empty<byte>()));
    }
}
