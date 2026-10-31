using System.Collections.Generic;
using Hba.Core;

namespace Hba.Workbench;

// Pixel and frame-table arithmetic for spritesheets, free of any window state: frame detection,
// per-frame crop / replace, and the pivot clamp. Pixels are straight RGBA8, w*h*4 bytes.
internal static class SheetMath
{
    // A pivot is stored as a signed 16-bit offset; a computed one is clamped into that range.
    public static short ClampPivot(double v) => (short)System.Math.Clamp(v, -32768, 32767);

    // Crops a frame's rectangle out of the sheet's straight-RGBA pixels into a tight W*H*4 buffer.
    public static byte[] CropFrameRgba(byte[] sheet, int sheetW, int sheetH, Frame f)
    {
        var dst = new byte[f.W * f.H * 4];
        Pixels.CopyRect(sheet, sheetW, sheetH, f.X, f.Y, dst, f.W, f.H, 0, 0, f.W, f.H);
        return dst;
    }

    // Writes a W*H*4 buffer into a copy of the sheet at the frame's position, returning the new
    // pixels (never mutates the original array - undo snapshots share it by reference).
    public static byte[] SheetWithFrameReplaced(byte[] sheet, int sheetW, int sheetH, Frame f, byte[] src)
    {
        var dst = (byte[])sheet.Clone();
        Pixels.CopyRect(src, f.W, f.H, 0, 0, dst, sheetW, sheetH, f.X, f.Y, f.W, f.H);
        return dst;
    }

    // Groups an image's non-transparent (alpha > 0) pixels into frame rectangles. Touching pixels
    // (8-connected) form one group with a tight bounding box; any two boxes that overlap are then
    // merged into their union until none intersect. Frames come back in reading order (top-to-bottom,
    // then left-to-right). Assumes rgba is straight RGBA8, w*h*4 bytes. Pixels already covered by a
    // frame in `ignore` are skipped, so re-running only turns up regions not yet framed.
    public static List<Frame> DetectRectangles(byte[] rgba, int w, int h, IReadOnlyList<Frame>? ignore = null)
    {
        // First pass: flood-fill connected components of set pixels, tracking each one's bounds.
        // Boxes are inclusive (X1/Y1 are the last set column/row).
        var boxes = new List<(int X0, int Y0, int X1, int Y1)>();
        var visited = new bool[w * h];
        if (ignore is not null)
        {
            foreach (var f in ignore)
            {
                int fx0 = System.Math.Clamp(f.X, 0, w), fy0 = System.Math.Clamp(f.Y, 0, h);
                int fx1 = System.Math.Clamp(f.X + f.W, 0, w), fy1 = System.Math.Clamp(f.Y + f.H, 0, h);
                for (int yy = fy0; yy < fy1; yy++)
                {
                    for (int xx = fx0; xx < fx1; xx++)
                    {
                        visited[yy * w + xx] = true; // pre-mark existing-frame pixels as consumed
                    }
                }
            }
        }
        var stack = new Stack<int>();
        for (int start = 0; start < visited.Length; start++)
        {
            if (visited[start] || rgba[start * 4 + 3] == 0)
            {
                continue;
            }
            int minX = w, minY = h, maxX = -1, maxY = -1;
            visited[start] = true;
            stack.Push(start);
            while (stack.Count > 0)
            {
                int p = stack.Pop();
                int px = p % w, py = p / w;
                if (px < minX) minX = px;
                if (px > maxX) maxX = px;
                if (py < minY) minY = py;
                if (py > maxY) maxY = py;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int ny = py + dy;
                    if (ny < 0 || ny >= h) continue;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = px + dx;
                        if ((dx == 0 && dy == 0) || nx < 0 || nx >= w) continue;
                        int np = ny * w + nx;
                        if (!visited[np] && rgba[np * 4 + 3] != 0)
                        {
                            visited[np] = true;
                            stack.Push(np);
                        }
                    }
                }
            }
            boxes.Add((minX, minY, maxX, maxY));
        }

        // Second pass: fuse overlapping boxes (separate groups can still share bounding-box area).
        // Each merge grows a box and can create a new overlap, so sweep until a full pass is clean.
        bool mergedAny = true;
        while (mergedAny)
        {
            mergedAny = false;
            for (int i = 0; i < boxes.Count; i++)
            {
                for (int j = i + 1; j < boxes.Count; j++)
                {
                    var a = boxes[i];
                    var b = boxes[j];
                    if (a.X0 <= b.X1 && b.X0 <= a.X1 && a.Y0 <= b.Y1 && b.Y0 <= a.Y1)
                    {
                        boxes[i] = (System.Math.Min(a.X0, b.X0), System.Math.Min(a.Y0, b.Y0),
                                    System.Math.Max(a.X1, b.X1), System.Math.Max(a.Y1, b.Y1));
                        boxes.RemoveAt(j);
                        j--; // re-test the enlarged box against the rest
                        mergedAny = true;
                    }
                }
            }
        }

        boxes.Sort((a, b) => a.Y0 != b.Y0 ? a.Y0 - b.Y0 : a.X0 - b.X0);
        var frames = new List<Frame>(boxes.Count);
        foreach (var b in boxes)
        {
            frames.Add(new Frame
            {
                X = (ushort)b.X0,
                Y = (ushort)b.Y0,
                W = (ushort)(b.X1 - b.X0 + 1),
                H = (ushort)(b.Y1 - b.Y0 + 1),
            });
        }
        return frames;
    }
}
