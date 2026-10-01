using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace Hba.Workbench;

// Lists the entries a refused save named as corrupt (Hba.Core.CorruptEntriesException): each
// entry's path and the library's reason. Not modal - it stays up beside the main window so the user
// can jump to an entry in the tree (double-click, or Go to entry), delete or replace it there, and
// come back for the next one. Nothing on disk was changed by the refused save.
public sealed class CorruptEntriesDialog : Window
{
    private readonly TextBlock _summary;
    private readonly ListBox _list;
    private readonly Button _goTo;
    private readonly Action<string> _goToEntry;
    private IReadOnlyList<CorruptEntry> _entries = Array.Empty<CorruptEntry>();

    // The archive whose save was refused; MainWindow closes the dialog when it leaves the workspace
    // or is saved successfully.
    public OpenArchive Archive { get; }

    public CorruptEntriesDialog(OpenArchive archive, IReadOnlyList<CorruptEntry> entries, Action<string> goToEntry)
    {
        Archive = archive;
        _goToEntry = goToEntry;

        Title = $"Save refused - {archive.BaseName}";
        Width = 620;
        Height = 380;
        MinWidth = 420;
        MinHeight = 240;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = new DynamicResourceExtension("HbaEditorBrush");

        _summary = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
        _summary[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HbaTextBrush");

        _list = new ListBox { Name = "CorruptEntriesList", SelectionMode = SelectionMode.Single };
        _list[Grid.RowProperty] = 1;
        _list.SelectionChanged += (_, _) => UpdateGoTo();
        _list.DoubleTapped += (_, _) => GoToSelected();

        _goTo = new Button { Name = "GoToEntryButton", Content = "Go to entry", IsDefault = true, MinWidth = 96 };
        _goTo.Classes.Add("dialog");
        _goTo.Click += (_, _) => GoToSelected();

        var close = new Button { Content = "Close", IsCancel = true, MinWidth = 96, Margin = new Thickness(8, 0, 0, 0) };
        close.Classes.Add("dialog");
        close.Click += (_, _) => Close();

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0),
            Children = { _goTo, close },
            [Grid.RowProperty] = 2,
        };

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(18) };
        root.Children.Add(_summary);
        root.Children.Add(_list);
        root.Children.Add(buttons);
        Content = root;

        SetEntries(entries);
    }

    // Replaces the listed entries (a later save of the same archive was refused again).
    public void SetEntries(IReadOnlyList<CorruptEntry> entries)
    {
        _entries = entries;
        int n = entries.Count;
        _summary.Text =
            $"\"{Archive.BaseName}\" was not saved: {n} {(n == 1 ? "entry is" : "entries are")} corrupt on disk. " +
            "The file was left as it was and your changes are still in memory. " +
            "Delete or replace every entry listed here, then save again.";

        var rows = new List<Control>(n);
        foreach (var entry in entries)
        {
            var path = new TextBlock { Text = entry.Path, FontSize = 12.5 };
            path[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HbaTextBrush");
            var error = new TextBlock { Text = entry.Error, FontSize = 11.5, TextWrapping = TextWrapping.Wrap };
            error[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HbaMutedBrush");
            rows.Add(new StackPanel { Spacing = 1, Margin = new Thickness(0, 2), Children = { path, error } });
        }
        _list.ItemsSource = rows;
        _list.SelectedIndex = n > 0 ? 0 : -1;
        UpdateGoTo();
    }

    private void UpdateGoTo() => _goTo.IsEnabled = _list.SelectedIndex >= 0;

    private void GoToSelected()
    {
        int i = _list.SelectedIndex;
        if (i >= 0 && i < _entries.Count)
        {
            _goToEntry(_entries[i].Path);
        }
    }
}
