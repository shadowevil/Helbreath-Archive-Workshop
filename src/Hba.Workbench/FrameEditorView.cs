using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Hba.Core;

namespace Hba.Workbench;

// Frame properties panel, docked below the image editor. Reuses the app's panel language: a
// section header row (like EXPLORER) that names the frame being edited and holds the actions,
// over a body of labelled X / Y / W / H / pivot steppers. Frames are selected on the canvas or
// via the tree's frame nodes; this edits the selected one.
public sealed class FrameEditorView : Border
{
    private readonly SpriteCanvas _canvas;
    private readonly List<Frame> _frames;
    private readonly Action _onSave;
    private readonly Action _onDirty;

    private readonly TextBlock _title = new();
    private readonly IntStepper _x = new(0, 65535);
    private readonly IntStepper _y = new(0, 65535);
    private readonly IntStepper _w = new(0, 65535);
    private readonly IntStepper _h = new(0, 65535);
    private readonly IntStepper _px = new(-32768, 32767);
    private readonly IntStepper _py = new(-32768, 32767);
    private readonly Button _remove;
    private int _selected = -1;

    public FrameEditorView(SpriteCanvas canvas, Entry entry, Action onSave, Action onDirty)
    {
        _canvas = canvas;
        _frames = entry.Sheet?.Frames ?? new List<Frame>();
        _onSave = onSave;
        _onDirty = onDirty;

        Dyn(this, BackgroundProperty, "HbaSideBarBrush");
        Dyn(this, BorderBrushProperty, "HbaBorderBrush");
        BorderThickness = new Thickness(0, 1, 0, 0);

        // Header row, matching the EXPLORER section header: title left, actions right.
        _title.FontSize = 11;
        _title.FontWeight = FontWeight.SemiBold;
        Dyn(_title, TextBlock.ForegroundProperty, "HbaMutedBrush");
        _title.VerticalAlignment = VerticalAlignment.Center;
        _title.Margin = new Thickness(12, 0, 0, 0);

        var add = Flat("Add", AddFrame);
        _remove = Flat("Remove", RemoveFrame);
        var save = Flat("Save", () => _onSave());
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0), [Grid.ColumnProperty] = 1 };
        actions.Children.Add(add);
        actions.Children.Add(_remove);
        actions.Children.Add(save);

        var header = new Grid { Height = 30, ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(_title);
        header.Children.Add(actions);

        var body = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 2, 12, 12), [Grid.RowProperty] = 1 };
        body.Children.Add(Field("X", _x));
        body.Children.Add(Field("Y", _y));
        body.Children.Add(Field("W", _w));
        body.Children.Add(Field("H", _h));
        body.Children.Add(Field("Pivot X", _px));
        body.Children.Add(Field("Pivot Y", _py));

        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto") };
        grid.Children.Add(header);
        grid.Children.Add(body);
        Child = grid;

        _canvas.FrameClicked += SelectFrame; // pure selection - not a mutation
        _canvas.FrameChanged += i => { SelectFrame(i); _onDirty(); }; // resize / draw-new / pivot
        SelectFrame(_frames.Count > 0 ? 0 : -1);
    }

    public void SelectFrame(int index)
    {
        if (index < 0 || index >= _frames.Count)
        {
            _selected = -1;
            SetEnabled(false);
            _title.Text = _frames.Count == 0 ? "FRAMES  -  none" : "FRAME  -  select one";
            return;
        }
        _selected = index;
        SetEnabled(true);
        _title.Text = $"FRAME  {index}  /  {_frames.Count - 1}";
        var f = _frames[index];
        _x.Value = f.X; _y.Value = f.Y; _w.Value = f.W; _h.Value = f.H;
        _px.Value = f.PivotX; _py.Value = f.PivotY;
        _canvas.SelectedIndex = index;
    }

    private void OnEditorChanged()
    {
        if (_selected < 0 || _selected >= _frames.Count)
        {
            return;
        }
        var f = _frames[_selected];
        f.X = (ushort)_x.Value;
        f.Y = (ushort)_y.Value;
        f.W = (ushort)_w.Value;
        f.H = (ushort)_h.Value;
        f.PivotX = (short)_px.Value;
        f.PivotY = (short)_py.Value;
        _frames[_selected] = f;
        _canvas.UpdateFrames(_frames);
        _onDirty();
    }

    private void AddFrame()
    {
        _frames.Add(new Frame { W = 16, H = 16 });
        _canvas.UpdateFrames(_frames);
        SelectFrame(_frames.Count - 1);
        _onDirty();
    }

    private void RemoveFrame()
    {
        if (_selected < 0 || _selected >= _frames.Count)
        {
            return;
        }
        int i = _selected;
        _frames.RemoveAt(i);
        _canvas.SelectedIndex = -1;
        _canvas.UpdateFrames(_frames);
        SelectFrame(_frames.Count == 0 ? -1 : Math.Min(i, _frames.Count - 1));
        _onDirty();
    }

    private void SetEnabled(bool on)
    {
        _x.IsEnabled = _y.IsEnabled = _w.IsEnabled = _h.IsEnabled = _px.IsEnabled = _py.IsEnabled = on;
        _remove.IsEnabled = on;
    }

    private Control Field(string label, IntStepper field)
    {
        field.ValueChanged += OnEditorChanged;
        var caption = new TextBlock { Text = label, FontSize = 11, Margin = new Thickness(0, 0, 0, 3) };
        Dyn(caption, TextBlock.ForegroundProperty, "HbaMutedBrush");
        var stack = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 0, 18, 0) };
        stack.Children.Add(caption);
        stack.Children.Add(field);
        return stack;
    }

    private static Button Flat(string text, Action action)
    {
        var b = new Button { Content = text };
        b.Classes.Add("flat");
        b.Click += (_, _) => action();
        return b;
    }

    private static void Dyn(Control target, AvaloniaProperty property, string key)
        => target[!property] = new DynamicResourceExtension(key);
}
