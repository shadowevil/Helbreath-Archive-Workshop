using Hba.Core;
using Xunit;

namespace Hba.Workbench.Tests;

// The frame table as a file: the sidecar name beside an extract, and the parser the importers share
// (it must refuse a bad file before anything changes, and read back what the exporter writes).
public sealed class FrameDataTests
{
    [Theory]
    [InlineData(@"C:\out\hero.png", @"C:\out\hero.frames.json")]
    [InlineData(@"C:\out\hero.webp", @"C:\out\hero.frames.json")]
    [InlineData(@"C:\out\sub\a.b.png", @"C:\out\sub\a.b.frames.json")]
    [InlineData(@"C:\out\noext", @"C:\out\noext.frames.json")]
    public void Sidecar_replaces_the_extension(string dest, string expected)
    {
        Assert.Equal(expected, FrameData.SidecarPath(dest));
    }

    [Fact]
    public void Export_then_parse_round_trips_the_table()
    {
        var sheet = new SpritesheetMeta { SheetW = 64, SheetH = 32 };
        sheet.Frames.Add(new Frame { X = 1, Y = 2, W = 3, H = 4, PivotX = -5, PivotY = 6 });
        sheet.Frames.Add(new Frame { X = 10, Y = 0, W = 20, H = 30, PivotX = 0, PivotY = -32768 });
        var (ok, _, frames) = FrameData.Parse(FrameData.ToJson(sheet));
        Assert.True(ok);
        Assert.Equal(sheet.Frames, frames);
    }

    [Fact]
    public void A_bare_array_is_accepted()
    {
        var (ok, _, frames) = FrameData.Parse("[{\"x\":1,\"y\":2,\"w\":3,\"h\":4}]");
        Assert.True(ok);
        Assert.Single(frames!);
        Assert.Equal(new Frame { X = 1, Y = 2, W = 3, H = 4 }, frames![0]);
    }

    [Fact]
    public void Values_are_clamped_and_missing_fields_read_as_zero()
    {
        var (ok, _, frames) = FrameData.Parse("{\"frames\":[{\"x\":-4,\"w\":70000,\"pivotX\":40000,\"pivotY\":-40000,\"h\":\"7\"}]}");
        Assert.True(ok);
        var f = frames![0];
        Assert.Equal((0, 0, 65535, 0, 32767, -32768), ((int)f.X, (int)f.Y, (int)f.W, (int)f.H, (int)f.PivotX, (int)f.PivotY));
    }

    [Theory]
    [InlineData("{\"sheetW\":4}", "JSON has no 'frames' array.")]
    [InlineData("{\"frames\":{}}", "JSON has no 'frames' array.")]
    [InlineData("not json", "invalid frame JSON:")]
    [InlineData("[1,2]", "invalid frame JSON:")]
    public void A_bad_file_is_refused_with_no_frames(string json, string messageStart)
    {
        var (ok, msg, frames) = FrameData.Parse(json);
        Assert.False(ok);
        Assert.Null(frames);
        Assert.StartsWith(messageStart, msg);
    }

    private static Entry Image(int w, int h, byte seed) => new()
    {
        Path = "img",
        Type = EntryType.Image,
        Compress = false,
        Raw = Enumerable.Range(0, w * h * 4).Select(i => (byte)(i + seed)).ToArray(),
        Image = new ImageMeta { Width = (ushort)w, Height = (ushort)h, LogicalW = (ushort)(w * 2), LogicalH = (ushort)(h * 2) },
    };

    [Fact]
    public void Attach_promotes_an_image_with_its_size_and_copies_the_list()
    {
        var e = Image(4, 3, 0);
        var frames = new List<Frame> { new() { X = 1, W = 2, H = 2, PivotX = -1 } };
        FrameData.Attach(e, frames);
        frames.Clear(); // the entry holds its own copy
        Assert.Equal(EntryType.Spritesheet, e.Type);
        Assert.Null(e.Image);
        Assert.Equal((4, 3, 8, 6), ((int)e.Sheet!.SheetW, (int)e.Sheet.SheetH, (int)e.Sheet.LogicalW, (int)e.Sheet.LogicalH));
        Assert.Single(e.Sheet.Frames);
        FrameData.Attach(e, e.Sheet.Frames); // its own list: kept, not emptied
        Assert.Single(e.Sheet.Frames);
    }

    // Replace with frame data is one undo step: a snapshot taken with the payload before the replace
    // brings back the pixels, the hash, the type, the image meta and the (absent) frame table together.
    [Fact]
    public void One_snapshot_undoes_pixels_and_frames_of_a_framed_replace()
    {
        var e = Image(2, 2, 0);
        byte[] rawBefore = e.Raw;
        e.ContentHash = Hashing.HashContent(e.Raw);
        byte[] hashBefore = (byte[])e.ContentHash.Clone();
        var snap = EntrySnapshot.Take(e, rawBefore);

        // What ReplaceEntryWithFrames does after its checks.
        var replacement = Image(3, 2, 50);
        e.Raw = replacement.Raw;
        LogicalSize.Resize(e.Image!, 3, 2);
        FrameData.Attach(e, new List<Frame> { new() { W = 1, H = 1 }, new() { X = 1, W = 2, H = 2 } });
        e.ContentHash = Hashing.HashContent(e.Raw);
        Assert.Equal((EntryType.Spritesheet, 3, 2), (e.Type, (int)e.Sheet!.SheetW, (int)e.Sheet.SheetH));

        Assert.True(snap.CanRestoreInto(e));
        var (pixelsChanged, typeChanged) = snap.RestoreInto(e);
        Assert.True(pixelsChanged);
        Assert.True(typeChanged);
        Assert.Equal(EntryType.Image, e.Type);
        Assert.Null(e.Sheet);
        Assert.Equal((2, 2, 4, 4), ((int)e.Image!.Width, (int)e.Image.Height, (int)e.Image.LogicalW, (int)e.Image.LogicalH));
        Assert.Equal(rawBefore, e.Raw);
        Assert.Equal(hashBefore, e.ContentHash);
    }

    [Fact]
    public void An_empty_table_is_valid()
    {
        var (ok, _, frames) = FrameData.Parse("{\"frames\":[]}");
        Assert.True(ok);
        Assert.Empty(frames!);
    }
}
