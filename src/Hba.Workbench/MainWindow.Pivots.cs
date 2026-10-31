using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Hba.Core;

namespace Hba.Workbench;

public partial class MainWindow
{
    // --- image analysis --------------------------------------------------------------

    // Auto-detects frame rectangles from an image's pixels: every group of touching (8-connected)
    // non-transparent pixels gets a tight bounding box, then any boxes that overlap are fused into
    // one enclosing box. A plain image is promoted to a spritesheet so the detected frames have a
    // home (its pixels are untouched); a spritesheet's frames are replaced with the detection.
    // Unpacks a tree node's entry + owner (both are nullable on a node) and runs an op on them; the
    // shared guard for every entry-level context-menu action.
    private static void OnEntryNode(TreeNode node, Action<Entry, OpenArchive> op)
    {
        if (node.Owner is { } owner && node.Entry is { } entry)
        {
            op(entry, owner);
        }
    }

    private void AutoRectangle(TreeNode node) =>
        OnEntryNode(node, (e, o) => StatusText.Text = ApplyAutoRectangle(e, o).Msg);

    // Detects frame rectangles from the entry's pixels (see DetectRectangles) and installs them,
    // promoting a plain image to a spritesheet so the frames have a home (pixels unchanged). Shared
    // by the context menu and the auto_rectangle automation tool. Returns (ok, message).
    private (bool Ok, string Msg) ApplyAutoRectangle(Entry entry, OpenArchive owner)
    {
        if (entry.Type is not (EntryType.Image or EntryType.Spritesheet) || !IsExtractableImage(entry, out int w, out int h))
        {
            return (false, "Auto rectangle needs an image entry with viewable pixels.");
        }

        PushUndoFor(entry, false);
        // Skip pixels already covered by existing frames so re-running only finds NEW regions.
        var frames = DetectRectangles(entry.Raw, w, h, entry.Sheet?.Frames);

        if (entry.Type == EntryType.Image)
        {
            // Rectangles live on a spritesheet, so promote the image in place (pixels unchanged).
            entry.Sheet = new SpritesheetMeta
            {
                SheetW = (ushort)w,
                SheetH = (ushort)h,
                LogicalW = entry.Image?.LogicalW ?? 0,
                LogicalH = entry.Image?.LogicalH ?? 0,
                Frames = frames,
            };
            entry.Image = null;
            entry.Type = EntryType.Spritesheet;
        }
        else
        {
            // Additive: keep the existing frames, append the newly detected ones.
            entry.Sheet!.Frames.AddRange(frames);
        }

        // Promotion/frame-count changes alter the tree (frame children), so refresh it and, if this
        // entry is on screen, rebuild the viewer to bring up the frame editor over the new frames.
        AfterStructuralEdit(owner);
        if (ReferenceEquals(_currentEntry, entry))
        {
            ShowEntry(entry, owner);
        }
        return (true, $"Auto rectangle: {frames.Count} new frame{(frames.Count == 1 ? "" : "s")} detected.");
    }

    // Snaps every frame's pivot to its centre (batch of the frame editor's Center Pivot). Mirrors
    // that convention: a pivot at image point p is PivotX = X - p.X, so the frame centre is (-W/2, -H/2).
    private void CenterAllPivots(TreeNode node) =>
        OnEntryNode(node, (e, o) => StatusText.Text = ApplyCenterAllPivots(e, o).Msg);

    // Snaps every frame's pivot to the frame centre (batch of the frame editor's Center Pivot, same
    // (-W/2, -H/2) convention). Shared by the context menu and the center_all_pivots automation
    // tool. Returns (ok, message).
    private (bool Ok, string Msg) ApplyCenterAllPivots(Entry entry, OpenArchive owner)
    {
        if (entry is not { Type: EntryType.Spritesheet, Sheet: { } sheet })
        {
            return (false, "Center pivot needs a spritesheet entry.");
        }
        if (sheet.Frames.Count == 0)
        {
            return (false, "No frames to center.");
        }
        PushUndoFor(entry, false);
        for (int i = 0; i < sheet.Frames.Count; i++)
        {
            var f = sheet.Frames[i];
            (f.PivotX, f.PivotY) = FrameEditorView.CenteredPivot(f);
            sheet.Frames[i] = f;
        }
        RefreshFramesInPlace(entry, owner, _currentCanvas?.SelectedIndex ?? -1);
        return (true, $"Centered pivot on {sheet.Frames.Count} frame{(sheet.Frames.Count == 1 ? "" : "s")}.");
    }

