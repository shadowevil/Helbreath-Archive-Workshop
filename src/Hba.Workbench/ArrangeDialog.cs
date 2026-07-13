using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Hba.Core;

namespace Hba.Workbench;

// The repacked sheet produced by the arrange dialog: new pixels + size + frame table (each frame
// keeps its size and pivot; only its X/Y move to the packed slot).
public sealed record ArrangeResult(byte[] Rgba, int Width, int Height, List<Frame> Frames);

// A blocking dialog that compacts a spritesheet: it crops away everything outside the frames and
// re-lays the frame contents out with configurable spacing / margin, either tightly (shelf pack,
// wrapping at Max Width) or on a grid whose column widths and row heights are driven by the largest
// frame in each column/row. A live preview renders the result as the sliders move.
public sealed class ArrangeDialog : Window
{
    private readonly byte[] _src;
    private readonly int _srcW;
    private readonly int _srcH;
    private readonly List<Frame> _frames;

    private readonly RadioButton _tight;
    private readonly Slider _columns;
    private readonly Slider _spacing;
    private readonly Slider _margin;
    private readonly Slider _maxW;
    private readonly Slider _maxH;
    private readonly Control _columnsRow; // shown only in grid mode
    private readonly Control _maxWRow;    // shown only in tight mode (it drives the wrap)
    private readonly Image _preview = new() { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _sizeLabel = new() { FontSize = 12, FontWeight = FontWeight.SemiBold };
    private Bitmap? _previewBitmap; // live preview surface; disposed when replaced and on close

    public ArrangeDialog(byte[] src, int srcW, int srcH, List<Frame> frames)
    {
        _src = src;
        _srcW = srcW;
        _srcH = srcH;
        _frames = frames;

        Title = "Arrange / compact frames";
        Width = 780;
        SizeToContent = SizeToContent.Height; // grow to fit the controls + preview, never clip
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = new DynamicResourceExtension("HbaEditorBrush");

        int n = Math.Max(1, frames.Count);
        // Mode toggles sit together on one row at the top; the controls below adapt to the choice.
        _tight = new RadioButton { Content = "Tight (shelf pack)", IsChecked = true, GroupName = "mode", FontSize = 12.5 };
        var grid = new RadioButton { Content = "Respect rows & columns", GroupName = "mode", FontSize = 12.5, Margin = new Thickness(22, 0, 0, 0) };
        _tight[!ForegroundProperty] = new DynamicResourceExtension("HbaTextBrush");
        grid[!ForegroundProperty] = new DynamicResourceExtension("HbaTextBrush");
        var modeRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12), Children = { _tight, grid } };

        int defCols = Math.Min(n, Math.Max(1, (int)Math.Ceiling(Math.Sqrt(n))));
        _columns = MakeSlider(1, n, defCols);
        _spacing = MakeSlider(0, 32, 1);
        _margin = MakeSlider(0, 32, 0);
        _maxW = MakeSlider(16, 4096, Math.Clamp(srcW, 16, 4096));
        _maxH = MakeSlider(16, 4096, 4096);
        _columnsRow = SliderRow("Columns", _columns);
        _maxWRow = SliderRow("Max width (wrap)", _maxW);

        var controls = new StackPanel { Spacing = 4, Width = 380 };
        controls.Children.Add(Section("Layout"));
        controls.Children.Add(modeRow);
        controls.Children.Add(_columnsRow);
        controls.Children.Add(SliderRow("Spacing", _spacing));
        controls.Children.Add(SliderRow("Border margin", _margin));
        controls.Children.Add(_maxWRow);
        controls.Children.Add(SliderRow("Max height", _maxH));
        controls.Children.Add(new Control { Height = 10 });
        _sizeLabel[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HbaTextBrush");
        controls.Children.Add(_sizeLabel);

        // The preview keeps a generous minimum size so the packed result stays legible regardless of
        // how small (or large) the sheet is.
        var previewBorder = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#1B1B1D")),
            BorderBrush = new SolidColorBrush(Color.Parse("#3A3A3E")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6),
            Child = _preview,
            MinWidth = 340,
            MinHeight = 320,
            MaxHeight = 440, // bound the dynamic-height dialog so a tall packed result can't grow it huge
            [Grid.ColumnProperty] = 1,
            Margin = new Thickness(18, 0, 0, 0),
        };
        RenderOptions.SetBitmapInterpolationMode(_preview, BitmapInterpolationMode.None); // crisp pixels

