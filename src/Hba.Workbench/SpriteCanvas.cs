using System;
using System.Collections.Generic;
using System.Globalization;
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
// zooms around the cursor; plain drag pans. Ctrl-click adds/removes frames from a multi-selection
// (for Combine); right-click raises a context request. A viewport crosshair and a hotkey legend
// are optional overlays.
public sealed class SpriteCanvas : Control
{
    private enum DragMode { None, Pan, ResizeCorner, DrawNew }

    // A power-of-two mip chain, sized to the source. A huge sheet (8192x8192 = 256 MiB) is far too slow
    // to draw at full resolution when zoomed out - the GPU re-samples the whole texture minified with no
    // mipmaps (~8 fps measured). Level 0 is the full-res (immutable, GPU-cached) original; each deeper
    // level halves the dimensions down to LodFloor, so a big image gets several small levels and an image
    // <= LodMinNative gets none (it draws full-res directly). Per render we draw the shallowest level
    // whose resolution still covers the on-screen size, clipped to the visible crop - so the GPU never
    // samples the full texture nor off-screen pixels. The whole chain for 8K adds only ~85 MB.
    private const int LodFloor = 512;      // smallest mip level's longest side
    private const int LodMinNative = 2048; // images this small or smaller draw full-res directly

    private Bitmap? _bitmap;
    private Bitmap?[] _lods = System.Array.Empty<Bitmap?>(); // [0]=full, [1]=half, [2]=quarter...
    private List<Frame> _frames = new();
    private double _scale = 1.0;
    private Point _offset;
    private Point? _lastDrag;
    private bool _fitPending = true;
    // All selected frames (for Combine), in selection order; the LAST element is the primary that
    // drives the editor panel. Empty means nothing selected. Single source of truth - SelectedIndex
    // is derived from it, so there is no separate primary field to keep in sync.
    private readonly List<int> _selection = new();
    private int _backdrop; // 0 Dark, 1 Light, 2 Grey

    private DragMode _mode = DragMode.None;
    private int _resizeCorner = -1;
    private int _hoverCorner = -1;
    private Point _fixedCornerImg;
    private Point _drawStartImg;
    private Point _drawCurrentImg;

    // Overlay state.
    private bool _showCrosshair;
    private Point _pointer;
    private bool _pointerInside;
    private bool _ctrlActive;
    private bool _shiftActive;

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

    // Raised just before an interactive edit mutates a frame, so the host can snapshot for undo.
    // The bool is a coalesce hint (true = group rapid changes into one undo step).
    public event Action<bool>? BeforeEdit;

    // Asked before an interactive edit starts (a pivot click, a corner resize, a new rectangle); false
    // refuses it and the press only selects / pans. The host answers false while the archive is being
    // extracted. Null allows every edit.
    public Func<bool>? CanEdit { get; set; }

    private bool EditAllowed => CanEdit?.Invoke() ?? true;

    // Raised on right-click with the frame index under the cursor (-1 if none), so the host can
    // pop a canvas context menu (Combine / Center pivot / Delete).
    public event Action<int>? FrameContextRequested;

    public int SelectedIndex
    {
        get => _selection.Count > 0 ? _selection[^1] : -1;
        set
        {
            _selection.Clear();
            if (value >= 0)
            {
                _selection.Add(value);
            }
            InvalidateVisual();
        }
    }

    // Every selected frame index (the primary plus any Ctrl-added ones), for Combine.
    public IReadOnlyList<int> SelectedIndices => _selection;

    // Sets the multi-selection directly (the programmatic equivalent of Ctrl+clicking each index in
    // turn - the last valid index becomes the primary). FrameClicked notifies the editor panel; it
    // must NOT write SelectedIndex back, or the set would collapse to one frame.
    public void SetSelection(IReadOnlyList<int> indices)
    {
        _selection.Clear();
        foreach (int i in indices)
        {
            if (i >= 0 && i < _frames.Count && !_selection.Contains(i))
            {
                _selection.Add(i);
            }
        }
        FrameClicked?.Invoke(SelectedIndex);
        InvalidateVisual();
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
        _selection.Clear();
        _fitPending = true;
        ResetLods();
        InvalidateVisual();
    }

