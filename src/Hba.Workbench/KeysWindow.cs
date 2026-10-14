using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Hba.Core;

namespace Hba.Workbench;

// The keys loaded in this Workbench instance (Tools > Keys...): name, fingerprint, source keyfile and
// which open archives each one opened. Key bytes are never shown. Not modal - it stays up beside the
// main window and follows KeyStore.Changed and the open archives (MainWindow calls Refresh).
// Everything here is in memory: a new instance starts empty and keys are loaded again.
public sealed class KeysWindow : Window
{
    private const string Columns = "150,150,*,*";

    private readonly KeyStore _store;
    private readonly Func<IReadOnlyList<OpenArchive>> _openArchives;
    private readonly ListBox _list;
    private readonly TextBlock _message;
    private readonly Button _rename;
    private readonly Button _remove;
    private IReadOnlyList<StoredKey> _shown = Array.Empty<StoredKey>();

    public KeysWindow(KeyStore store, Func<IReadOnlyList<OpenArchive>> openArchives)
    {
        _store = store;
        _openArchives = openArchives;

        Title = "Keys";
        Width = 760;
        Height = 360;
        MinWidth = 520;
        MinHeight = 240;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = new DynamicResourceExtension("HbaEditorBrush");

        var summary = new TextBlock
        {
            Text = "Keys loaded in this instance. They live in memory only and are gone when the Workbench closes. " +
                   "Opening an encrypted archive tries them before asking for a keyfile.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
        };
        summary[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HbaTextBrush");

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions(Columns), Margin = new Thickness(8, 0, 8, 4) };
        string[] heads = { "Name", "Fingerprint", "Source", "Used by" };
        for (int i = 0; i < heads.Length; i++)
        {
            var h = new TextBlock { Text = heads[i], FontSize = 11, FontWeight = FontWeight.SemiBold };
            h[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HbaMutedBrush");
            h[Grid.ColumnProperty] = i;
            header.Children.Add(h);
        }

        _list = new ListBox { Name = "KeysList", SelectionMode = SelectionMode.Single };
        _list.SelectionChanged += (_, _) => UpdateButtons();
        _list.DoubleTapped += async (_, _) => await RenameSelectedAsync();

        _message = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Margin = new Thickness(0, 8, 0, 0) };
        _message[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HbaMutedBrush");

        var add = new Button { Name = "AddKeyButton", Content = "Add keyfile...", MinWidth = 110 };
        add.Classes.Add("dialog");
        add.Click += async (_, _) => await AddAsync();

        _rename = new Button { Name = "RenameKeyButton", Content = "Rename...", MinWidth = 96, Margin = new Thickness(8, 0, 0, 0) };
        _rename.Classes.Add("dialog");
        _rename.Click += async (_, _) => await RenameSelectedAsync();

        _remove = new Button { Name = "RemoveKeyButton", Content = "Remove", MinWidth = 96, Margin = new Thickness(8, 0, 0, 0) };
        _remove.Classes.Add("dialog");
        _remove.Click += async (_, _) => await RemoveSelectedAsync();

        var close = new Button { Content = "Close", IsCancel = true, MinWidth = 96, Margin = new Thickness(8, 0, 0, 0) };
        close.Classes.Add("dialog");
        close.Click += (_, _) => Close();

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0),
            Children = { add, _rename, _remove, close },
        };

        var listArea = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        header[Grid.RowProperty] = 0;
        _list[Grid.RowProperty] = 1;
        listArea.Children.Add(header);
        listArea.Children.Add(_list);

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"), Margin = new Thickness(18) };
        summary[Grid.RowProperty] = 0;
        listArea[Grid.RowProperty] = 1;
        _message[Grid.RowProperty] = 2;
        buttons[Grid.RowProperty] = 3;
        root.Children.Add(summary);
        root.Children.Add(listArea);
        root.Children.Add(_message);
        root.Children.Add(buttons);
        Content = root;

