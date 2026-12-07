using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Lf2ModKit.App.Controls;
using Lf2ModKit.Core.CharacterEditor;
using Lf2ModKit.Core.FrameEditing;
using Lf2ModKit.Core.FrameInspector;

namespace Lf2ModKit.App.Common;

public enum CanvasToolMode
{
    SelectAndEdit,
    DrawNewBdy,
    DrawNewItr
}

public sealed record StageExternalSprite(
    OverlaySpritePlacement Placement,
    BitmapImage? Bitmap
);

public sealed class FrameStageController
{
    private static readonly Brush BorderGridBrush = CreateFrozenBrush(0x33, 0x33, 0x3D);
    private static readonly Brush WorldOriginAxisBrush = CreateFrozenAlphaBrush(0x55, 0xFF, 0xFF, 0xFF);
    private static readonly Brush CenterLineBrush = CreateFrozenBrush(0x69, 0xF0, 0xAE);
    private static readonly Brush BdyStrokeBrush = CreateFrozenBrush(0x4F, 0xC3, 0xF7);
    private static readonly Brush BdyFillBrush = CreateFrozenAlphaBrush(0x28, 0x4F, 0xC3, 0xF7);
    private static readonly Brush ItrStrokeBrush = CreateFrozenBrush(0xFF, 0x52, 0x52);
    private static readonly Brush ItrFillBrush = CreateFrozenAlphaBrush(0x28, 0xFF, 0x52, 0x52);
    private static readonly Brush BpBrush = CreateFrozenBrush(0xE0, 0x40, 0xFB);
    private static readonly Brush WpBrush = CreateFrozenBrush(0xFF, 0xD7, 0x40);
    private static readonly Brush CpBrush = CreateFrozenBrush(0x00, 0xE5, 0xFF);
    private static readonly Brush OpBrush = CreateFrozenBrush(0xFF, 0x91, 0x00);
    private static readonly Brush SelectedHighlightBrush = CreateFrozenBrush(0xFF, 0xFF, 0x8D);
    private static readonly Brush HandleFillBrush = CreateFrozenBrush(0xFF, 0xFF, 0xFF);

    private enum DragOperation
    {
        None,
        MoveCenter,
        MovePoint,
        MoveBox,
        ResizeLeft,
        ResizeRight,
        ResizeTop,
        ResizeBottom,
        ResizeTopLeft,
        ResizeTopRight,
        ResizeBottomLeft,
        ResizeBottomRight,
        DrawNewBox
    }

    private readonly ZoomPanViewport _viewport;
    private readonly Canvas _stageCanvas = new() { IsHitTestVisible = false, ClipToBounds = false };
    private readonly Canvas _worldOriginCanvas = new() { IsHitTestVisible = false, ClipToBounds = false };
    private readonly Canvas _contentCanvas = new() { IsHitTestVisible = false, ClipToBounds = false };
    private readonly Image _onionImage = new() { Stretch = Stretch.Fill, IsHitTestVisible = false, Opacity = 0.28 };
    private readonly Image _mainImage = new() { Stretch = Stretch.Fill, IsHitTestVisible = false };
    private readonly Canvas _overlayCanvas = new() { IsHitTestVisible = false, ClipToBounds = false };
    private readonly List<Image> _externalImages = new();
    private readonly List<OverlaySpritePlacement> _activePlacements = new();

    private Lf2Frame? _currentFrame;
    private int _hostW = 90;
    private int _hostH = 90;
    private double _drawScale = 1.0;
    private double _contentOffsetX;
    private double _contentOffsetY;
    private EditTargetRef? _selectedTarget;

    private DragOperation _dragOp = DragOperation.None;
    private EditTargetRef? _activeDragTarget;
    private Point _dragStartLogical;
    private double _dragOrigX;
    private double _dragOrigY;
    private double _dragOrigW;
    private double _dragOrigH;
    private bool _dragSnapshotPushed;
    private Lf2Frame? _pendingDraggedFrame;

    private int _drawStartX;
    private int _drawStartY;
    private int _drawCurX;
    private int _drawCurY;

    public FrameStageController(ZoomPanViewport viewport)
    {
        _viewport = viewport;

        RenderOptions.SetBitmapScalingMode(_onionImage, BitmapScalingMode.NearestNeighbor);
        RenderOptions.SetBitmapScalingMode(_mainImage, BitmapScalingMode.NearestNeighbor);

        Panel.SetZIndex(_worldOriginCanvas, -3);
        Panel.SetZIndex(_contentCanvas, 0);

        Panel.SetZIndex(_onionImage, -2);
        Panel.SetZIndex(_mainImage, 1);
        Panel.SetZIndex(_overlayCanvas, 3);

        _contentCanvas.Children.Add(_onionImage);
        _contentCanvas.Children.Add(_mainImage);
        _contentCanvas.Children.Add(_overlayCanvas);

        _stageCanvas.Children.Add(_worldOriginCanvas);
        _stageCanvas.Children.Add(_contentCanvas);
        _viewport.OverlayContent = _stageCanvas;

        _viewport.StageLeftButtonDown += OnStageLeftButtonDown;
        _viewport.StageMouseMove += OnStageMouseMove;
        _viewport.StageLeftButtonUp += OnStageLeftButtonUp;
        _viewport.StageMouseCaptureLost += OnStageMouseCaptureLost;
        _viewport.MouseLeave += (_, _) => StageCursorMoved?.Invoke(0, 0, false);
    }

