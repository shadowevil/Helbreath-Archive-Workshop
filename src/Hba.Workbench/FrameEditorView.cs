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
    // Asked before every edit: snapshots for undo (bool = coalesce rapid changes) and answers whether
    // the edit may go ahead (false while the archive is being extracted; the panel then reverts).
    private readonly Func<bool, bool> _onBeforeEdit;

    private readonly TextBlock _title = new();
    private readonly IntStepper _x = new(0, 65535);
    private readonly IntStepper _y = new(0, 65535);
    private readonly IntStepper _w = new(0, 65535);
    private readonly IntStepper _h = new(0, 65535);
    private readonly IntStepper _px = new(-32768, 32767);
    private readonly IntStepper _py = new(-32768, 32767);
    private readonly Button _remove;
    private readonly Button _center;
    private int _selected = -1;

    public FrameEditorView(SpriteCanvas canvas, Entry entry, Action onSave, Action onDirty, Func<bool, bool> onBeforeEdit)
    {
        _canvas = canvas;
        _frames = entry.Sheet?.Frames ?? new List<Frame>();
        _onSave = onSave;
        _onDirty = onDirty;
        _onBeforeEdit = onBeforeEdit;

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
        _center = Flat("Center Pivot", CenterPivot);
        var save = Flat("Save", () => _onSave());
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0), [Grid.ColumnProperty] = 1 };
        actions.Children.Add(add);
        actions.Children.Add(_remove);
        actions.Children.Add(_center);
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

        // The canvas owns its own selection (including Ctrl+click multi-select); a click or edit on
        // the canvas just refreshes this panel. Writing SelectedIndex back here would collapse a
        // multi-selection down to one frame, so those paths use UpdatePanel, not SelectFrame.
        _canvas.FrameClicked += UpdatePanel;
        _canvas.FrameChanged += i => { UpdatePanel(i); _onDirty(); }; // resize / draw-new / pivot
        SelectFrame(_frames.Count > 0 ? 0 : -1);
    }

    // External selection (tree frame node, automation): load the frame into the panel AND make it
    // the canvas' single selection.
    public void SelectFrame(int index)
    {
        UpdatePanel(index);
        _canvas.SelectedIndex = index;
    }

    // Loads a frame's values into the stepper panel WITHOUT touching the canvas selection.
    private void UpdatePanel(int index)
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
    }

    // --- automation surface (Full mode) ----------------------------------------------
    // Explicit-index mutations for the Claude Code integration. They mirror the interactive edits
    // but take values directly, keeping the canvas overlay and the stepper panel in sync, and mark
    // the archive dirty (the slow save stays explicit).

    public int FrameCount => _frames.Count;

    public int AddFrameAt(int x, int y, int w, int h, int px, int py)
    {
        if (!_onBeforeEdit(false))
        {
            return -1; // refused (the archive is being extracted)
        }
        _frames.Add(new Frame { X = Clamp16(x), Y = Clamp16(y), W = Clamp16(w), H = Clamp16(h), PivotX = ClampS16(px), PivotY = ClampS16(py) });
        _canvas.UpdateFrames(_frames);
        SelectFrame(_frames.Count - 1);
        _onDirty();
        return _frames.Count - 1;
    }

    public bool UpdateFrameAt(int index, int? x, int? y, int? w, int? h, int? px, int? py)
    {
        if (index < 0 || index >= _frames.Count)
        {
            return false;
        }
        if (!_onBeforeEdit(false))
        {
            return false; // refused (the archive is being extracted)
        }
        var f = _frames[index];
        if (x is int xv) f.X = Clamp16(xv);
        if (y is int yv) f.Y = Clamp16(yv);
        if (w is int wv) f.W = Clamp16(wv);
        if (h is int hv) f.H = Clamp16(hv);
        if (px is int pxv) f.PivotX = ClampS16(pxv);
        if (py is int pyv) f.PivotY = ClampS16(pyv);
        _frames[index] = f;
        _canvas.UpdateFrames(_frames);
        if (index == _selected)
        {
            SelectFrame(index); // refresh the stepper panel to the new values
        }
        _onDirty();
        return true;
    }

    // The pivot (origin) offset that snaps a frame's anchor to its centre. Convention: a pivot at
    // image point p gives PivotX = X - p.X, so the centre (X + W/2, Y + H/2) is (-W/2, -H/2). Shared
    // by this panel's Center Pivot button and the sheet-wide / single-frame center ops on MainWindow.
    public static (short PivotX, short PivotY) CenteredPivot(Frame f) =>
        ((short)-(int)Math.Round(f.W / 2.0), (short)-(int)Math.Round(f.H / 2.0));

    private static ushort Clamp16(int v) => (ushort)Math.Clamp(v, 0, 65535);
    private static short ClampS16(int v) => (short)Math.Clamp(v, -32768, 32767);

    private void OnEditorChanged()
    {
        if (_selected < 0 || _selected >= _frames.Count)
        {
            return;
        }
        if (!_onBeforeEdit(true)) // coalesce rapid stepper edits into one undo step
        {
            UpdatePanel(_selected); // refused: show the frame's values again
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
        if (!_onBeforeEdit(false))
        {
            return;
        }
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
        if (!_onBeforeEdit(false))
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

    // Snaps the selected frame's pivot (point of origin) to the centre of the frame. Mirrors the
    // canvas' middle-click convention, where the pivot at image point p gives PivotX = X - p.X, so
    // a pivot at the frame centre (X + W/2, Y + H/2) is (-W/2, -H/2).
    private void CenterPivot()
    {
        if (_selected < 0 || _selected >= _frames.Count)
        {
            return;
        }
        var (px, py) = CenteredPivot(_frames[_selected]);
        _px.Value = px;
        _py.Value = py;
        OnEditorChanged(); // pushes the new pivot into the frame + canvas and marks dirty
    }

    private void SetEnabled(bool on)
    {
        _x.IsEnabled = _y.IsEnabled = _w.IsEnabled = _h.IsEnabled = _px.IsEnabled = _py.IsEnabled = on;
        _remove.IsEnabled = on;
        _center.IsEnabled = on;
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
