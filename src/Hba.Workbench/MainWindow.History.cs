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

    // Snapshots are EntrySnapshot (window-free): metadata only while the payload is not resident.
    private sealed class EntryHistory
    {
        public readonly List<EntrySnapshot> Undo = new();
        public readonly List<EntrySnapshot> Redo = new();
        public readonly System.Diagnostics.Stopwatch Since = System.Diagnostics.Stopwatch.StartNew();
        public bool CoalesceArmed;
    }

    // Records the current state of `e` for undo. `coalesce` groups a burst of rapid edits (stepper
    // spins, a drag) into one step by skipping the push when the previous one was moments ago.
    // `payload` is the entry's current payload when the caller already holds it: every edit that
    // replaces the pixels passes the bytes it read, so its step can restore them even if the entry
    // was unloaded in the meantime (an auto-save while a dialog was open). Without it the snapshot
    // keeps the payload only when it is resident (EntrySnapshot.Take).
    private void PushUndoFor(Entry e, bool coalesce, byte[]? payload = null)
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
        hist.Undo.Add(EntrySnapshot.Take(e, payload));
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
        if (ExtractBusy(owner) is { } busy)
        {
            return (false, busy);
        }
        var stack = from(hist);
        if (!stack[^1].CanRestoreInto(e))
        {
            // A metadata-only step whose payload was replaced outside the history (Replace entry):
            // restoring it would pair old frames / sizes with the new pixels. The steps no longer
            // describe this entry, so its history is dropped.
            hist.Undo.Clear();
            hist.Redo.Clear();
            return (false, $"Nothing to {verb.ToLowerInvariant()}: {e.Path} was replaced since that step, so its undo history was cleared.");
        }
        // The opposite step records the current state, with its payload read when this restore will
        // replace it (EntrySnapshot.TakeForStep): after a save has unloaded it, a metadata-only record
        // could never be redone.
        to(hist).Add(EntrySnapshot.TakeForStep(e, stack[^1]));
        var snap = stack[^1];
        stack.RemoveAt(stack.Count - 1);
        hist.CoalesceArmed = false;
        ApplyRestore(e, owner, snap);
        return (true, $"{verb}  ({stack.Count} more)");
    }

    // Restores a snapshot into the entry. Frame-only changes are applied in place (preserving the
    // live canvas' zoom/selection); a type or pixel change rebuilds the viewer. Raw is touched only
    // when the pixels differ (EntrySnapshot.RestoreInto).
    private void ApplyRestore(Entry e, OpenArchive owner, EntrySnapshot snap)
    {
        var (pixelsChanged, typeChanged) = snap.RestoreInto(e);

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
