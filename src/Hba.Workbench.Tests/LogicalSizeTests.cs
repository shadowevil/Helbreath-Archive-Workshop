using Hba.Core;
using Xunit;

namespace Hba.Workbench.Tests;

// The logical size follows an atlas resize per axis (WB-0026): equal stays equal, a ratio is kept,
// rounding is half-to-even, the result is clamped to 1..65535.
public sealed class LogicalSizeTests
{
    [Theory]
    [InlineData(100, 100, 250, 250)] // logical == atlas stays == atlas
    [InlineData(1022, 2041, 2041, 1022)] // unchanged atlas axis: unchanged logical
    [InlineData(50, 100, 300, 150)] // a half-size logical keeps its ratio
    [InlineData(1, 2, 3, 2)] // 1.5 -> 2 (half-to-even)
    [InlineData(5, 2, 1, 2)] // 2.5 -> 2 (half-to-even)
    [InlineData(1, 100, 10, 1)] // 0.1 -> 0, clamped to 1
    [InlineData(60000, 1, 2, 65535)] // clamped to 65535
    [InlineData(0, 100, 200, 0)] // not recorded: stays 0
    [InlineData(30, 0, 200, 200)] // no previous atlas size: takes the new one
    public void Scale_follows_the_atlas_ratio(int logical, int oldAtlas, int newAtlas, int expected)
    {
        Assert.Equal(expected, LogicalSize.Scale((ushort)logical, oldAtlas, newAtlas));
    }

    [Fact]
    public void Arranged_sheet_with_logical_equal_to_atlas_keeps_them_equal()
    {
        var sheet = new SpritesheetMeta { SheetW = 2041, SheetH = 4581, LogicalW = 2041, LogicalH = 4581 };
        LogicalSize.Resize(sheet, 1022, 2047);
        Assert.Equal((1022, 2047), ((int)sheet.SheetW, (int)sheet.SheetH));
        Assert.Equal((1022, 2047), ((int)sheet.LogicalW, (int)sheet.LogicalH));
    }

    [Fact]
    public void An_upscaled_atlas_keeps_its_logical_ratio_per_axis()
    {
        // A 2x-upscaled atlas whose logical size is the original: a re-pack to 400x300 keeps 2x.
        var sheet = new SpritesheetMeta { SheetW = 512, SheetH = 256, LogicalW = 256, LogicalH = 128 };
        LogicalSize.Resize(sheet, 400, 300);
        Assert.Equal(200, sheet.LogicalW);
        Assert.Equal(150, sheet.LogicalH);
    }

    [Fact]
    public void A_new_sheet_or_image_meta_takes_the_atlas_as_its_logical_size()
    {
        var sheet = new SpritesheetMeta();
        LogicalSize.Resize(sheet, 64, 32);
        Assert.Equal((64, 32), ((int)sheet.LogicalW, (int)sheet.LogicalH));

        var image = new ImageMeta();
        LogicalSize.Resize(image, 10, 20);
        Assert.Equal((10, 20, 10, 20), ((int)image.Width, (int)image.Height, (int)image.LogicalW, (int)image.LogicalH));
    }

    [Fact]
    public void A_replaced_image_scales_its_logical_size()
    {
        var image = new ImageMeta { Width = 100, Height = 100, LogicalW = 100, LogicalH = 50 };
        LogicalSize.Resize(image, 40, 80);
        Assert.Equal((40, 80, 40, 40), ((int)image.Width, (int)image.Height, (int)image.LogicalW, (int)image.LogicalH));
    }
}
