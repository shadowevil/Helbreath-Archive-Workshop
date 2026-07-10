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
// thread before touching window state. Observe-only for Phase 0: read state and render screenshots.
public partial class MainWindow : IAutomationHost
{
    private const int TextCap = 200_000; // cap decoded text returned by get_entry

    public Task<AppState> GetStateAsync() => OnUi(BuildState);

    public Task<ScreenshotResult> ScreenshotAsync(string? target) => OnUi(() => CaptureWindows(target));

    // --- observe ---------------------------------------------------------------------

    public Task<IReadOnlyList<EntryInfo>> ListEntriesAsync(string? archivePath) => OnUi(() =>
    {
        var owner = OwnerFor(archivePath);
        IReadOnlyList<EntryInfo> list = owner is null
            ? Array.Empty<EntryInfo>()
            : owner.Archive.Entries().Select(Describe).ToList();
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

    public Task<IReadOnlyList<FrameInfo>?> GetFramesAsync(string? path) => OnUi<IReadOnlyList<FrameInfo>?>(() =>
    {
        Entry? e = path is null ? _currentEntry : FindEntry(path)?.Entry;
        if (e is not { Type: EntryType.Spritesheet, Sheet: { } sheet })
        {
            return null;
        }
        return sheet.Frames.Select((f, i) => new FrameInfo(i, f.X, f.Y, f.W, f.H, f.PivotX, f.PivotY)).ToList();
    });

    // --- navigate --------------------------------------------------------------------

    public Task<ActionResult> OpenArchiveAsync(string path, string? keyPath) => OnUi(() =>
    {
        string full;
        try { full = System.IO.Path.GetFullPath(path); }
        catch (Exception ex) { return new ActionResult(false, $"bad path: {ex.Message}"); }

        if (!string.IsNullOrEmpty(keyPath))
        {
            byte[] key;
            try { key = System.IO.File.ReadAllBytes(keyPath); }
            catch (Exception ex) { return new ActionResult(false, $"could not read key file: {ex.Message}"); }
            if (key.Length != Format.AeadKeySize)
            {
                return new ActionResult(false, $"keyfile must be {Format.AeadKeySize} bytes (got {key.Length}).");
            }
            _key = key;
        }

        if (!LoadArchive(full))
        {
            return new ActionResult(false, StatusText.Text ?? "could not open archive.");
        }
        var owner = _open.FirstOrDefault(o => string.Equals(o.Path, full, StringComparison.OrdinalIgnoreCase));
        return new ActionResult(true, $"Opened {System.IO.Path.GetFileName(full)} ({owner?.Archive.Count ?? 0} entries).");
    });

    public Task<ActionResult> CloseArchiveAsync(string path) => OnUi(() =>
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
        return new ActionResult(true, $"Closed {owner.BaseName}.");
    });

    public Task<ActionResult> SelectEntryAsync(string path) => OnUi(() =>
    {
        var node = FindEntryNode(path);
        if (node is null)
        {
            return new ActionResult(false, $"no entry found at '{path}'.");
        }
        Explorer.SelectedItem = node; // drives OnEntrySelected -> ShowEntry, exactly like a click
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

    public Task<ActionResult> ViewAnimationAsync(string? backdrop, int? speedMs, bool? play, bool? guides) => OnUi(() =>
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
            case "goto":
                if (frame is null)
                {
                    return new ActionResult(false, "'goto' requires a 'frame' index.");
                }
                _animationWindow.GoToFrame(frame.Value);
                break;
            default:
                return new ActionResult(false, $"unknown action '{action}' - use play, pause, next, prev, first, last, goto, guides_on, guides_off, or close.");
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
            return _activeOwner ?? _open.FirstOrDefault();
        }
        return _open.FirstOrDefault(o =>
            string.Equals(o.Path, archivePath, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(o.BaseName, archivePath, StringComparison.OrdinalIgnoreCase));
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

    public Task<ActionResult> RemoveFrameAsync(int index) => OnUi(() =>
    {
        if (_currentFrameEditor is null)
        {
            return new ActionResult(false, "select a spritesheet entry first.");
        }
        return _currentFrameEditor.RemoveFrameAt(index)
            ? new ActionResult(true, $"Removed frame {index}.")
            : new ActionResult(false, $"frame index {index} out of range.");
    });

    public Task<ActionResult> CenterPivotAsync(int? index) => OnUi(() =>
    {
        if (_currentFrameEditor is null)
        {
            return new ActionResult(false, "select a spritesheet entry first.");
        }
        int i = index ?? (_currentCanvas?.SelectedIndex ?? -1);
        if (i < 0)
        {
            return new ActionResult(false, "no frame selected - pass an index.");
        }
        return _currentFrameEditor.CenterPivotAt(i)
            ? new ActionResult(true, $"Centered pivot of frame {i}.")
            : new ActionResult(false, $"frame index {i} out of range.");
    });

    public Task<ActionResult> SetEntryTextAsync(string path, string text) => OnUi(() =>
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
        }
        return new ActionResult(true, $"Set text of {path} ({hit.Entry.Raw.Length} bytes).");
    });

    public Task<ActionResult> AddFileAsync(string entryPath, string sourceFilePath, string? archivePath) => OnUi(() =>
    {
        var owner = OwnerFor(archivePath);
        if (owner is null)
        {
            return new ActionResult(false, "no archive open to add to.");
        }
        byte[] bytes;
        try { bytes = System.IO.File.ReadAllBytes(sourceFilePath); }
        catch (Exception ex) { return new ActionResult(false, $"could not read source file: {ex.Message}"); }
        if (owner.Archive.Contains(entryPath))
        {
            owner.Archive.Remove(entryPath);
        }
        owner.Archive.Add(new Entry { Path = entryPath, Raw = bytes, Type = EntryType.Data });
        AfterStructuralEdit(owner);
        return new ActionResult(true, $"Added {entryPath} ({bytes.Length} bytes).");
    });

    public Task<ActionResult> ReplaceEntryAsync(string path, string sourceFilePath) => OnUi(() =>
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
        }
        return new ActionResult(true, $"Replaced {path} ({entry.Raw.Length} bytes).");
    });

