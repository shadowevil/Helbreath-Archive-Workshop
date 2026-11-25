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
    // --- editor tab / viewers --------------------------------------------------------

    // Opens a non-blocking playback window for the spritesheet currently on screen, cycling its
    // frames at a user-set frame duration. Requires a spritesheet with frames and real pixel data.
    private void OnViewAnimation(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var (ok, msg) = OpenAnimation(null);
        if (!ok)
        {
            StatusText.Text = msg;
        }
    }

    // Opens the non-blocking animation preview for the spritesheet currently on screen. Shared by
    // the Tools menu and the view_animation automation tool. backdropOverride picks the checker
    // backdrop (0 Dark / 1 Light / 2 Grey); null uses the saved canvas backdrop.
    private (bool ok, string msg) OpenAnimation(int? backdropOverride)
    {
        if (_currentEntry is not { Type: EntryType.Spritesheet, Sheet: { } sheet } entry || sheet.Frames.Count == 0)
        {
            return (false, "Select a spritesheet with frames to view its animation.");
        }
        int w = sheet.SheetW, h = sheet.SheetH;
        if (w <= 0 || h <= 0 || (long)entry.RawSize != (long)w * h * 4)
        {
            return (false, "This spritesheet has no viewable pixel data.");
        }
        if (!TryReadPayload(entry, out byte[] raw, out string readError))
        {
            return (false, readError);
        }

        var backdropNames = new[] { "Dark", "Light", "Grey" };
        int backdrop = backdropOverride ?? Math.Max(0, System.Array.IndexOf(backdropNames, _settings.CanvasBackdrop));
        int slash = entry.Path.LastIndexOf('/');
        string name = slash >= 0 ? entry.Path[(slash + 1)..] : entry.Path;

        // Only one animation window at a time - reopen it for the current entry.
        _animationWindow?.Close();
        var window = new AnimationWindow(BitmapUtil.FromRgbaImmutable(raw, w, h), raw, sheet.Frames, name, backdrop);
        _animationWindow = window;
        window.Closed += (_, _) => { if (ReferenceEquals(_animationWindow, window)) _animationWindow = null; };
        window.Show(this);
        return (true, $"Animation open for {name}.");
    }

    private void OnEntrySelected(object? sender, SelectionChangedEventArgs e)
    {
        if (Explorer.SelectedItem is not TreeNode node)
        {
            return;
        }
        if (node.Owner is not null)
        {
            _activeOwner = node.Owner;
        }
        // The synthesized, read-only manifest listing.
        if (node.IsManifest && node.Owner is { } manifestOwner)
        {
            ShowManifest(manifestOwner);
            return;
        }
        // A frame child node: make sure its sheet is shown, then select that frame (once the sheet's
        // view is on screen: it may still be decoding).
        if (node.IsFrame && node.Entry is { } sheetEntry)
        {
            int frameIndex = node.FrameIndex;
            if (!ReferenceEquals(_currentEntry, sheetEntry))
            {
                ShowEntry(sheetEntry, node.Owner, () => _currentFrameEditor?.SelectFrame(frameIndex));
            }
            else
            {
                WhenViewShown(() => _currentFrameEditor?.SelectFrame(frameIndex));
            }
            return;
        }
        if (node.Entry is { } entry)
        {
            ShowEntry(entry, node.Owner);
        }
    }

    // The viewer is built in two halves. ShowEntry sets the tab and breadcrumb at once; an entry whose
    // payload is still on disk is then decoded (and an image's display bitmap built) on the thread
    // pool behind a "Loading..." placeholder, and its view is built back on the UI thread. A resident
    // entry (just edited, or already decoded) is built at once, as before. Every ShowEntry, and every
    // teardown of the viewer (SupersedeView), takes a new generation: a decode that finishes for an
    // older one is dropped, never shown.
    private int _viewGeneration;
    private System.Threading.Tasks.Task _currentViewTask = System.Threading.Tasks.Task.CompletedTask;

    // Entries being decoded off the UI thread, with how many decodes of each are running. One is
    // not unloaded meanwhile, so a decode is not wasted. This is a guard kept from the upstream race
    // WB-0041; hba-lib now guarantees Raw never returns null against an Unload.
    private readonly Dictionary<Entry, int> _decoding = new();

    // Completes when the view for the most recent ShowEntry call is on screen, or that call failed
    // (the error is in the viewer) or was superseded. Never faults; already complete when nothing is
    // pending. UI thread. Automation awaits it so a tool returns only once the view is built.
    internal System.Threading.Tasks.Task CurrentViewTask => _currentViewTask;

    // What the off-thread decode prepared for the view: the display bitmap of an image / sheet whose
    // pixels match its dimensions, the text of a data entry, or the detected format of an audio
    // entry (or of a data entry whose bytes are audio, WB-0060). Other kinds need only the payload.
    private sealed record DecodedView(Bitmap? Bitmap, string? Text, AudioInfo? Audio = null);

    // Drops any view still being decoded: the viewer is being torn down or replaced by something
    // other than an entry (the manifest, a placeholder).
    private void SupersedeView() => _viewGeneration++;

    // The entry whose view last failed to read, and why (ShowReadError); see CurrentEntryReadError.
    private Entry? _readErrorEntry;
    private string? _readError;

    // The read-failure reason for the entry currently shown: non-null only while the current entry's
    // view failed to read (its payload is corrupt on disk, ...). Null after a successful view, a new
    // selection, a delete, a reload or a close. UI thread. Automation words frame-tool errors with it
    // (WB-0025).
    internal string? CurrentEntryReadError =>
        _currentEntry is { } cur && ReferenceEquals(cur, _readErrorEntry) ? _readError : null;

    // Tears the viewer down to `placeholder` and forgets the current entry: nothing on screen and no
    // current entry (get_state omits it), so no stale text or Entry survives a delete, reload or close
    // (WB-0024). A decode still running for the old view is superseded.
    private void ClearCurrentView(string placeholder)
    {
        SupersedeView(); // a decode still running for it must not bring the view back
        if (_animationWindow is not null)
        {
            _animationWindow.Close();
            _animationWindow = null;
        }
        _currentEntry = null;
        _currentCanvas = null;
        _currentFrameEditor = null;
        _readErrorEntry = null;
        _readError = null;
        BreadcrumbActions.Content = null;
        TabStrip.IsVisible = false;
        Breadcrumb.IsVisible = false;
        ShowPlaceholder(placeholder);
    }

    // True when `e` is still an entry of `owner`'s archive (the same Entry object at its path).
    private static bool HoldsEntry(OpenArchive owner, Entry e) => ReferenceEquals(owner.Archive.Find(e.Path), e);

    // After a structural edit of `owner`: a current entry that is no longer in any open archive (it
    // was deleted, or replaced by an add at the same path) is cleared from the viewer.
    private void ForgetRemovedCurrentEntry()
    {
        if (_currentEntry is { } cur && !_open.Any(o => HoldsEntry(o, cur)))
        {
            ClearCurrentView(_open.Count == 0 ? "Open a .hba archive to browse its contents." : "Select an entry to inspect it.");
        }
    }

    private void ShowEntry(Entry entry, OpenArchive? owner) => ShowEntry(entry, owner, null);

    // `whenShown` runs once this entry's view is on screen (before CurrentViewTask completes), and
    // not at all if the view fails or is superseded first.
    private void ShowEntry(Entry entry, OpenArchive? owner, System.Action? whenShown)
    {
        int generation = ++_viewGeneration;

        TabIcon.Source = IconFor(entry);
        int slash = entry.Path.LastIndexOf('/');
        TabLabel.Text = slash >= 0 ? entry.Path[(slash + 1)..] : entry.Path;
        TabStrip.IsVisible = true;

        BreadcrumbText.Text =
            $"{entry.Path}        {entry.Type.ToString().ToLowerInvariant()}        " +
            $"raw {entry.RawSize:N0}  /  stored {entry.StoredSize:N0}  [{Format.FlagLetters(entry.OnDiskFlags)}]";
        Breadcrumb.IsVisible = true;

        // Free the payload of the entry we are navigating away from, so browsing a huge archive
        // keeps roughly one decoded entry resident rather than accumulating them all. One still being
        // decoded is left to its decode, which unloads it when it finds itself superseded.
        if (_currentEntry is { } previous && !ReferenceEquals(previous, entry) && !_decoding.ContainsKey(previous))
        {
            previous.Unload();
        }

        _currentCanvas = null;
        _currentFrameEditor = null;
        _currentEntry = entry;
        _readErrorEntry = null; // a new view: any earlier read failure no longer describes the screen
        _readError = null;
        BreadcrumbActions.Content = null;

        if (Whiteouts.Is(entry))
        {
            // Nothing to read or decode: a marker, not a failure (CurrentEntryReadError stays null).
            _currentViewTask = System.Threading.Tasks.Task.CompletedTask;
            ShowPlaceholder($"Whiteout: hides {entry.Path} in lower layers");
            StatusText.Text = $"{entry.Path} is a whiteout";
            return;
        }

        if (entry.IsMaterialized)
        {
            // Already in memory: nothing to decode, so build the view now (edits rebuild this way).
            _currentViewTask = System.Threading.Tasks.Task.CompletedTask;
            if (BuildEntryView(entry, owner, null))
            {
                RunWhenShown(whenShown);
            }
            return;
        }

        ShowPlaceholder($"Loading {TabLabel.Text}...");
        _decoding[entry] = _decoding.TryGetValue(entry, out int running) ? running + 1 : 1;
        _currentViewTask = ShowEntryAsync(entry, owner, generation, whenShown);
    }

    // The deferred half of ShowEntry: decode off the UI thread, then build the view if it is still
    // the one wanted. Never faults: a decode error goes to the viewer, as a synchronous one would.
    // `whenShown` runs after the view is built and before this task completes, outside the
    // "Could not read" handling: its own failure never replaces a good view.
    private async System.Threading.Tasks.Task ShowEntryAsync(
        Entry entry, OpenArchive? owner, int generation, System.Action? whenShown)
    {
        bool shown = false;
        DecodedView? decoded = null;
        try
        {
            System.Exception? error = null;
            try
            {
                decoded = await System.Threading.Tasks.Task.Run(() => DecodeForView(entry));
            }
            catch (System.Exception ex)
            {
                error = ex;
            }
            finally
            {
                if (_decoding.TryGetValue(entry, out int running) && running > 1)
                {
                    _decoding[entry] = running - 1;
                }
                else
                {
                    _decoding.Remove(entry);
                }
            }

            if (generation != _viewGeneration)
            {
                // Superseded: drop the result, and the payload too unless the entry is on screen
                // again or another decode of it is still running.
                if (!ReferenceEquals(_currentEntry, entry) && !_decoding.ContainsKey(entry))
                {
                    entry.Unload();
                }
                decoded?.Bitmap?.Dispose(); // never shown - free its native memory
                return;
            }
            if (error is not null)
            {
                ShowReadError(entry, error);
                return;
            }
            shown = BuildEntryView(entry, owner, decoded);
        }
        catch (System.Exception ex)
        {
            if (generation == _viewGeneration)
            {
                ShowReadError(entry, ex);
            }
            if (!shown)
            {
                decoded?.Bitmap?.Dispose(); // never shown - free its native memory
            }
        }
        if (shown)
        {
            RunWhenShown(whenShown);
        }
    }

    // Puts the entry's view on screen; false (with the error in the viewer) when it cannot be read.
    // A bitmap prepared off-thread for a view that fails here is disposed: nothing shows it.
    private bool BuildEntryView(Entry entry, OpenArchive? owner, DecodedView? decoded)
    {
        try
        {
            ViewerHost.Content = BuildBody(entry, owner, decoded);
            return true;
        }
        catch (System.Exception ex)
        {
            decoded?.Bitmap?.Dispose(); // never shown - free its native memory
            ShowReadError(entry, ex);
            return false;
        }
    }

    // Runs a view's follow-up (selecting a frame) once the view is up. A failure here is the
    // follow-up's, not the entry's: it goes to the status bar and leaves the view on screen.
    private void RunWhenShown(System.Action? whenShown)
    {
        if (whenShown is null)
        {
            return;
        }
        try
        {
            whenShown();
        }
        catch (System.Exception ex)
        {
            StatusText.Text = $"Could not finish showing the view: {ex.Message}";
        }
    }

    // The payload is read from the file and hash-checked on first access, so a corrupt entry fails
    // its decode - and "Go to entry" on a refused save's list leads straight to one. It stays
    // selected (the tree's Delete / Replace still work on it); only the viewer is empty.
    private void ShowReadError(Entry entry, System.Exception ex)
    {
        _currentCanvas = null;
        _currentFrameEditor = null;
        BreadcrumbActions.Content = null;
        _readErrorEntry = entry;
        _readError = ex.Message;
        ShowPlaceholder($"Could not read {entry.Path}: {ex.Message}");
        StatusText.Text = $"Could not read {entry.Path}: {ex.Message}";
    }

    // The thread-pool half of a view: decodes the payload and prepares what is costly to build from
    // it. Reads only the entry; touches no UI or window state.
    private static DecodedView DecodeForView(Entry entry)
    {
        if (Whiteouts.Is(entry))
        {
            return new DecodedView(null, null); // no payload to decode (ShowEntry shows the placeholder itself)
        }
        byte[]? raw = entry.Raw;
        raw ??= entry.Raw; // guard kept from the upstream race WB-0041 (hba-lib now never returns null)
        if (entry.Type == EntryType.Audio)
        {
            return new DecodedView(null, null, AudioProbe.Detect(raw, entry.Path));
        }
        if (entry.Type == EntryType.Data)
        {
            if (IsFontPath(entry.Path))
            {
                return new DecodedView(null, null);
            }
            // Audio by content gets the player, not the text editor.
            return AudioProbe.Detect(raw, entry.Path) is { } audio
                ? new DecodedView(null, null, audio)
                : new DecodedView(null, SafeText(raw));
        }
        if (entry.Type is EntryType.Spritesheet or EntryType.Image)
        {
            int w = entry.Type == EntryType.Spritesheet ? entry.Sheet?.SheetW ?? 0 : entry.Image?.Width ?? 0;
            int h = entry.Type == EntryType.Spritesheet ? entry.Sheet?.SheetH ?? 0 : entry.Image?.Height ?? 0;
            if (w > 0 && h > 0 && raw.Length == w * h * 4)
            {
                return new DecodedView(BitmapUtil.FromRgbaImmutable(raw, w, h), null);
            }
        }
        return new DecodedView(null, null);
    }

    // Runs `action` once the view the latest ShowEntry started is on screen (at once when it already
    // is), and not at all if a newer view has replaced it by then. CurrentViewTask is extended to
    // cover it, so whoever awaits the view also sees the action done.
    private void WhenViewShown(System.Action action)
    {
        var pending = _currentViewTask;
        if (pending.IsCompleted)
        {
            RunWhenShown(action);
            return;
        }
        int generation = _viewGeneration;
        _currentViewTask = AwaitThenRun();

        async System.Threading.Tasks.Task AwaitThenRun()
        {
            await pending; // never faults
            if (generation == _viewGeneration)
            {
                RunWhenShown(action); // never throws
            }
        }
    }

    // Image / spritesheet viewer: a render-mode bar (nearest by default) over the canvas,
    // with the frame editor panel alongside for spritesheets.
    private Control BuildImageViewer(SpriteCanvas canvas, Entry entry, OpenArchive? owner)
    {
        // Render-mode + backdrop selectors live on the right of the breadcrumb (the image-data
        // bar). ItemsSource BEFORE SelectedIndex, or the box shows empty.
        var render = new ComboBox { MinWidth = 150, FontSize = 12 };
        render.ItemsSource = new[] { "Nearest neighbor", "Smooth (bilinear)" };
        render.SelectedIndex = 0;
        render.SelectionChanged += (_, _) =>
            canvas.SetInterpolation(render.SelectedIndex == 1 ? BitmapInterpolationMode.HighQuality : BitmapInterpolationMode.None);

        var backdropNames = new[] { "Dark", "Light", "Grey" };
        int backdropIndex = Math.Max(0, System.Array.IndexOf(backdropNames, _settings.CanvasBackdrop));
        canvas.SetBackdrop(backdropIndex);
        var backdrop = new ComboBox { MinWidth = 90, FontSize = 12 };
        backdrop.ItemsSource = backdropNames;
        backdrop.SelectedIndex = backdropIndex;
        backdrop.SelectionChanged += (_, _) =>
        {
            int i = Math.Max(0, backdrop.SelectedIndex);
            canvas.SetBackdrop(i);
            _settings.CanvasBackdrop = backdropNames[i];
            _settings.Save();
        };

        var renderBar = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 6, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        renderBar.Children.Add(MutedLabel("Backdrop"));
        renderBar.Children.Add(backdrop);
        renderBar.Children.Add(MutedLabel("Render"));
        renderBar.Children.Add(render);
        BreadcrumbActions.Content = renderBar;

        // Layout: canvas (fills), a draggable splitter, then the resizable frame panel.
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition(GridLength.Star) { MinHeight = 120 });
        canvas[Grid.RowProperty] = 0;
        root.Children.Add(canvas);
        _currentCanvas = canvas;
        canvas.SetCrosshair(_settings.ShowCrosshair);

        if (entry.Type == EntryType.Spritesheet && owner is not null)
        {
            // Interactive frame edits snapshot for undo; right-click raises the canvas frame menu.
            canvas.BeforeEdit += coalesce => PushUndoFor(entry, coalesce);
            canvas.CanEdit = () => ExtractBusy(owner) is null; // no edits while extract_all reads it
            canvas.FrameContextRequested += frameIdx => OpenCanvasContextMenu(entry, owner, frameIdx);

            root.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            root.RowDefinitions.Add(new RowDefinition(new GridLength(118, GridUnitType.Pixel)) { MinHeight = 74 });

            var splitter = new GridSplitter
            {
                ResizeDirection = GridResizeDirection.Rows,
                Height = 4,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                Background = Brushes.Transparent,
                [Grid.RowProperty] = 1,
            };
            root.Children.Add(splitter);

            var editor = new FrameEditorView(canvas, entry, () => SaveOwner(owner), () => { MarkDirty(owner); _animationWindow?.RefreshFrames(); },
                coalesce =>
                {
                    if (ExtractBusy(owner) is not null)
                    {
                        return false; // refused while extract_all reads the archive
                    }
                    PushUndoFor(entry, coalesce);
                    return true;
                });
            editor[Grid.RowProperty] = 2;
            root.Children.Add(editor);
            _currentFrameEditor = editor;
        }
        return root;
    }

    private void OnCloseTab(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        SupersedeView();
        TabStrip.IsVisible = false;
        Breadcrumb.IsVisible = false;
        Explorer.SelectedItem = null;
        ShowPlaceholder(_open.Count == 0 ? "Open a .hba archive to browse its contents." : "Select an entry to inspect it.");
    }

    private void ShowPlaceholder(string message)
    {
        ViewerHost.Content = new TextBlock
        {
            Text = message,
            Margin = new Thickness(24),
            Foreground = new SolidColorBrush(Color.Parse("#8A8A90")),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
    }

    // `decoded` carries what DecodeForView prepared off the UI thread; null builds everything here.
    private Control BuildBody(Entry entry, OpenArchive? owner, DecodedView? decoded)
    {
        // Font: render a live specimen from the actual TTF/OTF.
        if (entry.Type == EntryType.Data && IsFontPath(entry.Path))
        {
            return BuildFontViewer(entry);
        }

        // Audio, and a Data entry whose bytes are audio (WB-0060): a play / pause / stop transport
        // with a seekable scrub bar. Checked before the text editor. A view built without the
        // off-thread decode (a resident entry) detects here; detection reads headers only.
        if (entry.Type == EntryType.Audio)
        {
            return new AudioPlayerView(entry, decoded is null ? AudioProbe.Detect(entry.Raw, entry.Path) : decoded.Audio);
        }
        if (entry.Type == EntryType.Data &&
            (decoded is null ? AudioProbe.Detect(entry.Raw, entry.Path) : decoded.Audio) is { } detectedAudio)
        {
            return new AudioPlayerView(entry, detectedAudio);
        }

        // Data: a TextMate-highlighted code editor (VSCode's grammar engine) for text/json.
        if (entry.Type == EntryType.Data)
        {
            var text = decoded?.Text ?? SafeText(entry.Raw);
            if (text.StartsWith("<") && text.EndsWith("binary data>"))
            {
                return new TextBlock { Text = text, Margin = new Thickness(16), Foreground = new SolidColorBrush(Color.Parse("#8A8A90")) };
            }

            var editor = new AvaloniaEdit.TextEditor
            {
                IsReadOnly = false,
                ShowLineNumbers = true,
                FontFamily = new FontFamily("Cascadia Code, Consolas, monospace"),
                FontSize = 13,
                Background = Brushes.Transparent,
                Padding = new Thickness(8, 6),
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            };
            editor.Document = new AvaloniaEdit.Document.TextDocument(text);
            if (owner is not null)
            {
                // Read-only while extract_all reads the archive, editable again when it finishes: no
                // keystroke is accepted that could not be written back (OpenArchive.ExtractingChanged).
                void SyncReadOnly()
                {
                    editor.IsReadOnly = owner.Extracting;
                    if (owner.Extracting && ReferenceEquals(_currentEntry, entry))
                    {
                        StatusText.Text = $"{owner.BaseName} is being extracted; the text is read-only until it finishes.";
                    }
                }
                editor.IsReadOnly = owner.Extracting;
                // Subscribed only while on screen, so a replaced view is not kept alive by the owner.
                editor.AttachedToVisualTree += (_, _) => { owner.ExtractingChanged += SyncReadOnly; SyncReadOnly(); };
                editor.DetachedFromVisualTree += (_, _) => owner.ExtractingChanged -= SyncReadOnly;
                editor.Document.TextChanged += (_, _) =>
                {
                    entry.Raw = System.Text.Encoding.UTF8.GetBytes(editor.Document.Text);
                    entry.ContentHash = Hba.Core.Hashing.HashContent(entry.Raw);
                    MarkDirty(owner);
                };
            }
            try
            {
                var registry = new TextMateSharp.Grammars.RegistryOptions(
                    IsDark ? TextMateSharp.Grammars.ThemeName.DarkPlus : TextMateSharp.Grammars.ThemeName.LightPlus);
                var install = AvaloniaEdit.TextMate.TextMate.InstallTextMate(editor, registry);
                var language = registry.GetLanguageByExtension(entry.Path.EndsWith(".json") ? ".json" : ".txt");
                if (language is not null)
                {
                    install.SetGrammar(registry.GetScopeByLanguageId(language.Id));
                }
            }
            catch
            {
                // highlighting is optional; the editor still works without it
            }

            // Editable, with a Save affordance (and Ctrl+S) that writes the text back.
            void SaveText()
            {
                if (owner is null || ExtractBusy(owner) is not null)
                {
                    return;
                }
                entry.Raw = System.Text.Encoding.UTF8.GetBytes(editor.Document.Text);
                entry.ContentHash = Hba.Core.Hashing.HashContent(entry.Raw);
                SaveOwner(owner);
                StatusText.Text = $"Saved {entry.Path}";
            }
            editor.KeyDown += (_, ke) =>
            {
                if (ke.Key == Key.S && ke.KeyModifiers.HasFlag(KeyModifiers.Control))
                {
                    SaveText();
                    ke.Handled = true;
                }
            };

            var save = new Button { Content = "Save" };
            save.Classes.Add("flat");
            save.Click += (_, _) => SaveText();
            save.IsEnabled = owner is not null;

            var bar = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, Margin = new Thickness(12, 6) };
            bar.Children.Add(save);
            bar.Children.Add(new TextBlock { Text = "editable - Ctrl+S to save", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, FontSize = 11, Foreground = new SolidColorBrush(Color.Parse("#8C8C92")) });

            var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
            grid.Children.Add(bar);
            editor[Grid.RowProperty] = 1;
            grid.Children.Add(editor);
            return grid;
        }

        // Image / spritesheet: render the raw RGBA on the frame-overlay canvas.
        if (entry.Type is EntryType.Spritesheet or EntryType.Image)
        {
            int w = entry.Type == EntryType.Spritesheet ? entry.Sheet?.SheetW ?? 0 : entry.Image?.Width ?? 0;
            int h = entry.Type == EntryType.Spritesheet ? entry.Sheet?.SheetH ?? 0 : entry.Image?.Height ?? 0;
            // Immutable so the renderer uploads the texture once instead of every frame.
            var bitmap = decoded?.Bitmap;
            if (bitmap is null && w > 0 && h > 0 && entry.Raw.Length == w * h * 4)
            {
                bitmap = BitmapUtil.FromRgbaImmutable(entry.Raw, w, h);
            }
            if (bitmap is not null)
            {
                var canvas = new SpriteCanvas();
                var frames = entry.Sheet?.Frames ?? new System.Collections.Generic.List<Frame>();
                canvas.SetContent(bitmap, frames);
                return BuildImageViewer(canvas, entry, owner);
            }
        }

        var summary = new StringBuilder();
        if (entry.Type == EntryType.Spritesheet && entry.Sheet is { } sheet)
        {
            summary.Append($"sheet {sheet.SheetW}x{sheet.SheetH}, {sheet.Frames.Count} frames");
            summary.Append(sheet.SheetW == 0 ? "  (no pixel dimensions - stored as raw bytes)\n\n" : "\n\n");
            for (int i = 0; i < sheet.Frames.Count; i++)
            {
                var f = sheet.Frames[i];
                summary.Append($"[{i,3}] x={f.X} y={f.Y} w={f.W} h={f.H} pivot=({f.PivotX},{f.PivotY})\n");
            }
        }
        else if (entry.Type == EntryType.Image && entry.Image is { } img)
        {
            summary.Append($"image {img.Width}x{img.Height} (logical {img.LogicalW}x{img.LogicalH})");
        }

        return new TextBox
        {
            Text = summary.ToString(),
            IsReadOnly = true,
            AcceptsReturn = true,
            FontFamily = new FontFamily("Cascadia Code, Consolas, monospace"),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(12),
        };
    }

    // Renders a specimen sheet using the actual embedded font (SkiaSharp), so a .ttf entry
    // previews as text rather than a binary blob.
    private Control BuildFontViewer(Entry entry)
    {
        try
        {
            using var data = SkiaSharp.SKData.CreateCopy(entry.Raw);
            var typeface = SkiaSharp.SKTypeface.FromData(data);
            if (typeface is null)
            {
                return new TextBlock { Text = "Not a usable font file.", Margin = new Thickness(16) };
            }

            bool dark = IsDark;
            var bg = dark ? new SkiaSharp.SKColor(0x1B, 0x1B, 0x1D) : new SkiaSharp.SKColor(0xFF, 0xFF, 0xFF);
            var fg = dark ? new SkiaSharp.SKColor(0xD4, 0xD1, 0xC9) : new SkiaSharp.SKColor(0x20, 0x20, 0x1E);
            var muted = dark ? new SkiaSharp.SKColor(0x8C, 0x8C, 0x92) : new SkiaSharp.SKColor(0x6A, 0x6A, 0x70);

            const int w = 820, h = 470;
            var info = new SkiaSharp.SKImageInfo(w, h);
            using var surface = SkiaSharp.SKSurface.Create(info);
            var canvas = surface.Canvas;
            canvas.Clear(bg);

            float y = 34;
            using (var namePaint = new SkiaSharp.SKPaint { Typeface = typeface, TextSize = 15, IsAntialias = true, Color = muted })
            {
                canvas.DrawText($"{typeface.FamilyName}    {entry.Path}", 24, y, namePaint);
            }
            using (var big = new SkiaSharp.SKPaint { Typeface = typeface, TextSize = 84, IsAntialias = true, Color = fg })
            {
                y += 96;
                canvas.DrawText("Aa Bb Cc Dd", 24, y, big);
            }
            foreach (var line in new[]
            {
                "ABCDEFGHIJKLMNOPQRSTUVWXYZ",
                "abcdefghijklmnopqrstuvwxyz",
                "0123456789  !?.,@#$%&*()",
            })
            {
                using var p = new SkiaSharp.SKPaint { Typeface = typeface, TextSize = 26, IsAntialias = true, Color = fg };
                y += 38;
                canvas.DrawText(line, 24, y, p);
            }
            foreach (int size in new[] { 12, 16, 22, 30 })
            {
                using var p = new SkiaSharp.SKPaint { Typeface = typeface, TextSize = size, IsAntialias = true, Color = fg };
                y += size + 10;
                canvas.DrawText($"{size}px   The quick brown fox jumps over the lazy dog.", 24, y, p);
            }

            using var snapshot = surface.Snapshot();
            using var png = snapshot.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            var bitmap = new Bitmap(png.AsStream());
            return new ScrollViewer
            {
                Content = new Image { Source = bitmap, Stretch = Stretch.None, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left, Margin = new Thickness(8) },
            };
        }
        catch (System.Exception ex)
        {
            return new TextBlock { Text = $"Could not render font: {ex.Message}", Margin = new Thickness(16), Foreground = new SolidColorBrush(Color.Parse("#8A8A90")) };
        }
    }

    private static string SafeText(byte[] bytes)
    {
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch
        {
            return $"<{bytes.Length} bytes of binary data>";
        }
    }

    private static TextBlock MutedLabel(string text)
    {
        var t = new TextBlock { Text = text, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, FontSize = 11.5 };
        t[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HbaMutedBrush");
        return t;
    }
}
