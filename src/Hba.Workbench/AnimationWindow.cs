using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Hba.Core;

namespace Hba.Workbench;

// A non-blocking playback window (Tools > View Animation) that cycles a spritesheet's frames on a
// timer, at a frame duration the user dials in with the same [down][value][up] IntStepper the frame
// editor uses. It reads the LIVE frame list, so tweaks made in the frame editor while it plays show
// up on the next tick. Shown with Show() (not ShowDialog), so the workbench stays fully usable.
public sealed class AnimationWindow : Window
{
    private readonly AnimationCanvas _canvas;
    private readonly IReadOnlyList<Frame> _frames;
    private readonly TextBlock _counter = new();
    private readonly Button _playPause;
    private readonly DispatcherTimer _timer;
    private readonly IntStepper _ms;
    private readonly CheckBox _guidesBox;
    private readonly CheckBox _onionBox;
    private readonly CheckBox _trailBox;
    private int _index;
    private bool _playing;

    public AnimationWindow(Bitmap sheet, byte[] rawRgba, List<Frame> frames, string name, int backdrop)
    {
        _frames = frames;

        Title = $"Animation  -  {name}";
        Width = 560;
        Height = 460;
        MinWidth = 360;
        MinHeight = 260;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = new DynamicResourceExtension("HbaEditorBrush");

        _canvas = new AnimationCanvas(sheet, rawRgba, frames);
        _canvas.SetBackdrop(backdrop);

        // --- controls bar (mirrors the sprite viewer's language) -------------------------
        _playPause = Flat("", TogglePlay);
        _playPause.Padding = new Thickness(10, 4);

        // Manual frame stepping: skip-prev / skip-next flanking play/pause. Stepping pauses playback
        // so you can inspect a single frame (granular control from the UI and the MCP tool).
        var prev = Flat("", () => StepFrame(-1));
        prev.Content = Glyph("M2,0 V12 M12,0 L4,6 L12,12 Z");
        prev.Padding = new Thickness(9, 4);
        ToolTip.SetTip(prev, "Previous frame");
        var next = Flat("", () => StepFrame(1));
        next.Content = Glyph("M0,0 L8,6 L0,12 Z M10,0 V12");
        next.Padding = new Thickness(9, 4);
        ToolTip.SetTip(next, "Next frame");
        var transport = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        transport.Children.Add(prev);
        transport.Children.Add(_playPause);
        transport.Children.Add(next);

        var backdropNames = new[] { "Dark", "Light", "Grey" };
        var backdropBox = new ComboBox { MinWidth = 88, FontSize = 12 };
        backdropBox.ItemsSource = backdropNames;
        backdropBox.SelectedIndex = Math.Clamp(backdrop, 0, backdropNames.Length - 1);
        backdropBox.SelectionChanged += (_, _) => _canvas.SetBackdrop(Math.Max(0, backdropBox.SelectedIndex));

        var alignPivot = new CheckBox { Content = "Align to pivot", IsChecked = true, FontSize = 12 };
        alignPivot[!ForegroundProperty] = new DynamicResourceExtension("HbaTextBrush");
        alignPivot.IsCheckedChanged += (_, _) => _canvas.SetAlignPivot(alignPivot.IsChecked == true);

        // Togglable measurement overlay (pixel grid + anchor crosshair) for pixel-perfect alignment.
        _guidesBox = new CheckBox { Content = "Guides", IsChecked = false, FontSize = 12 };
        _guidesBox[!ForegroundProperty] = new DynamicResourceExtension("HbaTextBrush");
        _guidesBox.IsCheckedChanged += (_, _) => _canvas.SetGuides(_guidesBox.IsChecked == true);

        // Onion skin: a faint ghost of the previous frame underneath the current one, so motion reads
        // at a glance and pivot drift is easy to spot.
        _onionBox = new CheckBox { Content = "Onion skin", IsChecked = false, FontSize = 12 };
        _onionBox[!ForegroundProperty] = new DynamicResourceExtension("HbaTextBrush");
        _onionBox.IsCheckedChanged += (_, _) => _canvas.SetOnion(_onionBox.IsChecked == true);
        ToolTip.SetTip(_onionBox, "Show the previous frame faintly underneath");

        // Trail: all frames at once, so the pivot sequence reads as a single motion path.
        _trailBox = new CheckBox { Content = "Trail", IsChecked = false, FontSize = 12 };
        _trailBox[!ForegroundProperty] = new DynamicResourceExtension("HbaTextBrush");
        _trailBox.IsCheckedChanged += (_, _) => _canvas.SetTrail(_trailBox.IsChecked == true);
        ToolTip.SetTip(_trailBox, "Composite every frame at its pivot - shows the whole motion path");

        // Frame duration in milliseconds - the same stepper widget the sprite rects use.
        _ms = new IntStepper(5, 60000) { Value = 100 };
        _ms.ValueChanged += () => _timer!.Interval = TimeSpan.FromMilliseconds(Math.Max(1, _ms.Value));

        var controls = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var control in new Control[] { transport, LabeledInline("Backdrop", backdropBox), alignPivot, _guidesBox, _onionBox, _trailBox, LabeledInline("Speed (ms)", _ms) })
        {
            control.Margin = new Thickness(0, 4, 24, 4); // generous gap between control groups (and rows, if they wrap)
            control.VerticalAlignment = VerticalAlignment.Center;
            controls.Children.Add(control);
        }

