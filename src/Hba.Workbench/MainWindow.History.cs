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
    // --- history (undo / redo) -------------------------------------------------------

    // A restorable snapshot of an entry's editable state. Raw is shared by reference (it is only
    // ever REPLACED wholesale, never mutated in place), so frame-only edits cost no pixel copy; the
    // frame list is deep-copied because it is mutated in place.
    private sealed class EntrySnapshot
    {
        public EntryType Type;
        public byte[] Raw = System.Array.Empty<byte>();
        public ushort SheetW, SheetH, SheetLogicalW, SheetLogicalH;
        public List<Frame>? Frames;
        public ImageMeta? Image;
    }

    private sealed class EntryHistory
    {
        public readonly List<EntrySnapshot> Undo = new();
        public readonly List<EntrySnapshot> Redo = new();
        public readonly System.Diagnostics.Stopwatch Since = System.Diagnostics.Stopwatch.StartNew();
        public bool CoalesceArmed;
    }

    private static ImageMeta? CloneImageMeta(ImageMeta? im) => im is null
        ? null
        : new ImageMeta { Width = im.Width, Height = im.Height, LogicalW = im.LogicalW, LogicalH = im.LogicalH };

    private static EntrySnapshot Snapshot(Entry e) => new()
    {
        Type = e.Type,
        Raw = e.Raw,
        SheetW = e.Sheet?.SheetW ?? 0,
        SheetH = e.Sheet?.SheetH ?? 0,
        SheetLogicalW = e.Sheet?.LogicalW ?? 0,
        SheetLogicalH = e.Sheet?.LogicalH ?? 0,
        Frames = e.Sheet is { } s ? new List<Frame>(s.Frames) : null,
        Image = CloneImageMeta(e.Image),
    };

    // Records the current state of `e` for undo. `coalesce` groups a burst of rapid edits (stepper
    // spins, a drag) into one step by skipping the push when the previous one was moments ago.
    private void PushUndoFor(Entry e, bool coalesce)
    {
        if (!_history.TryGetValue(e, out var hist))
        {
            hist = new EntryHistory();
            _history[e] = hist;
        }
        if (coalesce && hist.CoalesceArmed && hist.Since.Elapsed.TotalMilliseconds < 600)
        {
            hist.Since.Restart();
            return;
        }
        hist.Undo.Add(Snapshot(e));
        if (hist.Undo.Count > UndoDepth)
        {
            hist.Undo.RemoveAt(0);
        }
        hist.Redo.Clear();
        hist.Since.Restart();
        hist.CoalesceArmed = coalesce;
    }

    private (bool Ok, string Msg) DoUndo() => Step(h => h.Undo, h => h.Redo, "Undo");

    private (bool Ok, string Msg) DoRedo() => Step(h => h.Redo, h => h.Undo, "Redo");

    // One undo/redo step: record the current state onto the opposite stack, pop the top snapshot off
    // `from`, and restore it into the current entry. `verb` names the direction ("Undo" / "Redo").
    private (bool Ok, string Msg) Step(
        Func<EntryHistory, List<EntrySnapshot>> from, Func<EntryHistory, List<EntrySnapshot>> to, string verb)
    {
        if (_currentEntry is not { } e || _activeOwner is not { } owner ||
            !_history.TryGetValue(e, out var hist) || from(hist).Count == 0)
        {
            return (false, $"Nothing to {verb.ToLowerInvariant()}.");
        }
        var stack = from(hist);
        to(hist).Add(Snapshot(e));
        var snap = stack[^1];
        stack.RemoveAt(stack.Count - 1);
        hist.CoalesceArmed = false;
        ApplyRestore(e, owner, snap);
        return (true, $"{verb}  ({stack.Count} more)");
    }

    // Restores a snapshot into the entry. Frame-only changes are applied in place (preserving the
    // live canvas' zoom/selection); a type or pixel change rebuilds the viewer.
    private void ApplyRestore(Entry e, OpenArchive owner, EntrySnapshot snap)
    {
        bool pixelsChanged = !ReferenceEquals(e.Raw, snap.Raw);
        bool typeChanged = e.Type != snap.Type;

        e.Type = snap.Type;
        e.Raw = snap.Raw;
        e.Image = CloneImageMeta(snap.Image);
        if (snap.Frames is not null)
        {
            e.Sheet ??= new SpritesheetMeta();
            e.Sheet.SheetW = snap.SheetW;
            e.Sheet.SheetH = snap.SheetH;
            e.Sheet.LogicalW = snap.SheetLogicalW;
            e.Sheet.LogicalH = snap.SheetLogicalH;
            e.Sheet.Frames.Clear();
            e.Sheet.Frames.AddRange(snap.Frames); // in place: keeps the list the canvas/editor hold
        }
        else
        {
            e.Sheet = null;
        }
        e.ContentHash = Hba.Core.Hashing.HashContent(e.Raw);

        RefreshRoot(owner);
        if (ReferenceEquals(_currentEntry, e))
        {
            if (typeChanged || pixelsChanged || e.Sheet is null)
            {
                ShowEntry(e, owner); // structural (promotion / arrange / image) -> rebuild viewer
            }
            else if (e.Sheet is { } sheet)
            {
                if (_currentCanvas is not null)
                {
                    _currentCanvas.UpdateFrames(sheet.Frames);
                    _currentCanvas.SelectedIndex = sheet.Frames.Count > 0 ? Math.Min(Math.Max(0, _currentCanvas.SelectedIndex), sheet.Frames.Count - 1) : -1;
                }
                _currentFrameEditor?.SelectFrame(_currentCanvas?.SelectedIndex ?? -1);
            }
        }
        UpdateDirty(owner);
        UpdateStatus();
    }
}