    // Drops any built LOD copies, sizes the mip chain to the current image (small images get no chain
    // and draw full-res directly), and builds the whole chain eagerly. Runs once per content change,
    // OUTSIDE the render pass - building a RenderTargetBitmap inside Render nests drawing contexts on
    // the same GPU surface, which corrupts the frame and flickers.
    private void ResetLods()
    {
        for (int i = 1; i < _lods.Length; i++) { _lods[i]?.Dispose(); }
        if (_bitmap is null)
        {
            _lods = System.Array.Empty<Bitmap?>();
            return;
        }
        int longest = Math.Max(_bitmap.PixelSize.Width, _bitmap.PixelSize.Height);
        bool useLod = longest > LodMinNative;
        int levels = 1; // level 0 = full res
        while ((longest >> levels) >= LodFloor) { levels++; }
        _lods = new Bitmap?[useLod ? levels : 1];
        _lods[0] = _bitmap;
        if (useLod)
        {
            BuildLods();
        }
    }

    // Builds each mip from the previous level (a cheap 2x GPU downscale), so only the first mip pays
    // the cost of sampling the full-res source. Level 0 is the original itself (immutable -> already
    // GPU-cached).
    private void BuildLods()
    {
        for (int k = 1; k < _lods.Length; k++)
        {
            var src = _lods[k - 1] ?? _bitmap!; // previous mip, or the full-res source if it failed to build
            int lw = Math.Max(1, _bitmap!.PixelSize.Width >> k);
            int lh = Math.Max(1, _bitmap.PixelSize.Height >> k);
            try
            {
                // CreateScaledBitmap rejects a WriteableBitmap source, so downscale by drawing into a
                // RenderTargetBitmap (works for any IImage source and stays GPU-resident afterwards).
                var rtb = new RenderTargetBitmap(new PixelSize(lw, lh), new Vector(96, 96));
                using (var ctx = rtb.CreateDrawingContext())
                {
                    ctx.DrawImage(src, new Rect(0, 0, src.PixelSize.Width, src.PixelSize.Height), new Rect(0, 0, lw, lh));
                }
                _lods[k] = rtb;
            }
            catch
            {
                _lods[k] = null; // leave the gap; GetLod falls back to full-res for this level
            }
        }
    }

    // The shallowest mip level whose resolution still covers the on-screen size: level k has dimension
    // native/2^k, and we want native/2^k >= native*scale, i.e. k <= log2(1/scale). The clamp's floor of
    // 0 covers 1:1 and zoomed-in (log2 <= 0 there), where full res is used and culling keeps it cheap.
    private int PickLod() =>
        Math.Clamp((int)Math.Floor(Math.Log2(1.0 / _scale)), 0, _lods.Length - 1);

    // Pure accessor - the chain is built eagerly in ResetLods, so this never draws. Falls back to the
    // full-res original for any level whose build failed.
    private Bitmap? GetLod(int k) =>
        k > 0 && k < _lods.Length && _lods[k] is { } lod ? lod : _bitmap;

