using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;

namespace Hba.Workbench;

// The chosen split policy: whether an archive is capped into <=PartSizeMB volumes on save, and
// the cap. When Enabled is false the archive is written as a single .hba regardless of size.
// Equality is by what a save writes: two policies with splitting off are equal whatever their
// (unused) part size, so editing the MB field with splitting off is not a pending change (WB-0021).
public sealed record SplitConfig(bool Enabled, int PartSizeMB)
{
    public bool Equals(SplitConfig? other) =>
        other is not null && Enabled == other.Enabled && (!Enabled || PartSizeMB == other.PartSizeMB);

    public override int GetHashCode() => Enabled ? System.HashCode.Combine(true, PartSizeMB) : 0;
}

// A themed modal for the archive-splitting policy (Tools > Archive splitting). A checkbox keeps
// the whole archive in one file (the default); unchecking it enables a per-file size cap that
// spills overflow into .hbap1 / .hbap2 sidecar data files.
public sealed class SizeDialog : Window
{
    private readonly CheckBox _noSplit;
    private readonly TextBox _size;
    private readonly TextBlock _hint;

    public SizeDialog(SplitConfig current)
    {
        Title = "Archive splitting";
        Width = 480;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = new DynamicResourceExtension("HbaEditorBrush");

        var heading = new TextBlock
        {
            Text = "Keep each .hba under a size cap by spilling data into sidecar part files\n(name.hbap1, name.hbap2, ...). All parts are required to reopen the archive.",
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 12),
        };
        heading[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HbaMutedBrush");

        _noSplit = new CheckBox { Content = "Do not split by size (single file)", IsChecked = !current.Enabled, FontSize = 12.5 };
        _noSplit[!ForegroundProperty] = new DynamicResourceExtension("HbaTextBrush");

        var sizeLabel = new TextBlock { Text = "Max size per file (MB)", FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
        sizeLabel[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HbaTextBrush");
        _size = new TextBox { Text = current.PartSizeMB.ToString(), FontSize = 13, Width = 90 };

        var sizeRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Margin = new Thickness(0, 10, 0, 0),
            Children = { sizeLabel, _size },
        };

        _hint = new TextBlock { FontSize = 11, Margin = new Thickness(0, 8, 0, 0) };
        _hint[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HbaMutedBrush");

        void Sync()
        {
            bool split = _noSplit.IsChecked != true;
            sizeRow.IsEnabled = split;
            _hint.Text = split ? "Applied the next time this archive is saved." : "The archive is written as one file.";
        }
        _noSplit.IsCheckedChanged += (_, _) => Sync();
        Sync();

        var ok = new Button { Content = "OK", IsDefault = true, MinWidth = 84 };
        ok.Classes.Add("dialog");
        ok.Click += (_, _) => Close(BuildResult());

        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 84, Margin = new Thickness(8, 0, 0, 0) };
        cancel.Classes.Add("dialog");
        cancel.Click += (_, _) => Close(null);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
            Children = { ok, cancel },
        };

        Content = new StackPanel
        {
            Margin = new Thickness(18),
            Children = { heading, _noSplit, sizeRow, _hint, buttons },
        };
    }

    private SplitConfig BuildResult()
    {
        bool enabled = _noSplit.IsChecked != true;
        int mb = int.TryParse(_size.Text, out int v) ? v : 99;
        if (mb < 1) mb = 1;
        return new SplitConfig(enabled, mb);
    }

    public static Task<SplitConfig?> Show(Window owner, SplitConfig current) =>
        new SizeDialog(current).ShowDialog<SplitConfig?>(owner);
}