        _counter.FontSize = 11.5;
        _counter.VerticalAlignment = VerticalAlignment.Center;
        _counter.Margin = new Thickness(16, 0, 0, 0);
        _counter[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HbaMutedBrush");
        _counter[Grid.ColumnProperty] = 1;

        var barGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        barGrid.Children.Add(controls);
        barGrid.Children.Add(_counter);

        var bar = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(14, 10),
            [Grid.RowProperty] = 1,
            Child = barGrid,
        };
        bar[!BackgroundProperty] = new DynamicResourceExtension("HbaSideBarBrush");
        bar[!Border.BorderBrushProperty] = new DynamicResourceExtension("HbaBorderBrush");

        var root = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        _canvas[Grid.RowProperty] = 0;
        root.Children.Add(_canvas);
        root.Children.Add(bar);
        Content = root;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(_ms.Value) };
        _timer.Tick += (_, _) => Advance();

        // Empty sheets can't play; a single frame is shown static (nothing to advance to).
        ShowFrame(0);
        if (_frames.Count > 1)
        {
            SetPlaying(true);
        }
        else
        {
            _playPause.IsEnabled = _frames.Count > 1;
            SetPlaying(false);
        }

        Closed += (_, _) => _timer.Stop();
    }

    private void Advance()
    {
        if (_frames.Count == 0)
        {
            return;
        }
        ShowFrame((_index + 1) % _frames.Count);
    }

    private void ShowFrame(int index)
    {
        if (_frames.Count == 0)
        {
            _counter.Text = "no frames";
            _canvas.CurrentIndex = 0; // repaint to the empty state
            return;
        }
        _index = ((index % _frames.Count) + _frames.Count) % _frames.Count;
        _canvas.CurrentIndex = _index;
        _counter.Text = $"frame  {_index + 1}  /  {_frames.Count}";
    }

    // Re-render after a live frame-data edit (a pivot / position / size changed, or frames were added
    // or removed in the editor). The frame list is shared by reference, so its data is already current
    // - this just re-clamps the index, updates the play button + counter, and repaints, so the change
    // shows immediately whether the animation is playing or paused. Pixels aren't re-read (a pivot edit
    // doesn't touch them).
    public void RefreshFrames()
    {
        _playPause.IsEnabled = _frames.Count > 1;
        if (_playing && _frames.Count <= 1)
        {
            SetPlaying(false); // an edit dropped it below what can animate
        }
        ShowFrame(_index);
    }

    private void TogglePlay() => SetPlaying(!_playing);

    // External (automation) speed control: update the visible stepper AND the live timer together
    // (the stepper's Value setter intentionally does not fire ValueChanged).
    public void SetSpeedMs(int ms)
    {
        int v = Math.Clamp(ms, 5, 60000);
        _ms.Value = v;
        _timer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, v));
    }

    public int CurrentFrame => _index;
    public int FrameCount => _frames.Count;

    // Manual stepping (pauses playback). delta wraps around the frame list; ShowFrame clamps/wraps.
    public void StepFrame(int delta)
    {
        SetPlaying(false);
        if (_frames.Count == 0)
        {
            return;
        }
        ShowFrame(_index + delta);
    }

    public void GoToFrame(int index)
    {
        SetPlaying(false);
        ShowFrame(index);
    }

    // Toggles the measurement overlay via the checkbox (which drives the canvas), so the UI stays in
    // sync when the guides are switched on from the MCP automation tool.
    public void SetGuides(bool on) => _guidesBox.IsChecked = on;

    // Toggles the previous-frame onion-skin underlay via its checkbox (same UI-in-sync reason).
    public void SetOnion(bool on) => _onionBox.IsChecked = on;

    // Toggles the all-frames trail composite via its checkbox (same UI-in-sync reason).
    public void SetTrail(bool on) => _trailBox.IsChecked = on;

    // The character-scale reference (ground + head line). No checkbox: it is a measurement value,
    // set from the MCP tool, and 0 turns it off.
    public void SetReferenceHeight(int px) => _canvas.SetReferenceHeight(px);

    public void SetPlaying(bool play)
    {
        _playing = play && _frames.Count > 1;
        if (_playing)
        {
            _timer.Start();
        }
        else
        {
            _timer.Stop();
        }
        _playPause.Content = _playing ? Glyph("M0,0 V12 M6,0 V12") : Glyph("M0,0 L10,6 L0,12 Z");
        ToolTip.SetTip(_playPause, _playing ? "Pause" : "Play");
    }

    // Play (triangle) / pause (two bars) glyph, drawn in the muted metal colour like the caption
    // buttons so it reads as part of the same chrome.
    private static Control Glyph(string data)
    {
        var path = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(data),
            StrokeThickness = 2,
            StrokeLineCap = PenLineCap.Round,
            Width = 12,
            Height = 12,
            Stretch = Stretch.None,
        };
        path[!Shape.StrokeProperty] = new DynamicResourceExtension("HbaMetalBrush");
        path[!Shape.FillProperty] = new DynamicResourceExtension("HbaMetalBrush");
        return path;
    }

    private static Button Flat(string text, Action action)
    {
        var b = new Button { Content = text };
        b.Classes.Add("flat");
        b.Click += (_, _) => action();
        return b;
    }

    // A muted caption to the left of an inline control, matching the render/backdrop bar.
    private static Control LabeledInline(string label, Control field)
    {
        var caption = new TextBlock { Text = label, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        caption[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HbaMutedBrush");
        var stack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(caption);
        stack.Children.Add(field);
        return stack;
    }
}

// The playback surface: crops the current frame out of the full sheet and draws it on a transparency
// checkerboard (same three backdrops as the sprite viewer). When "Align to pivot" is on it reproduces
// the Helbreath client's blit exactly - the client draws every frame of an action at the SAME screen
// position with dest = pos + (pivot_x, pivot_y) (see src/client/sprite.cpp and the original
// Sprite.cpp's PutSpriteFast: dX = sX + pvx). So the pivots are the ENTIRE alignment system, and a
// correctly-pivoted action holds dead still. To stay faithful (and jitter-free) the mapping to the
// window is integer only: an integer zoom and an integer origin, so a frame's pixels land on the same
// device-pixel grid every frame - a 1:1 magnified copy of the in-game image, never a sub-pixel shift.
internal sealed class AnimationCanvas : Control
{
    private readonly Bitmap _sheet;
    private readonly byte[] _raw;      // straight-alpha RGBA of the sheet, for building the tinted onion copy
    private Bitmap? _onionSheet;       // fuchsia-tinted copy of the sheet, built lazily when onion is first shown
    private readonly IReadOnlyList<Frame> _frames;
    private int _index;
    private int _backdrop; // 0 Dark, 1 Light, 2 Grey
    private bool _alignPivot = true;
    private bool _showGuides;
    private bool _showOnion;
    private bool _showTrail;
    private int _referenceHeight;      // 0 = off; else draw a body-height reference above the anchor
    private const double OnionOpacity = 0.45; // ghost strength for the previous-frame underlay
    private const double TrailOpacity = 0.32; // strength of each non-current frame in trail mode

    // Backdrop palette mirrors SpriteCanvas so the two viewers feel identical.
    private static readonly IBrush[] WorkspaceSolid =
    {
        new SolidColorBrush(Color.Parse("#151517")),
        new SolidColorBrush(Color.Parse("#C7C7C9")),
        new SolidColorBrush(Color.Parse("#2A2A2C")),
    };
    private static readonly IBrush[] CheckerBase =
    {
        new SolidColorBrush(Color.Parse("#232325")),
        new SolidColorBrush(Color.Parse("#E6E6E8")),
        new SolidColorBrush(Color.Parse("#3C3C3E")),
    };
    private static readonly IBrush[] CheckerAlt =
    {
        new SolidColorBrush(Color.Parse("#2C2C2E")),
        new SolidColorBrush(Color.Parse("#F2F2F4")),
        new SolidColorBrush(Color.Parse("#484A4C")),
    };

    // Measurement overlay: a faint sprite-pixel grid + a bright anchor crosshair (the pivot origin
    // every frame is pinned to - the impact column and the ground line).
    private static readonly IPen GuideGridPen = new Pen(new SolidColorBrush(Color.FromArgb(34, 130, 200, 255)), 1);
    private static readonly IPen GuideAxisPen = new Pen(new SolidColorBrush(Color.FromArgb(220, 232, 106, 90)), 1);

    // Scale reference: the ground line the effect stands on and the head line a nominal body height
    // above it, with a faint band between them for the body's vertical extent. Deliberately a
    // different hue from the red anchor crosshair so the two overlays never read as one.
    private static readonly IPen ReferenceLinePen = new Pen(new SolidColorBrush(Color.FromArgb(200, 120, 220, 150)), 1);
    private static readonly IBrush ReferenceBandBrush = new SolidColorBrush(Color.FromArgb(26, 120, 220, 150));

    public AnimationCanvas(Bitmap sheet, byte[] rawRgba, IReadOnlyList<Frame> frames)
    {
        _sheet = sheet;
        _raw = rawRgba;
        _frames = frames;
        ClipToBounds = true;
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.None);
        // Re-fit (and re-centre) whenever the window is resized.
        this.GetObservable(BoundsProperty).Subscribe(new AnonymousObserver(() => InvalidateVisual()));
    }

    // A fuchsia-tinted copy of the sheet, so the onion-skin ghost reads as clearly NOT the live frame.
    // Built once, lazily, the first time onion skin is shown. Each pixel's colour is blended most of the
    // way to fuchsia (255,0,255) while keeping its original alpha, so the previous frame's silhouette
    // shows in bright pink. Falls back to the untinted sheet if the build fails.
    private Bitmap OnionSheet()
    {
        if (_onionSheet is not null)
        {
            return _onionSheet;
        }
        int w = _sheet.PixelSize.Width, h = _sheet.PixelSize.Height;
        if (_raw.Length < w * h * 4)
        {
            return _onionSheet = _sheet;
        }
        var t = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            int p = i * 4;
            t[p + 0] = (byte)(_raw[p + 0] * 0.3 + 255 * 0.7); // R -> toward 255
            t[p + 1] = (byte)(_raw[p + 1] * 0.3);             // G -> toward 0
            t[p + 2] = (byte)(_raw[p + 2] * 0.3 + 255 * 0.7); // B -> toward 255
            t[p + 3] = _raw[p + 3];                           // keep the original alpha (the silhouette)
        }
        try { return _onionSheet = BitmapUtil.FromRgbaImmutable(t, w, h); }
        catch { return _onionSheet = _sheet; }
    }

    public int CurrentIndex
    {
        set { _index = value; InvalidateVisual(); }
    }

    public void SetBackdrop(int mode)
    {
        _backdrop = Math.Clamp(mode, 0, 2);
        InvalidateVisual();
    }

    public void SetAlignPivot(bool on)
    {
        _alignPivot = on;
        InvalidateVisual();
    }

    public void SetGuides(bool on)
    {
        _showGuides = on;
        InvalidateVisual();
    }

    public void SetOnion(bool on)
    {
        _showOnion = on;
        InvalidateVisual();
    }

    public void SetTrail(bool on)
    {
        _showTrail = on;
        InvalidateVisual();
    }

    public void SetReferenceHeight(int px)
    {
        _referenceHeight = Math.Clamp(px, 0, 4096);
        InvalidateVisual();
    }

    // The stable content box the frames are laid out inside, in sheet pixels. Aligned mode unions
    // every frame around a common pivot anchor; unaligned mode is just the largest frame, centred.
    private (double boxW, double boxH, double anchorX, double anchorY) ContentBox()
    {
        if (_frames.Count == 0)
        {
            return (0, 0, 0, 0);
        }
        if (_alignPivot)
        {
            // The client draws a frame's top-left at pos + pivot, so relative to the shared anchor
            // (the entity position "pos") a frame spans [PivotX, PivotX+W] x [PivotY, PivotY+H]. The
            // union of those is the box; the anchor sits at (-minX, -minY) inside it. All integers.
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            foreach (var f in _frames)
            {
                minX = Math.Min(minX, f.PivotX);
                minY = Math.Min(minY, f.PivotY);
                maxX = Math.Max(maxX, f.PivotX + f.W);
                maxY = Math.Max(maxY, f.PivotY + f.H);
            }
            if (_referenceHeight > 0)
            {
                // Keep the reference figure's full extent inside the box (ground line at the anchor,
                // head line above it), so "does the last frame clear the head" is actually visible
                // even when no frame reaches that high.
                minY = Math.Min(minY, -_referenceHeight);
                maxY = Math.Max(maxY, 0);
            }
            return (maxX - minX, maxY - minY, -minX, -minY);
        }
        double w = 0, h = 0;
        foreach (var f in _frames)
        {
            w = Math.Max(w, f.W);
            h = Math.Max(h, f.H);
        }
        return (w, h, 0, 0);
    }

    // Where the current frame's top-left sits inside the content box (sheet pixels).
    private Point FramePlacement(Frame f, double boxW, double boxH, double anchorX, double anchorY)
        => _alignPivot
            ? new Point(anchorX + f.PivotX, anchorY + f.PivotY)
            : new Point((boxW - f.W) / 2, (boxH - f.H) / 2);

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(WorkspaceSolid[_backdrop], new Rect(Bounds.Size));

        if (_frames.Count == 0 || Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            return;
        }

        var (boxW, boxH, anchorX, anchorY) = ContentBox();
        if (boxW <= 0 || boxH <= 0)
        {
            return;
        }

        // Match the client's integer-pixel blit: pick an INTEGER zoom (the largest that fits, min 1x)
        // and an integer origin, so a frame's pixels always land on the same device-pixel grid - the
        // preview is a 1:1 magnified copy of the in-game image. Only a sheet too big for even 1x falls
        // back to a fractional shrink-to-fit (the game never scales, so that path is viewer-only).
        const double pad = 28;
        double fit = Math.Min((Bounds.Width - pad) / boxW, (Bounds.Height - pad) / boxH);
        int zoom = (int)Math.Floor(fit);
        bool integral = zoom >= 1;
        double scale = integral ? zoom : Math.Max(0.02, fit);
        double drawW = boxW * scale;
        double drawH = boxH * scale;
        double originX = (Bounds.Width - drawW) / 2;
        double originY = (Bounds.Height - drawH) / 2;
        if (integral)
        {
            originX = Math.Round(originX);
            originY = Math.Round(originY);
        }
        var boxRect = new Rect(originX, originY, drawW, drawH);

        // Checkerboard behind the whole content box, so transparent margins around a frame still
        // read as transparent (and the frame's own alpha shows through).
        using (context.PushClip(boxRect))
        {
            context.FillRectangle(CheckerBase[_backdrop], boxRect);
            double cellImage = 4;               // 4px checker cells, in sheet space
            double cell = Math.Max(6, cellImage * scale);
            int cols = (int)Math.Ceiling(drawW / cell);
            int rows = (int)Math.Ceiling(drawH / cell);
            for (int row = 0; row < rows; row++)
            {
                for (int col = 0; col < cols; col++)
                {
                    if (((row + col) & 1) == 0)
                    {
                        double x = originX + col * cell;
                        double y = originY + row * cell;
                        context.FillRectangle(CheckerAlt[_backdrop], new Rect(x, y, Math.Min(cell, boxRect.Right - x), Math.Min(cell, boxRect.Bottom - y)));
                    }
                }
            }
        }

        // The scale reference sits UNDER the art: a ground line through the anchor and a second line
        // a nominal body height above it, so "does this clear the head" is answerable at a glance.
        // Only meaningful in pivot-aligned mode - unaligned centres each frame and has no anchor, so
        // the lines would measure from a point the art is not placed against.
        if (_referenceHeight > 0 && _alignPivot)
        {
            DrawReference(context, originX, originY, drawW, scale, anchorY);
        }

        int idx = ((_index % _frames.Count) + _frames.Count) % _frames.Count;
        // Trail: every frame composited at its own pivot at once, so the whole motion path reads as a
        // single image - a stutter or a drift in the pivot sequence is obvious immediately. (Onion skin
        // answers a different question: what changed between two adjacent frames.)
        if (_showTrail && _frames.Count > 1)
        {
            for (int i = 0; i < _frames.Count; i++)
            {
                if (i != idx)
                {
                    DrawFrame(context, _sheet, _frames[i], boxW, boxH, anchorX, anchorY, originX, originY, scale, integral, TrailOpacity);
                }
            }
        }
        // Onion skin: a faint ghost of the previous frame underneath, so motion (and any pivot drift)
        // reads at a glance. Drawn first, so the current frame sits on top at full opacity.
        if (_showOnion && _frames.Count > 1)
        {
            int prev = (idx - 1 + _frames.Count) % _frames.Count;
            DrawFrame(context, OnionSheet(), _frames[prev], boxW, boxH, anchorX, anchorY, originX, originY, scale, integral, OnionOpacity);
        }
        DrawFrame(context, _sheet, _frames[idx], boxW, boxH, anchorX, anchorY, originX, originY, scale, integral, 1.0);

        if (_showGuides)
        {
            DrawGuides(context, originX, originY, drawW, drawH, scale, boxW, boxH, anchorX, anchorY, integral);
        }
    }

    // Draws one frame's pixels from `image` at its placement inside the content box, at the given
    // opacity (< 1 for the onion-skin ghost, which passes the fuchsia-tinted sheet). Uses the exact same
    // integer-grid placement as the live frame, so the ghost and the current frame line up on the same
    // pixels.
    private void DrawFrame(DrawingContext context, Bitmap image, Frame frame, double boxW, double boxH, double anchorX, double anchorY,
        double originX, double originY, double scale, bool integral, double opacity)
    {
        if (frame.W == 0 || frame.H == 0)
        {
            return;
        }
        // Clamp the source rect to the sheet so a stray oversized frame can't throw.
        double sx = Math.Clamp(frame.X, 0, _sheet.PixelSize.Width);
        double sy = Math.Clamp(frame.Y, 0, _sheet.PixelSize.Height);
        double sw = Math.Clamp(frame.W, 0, _sheet.PixelSize.Width - sx);
        double sh = Math.Clamp(frame.H, 0, _sheet.PixelSize.Height - sy);
        if (sw <= 0 || sh <= 0)
        {
            return;
        }
        var src = new Rect(sx, sy, sw, sh);
        var place = FramePlacement(frame, boxW, boxH, anchorX, anchorY);
        // Integer zoom + integer origin + integer pivot => an integer destination, so every frame shares
        // one pixel grid (no sub-pixel jitter). Centred mode can land on a half pixel, so round.
        double px = integral ? Math.Round(place.X) : place.X;
        double py = integral ? Math.Round(place.Y) : place.Y;
        var dst = new Rect(originX + px * scale, originY + py * scale, sw * scale, sh * scale);
        if (opacity < 1.0)
        {
            using (context.PushOpacity(opacity))
            {
                context.DrawImage(image, src, dst);
            }
        }
        else
        {
            context.DrawImage(image, src, dst);
        }
    }

    // The character-scale reference: a ground line through the pivot anchor and a head line
    // referenceHeight sprite-pixels above it (screen-Y up = negative pivot), with a translucent band
    // spanning the body between them. No text - text in an immediate-mode Render leaks a transform
    // onto the context and displaces every later draw.
    private void DrawReference(DrawingContext context, double originX, double originY, double drawW,
        double scale, double anchorY)
    {
        double ground = originY + anchorY * scale;
        double head = originY + (anchorY - _referenceHeight) * scale;
        var band = new Rect(originX, head, drawW, Math.Max(0, ground - head));
        context.FillRectangle(ReferenceBandBrush, band);
        context.DrawLine(ReferenceLinePen, new Point(originX, ground), new Point(originX + drawW, ground));
        context.DrawLine(ReferenceLinePen, new Point(originX, head), new Point(originX + drawW, head));
    }

    // Measurement overlay drawn ON TOP of the frame: a faint sprite-pixel grid (only when zoomed in
    // enough to be legible) plus a bright crosshair through the pivot anchor - the fixed origin every
    // frame is pinned to, i.e. the impact column (vertical) and the ground line (horizontal).
    private void DrawGuides(DrawingContext context, double originX, double originY, double drawW, double drawH,
        double scale, double boxW, double boxH, double anchorX, double anchorY, bool integral)
    {
        if (integral && scale >= 4)
        {
            int cols = (int)Math.Round(boxW);
            int rows = (int)Math.Round(boxH);
            for (int i = 0; i <= cols; i++)
            {
                double x = originX + i * scale;
                context.DrawLine(GuideGridPen, new Point(x, originY), new Point(x, originY + drawH));
            }
            for (int j = 0; j <= rows; j++)
            {
                double y = originY + j * scale;
                context.DrawLine(GuideGridPen, new Point(originX, y), new Point(originX + drawW, y));
            }
        }

        double ax = originX + anchorX * scale;
        double ay = originY + anchorY * scale;
        context.DrawLine(GuideAxisPen, new Point(ax, 0), new Point(ax, Bounds.Height));
        context.DrawLine(GuideAxisPen, new Point(0, ay), new Point(Bounds.Width, ay));
    }
}

// Minimal IObserver<Rect> that just runs a callback - used to re-render on resize without pulling in
// System.Reactive.
internal sealed class AnonymousObserver : IObserver<Rect>
{
    private readonly Action _onNext;
    public AnonymousObserver(Action onNext) => _onNext = onNext;
    public void OnCompleted() { }
    public void OnError(Exception error) { }
    public void OnNext(Rect value) => _onNext();
}
