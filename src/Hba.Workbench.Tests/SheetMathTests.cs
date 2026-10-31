using Hba.Core;
using Xunit;

namespace Hba.Workbench.Tests;

// Spritesheet arithmetic: frame detection from alpha, per-frame crop / replace, the pivot clamp.
public sealed class SheetMathTests
{
    // A transparent w x h RGBA canvas.
    private static byte[] Canvas(int w, int h) => new byte[w * h * 4];

    // Paints an opaque rectangle whose red channel is `tag` (so crops can be told apart).
    private static void Fill(byte[] rgba, int w, int x, int y, int fw, int fh, byte tag = 0xFF)
    {
        for (int yy = y; yy < y + fh; yy++)
        {
            for (int xx = x; xx < x + fw; xx++)
            {
                int p = (yy * w + xx) * 4;
                rgba[p] = tag;
                rgba[p + 3] = 0xFF;
            }
        }
    }

    private static (int X, int Y, int W, int H)[] Boxes(List<Frame> frames) =>
        frames.Select(f => ((int)f.X, (int)f.Y, (int)f.W, (int)f.H)).ToArray();

    [Fact]
    public void Separate_blobs_become_frames_in_reading_order()
    {
        const int w = 20, h = 12;
        var rgba = Canvas(w, h);
        Fill(rgba, w, 12, 1, 3, 2); // top right
        Fill(rgba, w, 1, 1, 4, 4);  // top left
        Fill(rgba, w, 2, 8, 5, 3);  // bottom
        var frames = SheetMath.DetectRectangles(rgba, w, h);
        Assert.Equal(new[] { (1, 1, 4, 4), (12, 1, 3, 2), (2, 8, 5, 3) }, Boxes(frames));
        Assert.All(frames, f => Assert.Equal((0, 0), ((int)f.PivotX, (int)f.PivotY)));
    }

    [Fact]
    public void Diagonal_neighbours_are_one_group()
    {
        const int w = 6, h = 6;
        var rgba = Canvas(w, h);
        Fill(rgba, w, 1, 1, 1, 1);
        Fill(rgba, w, 2, 2, 1, 1); // touches (1,1) only at a corner: 8-connected
        Assert.Equal(new[] { (1, 1, 2, 2) }, Boxes(SheetMath.DetectRectangles(rgba, w, h)));
    }

    [Fact]
    public void Overlapping_bounding_boxes_are_merged()
    {
        // An L shape and a dot inside its bounding box but not touching it: two groups, one frame.
        const int w = 10, h = 10;
        var rgba = Canvas(w, h);
        Fill(rgba, w, 0, 0, 1, 6); // vertical bar
        Fill(rgba, w, 0, 5, 6, 1); // horizontal bar
        Fill(rgba, w, 4, 1, 1, 1); // dot inside the L's box, not 8-connected to it
        Assert.Equal(new[] { (0, 0, 6, 6) }, Boxes(SheetMath.DetectRectangles(rgba, w, h)));
    }

    [Fact]
    public void Pixels_under_existing_frames_are_ignored()
    {
        const int w = 16, h = 8;
        var rgba = Canvas(w, h);
        Fill(rgba, w, 1, 1, 3, 3);
        Fill(rgba, w, 9, 2, 4, 4);
        var existing = new List<Frame> { new() { X = 1, Y = 1, W = 3, H = 3 } };
        Assert.Equal(new[] { (9, 2, 4, 4) }, Boxes(SheetMath.DetectRectangles(rgba, w, h, existing)));
    }

    [Fact]
    public void Ignore_frames_past_the_edge_are_clipped_not_thrown()
    {
        const int w = 8, h = 8;
        var rgba = Canvas(w, h);
        Fill(rgba, w, 6, 6, 2, 2);
        var existing = new List<Frame> { new() { X = 5, Y = 5, W = 50, H = 50 } };
        Assert.Empty(SheetMath.DetectRectangles(rgba, w, h, existing));
    }

    [Fact]
    public void Transparent_image_has_no_frames()
    {
        Assert.Empty(SheetMath.DetectRectangles(Canvas(5, 5), 5, 5));
    }

    [Fact]
    public void Crop_returns_exactly_the_frame_pixels()
    {
        const int w = 8, h = 4;
        var sheet = Canvas(w, h);
        Fill(sheet, w, 4, 0, 4, 4, tag: 0x22);
        var crop = SheetMath.CropFrameRgba(sheet, w, h, new Frame { X = 4, Y = 0, W = 4, H = 4 });
        Assert.Equal(4 * 4 * 4, crop.Length);
        for (int p = 0; p < crop.Length; p += 4)
        {
            Assert.Equal(0x22, crop[p]);
            Assert.Equal(0xFF, crop[p + 3]);
        }
    }

    [Fact]
    public void Replace_writes_a_copy_and_round_trips_with_crop()
    {
        const int w = 8, h = 4;
        var sheet = Canvas(w, h);
        Fill(sheet, w, 0, 0, 4, 4, tag: 0x11);
        var original = (byte[])sheet.Clone();
        var frame = new Frame { X = 4, Y = 0, W = 4, H = 4 };
        var src = Canvas(4, 4);
        Fill(src, 4, 0, 0, 4, 4, tag: 0x77);

        var replaced = SheetMath.SheetWithFrameReplaced(sheet, w, h, frame, src);

        Assert.NotSame(sheet, replaced);
        Assert.Equal(original, sheet); // the input array is never mutated
        Assert.Equal(src, SheetMath.CropFrameRgba(replaced, w, h, frame));
        Assert.Equal(SheetMath.CropFrameRgba(sheet, w, h, new Frame { W = 4, H = 4 }),
                     SheetMath.CropFrameRgba(replaced, w, h, new Frame { W = 4, H = 4 })); // the rest is untouched
    }

    [Theory]
    [InlineData(0.0, 0)]
    [InlineData(-12.0, -12)]
    [InlineData(32767.0, 32767)]
    [InlineData(40000.0, 32767)]
    [InlineData(-32768.0, -32768)]
    [InlineData(-40000.0, -32768)]
    public void Pivot_clamps_to_the_signed_16_bit_range(double value, short expected)
    {
        Assert.Equal(expected, SheetMath.ClampPivot(value));
    }
}