    public Task<ActionResult> RenameEntryAsync(string oldPath, string newPath) => OnUi(() =>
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
            return new ActionResult(true, $"Renamed {n} entr{(n == 1 ? "y" : "ies")} ({oldPath} -> {newPath}).");
        }
        catch (Exception ex) { return new ActionResult(false, $"rename failed: {ex.Message}"); }
    });

    public Task<ActionResult> DeleteEntryAsync(string path) => OnUi(() =>
    {
        var entryOwner = _open.FirstOrDefault(o => o.Archive.Contains(path));
        if (entryOwner is not null)
        {
            entryOwner.Archive.Remove(path);
            TabStrip.IsVisible = false;
            Breadcrumb.IsVisible = false;
            AfterStructuralEdit(entryOwner);
            return new ActionResult(true, $"Deleted {path}.");
        }
        var folderOwner = _open.FirstOrDefault(o => o.Archive.EntriesUnsorted().Any(e => e.Path.StartsWith(path + "/", StringComparison.Ordinal)));
        if (folderOwner is not null)
        {
            int n = folderOwner.Archive.RemoveWhere(path);
            TabStrip.IsVisible = false;
            Breadcrumb.IsVisible = false;
            AfterStructuralEdit(folderOwner);
            return new ActionResult(true, $"Deleted folder {path} ({n} entries).");
        }
        return new ActionResult(false, $"nothing to delete at '{path}'.");
    });

    public Task<ActionResult> SaveAsync(string? archivePath) => OnUiAsync(async () =>
    {
        var owner = OwnerFor(archivePath);
        if (owner is null)
        {
            return new ActionResult(false, "no archive open to save.");
        }
        bool ok = await SaveArchiveAsync(owner);
        return ok
            ? new ActionResult(true, $"Saved {owner.BaseName}.")
            : new ActionResult(false, $"save failed: {StatusText.Text}");
    });

    public Task<ActionResult> ExtractEntryAsync(string path, string destFile, string? format) => OnUi(() =>
    {
        if (FindEntry(path) is not { } hit)
        {
            return new ActionResult(false, $"no entry found at '{path}'.");
        }
        var entry = hit.Entry;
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
                return new ActionResult(true, $"compressionLevel = {lvl}.");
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
            .Select(o => new ArchiveInfo(o.Path, o.BaseName, IsDirty(o), o.Archive.Count, o.Archive.IsSpanned))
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
