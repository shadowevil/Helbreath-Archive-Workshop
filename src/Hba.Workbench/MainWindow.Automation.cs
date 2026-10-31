using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Hba.Core;

namespace Hba.Workbench;

// MainWindow's implementation of the automation surface the Claude Code integration drives. The
// transport (McpServer) runs on background threads; every method here hops onto the Avalonia UI
// thread before touching window state. Covers the whole IAutomationHost surface: observe, navigate,
// and Full-level content mutation / save / delete / extract.
public partial class MainWindow : IAutomationHost
{
    private const int TextCap = 200_000; // cap decoded text returned by get_entry

    public Task<AppState> GetStateAsync() => OnUi(BuildState);

    public Task<ScreenshotResult> ScreenshotAsync(string? target) => OnUi(() => CaptureWindows(target));

    // --- observe ---------------------------------------------------------------------

    public Task<IReadOnlyList<EntryInfo>> ListEntriesAsync(string? archivePath, bool includeFrames) => OnUi(() =>
    {
        var owner = OwnerFor(archivePath);
        IReadOnlyList<EntryInfo> list = owner is null
            ? Array.Empty<EntryInfo>()
            : owner.Archive.Entries().Select(e => includeFrames ? DescribeWithFrames(e) : Describe(e)).ToList();
        return list;
    });

    public Task<EntryDetail?> GetEntryAsync(string path, bool includeText) => OnUi<EntryDetail?>(() =>
    {
        if (FindEntry(path) is not { } hit)
        {
            return null;
        }
        var e = hit.Entry;
        string? text = null;
        if (includeText && e.Type == EntryType.Data)
        {
            string s = SafeText(e.Raw);
            text = s.Length > TextCap ? s[..TextCap] + $"\n...(+{s.Length - TextCap} more chars)" : s;
        }
        IReadOnlyList<FrameInfo>? frames = e.Type == EntryType.Spritesheet && e.Sheet is { } sheet
            ? sheet.Frames.Select((f, i) => new FrameInfo(i, f.X, f.Y, f.W, f.H, f.PivotX, f.PivotY)).ToList()
            : null;
        return new EntryDetail(Describe(e), text, frames);
    });

    public Task<FramesResult> GetFramesAsync(string? path) => OnUi(() =>
    {
        // Distinguish the two failure modes so a caller can tell a typo'd path (or a manifest id that
        // shares another effect's sheet) from an entry that simply is not a spritesheet.
        Entry? e = path is null ? _currentEntry : FindEntry(path)?.Entry;
        if (e is null)
        {
            return new FramesResult(false, path is null
                ? "no entry on screen - select a spritesheet or pass 'path'."
                : $"no entry at '{path}'.", null);
        }
        if (e is not { Type: EntryType.Spritesheet, Sheet: { } sheet })
        {
            return new FramesResult(false, $"'{e.Path}' is a {e.Type} entry, not a spritesheet (no frame table).", null);
        }
        return new FramesResult(true, null, FrameTable(sheet));
    });

    private static IReadOnlyList<FrameInfo> FrameTable(SpritesheetMeta sheet) =>
        sheet.Frames.Select((f, i) => new FrameInfo(i, f.X, f.Y, f.W, f.H, f.PivotX, f.PivotY)).ToList();

    // --- navigate --------------------------------------------------------------------

    public Task<ActionResult> OpenArchiveAsync(string path, string? keyPath) => OnUiAsync<ActionResult>(async () =>
    {
        string full;
        try { full = System.IO.Path.GetFullPath(path); }
        catch (Exception ex) { return new ActionResult(false, $"bad path: {ex.Message}"); }

        // With a keyPath only that key is tried, and it joins the instance key store only if it opens
        // the archive. Without one, LoadArchive tries the stored keys. Nothing is added on failure.
        LoadOutcome outcome;
        if (!string.IsNullOrEmpty(keyPath))
        {
            var (key, err) = ReadKeyFile(keyPath);
            if (key is null)
            {
                return new ActionResult(false, err!);
            }
            outcome = await LoadArchiveAsync(full, key, keyPath);
        }
        else
        {
            outcome = await LoadArchiveAsync(full);
        }

        if (!outcome.Ok)
        {
            return new ActionResult(false, string.IsNullOrEmpty(outcome.Message) ? "could not open archive." : outcome.Message);
        }
        var owner = _open.FirstOrDefault(o => string.Equals(o.Path, full, StringComparison.OrdinalIgnoreCase));
        return new ActionResult(true, $"Opened {System.IO.Path.GetFileName(full)} ({owner?.Archive.Count ?? 0} entries).");
    });

    // Reads a 32-byte keyfile. (null, error) on a read failure or a wrong length; the bytes are never
    // echoed in a message.
    private static (byte[]? Key, string? Error) ReadKeyFile(string keyPath)
    {
        byte[] key;
        try { key = System.IO.File.ReadAllBytes(keyPath); }
        catch (Exception ex) { return (null, $"could not read key file: {ex.Message}"); }
        if (key.Length != Format.AeadKeySize)
        {
            return (null, $"keyfile must be {Format.AeadKeySize} bytes (got {key.Length}).");
        }
        return (key, null);
    }

    // --- key store -------------------------------------------------------------------

    private KeyInfo DescribeKey(StoredKey k) => new(
        k.Id, k.Name, k.Fingerprint, k.Source,
        _open.Where(o => o.KeyId == k.Id).Select(o => o.Path).ToList());

    public Task<IReadOnlyList<KeyInfo>> ListKeysAsync() => OnUi(() =>
        (IReadOnlyList<KeyInfo>)_keys.All.Select(DescribeKey).ToList());

