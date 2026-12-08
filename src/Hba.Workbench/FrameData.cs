using System.Collections.Generic;
using Hba.Core;

namespace Hba.Workbench;

// The frame table as a file, free of any window state: its JSON shape (export_frames_json's), the
// parser the importers share, and where a sidecar goes beside an extracted image. MainWindow's
// contract members (FramesToJson, ParseFramesJson, FramesSidecarPath) forward here, so the tests
// reach the logic without a window.
internal static class FrameData
{
    // The sidecar beside an extracted image: hero.png -> hero.frames.json.
    public static string SidecarPath(string destFile) =>
        System.IO.Path.ChangeExtension(destFile, null) + ".frames.json";

    // The frame table as pretty JSON: sheet dims plus every frame's index/x/y/w/h/pivot. The index is
    // redundant with array position but keeps this shape interchangeable with get_frames, so a script
    // written against one does not break on the other; the importer ignores it.
    public static string ToJson(SpritesheetMeta sheet)
    {
        int i = 0;
        return System.Text.Json.JsonSerializer.Serialize(new
        {
            sheetW = (int)sheet.SheetW,
            sheetH = (int)sheet.SheetH,
            frames = sheet.Frames.ConvertAll(f => new { index = i++, x = (int)f.X, y = (int)f.Y, w = (int)f.W, h = (int)f.H, pivotX = (int)f.PivotX, pivotY = (int)f.PivotY }),
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    }

    // Sets an image / spritesheet entry's frame table, in memory only: a plain image is promoted to a
    // spritesheet (pixels unchanged, the sheet takes the image's current size and logical size). No
    // undo step, no dirty mark and no refresh - the caller owns all three.
    public static void Attach(Entry entry, List<Frame> frames)
    {
        var copy = new List<Frame>(frames); // the caller may pass the sheet's own list
        var sheet = entry.Sheet ??= new SpritesheetMeta
        {
            SheetW = entry.Image?.Width ?? 0,
            SheetH = entry.Image?.Height ?? 0,
            LogicalW = entry.Image?.LogicalW ?? 0,
            LogicalH = entry.Image?.LogicalH ?? 0,
        };
        if (entry.Type != EntryType.Spritesheet)
        {
            entry.Image = null;
            entry.Type = EntryType.Spritesheet;
        }
        sheet.Frames.Clear();
        sheet.Frames.AddRange(copy);
    }

    // How many frames reach past a w x h image (right or bottom edge). Imports do not refuse them;
    // they report the count so a table meant for another image is noticed.
    public static int CountFramesOutOfBounds(List<Frame> frames, int w, int h)
    {
        int n = 0;
        foreach (var f in frames)
        {
            if (f.X + f.W > w || f.Y + f.H > h)
            {
                n++;
            }
        }
        return n;
    }

    // The status suffix for CountFramesOutOfBounds: "" when every frame fits.
    public static string OutOfBoundsNote(List<Frame> frames, int w, int h)
    {
        int n = CountFramesOutOfBounds(frames, w, h);
        return n == 0 ? "" : $" {n} frame{(n == 1 ? " lies" : "s lie")} outside the {w}x{h} image.";
    }

    private static int JsonInt(System.Text.Json.JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number && v.TryGetInt32(out int i) ? i : 0;

    // Parses a frame table (accepts {"frames":[...]} or a bare [...] array). Values are clamped to the
    // field ranges; a missing or non-integer field reads as 0. Nothing is changed by parsing, so a
    // caller can refuse a bad file before it touches the archive.
    public static (bool Ok, string Msg, List<Frame>? Frames) Parse(string json)
    {
        var parsed = new List<Frame>();
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var arr = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array ? doc.RootElement
                : doc.RootElement.TryGetProperty("frames", out var fr) ? fr : default;
            if (arr.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                return (false, "JSON has no 'frames' array.", null);
            }
            foreach (var el in arr.EnumerateArray())
            {
                parsed.Add(new Frame
                {
                    X = (ushort)System.Math.Clamp(JsonInt(el, "x"), 0, 65535),
                    Y = (ushort)System.Math.Clamp(JsonInt(el, "y"), 0, 65535),
                    W = (ushort)System.Math.Clamp(JsonInt(el, "w"), 0, 65535),
                    H = (ushort)System.Math.Clamp(JsonInt(el, "h"), 0, 65535),
                    PivotX = (short)System.Math.Clamp(JsonInt(el, "pivotX"), -32768, 32767),
                    PivotY = (short)System.Math.Clamp(JsonInt(el, "pivotY"), -32768, 32767),
                });
            }
        }
        catch (System.Exception ex) { return (false, $"invalid frame JSON: {ex.Message}", null); }
        return (true, $"{parsed.Count} frame{(parsed.Count == 1 ? "" : "s")}", parsed);
    }
}
