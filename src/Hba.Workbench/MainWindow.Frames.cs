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
    // --- frame operations (combine / delete / arrange) -------------------------------

    // Combines the canvas' multi-selection (Ctrl+click) into one frame = the bounding-box union of
    // the selected frames; the union's pivot resets to (0,0). Removes the originals, appends the union.
    private void CombineFrames(Entry entry, OpenArchive owner)
    {
        var indices = _currentCanvas?.SelectedIndices.ToArray() ?? System.Array.Empty<int>();
        StatusText.Text = CombineFramesByIndices(entry, owner, indices).Msg;
    }

    // Replaces the given frames with one frame = their bounding-box union (pivot reset to 0,0).
    // Shared by the canvas Combine menu and the combine_frames automation tool.
    private (bool Ok, string Msg) CombineFramesByIndices(Entry entry, OpenArchive owner, IReadOnlyList<int> indices)
    {
        if (ExtractBusy(owner) is { } busy)
        {
            return (false, busy);
        }
        if (entry.Sheet is not { } sheet)
        {
            return (false, "Combine needs a spritesheet entry.");
        }
        var sel = indices.Where(i => i >= 0 && i < sheet.Frames.Count).Distinct().OrderBy(i => i).ToList();
        if (sel.Count < 2)
        {
            return (false, "Select two or more frames to combine (Ctrl+click on the canvas).");
        }
        PushUndoFor(entry, false);
        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        foreach (int i in sel)
        {
            var f = sheet.Frames[i];
            minX = Math.Min(minX, f.X); minY = Math.Min(minY, f.Y);
            maxX = Math.Max(maxX, f.X + f.W); maxY = Math.Max(maxY, f.Y + f.H);
        }
        for (int k = sel.Count - 1; k >= 0; k--)
        {
            sheet.Frames.RemoveAt(sel[k]);
        }
        sheet.Frames.Add(new Frame { X = (ushort)minX, Y = (ushort)minY, W = (ushort)(maxX - minX), H = (ushort)(maxY - minY) });
        RefreshFramesView(entry, owner, sheet.Frames.Count - 1);
        return (true, $"Combined {sel.Count} frames into one.");
    }

    // Deletes one frame. Shared core (used by the tree/canvas menus and the remove_frame tool) plus a
    // thin UI wrapper that surfaces the result in the status bar.
    private (bool Ok, string Msg) DeleteFrameCore(Entry entry, OpenArchive owner, int index)
    {
        if (ExtractBusy(owner) is { } busy)
        {
            return (false, busy);
        }
        if (entry.Sheet is not { } sheet || index < 0 || index >= sheet.Frames.Count)
        {
            return (false, $"frame index {index} out of range.");
        }
        PushUndoFor(entry, false);
        sheet.Frames.RemoveAt(index);
        int sel = sheet.Frames.Count == 0 ? -1 : Math.Min(index, sheet.Frames.Count - 1);
        RefreshFramesView(entry, owner, sel);
        return (true, $"Deleted frame {index}.");
    }

    private void DeleteFrame(Entry entry, OpenArchive owner, int index) =>
        StatusText.Text = DeleteFrameCore(entry, owner, index).Msg;

    // Centers one frame's pivot. Shared core (tree/canvas menus + center_pivot tool) plus a UI wrapper.
    private (bool Ok, string Msg) CenterPivotFrameCore(Entry entry, OpenArchive owner, int index)
    {
        if (ExtractBusy(owner) is { } busy)
        {
            return (false, busy);
        }
        if (entry.Sheet is not { } sheet || index < 0 || index >= sheet.Frames.Count)
        {
            return (false, $"frame index {index} out of range.");
        }
        PushUndoFor(entry, false);
        var f = sheet.Frames[index];
        (f.PivotX, f.PivotY) = FrameEditorView.CenteredPivot(f);
        sheet.Frames[index] = f;
        RefreshFramesInPlace(entry, owner, index);
        return (true, $"Centered pivot of frame {index}.");
    }

    private void CenterPivotFrame(Entry entry, OpenArchive owner, int index) =>
        StatusText.Text = CenterPivotFrameCore(entry, owner, index).Msg;

    // Reorders a frame: moves the frame at `from` to index `to` within its sheet. The basis for
    // Move up (to = from-1), Move down (to = from+1), Set index, drag-drop, and the move_frame tool.
    private (bool Ok, string Msg) MoveFrameCore(Entry entry, OpenArchive owner, int from, int to)
    {
        if (ExtractBusy(owner) is { } busy)
        {
            return (false, busy);
        }
        if (entry.Sheet is not { } sheet)
        {
            return (false, "Move needs a spritesheet entry.");
        }
        int n = sheet.Frames.Count;
        if (from < 0 || from >= n)
        {
            return (false, $"frame index {from} out of range (0..{n - 1}).");
        }
        to = Math.Clamp(to, 0, n - 1);
        if (to == from)
        {
            return (true, $"Frame {from} is already at index {to}.");
        }
        PushUndoFor(entry, false);
        var f = sheet.Frames[from];
        sheet.Frames.RemoveAt(from);
        sheet.Frames.Insert(to, f);
        RefreshFramesView(entry, owner, to); // reselect the frame at its new index
        return (true, $"Moved frame {from} -> {to}.");
    }

    private void MoveFrame(Entry entry, OpenArchive owner, int from, int to) =>
        StatusText.Text = MoveFrameCore(entry, owner, from, to).Msg;

    private async void SetFrameIndex(Entry entry, OpenArchive owner, int from)
    {
        int n = entry.Sheet?.Frames.Count ?? 0;
        string? input = await InputDialog.Show(this, "Set frame index", $"New index (0..{n - 1}):", from.ToString());
        if (!string.IsNullOrWhiteSpace(input) && int.TryParse(input.Trim(), out int to))
        {
            MoveFrame(entry, owner, from, to);
        }
    }

    // --- per-frame image + frame-table I/O -------------------------------------------

    private (bool Ok, string Msg) ExtractFrameCore(Entry entry, int index, string destFile, string? format)
    {
        if (entry.Sheet is not { } sheet || index < 0 || index >= sheet.Frames.Count)
        {
            return (false, $"frame index {index} out of range.");
        }
        if (!IsExtractableImage(entry, out int w, out int h))
        {
            return (false, "this sheet has no viewable pixel data.");
        }
        var f = sheet.Frames[index];
        if (f.W == 0 || f.H == 0)
        {
            return (false, $"frame {index} has zero size.");
        }
        string fmt = destFile.EndsWith(".webp", System.StringComparison.OrdinalIgnoreCase) ? "webp"
            : destFile.EndsWith(".png", System.StringComparison.OrdinalIgnoreCase) ? "png"
            : BitmapUtil.NormalizeImageFormat(format ?? _settings.ExtractImageFormat);
        try
        {
            byte[] encoded = BitmapUtil.EncodeRgba(SheetMath.CropFrameRgba(entry.Raw, w, h, f), f.W, f.H, fmt);
            System.IO.File.WriteAllBytes(destFile, encoded);
        }
        catch (System.Exception ex) { return (false, $"extract failed: {ex.Message}"); }
        return (true, $"Extracted frame {index} ({f.W}x{f.H}) as {fmt.ToUpperInvariant()} to {destFile}.");
    }

    private (bool Ok, string Msg) ReplaceFrameCore(Entry entry, OpenArchive owner, int index, byte[] imageBytes)
    {
        if (ExtractBusy(owner) is { } busy)
        {
            return (false, busy);
        }
        if (entry.Sheet is not { } sheet || index < 0 || index >= sheet.Frames.Count)
        {
            return (false, $"frame index {index} out of range.");
        }
        if (!IsExtractableImage(entry, out int w, out int h))
        {
            return (false, "this sheet has no viewable pixel data.");
        }
        var f = sheet.Frames[index];
        byte[] rgba; int iw, ih;
        try { (rgba, iw, ih) = BitmapUtil.DecodeRgba(imageBytes); }
        catch (System.Exception ex) { return (false, $"could not decode image: {ex.Message}"); }
        if (iw != f.W || ih != f.H)
        {
            return (false, $"image is {iw}x{ih} but frame {index} is {f.W}x{f.H} - the replacement must match the frame size exactly.");
        }
        if (!TryReadPayload(entry, out byte[] sheetRgba, out string readError))
        {
            return (false, readError);
        }
        PushUndoFor(entry, false, sheetRgba); // the step keeps the pixels being replaced
        entry.Raw = SheetMath.SheetWithFrameReplaced(sheetRgba, w, h, f, rgba);
        entry.ContentHash = Hba.Core.Hashing.HashContent(entry.Raw);
        MarkDirty(owner);
        if (ReferenceEquals(_currentEntry, entry))
        {
            ShowEntry(entry, owner); // pixels changed -> rebuild the viewer
        }
        return (true, $"Replaced frame {index} ({f.W}x{f.H}).");
    }

    // The frame table as pretty JSON: sheet dims plus every frame's index/x/y/w/h/pivot. The index is
    // redundant with array position but keeps this shape interchangeable with get_frames, so a script
    // written against one does not break on the other; the importer ignores it.
    private static string FramesToJson(SpritesheetMeta sheet)
    {
        int i = 0;
        return System.Text.Json.JsonSerializer.Serialize(new
        {
            sheetW = (int)sheet.SheetW,
            sheetH = (int)sheet.SheetH,
            frames = sheet.Frames.ConvertAll(f => new { index = i++, x = (int)f.X, y = (int)f.Y, w = (int)f.W, h = (int)f.H, pivotX = (int)f.PivotX, pivotY = (int)f.PivotY }),
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    }

    private static int JsonInt(System.Text.Json.JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number && v.TryGetInt32(out int i) ? i : 0;

    // Replaces the sheet's frame table from JSON (accepts {"frames":[...]} or a bare [...] array). A
    // plain image (or a sheet with no frames) is fine - importing is how you give it frames.
    private (bool Ok, string Msg) ImportFramesJsonCore(Entry entry, OpenArchive owner, string json)
    {
        if (ExtractBusy(owner) is { } busy)
        {
            return (false, busy);
        }
        if (entry.Type is not (EntryType.Image or EntryType.Spritesheet) || !IsExtractableImage(entry, out int w, out int h))
        {
            return (false, "importing frames needs an image or spritesheet entry with viewable pixels.");
        }
        var parsed = new List<Frame>();
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var arr = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array ? doc.RootElement
                : doc.RootElement.TryGetProperty("frames", out var fr) ? fr : default;
            if (arr.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                return (false, "JSON has no 'frames' array.");
            }
            foreach (var el in arr.EnumerateArray())
            {
                parsed.Add(new Frame
                {
                    X = (ushort)Math.Clamp(JsonInt(el, "x"), 0, 65535),
                    Y = (ushort)Math.Clamp(JsonInt(el, "y"), 0, 65535),
                    W = (ushort)Math.Clamp(JsonInt(el, "w"), 0, 65535),
                    H = (ushort)Math.Clamp(JsonInt(el, "h"), 0, 65535),
                    PivotX = (short)Math.Clamp(JsonInt(el, "pivotX"), -32768, 32767),
                    PivotY = (short)Math.Clamp(JsonInt(el, "pivotY"), -32768, 32767),
                });
            }
        }
        catch (System.Exception ex) { return (false, $"invalid frame JSON: {ex.Message}"); }
        PushUndoFor(entry, false);
        // Promote a plain image to a spritesheet so the imported frames have a home (pixels unchanged).
        bool promoted = entry.Sheet is null;
        var sheet = entry.Sheet ??= new SpritesheetMeta
        {
            SheetW = (ushort)w,
            SheetH = (ushort)h,
            LogicalW = entry.Image?.LogicalW ?? 0,
            LogicalH = entry.Image?.LogicalH ?? 0,
        };
        if (promoted)
        {
            entry.Image = null;
            entry.Type = EntryType.Spritesheet;
        }
        sheet.Frames.Clear();
        sheet.Frames.AddRange(parsed);
        if (promoted)
        {
            // The type + tree structure changed, so rebuild the tree and, if on screen, the viewer (to
            // bring up the frame editor over the imported frames). Otherwise an in-place refresh suffices.
            MarkDirty(owner);
            RefreshRoot(owner);
            if (ReferenceEquals(_currentEntry, entry)) { ShowEntry(entry, owner); }
        }
        else
        {
            RefreshFramesView(entry, owner, parsed.Count > 0 ? 0 : -1);
        }
        return (true, $"Imported {parsed.Count} frame{(parsed.Count == 1 ? "" : "s")} from JSON{(promoted ? " (promoted to spritesheet)" : "")}.");
    }

    private async void ExtractFrame(Entry entry, OpenArchive owner, int index)
    {
        if (entry.Sheet is not { } sheet || index < 0 || index >= sheet.Frames.Count)
        {
            return;
        }
        string preferred = BitmapUtil.NormalizeImageFormat(_settings.ExtractImageFormat);
        var choices = new List<FilePickerFileType>
        {
            new("PNG image") { Patterns = new[] { "*.png" } },
            new("WebP image") { Patterns = new[] { "*.webp" } },
        };
        if (preferred == "webp") { (choices[0], choices[1]) = (choices[1], choices[0]); }
        int slash = entry.Path.LastIndexOf('/');
        string baseName = slash >= 0 ? entry.Path[(slash + 1)..] : entry.Path;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = $"Extract frame {index}",
            SuggestedFileName = $"{baseName}_{index:D2}.{preferred}",
            FileTypeChoices = choices,
            DefaultExtension = preferred,
        });
        if (file is not null)
        {
            StatusText.Text = ExtractFrameCore(entry, index, file.Path.LocalPath, null).Msg;
        }
    }

    private async void ReplaceFrame(Entry entry, OpenArchive owner, int index)
    {
        if (entry.Sheet is not { } sheet || index < 0 || index >= sheet.Frames.Count)
        {
            return;
        }
        var f = sheet.Frames[index];
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Replace frame {index}  (image must be {f.W}x{f.H})",
            AllowMultiple = false,
        });
        if (files.Count == 0)
        {
            return;
        }
        byte[] bytes = await System.IO.File.ReadAllBytesAsync(files[0].Path.LocalPath);
        StatusText.Text = ReplaceFrameCore(entry, owner, index, bytes).Msg;
    }

    private async void ExportFramesJson(TreeNode node)
    {
        if (node.Entry is not { Sheet: { } sheet } entry)
        {
            return;
        }
        int slash = entry.Path.LastIndexOf('/');
        string baseName = slash >= 0 ? entry.Path[(slash + 1)..] : entry.Path;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export frame data (JSON)",
            SuggestedFileName = $"{baseName}.frames.json",
            DefaultExtension = "json",
            FileTypeChoices = new[] { new FilePickerFileType("JSON") { Patterns = new[] { "*.json" } } },
        });
        if (file is null)
        {
            return;
        }
        try
        {
            await System.IO.File.WriteAllTextAsync(file.Path.LocalPath, FramesToJson(sheet));
            StatusText.Text = $"Exported {sheet.Frames.Count} frames to {file.Path.LocalPath}";
        }
        catch (System.Exception ex) { StatusText.Text = $"Export failed: {ex.Message}"; }
    }

    private async void ImportFramesJson(TreeNode node)
    {
        if (node.Owner is not { } owner || node.Entry is not { } entry)
        {
            return; // ImportFramesJsonCore validates the entry has viewable pixels
        }
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import frame data (JSON)",
            AllowMultiple = false,
            FileTypeFilter = new[] { new FilePickerFileType("JSON") { Patterns = new[] { "*.json" } }, FilePickerFileTypes.All },
        });
        if (files.Count == 0)
        {
            return;
        }
        string json = await System.IO.File.ReadAllTextAsync(files[0].Path.LocalPath);
        StatusText.Text = ImportFramesJsonCore(entry, owner, json).Msg;
    }

    // Builds the reorder items (Move up / Move down / Set index) for a single frame's context menu.
    private void AddFrameMoveItems(ItemCollection items, Entry entry, OpenArchive owner, int index)
    {
        int count = entry.Sheet?.Frames.Count ?? 0;
        var up = Mi("Move up", () => MoveFrame(entry, owner, index, index - 1));
        up.IsEnabled = index > 0;
        var down = Mi("Move down", () => MoveFrame(entry, owner, index, index + 1));
        down.IsEnabled = index < count - 1;
        items.Add(up);
        items.Add(down);
        items.Add(Mi("Set index...", () => SetFrameIndex(entry, owner, index)));
    }

    // The full single-frame context menu (shared by the tree frame node and the canvas): extract /
    // replace pixels, reorder, center pivot, delete.
    private void AddSingleFrameItems(ItemCollection items, Entry entry, OpenArchive owner, int index)
    {
        items.Add(Mi("Extract frame...", () => ExtractFrame(entry, owner, index)));
        items.Add(Mi("Replace frame...", () => ReplaceFrame(entry, owner, index)));
        items.Add(new Separator());
        AddFrameMoveItems(items, entry, owner, index);
        items.Add(new Separator());
        items.Add(Mi("Center pivot", () => CenterPivotFrame(entry, owner, index)));
        items.Add(MiDanger("Delete", () => DeleteFrame(entry, owner, index)));
    }

    private async void DeleteAllFrames(Entry entry, OpenArchive owner)
    {
        if (entry.Sheet is not { Frames.Count: > 0 } sheet)
        {
            StatusText.Text = "No frames to delete.";
            return;
        }
        int n = sheet.Frames.Count;
        if (!await ConfirmDialog.Ask(this, "Delete all frames",
                $"Delete all {n} frames from \"{entry.Path}\"? The image is kept - only the frame rectangles are removed.", "Delete all"))
        {
            return;
        }
        StatusText.Text = DeleteAllFramesCore(entry, owner).Msg;
    }

    // Confirm-less clear (Full-mode automation is already authorized). Shared by the UI's
    // confirmed delete and the delete_all_frames tool.
    private (bool Ok, string Msg) DeleteAllFramesCore(Entry entry, OpenArchive owner)
    {
        if (ExtractBusy(owner) is { } busy)
        {
            return (false, busy);
        }
        if (entry.Sheet is not { Frames.Count: > 0 } sheet)
        {
            return (false, "No frames to delete.");
        }
        int n = sheet.Frames.Count;
        PushUndoFor(entry, false);
        sheet.Frames.Clear();
        RefreshFramesView(entry, owner, -1);
        return (true, $"Deleted all {n} frames.");
    }

    // Opens the arrange/compact dialog and, on OK, repacks the sheet in place: crops to the frames
    // and lays them out per the chosen options, replacing the pixels + frame table.
    private async void ArrangeFramesCore(Entry entry, OpenArchive owner)
    {
        if (entry is not { Type: EntryType.Spritesheet, Sheet.Frames.Count: > 0 } || !IsExtractableImage(entry, out int w, out int h))
        {
            StatusText.Text = "Arrange needs a spritesheet with frames and viewable pixels.";
            return;
        }
        if (ExtractBusy(owner) is not null)
        {
            return;
        }
        if (!TryReadPayload(entry, out byte[] raw, out string readError))
        {
            StatusText.Text = readError;
            return;
        }
        byte[] hashBefore = (byte[])entry.ContentHash.Clone();
        var framesBefore = new List<Frame>(entry.Sheet!.Frames);
        var result = await ArrangeDialog.Show(this, raw, w, h, entry.Sheet!.Frames);
        if (result is null)
        {
            return;
        }
        // The dialog packed the pixels and frame table it was shown: apply only if they are still the
        // sheet's, and the sheet is still in an open archive.
        string? stale =
            !_open.Contains(owner) || !HoldsEntry(owner, entry) ? $"{owner.BaseName} was closed or {entry.Path} removed"
            : !entry.ContentHash.AsSpan().SequenceEqual(hashBefore) ? $"the pixels of {entry.Path} changed"
            : entry.Sheet is not { } now || !now.Frames.SequenceEqual(framesBefore) ? $"the frame table of {entry.Path} changed"
            : null;
        if (stale is not null)
        {
            StatusText.Text = $"Arrange not applied: {stale} while the dialog was open.";
            return;
        }
        StatusText.Text = ApplyArrangeResult(entry, owner, result, raw).Msg;
    }

    // Applies a packed result to the sheet in place (new pixels + size + frame table). Shared by
    // the arrange dialog's Apply and the arrange_frames tool. `before` is the payload the result was
    // packed from, when the caller holds it: the undo step keeps it (it is read here otherwise), so
    // undo works even if the entry was unloaded meanwhile (an auto-save during the dialog).
    private (bool Ok, string Msg) ApplyArrangeResult(Entry entry, OpenArchive owner, ArrangeResult result, byte[]? before = null)
    {
        if (entry.Sheet is not { } sheet)
        {
            return (false, "Arrange needs a spritesheet entry.");
        }
        if (ExtractBusy(owner) is { } busy)
        {
            return (false, busy);
        }
        if (before is null && TryReadPayload(entry, out byte[] read, out _))
        {
            before = read;
        }
        PushUndoFor(entry, false, before);
        entry.Raw = result.Rgba;
        entry.ContentHash = Hba.Core.Hashing.HashContent(entry.Raw);
        LogicalSize.Resize(sheet, result.Width, result.Height); // the logical size follows the atlas (WB-0026)
        sheet.Frames.Clear();
        sheet.Frames.AddRange(result.Frames);
        MarkDirty(owner);
        RefreshRoot(owner);
        if (ReferenceEquals(_currentEntry, entry))
        {
            ShowEntry(entry, owner); // pixels changed -> rebuild the viewer
        }
        return (true, $"Arranged {result.Frames.Count} frames into {result.Width}x{result.Height}.");
    }

    // Node-menu wrappers (unpack the entry + owner from the tree node via OnEntryNode).
    private void ArrangeFrames(TreeNode node) => OnEntryNode(node, ArrangeFramesCore);

    private void DeleteAllFramesNode(TreeNode node) => OnEntryNode(node, DeleteAllFrames);

    // Shared refresh after a frame-count change on the current sheet: rebuild the tree's frame
    // children, then update the live canvas + editor panel and mark the archive dirty.
    private void RefreshFramesView(Entry entry, OpenArchive owner, int selectIndex)
    {
        MarkDirty(owner);
        RefreshRoot(owner);
        if (ReferenceEquals(_currentEntry, entry) && entry.Sheet is { } sheet)
        {
            if (_currentCanvas is not null)
            {
                _currentCanvas.UpdateFrames(sheet.Frames);
                _currentCanvas.SelectedIndex = selectIndex;
            }
            _currentFrameEditor?.SelectFrame(selectIndex);
        }
        _animationWindow?.RefreshFrames(); // keep an open playback window in sync with the frame edit
    }

    // Refresh after an in-place frame edit (pivots/attributes, NO count change): mark dirty and, if
    // the entry is on screen, push the mutated frames to the canvas + reselect - WITHOUT rebuilding
    // the tree (the frame nodes are unchanged), unlike RefreshFramesView.
    private void RefreshFramesInPlace(Entry entry, OpenArchive owner, int selectIndex)
    {
        MarkDirty(owner);
        if (ReferenceEquals(_currentEntry, entry) && entry.Sheet is { } sheet)
        {
            _currentCanvas?.UpdateFrames(sheet.Frames);
            _currentFrameEditor?.SelectFrame(selectIndex);
        }
        _animationWindow?.RefreshFrames(); // keep an open playback window in sync with the pivot edit
    }

    // Builds and opens the canvas right-click menu: Combine (for a 2+ multi-selection) plus
    // Center pivot / Delete for the frame under the cursor.
    private void OpenCanvasContextMenu(Entry entry, OpenArchive owner, int frameUnderCursor)
    {
        if (_currentCanvas is null || entry.Sheet is not { } sheet)
        {
            return;
        }
        var sel = _currentCanvas.SelectedIndices;
        var menu = new ContextMenu { Placement = Avalonia.Controls.PlacementMode.Pointer };
        if (sel.Count >= 2 && frameUnderCursor >= 0 && sel.Contains(frameUnderCursor))
        {
            menu.Items.Add(Mi($"Combine {sel.Count} frames", () => CombineFrames(entry, owner)));
            menu.Items.Add(new Separator());
        }
        int target = frameUnderCursor >= 0 ? frameUnderCursor : _currentCanvas.SelectedIndex;
        if (target >= 0 && target < sheet.Frames.Count)
        {
            AddSingleFrameItems(menu.Items, entry, owner, target);
        }
        if (menu.Items.Count > 0)
        {
            menu.Open(_currentCanvas);
        }
    }
}