    public Task<KeyResult> AddKeyAsync(string keyPath, string? name) => OnUi(() =>
    {
        var (bytes, err) = ReadKeyFile(keyPath);
        if (bytes is null)
        {
            return new KeyResult(false, err!);
        }
        var (key, added) = _keys.Add(bytes, name, keyPath);
        string msg = added
            ? $"Added key {key.Id} ({key.Name})."
            : $"That key is already stored as {key.Id} ({key.Name}).";
        return new KeyResult(true, msg, added, DescribeKey(key));
    });

    public Task<ActionResult> RenameKeyAsync(string id, string name) => OnUi(() =>
    {
        try
        {
            return _keys.Rename(id, name)
                ? new ActionResult(true, $"Renamed {id} to '{name.Trim()}'.")
                : new ActionResult(false, $"no key '{id}' in the key store.");
        }
        catch (ArgumentException ex)
        {
            return new ActionResult(false, ex.Message);
        }
    });

    public Task<ActionResult> RemoveKeyAsync(string id) => OnUi(() =>
    {
        var key = _keys.Find(id);
        if (key is null)
        {
            return new ActionResult(false, $"no key '{id}' in the key store.");
        }
        var users = _open.Where(o => o.KeyId == key.Id).Select(o => o.BaseName).ToList();
        _keys.Remove(key.Id);
        string msg = $"Removed key {key.Id} ({key.Name}).";
        if (users.Count > 0)
        {
            msg += $" Open archive(s) {string.Join(", ", users)} keep their own copy of the key for saving.";
        }
        return new ActionResult(true, msg);
    });

    public Task<ActionResult> CloseArchiveAsync(string path) => OnUiAsync<ActionResult>(async () =>
    {
        var owner = OwnerFor(path);
        if (owner is null)
        {
            return new ActionResult(false, $"no open archive matches '{path}'.");
        }
        if (IsDirty(owner))
        {
            return new ActionResult(false, "refusing to close: archive has unsaved changes (Observe mode will not discard).");
        }
        RemoveArchive(owner);
        await CurrentViewTask;
        return new ActionResult(true, $"Closed {owner.BaseName}.");
    });

    // Re-opens an archive from disk in place, replacing the in-memory copy - the direct way to
    // verify what a save actually wrote (Open validates the trailer + per-entry hashes).
    public Task<ActionResult> ReloadArchiveAsync(string? archivePath, bool force) => OnUiAsync<ActionResult>(async () =>
    {
        var owner = OwnerFor(archivePath);
        if (owner is null)
        {
            return new ActionResult(false, "no open archive matches that path.");
        }
        if (owner.Saving)
        {
            return new ActionResult(false, "a save of this archive is writing to disk; retry once it completes.");
        }
        if (IsDirty(owner) && !force)
        {
            return new ActionResult(false, "refusing to reload: unsaved changes would be lost (pass force:true in Full mode to discard them).");
        }
        // Reload with the archive's own key only (remember:false: a reload adds nothing to the key
        // store). Replacing the open copy (retargeting the active pointer, the viewer and the undo
        // stacks) is LoadArchive's job.
        var outcome = await LoadArchiveAsync(owner.Path, owner.Key, null, remember: false, replacing: owner);
        if (!outcome.Ok)
        {
            // The old in-memory copy is untouched on failure.
            return new ActionResult(false, $"reload failed: {outcome.Message}");
        }
        var fresh = _open.First(o => string.Equals(o.Path, owner.Path, StringComparison.OrdinalIgnoreCase));
        return new ActionResult(true, $"Reloaded {fresh.BaseName} from disk ({fresh.Archive.Count} entries).");
    });

    // Graceful app exit for automation - never taskkill the app (a kill during a save can tear the
    // file). Refuses while a save is writing; refuses on unsaved changes unless force.
    public Task<ActionResult> QuitAsync(bool force) => OnUi(() =>
    {
        if (_savesInFlight > 0)
        {
            return new ActionResult(false, "refusing to quit: a save is writing to disk. Retry once it completes (get_state shows per-archive 'saving').");
        }
        var dirty = _open.Where(IsDirty).Select(o => o.BaseName).ToList();
        if (dirty.Count > 0 && !force)
        {
            // In Observe neither remedy is actually reachable, so do not send the caller after them.
            string remedy = _integration?.Mode == IntegrationMode.Full
                ? "save_archive first, or pass force:true to discard them."
                : "saving and force:true both require Full mode; switch mode in the app (Tools > Claude Code Integration) or close the window by hand.";
            return new ActionResult(false, $"refusing to quit: unsaved changes in {string.Join(", ", dirty)}. {remedy}");
        }
        // Only a forced quit may bypass the on-close dirty prompt. Without force, edits arriving
        // during the grace window below must still block the close rather than be discarded.
        _forceClose = force;
        // Answer first, close second: the response must leave the HTTP server before Close() tears
        // the app (and the server) down. Re-check at fire time - the app is still live until then.
        DispatcherTimer.RunOnce(() =>
        {
            if (!force && (_savesInFlight > 0 || _open.Any(IsDirty)))
            {
                StatusText.Text = "Quit cancelled: the workspace changed after the quit request.";
                return;
            }
            Close();
        }, TimeSpan.FromMilliseconds(400));
        return new ActionResult(true, dirty.Count > 0
            ? $"Quitting; discarding unsaved changes in {string.Join(", ", dirty)}."
            : "Quitting.");
    });

    public Task<ActionResult> SelectEntryAsync(string path) => OnUiAsync<ActionResult>(async () =>
    {
        var node = FindEntryNode(path);
        if (node is null)
        {
            return new ActionResult(false, $"no entry found at '{path}'.");
        }
        Explorer.SelectedItem = node; // drives OnEntrySelected -> ShowEntry, exactly like a click
        await CurrentViewTask; // return only once the view is built (decode may be off-thread)
        return new ActionResult(true, $"Selected {path}.");
    });

