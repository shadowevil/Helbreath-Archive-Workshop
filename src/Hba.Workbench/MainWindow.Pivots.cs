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

    // Detects frame rectangles from the entry's pixels (see SheetMath.DetectRectangles) and installs them,
    // promoting a plain image to a spritesheet so the frames have a home (pixels unchanged). Shared
    // by the context menu and the auto_rectangle automation tool. Returns (ok, message).
    private (bool Ok, string Msg) ApplyAutoRectangle(Entry entry, OpenArchive owner)
    {
        if (ExtractBusy(owner) is { } busy)
        {
            return (false, busy);
        }
        if (entry.Type is not (EntryType.Image or EntryType.Spritesheet) || !IsExtractableImage(entry, out int w, out int h))
        {
            return (false, "Auto rectangle needs an image entry with viewable pixels.");
        }

        if (!TryReadPayload(entry, out byte[] raw, out string readError))
        {
            return (false, readError);
        }

        PushUndoFor(entry, false);
        // Skip pixels already covered by existing frames so re-running only finds NEW regions.
        var frames = SheetMath.DetectRectangles(raw, w, h, entry.Sheet?.Frames);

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
        if (ExtractBusy(owner) is { } busy)
        {
            return (false, busy);
        }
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
        if (ExtractBusy(owner) is { } busy)
        {
            return (false, busy);
        }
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
            f.PivotY = SheetMath.ClampPivot(System.Math.Round(refY - f.H * k, System.MidpointRounding.ToEven));
            if (travelX)
            {
                // Same treatment horizontally, referenced to the frame's centre column (the only
                // sensible horizontal analogue of the vertical anchor).
                double refX = x0 + (x1 - x0) * t;
                f.PivotX = SheetMath.ClampPivot(System.Math.Round(refX - f.W * 0.5, System.MidpointRounding.ToEven));
            }
            else if (mode is "centre" or "center")
            {
                f.PivotX = SheetMath.ClampPivot(-System.Math.Round(f.W / 2.0, System.MidpointRounding.ToEven));
            }
            else if (mode == "constant")
            {
                f.PivotX = SheetMath.ClampPivot(constantX!.Value);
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
}
