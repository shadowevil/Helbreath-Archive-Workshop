using System.Buffers.Binary;
using System.Text;
using Hba.Core;
using Xunit;

namespace Hba.Workbench.Tests;

// Which entries copy as text: the menu check that reads no payload, the copy-time decode that refuses
// fonts, audio and binary, and the out-of-bounds count frame imports report.
public sealed class ClipboardTextTests
{
    [Fact]
    public void Utf8_text_decodes_as_is()
    {
        Assert.Equal("héllo\nwörld", ClipboardText.Decode(Encoding.UTF8.GetBytes("héllo\nwörld"), "a.txt", out _));
    }

    [Fact]
    public void A_leading_bom_is_dropped()
    {
        byte[] raw = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("{}")).ToArray();
        Assert.Equal("{}", ClipboardText.Decode(raw, "a.json", out _));
    }

    [Fact]
    public void Invalid_utf8_is_refused_as_binary()
    {
        Assert.Null(ClipboardText.Decode(new byte[] { 0x41, 0xC3, 0x28, 0xFF }, "blob", out string why));
        Assert.Contains("binary", why);
    }

    [Fact]
    public void Fonts_are_refused()
    {
        Assert.Null(ClipboardText.Decode(Encoding.ASCII.GetBytes("abc"), "f.ttf", out string why));
        Assert.Contains("font", why);
    }

    // A PCM WAV whose header is ASCII and whose samples are zero is valid UTF-8, so only the audio
    // probe keeps it from being copied as text.
    [Fact]
    public void Audio_by_content_is_refused_even_when_it_is_valid_utf8()
    {
        static byte[] U16(int v) { var b = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)v); return b; }
        static byte[] U32(int v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)v); return b; }
        // 8-bit mono at 8000 Hz: every header byte stays below 0x80 (a 16-bit byte rate of 16000 would not).
        byte[] fmt = U16(1).Concat(U16(1)).Concat(U32(8000)).Concat(U32(8000)).Concat(U16(1)).Concat(U16(8)).ToArray();
        byte[] body = Encoding.ASCII.GetBytes("WAVE").Concat(Encoding.ASCII.GetBytes("fmt ")).Concat(U32(fmt.Length)).Concat(fmt)
            .Concat(Encoding.ASCII.GetBytes("data")).Concat(U32(64)).Concat(new byte[64]).ToArray();
        byte[] wav = Encoding.ASCII.GetBytes("RIFF").Concat(U32(body.Length)).Concat(body).ToArray();
        Assert.NotNull(new UTF8Encoding(false, true).GetString(wav)); // valid UTF-8 on its own
        Assert.Null(ClipboardText.Decode(wav, "sound", out string why));
        Assert.Contains("audio", why);
    }

    [Theory]
    [InlineData("data/cfg.json", 10_000_000UL, true)]   // known text: offered at any size
    [InlineData("notes.TXT", 5UL, true)]
    [InlineData("music.ogg", 5UL, false)]               // known binary: never
    [InlineData("fonts/a.ttf", 5UL, false)]
    [InlineData("mystery", 100UL, true)]                // unknown: offered while small
    [InlineData("mystery.xyz", 2_000_000UL, false)]     // unknown and large: not offered
    public void Menu_check_uses_path_and_size_only(string path, ulong size, bool expected)
    {
        Assert.Equal(expected, ClipboardText.MayBeText(path, size));
    }

    [Fact]
    public void Frames_past_the_right_or_bottom_edge_are_counted()
    {
        var frames = new List<Frame>
        {
            new() { X = 0, Y = 0, W = 64, H = 64 },   // exactly fits
            new() { X = 60, Y = 0, W = 5, H = 1 },    // one past the right edge
            new() { X = 0, Y = 63, W = 1, H = 2 },    // one past the bottom edge
            new() { X = 100, Y = 100, W = 0, H = 0 }, // origin outside
        };
        Assert.Equal(3, FrameData.CountFramesOutOfBounds(frames, 64, 64));
        Assert.Equal(0, FrameData.CountFramesOutOfBounds(frames.Take(1).ToList(), 64, 64));
        Assert.Equal("", FrameData.OutOfBoundsNote(frames.Take(1).ToList(), 64, 64));
        Assert.Equal(" 3 frames lie outside the 64x64 image.", FrameData.OutOfBoundsNote(frames, 64, 64));
    }
}