        _store.Changed += Refresh;
        Closed += (_, _) => _store.Changed -= Refresh;
        Refresh();
    }

    // Rebuilds the list from the store and the open archives, keeping the selected key selected.
    public void Refresh()
    {
        string? selectedId = SelectedKey()?.Id;
        _shown = _store.All.ToList();
        var archives = _openArchives();

        var rows = new List<Control>(_shown.Count);
        foreach (var key in _shown)
        {
            string usedBy = string.Join(", ", archives.Where(a => a.KeyId == key.Id).Select(a => a.BaseName));
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions(Columns), Margin = new Thickness(0, 3) };
            AddCell(row, 0, key.Name, 12.5, "HbaTextBrush");
            AddCell(row, 1, key.Fingerprint, 12, "HbaMutedBrush", mono: true);
            AddCell(row, 2, key.Source ?? "-", 12, "HbaMutedBrush");
            AddCell(row, 3, usedBy.Length == 0 ? "-" : usedBy, 12, "HbaMutedBrush");
            rows.Add(row);
        }
        _list.ItemsSource = rows;
        int keep = selectedId is null ? -1 : _shown.ToList().FindIndex(k => k.Id == selectedId);
        _list.SelectedIndex = keep >= 0 ? keep : (_shown.Count > 0 ? 0 : -1);
        if (_shown.Count == 0)
        {
            _message.Text = "No keys loaded. Add a keyfile, or open an encrypted archive and choose one.";
        }
        UpdateButtons();
    }

    private static void AddCell(Grid row, int column, string text, double size, string brush, bool mono = false)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = size,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(8, 0),
        };
        if (mono)
        {
            tb.FontFamily = new FontFamily("Consolas, Menlo, monospace");
        }
        tb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(brush);
        ToolTip.SetTip(tb, text);
        tb[Grid.ColumnProperty] = column;
        row.Children.Add(tb);
    }

    private StoredKey? SelectedKey()
    {
        int i = _list.SelectedIndex;
        return i >= 0 && i < _shown.Count ? _shown[i] : null;
    }

    private void UpdateButtons()
    {
        bool any = SelectedKey() is not null;
        _rename.IsEnabled = any;
        _remove.IsEnabled = any;
    }

    private async System.Threading.Tasks.Task AddAsync()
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
        string path = files[0].Path.LocalPath;
        try
        {
            long length = new System.IO.FileInfo(path).Length;
            if (length != Format.AeadKeySize)
            {
                // Checked before reading, so a huge file picked by mistake is never loaded.
                ShowMessage($"That file is {length} bytes; a keyfile must be {Format.AeadKeySize} bytes.", error: true);
                return;
            }
            var (key, added) = _store.Add(await System.IO.File.ReadAllBytesAsync(path), null, path);
            ShowMessage(added
                ? $"Added \"{key.Name}\" ({key.Fingerprint})."
                : $"That key is already loaded as \"{key.Name}\".", error: false);
            _list.SelectedIndex = _shown.ToList().FindIndex(k => k.Id == key.Id);
        }
        catch (Exception ex)
        {
            ShowMessage($"Could not read that file: {ex.Message}", error: true);
        }
    }

    private async System.Threading.Tasks.Task RenameSelectedAsync()
    {
        var key = SelectedKey();
        if (key is null)
        {
            return;
        }
        var name = await InputDialog.Show(this, "Rename key", "Name for this key:", key.Name);
        if (name is null)
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(name))
        {
            ShowMessage("A key name cannot be blank.", error: true);
            return;
        }
        if (_store.Rename(key.Id, name))
        {
            ShowMessage($"Renamed to \"{name.Trim()}\".", error: false);
        }
    }

    private async System.Threading.Tasks.Task RemoveSelectedAsync()
    {
        var key = SelectedKey();
        if (key is null)
        {
            return;
        }
        var users = _openArchives().Where(a => a.KeyId == key.Id).Select(a => a.BaseName).ToList();
        string message = users.Count == 0
            ? $"Remove the key \"{key.Name}\" from this session? You will need its keyfile to load it again."
            : $"Remove the key \"{key.Name}\" from this session? It opened {string.Join(", ", users)}, which " +
              "stays open and keeps its own copy of the key for saving. You will need the keyfile to load it again.";
        if (!await ConfirmDialog.Ask(this, "Remove key", message, "Remove"))
        {
            return;
        }
        if (_store.Remove(key.Id))
        {
            ShowMessage($"Removed \"{key.Name}\".", error: false);
        }
    }

    private void ShowMessage(string text, bool error)
    {
        _message.Text = text;
        if (error)
        {
            _message.Foreground = new SolidColorBrush(Color.Parse("#F14C4C"));
        }
        else
        {
            _message[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HbaMutedBrush");
        }
    }
}
