using Hba.Core;

namespace Hba.Workbench;

// Keeps an entry's stored logical size in step with its atlas when the atlas is resized (arrange,
// replace), free of any window state (WB-0026). Each axis is scaled by the atlas' own ratio, so a
// logical size equal to the atlas stays equal to it, and a deliberately scaled one (an upscaled atlas
// with the original logical size) keeps its ratio. Rounding is half-to-even, as everywhere else.
internal static class LogicalSize
{
    // One axis: `logical` scaled by newAtlas / oldAtlas, clamped to 1..65535. A logical size of 0 is
    // "not recorded" and stays 0; an atlas with no previous size (0) takes the new atlas size.
    public static ushort Scale(ushort logical, int oldAtlas, int newAtlas)
    {
        if (logical == 0)
        {
            return 0;
        }
        if (oldAtlas <= 0)
        {
            return (ushort)System.Math.Clamp(newAtlas, 1, 65535);
        }
        double scaled = System.Math.Round((double)logical * newAtlas / oldAtlas, System.MidpointRounding.ToEven);
        return (ushort)System.Math.Clamp(scaled, 1, 65535);
    }

    // Sets a sheet's atlas size to w x h and scales its logical size to match.
    public static void Resize(SpritesheetMeta sheet, int w, int h)
    {
        sheet.LogicalW = sheet.SheetW == 0 && sheet.LogicalW == 0 ? (ushort)w : Scale(sheet.LogicalW, sheet.SheetW, w);
        sheet.LogicalH = sheet.SheetH == 0 && sheet.LogicalH == 0 ? (ushort)h : Scale(sheet.LogicalH, sheet.SheetH, h);
        sheet.SheetW = (ushort)w;
        sheet.SheetH = (ushort)h;
    }

    // Sets an image's size to w x h and scales its logical size to match.
    public static void Resize(ImageMeta image, int w, int h)
    {
        image.LogicalW = image.Width == 0 && image.LogicalW == 0 ? (ushort)w : Scale(image.LogicalW, image.Width, w);
        image.LogicalH = image.Height == 0 && image.LogicalH == 0 ? (ushort)h : Scale(image.LogicalH, image.Height, h);
        image.Width = (ushort)w;
        image.Height = (ushort)h;
    }
}
