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
    private readonly TreeIcons _treeIcons; // the explorer's row icons, handed to ArchiveTree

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
        _treeIcons = new TreeIcons(_jsonIcon, _imageIcon, _soundIcon, _fontIcon);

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

        // Ctrl+S saves; Ctrl+Z / Ctrl+Y undo/redo the current sheet; Ctrl+C copies the selected entry
        // or frame (unless a focused text editor already handled the key). Key up/down also feeds the canvas legend's modifier highlight.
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
        // Nothing is closed while any archive is being extracted (checked again after the prompts).
        if (_open.FirstOrDefault(o => o.Extracting) is { } busy)
        {
            ExtractBusy(busy);
            return;
        }
        foreach (var owner in _open.ToList())
        {
            if (!await ConfirmCloseAsync(owner))
            {
                return;
            }
        }
        if (_open.FirstOrDefault(o => o.Extracting) is { } late)
        {
            ExtractBusy(late);
            return;
        }
        // Each archive leaves through RemoveArchive, so its undo stacks, the active pointer and the
        // viewer are detached and its file handles are closed.
        foreach (var owner in _open.ToList())
        {
            RemoveArchive(owner);
        }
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
                // Copy the selected entry / frame, unless a text input has focus (HandleCopyShortcut).
                case Key.C when e.KeyModifiers == KeyModifiers.Control: e.Handled = HandleCopyShortcut(); break;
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

    private async void CloseArchive(TreeNode node)
    {
        if (node.Owner is not { } owner)
        {
            return;
        }
        if (ExtractBusy(owner) is not null || !await ConfirmCloseAsync(owner) || ExtractBusy(owner) is not null)
        {
            return; // checked again after the prompt: an extract may have started while it was up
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
        // The viewer is cleared, and with it the current entry (even one of another archive): what
        // get_state reports as current must be what is on screen (WB-0024).
        ClearCurrentView(_open.Count == 0 ? "Open a .hba archive to browse its contents." : "Select an entry to inspect it.");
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
