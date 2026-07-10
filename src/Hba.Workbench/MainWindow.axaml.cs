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
    private byte[] _key = System.Array.Empty<byte>();
    private readonly Settings _settings = Settings.Load();

    private bool IsDark => Application.Current?.ActualThemeVariant == ThemeVariant.Dark;

    private SpriteCanvas? _currentCanvas;
    private FrameEditorView? _currentFrameEditor;
    private AnimationWindow? _animationWindow;
    private Entry? _currentEntry;
    private bool _forceClose;
    private bool _activateOnOpen;
    private OpenArchive? _activeOwner;
    private IntegrationController? _integration;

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
        ShowPlaceholder("Open a .hba archive to browse its contents.");

        // Single-click a folder row (anywhere, not just the chevron) to expand/collapse it.
        Explorer.AddHandler(Gestures.TappedEvent, OnTreeTapped, Avalonia.Interactivity.RoutingStrategies.Bubble);
        Explorer.ContextRequested += OnContextRequested;
        Opened += OnWindowOpened;

        // Ctrl+S saves the active archive (unless a focused editor already handled it).
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.S && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                SaveActive();
                e.Handled = true;
            }
        };

        InitIntegration();
        Closed += (_, _) => _integration?.Dispose();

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
    // connection details so the launching agent can attach to THIS instance.
    private ForwardResponse HandleForward(ForwardRequest req)
    {
        return Avalonia.Threading.Dispatcher.UIThread.Invoke(() =>
        {
            var opened = new System.Collections.Generic.List<string>();
            foreach (var f in req.Files)
            {
                if (LoadArchive(f))
                {
                    opened.Add(f);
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
        });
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

    // Opens archives passed on the command line (file association / "exe path.hba ...").
    public void OpenFromArgs(string[] args)
    {
        foreach (var arg in args)
        {
            if (!string.IsNullOrWhiteSpace(arg) && System.IO.File.Exists(arg))
            {
                LoadArchive(System.IO.Path.GetFullPath(arg));
                _activateOnOpen = true;
            }
        }
    }

    // When launched to open a file, bring the window to the foreground so it isn't buried.
    private void OnWindowOpened(object? sender, System.EventArgs e)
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
            LoadArchive(files[0].Path.LocalPath);
        }
    }

    private async void OnKeyClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open 32-byte keyfile",
            AllowMultiple = false,
        });
        if (files.Count == 0)
        {
            return;
        }
        var bytes = await System.IO.File.ReadAllBytesAsync(files[0].Path.LocalPath);
        if (bytes.Length != Format.AeadKeySize)
        {
            StatusText.Text = $"Keyfile must be {Format.AeadKeySize} bytes (got {bytes.Length}).";
            return;
        }
        _key = bytes;
        StatusText.Text = "Key loaded (used for the next Open).";
    }

    // Opens an archive and ADDS it to the tree as a new root (refreshing it if already open).
    // Returns true on success; on failure the reason is left in StatusText.
    private bool LoadArchive(string path)
    {
        try
        {
            var archive = Archive.Open(path, _key);
            var owner = new OpenArchive(path, archive, _key)
            {
                BaseName = System.IO.Path.GetFileName(path),
                CleanHash = ComputeStateHash(archive),
                // A spanned archive reports its own cap; otherwise fall back to the global default.
                Split = archive.IsSpanned
                    ? new SplitConfig(true, (int)System.Math.Max(1, archive.PartSizeBytes / (1024 * 1024)))
                    : new SplitConfig(_settings.SplitByDefault, _settings.PartSizeMB),
            };
            var root = new TreeNode
            {
                Name = owner.BaseName,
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
                _open[existing] = owner;
                _roots[existing] = root;
            }
            else
            {
                _open.Add(owner);
                _roots.Add(root);
            }
            UpdateStatus();
            return true;
        }
        catch (System.Exception ex)
        {
            StatusText.Text = $"Could not open: {ex.Message}";
            return false;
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

    // Saves an archive to disk off the UI thread (level-19 zstd on a big archive is slow),
    // stamps the clean fingerprint, and refreshes its subtree. Returns false on failure.
    private async System.Threading.Tasks.Task<bool> SaveArchiveAsync(OpenArchive owner)
    {
        int level = _settings.CompressionLevel;
        // Splitting off => one huge part max, so SaveSplit writes a single .hba (and cleans up any
        // stale sidecars from a previous split). Splitting on => cap each file at PartSizeMB.
        long partMax = owner.Split.Enabled ? (long)owner.Split.PartSizeMB * 1024 * 1024 : long.MaxValue;
        string sizeNote = owner.Split.Enabled ? $", <={owner.Split.PartSizeMB}MB parts" : "";
        StatusText.Text = $"Saving {System.IO.Path.GetFileName(owner.Path)} (level {level}{sizeNote})...";
        SaveProgress.Value = 0;
        SaveProgress.IsVisible = true;
        var progress = new System.Progress<double>(p => SaveProgress.Value = p * 100);
        System.Collections.Generic.List<string> written;
        try
        {
            written = await System.Threading.Tasks.Task.Run(
                () => owner.Archive.SaveSplit(owner.Path, partMax, owner.Key, level, progress));
        }
        catch (System.Exception ex)
        {
            SaveProgress.IsVisible = false;
            StatusText.Text = $"Save failed: {ex.Message}";
            return false;
        }
        SaveProgress.IsVisible = false;
        if (written.Count > 1)
        {
            StatusText.Text = $"Saved {System.IO.Path.GetFileName(owner.Path)} across {written.Count} files (1 .hba + {written.Count - 1} .hbap parts)";
        }
        // Saving materialized every entry (compression reads them all); drop the reloadable ones
        // again so a big archive returns to its lean, just-opened footprint after a save.
        owner.Archive.UnloadAll();
        owner.CleanHash = ComputeStateHash(owner.Archive);
        RefreshRoot(owner);
        UpdateDirty(owner);
        UpdateStatus();
        return true;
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
        owner.Root.Name = IsDirty(owner) ? owner.BaseName + "  *" : owner.BaseName;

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
            if (await SaveArchiveAsync(owner))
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
            StatusText.Text = level >= 15 ? $"Compression level {level} (max ratio, slow saves)" : $"Compression level {level}";
        }
    }

    private void UpdateCompressionHeader()
    {
        if (CompressionItem is not null)
        {
            CompressionItem.Header = $"Compression: {_settings.CompressionLevel}";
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
    // item set. Estimated save time = rawBytes / throughput, scaled to the archive being saved.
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

    // When the Compression submenu opens, label each level with an estimated save time for the
    // archive currently being worked on (its uncompressed size).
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
                string estimate = raw > 0 ? $"   {EstimateSaveText(spec.MBps, raw)}" : "";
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
        var window = new AnimationWindow(BitmapUtil.FromRgba(entry.Raw, w, h), sheet.Frames, name, backdrop);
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
        TitleArchive.Text = _open.Count == 1 ? System.IO.Path.GetFileName(_open[0].Path) : $"{_open.Count} archives";
        StatusText.Text = $"{_open.Count} archive{(_open.Count == 1 ? "" : "s")}, {entries} entries";
        StatusRight.Text = $"{raw:N0} raw  /  {stored:N0} stored";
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
        _open.Clear();
        _roots.Clear();
        TabStrip.IsVisible = false;
        Breadcrumb.IsVisible = false;
        UpdateStatus();
        ShowPlaceholder("Open a .hba archive to browse its contents.");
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
        // A frame child node: make sure its sheet is shown, then select that frame.
        if (node.IsFrame && node.Entry is { } sheetEntry)
        {
            if (!ReferenceEquals(_currentEntry, sheetEntry))
            {
                ShowEntry(sheetEntry, node.Owner);
            }
            _currentFrameEditor?.SelectFrame(node.FrameIndex);
            return;
        }
        if (node.Entry is { } entry)
        {
            ShowEntry(entry, node.Owner);
        }
    }

    // --- editor tab / viewers --------------------------------------------------------

    private void ShowEntry(Entry entry, OpenArchive? owner)
    {
        TabIcon.Source = IconFor(entry);
        int slash = entry.Path.LastIndexOf('/');
        TabLabel.Text = slash >= 0 ? entry.Path[(slash + 1)..] : entry.Path;
        TabStrip.IsVisible = true;

        BreadcrumbText.Text =
            $"{entry.Path}        {entry.Type.ToString().ToLowerInvariant()}        " +
            $"raw {entry.RawSize:N0}  /  stored {entry.StoredSize:N0}  [{Format.FlagLetters(entry.OnDiskFlags)}]";
        Breadcrumb.IsVisible = true;

        // Free the payload of the entry we are navigating away from, so browsing a huge archive
        // keeps roughly one decoded entry resident rather than accumulating them all.
        if (_currentEntry is { } previous && !ReferenceEquals(previous, entry))
        {
            previous.Unload();
        }

        _currentCanvas = null;
        _currentFrameEditor = null;
        _currentEntry = entry;
        BreadcrumbActions.Content = null;
        ViewerHost.Content = BuildBody(entry, owner);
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

        if (entry.Type == EntryType.Spritesheet && owner is not null)
        {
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

            var editor = new FrameEditorView(canvas, entry, () => SaveOwner(owner), () => MarkDirty(owner));
            editor[Grid.RowProperty] = 2;
            root.Children.Add(editor);
            _currentFrameEditor = editor;
        }
        return root;
    }

    private void OnCloseTab(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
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

    private Control BuildBody(Entry entry, OpenArchive? owner)
    {
        // Font: render a live specimen from the actual TTF/OTF.
        if (entry.Type == EntryType.Data && IsFontPath(entry.Path))
        {
            return BuildFontViewer(entry);
        }

        // Data: a TextMate-highlighted code editor (VSCode's grammar engine) for text/json.
        if (entry.Type == EntryType.Data)
        {
            var text = SafeText(entry.Raw);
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
            if (w > 0 && h > 0 && entry.Raw.Length == w * h * 4)
            {
                var canvas = new SpriteCanvas();
                var frames = entry.Sheet?.Frames ?? new System.Collections.Generic.List<Frame>();
                canvas.SetContent(BitmapUtil.FromRgba(entry.Raw, w, h), frames);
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
        LoadArchive(path);
    }

    // --- Context menu ----------------------------------------------------------------

    private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        var item = FindTreeViewItem(e.Source as Visual);
        if (item?.DataContext is not TreeNode node)
        {
            return;
        }
        // Sprite frames stay "Frame XX" (not renamable); the manifest is read-only.
        if (node.IsFrame || node.IsManifest)
        {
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
        if (node.Entry is not null)
        {
            menu.Items.Add(Mi("Replace...", () => ReplaceEntry(node)));
            menu.Items.Add(Mi("Extract...", () => ExtractEntry(node)));
            menu.Items.Add(Mi("Rename...", () => RenameNode(node)));
            menu.Items.Add(new Separator());
            menu.Items.Add(MiDanger("Delete", () => DeleteNode(node)));
        }
        else if (node.IsArchiveRoot)
        {
            menu.Items.Add(Mi("Save", () => { if (node.Owner is not null) SaveOwner(node.Owner); }));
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
        await System.IO.File.WriteAllBytesAsync(file.Path.LocalPath, entry.Raw);
        StatusText.Text = $"Extracted {entry.Path}";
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
        foreach (var e in owner.Archive.Entries())
        {
            if (prefix.Length > 0 && !e.Path.StartsWith(prefix))
            {
                continue;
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
        string prefix = node.IsArchiveRoot ? "" : node.FullPath;
        string fileName = System.IO.Path.GetFileName(local);
        string suggested = prefix.Length == 0 ? fileName : prefix + "/" + fileName;
        string? target = await InputDialog.Show(this, "Add file", "Entry path in archive:", suggested);
        if (string.IsNullOrWhiteSpace(target))
        {
            return;
        }
        var entry = new Entry { Path = target, Raw = bytes, Type = EntryType.Data };
        if (owner.Archive.Contains(target))
        {
            owner.Archive.Remove(target);
        }
        owner.Archive.Add(entry);
        AfterStructuralEdit(owner);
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
            ConfirmResult.Save => await SaveArchiveAsync(owner),
            ConfirmResult.Discard => true,
            _ => false,
        };
    }

    private void RemoveArchive(OpenArchive owner)
    {
        int idx = _open.IndexOf(owner);
        if (idx >= 0)
        {
            _open.RemoveAt(idx);
            _roots.RemoveAt(idx);
        }
        TabStrip.IsVisible = false;
        Breadcrumb.IsVisible = false;
        ShowPlaceholder(_open.Count == 0 ? "Open a .hba archive to browse its contents." : "Select an entry to inspect it.");
        UpdateStatus();
    }

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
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