    public Task<ActionResult> SelectFrameAsync(int index) => OnUi(() =>
    {
        if (_currentFrameEditor is null)
        {
            return new ActionResult(false, "select a spritesheet entry first.");
        }
        if (_currentEntry?.Sheet is not { } sheet || index < 0 || index >= sheet.Frames.Count)
        {
            return new ActionResult(false, $"frame index out of range (0..{(_currentEntry?.Sheet?.Frames.Count ?? 0) - 1}).");
        }
        _currentFrameEditor.SelectFrame(index);
        return new ActionResult(true, $"Selected frame {index}.");
    });

    public Task<IReadOnlyList<int>?> GetSelectionAsync() => OnUi<IReadOnlyList<int>?>(() =>
        _currentCanvas is { } c ? c.SelectedIndices.OrderBy(i => i).ToList() : null);

    public Task<ActionResult> SelectFramesAsync(int[] indices) => OnUi(() =>
    {
        if (_currentCanvas is null || _currentEntry is not { Type: EntryType.Spritesheet, Sheet: { } sheet })
        {
            return new ActionResult(false, "select a spritesheet entry first.");
        }
        var valid = (indices ?? Array.Empty<int>()).Where(i => i >= 0 && i < sheet.Frames.Count).ToArray();
        _currentCanvas.SetSelection(valid);
        var now = _currentCanvas.SelectedIndices.OrderBy(i => i).ToList();
        return new ActionResult(true, $"Selected {now.Count} frame(s): [{string.Join(", ", now)}].");
    });

    public Task<ActionResult> SetThemeAsync(string mode) => OnUi(() =>
    {
        if (mode is not ("System" or "Light" or "Dark"))
        {
            return new ActionResult(false, "theme must be System, Light, or Dark.");
        }
        ApplyTheme(mode, persist: true);
        return new ActionResult(true, $"Theme set to {mode}.");
    });

    public Task<ActionResult> SetBackdropAsync(string mode) => OnUi(() =>
    {
        int i = IndexOfBackdrop(mode);
        if (i < 0)
        {
            return new ActionResult(false, "backdrop must be Dark, Light, or Grey.");
        }
        _currentCanvas?.SetBackdrop(i);
        _settings.CanvasBackdrop = mode;
        _settings.Save();
        return new ActionResult(true, $"Backdrop set to {mode}.");
    });

    public Task<ActionResult> ViewAnimationAsync(string? backdrop, int? speedMs, bool? play, bool? guides, bool? onion,
        bool? trail, int? referenceHeight) => OnUi(() =>
    {
        int? bd = null;
        if (backdrop is not null)
        {
            bd = IndexOfBackdrop(backdrop);
            if (bd < 0)
            {
                return new ActionResult(false, "backdrop must be Dark, Light, or Grey.");
            }
        }
        var (ok, msg) = OpenAnimation(bd);
        if (!ok)
        {
            return new ActionResult(false, msg);
        }
        if (speedMs is int s)
        {
            _animationWindow?.SetSpeedMs(s);
        }
        if (play is bool p)
        {
            _animationWindow?.SetPlaying(p);
        }
        if (guides is bool g)
        {
            _animationWindow?.SetGuides(g);
        }
        if (trail is bool tr)
        {
            _animationWindow?.SetTrail(tr);
        }
        if (referenceHeight is int rh)
        {
            _animationWindow?.SetReferenceHeight(rh);
        }
        if (onion is bool o)
        {
            _animationWindow?.SetOnion(o);
        }
        return new ActionResult(true, msg);
    });

    public Task<ActionResult> AnimationControlAsync(string action, int? speedMs, int? frame) => OnUi(() =>
    {
        if (_animationWindow is null)
        {
            return new ActionResult(false, "no animation window is open - call view_animation first.");
        }
        switch (action.ToLowerInvariant())
        {
            case "play": _animationWindow.SetPlaying(true); break;
            case "pause": _animationWindow.SetPlaying(false); break;
            case "close": _animationWindow.Close(); return new ActionResult(true, "animation closed.");
            case "next": _animationWindow.StepFrame(1); break;
            case "prev": _animationWindow.StepFrame(-1); break;
            case "first": _animationWindow.GoToFrame(0); break;
            case "last": _animationWindow.GoToFrame(_animationWindow.FrameCount - 1); break;
            case "guides_on": _animationWindow.SetGuides(true); break;
            case "guides_off": _animationWindow.SetGuides(false); break;
            case "onion_on": _animationWindow.SetOnion(true); break;
            case "onion_off": _animationWindow.SetOnion(false); break;
            case "trail_on": _animationWindow.SetTrail(true); break;
            case "trail_off": _animationWindow.SetTrail(false); break;
            case "goto":
                if (frame is null)
                {
                    return new ActionResult(false, "'goto' requires a 'frame' index.");
                }
                _animationWindow.GoToFrame(frame.Value);
                break;
            default:
                return new ActionResult(false, $"unknown action '{action}' - use play, pause, next, prev, first, last, goto, guides_on, guides_off, onion_on, onion_off, trail_on, trail_off, or close.");
        }
        if (speedMs is int s)
        {
            _animationWindow.SetSpeedMs(s);
        }
        return new ActionResult(true, $"animation {action} -> frame {_animationWindow.CurrentFrame + 1}/{_animationWindow.FrameCount}");
    });

    // --- lookup helpers --------------------------------------------------------------

