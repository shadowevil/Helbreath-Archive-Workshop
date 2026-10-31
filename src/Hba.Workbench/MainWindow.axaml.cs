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

public partial class MainWindow : Window
{
    private readonly Bitmap _hbaIcon;
    private readonly Bitmap _jsonIcon;
    private readonly Bitmap _imageIcon;
    private readonly Bitmap _soundIcon;
    private readonly Bitmap _fontIcon;

    // One entry per opened archive; the tree shows each as its own expandable root, like a
    // VSCode multi-root workspace.
    private readonly ObservableCollection<TreeNode> _roots = new();
    private readonly List<OpenArchive> _open = new();
    private readonly KeyStore _keys = new();
    private readonly Settings _settings = Settings.Load();

    private bool IsDark => Application.Current?.ActualThemeVariant == ThemeVariant.Dark;

    private SpriteCanvas? _currentCanvas;
    private FrameEditorView? _currentFrameEditor;
    private AnimationWindow? _animationWindow;
    private CorruptEntriesDialog? _corruptDialog; // the open list of a refused save's corrupt entries
    private Entry? _currentEntry;
    private bool _forceClose;
    private int _savesInFlight;  // saves currently writing to disk (blocks window close)
    private bool _closeQueued;   // a blocked close is waiting for saves to drain
    private bool _activateOnOpen;
    private OpenArchive? _activeOwner;
    private IntegrationController? _integration;

    // Per-entry undo/redo history (frame + pixel edits of image/spritesheet entries).
    private readonly Dictionary<Entry, EntryHistory> _history = new();
    private const int UndoDepth = 60;
    private bool _ctrlDown, _shiftDown; // live modifier state fed to the canvas legend
    private TreeNode? _dragFrameNode;   // frame node being dragged to reorder
    private Point _dragStart;
    private TreeNode? _dropIndicatorNode; // frame node currently showing the insertion line

    public MainWindow()
    {
        InitializeComponent();

        _hbaIcon = LoadAsset("hba_icon.png");
        _jsonIcon = LoadAsset("json_icon.png");
        _imageIcon = LoadAsset("image_icon.png");
        _soundIcon = LoadAsset("sound_icon.png");
        _fontIcon = LoadAsset("font_icon.png");

        Icon = new WindowIcon(_hbaIcon);
        AppIcon.Source = _hbaIcon;
        Explorer.ItemsSource = _roots;
        ApplyTheme(_settings.Theme, persist: false);
        UpdateAutoSaveHeader();
        UpdateCompressionHeader();
        UpdateExtractFormatHeader();
        UpdateCrosshairHeader();
        ShowPlaceholder("Open a .hba archive to browse its contents.");

        // Single-click a folder row (anywhere, not just the chevron) to expand/collapse it.
        Explorer.AddHandler(Gestures.TappedEvent, OnTreeTapped, Avalonia.Interactivity.RoutingStrategies.Bubble);
        Explorer.ContextRequested += OnContextRequested;

        // Drag a frame node onto another frame of the SAME spritesheet to reorder it.
        DragDrop.SetAllowDrop(Explorer, true);
        Explorer.AddHandler(InputElement.PointerPressedEvent, OnTreePointerPressed, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Explorer.AddHandler(InputElement.PointerMovedEvent, OnTreePointerMoved, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Explorer.AddHandler(DragDrop.DragOverEvent, OnTreeDragOver);
        Explorer.AddHandler(DragDrop.DropEvent, OnTreeDrop);

        Opened += OnWindowOpened;

        // Ctrl+S saves; Ctrl+Z / Ctrl+Y undo/redo the current sheet (unless a focused text editor
        // already handled the key). Key up/down also feeds the canvas legend's modifier highlight.
        KeyDown += OnGlobalKeyDown;
        KeyUp += OnGlobalKeyUp;

        InitIntegration();
        Closed += (_, _) =>
        {
            _windowClosed = true; // an open still in flight releases its archive instead of adding it
            _integration?.Dispose();
            // An open Archive holds its files open. OnClosing lets the window die only once every
            // save has drained, so nothing is writing through these handles any more.
            foreach (var owner in _open)
            {
                ReleaseArchive(owner);
            }
        };

        // Only the primary instance reaches here (secondaries forward + exit in Program.Main), so it
        // hosts the pipe server that later launches forward files to.
        SingleInstance.StartServer(HandleForward);
    }

    // --- Claude Code integration -----------------------------------------------------

    // Builds the integration controller (minting a token on first use) and restores the persisted
    // mode, so leaving it on "Observe" brings the local MCP server back up on the next launch.
    private void InitIntegration()
    {
        if (string.IsNullOrEmpty(_settings.IntegrationToken))
        {
            _settings.IntegrationToken = System.Convert
                .ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24))
                .Replace('+', '-').Replace('/', '_').TrimEnd('=');
            _settings.Save();
        }

        _integration = new IntegrationController(this, _settings.IntegrationPort, _settings.IntegrationToken);
        _integration.Changed += () => Avalonia.Threading.Dispatcher.UIThread.Post(UpdateIntegrationUi);
        _integration.Log += line =>
            Avalonia.Threading.Dispatcher.UIThread.Post(() => StatusText.Text = $"Claude: {line}");

        // Restore the persisted mode so leaving integration on (Observe or Full) brings the server
        // back up on the next launch.
        IntegrationMode restore = ParseMode(_settings.IntegrationMode);
        if (restore != IntegrationMode.Off)
        {
            string? err = _integration.SetMode(restore);
            if (err is not null)
            {
                StatusText.Text = $"Claude integration failed to start: {err}";
            }
        }
        UpdateIntegrationUi();
    }

    private static IntegrationMode ParseMode(string? s) =>
        string.Equals(s, "Observe", System.StringComparison.OrdinalIgnoreCase) ? IntegrationMode.Observe
        : string.Equals(s, "Full", System.StringComparison.OrdinalIgnoreCase) ? IntegrationMode.Full
        : IntegrationMode.Off;

    private void OnIntegrationOff(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        ApplyIntegrationMode(IntegrationMode.Off);

    private void OnIntegrationObserve(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        ApplyIntegrationMode(IntegrationMode.Observe);

    private void OnIntegrationFull(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        ApplyIntegrationMode(IntegrationMode.Full);

    private void ApplyIntegrationMode(IntegrationMode mode)
    {
        if (_integration is null)
        {
            return;
        }
        string? err = _integration.SetMode(mode);
        _settings.IntegrationMode = mode.ToString();
        _settings.Save();
        if (err is not null)
        {
            StatusText.Text = $"Claude integration failed: {err}";
        }
        else if (mode != IntegrationMode.Off)
        {
            StatusText.Text = $"Claude integration on ({mode}). Tools > Copy connect command to hook up Claude Code.";
        }
        UpdateIntegrationUi();
    }

    private async void OnCopyConnectCommand(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_integration is null)
        {
            return;
        }
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null)
        {
            await clipboard.SetTextAsync(_integration.ConnectCommand);
        }
        StatusText.Text = _integration.IsRunning
            ? "Connect command copied to clipboard."
            : "Turn on Observe mode first, then copy the connect command.";
    }

    private void UpdateIntegrationUi()
    {
        var mode = _integration is { IsRunning: true } ? _integration.Mode : IntegrationMode.Off;
        bool on = mode != IntegrationMode.Off;
        if (IntegrationStatus is not null)
        {
            IntegrationStatus.Text = on ? $"● Claude: {mode}  :{_integration!.Port}" : "";
            IntegrationStatus.IsVisible = on;
        }
        MarkModeItem(IntegrationOffItem, "Off", mode == IntegrationMode.Off);
        MarkModeItem(IntegrationObserveItem, "Observe (read-only)", mode == IntegrationMode.Observe);
        MarkModeItem(IntegrationFullItem, "Full (read/write)", mode == IntegrationMode.Full);
    }

    private static void MarkModeItem(MenuItem? item, string label, bool active)
    {
        if (item is not null)
        {
            item.Header = active ? "✓ " + label : label;
        }
    }

    // Called by App when the app is launched with --mcp: turns on Observe for this run without
    // flipping the persisted toggle (a CLI enable is a one-off, e.g. `exe --mcp foo.hba`).
    public void EnableIntegrationFromCli()
    {
        if (_integration is null)
        {
            return;
        }
        // If a persisted mode already brought the server up (Observe or Full), leave it - --mcp only
        // turns integration ON when it is off; it must never downgrade Full to Observe.
        if (_integration.IsRunning)
        {
            UpdateIntegrationUi();
            return;
        }
        string? err = _integration.SetMode(IntegrationMode.Observe);
        StatusText.Text = err is null
            ? "Claude integration on (Observe) via --mcp."
            : $"Claude integration failed to start: {err}";
        UpdateIntegrationUi();
    }

    private async void OnCopyServerUrl(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        await CopyToClipboard($"http://127.0.0.1:{_integration?.Port ?? _settings.IntegrationPort}/mcp", "Server URL copied.");

    private async void OnCopyToken(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        await CopyToClipboard(_integration?.Token ?? _settings.IntegrationToken, "Bearer token copied.");

    private async void OnCopyMcpJson(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        await CopyToClipboard(_integration?.McpJsonConfig ?? "",
            "Copied .mcp.json config - paste into your project's .mcp.json for auto-connect.");

    private async System.Threading.Tasks.Task CopyToClipboard(string text, string status)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null)
        {
            await clipboard.SetTextAsync(text);
        }
        StatusText.Text = status;
    }

    // Handles a forwarded launch from a secondary instance: opens the files in this window, brings it
    // to the front, ensures the MCP server is on when --mcp was passed, and returns the live
    // connection details so the launching agent can attach to THIS instance. Runs on the pipe
    // server's thread, which waits for the opens (they run on the UI thread and the pool) to finish.
    private ForwardResponse HandleForward(ForwardRequest req)
    {
        return Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var opened = new System.Collections.Generic.List<string>();
            foreach (var f in req.Files)
            {
                if ((await LoadArchiveAsync(f)).Ok)
                {
                    opened.Add(f);
                }
                else if (_openFailure != OpenFailure.Other)
                {
                    // Not asked from inside this synchronous reply: the prompt follows it.
                    string file = f;
                    Avalonia.Threading.Dispatcher.UIThread.Post(async () => await OpenWithKeyPromptAsync(file));
                }
            }
            if (opened.Count > 0)
            {
                UpdateStatus();
            }
            BringToFront();
            if (req.EnableMcp && _integration is { IsRunning: false })
            {
                EnableIntegrationFromCli();
            }
            bool on = _integration is { IsRunning: true };
            return new ForwardResponse(
                true,
                opened.ToArray(),
                on,
                on ? $"http://127.0.0.1:{_integration!.Port}/mcp" : null,
                on ? _integration!.Token : null,
                on ? _integration!.ConnectCommand : null,
                on ? _integration!.McpJsonConfig : null,
                on
                    ? "MCP server is enabled on the existing instance."
                    : "MCP server is OFF on the existing instance - enable it via Tools > Claude Code Integration, or relaunch with --mcp.");
        }).GetAwaiter().GetResult();
    }

