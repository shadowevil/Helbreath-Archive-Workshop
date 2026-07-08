using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Hba.Core;

namespace Hba.Workbench;

// The image / spritesheet viewer and frame editor. Renders the raw-RGBA sheet on a checkerboard
// that is CLIPPED to the image (so the image bounds are unambiguous), with an explicit backdrop
// mode (Dark/Light/Grey) chosen independently of the app theme so bright or dark pixels never
// hide. The SELECTED frame gets draggable corner handles (visual resize, corner-aware cursor +
// highlight). Shift-drag draws a new frame; middle-click sets the selected frame's pivot; wheel
// zooms around the cursor; plain drag pans.
public sealed class SpriteCanvas : Control
{
    private enum DragMode { None, Pan, ResizeCorner, DrawNew }

    private Bitmap? _bitmap;
    private List<Frame> _frames = new();
    private double _scale = 1.0;
    private Point _offset;
    private Point? _lastDrag;
    private bool _fitPending = true;
    private int _selected = -1;
    private int _backdrop; // 0 Dark, 1 Light, 2 Grey

    private DragMode _mode = DragMode.None;
    private int _resizeCorner = -1;
    private int _hoverCorner = -1;
    private Point _fixedCornerImg;
    private Point _drawStartImg;
    private Point _drawCurrentImg;

    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly Cursor CrossCursor = new(StandardCursorType.Cross);
    private static readonly Cursor[] CornerCursors =
    {
        new(StandardCursorType.TopLeftCorner),
        new(StandardCursorType.TopRightCorner),
        new(StandardCursorType.BottomLeftCorner),
        new(StandardCursorType.BottomRightCorner),
    };
    private const double HandleHit = 9;
    private const double HandleSize = 8;

    public event Action<int>? FrameClicked;
    public event Action<int>? FrameChanged;

    public int SelectedIndex
    {
        get => _selected;
        set { _selected = value; InvalidateVisual(); }
    }