    private OpenArchive? OwnerFor(string? archivePath)
    {
        if (string.IsNullOrEmpty(archivePath))
        {
            // Belt and braces: never hand back an archive that is no longer in the workspace. A
            // detached owner still answers reads and accepts edits, but no save will ever serialise
            // it - which reads as "the tool said ok and nothing happened".
            return _activeOwner is { } a && _open.Contains(a) ? a : _open.FirstOrDefault();
        }
        // open_archive stores the GetFullPath-normalised path, so the raw string a caller opened
        // with may not match it literally (forward slashes, a relative path, or an 8.3 short name
        // like C:\Users\SHADOW~1\... which normalises to the long form). Compare the normalised
        // form too, so the same string that opened an archive can also address and close it.
        string? full = null;
        try { full = System.IO.Path.GetFullPath(archivePath); }
        catch { /* not a usable path - the literal/base-name comparisons below still apply */ }
        return _open.FirstOrDefault(o =>
            string.Equals(o.Path, archivePath, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(o.BaseName, archivePath, StringComparison.OrdinalIgnoreCase) ||
            (full is not null && string.Equals(o.Path, full, StringComparison.OrdinalIgnoreCase)));
    }

    private (OpenArchive Owner, Entry Entry)? FindEntry(string path)
    {
        foreach (var o in _open)
        {
            if (o.Archive.Find(path) is { } e)
            {
                return (o, e);
            }
        }
        return null;
    }

    private TreeNode? FindEntryNode(string path)
    {
        foreach (var root in _roots)
        {
            if (FindEntryNodeRec(root, path) is { } n)
            {
                return n;
            }
        }
        return null;
    }

    private static TreeNode? FindEntryNodeRec(TreeNode node, string path)
    {
        if (node.Entry is not null && node.FrameIndex < 0 && node.Entry.Path == path)
        {
            return node;
        }
        foreach (var c in node.Children)
        {
            if (FindEntryNodeRec(c, path) is { } r)
            {
                return r;
            }
        }
        return null;
    }

    private static int IndexOfBackdrop(string mode) => mode switch
    {
        "Dark" => 0,
        "Light" => 1,
        "Grey" => 2,
        _ => -1,
    };

    // --- full mode: mutation ---------------------------------------------------------
    // These change archive content in memory and mark it dirty; the (slow) save stays explicit via
    // save_archive. Frame edits go through the live FrameEditorView so the canvas + panel stay in
    // sync and the correct owner is marked dirty.

    public Task<ActionResult> AddFrameAsync(int x, int y, int w, int h, int? pivotX, int? pivotY) => OnUi(() =>
    {
        if (_currentFrameEditor is null)
        {
            return new ActionResult(false, "select a spritesheet entry first.");
        }
        int idx = _currentFrameEditor.AddFrameAt(x, y, w, h, pivotX ?? 0, pivotY ?? 0);
        return new ActionResult(true, $"Added frame {idx} ({w}x{h} at {x},{y}).");
    });

    public Task<ActionResult> UpdateFrameAsync(int index, int? x, int? y, int? w, int? h, int? pivotX, int? pivotY) => OnUi(() =>
    {
        if (_currentFrameEditor is null)
        {
            return new ActionResult(false, "select a spritesheet entry first.");
        }
        return _currentFrameEditor.UpdateFrameAt(index, x, y, w, h, pivotX, pivotY)
            ? new ActionResult(true, $"Updated frame {index}.")
            : new ActionResult(false, $"frame index {index} out of range.");
    });

    // Single-frame remove / center pivot go through the same entry-addressable cores as the tree and
    // canvas menus (so the tree's frame nodes refresh too), targeting the on-screen sheet.
    public Task<ActionResult> RemoveFrameAsync(int index) =>
        WithEntry(null, "a spritesheet", (e, o) => DeleteFrameCore(e, o, index));

    public Task<ActionResult> CenterPivotAsync(int? index) => OnUi(() =>
    {
        if (ResolveEntryAndOwner(null) is not { } hit)
        {
            return new ActionResult(false, "no entry on screen - select a spritesheet.");
        }
        int i = index ?? (_currentCanvas?.SelectedIndex ?? -1);
        if (i < 0)
        {
            return new ActionResult(false, "no frame selected - pass an index.");
        }
        var (ok, msg) = CenterPivotFrameCore(hit.Entry, hit.Owner, i);
        return new ActionResult(ok, msg);
    });

    public Task<ActionResult> CenterAllPivotsAsync(string? path) =>
        WithEntry(path, "a spritesheet", ApplyCenterAllPivots);

    public Task<FramesResult> DistributePivotsAsync(string? path, string anchor, double fromY, double toY,
        string horizontal, int? constantX, double? fromX, double? toX, string easing) => OnUi(() =>
    {
        if (ResolveEntryAndOwner(path) is not { } hit)
        {
            return new FramesResult(false, path is null
                ? "no entry on screen - select a spritesheet or pass 'path'."
                : $"no entry at '{path}'.", null);
        }
        var (ok, msg) = DistributePivotsCore(hit.Entry, hit.Owner, anchor, fromY, toY, horizontal, constantX, fromX, toX, easing);
        if (!ok)
        {
            return new FramesResult(false, msg, null);
        }
        // Hand back the table this produced, so the caller can verify the motion path without a
        // follow-up get_frames.
        return new FramesResult(true, null, FrameTable(hit.Entry.Sheet!), msg);
    });

    public Task<ActionResult> AutoRectangleAsync(string? path) =>
        WithEntry(path, "an image entry", ApplyAutoRectangle);

    public Task<ActionResult> CombineFramesAsync(int[] indices, string? path) =>
        WithEntry(path, "a spritesheet", (e, o) =>
        {
            // No indices given -> combine the on-screen canvas' current multi-selection (Ctrl+click),
            // just like the right-click Combine menu.
            IReadOnlyList<int> use = indices is { Length: > 0 }
                ? indices
                : ReferenceEquals(_currentEntry, e) ? _currentCanvas?.SelectedIndices.ToArray() ?? Array.Empty<int>() : Array.Empty<int>();
            return CombineFramesByIndices(e, o, use);
        });

    public Task<ActionResult> MoveFrameAsync(int index, int to, string? path) =>
        WithEntry(path, "a spritesheet", (e, o) => MoveFrameCore(e, o, index, to));

    public Task<ActionResult> ExtractFrameAsync(int index, string destFile, string? format, string? path) =>
        WithEntry(path, "a spritesheet", (e, _) =>
        {
            // ExtractFrameCore (ui-owned) writes the file without creating folders, so the parent
            // is created here first (WB-0031) - but only after the same frame checks the core makes,
            // so a refused call (bad index, no pixels, zero-size frame) leaves no empty folder behind.
            if (e.Sheet is not { } sheet || index < 0 || index >= sheet.Frames.Count)
            {
                return (false, $"frame index {index} out of range.");
            }
            if (!IsExtractableImage(e, out int pw, out int ph))
            {
                return (false, "this sheet has no viewable pixel data.");
            }
            if (sheet.Frames[index] is { W: 0 } or { H: 0 })
            {
                return (false, $"frame {index} has zero size.");
            }
            return DestPath.PrepareFile(destFile, "destFile") is { } badDest
                ? (false, badDest)
                : ExtractFrameCore(e, index, destFile, format);
        });

    public Task<ActionResult> ReplaceFrameAsync(int index, string sourceFile, string? path) =>
        WithEntry(path, "a spritesheet", (e, o) =>
        {
            byte[] bytes;
            try { bytes = System.IO.File.ReadAllBytes(sourceFile); }
            catch (Exception ex) { return (false, $"could not read source file: {ex.Message}"); }
            return ReplaceFrameCore(e, o, index, bytes);
        });

    public Task<ActionResult> ExportFramesJsonAsync(string destFile, string? path) =>
        WithEntry(path, "a spritesheet", (e, _) =>
        {
            if (e.Sheet is not { } sheet)
            {
                return (false, "not a spritesheet entry.");
            }
            if (DestPath.PrepareFile(destFile, "destFile") is { } badDest)
            {
                return (false, badDest);
            }
            try { System.IO.File.WriteAllText(destFile, FramesToJson(sheet)); }
            catch (Exception ex) { return (false, $"export failed: {ex.Message}"); }
            return (true, $"Exported {sheet.Frames.Count} frames to {destFile}.");
        });

    public Task<ActionResult> ImportFramesJsonAsync(string? sourceFile, string? inlineJson, string? path) =>
        WithEntry(path, "an image or spritesheet", (e, o) =>
        {
            // Inline frames win when both are supplied; either one alone is enough, so a caller that
            // already has the table in hand skips the temp-file round trip entirely.
            string json;
            if (inlineJson is not null)
            {
                json = inlineJson;
            }
            else if (sourceFile is not null)
            {
                try { json = System.IO.File.ReadAllText(sourceFile); }
                catch (Exception ex) { return (false, $"could not read source file: {ex.Message}"); }
            }
            else
            {
                return (false, "pass either 'frames' (inline array) or 'sourceFilePath'.");
            }
            return ImportFramesJsonCore(e, o, json);
        });

    public Task<ActionResult> DeleteAllFramesAsync(string? path) =>
        WithEntry(path, "a spritesheet", DeleteAllFramesCore);

    public Task<ActionResult> ArrangeFramesAsync(bool tight, int? columns, int? spacing, int? margin, int? maxWidth, int? maxHeight, string? path) =>
        WithEntry(path, "a spritesheet", (entry, owner) =>
        {
            if (entry is not { Type: EntryType.Spritesheet, Sheet.Frames.Count: > 0 } || !IsExtractableImage(entry, out int w, out int h))
            {
                return (false, "arrange needs a spritesheet with frames and viewable pixels.");
            }
            int n = entry.Sheet!.Frames.Count;
            var opts = new ArrangeDialog.ArrangeOptions(
                tight,
                columns ?? Math.Min(n, Math.Max(1, (int)Math.Ceiling(Math.Sqrt(n)))),
                spacing ?? 1,
                margin ?? 0,
                maxWidth ?? Math.Clamp(w, 16, 4096),
                maxHeight ?? 4096);
            var result = ArrangeDialog.Compute(entry.Raw, w, h, entry.Sheet.Frames, opts);
            if (result is null)
            {
                return (false, "arrange produced an empty sheet.");
            }
            return ApplyArrangeResult(entry, owner, result);
        });

    public Task<ActionResult> UndoAsync() => OnUiAsync<ActionResult>(async () => { var (ok, msg) = DoUndo(); await CurrentViewTask; return new ActionResult(ok, msg); });

    public Task<ActionResult> RedoAsync() => OnUiAsync<ActionResult>(async () => { var (ok, msg) = DoRedo(); await CurrentViewTask; return new ActionResult(ok, msg); });

    // Resolves the (owner, entry) an image tool should act on: the entry at 'path' (searched across
    // open archives), or the one currently on screen when path is omitted.
    private (OpenArchive Owner, Entry Entry)? ResolveEntryAndOwner(string? path)
    {
        if (path is not null)
        {
            return FindEntry(path);
        }
        // The on-screen entry is only usable if it still belongs to a live archive - otherwise an
        // edit would land on a detached copy that no save will ever write.
        if (OwnerFor(null) is not { } o || _currentEntry is not { } e)
        {
            return null;
        }
        return ReferenceEquals(o.Archive.Find(e.Path), e) ? (o, e) : null;
    }

    // Shared shell for the entry-addressable frame tools: resolve the target (the entry at 'path', or
    // the one on screen), emit the standard not-found message, run the core op, and wrap its result.
    // 'noun' names what the tool wants when nothing is on screen.
    private Task<ActionResult> WithEntry(string? path, string noun, Func<Entry, OpenArchive, (bool Ok, string Msg)> op) => OnUiAsync<ActionResult>(async () =>
    {
        if (ResolveEntryAndOwner(path) is not { } hit)
        {
            return new ActionResult(false, path is null
                ? $"no entry on screen - select {noun} or pass 'path'."
                : $"no entry found at '{path}'.");
        }
        var (ok, msg) = op(hit.Entry, hit.Owner);
        await CurrentViewTask; // the op may have rebuilt the viewer via ShowEntry
        return new ActionResult(ok, msg);
    });

    public Task<ActionResult> SetEntryTextAsync(string path, string text) => OnUiAsync<ActionResult>(async () =>
    {
        if (FindEntry(path) is not { } hit)
        {
            return new ActionResult(false, $"no entry found at '{path}'.");
        }
        if (hit.Entry.Type != EntryType.Data)
        {
            return new ActionResult(false, "set_entry_text only applies to data/text entries.");
        }
        hit.Entry.Raw = System.Text.Encoding.UTF8.GetBytes(text);
        hit.Entry.ContentHash = Hba.Core.Hashing.HashContent(hit.Entry.Raw);
        MarkDirty(hit.Owner);
        if (ReferenceEquals(_currentEntry, hit.Entry))
        {
            ShowEntry(hit.Entry, hit.Owner); // refresh the open editor
            await CurrentViewTask;
        }
        return new ActionResult(true, $"Set text of {path} ({hit.Entry.Raw.Length} bytes).");
    });

    public Task<ActionResult> AddFileAsync(string entryPath, string sourceFilePath, string? archivePath) => OnUiAsync<ActionResult>(async () =>
    {
        var owner = OwnerFor(archivePath);
        if (owner is null)
        {
            return new ActionResult(false, "no archive open to add to.");
        }
        byte[] bytes;
        try { bytes = System.IO.File.ReadAllBytes(sourceFilePath); }
        catch (Exception ex) { return new ActionResult(false, $"could not read source file: {ex.Message}"); }
        var entry = MakeEntry(sourceFilePath, bytes);
        entry.Path = NamePathFor(entryPath, entry.Type); // images stored extension-less
        if (owner.Archive.Contains(entry.Path))
        {
            owner.Archive.Remove(entry.Path);
        }
        owner.Archive.Add(entry);
        AfterStructuralEdit(owner);
        await CurrentViewTask;
        return new ActionResult(true, entry.Type == EntryType.Image
            ? $"Added {entry.Path} (image {entry.Image!.Width}x{entry.Image.Height})."
            : $"Added {entry.Path} ({bytes.Length} bytes).");
    });

    public Task<ActionResult> ReplaceEntryAsync(string path, string sourceFilePath) => OnUiAsync<ActionResult>(async () =>
    {
        if (FindEntry(path) is not { } hit)
        {
            return new ActionResult(false, $"no entry found at '{path}'.");
        }
        var entry = hit.Entry;
        byte[] bytes;
        try { bytes = System.IO.File.ReadAllBytes(sourceFilePath); }
        catch (Exception ex) { return new ActionResult(false, $"could not read source file: {ex.Message}"); }
        try
        {
            if (entry.Type is EntryType.Image or EntryType.Spritesheet)
            {
                var (rgba, w, h) = BitmapUtil.DecodeRgba(bytes);
                entry.Raw = rgba;
                if (entry.Type == EntryType.Spritesheet)
                {
                    entry.Sheet ??= new SpritesheetMeta();
                    entry.Sheet.SheetW = (ushort)w;
                    entry.Sheet.SheetH = (ushort)h;
                }
                else
                {
                    entry.Image ??= new ImageMeta();
                    entry.Image.Width = (ushort)w;
                    entry.Image.Height = (ushort)h;
                }
            }
            else
            {
                entry.Raw = bytes;
            }
            entry.ContentHash = Hba.Core.Hashing.HashContent(entry.Raw);
        }
        catch (Exception ex) { return new ActionResult(false, $"replace failed: {ex.Message}"); }
        MarkDirty(hit.Owner);
        if (ReferenceEquals(_currentEntry, entry))
        {
            ShowEntry(entry, hit.Owner);
            await CurrentViewTask;
        }
        return new ActionResult(true, $"Replaced {path} ({entry.Raw.Length} bytes).");
    });

    public Task<ActionResult> RenameEntryAsync(string oldPath, string newPath) => OnUiAsync<ActionResult>(async () =>
    {
        var owner = _open.FirstOrDefault(o => o.Archive.Contains(oldPath))
                    ?? _open.FirstOrDefault(o => o.Archive.EntriesUnsorted().Any(e => e.Path.StartsWith(oldPath + "/", StringComparison.Ordinal)));
        if (owner is null)
        {
            return new ActionResult(false, $"nothing to rename at '{oldPath}'.");
        }
        try
        {
            int n = owner.Archive.Move(oldPath, newPath);
            AfterStructuralEdit(owner);
            await CurrentViewTask; // a tree refresh can re-select an entry
            return new ActionResult(true, $"Renamed {n} entr{(n == 1 ? "y" : "ies")} ({oldPath} -> {newPath}).");
        }
        catch (Exception ex) { return new ActionResult(false, $"rename failed: {ex.Message}"); }
    });

    public Task<ActionResult> DeleteEntryAsync(string path) => OnUiAsync<ActionResult>(async () =>
    {
        var entryOwner = _open.FirstOrDefault(o => o.Archive.Contains(path));
        if (entryOwner is not null)
        {
            entryOwner.Archive.Remove(path);
            TabStrip.IsVisible = false;
            Breadcrumb.IsVisible = false;
            AfterStructuralEdit(entryOwner);
            await CurrentViewTask;
            return new ActionResult(true, $"Deleted {path}.");
        }
        var folderOwner = _open.FirstOrDefault(o => o.Archive.EntriesUnsorted().Any(e => e.Path.StartsWith(path + "/", StringComparison.Ordinal)));
        if (folderOwner is not null)
        {
            int n = folderOwner.Archive.RemoveWhere(path);
            TabStrip.IsVisible = false;
            Breadcrumb.IsVisible = false;
            AfterStructuralEdit(folderOwner);
            await CurrentViewTask;
            return new ActionResult(true, $"Deleted folder {path} ({n} entries).");
        }
        return new ActionResult(false, $"nothing to delete at '{path}'.");
    });

    public Task<SaveReport> SaveAsync(string? archivePath, bool recompress) => OnUiAsync<SaveReport>(async () =>
    {
        var owner = OwnerFor(archivePath);
        if (owner is null)
        {
            return new SaveReport(false, "no archive open to save.", null);
        }
        // interactive:false - a save driven over MCP never opens a window; a refusal comes back as
        // data on the owner (LastSaveFailure) instead.
        var outcome = await SaveArchiveAsync(owner, recompress, interactive: false);
        if (outcome is null)
        {
            // Failed, refused or busy: CleanHash was not touched, so the archive still reports dirty.
            // LastSaveFailure is set for a failed or refused save and left null by the busy return.
            if (owner.LastSaveFailure is { } failure)
            {
                return new SaveReport(false, failure.Message, null, CorruptEntries: failure.CorruptEntries);
            }
            return new SaveReport(false, $"save failed: A save of {owner.BaseName} is already writing to disk.", null);
        }
        int n = outcome.Written.Count;
        int entries = owner.Archive.Count;
        return new SaveReport(true,
            outcome.ProofNote ?? $"Saved {owner.BaseName} durably: {entries} entries in {n} file{(n == 1 ? "" : "s")} swapped into place"
                + (owner.LastSaveRecompressed ? $", every entry recompressed at level {owner.LastSaveLevel}." : "."),
            outcome.Proof,
            entries,
            owner.LastSaveLevel,
            owner.LastSaveRecompressed);
    });

    public Task<ActionResult> ExtractEntryAsync(string path, string destFile, string? format) => OnUi(() =>
    {
        if (FindEntry(path) is not { } hit)
        {
            return new ActionResult(false, $"no entry found at '{path}'.");
        }
        var entry = hit.Entry;
        if (DestPath.PrepareFile(destFile, "destFile") is { } badDest)
        {
            return new ActionResult(false, badDest);
        }
        try
        {
            if (IsExtractableImage(entry, out int w, out int h))
            {
                string fmt = destFile.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) ? "webp"
                    : destFile.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "png"
                    : BitmapUtil.NormalizeImageFormat(format ?? _settings.ExtractImageFormat);
                byte[] encoded = BitmapUtil.EncodeRgba(entry.Raw, w, h, fmt);
                System.IO.File.WriteAllBytes(destFile, encoded);
                return new ActionResult(true, $"Extracted {path} as {fmt.ToUpperInvariant()} to {destFile}.");
            }
            System.IO.File.WriteAllBytes(destFile, entry.Raw);
            return new ActionResult(true, $"Extracted {path} to {destFile}.");
        }
        catch (Exception ex) { return new ActionResult(false, $"extract failed: {ex.Message}"); }
    });