    private void BringToFront()
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
        Topmost = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => Topmost = false, Avalonia.Threading.DispatcherPriority.Background);
    }

    private void OnTreeTapped(object? sender, TappedEventArgs e)
    {
        Visual? current = e.Source as Visual;
        while (current is not null and not TreeViewItem)
        {
            // Let the chevron toggle itself so the row handler does not double-toggle.
            if (current is Control { Name: "PART_ExpandCollapseChevron" })
            {
                return;
            }
            current = Avalonia.VisualTree.VisualExtensions.GetVisualParent(current);
        }
        if (current is TreeViewItem { DataContext: TreeNode { IsFolder: true } } item)
        {
            item.IsExpanded = !item.IsExpanded;
        }
    }

    // --- frame drag-drop (reorder within one sheet) ----------------------------------

    private void OnTreePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // Remember a frame node under a left press as a potential drag source.
        _dragFrameNode = e.GetCurrentPoint(Explorer).Properties.IsLeftButtonPressed
            && FindTreeViewItem(e.Source as Visual)?.DataContext is TreeNode { IsFrame: true } node
            ? node : null;
        if (_dragFrameNode is not null)
        {
            _dragStart = e.GetPosition(Explorer);
        }
    }

    private async void OnTreePointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragFrameNode is not { } src || !e.GetCurrentPoint(Explorer).Properties.IsLeftButtonPressed)
        {
            return;
        }
        var pos = e.GetPosition(Explorer);
        if (Math.Abs(pos.X - _dragStart.X) < 4 && Math.Abs(pos.Y - _dragStart.Y) < 4)
        {
            return; // below the drag threshold - let it stay a click
        }
        _dragFrameNode = null; // begin the drag exactly once
        var data = new DataObject();
        data.Set("hba-frame", src);
        await DragDrop.DoDragDrop(e, data, DragDropEffects.Move);
        ClearDropIndicator(); // the drag ended (dropped or cancelled) - remove any lingering line
    }

    private void OnTreeDragOver(object? sender, DragEventArgs e)
    {
        if (DropTargetFrame(e) is { } d && FindTreeViewItem(e.Source as Visual) is { } item)
        {
            // Pointer in the bottom half of the row -> insert below the target, else above. Only
            // move the line when the target/side actually changes, so hovering does not flicker.
            bool below = e.GetPosition(item).Y > item.Bounds.Height / 2;
            if (!ReferenceEquals(_dropIndicatorNode, d.Target) || d.Target.DropBelow != below)
            {
                ClearDropIndicator();
                d.Target.DropAbove = !below;
                d.Target.DropBelow = below;
                _dropIndicatorNode = d.Target;
            }
            e.DragEffects = DragDropEffects.Move;
        }
        else
        {
            ClearDropIndicator();
            e.DragEffects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void OnTreeDrop(object? sender, DragEventArgs e)
    {
        if (DropTargetFrame(e) is { } d && FindTreeViewItem(e.Source as Visual) is { } item &&
            d.Src.Owner is { } owner && d.Src.Entry is { } entry)
        {
            int from = d.Src.FrameIndex, t = d.Target.FrameIndex;
            bool below = e.GetPosition(item).Y > item.Bounds.Height / 2;
            int gap = below ? t + 1 : t;            // insertion gap in the original list
            int to = from < gap ? gap - 1 : gap;    // adjust for removing the dragged frame first
            MoveFrame(entry, owner, from, to);
        }
        ClearDropIndicator();
        e.Handled = true;
    }

    private void ClearDropIndicator()
    {
        if (_dropIndicatorNode is { } n)
        {
            n.DropAbove = false;
            n.DropBelow = false;
            _dropIndicatorNode = null;
        }
    }

    // The (source, target) frames of a drag, but only when both are frames of the SAME sheet - you
    // can only reorder within one image asset, never drag a frame across assets.
    private (TreeNode Src, TreeNode Target)? DropTargetFrame(DragEventArgs e)
    {
        if (e.Data.Get("hba-frame") is TreeNode { IsFrame: true } src &&
            FindTreeViewItem(e.Source as Visual)?.DataContext is TreeNode { IsFrame: true } target &&
            ReferenceEquals(src.Entry, target.Entry) && !ReferenceEquals(src, target))
        {
            return (src, target);
        }
        return null;
    }

    // --- window chrome ---------------------------------------------------------------

    private void OnTitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.ClickCount == 1)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e) => ToggleMaximize();

    private void OnMinimize(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void OnMaximizeRestore(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnClose(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => Close();

    // Activity-bar button cycles System -> Dark -> Light -> System.
    private void OnThemeToggle(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        string next = _settings.Theme switch
        {
            "System" => "Dark",
            "Dark" => "Light",
            _ => "System",
        };
        ApplyTheme(next, persist: true);
    }

    private void OnThemeSystem(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => ApplyTheme("System", true);
    private void OnThemeLight(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => ApplyTheme("Light", true);
    private void OnThemeDark(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => ApplyTheme("Dark", true);

    private void ApplyTheme(string mode, bool persist)
    {
        Application.Current!.RequestedThemeVariant = mode switch
        {
            "Light" => ThemeVariant.Light,
            "Dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };
        _settings.Theme = mode;
        if (persist)
        {
            _settings.Save();
        }
    }

    // --- assets / archive ------------------------------------------------------------

    private static Bitmap LoadAsset(string file) =>
        new(AssetLoader.Open(new System.Uri($"avares://helbreath_archive_workbench/Assets/{file}")));

    private Bitmap IconFor(Entry entry)
    {
        if (entry.Type == EntryType.Data && IsFontPath(entry.Path))
        {
            return _fontIcon;
        }
        return entry.Type switch
        {
            EntryType.Image or EntryType.Spritesheet => _imageIcon,
            EntryType.Audio => _soundIcon,
            _ => _jsonIcon,
        };
    }

    private static bool IsFontPath(string path) =>
        path.EndsWith(".ttf", System.StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".otf", System.StringComparison.OrdinalIgnoreCase);

    // Opens archives passed on the command line (file association / "exe path.hba ..."). Returns at
    // once: the opens run in the background (_argsOpen), and OnWindowOpened waits for them before it
    // asks for any keyfile they need.
    public void OpenFromArgs(string[] args)
    {
        var files = args
            .Where(a => !string.IsNullOrWhiteSpace(a) && System.IO.File.Exists(a))
            .Select(a => System.IO.Path.GetFullPath(a))
            .ToList();
        if (files.Count == 0)
        {
            return;
        }
        _activateOnOpen = true; // set now: the window may open before the archives do
        _argsOpen = OpenFromArgsAsync(files);
    }

    private async System.Threading.Tasks.Task OpenFromArgsAsync(List<string> files)
    {
        foreach (var full in files)
        {
            if (!(await LoadArchiveAsync(full)).Ok && _openFailure != OpenFailure.Other)
            {
                _pendingKeyPrompts.Add(full); // asked once the window is up: a dialog needs a shown owner
            }
        }
    }

    private System.Threading.Tasks.Task _argsOpen = System.Threading.Tasks.Task.CompletedTask;
    private readonly List<string> _pendingKeyPrompts = new();

    // When launched to open a file, bring the window to the foreground so it isn't buried.
    private async void OnWindowOpened(object? sender, System.EventArgs e)
    {
        if (!_activateOnOpen)
        {
            return;
        }
        _activateOnOpen = false;
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
        Topmost = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => Topmost = false, Avalonia.Threading.DispatcherPriority.Background);

        await _argsOpen; // the command-line opens decide which archives still need a keyfile
        var pending = _pendingKeyPrompts.ToList();
        _pendingKeyPrompts.Clear();
        foreach (var p in pending)
        {
            await OpenWithKeyPromptAsync(p);
        }
    }

    private async void OnOpenClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open .hba archive",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("HBA archive") { Patterns = new[] { "*.hba" } },
                FilePickerFileTypes.All,
            },
        });
        if (files.Count > 0)
        {
            await OpenWithKeyPromptAsync(files[0].Path.LocalPath);
        }
    }

    // The interactive open: LoadArchiveAsync (which tries every stored key), and only while that fails
    // for want of a (right) key, ask for a keyfile and try it, until the archive opens or the user
    // cancels. Only user-initiated opens come here; LoadArchiveAsync itself (and so every MCP open)
    // never prompts. A picked key joins the key store only once it opens the archive, so a failed one
    // leaves nothing behind.
    private async System.Threading.Tasks.Task<bool> OpenWithKeyPromptAsync(string path)
    {
        string name = System.IO.Path.GetFileName(path);
        bool ok = (await LoadArchiveAsync(path)).Ok;
        while (!ok)
        {
            if (_openFailure == OpenFailure.Other)
            {
                return false;
            }
            string message = _openFailure == OpenFailure.NeedsKey
                ? $"{name} is encrypted. Choose its 32-byte keyfile."
                : $"That key does not open {name}. Choose its 32-byte keyfile.";
            var picked = await KeyPromptDialog.Ask(this, "Encrypted archive", message);
            if (picked is null)
            {
                StatusText.Text = $"Open cancelled: {name} was not opened.";
                return false;
            }
            ok = (await LoadArchiveAsync(path, picked.Bytes, picked.Path)).Ok;
        }
        return true;
    }

    private KeysWindow? _keysWindow;

    // Tools > Keys...: the keys loaded in this instance (one window, brought forward if already open).
    private void OnKeysClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_keysWindow is not null)
        {
            _keysWindow.Activate();
            return;
        }
        _keysWindow = new KeysWindow(_keys, () => _open);
        _keysWindow.Closed += (_, _) => _keysWindow = null;
        _keysWindow.Show(this);
    }

    // Why the last LoadArchiveAsync failed, for the interactive open paths that answer a key problem
    // with a keyfile prompt. LoadArchiveAsync itself never shows UI; it sets this (as it finishes) and
    // leaves the text in StatusText.
    private enum OpenFailure { Other, NeedsKey, WrongKey }
    private OpenFailure _openFailure;

    // Reads the file's header (not the archive) and reports whether it names an encryption algorithm,
    // the same test Archive.Open applies. Lets "encrypted, no key" be told apart without the library's
    // exception text. An unreadable or non-archive file returns false: the open reports its own error.
    private static bool HeaderSaysEncrypted(string path)
    {
        try
        {
            using var fs = new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read,
                System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete);
            var head = new byte[Format.HeaderSize];
            fs.ReadExactly(head);
            for (int i = 0; i < Format.Magic.Length; i++)
            {
                if (head[i] != Format.Magic[i])
                {
                    return false;
                }
            }
            // magic(4) version(2) flags(2) uuid(16), then the encryption algorithm as a little-endian u32
            return System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(24)) != (uint)EncryptionAlgo.None;
        }
        catch (System.Exception)
        {
            return false;
        }
    }

    private static bool IsAuthFailure(System.Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException!)
        {
            if (e is System.IO.InvalidDataException && e.Message.Contains("decrypt/authentication failed"))
            {
                return true;
            }
        }
        return false;
    }

    // Interim wrong-key check (hba-lib has no key-check tag yet, upstream HBA-0054): Archive.Open
    // accepts any 32-byte key, and a wrong one only fails when an entry is read. Reads the smallest
    // few encrypted entries; returns how many were probed when ALL of them failed authentication
    // (a wrong key), else 0. One failing entry among readable ones is a damaged entry, not a wrong key.
    private static int ProbeKey(Archive archive)
    {
        var probes = archive.EntriesUnsorted()
            .Where(e => (e.OnDiskFlags & Format.EntryFlagEncrypted) != 0 && !e.IsMaterialized)
            .OrderBy(e => e.StoredSize)
            .Take(3)
            .ToList();
        if (probes.Count == 0)
        {
            return 0;
        }
        int failed = 0;
        foreach (var e in probes)
        {
            try
            {
                _ = e.Raw;
                e.Unload(); // residency stays as it was
            }
            catch (System.Exception ex)
            {
                if (IsAuthFailure(ex))
                {
                    failed++;
                }
            }
        }
        return failed == probes.Count ? probes.Count : 0;
    }

    // Opens run one at a time (a SemaphoreSlim, so a queued open waits without blocking the UI):
    // File > Open, the command line, a forwarded hand-off, the key prompt, a reload and MCP opens all
    // come through LoadArchiveAsync, so two opens never interleave their _open / _roots / key-store
    // updates, and _openFailure always describes the open that just finished.
    private readonly System.Threading.SemaphoreSlim _openGate = new(1, 1);
    private bool _windowClosed; // the window has closed: an open still in flight lets its archive go

    // What the off-thread half of an open produced: the archive that opened (null on failure), the
    // key and store entry that opened it, its clean fingerprint, and on failure why, for StatusText.
    private sealed record OpenAttempt(
        Archive? Archive, byte[] Key, StoredKey? Stored, byte[]? CleanHash, OpenFailure Failure, string? Error);

    // Opens an archive and ADDS it to the tree as a new root (refreshing it if already open).
    // Returns true on success; on failure the reason is left in StatusText (and _openFailure says
    // whether it was a missing or wrong key). Never shows UI.
    //   onlyKey == null (or empty): an unencrypted archive just opens; an encrypted one is tried
    //     against every key in the store, most recently used first, and the first that passes the key
    //     check opens it. An empty store is "needs a key"; no key fitting is "wrong key".
    //   onlyKey given: only that key is tried. When it opens an encrypted archive and `remember` is
    //     set it joins the store (keySource = the keyfile path, if any); a failed key is never added.
    //     `remember: false` (a reload) adds nothing, though KeyId is still set if the key is stored.
    // The key that opened it is recorded on the OpenArchive (Key for saves, KeyId for the store entry).
    //
    //   replacing given: this is a reload of that open archive (`remember` stays false). The fresh
    //     copy is dropped (disposed, Ok false) when, by the time it has opened, `replacing` has left
    //     the workspace (closed or swapped), a save of it is writing, or it was edited after this call
    //     started. Discarding edits made BEFORE the call is the caller's decision, not checked here.
    //
    // Called on the UI thread. Archive.Open, the key attempts, the wrong-key probe and the clean
    // fingerprint run on the thread pool; the tree, _open / _roots and the key store are updated back
    // on the UI thread. The task completes once the archive is in _open and its root in _roots (or the
    // failure is recorded). It never faults. The outcome's Message is the text this open left in
    // StatusText, captured before the next queued open can overwrite it with "Opening ...".
    private async System.Threading.Tasks.Task<LoadOutcome> LoadArchiveAsync(
        string path, byte[]? onlyKey = null, string? keySource = null, bool remember = true,
        OpenArchive? replacing = null)
    {
        string name = System.IO.Path.GetFileName(path);
        // A reload's baseline, taken as the call starts: an edit after this point drops the reload.
        var baseline = replacing is null ? null
            : new ReloadBaseline(replacing.EditStamp, replacing.SaveStamp, ComputeStateHash(replacing.Archive));
        StatusText.Text = $"Opening {name}...";
        await _openGate.WaitAsync();
        try
        {
            StatusText.Text = $"Opening {name}..."; // again: it may have queued behind another open
            var (ok, failure, message) = await LoadArchiveCoreAsync(path, name, onlyKey, keySource, remember, replacing, baseline);
            _openFailure = failure; // set only as the open finishes, never while another is running
            return new LoadOutcome(ok, message);
        }
        finally
        {
            _openGate.Release();
        }
    }

    // What a reload compares against when its fresh copy is ready: the archive's edit and save
    // counters and its logical fingerprint when the reload started.
    private sealed record ReloadBaseline(int EditStamp, int SaveStamp, byte[] StateHash);

    private async System.Threading.Tasks.Task<(bool Ok, OpenFailure Failure, string Message)> LoadArchiveCoreAsync(
        string path, string name, byte[]? onlyKey, string? keySource, bool remember,
        OpenArchive? replacing, ReloadBaseline? baseline)
    {
        // Every way out leaves its text in StatusText (for the user) and returns the same text.
        (bool, OpenFailure, string) Done(bool ok, OpenFailure failure, string message)
        {
            StatusText.Text = message;
            return (ok, failure, message);
        }

        if (onlyKey is { Length: 0 })
        {
            onlyKey = null; // an unencrypted archive's own key is empty: no key supplied
        }
        if (onlyKey is not null && onlyKey.Length != Format.AeadKeySize)
        {
            return Done(false, OpenFailure.Other, $"keyfile must be {Format.AeadKeySize} bytes (got {onlyKey.Length}).");
        }

        // The keys an encrypted archive is tried with, read here because the key store is UI-thread
        // state: the given key alone, or every stored key, most recently used first.
        var keys = new List<(byte[] Bytes, StoredKey? Stored)>();
        if (onlyKey is not null)
        {
            keys.Add((onlyKey, _keys.FindByBytes(onlyKey)));
        }
        else
        {
            foreach (var k in _keys.ByRecentUse())
            {
                keys.Add((k.Bytes, k));
            }
        }

        OpenAttempt attempt;
        try
        {
            attempt = await System.Threading.Tasks.Task.Run(() => OpenOffThread(path, name, onlyKey is not null, keys));
        }
        catch (System.Exception ex)
        {
            attempt = new OpenAttempt(null, System.Array.Empty<byte>(), null, null, OpenFailure.Other, $"Could not open: {ex.Message}");
        }
        if (attempt.Archive is not { } archive)
        {
            return Done(false, attempt.Failure, attempt.Error ?? $"Could not open {name}.");
        }
        if (_windowClosed)
        {
            archive.Dispose(); // the window went away while this was opening: nothing will show it
            return (false, OpenFailure.Other, $"Open of {name} dropped: the window closed.");
        }
        if (replacing is not null && baseline is not null)
        {
            // A reload swaps its fresh copy in only for the archive it set out to replace, untouched.
            string? dropped =
                !_open.Contains(replacing) ? "archive was closed or replaced"
                : replacing.Saving ? "a save of it is writing to disk"
                : replacing.SaveStamp != baseline.SaveStamp ? "a save of it ran while reloading"
                : replacing.EditStamp != baseline.EditStamp
                  || !ComputeStateHash(replacing.Archive).AsSpan().SequenceEqual(baseline.StateHash)
                    ? "it was edited while reloading"
                : null;
            if (dropped is not null)
            {
                archive.Dispose(); // never added: do not leave its files held
                return Done(false, OpenFailure.Other, $"Reload of {name} dropped: {dropped}.");
            }
        }

        try
        {
            byte[] usedKey = attempt.Key;
            // Looked up again: the store may have changed (Tools > Keys) while the archive was opening.
            StoredKey? usedStored = attempt.Stored is null ? null : _keys.FindByBytes(usedKey);
            bool encrypted = archive.Encryption != EncryptionAlgo.None;
            var owner = new OpenArchive(path, archive, usedKey)
            {
                BaseName = System.IO.Path.GetFileName(path),
                CleanHash = attempt.CleanHash!,
                BaselineLevel = _settings.CompressionLevel,
                // A spanned archive reports its own cap; otherwise fall back to the global default.
                Split = archive.IsSpanned
                    ? new SplitConfig(true, (int)System.Math.Max(1, archive.PartSizeBytes / (1024 * 1024)))
                    : new SplitConfig(_settings.SplitByDefault, _settings.PartSizeMB),
            };
            var root = new TreeNode
            {
                Name = RootLabel(owner, dirty: false),
                FullPath = path,
                Icon = _hbaIcon,
                IsArchiveRoot = true,
                IsExpanded = true,
                Owner = owner,
            };
            owner.Root = root;
            BuildInto(root.Children, owner);

            int existing = _open.FindIndex(
                o => string.Equals(o.Path, path, System.StringComparison.OrdinalIgnoreCase));
            if (existing >= 0)
            {
                // Re-opening a file already in the workspace SWAPS in a new OpenArchive. Anything
                // still pointing at the old one (the active-archive pointer, the on-screen entry,
                // its undo stacks) would now be aimed at a detached copy: edits would appear to
                // succeed, show up in reads that follow the same pointer, and then be silently
                // dropped by a save, which serialises whatever is in _open. Retarget them here.
                var old = _open[existing];
                DetachOwner(old, owner);
                _open[existing] = owner;
                _roots[existing] = root;
                ReleaseArchive(old); // the replaced copy's file handles; nothing points at it any more
            }
            else
            {
                _open.Add(owner);
                _roots.Add(root);
            }
            if (encrypted)
            {
                // The key opened it, so it is worth keeping: join the store (unless this is a reload),
                // and record which store entry it was.
                if (usedStored is null && onlyKey is not null && remember)
                {
                    usedStored = _keys.Add(usedKey, null, keySource).Key;
                }
                if (usedStored is not null)
                {
                    _keys.MarkUsed(usedStored);
                    owner.KeyId = usedStored.Id;
                }
            }
            UpdateStatus();
            return (true, OpenFailure.Other, StatusText.Text ?? ""); // the workspace summary UpdateStatus wrote
        }
        catch (System.Exception ex)
        {
            archive.Dispose(); // opened but never added to the workspace: do not leave its files held
            return Done(false, OpenFailure.Other, $"Could not open: {ex.Message}");
        }
    }

    // The off-thread half of an open: reads the header, opens the archive with each candidate key in
    // turn, probes an encrypted one for a wrong key, and fingerprints the one that opens. Touches no
    // UI or window state (`keys` is a copy of the store taken on the UI thread). An archive it refuses
    // is disposed here; one it returns belongs to the caller.
    private static OpenAttempt OpenOffThread(
        string path, string name, bool keyGiven, List<(byte[] Bytes, StoredKey? Stored)> keys)
    {
        Archive? archive = null;
        try
        {
            // The keys to try. An unencrypted archive needs none (its one attempt passes an empty key).
            List<(byte[] Bytes, StoredKey? Stored)> candidates;
            if (keyGiven)
            {
                candidates = keys;
            }
            else if (HeaderSaysEncrypted(path))
            {
                candidates = keys;
                if (candidates.Count == 0)
                {
                    return new OpenAttempt(null, System.Array.Empty<byte>(), null, null, OpenFailure.NeedsKey,
                        $"{name} is encrypted: a 32-byte keyfile is required to open it.");
                }
            }
            else
            {
                candidates = new List<(byte[] Bytes, StoredKey? Stored)> { (System.Array.Empty<byte>(), null) };
            }

            byte[] usedKey = System.Array.Empty<byte>();
            StoredKey? usedStored = null;
            string wrongKeyText = $"Wrong key for {name}: its dictionary failed to decrypt.";
            foreach (var (bytes, stored) in candidates)
            {
                Archive candidate;
                try
                {
                    candidate = Archive.Open(path, bytes);
                }
                catch (System.IO.InvalidDataException ex) when (IsAuthFailure(ex))
                {
                    // Only an encrypted dictionary is read (and so can fail) inside Open itself.
                    wrongKeyText = $"Wrong key for {name}: its dictionary failed to decrypt.";
                    continue;
                }
                if (candidate.Encryption != EncryptionAlgo.None && ProbeKey(candidate) is var probed and > 0)
                {
                    candidate.Dispose(); // opened but refused: do not leave its files held
                    wrongKeyText = $"Wrong key for {name}: its {probed} smallest encrypted entries all failed to decrypt.";
                    continue;
                }
                archive = candidate;
                usedKey = bytes;
                usedStored = stored;
                break;
            }
            if (archive is null)
            {
                return new OpenAttempt(null, System.Array.Empty<byte>(), null, null, OpenFailure.WrongKey, wrongKeyText);
            }
            // An unencrypted archive keeps an empty key and no store id, whatever key was offered.
            if (archive.Encryption == EncryptionAlgo.None)
            {
                usedKey = System.Array.Empty<byte>();
                usedStored = null;
            }
            return new OpenAttempt(archive, usedKey, usedStored, ComputeStateHash(archive), OpenFailure.Other, null);
        }
        catch (System.Exception ex)
        {
            archive?.Dispose(); // opened but never handed back: do not leave its files held
            return new OpenAttempt(null, System.Array.Empty<byte>(), null, null, OpenFailure.Other, $"Could not open: {ex.Message}");
        }
    }

    // Closes the file handles of an archive that has left the workspace (closed, replaced by a
    // reload, or the app is exiting). An opened Hba.Core Archive holds its files open until Dispose.
    // While a save of it is still writing, the handles are left alone: the save reads the old files
    // through them and re-points the archive at the new ones, so SaveArchiveAsync releases them
    // itself once the save has finished. Dispose is idempotent.
    private static void ReleaseArchive(OpenArchive owner)
    {
        if (!owner.Saving)
        {
            owner.Archive.Dispose();
        }
    }

    // Drops every reference to an OpenArchive that is leaving the workspace (closed, or replaced by
    // a fresh load of the same file). `replacement` is the archive taking its place, or null when it
    // is simply going away. Nothing may keep pointing at `old` afterwards: a stale pointer turns
    // later edits into writes against an archive nobody saves.
    private void DetachOwner(OpenArchive old, OpenArchive? replacement)
    {
        foreach (var e in old.Archive.EntriesUnsorted())
        {
            _history.Remove(e); // undo stacks key off the discarded Entry objects
        }
        if (ReferenceEquals(_activeOwner, old))
        {
            _activeOwner = replacement;
        }
        if (_corruptDialog is { } dialog && ReferenceEquals(dialog.Archive, old))
        {
            dialog.Close(); // its "Go to entry" would aim at the departing archive
        }
        // If the viewer is showing an entry from the departing archive, tear the view down: its
        // canvas / frame editor / animation window all hold that Entry by reference.
        bool viewingOld = _currentEntry is { } cur && old.Archive.EntriesUnsorted().Any(e => ReferenceEquals(e, cur));
        if (viewingOld)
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
            TabStrip.IsVisible = false;
            Breadcrumb.IsVisible = false;
            ShowPlaceholder(replacement is null && _open.Count <= 1
                ? "Open a .hba archive to browse its contents."
                : "Select an entry to inspect it.");
        }
    }

    private void BuildInto(ObservableCollection<TreeNode> level0, OpenArchive owner)
    {
        // Synthesized manifest listing as the first node (the "physical tree").
        level0.Add(new TreeNode { Name = "manifest", FullPath = "", Owner = owner, IsManifest = true, Icon = _jsonIcon });

        foreach (var entry in owner.Archive.Entries())
        {
            var parts = entry.Path.Split('/');
            var level = level0;
            var cur = "";
            for (int i = 0; i < parts.Length; i++)
            {
                cur = cur.Length == 0 ? parts[i] : cur + "/" + parts[i];
                bool leaf = i == parts.Length - 1;
                if (leaf)
                {
                    var leafNode = new TreeNode { Name = parts[i], FullPath = cur, Entry = entry, Icon = IconFor(entry), Owner = owner };
                    if (entry.Type == EntryType.Spritesheet && entry.Sheet is { Frames.Count: > 0 })
                    {
                        AttachLazyFrames(leafNode, entry, owner);
                    }
                    level.Add(leafNode);
                }
                else
                {
                    var folder = level.FirstOrDefault(n => n.IsFolder && !n.IsManifest && n.Name == parts[i]);
                    if (folder is null)
                    {
                        folder = new TreeNode { Name = parts[i], FullPath = cur, Owner = owner };
                        level.Add(folder);
                    }
                    level = folder.Children;
                }
            }
        }
    }

    // Adds a placeholder child so a spritesheet node shows a chevron; the real per-frame
    // nodes are built the first time it is expanded (keeps huge archives fast to load).
    private void AttachLazyFrames(TreeNode sheetNode, Entry entry, OpenArchive owner)
    {
        sheetNode.Children.Add(new TreeNode { Name = "", Owner = owner });
        sheetNode.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(TreeNode.IsExpanded) || !sheetNode.IsExpanded)
            {
                return;
            }
            if (sheetNode.Children.Count == 1 && sheetNode.Children[0].Name.Length == 0)
            {
                sheetNode.Children.Clear();
                var frames = entry.Sheet!.Frames;
                for (int fi = 0; fi < frames.Count; fi++)
                {
                    sheetNode.Children.Add(new TreeNode
                    {
                        Name = $"frame {fi:D2}",
                        FullPath = $"{sheetNode.FullPath}#{fi}",
                        Entry = entry,
                        Owner = owner,
                        FrameIndex = fi,
                        Icon = _imageIcon,
                    });
                }
            }
        };
    }

    private void RefreshRoot(OpenArchive owner)
    {
        // Preserve which folders were expanded (by path) so a structural edit doesn't collapse
        // the whole tree.
        var expanded = new HashSet<string>();
        CollectExpanded(owner.Root, expanded);
        bool rootExpanded = owner.Root.IsExpanded;

        owner.Root.Children.Clear();
        BuildInto(owner.Root.Children, owner);

        owner.Root.IsExpanded = rootExpanded;
        RestoreExpanded(owner.Root, expanded);
    }

    private static void CollectExpanded(TreeNode node, HashSet<string> set)
    {
        foreach (var c in node.Children)
        {
            if (c.IsExpanded && c.FullPath.Length > 0)
            {
                set.Add(c.FullPath);
            }
            CollectExpanded(c, set);
        }
    }

    private static void RestoreExpanded(TreeNode node, HashSet<string> set)
    {
        foreach (var c in node.Children)
        {
            if (c.FullPath.Length > 0 && set.Contains(c.FullPath))
            {
                c.IsExpanded = true;
            }
            RestoreExpanded(c, set);
        }
    }

    private async void SaveOwner(OpenArchive owner) => await SaveArchiveAsync(owner);

    // Saves an archive to disk off the UI thread (level-19 zstd on a big archive is slow), stamps
    // the clean fingerprint, and refreshes its subtree. Returns what the save durably wrote (1 .hba
    // + any .hbap parts) plus its re-read disk proof, or null on failure/busy - the dirty flag
    // clears only on success, so a failed or interrupted save keeps reporting dirty.
    //
    // An ordinary save copies every unchanged entry as it is stored; only new and changed entries
    // are encoded, at the Compression level. The whole archive is recompressed when `recompress`
    // asks for it (the Recompress archive action) or when the Compression level differs from the
    // level this archive was opened / last saved with (owner.BaselineLevel).
    //
    // `interactive` false (a save driven over MCP) shows no dialog: nothing may block the reply.
    // The outcome is always left on the owner: LastSaveLevel / LastSaveRecompressed on success,
    // LastSaveFailure on failure.
    private async System.Threading.Tasks.Task<SaveOutcome?> SaveArchiveAsync(
        OpenArchive owner, bool recompress = false, bool interactive = true)
    {
        if (owner.Saving)
        {
            StatusText.Text = $"A save of {owner.BaseName} is already writing to disk.";
            return null;
        }
        owner.LastSaveFailure = null;
        int level = _settings.CompressionLevel;
        bool recompressAll = recompress || level != owner.BaselineLevel;
        // Splitting off => one huge part max, so SaveSplit writes a single .hba (and cleans up any
        // stale sidecars from a previous split). Splitting on => cap each file at PartSizeMB.
        long partMax = owner.Split.Enabled ? (long)owner.Split.PartSizeMB * 1024 * 1024 : long.MaxValue;
        string sizeNote = owner.Split.Enabled ? $", <={owner.Split.PartSizeMB}MB parts" : "";
        string recompressNote = recompressAll ? ", recompressing every entry" : "";
        StatusText.Text = $"Saving {System.IO.Path.GetFileName(owner.Path)} (level {level}{recompressNote}{sizeNote})...";
        SaveProgress.Value = 0;
        SaveProgress.IsVisible = true;
        var progress = new System.Progress<double>(p => SaveProgress.Value = p * 100);
        owner.Saving = true;
        owner.SaveStamp++; // a reload in flight drops its copy: this save may rewrite the files under it
        _savesInFlight++;
        System.Collections.Generic.List<string> written;
        System.Collections.Generic.IReadOnlyList<SavedFile>? proof = null;
        string? proofNote = null;
        try
        {
            written = await System.Threading.Tasks.Task.Run(
                () => owner.Archive.SaveSplit(owner.Path, partMax, owner.Key, level, progress, recompress: recompressAll));
            // Re-read the swapped files for the caller's disk proof while STILL holding the save
            // guard: released early, a concurrent save could swap different bytes underneath and the
            // "proof" would describe someone else's write.
            try
            {
                proof = await System.Threading.Tasks.Task.Run(() => ReadDiskProof(written));
            }
            catch (System.Exception ex)
            {
                // The bytes are durably on disk; only the verification read failed. Report that
                // honestly rather than turning a good save into a reported failure.
                proofNote = $"saved, but the disk proof could not be read back: {ex.Message}";
            }
        }
        catch (CorruptEntriesException ex)
        {
            // The save refused before touching any file: entries it had to carry over do not decode
            // or do not match their content hash. The archive in memory stays usable and dirty;
            // removing or replacing every listed entry makes it saveable again.
            SaveProgress.IsVisible = false;
            var corrupt = ex.Entries.Select(c => new CorruptEntry(c.Path, c.Error)).ToList();
            string message = $"Save refused: {corrupt.Count} corrupt {(corrupt.Count == 1 ? "entry" : "entries")} - remove or replace them, then save.";
            owner.LastSaveFailure = new SaveFailure(message, corrupt);
            StatusText.Text = message;
            if (interactive && _open.Contains(owner))
            {
                ShowCorruptEntries(owner, corrupt);
            }
            return null;
        }
        catch (System.Exception ex)
        {
            SaveProgress.IsVisible = false;
            string message = $"Save failed: {ex.Message}";
            owner.LastSaveFailure = new SaveFailure(message, null);
            StatusText.Text = message;
            return null;
        }
        finally
        {
            owner.Saving = false;
            _savesInFlight--;
            if (!_open.Contains(owner))
            {
                // Closed or replaced while this save was writing: ReleaseArchive left the handles
                // to the save, so they are let go here (also the ones the save re-pointed it at).
                owner.Archive.Dispose();
            }
        }
        SaveProgress.IsVisible = false;
        owner.BaselineLevel = level;
        owner.LastSaveLevel = level;
        owner.LastSaveRecompressed = recompressAll;
        if (_corruptDialog is { } stale && ReferenceEquals(stale.Archive, owner))
        {
            stale.Close(); // the entries it listed are gone or replaced: this save carried none of them
        }
        if (written.Count > 1)
        {
            StatusText.Text = $"Saved {System.IO.Path.GetFileName(owner.Path)} across {written.Count} files (1 .hba + {written.Count - 1} .hbap parts)";
        }
        // The save itself no longer leaves anything resident (it copies unchanged entries without
        // decoding them, and drops what it read to encode). Entries that were ALREADY resident stay
        // so - every entry edited since the last save holds its payload in memory - and now that they
        // are on disk they are reloadable, so drop them and return a big archive to its lean,
        // just-opened footprint. Viewers and undo snapshots hold their own references to the bytes.
        owner.Archive.UnloadAll();
        owner.CleanHash = ComputeStateHash(owner.Archive);
        RefreshRoot(owner);
        UpdateDirty(owner);
        UpdateStatus();
        return new SaveOutcome(written, proof, proofNote);
    }

    // Shows (or refreshes) the list of entries a refused save named as corrupt. Not modal: the
    // user works through the list in the tree - Go to entry, then Delete or Replace - while it
    // stays up, and an auto-save that is refused again only refreshes the list.
    private void ShowCorruptEntries(OpenArchive owner, System.Collections.Generic.IReadOnlyList<CorruptEntry> entries)
    {
        if (_corruptDialog is { } open && ReferenceEquals(open.Archive, owner))
        {
            open.SetEntries(entries);
            return;
        }
        _corruptDialog?.Close();
        var dialog = new CorruptEntriesDialog(owner, entries, path => StatusText.Text = RevealEntry(owner, path).Msg);
        _corruptDialog = dialog;
        dialog.Closed += (_, _) => { if (ReferenceEquals(_corruptDialog, dialog)) _corruptDialog = null; };
        dialog.Show(this);
    }

    // Selects an entry's node in the explorer, expanding its folders so it is on screen - a tree
    // click by path. Returns (ok, message).
    private (bool Ok, string Msg) RevealEntry(OpenArchive owner, string path)
    {
        if (!_open.Contains(owner))
        {
            return (false, $"{owner.BaseName} is no longer open.");
        }
        var chain = new List<TreeNode>();
        if (!FindNodeChain(owner.Root, path, chain))
        {
            return (false, $"{path} is no longer in {owner.BaseName}.");
        }
        owner.Root.IsExpanded = true;
        for (int i = 0; i < chain.Count - 1; i++)
        {
            chain[i].IsExpanded = true;
        }
        Explorer.SelectedItem = chain[^1]; // drives OnEntrySelected -> ShowEntry, like a click
        return (true, $"Selected {path}.");
    }

    // Depth-first search for the leaf node of the entry at `path`; fills `chain` with the nodes
    // from the first level under `node` down to that leaf.
    private static bool FindNodeChain(TreeNode node, string path, List<TreeNode> chain)
    {
        foreach (var child in node.Children)
        {
            chain.Add(child);
            if (child.Entry is not null && !child.IsFrame && child.Entry.Path == path)
            {
                return true;
            }
            // Only folders on the way to `path` can hold it; a sheet's frame children never do.
            if (child.Entry is null && !child.IsManifest && path.StartsWith(child.FullPath + "/", System.StringComparison.Ordinal)
                && FindNodeChain(child, path, chain))
            {
                return true;
            }
            chain.RemoveAt(chain.Count - 1);
        }
        return false;
    }

    // Saves an archive with every entry encoded again at the current Compression level, even when
    // it has no unsaved changes (Tools > Recompress archive, and the archive root's context menu).
    private async void RecompressOwner(OpenArchive? owner)
    {
        if (owner is null || !_open.Contains(owner))
        {
            StatusText.Text = "Select an archive to recompress.";
            return;
        }
        if (owner.Saving)
        {
            StatusText.Text = $"A save of {owner.BaseName} is already writing to disk.";
            return;
        }
        if (await SaveArchiveAsync(owner, recompress: true) is not null)
        {
            StatusText.Text = $"Recompressed {owner.BaseName} at level {owner.LastSaveLevel}";
        }
    }

    private void OnRecompress(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => RecompressOwner(_activeOwner);

    // Reads back every file a save just swapped into place and hashes it, so a caller can verify
    // the bytes that actually landed on disk without reopening the archive.
    private static System.Collections.Generic.IReadOnlyList<SavedFile> ReadDiskProof(
        System.Collections.Generic.IEnumerable<string> written)
    {
        var list = new System.Collections.Generic.List<SavedFile>();
        foreach (string f in written)
        {
            byte[] bytes = System.IO.File.ReadAllBytes(f);
            list.Add(new SavedFile(
                System.IO.Path.GetFullPath(f),
                bytes.LongLength,
                System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant()));
        }
        return list;
    }

    // A cheap logical fingerprint of an archive: paths, types, per-entry content hashes and meta
    // (frame tables etc.) - NOT the raw pixels, so it is fast. Compared against the fingerprint
    // taken at open/save to detect unsaved changes (and clears itself if edits are reverted).
    private static byte[] ComputeStateHash(Archive archive)
    {
        var buf = new List<byte>();
        foreach (var e in archive.EntriesUnsorted())
        {
            buf.AddRange(System.Text.Encoding.UTF8.GetBytes(e.Path));
            buf.Add((byte)e.Type);
            buf.AddRange(e.ContentHash);
            switch (e.Type)
            {
                case EntryType.Spritesheet when e.Sheet is { } s:
                    AddU16(buf, s.SheetW); AddU16(buf, s.SheetH); AddU16(buf, s.LogicalW); AddU16(buf, s.LogicalH);
                    AddU32(buf, (uint)s.Frames.Count);
                    foreach (var f in s.Frames)
                    {
                        AddU16(buf, f.X); AddU16(buf, f.Y); AddU16(buf, f.W); AddU16(buf, f.H);
                        AddU16(buf, (ushort)f.PivotX); AddU16(buf, (ushort)f.PivotY);
                    }
                    break;
                case EntryType.Image when e.Image is { } im:
                    AddU16(buf, im.Width); AddU16(buf, im.Height); AddU16(buf, im.LogicalW); AddU16(buf, im.LogicalH);
                    break;
                case EntryType.Audio when e.Audio is { } au:
                    AddU32(buf, au.SampleRate); AddU16(buf, au.Channels); AddU16(buf, (ushort)au.Codec); AddU32(buf, au.FrameCount);
                    break;
            }
        }
        return Hba.Core.Hashing.HashContent(buf.ToArray());
    }

    private static void AddU16(List<byte> b, ushort v) { b.Add((byte)v); b.Add((byte)(v >> 8)); }
    private static void AddU32(List<byte> b, uint v) { b.Add((byte)v); b.Add((byte)(v >> 8)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 24)); }

    private bool IsDirty(OpenArchive owner) =>
        !ComputeStateHash(owner.Archive).AsSpan().SequenceEqual(owner.CleanHash);

    private void UpdateDirty(OpenArchive owner) =>
        owner.Root.Name = RootLabel(owner, IsDirty(owner));

    // The archive-root row's text: the file name, "[encrypted]" for an encrypted archive, then the
    // unsaved-changes star.
    private static string RootLabel(OpenArchive owner, bool dirty) =>
        owner.BaseName
        + (owner.Archive.Encryption != EncryptionAlgo.None ? "  [encrypted]" : "")
        + (dirty ? "  *" : "");

    // A structural edit (add / remove / rename) mutates in memory and refreshes the tree
    // INSTANTLY, marking the archive dirty. The (slow, level-19) save happens only when the
    // user explicitly saves - never implicitly on every edit.
    private void AfterStructuralEdit(OpenArchive owner)
    {
        RefreshRoot(owner);
        UpdateStatus();
        MarkDirty(owner);
    }

    private Avalonia.Threading.DispatcherTimer? _autoSaveTimer;
    private OpenArchive? _autoSavePending;

    // Marks the archive dirty and, when auto-save is on, schedules a debounced save (so a
    // continuous drag saves once after it settles, not on every tick).
    private void MarkDirty(OpenArchive owner)
    {
        owner.EditStamp++; // a reload in flight compares this (undo / redo show up in the state hash)
        UpdateDirty(owner);
        if (!_settings.AutoSave)
        {
            return;
        }
        _autoSavePending = owner;
        if (_autoSaveTimer is null)
        {
            _autoSaveTimer = new Avalonia.Threading.DispatcherTimer { Interval = System.TimeSpan.FromSeconds(1.5) };
            _autoSaveTimer.Tick += OnAutoSaveTick;
        }
        _autoSaveTimer.Stop();
        _autoSaveTimer.Start();
    }

    private async void OnAutoSaveTick(object? sender, System.EventArgs e)
    {
        _autoSaveTimer?.Stop();
        if (_autoSavePending is { } owner && _open.Contains(owner) && IsDirty(owner))
        {
            if (await SaveArchiveAsync(owner) is not null)
            {
                StatusText.Text = $"Auto-saved {owner.BaseName}";
            }
        }
    }

    private void OnToggleAutoSave(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _settings.AutoSave = !_settings.AutoSave;
        _settings.Save();
        UpdateAutoSaveHeader();
        StatusText.Text = _settings.AutoSave ? "Auto-save on" : "Auto-save off";
        if (_settings.AutoSave && _activeOwner is { } owner && IsDirty(owner))
        {
            MarkDirty(owner);
        }
    }

    private void UpdateAutoSaveHeader()
    {
        if (AutoSaveItem is not null)
        {
            AutoSaveItem.Header = _settings.AutoSave ? "Auto-save: On" : "Auto-save: Off";
        }
    }

    private void OnCompLevel(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string tag } && int.TryParse(tag, out int level))
        {
            _settings.CompressionLevel = level;
            _settings.Save();
            UpdateCompressionHeader();
            // The level is used for new and changed entries. An archive opened / last saved at
            // another level is recompressed in full by its next save (SaveArchiveAsync).
            bool pending = _open.Any(o => o.BaselineLevel != level);
            string slow = level >= 15 ? " (max ratio, slow)" : "";
            StatusText.Text = pending
                ? $"Compression level {level}{slow}: the next save recompresses the whole archive at this level."
                : $"Compression level {level}{slow}: applies to new and changed entries on save.";
        }
    }

    private void UpdateCompressionHeader()
    {
        if (CompressionItem is not null)
        {
            CompressionItem.Header = $"Compression: {_settings.CompressionLevel}";
            ToolTip.SetTip(CompressionItem,
                "The level used for new and changed entries when an archive is saved; unchanged entries are copied as stored.\n" +
                "Changing the level makes the next save recompress the whole archive at the new level.");
        }
    }

    private void OnExtractFormat(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string fmt })
        {
            _settings.ExtractImageFormat = BitmapUtil.NormalizeImageFormat(fmt);
            _settings.Save();
            UpdateExtractFormatHeader();
            StatusText.Text = $"Extract images as {_settings.ExtractImageFormat.ToUpperInvariant()}";
        }
    }

    private void UpdateExtractFormatHeader()
    {
        if (ExtractFormatItem is not null)
        {
            ExtractFormatItem.Header = $"Extract images as: {BitmapUtil.NormalizeImageFormat(_settings.ExtractImageFormat).ToUpperInvariant()}";
        }
    }

    // Edits the split policy for the active archive (or the global default when nothing is open).
    // The policy is applied on the next save and persisted into the archive's own header.
    private async void OnSplitSettings(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var owner = _activeOwner ?? _open.FirstOrDefault();
        var current = owner?.Split ?? new SplitConfig(_settings.SplitByDefault, _settings.PartSizeMB);
        var result = await SizeDialog.Show(this, current);
        if (result is null)
        {
            return;
        }
        // Always update the global default; also retarget the active archive if there is one.
        _settings.SplitByDefault = result.Enabled;
        _settings.PartSizeMB = result.PartSizeMB;
        _settings.Save();
        if (owner is not null)
        {
            owner.Split = result;
            MarkDirty(owner); // the on-disk layout will change on save
        }
        StatusText.Text = result.Enabled
            ? $"Splitting on at {result.PartSizeMB} MB per file (applies on save)"
            : "Splitting off (single file, applies on save)";
    }

    // Per-level compression throughput (raw MB/s), derived from a measured benchmark on the
    // item set. Estimated time = rawBytes / throughput, scaled to the archive being saved. That is
    // the cost of a FULL recompress (every entry encoded again); an ordinary save only encodes new
    // and changed entries and copies the rest.
    private static readonly (int Level, string Name, double MBps)[] CompLevels =
    {
        (1, "Fastest", 190.0),
        (3, "Fast", 167.0),
        (6, "Balanced", 82.0),
        (9, "High", 60.0),
        (19, "Maximum", 3.9),
    };

    private static string EstimateSaveText(double mbps, long rawBytes)
    {
        double secs = rawBytes / (mbps * 1_000_000.0);
        if (secs < 1) return "<1s";
        if (secs < 60) return $"~{secs:0.#}s";
        return $"~{secs / 60:0.#}m";
    }

    // When the Compression submenu opens, label each level with the estimated time to recompress
    // the archive currently being worked on (its uncompressed size) at that level: what the next
    // save costs after picking a level other than the one the archive is stored at, and what
    // Recompress archive costs at the current one ("*" marks the current setting).
    private void OnCompressionOpened(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var owner = _activeOwner ?? _open.FirstOrDefault();
        long raw = owner is null ? 0 : owner.Archive.EntriesUnsorted().Sum(x => (long)x.RawSize);
        if (CompressionItem is null)
        {
            return;
        }
        foreach (var mi in CompressionItem.Items.OfType<MenuItem>())
        {
            if (mi.Tag is string tag && int.TryParse(tag, out int level))
            {
                var spec = CompLevels.First(c => c.Level == level);
                string estimate = raw > 0 ? $"   recompress {EstimateSaveText(spec.MBps, raw)}" : "";
                string mark = level == _settings.CompressionLevel ? "  *" : "";
                mi.Header = $"{spec.Name} ({level}){estimate}{mark}";
            }
        }
    }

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
        if (w <= 0 || h <= 0 || entry.Raw.Length != w * h * 4)
        {
            return (false, "This spritesheet has no viewable pixel data.");
        }

        var backdropNames = new[] { "Dark", "Light", "Grey" };
        int backdrop = backdropOverride ?? Math.Max(0, System.Array.IndexOf(backdropNames, _settings.CanvasBackdrop));
        int slash = entry.Path.LastIndexOf('/');
        string name = slash >= 0 ? entry.Path[(slash + 1)..] : entry.Path;

        // Only one animation window at a time - reopen it for the current entry.
        _animationWindow?.Close();
        var window = new AnimationWindow(BitmapUtil.FromRgbaImmutable(entry.Raw, w, h), entry.Raw, sheet.Frames, name, backdrop);
        _animationWindow = window;
        window.Closed += (_, _) => { if (ReferenceEquals(_animationWindow, window)) _animationWindow = null; };
        window.Show(this);
        return (true, $"Animation open for {name}.");
    }

    private void OnSave(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => SaveActive();

    private void SaveActive()
    {
        if (_activeOwner is { } owner)
        {
            SaveOwner(owner);
        }
    }

    private void ShowManifest(OpenArchive owner)
    {
        SupersedeView();
        _currentCanvas = null;
        _currentFrameEditor = null;
        _currentEntry = null;
        BreadcrumbActions.Content = null;

        TabIcon.Source = _jsonIcon;
        TabLabel.Text = "manifest";
        TabStrip.IsVisible = true;
        BreadcrumbText.Text = $"{owner.BaseName}  -  {owner.Archive.Count} entries (read-only manifest)";
        Breadcrumb.IsVisible = true;

        ViewerHost.Content = new AvaloniaEdit.TextEditor
        {
            Document = new AvaloniaEdit.Document.TextDocument(BuildManifestText(owner)),
            IsReadOnly = true,
            ShowLineNumbers = true,
            FontFamily = new FontFamily("Cascadia Code, Consolas, monospace"),
            FontSize = 12.5,
            Background = Brushes.Transparent,
            Padding = new Thickness(8, 6),
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
    }

    private static string BuildManifestText(OpenArchive owner)
    {
        var sb = new StringBuilder();
        var entries = owner.Archive.Entries();
        long raw = 0, stored = 0;
        foreach (var e in entries) { raw += (long)e.RawSize; stored += (long)e.StoredSize; }
        sb.Append($"# {owner.BaseName}\n");
        sb.Append($"# {entries.Count} entries    {raw:N0} raw / {stored:N0} stored");
        if (owner.Archive.Encryption != EncryptionAlgo.None) sb.Append("    [encrypted]");
        sb.Append("\n#\n");
        foreach (var e in entries)
        {
            sb.Append($"{e.Path}\n    {e.Type.ToString().ToLowerInvariant()}  {e.RawSize:N0} / {e.StoredSize:N0}  [{Format.FlagLetters(e.OnDiskFlags)}]");
            if (e.Type == EntryType.Spritesheet && e.Sheet is { } s)
            {
                sb.Append($"  {s.SheetW}x{s.SheetH}  {s.Frames.Count} frames");
            }
            else if (e.Type == EntryType.Image && e.Image is { } im)
            {
                sb.Append($"  {im.Width}x{im.Height}");
            }
            else if (e.Type == EntryType.Audio && e.Audio is { } au)
            {
                sb.Append($"  {au.SampleRate}Hz {au.Channels}ch");
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private void UpdateStatus()
    {
        _keysWindow?.Refresh(); // "used by" follows the open archives
        if (_open.Count == 0)
        {
            TitleArchive.Text = "";
            StatusText.Text = "Open a .hba archive to begin.";
            StatusRight.Text = "";
            return;
        }
        int entries = _open.Sum(o => o.Archive.Count);
        long raw = 0, stored = 0;
        foreach (var o in _open)
        {
            foreach (var e in o.Archive.EntriesUnsorted())
            {
                raw += (long)e.RawSize;
                stored += (long)e.StoredSize;
            }
        }
        int encrypted = _open.Count(o => o.Archive.Encryption != EncryptionAlgo.None);
        TitleArchive.Text = (_open.Count == 1 ? System.IO.Path.GetFileName(_open[0].Path) : $"{_open.Count} archives")
            + (encrypted == 0 ? "" : _open.Count == 1 ? "  [encrypted]" : $"  [{encrypted} encrypted]");
        StatusText.Text = $"{_open.Count} archive{(_open.Count == 1 ? "" : "s")}, {entries} entries"
            + (encrypted == 0 ? "" : _open.Count == 1 ? ", encrypted" : $", {encrypted} encrypted");
        // StatusText is overwritten by every action's message; the right-hand text and the title are
        // only set here, so they keep showing that an open archive is encrypted.
        StatusRight.Text = (encrypted == 0 ? "" : _open.Count == 1 ? "encrypted  |  " : $"{encrypted} encrypted  |  ")
            + $"{raw:N0} raw  /  {stored:N0} stored";
    }

    private async void OnCloseAll(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        foreach (var owner in _open.ToList())
        {
            if (!await ConfirmCloseAsync(owner))
            {
                return;
            }
        }
        // Each archive leaves through RemoveArchive, so its undo stacks, the active pointer and the
        // viewer are detached and its file handles are closed.
        foreach (var owner in _open.ToList())
        {
            RemoveArchive(owner);
        }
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

    // --- editor tab / viewers --------------------------------------------------------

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
    // pixels match its dimensions, or the text of a data entry. Other kinds need only the payload.
    private sealed record DecodedView(Bitmap? Bitmap, string? Text);

    // Drops any view still being decoded: the viewer is being torn down or replaced by something
    // other than an entry (the manifest, a placeholder).
    private void SupersedeView() => _viewGeneration++;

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
        BreadcrumbActions.Content = null;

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
        ShowPlaceholder($"Could not read {entry.Path}: {ex.Message}");
        StatusText.Text = $"Could not read {entry.Path}: {ex.Message}";
    }

    // The thread-pool half of a view: decodes the payload and prepares what is costly to build from
    // it. Reads only the entry; touches no UI or window state.
    private static DecodedView DecodeForView(Entry entry)
    {
        byte[]? raw = entry.Raw;
        raw ??= entry.Raw; // guard kept from the upstream race WB-0041 (hba-lib now never returns null)
        if (entry.Type == EntryType.Data)
        {
            return new DecodedView(null, IsFontPath(entry.Path) ? null : SafeText(raw));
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

            var editor = new FrameEditorView(canvas, entry, () => SaveOwner(owner), () => { MarkDirty(owner); _animationWindow?.RefreshFrames(); }, coalesce => PushUndoFor(entry, coalesce));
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
                if (owner is null)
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

        // Audio: a play / pause / stop transport with a seekable scrub bar.
        if (entry.Type == EntryType.Audio)
        {
            return new AudioPlayerView(entry);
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

    // --- New archive -----------------------------------------------------------------

    private async void OnNew(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "New .hba archive",
            SuggestedFileName = "new.hba",
            DefaultExtension = "hba",
            FileTypeChoices = new[] { new FilePickerFileType("HBA archive") { Patterns = new[] { "*.hba" } } },
        });
        if (file is null)
        {
            return;
        }
        string path = file.Path.LocalPath;
        try
        {
            new Archive().Save(path, System.Array.Empty<byte>());
        }
        catch (System.Exception ex)
        {
            StatusText.Text = $"New failed: {ex.Message}";
            return;
        }
        await LoadArchiveAsync(path);
    }

    // --- Context menu ----------------------------------------------------------------

    private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        var item = FindTreeViewItem(e.Source as Visual);
        if (item?.DataContext is not TreeNode node)
        {
            return;
        }
        if (node.IsManifest)
        {
            return; // the synthesized manifest listing is read-only
        }
        // A sprite frame node gets its own per-frame menu (center pivot / delete that frame).
        if (node.IsFrame)
        {
            if (node.Entry is { } fe && node.Owner is { } fo)
            {
                item.IsSelected = true;
                var fmenu = new ContextMenu();
                AddSingleFrameItems(fmenu.Items, fe, fo, node.FrameIndex);
                fmenu.Open(item);
                e.Handled = true;
            }
            return;
        }
        item.IsSelected = true;
        BuildContextMenu(node).Open(item);
        e.Handled = true;
    }

    private static TreeViewItem? FindTreeViewItem(Visual? visual)
    {
        while (visual is not null and not TreeViewItem)
        {
            visual = Avalonia.VisualTree.VisualExtensions.GetVisualParent(visual);
        }
        return visual as TreeViewItem;
    }

    private static MenuItem Mi(string header, System.Action action)
    {
        var mi = new MenuItem { Header = header };
        mi.Click += (_, _) => action();
        return mi;
    }

    private static MenuItem MiDanger(string header, System.Action action)
    {
        var mi = Mi(header, action);
        mi.Classes.Add("danger");
        return mi;
    }

    private ContextMenu BuildContextMenu(TreeNode node)
    {
        var menu = new ContextMenu();
        if (node.Entry is { } entry)
        {
            menu.Items.Add(Mi("Replace...", () => ReplaceEntry(node)));
            menu.Items.Add(Mi("Extract...", () => ExtractEntry(node)));
            menu.Items.Add(Mi("Rename...", () => RenameNode(node)));

            // Image tools: auto-detect frame rectangles from the pixels, and batch pivot edits
            // over a sheet's frames. Only shown when the entry actually carries viewable pixels.
            bool hasPixels = entry.Type is EntryType.Image or EntryType.Spritesheet
                             && IsExtractableImage(entry, out _, out _);
            bool hasFrames = entry is { Type: EntryType.Spritesheet, Sheet.Frames.Count: > 0 };
            if (hasPixels || hasFrames)
            {
                menu.Items.Add(new Separator());
                if (hasPixels)
                {
                    menu.Items.Add(Mi("Auto rectangle", () => AutoRectangle(node)));
                    if (!hasFrames)
                    {
                        // No frames yet -> still offer import; it creates them (promoting a plain image).
                        menu.Items.Add(Mi("Import frame data (JSON)...", () => ImportFramesJson(node)));
                    }
                }
                if (hasFrames)
                {
                    var allFrames = new MenuItem { Header = "All frames" };
                    allFrames.Items.Add(Mi("Center pivot", () => CenterAllPivots(node)));
                    allFrames.Items.Add(Mi("Arrange / compact...", () => ArrangeFrames(node)));
                    allFrames.Items.Add(new Separator());
                    allFrames.Items.Add(Mi("Export frame data (JSON)...", () => ExportFramesJson(node)));
                    allFrames.Items.Add(Mi("Import frame data (JSON)...", () => ImportFramesJson(node)));
                    allFrames.Items.Add(new Separator());
                    allFrames.Items.Add(MiDanger("Delete all frames", () => DeleteAllFramesNode(node)));
                    menu.Items.Add(allFrames);
                }
            }

            menu.Items.Add(new Separator());
            menu.Items.Add(MiDanger("Delete", () => DeleteNode(node)));
        }
        else if (node.IsArchiveRoot)
        {
            menu.Items.Add(Mi("Save", () => { if (node.Owner is not null) SaveOwner(node.Owner); }));
            menu.Items.Add(Mi("Recompress archive", () => RecompressOwner(node.Owner)));
            menu.Items.Add(new Separator());
            menu.Items.Add(Mi("Add File...", () => AddFile(node)));
            menu.Items.Add(Mi("New Folder...", () => NewFolder(node)));
            menu.Items.Add(Mi("Extract All...", () => ExtractFolder(node)));
            menu.Items.Add(Mi("Reveal in Explorer", () => Reveal(node)));
            menu.Items.Add(new Separator());
            menu.Items.Add(Mi("Close", () => CloseArchive(node)));
        }
        else
        {
            menu.Items.Add(Mi("Add File...", () => AddFile(node)));
            menu.Items.Add(Mi("New Folder...", () => NewFolder(node)));
            menu.Items.Add(Mi("Extract Folder...", () => ExtractFolder(node)));
            menu.Items.Add(Mi("Rename...", () => RenameNode(node)));
            menu.Items.Add(new Separator());
            menu.Items.Add(MiDanger("Delete", () => DeleteNode(node)));
        }
        return menu;
    }

    // --- CRUD handlers ---------------------------------------------------------------

    // An image / spritesheet entry whose decoded payload is exactly w*h*4 RGBA bytes can be
    // re-encoded to a real image file on extract; anything else is written as raw bytes.
    private static bool IsExtractableImage(Entry entry, out int width, out int height)
    {
        width = entry.Type == EntryType.Spritesheet ? entry.Sheet?.SheetW ?? 0
              : entry.Type == EntryType.Image ? entry.Image?.Width ?? 0 : 0;
        height = entry.Type == EntryType.Spritesheet ? entry.Sheet?.SheetH ?? 0
               : entry.Type == EntryType.Image ? entry.Image?.Height ?? 0 : 0;
        return width > 0 && height > 0 && (long)entry.RawSize == (long)width * height * 4;
    }

    private async void ExtractEntry(TreeNode node)
    {
        if (node.Entry is not { } entry)
        {
            return;
        }

        if (IsExtractableImage(entry, out int w, out int h))
        {
            // Offer the transparency-preserving formats; the picked extension decides encoding.
            string baseName = node.Name;
            int dot = baseName.LastIndexOf('.');
            if (dot > 0) baseName = baseName[..dot];
            var choices = new System.Collections.Generic.List<FilePickerFileType>
            {
                new("PNG image") { Patterns = new[] { "*.png" } },
                new("WebP image") { Patterns = new[] { "*.webp" } },
            };
            string preferred = BitmapUtil.NormalizeImageFormat(_settings.ExtractImageFormat);
            if (preferred == "webp") { (choices[0], choices[1]) = (choices[1], choices[0]); }

            var imgFile = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Extract image",
                SuggestedFileName = $"{baseName}.{preferred}",
                FileTypeChoices = choices,
                DefaultExtension = preferred,
            });
            if (imgFile is null)
            {
                return;
            }
            string fmt = imgFile.Path.LocalPath.EndsWith(".webp", System.StringComparison.OrdinalIgnoreCase) ? "webp" : "png";
            try
            {
                byte[] encoded = BitmapUtil.EncodeRgba(entry.Raw, w, h, fmt);
                await System.IO.File.WriteAllBytesAsync(imgFile.Path.LocalPath, encoded);
                StatusText.Text = $"Extracted {entry.Path} as {fmt.ToUpperInvariant()}";
            }
            catch (System.Exception ex)
            {
                StatusText.Text = $"Extract failed: {ex.Message}";
            }
            return;
        }

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Extract entry",
            SuggestedFileName = node.Name,
        });
        if (file is null)
        {
            return;
        }
        try
        {
            await System.IO.File.WriteAllBytesAsync(file.Path.LocalPath, entry.Raw);
            StatusText.Text = $"Extracted {entry.Path}";
        }
        catch (System.Exception ex)
        {
            // A corrupt entry, an archive closed while the picker was up, or an unwritable target.
            StatusText.Text = $"Extract failed: {ex.Message}";
        }
    }

    private async void ExtractFolder(TreeNode node)
    {
        if (node.Owner is not { } owner)
        {
            return;
        }
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Extract to folder",
            AllowMultiple = false,
        });
        if (folders.Count == 0)
        {
            return;
        }
        string outRoot = folders[0].Path.LocalPath;
        string prefix = node.IsArchiveRoot ? "" : node.FullPath + "/";
        string imgFmt = BitmapUtil.NormalizeImageFormat(_settings.ExtractImageFormat);
        int count = 0;
        int images = 0;
        try
        {
            foreach (var e in owner.Archive.Entries())
            {
                if (prefix.Length > 0 && !e.Path.StartsWith(prefix))
                {
                    continue;
                }
                if (!_open.Contains(owner))
                {
                    // Closed (or replaced by a reload) during an await below: its files are
                    // released, so the remaining payloads can no longer be read.
                    StatusText.Text = $"Extract stopped after {count} entries: {owner.BaseName} was closed.";
                    return;
                }
                string rel = prefix.Length > 0 ? e.Path.Substring(prefix.Length) : e.Path;

                byte[] bytes;
                if (IsExtractableImage(e, out int w, out int h))
                {
                    // Give images a real extension so the extracted tree is directly viewable.
                    rel = rel + "." + imgFmt;
                    bytes = BitmapUtil.EncodeRgba(e.Raw, w, h, imgFmt);
                    images++;
                }
                else
                {
                    bytes = e.Raw;
                }

                string dest = System.IO.Path.Combine(outRoot, rel.Replace('/', System.IO.Path.DirectorySeparatorChar));
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(dest)!);
                await System.IO.File.WriteAllBytesAsync(dest, bytes);
                e.Unload(); // keep folder extraction of a huge archive from resident-decoding everything
                count++;
            }
        }
        catch (System.Exception ex)
        {
            // A corrupt entry (its payload is hash-checked as it is read) or an unwritable target.
            StatusText.Text = $"Extract failed after {count} entries: {ex.Message}";
            return;
        }
        StatusText.Text = $"Extracted {count} entries ({images} images as {imgFmt.ToUpperInvariant()}) to {outRoot}";
    }

    private async void RenameNode(TreeNode node)
    {
        if (node.Owner is not { } owner)
        {
            return;
        }
        string old = node.FullPath;
        int slash = old.LastIndexOf('/');
        string parent = slash >= 0 ? old.Substring(0, slash) : "";
        string current = slash >= 0 ? old.Substring(slash + 1) : old;
        string? name = await InputDialog.Show(this, "Rename", "New name:", current);
        if (string.IsNullOrWhiteSpace(name) || name == current)
        {
            return;
        }
        string newPath = parent.Length == 0 ? name : parent + "/" + name;
        try
        {
            owner.Archive.Move(old, newPath);
        }
        catch (System.Exception ex)
        {
            StatusText.Text = $"Rename failed: {ex.Message}";
            return;
        }
        AfterStructuralEdit(owner);
    }

    private async void DeleteNode(TreeNode node)
    {
        if (node.Owner is not { } owner)
        {
            return;
        }
        string what = node.Entry is not null
            ? $"\"{node.FullPath}\""
            : $"folder \"{node.FullPath}\" and everything under it";
        if (!await ConfirmDialog.Ask(this, "Delete", $"Delete {what}?", "Delete"))
        {
            return;
        }
        if (node.Entry is { } entry)
        {
            owner.Archive.Remove(entry.Path);
        }
        else
        {
            owner.Archive.RemoveWhere(node.FullPath);
        }
        TabStrip.IsVisible = false;
        Breadcrumb.IsVisible = false;
        AfterStructuralEdit(owner);
    }

    private static bool IsImagePath(string path) =>
        path.EndsWith(".png", System.StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".webp", System.StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".bmp", System.StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".jpg", System.StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".jpeg", System.StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".gif", System.StringComparison.OrdinalIgnoreCase);

    // Builds an archive entry from a file's bytes. An image file (by source extension) is decoded to
    // straight-alpha RGBA and stored as an Image entry, so it renders and can be sliced with Auto
    // rectangle - matching how .hba stores images (decoded pixels, not the encoded file). Anything
    // else (or an image that fails to decode) is stored as raw Data. The Path is assigned by the
    // caller (which uses the resulting Type to decide whether to keep the extension).
    private static Entry MakeEntry(string sourcePath, byte[] bytes)
    {
        if (IsImagePath(sourcePath))
        {
            try
            {
                var (rgba, w, h) = BitmapUtil.DecodeRgba(bytes);
                if (w > 0 && h > 0)
                {
                    return new Entry
                    {
                        Type = EntryType.Image,
                        Raw = rgba,
                        Image = new ImageMeta { Width = (ushort)w, Height = (ushort)h, LogicalW = (ushort)w, LogicalH = (ushort)h },
                    };
                }
            }
            catch
            {
                // not a decodable image after all - fall through to raw Data
            }
        }
        return new Entry { Type = EntryType.Data, Raw = bytes };
    }

    // The stored entry path: an Image entry becomes raw RGBA (no longer a file format), so it is
    // stored extension-less; anything kept in its own format - data/json, fonts, audio, or an image
    // that failed to decode and stayed raw Data - keeps its extension (the viewer and game paths
    // rely on it). Only strips a trailing image extension.
    private static string NamePathFor(string desiredPath, EntryType type) =>
        type == EntryType.Image && IsImagePath(desiredPath)
            ? desiredPath[..desiredPath.LastIndexOf('.')]
            : desiredPath;

    private async void AddFile(TreeNode node)
    {
        if (node.Owner is not { } owner)
        {
            return;
        }
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Add file to archive",
            AllowMultiple = false,
        });
        if (files.Count == 0)
        {
            return;
        }
        string local = files[0].Path.LocalPath;
        byte[] bytes = await System.IO.File.ReadAllBytesAsync(local);
        // Decode up-front so the suggested name reflects whether the file actually became a
        // format-less Image (extension dropped) or stayed in its own format (extension kept).
        var entry = MakeEntry(local, bytes);
        string prefix = node.IsArchiveRoot ? "" : node.FullPath;
        string baseName = entry.Type == EntryType.Image
            ? System.IO.Path.GetFileNameWithoutExtension(local)
            : System.IO.Path.GetFileName(local);
        string suggested = prefix.Length == 0 ? baseName : prefix + "/" + baseName;
        string? target = await InputDialog.Show(this, "Add file", "Entry path in archive:", suggested);
        if (string.IsNullOrWhiteSpace(target))
        {
            return;
        }
        entry.Path = NamePathFor(target, entry.Type);
        if (owner.Archive.Contains(entry.Path))
        {
            owner.Archive.Remove(entry.Path);
        }
        owner.Archive.Add(entry);
        AfterStructuralEdit(owner);
        StatusText.Text = entry.Type == EntryType.Image
            ? $"Added {entry.Path} (image {entry.Image!.Width}x{entry.Image.Height})"
            : $"Added {entry.Path} ({bytes.Length:N0} bytes)";
    }

    // Creates a virtual folder node in the tree. Folders are path-derived, so an empty one is
    // transient - it becomes real once a file is added under it (Add File defaults into it).
    private async void NewFolder(TreeNode node)
    {
        if (node.Owner is not { } owner)
        {
            return;
        }
        string prefix = node.IsArchiveRoot ? "" : node.FullPath;
        string? name = await InputDialog.Show(this, "New Folder", "Folder name:", "new_folder");
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }
        name = name.Trim().Trim('/');
        if (name.Length == 0)
        {
            return;
        }
        if (node.Children.Any(c => c.IsFolder && !c.IsManifest && c.Name == name))
        {
            StatusText.Text = "A folder with that name already exists.";
            return;
        }
        string full = prefix.Length == 0 ? name : prefix + "/" + name;
        node.Children.Add(new TreeNode { Name = name, FullPath = full, Owner = owner });
        node.IsExpanded = true;
        StatusText.Text = $"Created folder {full}  (add a file to keep it)";
    }

    // Replaces an existing entry's content in place (same path). Images/spritesheets decode the
    // chosen PNG/BMP to RGBA and update dimensions; other types take the raw bytes.
    private async void ReplaceEntry(TreeNode node)
    {
        if (node.Owner is not { } owner || node.Entry is not { } entry)
        {
            return;
        }
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Replace {node.Name}",
            AllowMultiple = false,
        });
        if (files.Count == 0)
        {
            return;
        }
        try
        {
            byte[] bytes = await System.IO.File.ReadAllBytesAsync(files[0].Path.LocalPath);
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
        catch (System.Exception ex)
        {
            StatusText.Text = $"Replace failed: {ex.Message}";
            return;
        }
        MarkDirty(owner);
        ShowEntry(entry, owner); // refresh the viewer with the new content
        StatusText.Text = $"Replaced {entry.Path}";
    }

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

    // Crops a frame's rectangle out of the sheet's straight-RGBA pixels into a tight W*H*4 buffer.
    private static byte[] CropFrameRgba(byte[] sheet, int sheetW, int sheetH, Frame f)
    {
        var dst = new byte[f.W * f.H * 4];
        Pixels.CopyRect(sheet, sheetW, sheetH, f.X, f.Y, dst, f.W, f.H, 0, 0, f.W, f.H);
        return dst;
    }

    // Writes a W*H*4 buffer into a copy of the sheet at the frame's position, returning the new
    // pixels (never mutates the original array - undo snapshots share it by reference).
    private static byte[] SheetWithFrameReplaced(byte[] sheet, int sheetW, int sheetH, Frame f, byte[] src)
    {
        var dst = (byte[])sheet.Clone();
        Pixels.CopyRect(src, f.W, f.H, 0, 0, dst, sheetW, sheetH, f.X, f.Y, f.W, f.H);
        return dst;
    }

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
            byte[] encoded = BitmapUtil.EncodeRgba(CropFrameRgba(entry.Raw, w, h, f), f.W, f.H, fmt);
            System.IO.File.WriteAllBytes(destFile, encoded);
        }
        catch (System.Exception ex) { return (false, $"extract failed: {ex.Message}"); }
        return (true, $"Extracted frame {index} ({f.W}x{f.H}) as {fmt.ToUpperInvariant()} to {destFile}.");
    }

    private (bool Ok, string Msg) ReplaceFrameCore(Entry entry, OpenArchive owner, int index, byte[] imageBytes)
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
        byte[] rgba; int iw, ih;
        try { (rgba, iw, ih) = BitmapUtil.DecodeRgba(imageBytes); }
        catch (System.Exception ex) { return (false, $"could not decode image: {ex.Message}"); }
        if (iw != f.W || ih != f.H)
        {
            return (false, $"image is {iw}x{ih} but frame {index} is {f.W}x{f.H} - the replacement must match the frame size exactly.");
        }
        PushUndoFor(entry, false);
        entry.Raw = SheetWithFrameReplaced(entry.Raw, w, h, f, rgba);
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
        var result = await ArrangeDialog.Show(this, entry.Raw, w, h, entry.Sheet!.Frames);
        if (result is not null)
        {
            StatusText.Text = ApplyArrangeResult(entry, owner, result).Msg;
        }
    }

    // Applies a packed result to the sheet in place (new pixels + size + frame table). Shared by
    // the arrange dialog's Apply and the arrange_frames tool.
    private (bool Ok, string Msg) ApplyArrangeResult(Entry entry, OpenArchive owner, ArrangeResult result)
    {
        if (entry.Sheet is not { } sheet)
        {
            return (false, "Arrange needs a spritesheet entry.");
        }
        PushUndoFor(entry, false);
        entry.Raw = result.Rgba;
        entry.ContentHash = Hba.Core.Hashing.HashContent(entry.Raw);
        sheet.SheetW = (ushort)result.Width;
        sheet.SheetH = (ushort)result.Height;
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

    // --- global key + view toggles ---------------------------------------------------

    private void OnGlobalKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            switch (e.Key)
            {
                case Key.S: SaveActive(); e.Handled = true; break;
                case Key.Z: StatusText.Text = DoUndo().Msg; e.Handled = true; break;
                case Key.Y: StatusText.Text = DoRedo().Msg; e.Handled = true; break;
            }
        }
        if (e.Key is Key.LeftCtrl or Key.RightCtrl) _ctrlDown = true;
        if (e.Key is Key.LeftShift or Key.RightShift) _shiftDown = true;
        _currentCanvas?.SetActiveModifiers(_ctrlDown, _shiftDown);
    }

    private void OnGlobalKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.LeftCtrl or Key.RightCtrl) _ctrlDown = false;
        if (e.Key is Key.LeftShift or Key.RightShift) _shiftDown = false;
        _currentCanvas?.SetActiveModifiers(_ctrlDown, _shiftDown);
    }

    private void OnToggleCrosshair(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _settings.ShowCrosshair = !_settings.ShowCrosshair;
        _settings.Save();
        UpdateCrosshairHeader();
        _currentCanvas?.SetCrosshair(_settings.ShowCrosshair);
        StatusText.Text = _settings.ShowCrosshair ? "Crosshair on" : "Crosshair off";
    }

    private void UpdateCrosshairHeader()
    {
        if (CrosshairItem is not null)
        {
            CrosshairItem.Header = _settings.ShowCrosshair ? "✓ Crosshair" : "Crosshair";
        }
    }

    private void Reveal(TreeNode node)
    {
        if (node.Owner is null)
        {
            return;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{node.Owner.Path}\"",
                UseShellExecute = true,
            });
        }
        catch
        {
            // ignore shell failures
        }
    }

    private async void CloseArchive(TreeNode node)
    {
        if (node.Owner is not { } owner)
        {
            return;
        }
        if (!await ConfirmCloseAsync(owner))
        {
            return;
        }
        RemoveArchive(owner);
    }

    // Returns true if the archive may be closed (not dirty, or the user chose Save/Discard).
    private async System.Threading.Tasks.Task<bool> ConfirmCloseAsync(OpenArchive owner)
    {
        if (!IsDirty(owner))
        {
            return true;
        }
        var result = await ConfirmDialog.Show(this, "Unsaved changes",
            $"\"{owner.BaseName}\" has unsaved changes. Save before closing?");
        return result switch
        {
            ConfirmResult.Save => await SaveArchiveAsync(owner) is not null,
            ConfirmResult.Discard => true,
            _ => false,
        };
    }

    private void RemoveArchive(OpenArchive owner)
    {
        DetachOwner(owner, null); // drop undo stacks + the active pointer + the viewer if it showed this archive
        int idx = _open.IndexOf(owner);
        if (idx >= 0)
        {
            _open.RemoveAt(idx);
            _roots.RemoveAt(idx);
        }
        ReleaseArchive(owner); // its file handles: the files can now be renamed or deleted from outside
        SupersedeView(); // the viewer is cleared below: a decode still running must not refill it
        TabStrip.IsVisible = false;
        Breadcrumb.IsVisible = false;
        ShowPlaceholder(_open.Count == 0 ? "Open a .hba archive to browse its contents." : "Select an entry to inspect it.");
        UpdateStatus();
    }

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        // Never let the window die while a save is writing to disk - a teardown mid-write is
        // exactly the torn-save incident this guards against. The close re-fires once saves drain.
        if (_savesInFlight > 0)
        {
            e.Cancel = true;
            StatusText.Text = "A save is writing to disk; the window will close when it finishes.";
            if (!_closeQueued)
            {
                _closeQueued = true;
                var waiter = new Avalonia.Threading.DispatcherTimer { Interval = System.TimeSpan.FromMilliseconds(100) };
                waiter.Tick += (_, _) =>
                {
                    if (_savesInFlight > 0)
                    {
                        return;
                    }
                    waiter.Stop();
                    _closeQueued = false;
                    Close();
                };
                waiter.Start();
            }
            return;
        }
        if (!_forceClose && _open.Any(IsDirty))
        {
            e.Cancel = true;
            foreach (var owner in _open.ToList())
            {
                if (!await ConfirmCloseAsync(owner))
                {
                    return; // user cancelled -> keep the window open
                }
            }
            _forceClose = true;
            Close();
            return;
        }
        base.OnClosing(e);
    }
}