    // Draws the image using the zoom-appropriate LOD and only the portion inside the viewport (`vis`,
    // the image rect already intersected with the viewport), so the GPU never samples the full-res
    // texture nor off-screen pixels. On a 1-level chain (small image / 1:1) this draws the full-res
    // original culled - identical output to a plain DrawImage, cheaper when partly off-screen.
    private void DrawImageCulled(DrawingContext context, Rect imgRect, Rect vis)
    {
        if (vis.Width <= 0 || vis.Height <= 0)
        {
            return;
        }
        var lod = GetLod(PickLod());
        if (lod is null)
        {
            return;
        }
        double lw = lod.PixelSize.Width, lh = lod.PixelSize.Height;
        double u0 = (vis.X - imgRect.X) / imgRect.Width;
        double v0 = (vis.Y - imgRect.Y) / imgRect.Height;
        double u1 = (vis.Right - imgRect.X) / imgRect.Width;
        double v1 = (vis.Bottom - imgRect.Y) / imgRect.Height;
        var src = new Rect(u0 * lw, v0 * lh, (u1 - u0) * lw, (v1 - v0) * lh);
        context.DrawImage(lod, src, vis);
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

    public void SetCrosshair(bool on)
    {
        _showCrosshair = on;
        InvalidateVisual();
    }

    // The host feeds live Ctrl/Shift state (from window key events) so the legend highlights the
    // active hotkey even when the pointer is not moving.
    public void SetActiveModifiers(bool ctrl, bool shift)
    {
        if (ctrl == _ctrlActive && shift == _shiftActive)
        {
            return;
        }
        _ctrlActive = ctrl;
        _shiftActive = shift;
        InvalidateVisual();
    }

    public void UpdateFrames(List<Frame> frames)
    {
        _frames = frames;
        // Drop any selection that no longer exists (e.g. after a Combine/Delete shrank the list); the
        // primary (last element) falls back automatically.
        _selection.RemoveAll(i => i < 0 || i >= frames.Count);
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
    private static readonly IPen CrosshairPen = new Pen(new SolidColorBrush(Color.Parse("#E86A5A"), 0.55), 1);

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

    // Annotation (frame-index label) colours per backdrop: a translucent chip with contrasting text.
    private static readonly IBrush[] AnnotationChip =
    {
        new SolidColorBrush(Color.Parse("#121214"), 0.72),
        new SolidColorBrush(Color.Parse("#FBFBFD"), 0.80),
        new SolidColorBrush(Color.Parse("#1C1C1E"), 0.72),
    };
    private static readonly IBrush[] AnnotationText =
    {
        new SolidColorBrush(Color.Parse("#E4D392")),
        new SolidColorBrush(Color.Parse("#4A3C12")),
        new SolidColorBrush(Color.Parse("#E4D392")),
    };
    private static readonly Typeface OverlayFace = new("Cascadia Code, Consolas, monospace");

    // Legend overlay colours (fixed, semi-transparent - readable on any backdrop).
    private static readonly IBrush LegendBg = new SolidColorBrush(Color.Parse("#14141A"), 0.78);
    private static readonly IPen LegendBorder = new Pen(new SolidColorBrush(Color.Parse("#6A6A72"), 0.5), 1);
    private static readonly IBrush LegendKey = new SolidColorBrush(Color.Parse("#C9A24B"));
    private static readonly IBrush LegendKeyActive = new SolidColorBrush(Color.Parse("#FFE7A0"));
    private static readonly IBrush LegendText = new SolidColorBrush(Color.Parse("#C7C7CC"));
    private static readonly IBrush LegendTextActive = new SolidColorBrush(Color.Parse("#FFFFFF"));
    private static readonly IBrush LegendRowHot = new SolidColorBrush(Color.Parse("#C9A24B"), 0.22);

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
        UpdateModifiers(e.KeyModifiers);

        // Middle-click sets the selected frame's pivot to the clicked pixel.
        if (props.IsMiddleButtonPressed)
        {
            int sel = SelectedIndex;
            if (_bitmap is not null && sel >= 0 && sel < _frames.Count && EditAllowed)
            {
                BeforeEdit?.Invoke(false);
                var img = ToImage(pos);
                var f = _frames[sel];
                f.PivotX = (short)Math.Clamp((int)Math.Round(f.X - img.X), -32768, 32767);
                f.PivotY = (short)Math.Clamp((int)Math.Round(f.Y - img.Y), -32768, 32767);
                _frames[sel] = f;
                FrameChanged?.Invoke(sel);
                InvalidateVisual();
            }
            return;
        }
        if (!props.IsLeftButtonPressed)
        {
            return; // right-click is handled on release (context menu)
        }

        // Ctrl-click toggles a frame in/out of the multi-selection (for Combine) - no pan/resize.
        // Adding puts it last (the new primary); removing drops it and the last survivor takes over.
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            int ctrlHit = HitTestFrame(pos);
            if (ctrlHit >= 0)
            {
                int at = _selection.IndexOf(ctrlHit);
                if (at >= 0)
                {
                    _selection.RemoveAt(at);
                }
                else
                {
                    _selection.Add(ctrlHit);
                }
                FrameClicked?.Invoke(SelectedIndex);
                InvalidateVisual();
            }
            return;
        }

        e.Pointer.Capture(this);

        // Shift-drag: draw a brand-new frame rectangle.
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && _bitmap is not null && EditAllowed)
        {
            BeforeEdit?.Invoke(false);
            _mode = DragMode.DrawNew;
            _drawStartImg = _drawCurrentImg = ClampToImage(ToImage(pos));
            InvalidateVisual();
            return;
        }