    public bool ShowCenter { get; set; } = true;
    public bool ShowBdy { get; set; } = true;
    public bool ShowItr { get; set; } = true;
    public bool ShowPoints { get; set; } = true;
    public bool ShowLabels { get; set; } = true;
    public bool ShowOnionSkin { get; set; }
    public bool AnchorToCenter { get; set; } = true;
    public CanvasToolMode ToolMode { get; set; } = CanvasToolMode.SelectAndEdit;
    public bool IsDragging => _dragOp != DragOperation.None;

    public event Action<int, int, bool>? StageCursorMoved;
    public event Action<EditTargetRef>? TargetSelected;
    public event Action? UndoSnapshotRequested;
    public event Action<Lf2Frame, EditTargetRef, bool>? DragPreviewChanged;
    public event Action<Lf2Frame, EditTargetRef>? DragCommitted;
    public event Action<int, int, int, int, CanvasToolMode>? NewBoxDrawn;

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush CreateFrozenAlphaBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    public void Clear()
    {
        _currentFrame = null;
        _selectedTarget = null;
        _contentOffsetX = 0;
        _contentOffsetY = 0;
        _mainImage.Source = null;
        _onionImage.Source = null;
        _onionImage.Visibility = Visibility.Collapsed;
        ClearExternalOverlays();
        _overlayCanvas.Children.Clear();
        _worldOriginCanvas.Children.Clear();
        _viewport.SetStageSize(0, 0);
        StageCursorMoved?.Invoke(0, 0, false);
    }

    public void SetStage(
        Lf2Frame frame,
        int hostW,
        int hostH,
        double drawScale,
        BitmapImage? mainBitmap,
        EditTargetRef? selectedTarget,
        BitmapImage? onionBitmap = null,
        Lf2Frame? onionFrame = null,
        double onionScale = 1.0,
        int onionPixelW = 0,
        int onionPixelH = 0,
        IReadOnlyList<StageExternalSprite>? externalSprites = null)
    {
        _currentFrame = frame;
        _hostW = Math.Max(1, hostW);
        _hostH = Math.Max(1, hostH);
        _drawScale = Math.Max(0.1, drawScale);
        _selectedTarget = selectedTarget;

        _stageCanvas.Width = _hostW;
        _stageCanvas.Height = _hostH;
        _contentCanvas.Width = _hostW;
        _contentCanvas.Height = _hostH;

        _mainImage.Source = mainBitmap;
        _mainImage.Width = _hostW;
        _mainImage.Height = _hostH;
        Canvas.SetLeft(_mainImage, 0);
        Canvas.SetTop(_mainImage, 0);

        _overlayCanvas.Width = _hostW;
        _overlayCanvas.Height = _hostH;
        Canvas.SetLeft(_overlayCanvas, 0);
        Canvas.SetTop(_overlayCanvas, 0);

        UpdateAnchorOffset();
        UpdateOnionSkin(onionBitmap, onionFrame, onionScale, onionPixelW, onionPixelH);
        SetExternalOverlays(externalSprites);

        _viewport.SetStageSize(_hostW, _hostH);
        RedrawVectorOverlay();
    }

    public void UpdateFrameAndSelection(Lf2Frame frame, EditTargetRef? selectedTarget)
    {
        _currentFrame = frame;
        _selectedTarget = selectedTarget;
        if (_dragOp != DragOperation.MoveCenter)
        {
            UpdateAnchorOffset();
        }
        RedrawVectorOverlay();
    }

    public void RefreshAnchorMode()
    {
        UpdateAnchorOffset();
        RedrawVectorOverlay();
    }

    private void UpdateAnchorOffset()
    {
        if (AnchorToCenter && _currentFrame != null)
        {
            _contentOffsetX = (_hostW / 2.0) - (_currentFrame.CenterX * _drawScale);
            _contentOffsetY = (_hostH / 2.0) - (_currentFrame.CenterY * _drawScale);
        }
        else
        {
            _contentOffsetX = 0;
            _contentOffsetY = 0;
        }

        Canvas.SetLeft(_contentCanvas, _contentOffsetX);
        Canvas.SetTop(_contentCanvas, _contentOffsetY);
        DrawWorldOriginCrosshair();
    }

    private void DrawWorldOriginCrosshair()
    {
        _worldOriginCanvas.Children.Clear();
        if (!AnchorToCenter || _currentFrame == null) return;

        double ox = _hostW / 2.0;
        double oy = _hostH / 2.0;
        double stroke = Math.Max(1.0, _drawScale * 0.5);

        var hGround = new Line
        {
            X1 = -_hostW,
            Y1 = oy,
            X2 = _hostW * 2.0,
            Y2 = oy,
            Stroke = WorldOriginAxisBrush,
            StrokeThickness = stroke,
            StrokeDashArray = new DoubleCollection { 6, 4 }
        };

        var vAxis = new Line
        {
            X1 = ox,
            Y1 = -_hostH,
            X2 = ox,
            Y2 = _hostH * 2.0,
            Stroke = WorldOriginAxisBrush,
            StrokeThickness = stroke,
            StrokeDashArray = new DoubleCollection { 6, 4 }
        };

        _worldOriginCanvas.Children.Add(hGround);
        _worldOriginCanvas.Children.Add(vAxis);
    }

