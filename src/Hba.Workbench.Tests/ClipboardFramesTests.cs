using Hba.Core;
using Xunit;

namespace Hba.Workbench.Tests;

// WB-0065: the window-free parts of the clipboard and frame-data surface: the get_clipboard text cut and
// the extract_all sidecar option. The host tools themselves are driven over MCP.
public sealed class ClipboardFramesTests : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "scratch", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void ShortTextIsNotTruncated()
    {
        var (text, cut) = ClipboardResult.Truncate("hello");
        Assert.Equal("hello", text);
        Assert.False(cut);
    }

    [Fact]
    public void NullTextStaysNull()
    {
        var (text, cut) = ClipboardResult.Truncate(null);
        Assert.Null(text);
        Assert.False(cut);
    }

    [Fact]
    public void TextAtTheLimitIsKeptWhole()
    {
        string s = new('a', ClipboardResult.MaxTextChars);
        var (text, cut) = ClipboardResult.Truncate(s);
        Assert.Equal(s, text);
        Assert.False(cut);
    }

    [Fact]
    public void LongTextIsCutAtTheLimit()
    {
        string s = new('a', ClipboardResult.MaxTextChars + 10);
        var (text, cut) = ClipboardResult.Truncate(s);
        Assert.Equal(ClipboardResult.MaxTextChars, text!.Length);
        Assert.True(cut);
    }

    [Fact]
    public void CutNeverSplitsASurrogatePair()
    {
        // 3 chars, limit 2: the second char is the high half of a pair, so the cut backs off to 1.
        string s = "a\U0001F600b";
        var (text, cut) = ClipboardResult.Truncate(s, 2);
        Assert.Equal("a", text);
        Assert.True(cut);
    }

    [Fact]
    public void ForeignClipboardTextIsWithheldWithNoLengthOrHash()
    {
        var r = ClipboardResult.From(new ClipboardContent(new[] { "CF_UNICODETEXT" }, "secret", null, null, null,
            FromWorkbench: false, TextSha256: "abc", TextLength: 6));
        Assert.Null(r.Text);
        Assert.True(r.TextWithheld);
        Assert.Null(r.TextLength);
        Assert.Null(r.TextSha256);
    }

    [Fact]
    public void WorkbenchClipboardTextIsReturned()
    {
        var r = ClipboardResult.From(new ClipboardContent(new[] { "CF_UNICODETEXT" }, "hello", null, null, null,
            FromWorkbench: true, TextSha256: "abc", TextLength: 5));
        Assert.Equal("hello", r.Text);
        Assert.False(r.TextWithheld);
        Assert.Equal(5, r.TextLength);
        Assert.Equal("abc", r.TextSha256);
    }

    [Fact]
    public void ImageOnlyClipboardIsNotWithheld()
    {
        var r = ClipboardResult.From(new ClipboardContent(new[] { "PNG" }, null, 4, 4, "ff",
            FromWorkbench: false, TextSha256: null, TextLength: null));
        Assert.False(r.TextWithheld);
        Assert.Equal(4, r.ImageWidth);
        Assert.Equal("ff", r.ImageRgbaSha256);
    }

    [Fact]
    public void ExtractorSkipsASidecarThatWouldOverwriteAnExtractedFile()
    {
        var clash = new Entry { Path = "fx/framed.frames.json", Type = EntryType.Data, Raw = new byte[] { 1 } };
        var entries = new List<Entry> { Sheet("fx/framed", 1), clash };
        string dest = Path.Combine(_root, "clash");
        Directory.CreateDirectory(dest);
        int writes = 0;

        var r = ArchiveExtractor.Run(entries, dest, "png", e => e.Type == EntryType.Spritesheet ? (4, 4) : null,
            (b, w, h, f) => b, 1, (e, d) => { writes++; return (true, "ok"); });

        // The image is "fx/framed.png", so its sidecar "fx/framed.frames.json" collides with the data entry.
        Assert.Null(r.Error);
        Assert.Equal(0, writes);
        Assert.Equal(0, r.Sidecars);
        Assert.Equal(1, r.SkippedSidecars);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(Path.Combine(dest, "fx", "framed.frames.json")));
    }

    private static Entry Sheet(string path, int frames)
    {
        var meta = new SpritesheetMeta { SheetW = 4, SheetH = 4, LogicalW = 4, LogicalH = 4 };
        for (int i = 0; i < frames; i++)
        {
            meta.Frames.Add(new Frame { X = 0, Y = 0, W = 4, H = 4 });
        }
        return new Entry { Path = path, Type = EntryType.Spritesheet, Sheet = meta, Raw = new byte[4 * 4 * 4] };
    }

    [Fact]
    public void ExtractorWritesSidecarsOnlyForFramedImagesAndOnlyWhenAsked()
    {
        var entries = new List<Entry> { Sheet("fx/framed", 2), Sheet("fx/empty", 0) };
        var calls = new List<string>();
        string with = Path.Combine(_root, "with");
        string without = Path.Combine(_root, "without");
        Directory.CreateDirectory(with);
        Directory.CreateDirectory(without);

        var r = ArchiveExtractor.Run(entries, with, "png", _ => (4, 4), (b, w, h, f) => b, 2,
            (e, dest) => { lock (calls) { calls.Add(e.Path + "|" + Path.GetFileName(dest)); } return (true, "ok"); });
        var plain = ArchiveExtractor.Run(entries, without, "png", _ => (4, 4), (b, w, h, f) => b, 2);

        Assert.Null(r.Error);
        Assert.Equal(2, r.Count);
        Assert.Equal(1, r.Sidecars);
        Assert.Equal(new[] { "fx/framed|framed.png" }, calls.ToArray());
        Assert.Equal(0, plain.Sidecars);
    }

    [Fact]
    public void ExtractorStopsWithTheSidecarError()
    {
        var entries = new List<Entry> { Sheet("fx/framed", 1) };
        string dest = Path.Combine(_root, "fail");
        Directory.CreateDirectory(dest);

        var r = ArchiveExtractor.Run(entries, dest, "png", _ => (4, 4), (b, w, h, f) => b, 1,
            (e, d) => (false, "disk full"));

        Assert.NotNull(r.Error);
        Assert.Contains("disk full", r.Error);
        Assert.Equal(0, r.Sidecars);
    }
}