    public Task<ActionResult> ExtractAllAsync(string? archivePath, string destDir) => OnUi(() =>
    {
        var owner = OwnerFor(archivePath);
        if (owner is null)
        {
            return new ActionResult(false, "no archive open to extract.");
        }
        if (DestPath.PrepareDir(destDir, "destDir") is { } badDest)
        {
            return new ActionResult(false, badDest);
        }
        string imgFmt = BitmapUtil.NormalizeImageFormat(_settings.ExtractImageFormat);
        int count = 0, images = 0;
        try
        {
            foreach (var e in owner.Archive.Entries())
            {
                byte[] bytes;
                string rel = e.Path;
                if (IsExtractableImage(e, out int w, out int h))
                {
                    rel += "." + imgFmt;
                    bytes = BitmapUtil.EncodeRgba(e.Raw, w, h, imgFmt);
                    images++;
                }
                else
                {
                    bytes = e.Raw;
                }
                string dest = System.IO.Path.Combine(destDir, rel.Replace('/', System.IO.Path.DirectorySeparatorChar));
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(dest)!);
                System.IO.File.WriteAllBytes(dest, bytes);
                e.Unload();
                count++;
            }
        }
        catch (Exception ex) { return new ActionResult(false, $"extract failed after {count} entries: {ex.Message}"); }
        return new ActionResult(true, $"Extracted {count} entries ({images} images as {imgFmt.ToUpperInvariant()}) to {destDir}.");
    });

    public Task<ActionResult> SetSettingAsync(string key, string value) => OnUi(() =>
    {
        switch (key.ToLowerInvariant())
        {
            case "autosave":
                if (!bool.TryParse(value, out bool b)) return new ActionResult(false, "autoSave expects true/false.");
                _settings.AutoSave = b; _settings.Save(); UpdateAutoSaveHeader();
                return new ActionResult(true, $"autoSave = {b}.");
            case "compressionlevel":
                if (!int.TryParse(value, out int lvl) || lvl is < 1 or > 22) return new ActionResult(false, "compressionLevel expects 1-22.");
                _settings.CompressionLevel = lvl; _settings.Save(); UpdateCompressionHeader();
                {
                    bool pending = _open.Any(o => o.BaselineLevel != lvl);
                    return new ActionResult(true, pending
                        ? $"compressionLevel = {lvl}. The next save of an open archive stored at another level recompresses the whole archive."
                        : $"compressionLevel = {lvl}.");
                }
            case "extractimageformat":
                string fmt = BitmapUtil.NormalizeImageFormat(value);
                _settings.ExtractImageFormat = fmt; _settings.Save(); UpdateExtractFormatHeader();
                return new ActionResult(true, $"extractImageFormat = {fmt}.");
            case "backdrop":
                int bi = IndexOfBackdrop(value);
                if (bi < 0) return new ActionResult(false, "backdrop expects Dark, Light, or Grey.");
                _currentCanvas?.SetBackdrop(bi); _settings.CanvasBackdrop = value; _settings.Save();
                return new ActionResult(true, $"backdrop = {value}.");
            default:
                return new ActionResult(false, $"unknown setting '{key}'. Known: autoSave, compressionLevel, extractImageFormat, backdrop.");
        }
    });

    private static async Task<T> OnUiAsync<T>(Func<Task<T>> f)
        => Dispatcher.UIThread.CheckAccess() ? await f() : await Dispatcher.UIThread.InvokeAsync(f);

    private AppState BuildState()
    {
        var lifetime = Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;

        var archives = _open
            .Select(o => new ArchiveInfo(o.Path, o.BaseName, IsDirty(o), o.Archive.Count, o.Archive.IsSpanned, o.Saving, o.BaselineLevel, o.Archive.Encryption != EncryptionAlgo.None,
                o.KeyId is { } kid && _keys.Find(kid) is not null ? kid : null))
            .ToList();

        EntryInfo? current = _currentEntry is null ? null : Describe(_currentEntry);
        int selFrame = _currentCanvas?.SelectedIndex ?? -1;

        var windows = (lifetime?.Windows ?? (IReadOnlyList<Window>)Array.Empty<Window>())
            .Select(w => new WindowInfo(
                w.Title ?? "",
                w.GetType().Name,
                Math.Round(w.ClientSize.Width),
                Math.Round(w.ClientSize.Height),
                w.IsActive,
                w.IsVisible))
            .ToList();

        var settings = new SettingsInfo(
            _settings.Theme, _settings.CanvasBackdrop, _settings.AutoSave,
            _settings.CompressionLevel, _settings.ExtractImageFormat);

        return new AppState(
            AppVersion,
            _integration?.Mode.ToString() ?? "Off",
            archives,
            _activeOwner?.Path,
            current,
            selFrame >= 0 ? selFrame : null,
            windows,
            settings);
    }

    private static EntryInfo Describe(Entry e)
    {
        int? w = null, h = null, frames = null;
        if (e.Type == EntryType.Spritesheet && e.Sheet is { } s)
        {
            w = s.SheetW;
            h = s.SheetH;
            frames = s.Frames.Count;
        }
        else if (e.Type == EntryType.Image && e.Image is { } im)
        {
            w = im.Width;
            h = im.Height;
        }
        return new EntryInfo(e.Path, e.Type.ToString(), e.RawSize, e.StoredSize,
            Format.FlagLetters(e.OnDiskFlags), w, h, frames);
    }

    // Describe + the entry's whole frame table, for list_entries includeFrames:true. Reads the meta
    // that is already resident (the frame table lives in the directory, so no payload is decoded) -
    // that is what makes a one-call audit of every sheet in an archive cheap.
    private static EntryInfo DescribeWithFrames(Entry e)
    {
        var info = Describe(e);
        return e is { Type: EntryType.Spritesheet, Sheet: { } sheet }
            ? info with { Frames = FrameTable(sheet) }
            : info;
    }

    private ScreenshotResult CaptureWindows(string? target)
    {
        var images = new List<CapturedImage>();
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
        {
            foreach (var w in SelectWindows(target, lifetime))
            {
                var shot = CaptureWindow(w);
                if (shot is not null)
                {
                    images.Add(shot);
                }
            }
        }
        return new ScreenshotResult(target ?? "main", images);
    }

    private static IEnumerable<Window> SelectWindows(string? target, IClassicDesktopStyleApplicationLifetime lifetime)
    {
        var all = lifetime.Windows;
        if (string.IsNullOrWhiteSpace(target) || target.Equals("main", StringComparison.OrdinalIgnoreCase))
        {
            return all.Where(w => ReferenceEquals(w, lifetime.MainWindow));
        }
        if (target.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            return all.ToList();
        }
        if (target.Equals("animation", StringComparison.OrdinalIgnoreCase))
        {
            return all.Where(w => w.GetType().Name == "AnimationWindow");
        }
        return all.Where(w => (w.Title ?? "").Contains(target, StringComparison.OrdinalIgnoreCase));
    }

    // Renders a window's live visual tree to a PNG via RenderTargetBitmap. The app draws its own
    // chrome (ExtendClientAreaToDecorationsHint), so ClientSize already covers the title bar. Sized
    // by RenderScaling so the capture is crisp on a HiDPI display.
    private static CapturedImage? CaptureWindow(Window w)
    {
        double scaling = w.RenderScaling <= 0 ? 1.0 : w.RenderScaling;
        var size = w.ClientSize;
        int pw = (int)Math.Ceiling(size.Width * scaling);
        int ph = (int)Math.Ceiling(size.Height * scaling);
        if (pw < 1 || ph < 1)
        {
            return null; // minimized or not yet laid out
        }

        var dpi = new Vector(96 * scaling, 96 * scaling);
        using var rtb = new RenderTargetBitmap(new PixelSize(pw, ph), dpi);
        rtb.Render(w);
        using var ms = new MemoryStream();
        rtb.Save(ms);
        return new CapturedImage(
            string.IsNullOrEmpty(w.Title) ? w.GetType().Name : w.Title!,
            Convert.ToBase64String(ms.ToArray()), pw, ph);
    }

    private static string AppVersion =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.1.0";

    // Marshals a read onto the UI thread. Runs inline when already there (a screenshot triggered
    // from the UI), else posts and awaits.
    private static async Task<T> OnUi<T>(Func<T> f)
        => Dispatcher.UIThread.CheckAccess() ? f() : await Dispatcher.UIThread.InvokeAsync(f);
}