    public void UpdateOnionSkin(
        BitmapImage? onionBitmap,
        Lf2Frame? onionFrame,
        double onionScale,
        int onionPixelW,
        int onionPixelH)
    {
        if (!ShowOnionSkin || onionBitmap == null || onionFrame == null || _currentFrame == null ||
            onionPixelW <= 0 || onionPixelH <= 0)
        {
            _onionImage.Source = null;
            _onionImage.Visibility = Visibility.Collapsed;
            return;
        }

        double safeOnionScale = Math.Max(0.1, onionScale);
        double logicalW = onionPixelW / safeOnionScale;
        double logicalH = onionPixelH / safeOnionScale;

        double stageW = logicalW * _drawScale;
        double stageH = logicalH * _drawScale;
        double left = (_currentFrame.CenterX - onionFrame.CenterX) * _drawScale;
        double top = (_currentFrame.CenterY - onionFrame.CenterY) * _drawScale;

        _onionImage.Source = onionBitmap;
        _onionImage.Width = stageW;
        _onionImage.Height = stageH;
        Canvas.SetLeft(_onionImage, left);
        Canvas.SetTop(_onionImage, top);
        _onionImage.Visibility = Visibility.Visible;
    }

    public void SetExternalOverlays(IReadOnlyList<StageExternalSprite>? sprites)
    {
        ClearExternalOverlays();
        if (sprites == null || sprites.Count == 0) return;

        foreach (StageExternalSprite item in sprites)
        {
            if (item.Bitmap == null) continue;
            OverlaySpritePlacement p = item.Placement;

            var img = new Image
            {
                Source = item.Bitmap,
                Width = p.StageWidth,
                Height = p.StageHeight,
                Stretch = Stretch.Fill,
                IsHitTestVisible = false
            };

            if (p.FlipHorizontal)
            {
                img.RenderTransformOrigin = new Point(0.5, 0.5);
                img.RenderTransform = new ScaleTransform(-1, 1);
            }

            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.NearestNeighbor);
            Canvas.SetLeft(img, p.StageLeft);
            Canvas.SetTop(img, p.StageTop);
            Panel.SetZIndex(img, p.ZOrder >= 0 ? 2 : 0);

            _contentCanvas.Children.Add(img);
            _externalImages.Add(img);
            _activePlacements.Add(p);
        }
    }

    public void ClearExternalOverlays()
    {
        foreach (Image img in _externalImages)
        {
            _contentCanvas.Children.Remove(img);
        }
        _externalImages.Clear();
        _activePlacements.Clear();
    }

    public void FitView(bool includeOverlayBounds)
    {
        if (!includeOverlayBounds && !AnchorToCenter)
        {
            _viewport.FitToView(padding: 28.0);
            return;
        }

        double minX = _contentOffsetX;
        double minY = _contentOffsetY;
        double maxX = _contentOffsetX + _hostW;
        double maxY = _contentOffsetY + _hostH;

        if (includeOverlayBounds && _currentFrame != null)
        {
            if (ShowBdy)
            {
                foreach (Lf2Box b in _currentFrame.Bodies)
                {
                    double bx = b.ExactX ?? b.X;
                    double by = b.ExactY ?? b.Y;
                    double bw = b.ExactW ?? b.W;
                    double bh = b.ExactH ?? b.H;
                    minX = Math.Min(minX, _contentOffsetX + bx * _drawScale);
                    minY = Math.Min(minY, _contentOffsetY + by * _drawScale);
                    maxX = Math.Max(maxX, _contentOffsetX + (bx + bw) * _drawScale);
                    maxY = Math.Max(maxY, _contentOffsetY + (by + bh) * _drawScale);
                }
            }

            if (ShowItr)
            {
                foreach (Lf2Box itr in _currentFrame.Itrs)
                {
                    double ix = itr.ExactX ?? itr.X;
                    double iy = itr.ExactY ?? itr.Y;
                    double iw = itr.ExactW ?? itr.W;
                    double ih = itr.ExactH ?? itr.H;
                    minX = Math.Min(minX, _contentOffsetX + ix * _drawScale);
                    minY = Math.Min(minY, _contentOffsetY + iy * _drawScale);
                    maxX = Math.Max(maxX, _contentOffsetX + (ix + iw) * _drawScale);
                    maxY = Math.Max(maxY, _contentOffsetY + (iy + ih) * _drawScale);
                }
            }

            if (ShowCenter)
            {
                double cx = _contentOffsetX + _currentFrame.CenterX * _drawScale;
                double cy = _contentOffsetY + _currentFrame.CenterY * _drawScale;
                minX = Math.Min(minX, cx);
                minY = Math.Min(minY, cy);
                maxX = Math.Max(maxX, cx);
                maxY = Math.Max(maxY, cy);
            }

            if (ShowPoints)
            {
                double pad = 12 * _drawScale;
                foreach (Lf2Point p in _currentFrame.Points)
                {
                    minX = Math.Min(minX, _contentOffsetX + p.X * _drawScale - pad);
                    minY = Math.Min(minY, _contentOffsetY + p.Y * _drawScale - pad);
                    maxX = Math.Max(maxX, _contentOffsetX + p.X * _drawScale + pad);
                    maxY = Math.Max(maxY, _contentOffsetY + p.Y * _drawScale + pad);
                }
            }

            foreach (OverlaySpritePlacement p in _activePlacements)
            {
                minX = Math.Min(minX, _contentOffsetX + p.StageLeft);
                minY = Math.Min(minY, _contentOffsetY + p.StageTop);
                maxX = Math.Max(maxX, _contentOffsetX + p.StageLeft + p.StageWidth);
                maxY = Math.Max(maxY, _contentOffsetY + p.StageTop + p.StageHeight);
            }
        }

        double boxW = Math.Max(10.0, maxX - minX);
        double boxH = Math.Max(10.0, maxY - minY);
        _viewport.FitBounds(new Rect(minX, minY, boxW, boxH), padding: 28.0, maxAutoScale: 6.0);
    }

    public void RedrawVectorOverlay()
    {
        _overlayCanvas.Children.Clear();
        if (_currentFrame == null) return;

        DrawVectorOverlay(_overlayCanvas, _currentFrame, _hostW, _hostH, _drawScale, _selectedTarget);

        if (_dragOp == DragOperation.DrawNewBox)
        {
            int x = Math.Min(_drawStartX, _drawCurX);
            int y = Math.Min(_drawStartY, _drawCurY);
            int w = Math.Max(1, Math.Abs(_drawCurX - _drawStartX));
            int h = Math.Max(1, Math.Abs(_drawCurY - _drawStartY));

            Brush previewStroke = ToolMode == CanvasToolMode.DrawNewItr ? ItrStrokeBrush : BdyStrokeBrush;
            var rubber = new Rectangle
            {
                Width = w * _drawScale,
                Height = h * _drawScale,
                Stroke = previewStroke,
                StrokeThickness = Math.Max(1.5, _drawScale * 0.8),
                StrokeDashArray = new DoubleCollection { 4, 2 }
            };
            Canvas.SetLeft(rubber, x * _drawScale);
            Canvas.SetTop(rubber, y * _drawScale);
            _overlayCanvas.Children.Add(rubber);

            AddLabel(
                _overlayCanvas,
                $"{x},{y} {w}x{h}",
                x * _drawScale + 2,
                y * _drawScale - Math.Max(10, _drawScale * 5),
                previewStroke,
                Math.Max(9.0, _drawScale * 4.5));
        }
    }

    // === 滑鼠互動（轉為圖格本地座標） ===

    private Point ToLocalStagePos(Point stagePos) =>
        new(stagePos.X - _contentOffsetX, stagePos.Y - _contentOffsetY);

    private void OnStageLeftButtonDown(object? sender, ViewportMouseEventArgs e)
    {
        if (_currentFrame != null && TryBeginCanvasDrag(ToLocalStagePos(e.StagePosition)))
        {
            e.Handled = true;
        }
    }

    private void OnStageMouseMove(object? sender, ViewportMouseEventArgs e)
    {
        Point localPos = ToLocalStagePos(e.StagePosition);
        if (_currentFrame != null)
        {
            int lx = (int)Math.Round(localPos.X / _drawScale);
            int ly = (int)Math.Round(localPos.Y / _drawScale);
            StageCursorMoved?.Invoke(lx, ly, true);
        }

        if (_dragOp != DragOperation.None)
        {
            ContinueCanvasDrag(localPos);
            return;
        }

        if (_currentFrame != null)
        {
            UpdateHoverCursor(localPos);
        }
    }

    private void OnStageLeftButtonUp(object? sender, ViewportMouseEventArgs e)
    {
        if (_dragOp != DragOperation.None)
        {
            EndCanvasDrag();
            e.Handled = true;
        }
    }

    private void OnStageMouseCaptureLost(object? sender, EventArgs e)
    {
        if (_dragOp != DragOperation.None)
        {
            EndCanvasDrag();
        }
    }

    private void UpdateHoverCursor(Point localPos)
    {
        if (ToolMode != CanvasToolMode.SelectAndEdit)
        {
            _viewport.SetViewportCursor(Cursors.Cross);
            return;
        }

        var (op, _, _, _, _, _) = HitTestEditTarget(localPos);
        _viewport.SetViewportCursor(GetCursorForOperation(op));
    }

    private static Cursor? GetCursorForOperation(DragOperation op) => op switch
    {
        DragOperation.ResizeLeft or DragOperation.ResizeRight => Cursors.SizeWE,
        DragOperation.ResizeTop or DragOperation.ResizeBottom => Cursors.SizeNS,
        DragOperation.ResizeTopLeft or DragOperation.ResizeBottomRight => Cursors.SizeNWSE,
        DragOperation.ResizeTopRight or DragOperation.ResizeBottomLeft => Cursors.SizeNESW,
        DragOperation.MoveCenter or DragOperation.MovePoint or DragOperation.MoveBox => Cursors.SizeAll,
        DragOperation.DrawNewBox => Cursors.Cross,
        _ => null
    };

    private (DragOperation Op, EditTargetRef? Target, double X, double Y, double W, double H) HitTestEditTarget(Point localPos)
    {
        if (_currentFrame == null)
            return (DragOperation.None, null, 0, 0, 0, 0);

        Lf2Frame frame = _currentFrame;
        double totalZoom = Math.Max(0.1, _drawScale * _viewport.Zoom);
        double tol = 8.0 / totalZoom;

        double lx = localPos.X / _drawScale;
        double ly = localPos.Y / _drawScale;

        if (_selectedTarget != null &&
            (_selectedTarget.Kind == EditTargetKind.Body || _selectedTarget.Kind == EditTargetKind.Itr))
        {
            Lf2Box? selBox = _selectedTarget.Kind == EditTargetKind.Body
                ? (_selectedTarget.Index < frame.Bodies.Count ? frame.Bodies[_selectedTarget.Index] : null)
                : (_selectedTarget.Index < frame.Itrs.Count ? frame.Itrs[_selectedTarget.Index] : null);

            if (selBox != null)
            {
                double sx = selBox.ExactX ?? selBox.X;
                double sy = selBox.ExactY ?? selBox.Y;
                double sw = selBox.ExactW ?? selBox.W;
                double sh = selBox.ExactH ?? selBox.H;
                DragOperation edgeOp = HitTestBoxEdges(sx, sy, sw, sh, lx, ly, tol);
                if (edgeOp != DragOperation.None)
                {
                    return (edgeOp, _selectedTarget, sx, sy, sw, sh);
                }
            }
        }

        if (ShowCenter &&
            Math.Abs(lx - frame.CenterX) <= tol &&
            Math.Abs(ly - frame.CenterY) <= tol)
        {
            return (DragOperation.MoveCenter, new EditTargetRef(EditTargetKind.Center, 0), frame.CenterX, frame.CenterY, 0, 0);
        }

        if (ShowPoints)
        {
            for (int p = 0; p < frame.Points.Count; p++)
            {
                Lf2Point pt = frame.Points[p];
                if (Math.Abs(lx - pt.X) <= tol && Math.Abs(ly - pt.Y) <= tol)
                {
                    return (DragOperation.MovePoint, new EditTargetRef(EditTargetKind.Point, p), pt.X, pt.Y, 0, 0);
                }
            }
        }

        if (ShowItr)
        {
            for (int i = frame.Itrs.Count - 1; i >= 0; i--)
            {
                Lf2Box itr = frame.Itrs[i];
                double ix = itr.ExactX ?? itr.X;
                double iy = itr.ExactY ?? itr.Y;
                double iw = itr.ExactW ?? itr.W;
                double ih = itr.ExactH ?? itr.H;
                if (lx >= ix && lx <= ix + iw && ly >= iy && ly <= iy + ih)
                {
                    return (DragOperation.MoveBox, new EditTargetRef(EditTargetKind.Itr, i), ix, iy, iw, ih);
                }
            }
        }

        if (ShowBdy)
        {
            for (int i = frame.Bodies.Count - 1; i >= 0; i--)
            {
                Lf2Box bdy = frame.Bodies[i];
                double bx = bdy.ExactX ?? bdy.X;
                double by = bdy.ExactY ?? bdy.Y;
                double bw = bdy.ExactW ?? bdy.W;
                double bh = bdy.ExactH ?? bdy.H;
                if (lx >= bx && lx <= bx + bw && ly >= by && ly <= by + bh)
                {
                    return (DragOperation.MoveBox, new EditTargetRef(EditTargetKind.Body, i), bx, by, bw, bh);
                }
            }
        }

        return (DragOperation.None, null, 0, 0, 0, 0);
    }

    private static DragOperation HitTestBoxEdges(double bx, double by, double bw, double bh, double lx, double ly, double tol)
    {
        if (lx < bx - tol || lx > bx + bw + tol || ly < by - tol || ly > by + bh + tol)
            return DragOperation.None;

        double edgeTol = Math.Min(tol, Math.Max(2.0, Math.Min(bw, bh) * 0.35));
        bool nearL = Math.Abs(lx - bx) <= edgeTol;
        bool nearR = Math.Abs(lx - (bx + bw)) <= edgeTol;
        bool nearT = Math.Abs(ly - by) <= edgeTol;
        bool nearB = Math.Abs(ly - (by + bh)) <= edgeTol;

        if (nearL && nearT) return DragOperation.ResizeTopLeft;
        if (nearR && nearT) return DragOperation.ResizeTopRight;
        if (nearL && nearB) return DragOperation.ResizeBottomLeft;
        if (nearR && nearB) return DragOperation.ResizeBottomRight;
        if (nearL) return DragOperation.ResizeLeft;
        if (nearR) return DragOperation.ResizeRight;
        if (nearT) return DragOperation.ResizeTop;
        if (nearB) return DragOperation.ResizeBottom;

        return DragOperation.None;
    }

    private bool TryBeginCanvasDrag(Point localPos)
    {
        if (_currentFrame == null) return false;

        double lx = localPos.X / _drawScale;
        double ly = localPos.Y / _drawScale;

        if (ToolMode == CanvasToolMode.DrawNewBdy || ToolMode == CanvasToolMode.DrawNewItr)
        {
            _dragOp = DragOperation.DrawNewBox;
            _drawStartX = (int)Math.Round(lx);
            _drawStartY = (int)Math.Round(ly);
            _drawCurX = _drawStartX;
            _drawCurY = _drawStartY;
            _viewport.SetViewportCursor(Cursors.Cross);
            _viewport.CaptureViewportMouse();
            RedrawVectorOverlay();
            return true;
        }

        var (hitOp, hitTarget, ox, oy, ow, oh) = HitTestEditTarget(localPos);
        if (hitOp == DragOperation.None || hitTarget == null)
            return false;

        _dragOp = hitOp;
        _activeDragTarget = hitTarget;
        _dragStartLogical = new Point(lx, ly);
        _dragOrigX = ox;
        _dragOrigY = oy;
        _dragOrigW = ow;
        _dragOrigH = oh;
        _dragSnapshotPushed = false;
        _pendingDraggedFrame = null;

        _selectedTarget = hitTarget;
        TargetSelected?.Invoke(hitTarget);
        RedrawVectorOverlay();

        _viewport.SetViewportCursor(GetCursorForOperation(hitOp));
        _viewport.CaptureViewportMouse();
        return true;
    }

    private void ContinueCanvasDrag(Point localPos)
    {
        if (_dragOp == DragOperation.None || _currentFrame == null)
            return;

        if (_dragOp == DragOperation.DrawNewBox)
        {
            int cx = (int)Math.Round(localPos.X / _drawScale);
            int cy = (int)Math.Round(localPos.Y / _drawScale);
            if (cx == _drawCurX && cy == _drawCurY) return;
            _drawCurX = cx;
            _drawCurY = cy;
            RedrawVectorOverlay();
            return;
        }

        if (_activeDragTarget == null) return;

        int dx = (int)Math.Round((localPos.X / _drawScale) - _dragStartLogical.X);
        int dy = (int)Math.Round((localPos.Y / _drawScale) - _dragStartLogical.Y);

        if (!_dragSnapshotPushed && (dx != 0 || dy != 0))
        {
            UndoSnapshotRequested?.Invoke();
            _dragSnapshotPushed = true;
        }
        if (!_dragSnapshotPushed) return;

        Lf2Frame frame = _currentFrame;
        Lf2Frame? updated = null;
        bool isWpoint = false;

        switch (_dragOp)
        {
            case DragOperation.MoveCenter:
                updated = frame with
                {
                    CenterX = (int)Math.Round(_dragOrigX + dx, MidpointRounding.AwayFromZero),
                    CenterY = (int)Math.Round(_dragOrigY + dy, MidpointRounding.AwayFromZero)
                };
                break;

            case DragOperation.MovePoint when _activeDragTarget.Index < frame.Points.Count:
                var pts = frame.Points.ToList();
                Lf2Point movedPt = pts[_activeDragTarget.Index] with
                {
                    X = _dragOrigX + dx,
                    Y = _dragOrigY + dy
                };
                pts[_activeDragTarget.Index] = movedPt;
                isWpoint = string.Equals(movedPt.Tag, "w", StringComparison.OrdinalIgnoreCase);
                updated = frame with { Points = pts };
                break;

            case DragOperation.MoveBox when _activeDragTarget.Kind == EditTargetKind.Body && _activeDragTarget.Index < frame.Bodies.Count:
            {
                var bdysMove = frame.Bodies.ToList();
                double nx = _dragOrigX + dx;
                double ny = _dragOrigY + dy;
                bdysMove[_activeDragTarget.Index] = bdysMove[_activeDragTarget.Index] with
                {
                    X = (int)Math.Round(nx, MidpointRounding.AwayFromZero),
                    Y = (int)Math.Round(ny, MidpointRounding.AwayFromZero),
                    ExactX = nx,
                    ExactY = ny
                };
                updated = frame with { Bodies = bdysMove };
                break;
            }

            case DragOperation.MoveBox when _activeDragTarget.Kind == EditTargetKind.Itr && _activeDragTarget.Index < frame.Itrs.Count:
            {
                var itrsMove = frame.Itrs.ToList();
                double nx = _dragOrigX + dx;
                double ny = _dragOrigY + dy;
                itrsMove[_activeDragTarget.Index] = itrsMove[_activeDragTarget.Index] with
                {
                    X = (int)Math.Round(nx, MidpointRounding.AwayFromZero),
                    Y = (int)Math.Round(ny, MidpointRounding.AwayFromZero),
                    ExactX = nx,
                    ExactY = ny
                };
                updated = frame with { Itrs = itrsMove };
                break;
            }

            case DragOperation.ResizeLeft:
            case DragOperation.ResizeRight:
            case DragOperation.ResizeTop:
            case DragOperation.ResizeBottom:
            case DragOperation.ResizeTopLeft:
            case DragOperation.ResizeTopRight:
            case DragOperation.ResizeBottomLeft:
            case DragOperation.ResizeBottomRight:
            {
                (double nx, double ny, double nw, double nh) = ComputeResizedRect(_dragOp, _dragOrigX, _dragOrigY, _dragOrigW, _dragOrigH, dx, dy);
                int rX = (int)Math.Round(nx, MidpointRounding.AwayFromZero);
                int rY = (int)Math.Round(ny, MidpointRounding.AwayFromZero);
                int rW = Math.Max(1, (int)Math.Round(nw, MidpointRounding.AwayFromZero));
                int rH = Math.Max(1, (int)Math.Round(nh, MidpointRounding.AwayFromZero));

                if (_activeDragTarget.Kind == EditTargetKind.Body && _activeDragTarget.Index < frame.Bodies.Count)
                {
                    var bdys = frame.Bodies.ToList();
                    bdys[_activeDragTarget.Index] = bdys[_activeDragTarget.Index] with
                    {
                        X = rX, Y = rY, W = rW, H = rH,
                        ExactX = nx, ExactY = ny, ExactW = nw, ExactH = nh
                    };
                    updated = frame with { Bodies = bdys };
                }
                else if (_activeDragTarget.Kind == EditTargetKind.Itr && _activeDragTarget.Index < frame.Itrs.Count)
                {
                    var itrs = frame.Itrs.ToList();
                    itrs[_activeDragTarget.Index] = itrs[_activeDragTarget.Index] with
                    {
                        X = rX, Y = rY, W = rW, H = rH,
                        ExactX = nx, ExactY = ny, ExactW = nw, ExactH = nh
                    };
                    updated = frame with { Itrs = itrs };
                }
                break;
            }
        }

        if (updated != null)
        {
            _currentFrame = updated;
            _pendingDraggedFrame = updated;
            RedrawVectorOverlay();
            DragPreviewChanged?.Invoke(updated, _activeDragTarget, isWpoint);
        }
    }

    private static (double X, double Y, double W, double H) ComputeResizedRect(
        DragOperation op,
        double origX,
        double origY,
        double origW,
        double origH,
        int dx,
        int dy)
    {
        double x = origX;
        double y = origY;
        double w = origW;
        double h = origH;

        if (op is DragOperation.ResizeLeft or DragOperation.ResizeTopLeft or DragOperation.ResizeBottomLeft)
        {
            x = Math.Min(origX + origW - 1, origX + dx);
            w = (origX + origW) - x;
        }
        else if (op is DragOperation.ResizeRight or DragOperation.ResizeTopRight or DragOperation.ResizeBottomRight)
        {
            w = Math.Max(1, origW + dx);
        }

        if (op is DragOperation.ResizeTop or DragOperation.ResizeTopLeft or DragOperation.ResizeTopRight)
        {
            y = Math.Min(origY + origH - 1, origY + dy);
            h = (origY + origH) - y;
        }
        else if (op is DragOperation.ResizeBottom or DragOperation.ResizeBottomLeft or DragOperation.ResizeBottomRight)
        {
            h = Math.Max(1, origH + dy);
        }

        return (x, y, w, h);
    }

    private void EndCanvasDrag()
    {
        if (_dragOp == DragOperation.DrawNewBox)
        {
            _dragOp = DragOperation.None;
            _viewport.SetViewportCursor(null);
            _viewport.ReleaseViewportMouseCapture();

            int x = Math.Min(_drawStartX, _drawCurX);
            int y = Math.Min(_drawStartY, _drawCurY);
            int w = Math.Abs(_drawCurX - _drawStartX);
            int h = Math.Abs(_drawCurY - _drawStartY);
            CanvasToolMode usedMode = ToolMode;

            if (w >= 1 && h >= 1)
            {
                NewBoxDrawn?.Invoke(x, y, w, h, usedMode);
            }
            else
            {
                RedrawVectorOverlay();
            }
            return;
        }

        DragOperation prevOp = _dragOp;
        EditTargetRef? target = _activeDragTarget;
        Lf2Frame? pending = _pendingDraggedFrame;

        _dragOp = DragOperation.None;
        _activeDragTarget = null;
        _dragSnapshotPushed = false;
        _pendingDraggedFrame = null;
        _viewport.SetViewportCursor(null);
        _viewport.ReleaseViewportMouseCapture();

        if (prevOp == DragOperation.MoveCenter)
        {
            UpdateAnchorOffset();
        }

        if (prevOp != DragOperation.None && pending != null && target != null)
        {
            DragCommitted?.Invoke(pending, target);
        }
    }

    // === 向量圖層繪製 ===

    private void DrawVectorOverlay(
        Canvas canvas,
        Lf2Frame frame,
        int hostW,
        int hostH,
        double scale,
        EditTargetRef? selectedEdit)
    {
        double stroke = Math.Max(1.2, scale * 0.65);
        double fontSize = Math.Max(8.0, scale * 4.5);

        var frameOutline = new Rectangle
        {
            Width = hostW,
            Height = hostH,
            Stroke = BorderGridBrush,
            StrokeThickness = stroke
        };
        canvas.Children.Add(frameOutline);

        if (ShowBdy)
        {
            for (int i = 0; i < frame.Bodies.Count; i++)
            {
                Lf2Box b = frame.Bodies[i];
                double bx = b.ExactX ?? b.X;
                double by = b.ExactY ?? b.Y;
                double bw = b.ExactW ?? b.W;
                double bh = b.ExactH ?? b.H;
                bool isSel = selectedEdit?.Kind == EditTargetKind.Body && selectedEdit.Index == i;

                var rect = new Rectangle
                {
                    Width = Math.Max(1, bw * scale),
                    Height = Math.Max(1, bh * scale),
                    Stroke = isSel ? SelectedHighlightBrush : BdyStrokeBrush,
                    Fill = BdyFillBrush,
                    StrokeThickness = isSel ? stroke * 1.6 : stroke
                };
                Canvas.SetLeft(rect, bx * scale);
                Canvas.SetTop(rect, by * scale);
                canvas.Children.Add(rect);

                if (isSel)
                {
                    DrawEightHandles(canvas, bx * scale, by * scale, bw * scale, bh * scale, scale);
                }

                if (ShowLabels)
                {
                    AddLabel(canvas, $"bdy({FormatNum(bx)},{FormatNum(by)})", bx * scale + 2, by * scale + 1, BdyStrokeBrush, fontSize);
                }
            }
        }

        if (ShowItr)
        {
            for (int i = 0; i < frame.Itrs.Count; i++)
            {
                Lf2Box itr = frame.Itrs[i];
                double ix = itr.ExactX ?? itr.X;
                double iy = itr.ExactY ?? itr.Y;
                double iw = itr.ExactW ?? itr.W;
                double ih = itr.ExactH ?? itr.H;
                bool isSel = selectedEdit?.Kind == EditTargetKind.Itr && selectedEdit.Index == i;

                var rect = new Rectangle
                {
                    Width = Math.Max(1, iw * scale),
                    Height = Math.Max(1, ih * scale),
                    Stroke = isSel ? SelectedHighlightBrush : ItrStrokeBrush,
                    Fill = ItrFillBrush,
                    StrokeThickness = isSel ? stroke * 1.6 : stroke
                };
                Canvas.SetLeft(rect, ix * scale);
                Canvas.SetTop(rect, iy * scale);
                canvas.Children.Add(rect);

                if (isSel)
                {
                    DrawEightHandles(canvas, ix * scale, iy * scale, iw * scale, ih * scale, scale);
                }

                if (ShowLabels)
                {
                    string lbl = itr.Injury.HasValue ? $"itr k{itr.Kind} inj:{itr.Injury}" : $"itr k{itr.Kind}";
                    AddLabel(canvas, lbl, ix * scale + 2, iy * scale + 1, ItrStrokeBrush, fontSize);
                }
            }
        }

        if (ShowCenter)
        {
            double cx = frame.CenterX * scale;
            double cy = frame.CenterY * scale;
            bool isSel = selectedEdit?.Kind == EditTargetKind.Center;

            var hLine = new Line
            {
                X1 = 0, Y1 = cy, X2 = hostW, Y2 = cy,
                Stroke = isSel ? SelectedHighlightBrush : CenterLineBrush,
                StrokeThickness = stroke,
                StrokeDashArray = new DoubleCollection { 4, 3 }
            };
            var vLine = new Line
            {
                X1 = cx, Y1 = 0, X2 = cx, Y2 = hostH,
                Stroke = isSel ? SelectedHighlightBrush : CenterLineBrush,
                StrokeThickness = stroke,
                StrokeDashArray = new DoubleCollection { 4, 3 }
            };
            canvas.Children.Add(hLine);
            canvas.Children.Add(vLine);

            double r = Math.Max(2.5, scale * (isSel ? 2.2 : 1.6));
            var dot = new Ellipse
            {
                Width = r * 2,
                Height = r * 2,
                Stroke = isSel ? SelectedHighlightBrush : CenterLineBrush,
                StrokeThickness = stroke * 1.2
            };
            Canvas.SetLeft(dot, cx - r);
            Canvas.SetTop(dot, cy - r);
            canvas.Children.Add(dot);

            if (ShowLabels)
            {
                AddLabel(canvas, $"C({frame.CenterX},{frame.CenterY})", cx + r + 2, cy - fontSize - 2, CenterLineBrush, fontSize);
            }
        }

        if (ShowPoints)
        {
            for (int i = 0; i < frame.Points.Count; i++)
            {
                Lf2Point p = frame.Points[i];
                bool isSel = selectedEdit?.Kind == EditTargetKind.Point && selectedEdit.Index == i;

                Brush brush = p.Tag switch
                {
                    "bp" => BpBrush,
                    "w" => WpBrush,
                    "c" => CpBrush,
                    "o" => OpBrush,
                    _ => WpBrush
                };

                double r = Math.Max(2.5, scale * (isSel ? 2.1 : 1.5));
                double px = p.X * scale;
                double py = p.Y * scale;

                var marker = new Ellipse
                {
                    Width = r * 2,
                    Height = r * 2,
                    Fill = brush,
                    Stroke = isSel ? SelectedHighlightBrush : null,
                    StrokeThickness = isSel ? stroke * 1.4 : 0
                };
                Canvas.SetLeft(marker, px - r);
                Canvas.SetTop(marker, py - r);
                canvas.Children.Add(marker);

                if (ShowLabels && !string.IsNullOrEmpty(p.Label))
                {
                    AddLabel(canvas, p.Label, px + r + 2, py - r, brush, fontSize);
                }
            }
        }
    }

    private static string FormatNum(double v) =>
        v.ToString("0.##", CultureInfo.InvariantCulture);

    private static void DrawEightHandles(Canvas canvas, double x, double y, double w, double h, double scale)
    {
        double size = Math.Max(5.5, scale * 2.5);
        double half = size / 2.0;
        double border = Math.Max(1.0, scale * 0.4);

        (double hx, double hy)[] positions =
        [
            (x, y), (x + w / 2.0, y), (x + w, y),
            (x, y + h / 2.0), (x + w, y + h / 2.0),
            (x, y + h), (x + w / 2.0, y + h), (x + w, y + h)
        ];

        foreach (var (hx, hy) in positions)
        {
            var handle = new Rectangle
            {
                Width = size,
                Height = size,
                Fill = HandleFillBrush,
                Stroke = SelectedHighlightBrush,
                StrokeThickness = border
            };
            Canvas.SetLeft(handle, hx - half);
            Canvas.SetTop(handle, hy - half);
            canvas.Children.Add(handle);
        }
    }

    private static void AddLabel(Canvas canvas, string text, double x, double y, Brush color, double fontSize)
    {
        var tb = new TextBlock
        {
            Text = text,
            Foreground = color,
            FontFamily = new FontFamily("Consolas"),
            FontSize = fontSize,
            FontWeight = FontWeights.Bold
        };
        Canvas.SetLeft(tb, x);
        Canvas.SetTop(tb, y);
        canvas.Children.Add(tb);
    }
}