        var ok = new Button { Content = "Apply", IsDefault = true, MinWidth = 84 };
        ok.Classes.Add("dialog");
        ok.Click += (_, _) => Close(BuildResult());
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 84, Margin = new Thickness(8, 0, 0, 0) };
        cancel.Classes.Add("dialog");
        cancel.Click += (_, _) => Close(null);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0), Children = { ok, cancel } };

        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        body.Children.Add(controls);
        body.Children.Add(previewBorder);

        var rootGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto"), Margin = new Thickness(18) };
        rootGrid.Children.Add(body);
        buttons[Grid.RowProperty] = 1;
        rootGrid.Children.Add(buttons);
        Content = rootGrid;

        foreach (var s in new[] { _columns, _spacing, _margin, _maxW, _maxH })
        {
            s.PropertyChanged += (_, e) => { if (e.Property == RangeBase_ValueProperty) Recompute(); };
        }
        _tight.IsCheckedChanged += (_, _) => { SyncMode(); Recompute(); };
        grid.IsCheckedChanged += (_, _) => { SyncMode(); Recompute(); };
        SyncMode();
        Opened += (_, _) => Recompute();
    }

    // Shows only the controls that drive the active mode: Columns for the grid, Max width for the
    // tight shelf-pack wrap. Spacing / border margin / max height apply to both.
    private void SyncMode()
    {
        bool tight = _tight.IsChecked == true;
        _columnsRow.IsVisible = !tight;
        _maxWRow.IsVisible = tight;
    }

    // Slider.Value change comes through the styled ValueProperty; cache it for the handler above.
    private static readonly AvaloniaProperty RangeBase_ValueProperty = Avalonia.Controls.Primitives.RangeBase.ValueProperty;

    private static Slider MakeSlider(int min, int max, int val) => new()
    {
        Minimum = min,
        Maximum = max,
        Value = Math.Clamp(val, min, max),
        SmallChange = 1,
        LargeChange = Math.Max(1, (max - min) / 10),
        IsSnapToTickEnabled = true,
        TickFrequency = 1,
        HorizontalAlignment = HorizontalAlignment.Stretch, // fill the controls column
    };

    private static TextBlock Section(string text)
    {
        var t = new TextBlock { Text = text.ToUpperInvariant(), FontSize = 11, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 6) };
        t[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HbaMutedBrush");
        return t;
    }

    private Control SliderRow(string label, Slider slider)
    {
        var caption = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        caption[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HbaTextBrush");
        var value = new TextBlock { FontSize = 12, MinWidth = 42, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        value[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HbaMutedBrush");
        void Sync() { caption.Text = label; value.Text = ((int)slider.Value).ToString(); }
        Sync();
        slider.PropertyChanged += (_, e) => { if (e.Property == RangeBase_ValueProperty) value.Text = ((int)slider.Value).ToString(); };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(caption);
        value[Grid.ColumnProperty] = 1;
        header.Children.Add(value);
        return new StackPanel { Margin = new Thickness(0, 4, 0, 2), Children = { header, slider } };
    }

    private ArrangeOptions CurrentOptions() => new(
        _tight.IsChecked == true,
        (int)_columns.Value,
        (int)_spacing.Value,
        (int)_margin.Value,
        (int)_maxW.Value,
        (int)_maxH.Value);

    private void Recompute()
    {
        var opt = CurrentOptions();
        var (w, h, pos) = Pack(_frames, opt);
        bool over = w > opt.MaxWidth || h > opt.MaxHeight;
        // Exceeding the max is advisory (Apply still works), so it's a warning (amber), not an error (red).
        _sizeLabel.Text = $"Result: {w} x {h}px" + (over ? "  (exceeds max)" : "");
        _sizeLabel[!TextBlock.ForegroundProperty] =
            new DynamicResourceExtension(over ? "HbaWarningBrush" : "HbaTextBrush");
        if (w > 0 && h > 0 && (long)w * h <= 64_000_000)
        {
            var rgba = Blit(_src, _srcW, _srcH, _frames, pos, w, h);
            var bmp = BitmapUtil.FromRgbaImmutable(rgba, w, h);
            _preview.Source = bmp;
            _previewBitmap?.Dispose(); // the previous surface is no longer shown - free its native memory
            _previewBitmap = bmp;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _previewBitmap?.Dispose();
        _previewBitmap = null;
    }

    private ArrangeResult? BuildResult() => Compute(_src, _srcW, _srcH, _frames, CurrentOptions());

    // Packs + blits a sheet with the given options (no UI). Shared by the dialog's Apply button and
    // the arrange_frames automation tool. Returns null if the layout collapses to nothing.
    public static ArrangeResult? Compute(byte[] src, int srcW, int srcH, List<Frame> frames, ArrangeOptions opt)
    {
        var (w, h, pos) = Pack(frames, opt);
        if (w <= 0 || h <= 0)
        {
            return null;
        }
        var rgba = Blit(src, srcW, srcH, frames, pos, w, h);
        var newFrames = new List<Frame>(frames.Count);
        for (int i = 0; i < frames.Count; i++)
        {
            var f = frames[i];
            newFrames.Add(new Frame { X = (ushort)pos[i].X, Y = (ushort)pos[i].Y, W = f.W, H = f.H, PivotX = f.PivotX, PivotY = f.PivotY });
        }
        return new ArrangeResult(rgba, w, h, newFrames);
    }

    public readonly record struct ArrangeOptions(bool Tight, int Columns, int Spacing, int Margin, int MaxWidth, int MaxHeight);

    // Computes each frame's packed top-left position (index-aligned) and the resulting sheet size.
    public static (int W, int H, (int X, int Y)[] Pos) Pack(IReadOnlyList<Frame> frames, ArrangeOptions o)
    {
        int n = frames.Count;
        var pos = new (int X, int Y)[n];
        if (n == 0)
        {
            return (o.Margin * 2, o.Margin * 2, pos);
        }
        int margin = o.Margin, spacing = o.Spacing;

        if (o.Tight)
        {
            // Shelf packing: flow left->right, wrap to a new shelf when the next frame would push
            // past Max Width. Each shelf is as tall as its tallest frame.
            int x = margin, y = margin, shelfH = 0, sheetW = margin * 2;
            for (int i = 0; i < n; i++)
            {
                int fw = frames[i].W, fh = frames[i].H;
                if (x > margin && x + fw + margin > o.MaxWidth)
                {
                    x = margin;
                    y += shelfH + spacing;
                    shelfH = 0;
                }
                pos[i] = (x, y);
                x += fw + spacing;
                shelfH = Math.Max(shelfH, fh);
                sheetW = Math.Max(sheetW, x - spacing + margin);
            }
            return (sheetW, y + shelfH + margin, pos);
        }

        // Grid: fixed columns; each column width = widest frame in that column, each row height =
        // tallest frame in that row (dynamic sizing that respects the frames placed there).
        int cols = Math.Clamp(o.Columns, 1, n);
        int rows = (n + cols - 1) / cols;
        var colW = new int[cols];
        var rowH = new int[rows];
        for (int i = 0; i < n; i++)
        {
            colW[i % cols] = Math.Max(colW[i % cols], frames[i].W);
            rowH[i / cols] = Math.Max(rowH[i / cols], frames[i].H);
        }
        var colX = new int[cols];
        int cx = margin;
        for (int c = 0; c < cols; c++) { colX[c] = cx; cx += colW[c] + spacing; }
        var rowY = new int[rows];
        int cy = margin;
        for (int r = 0; r < rows; r++) { rowY[r] = cy; cy += rowH[r] + spacing; }
        for (int i = 0; i < n; i++)
        {
            pos[i] = (colX[i % cols], rowY[i / cols]);
        }
        int gridW = colX[cols - 1] + colW[cols - 1] + margin;
        int gridH = rowY[rows - 1] + rowH[rows - 1] + margin;
        return (gridW, gridH, pos);
    }

    // Copies each frame's source pixels into its packed slot on a fresh transparent buffer.
    public static byte[] Blit(byte[] src, int srcW, int srcH, IReadOnlyList<Frame> frames, (int X, int Y)[] pos, int dstW, int dstH)
    {
        var dst = new byte[dstW * dstH * 4];
        for (int i = 0; i < frames.Count; i++)
        {
            var f = frames[i];
            var (px, py) = pos[i];
            Pixels.CopyRect(src, srcW, srcH, f.X, f.Y, dst, dstW, dstH, px, py, f.W, f.H);
        }
        return dst;
    }

    public static Task<ArrangeResult?> Show(Window owner, byte[] src, int srcW, int srcH, List<Frame> frames) =>
        new ArrangeDialog(src, srcW, srcH, frames).ShowDialog<ArrangeResult?>(owner);
}