    // Spreads a multi-frame animation's pivots along a straight line, so the effect travels smoothly
    // from one point to another. This exists because the pivots ARE the motion path: the client blits
    // at dest = anchor + pivot, so authoring an effect means authoring its pivot sequence.
    //
    // The line is walked by a REFERENCE POINT on each frame (its centre, bottom or top edge), NOT by
    // the raw pivot. That distinction is the whole point: the pivot is the frame's TOP-LEFT offset, and
    // these sheets are tight crops of varying size, so lerping the pivot directly would make a taller
    // frame sit higher at the same intended position - reintroducing exactly the jitter this removes.
    //
    // Rounding matches FrameEditorView.CenteredPivot (Math.Round, half-to-even), so a frame centred by
    // this tool and one centred by center_pivot agree exactly.
    private (bool Ok, string Msg) DistributePivotsCore(Entry entry, OpenArchive owner,
        string anchor, double fromY, double toY, string horizontal, int? constantX,
        double? fromX, double? toX, string easing)
    {
        if (entry is not { Type: EntryType.Spritesheet, Sheet: { } sheet })
        {
            return (false, "distribute_pivots needs a spritesheet entry.");
        }
        int n = sheet.Frames.Count;
        if (n == 0)
        {
            return (false, "no frames to distribute.");
        }
        // k = where on the frame the reference point sits, as a fraction of its height.
        double k = anchor.ToLowerInvariant() switch
        {
            "centre" or "center" => 0.5,
            "bottom" => 1.0,
            "top" => 0.0,
            _ => -1,
        };
        if (k < 0)
        {
            return (false, $"unknown anchor '{anchor}' - use centre, bottom, or top.");
        }
        string mode = horizontal.ToLowerInvariant();
        if (mode is not ("centre" or "center" or "constant" or "keep"))
        {
            return (false, $"unknown horizontal mode '{horizontal}' - use centre, constant, or keep.");
        }
        bool travelX = fromX is not null || toX is not null;
        if (!travelX && mode == "constant" && constantX is null)
        {
            return (false, "horizontal 'constant' requires 'constantX'.");
        }
        if (!easing.Equals("linear", StringComparison.OrdinalIgnoreCase))
        {
            return (false, $"unknown easing '{easing}' - only 'linear' is supported.");
        }
        // fromX/toX drive the horizontal explicitly; a missing end defaults to the other one (so
        // passing only fromX pins X to a constant reference position rather than travelling).
        double x0 = fromX ?? toX ?? 0, x1 = toX ?? fromX ?? 0;

        PushUndoFor(entry, false);
        for (int i = 0; i < n; i++)
        {
            var f = sheet.Frames[i];
            double t = n == 1 ? 0 : (double)i / (n - 1); // linear easing
            double refY = fromY + (toY - fromY) * t;
            f.PivotY = ClampPivot(System.Math.Round(refY - f.H * k, System.MidpointRounding.ToEven));
            if (travelX)
            {
                // Same treatment horizontally, referenced to the frame's centre column (the only
                // sensible horizontal analogue of the vertical anchor).
                double refX = x0 + (x1 - x0) * t;
                f.PivotX = ClampPivot(System.Math.Round(refX - f.W * 0.5, System.MidpointRounding.ToEven));
            }
            else if (mode is "centre" or "center")
            {
                f.PivotX = ClampPivot(-System.Math.Round(f.W / 2.0, System.MidpointRounding.ToEven));
            }
            else if (mode == "constant")
            {
                f.PivotX = ClampPivot(constantX!.Value);
            }
            // "keep" leaves PivotX untouched.
            sheet.Frames[i] = f;
        }
        RefreshFramesInPlace(entry, owner, _currentCanvas?.SelectedIndex ?? -1);

        var first = sheet.Frames[0];
        var last = sheet.Frames[n - 1];
        string xNote = travelX ? $"x {x0:0.##}->{x1:0.##}" : $"horizontal {mode}";
        return (true, $"Distributed pivots over {n} frame{(n == 1 ? "" : "s")}: {anchor} anchor {fromY:0.##}->{toY:0.##}, {xNote}. " +
                      $"Frame 0 pivot ({first.PivotX},{first.PivotY}) -> frame {n - 1} pivot ({last.PivotX},{last.PivotY}).");
    }

    private static short ClampPivot(double v) => (short)System.Math.Clamp(v, -32768, 32767);

    // Groups an image's non-transparent (alpha > 0) pixels into frame rectangles. Touching pixels
    // (8-connected) form one group with a tight bounding box; any two boxes that overlap are then
    // merged into their union until none intersect. Frames come back in reading order (top-to-bottom,
    // then left-to-right). Assumes rgba is straight RGBA8, w*h*4 bytes. Pixels already covered by a
    // frame in `ignore` are skipped, so re-running only turns up regions not yet framed.
    private static List<Frame> DetectRectangles(byte[] rgba, int w, int h, IReadOnlyList<Frame>? ignore = null)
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