        // Corner handle of the selected frame: start a visual resize.
        int corner = HitTestHandle(pos);
        if (corner >= 0 && EditAllowed)
        {
            BeforeEdit?.Invoke(false);
            _mode = DragMode.ResizeCorner;
            _resizeCorner = corner;
            _hoverCorner = corner;
            var f = _frames[SelectedIndex];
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

        // Otherwise: select a single frame if one is under the cursor (clearing any multi-selection),
        // then pan.
        int hit = HitTestFrame(pos);
        _selection.Clear();
        if (hit >= 0)
        {
            _selection.Add(hit);
        }
        FrameClicked?.Invoke(hit);
        InvalidateVisual();
        _mode = DragMode.Pan;
        _lastDrag = pos;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        var pos = e.GetPosition(this);
        _pointer = pos;
        _pointerInside = true;
        UpdateModifiers(e.KeyModifiers);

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
            if (_showCrosshair)
            {
                InvalidateVisual();
            }
            return;
        }
        if (_mode is DragMode.ResizeCorner or DragMode.DrawNew && !EditAllowed)
        {
            // Editing stopped mid-drag (an extract started): end the drag here. A resized frame stays
            // as the last allowed step left it; a rectangle being drawn is dropped.
            EndDrag(e.Pointer);
            return;
        }
        if (_mode == DragMode.Pan && _lastDrag is { } last)
        {
            _offset += pos - last;
            _lastDrag = pos;
            InvalidateVisual();
        }
        else if (_mode == DragMode.ResizeCorner && SelectedIndex is var sel && sel >= 0 && sel < _frames.Count)
        {
            var cur = ClampToImage(ToImage(pos));
            ApplyRect(sel, _fixedCornerImg.X, _fixedCornerImg.Y, cur.X, cur.Y);
            FrameChanged?.Invoke(sel);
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
        // Right-click (no drag semantics) raises a context request for the frame under the cursor.
        if (e.InitialPressMouseButton == MouseButton.Right)
        {
            FrameContextRequested?.Invoke(HitTestFrame(e.GetPosition(this)));
            return;
        }

        if (_mode == DragMode.DrawNew && _bitmap is not null && EditAllowed)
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
                _selection.Clear();
                _selection.Add(_frames.Count - 1);
                FrameChanged?.Invoke(SelectedIndex);
            }
        }
        EndDrag(e.Pointer);
    }

    private void EndDrag(IPointer pointer)
    {
        _mode = DragMode.None;
        _lastDrag = null;
        _resizeCorner = -1;
        pointer.Capture(null);
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        _pointerInside = false;
        if (_showCrosshair)
        {
            InvalidateVisual();
        }
    }

    // Pointer events pass their modifier state through the same change-detecting path the host uses.
    private void UpdateModifiers(KeyModifiers mods) =>
        SetActiveModifiers(mods.HasFlag(KeyModifiers.Control), mods.HasFlag(KeyModifiers.Shift));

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
        int sel = SelectedIndex;
        if (sel < 0 || sel >= _frames.Count)
        {
            return -1;
        }
        var f = _frames[sel];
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

        // One path for every image: the zoom-appropriate LOD (or the full-res original on a 1-level
        // chain), culled to the visible crop already computed above for the checkerboard.
        DrawImageCulled(context, imgRect, visible);

        for (int i = 0; i < _frames.Count; i++)
        {
            var f = _frames[i];
            var rect = new Rect(_offset.X + f.X * _scale, _offset.Y + f.Y * _scale, f.W * _scale, f.H * _scale);
            bool sel = _selection.Contains(i);
            context.DrawRectangle(null, sel ? SelectedPens[_backdrop] : FramePens[_backdrop], rect);

            double px = _offset.X + (f.X - f.PivotX) * _scale;
            double py = _offset.Y + (f.Y - f.PivotY) * _scale;
            context.DrawLine(PivotPen, new Point(px - 4, py), new Point(px + 4, py));
            context.DrawLine(PivotPen, new Point(px, py - 4), new Point(px, py + 4));

            // Index annotation on non-selected frames; it disappears once the frame is selected.
            if (!sel)
            {
                DrawAnnotation(context, i, rect);
            }
        }

        // Corner handles on the primary selected frame only; the hovered/dragged one is highlighted.
        int primary = SelectedIndex;
        if (primary >= 0 && primary < _frames.Count)
        {
            var f = _frames[primary];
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

        if (_showCrosshair && _pointerInside)
        {
            context.DrawLine(CrosshairPen, new Point(0, _pointer.Y), new Point(Bounds.Width, _pointer.Y));
            context.DrawLine(CrosshairPen, new Point(_pointer.X, 0), new Point(_pointer.X, Bounds.Height));
        }

        DrawLegend(context);
    }

    // Avalonia's immediate-mode DrawText leaves a transform on the DrawingContext (not undone by a
    // PushTransform scope), which then displaces every subsequent draw - frame boxes, later labels.
    // Rendering the glyphs as a filled geometry instead of via DrawText sidesteps that entirely and
    // keeps the overlays pixel-accurate.
    private static void DrawTextSafe(DrawingContext context, FormattedText text, Point origin, IBrush brush)
    {
        var geometry = text.BuildGeometry(origin);
        if (geometry is not null)
        {
            context.DrawGeometry(brush, null, geometry);
        }
    }

    // Cached frame-index labels. The glyphs for index i never change (font + size are fixed), and
    // DrawTextSafe takes the fill brush separately, so one instance serves every backdrop. Building
    // them once (grown on demand) avoids re-shaping a FormattedText for every unselected frame on
    // every render - which, with the crosshair on, is every pointer move.
    private readonly List<FormattedText> _indexLabels = new();
    private FormattedText IndexLabel(int index)
    {
        while (_indexLabels.Count <= index)
        {
            _indexLabels.Add(new FormattedText(_indexLabels.Count.ToString(), CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, OverlayFace, 10.5, Brushes.Black));
        }
        return _indexLabels[index];
    }

    // A small index chip at a frame's top-left, kept at a constant on-screen size (independent of
    // zoom) and only shown while the frame is unselected.
    private void DrawAnnotation(DrawingContext context, int index, Rect frameRect)
    {
        if (frameRect.Width < 10 || frameRect.Height < 10)
        {
            return; // too small to label without covering the frame
        }
        var text = IndexLabel(index);
        double padX = 3, padY = 1;
        var chip = new Rect(frameRect.X + 1, frameRect.Y + 1, text.Width + padX * 2, text.Height + padY * 2);
        context.DrawRectangle(AnnotationChip[_backdrop], null, chip, 2, 2);
        DrawTextSafe(context, text, new Point(chip.X + padX, chip.Y + padY), AnnotationText[_backdrop]);
    }

    private void DrawHandle(DrawingContext context, Point center, bool hot)
    {
        double size = hot ? HandleSize + 3 : HandleSize;
        var rect = new Rect(center.X - size / 2, center.Y - size / 2, size, size);
        context.DrawRectangle(hot ? HandleHot : HandleFills[_backdrop], HandlePens[_backdrop], rect);
    }

    // Legend rows: fixed key + action strings and which modifier (if any) lights the row up
    // (0 = Ctrl, 1 = Shift, -1 = never).
    private static readonly (string Key, string Action, int Mod)[] LegendDefs =
    {
        ("Ctrl+Click", "Select multiple", 0),
        ("Shift+Drag", "New frame", 1),
        ("Middle", "Set pivot", -1),
        ("Right", "Menu", -1),
        ("Scroll / Drag", "Zoom / Pan", -1),
    };
    private const double LegendPadX = 10, LegendPadY = 8, LegendRowH = 17, LegendGap = 12;

    // The strings and their measured panel size never change, and DrawTextSafe takes the fill colour
    // separately, so the shaped text is built once instead of every render (the legend draws on every
    // pan / resize / crosshair move). Only the active-row brush + highlight vary per frame.
    private FormattedText[]? _legendKeys, _legendActs;
    private double _legendKeyW, _legendPanelW, _legendPanelH;
    private void EnsureLegendCache()
    {
        if (_legendKeys is not null)
        {
            return;
        }
        _legendKeys = new FormattedText[LegendDefs.Length];
        _legendActs = new FormattedText[LegendDefs.Length];
        double keyW = 0, actW = 0;
        for (int i = 0; i < LegendDefs.Length; i++)
        {
            _legendKeys[i] = new FormattedText(LegendDefs[i].Key, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, OverlayFace, 11, Brushes.Black);
            _legendActs[i] = new FormattedText(LegendDefs[i].Action, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, OverlayFace, 11, Brushes.Black);
            keyW = Math.Max(keyW, _legendKeys[i].Width);
            actW = Math.Max(actW, _legendActs[i].Width);
        }
        _legendKeyW = keyW;
        _legendPanelW = LegendPadX * 2 + keyW + LegendGap + actW;
        _legendPanelH = LegendPadY * 2 + LegendRowH * LegendDefs.Length;
    }

    // A fixed, semi-transparent hotkey legend pinned to the bottom-right of the viewport. The row
    // whose modifier is currently held is highlighted (Ctrl -> Select multiple, Shift -> New frame).
    private void DrawLegend(DrawingContext context)
    {
        EnsureLegendCache();
        if (_legendPanelW > Bounds.Width - 16 || _legendPanelH > Bounds.Height - 16)
        {
            return; // viewport too small to show the legend without getting in the way
        }
        double x = Bounds.Width - _legendPanelW - 12;
        double y = Bounds.Height - _legendPanelH - 12;

        context.DrawRectangle(LegendBg, LegendBorder, new Rect(x, y, _legendPanelW, _legendPanelH), 5, 5);
        for (int i = 0; i < LegendDefs.Length; i++)
        {
            bool active = LegendDefs[i].Mod switch { 0 => _ctrlActive, 1 => _shiftActive, _ => false };
            double ry = y + LegendPadY + i * LegendRowH;
            if (active)
            {
                context.FillRectangle(LegendRowHot, new Rect(x + 3, ry - 1, _legendPanelW - 6, LegendRowH));
            }
            double textY = ry + (LegendRowH - _legendKeys![i].Height) / 2;
            DrawTextSafe(context, _legendKeys[i], new Point(x + LegendPadX, textY), active ? LegendKeyActive : LegendKey);
            DrawTextSafe(context, _legendActs![i], new Point(x + LegendPadX + _legendKeyW + LegendGap, textY), active ? LegendTextActive : LegendText);
        }
    }
}