    public SpriteCanvas()
    {
        ClipToBounds = true;
        Focusable = true;
        Cursor = HandCursor;
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.None);
    }

    public void SetContent(Bitmap? bitmap, List<Frame> frames)
    {
        _bitmap = bitmap;
        _frames = frames;
        _selected = -1;
        _fitPending = true;
        InvalidateVisual();
    }

    public void SetInterpolation(BitmapInterpolationMode mode)
    {
        RenderOptions.SetBitmapInterpolationMode(this, mode);
        InvalidateVisual();
    }

    public void SetBackdrop(int mode)
    {
        _backdrop = mode;
        InvalidateVisual();
    }

    public void UpdateFrames(List<Frame> frames)
    {
        _frames = frames;
        InvalidateVisual();
    }

    // Solid workspace surround (fills the whole canvas), distinct from the transparency
    // checkerboard that sits only under the image - like Photoshop. Indexed by backdrop mode.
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
    private static readonly IBrush HandleHot = new SolidColorBrush(Color.Parse("#FFFFFF"));
    private static readonly IPen PivotPen = new Pen(new SolidColorBrush(Color.Parse("#E86A5A")), 1);

    // Frame overlay colours flip with the backdrop so they always contrast (indexed by backdrop:
    // Dark / Light / Grey). Light backdrop gets dark outlines; dark/grey get light ones.
    private static readonly IPen[] FramePens =
    {
        new Pen(new SolidColorBrush(Color.Parse("#C7B274")), 1),
        new Pen(new SolidColorBrush(Color.Parse("#5A4A16")), 1),
        new Pen(new SolidColorBrush(Color.Parse("#E4D392")), 1),
    };
    private static readonly IPen[] SelectedPens =
    {
        new Pen(new SolidColorBrush(Color.Parse("#F2E6B8")), 2),
        new Pen(new SolidColorBrush(Color.Parse("#3A2E0A")), 2),
        new Pen(new SolidColorBrush(Color.Parse("#FFF1C2")), 2),
    };
    private static readonly IPen[] DrawPens =
    {
        new Pen(new SolidColorBrush(Color.Parse("#F2E6B8")), 1, DashStyle.Dash),
        new Pen(new SolidColorBrush(Color.Parse("#3A2E0A")), 1, DashStyle.Dash),
        new Pen(new SolidColorBrush(Color.Parse("#FFF1C2")), 1, DashStyle.Dash),
    };
    private static readonly IBrush[] HandleFills =
    {
        new SolidColorBrush(Color.Parse("#F2E6B8")),
        new SolidColorBrush(Color.Parse("#4A3C12")),
        new SolidColorBrush(Color.Parse("#F2E6B8")),
    };
    private static readonly IPen[] HandlePens =
    {
        new Pen(new SolidColorBrush(Color.Parse("#111112")), 1),
        new Pen(new SolidColorBrush(Color.Parse("#EDE7D2")), 1),
        new Pen(new SolidColorBrush(Color.Parse("#111112")), 1),
    };

    private Point ToImage(Point screen) => new((screen.X - _offset.X) / _scale, (screen.Y - _offset.Y) / _scale);
    private Point ToScreen(double ix, double iy) => new(_offset.X + ix * _scale, _offset.Y + iy * _scale);

    // Clamps an image-space point to the image bounds, so a dragged corner / drawn rect can
    // never leave the sheet (which would otherwise grow the opposite edge past the border).
    private Point ClampToImage(Point img)
    {
        if (_bitmap is null)
        {
            return img;
        }
        return new Point(
            Math.Clamp(img.X, 0, _bitmap.PixelSize.Width),
            Math.Clamp(img.Y, 0, _bitmap.PixelSize.Height));
    }

    private void FitToView()
    {
        if (_bitmap is null || Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            return;
        }
        const double pad = 24;
        double sx = (Bounds.Width - pad) / _bitmap.PixelSize.Width;
        double sy = (Bounds.Height - pad) / _bitmap.PixelSize.Height;
        _scale = Math.Max(0.05, Math.Min(sx, sy));
        _offset = new Point(
            (Bounds.Width - _bitmap.PixelSize.Width * _scale) / 2,
            (Bounds.Height - _bitmap.PixelSize.Height * _scale) / 2);
        _fitPending = false;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (_bitmap is null)
        {
            return;
        }
        var cursor = e.GetPosition(this);
        double factor = e.Delta.Y > 0 ? 1.1 : 1.0 / 1.1;
        double newScale = Math.Clamp(_scale * factor, 0.05, 40.0);
        _offset = cursor - (cursor - _offset) * (newScale / _scale);
        _scale = newScale;
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        var pos = e.GetPosition(this);
        var props = e.GetCurrentPoint(this).Properties;

        // Middle-click sets the selected frame's pivot to the clicked pixel.
        if (props.IsMiddleButtonPressed)
        {
            if (_bitmap is not null && _selected >= 0 && _selected < _frames.Count)
            {
                var img = ToImage(pos);
                var f = _frames[_selected];
                f.PivotX = (short)Math.Clamp((int)Math.Round(f.X - img.X), -32768, 32767);
                f.PivotY = (short)Math.Clamp((int)Math.Round(f.Y - img.Y), -32768, 32767);
                _frames[_selected] = f;
                FrameChanged?.Invoke(_selected);
                InvalidateVisual();
            }
            return;
        }
        if (!props.IsLeftButtonPressed)
        {
            return;
        }
        e.Pointer.Capture(this);

        // Shift-drag: draw a brand-new frame rectangle.
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && _bitmap is not null)
        {
            _mode = DragMode.DrawNew;
            _drawStartImg = _drawCurrentImg = ClampToImage(ToImage(pos));
            InvalidateVisual();
            return;
        }

        // Corner handle of the selected frame: start a visual resize.
        int corner = HitTestHandle(pos);
        if (corner >= 0)
        {
            _mode = DragMode.ResizeCorner;
            _resizeCorner = corner;
            _hoverCorner = corner;
            var f = _frames[_selected];
            _fixedCornerImg = corner switch
            {
                0 => new Point(f.X + f.W, f.Y + f.H), // dragging TL, fix BR
                1 => new Point(f.X, f.Y + f.H),       // TR -> fix BL
                2 => new Point(f.X + f.W, f.Y),       // BL -> fix TR
                _ => new Point(f.X, f.Y),             // BR -> fix TL
            };
            Cursor = CornerCursors[corner];
            return;
        }

        // Otherwise: select a frame if one is under the cursor, then pan.
        int hit = HitTestFrame(pos);
        if (hit >= 0)
        {
            _selected = hit;
            FrameClicked?.Invoke(hit);
            InvalidateVisual();
        }
        _mode = DragMode.Pan;
        _lastDrag = pos;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        var pos = e.GetPosition(this);

        if (_mode == DragMode.None)
        {
            int corner = HitTestHandle(pos);
            if (corner != _hoverCorner)
            {
                _hoverCorner = corner;
                InvalidateVisual();
            }
            Cursor = corner >= 0 ? CornerCursors[corner]
                : e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? CrossCursor
                : HandCursor;
            return;
        }
        if (_mode == DragMode.Pan && _lastDrag is { } last)
        {
            _offset += pos - last;
            _lastDrag = pos;
            InvalidateVisual();
        }
        else if (_mode == DragMode.ResizeCorner && _selected >= 0 && _selected < _frames.Count)
        {
            var cur = ClampToImage(ToImage(pos));
            ApplyRect(_selected, _fixedCornerImg.X, _fixedCornerImg.Y, cur.X, cur.Y);
            FrameChanged?.Invoke(_selected);
            InvalidateVisual();
        }
        else if (_mode == DragMode.DrawNew)
        {
            _drawCurrentImg = ClampToImage(ToImage(pos));
            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_mode == DragMode.DrawNew && _bitmap is not null)
        {
            int x = (int)Math.Round(Math.Min(_drawStartImg.X, _drawCurrentImg.X));
            int y = (int)Math.Round(Math.Min(_drawStartImg.Y, _drawCurrentImg.Y));
            int w = (int)Math.Round(Math.Abs(_drawCurrentImg.X - _drawStartImg.X));
            int h = (int)Math.Round(Math.Abs(_drawCurrentImg.Y - _drawStartImg.Y));
            if (w >= 1 && h >= 1)
            {
                _frames.Add(new Frame
                {
                    X = (ushort)Math.Clamp(x, 0, 65535),
                    Y = (ushort)Math.Clamp(y, 0, 65535),
                    W = (ushort)Math.Clamp(w, 0, 65535),
                    H = (ushort)Math.Clamp(h, 0, 65535),
                });
                _selected = _frames.Count - 1;
                FrameChanged?.Invoke(_selected);
            }
        }
        _mode = DragMode.None;
        _lastDrag = null;
        _resizeCorner = -1;
        e.Pointer.Capture(null);
        InvalidateVisual();
    }

    private void ApplyRect(int idx, double x0, double y0, double x1, double y1)
    {
        int x = Math.Max(0, (int)Math.Round(Math.Min(x0, x1)));
        int y = Math.Max(0, (int)Math.Round(Math.Min(y0, y1)));
        int w = (int)Math.Round(Math.Abs(x1 - x0));
        int h = (int)Math.Round(Math.Abs(y1 - y0));
        var f = _frames[idx];
        f.X = (ushort)Math.Clamp(x, 0, 65535);
        f.Y = (ushort)Math.Clamp(y, 0, 65535);
        f.W = (ushort)Math.Clamp(w, 0, 65535);
        f.H = (ushort)Math.Clamp(h, 0, 65535);
        _frames[idx] = f;
    }

    private int HitTestFrame(Point screen)
    {
        if (_bitmap is null || _scale <= 0)
        {
            return -1;
        }
        var p = ToImage(screen);
        for (int i = _frames.Count - 1; i >= 0; i--)
        {
            var f = _frames[i];
            if (p.X >= f.X && p.X < f.X + f.W && p.Y >= f.Y && p.Y < f.Y + f.H)
            {
                return i;
            }
        }
        return -1;
    }

    // Returns the CLOSEST corner of the selected frame within the grab radius (so overlapping
    // handles on tiny frames still pick the right one), or -1.
    private int HitTestHandle(Point screen)
    {
        if (_selected < 0 || _selected >= _frames.Count)
        {
            return -1;
        }
        var f = _frames[_selected];
        Span<Point> corners = stackalloc Point[4]
        {
            ToScreen(f.X, f.Y),
            ToScreen(f.X + f.W, f.Y),
            ToScreen(f.X, f.Y + f.H),
            ToScreen(f.X + f.W, f.Y + f.H),
        };
        int best = -1;
        double bestDist = HandleHit * HandleHit;
        for (int i = 0; i < 4; i++)
        {
            double dx = screen.X - corners[i].X;
            double dy = screen.Y - corners[i].Y;
            double d = dx * dx + dy * dy;
            if (d <= bestDist)
            {
                bestDist = d;
                best = i;
            }
        }
        return best;
    }

    public override void Render(DrawingContext context)
    {
        // Solid workspace fills the whole canvas (separate from the checker).
        context.FillRectangle(WorkspaceSolid[_backdrop], new Rect(Bounds.Size));

        if (_bitmap is null)
        {
            return;
        }
        if (_fitPending)
        {
            FitToView();
        }

        double w = _bitmap.PixelSize.Width * _scale;
        double h = _bitmap.PixelSize.Height * _scale;
        var imgRect = new Rect(_offset.X, _offset.Y, w, h);

        // Checkerboard is CLIPPED to the image so its bounds are unambiguous; the area outside
        // is left to the editor background. Colours come from the explicit backdrop mode.
        var baseBrush = CheckerBase[_backdrop];
        var altBrush = CheckerAlt[_backdrop];
        // Only iterate the cells actually on screen (image rect clipped to the viewport) -
        // otherwise a zoomed-in sheet spans millions of off-screen cells and murders perf.
        var visible = imgRect.Intersect(new Rect(Bounds.Size));
        using (context.PushClip(imgRect))
        {
            context.FillRectangle(baseBrush, imgRect);
            if (visible.Width > 0 && visible.Height > 0)
            {
                // The cell is a power-of-two block of IMAGE pixels, aligned to the pixel grid and
                // scaling with zoom (pixel-locked when zoomed in), doubled as needed to keep a
                // sane on-screen size when zoomed out.
                double cellImage = 1;
                double cellScreen = _scale;
                while (cellScreen < 8)
                {
                    cellImage *= 2;
                    cellScreen = cellImage * _scale;
                }
                int firstCol = (int)Math.Floor((visible.X - _offset.X) / cellScreen);
                int firstRow = (int)Math.Floor((visible.Y - _offset.Y) / cellScreen);
                for (int row = firstRow; ; row++)
                {
                    double yy = _offset.Y + row * cellScreen;
                    if (yy >= visible.Bottom) break;
                    for (int col = firstCol; ; col++)
                    {
                        double xx = _offset.X + col * cellScreen;
                        if (xx >= visible.Right) break;
                        if (((row + col) & 1) == 0)
                        {
                            context.FillRectangle(altBrush, new Rect(xx, yy, cellScreen, cellScreen));
                        }
                    }
                }
            }
        }

        context.DrawImage(_bitmap, imgRect);

        for (int i = 0; i < _frames.Count; i++)
        {
            var f = _frames[i];
            var rect = new Rect(_offset.X + f.X * _scale, _offset.Y + f.Y * _scale, f.W * _scale, f.H * _scale);
            context.DrawRectangle(null, i == _selected ? SelectedPens[_backdrop] : FramePens[_backdrop], rect);

            double px = _offset.X + (f.X - f.PivotX) * _scale;
            double py = _offset.Y + (f.Y - f.PivotY) * _scale;
            context.DrawLine(PivotPen, new Point(px - 4, py), new Point(px + 4, py));
            context.DrawLine(PivotPen, new Point(px, py - 4), new Point(px, py + 4));
        }

        // Corner handles on the selected frame only; the hovered/dragged one is highlighted.
        if (_selected >= 0 && _selected < _frames.Count)
        {
            var f = _frames[_selected];
            DrawHandle(context, ToScreen(f.X, f.Y), _hoverCorner == 0);
            DrawHandle(context, ToScreen(f.X + f.W, f.Y), _hoverCorner == 1);
            DrawHandle(context, ToScreen(f.X, f.Y + f.H), _hoverCorner == 2);
            DrawHandle(context, ToScreen(f.X + f.W, f.Y + f.H), _hoverCorner == 3);
        }

        if (_mode == DragMode.DrawNew)
        {
            var a = ToScreen(Math.Min(_drawStartImg.X, _drawCurrentImg.X), Math.Min(_drawStartImg.Y, _drawCurrentImg.Y));
            double rw = Math.Abs(_drawCurrentImg.X - _drawStartImg.X) * _scale;
            double rh = Math.Abs(_drawCurrentImg.Y - _drawStartImg.Y) * _scale;
            context.DrawRectangle(null, DrawPens[_backdrop], new Rect(a.X, a.Y, rw, rh));
        }
    }

    private void DrawHandle(DrawingContext context, Point center, bool hot)
    {
        double size = hot ? HandleSize + 3 : HandleSize;
        var rect = new Rect(center.X - size / 2, center.Y - size / 2, size, size);
        context.DrawRectangle(hot ? HandleHot : HandleFills[_backdrop], HandlePens[_backdrop], rect);
    }
}
