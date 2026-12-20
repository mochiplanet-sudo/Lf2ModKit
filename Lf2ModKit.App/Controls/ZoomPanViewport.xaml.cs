using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Lf2ModKit.App.Controls;

public sealed class ViewportMouseEventArgs : EventArgs
{
    public ViewportMouseEventArgs(MouseEventArgs mouseArgs, Point stagePosition)
    {
        MouseArgs = mouseArgs;
        StagePosition = stagePosition;
    }

    public MouseEventArgs MouseArgs { get; }
    public Point StagePosition { get; }
    public bool Handled { get; set; }
}

public partial class ZoomPanViewport : UserControl
{
    public const double MinZoom = 0.1;
    public const double MaxZoom = 16.0;

    private static readonly SolidColorBrush DarkBgBrush = CreateFrozenBrush(0x14, 0x14, 0x14);
    private static readonly SolidColorBrush DarkHintBrush = CreateFrozenBrush(0x88, 0x88, 0x88);
    private static readonly SolidColorBrush LightHintBrush = CreateFrozenBrush(0x55, 0x55, 0x5B);

    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source),
        typeof(ImageSource),
        typeof(ZoomPanViewport),
        new PropertyMetadata(null, OnSourceChanged));

    public static readonly DependencyProperty OverlayContentProperty = DependencyProperty.Register(
        nameof(OverlayContent),
        typeof(object),
        typeof(ZoomPanViewport),
        new PropertyMetadata(null));

    public static readonly DependencyProperty ToolbarExtraContentProperty = DependencyProperty.Register(
        nameof(ToolbarExtraContent),
        typeof(object),
        typeof(ZoomPanViewport),
        new PropertyMetadata(null));

    public static readonly DependencyProperty UseCheckerBackgroundProperty = DependencyProperty.Register(
        nameof(UseCheckerBackground),
        typeof(bool),
        typeof(ZoomPanViewport),
        new PropertyMetadata(false, OnUseCheckerBackgroundChanged));

    public static readonly DependencyProperty ShowBackgroundToggleProperty = DependencyProperty.Register(
        nameof(ShowBackgroundToggle),
        typeof(bool),
        typeof(ZoomPanViewport),
        new PropertyMetadata(true));

    public static readonly DependencyProperty ShowToolbarProperty = DependencyProperty.Register(
        nameof(ShowToolbar),
        typeof(bool),
        typeof(ZoomPanViewport),
        new PropertyMetadata(true));

    public bool ShowToolbar
    {
        get => (bool)GetValue(ShowToolbarProperty);
        set => SetValue(ShowToolbarProperty, value);
    }

    public static readonly DependencyProperty AllowLeftButtonPanProperty = DependencyProperty.Register(
        nameof(AllowLeftButtonPan),
        typeof(bool),
        typeof(ZoomPanViewport),
        new PropertyMetadata(true));

    public static readonly DependencyProperty EmptyTextProperty = DependencyProperty.Register(
        nameof(EmptyText),
        typeof(string),
        typeof(ZoomPanViewport),
        new PropertyMetadata("拖曳圖片到此處，或從上方選擇檔案"));

    public static readonly DependencyProperty InteractionHintProperty = DependencyProperty.Register(
        nameof(InteractionHint),
        typeof(string),
        typeof(ZoomPanViewport),
        new PropertyMetadata("滾輪縮放 / 左鍵拖曳平移"));

    public static readonly DependencyProperty ZoomProperty = DependencyProperty.Register(
        nameof(Zoom),
        typeof(double),
        typeof(ZoomPanViewport),
        new PropertyMetadata(1.0, OnZoomPropertyChanged, CoerceZoom));

    public static readonly DependencyProperty IsFitToViewProperty = DependencyProperty.Register(
        nameof(IsFitToView),
        typeof(bool),
        typeof(ZoomPanViewport),
        new PropertyMetadata(true));

    private bool _hasExplicitStageSize;
    private bool _isUpdatingZoomProperty;
    private bool _isPanning;
    private Point _panStartMouse;
    private double _panStartX;
    private double _panStartY;

    public ZoomPanViewport()
    {
        InitializeComponent();
        ApplyBackground();
    }

    public event EventHandler<double>? ZoomChanged;
    public event EventHandler<ViewportMouseEventArgs>? StageLeftButtonDown;
    public event EventHandler<ViewportMouseEventArgs>? StageMouseMove;
    public event EventHandler<ViewportMouseEventArgs>? StageLeftButtonUp;
    public event EventHandler<ViewportMouseEventArgs>? StageRightButtonDown;
    public event EventHandler<ViewportMouseEventArgs>? StageRightButtonUp;
    public event EventHandler? StageMouseCaptureLost;

    public ImageSource? Source
    {
        get => (ImageSource?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public object? OverlayContent
    {
        get => GetValue(OverlayContentProperty);
        set => SetValue(OverlayContentProperty, value);
    }

    public object? ToolbarExtraContent
    {
        get => GetValue(ToolbarExtraContentProperty);
        set => SetValue(ToolbarExtraContentProperty, value);
    }

    public bool UseCheckerBackground
    {
        get => (bool)GetValue(UseCheckerBackgroundProperty);
        set => SetValue(UseCheckerBackgroundProperty, value);
    }

    public bool ShowBackgroundToggle
    {
        get => (bool)GetValue(ShowBackgroundToggleProperty);
        set => SetValue(ShowBackgroundToggleProperty, value);
    }

    public bool AllowLeftButtonPan
    {
        get => (bool)GetValue(AllowLeftButtonPanProperty);
        set => SetValue(AllowLeftButtonPanProperty, value);
    }

    public string EmptyText
    {
        get => (string)GetValue(EmptyTextProperty);
        set => SetValue(EmptyTextProperty, value);
    }

    public string InteractionHint
    {
        get => (string)GetValue(InteractionHintProperty);
        set => SetValue(InteractionHintProperty, value);
    }

    public double Zoom
    {
        get => (double)GetValue(ZoomProperty);
        set => SetValue(ZoomProperty, value);
    }

    public bool IsFitToView
    {
        get => (bool)GetValue(IsFitToViewProperty);
        set => SetValue(IsFitToViewProperty, value);
    }

    public int StageWidth { get; private set; }
    public int StageHeight { get; private set; }
    public double PanX => StagePan.X;
    public double PanY => StagePan.Y;

    public void SetStageSize(int width, int height)
    {
        _hasExplicitStageSize = width > 0 && height > 0;
        ApplyStageDimensions(Math.Max(0, width), Math.Max(0, height));
        if (IsFitToView && StageWidth > 0 && StageHeight > 0)
        {
            FitToView();
        }
        else
        {
            UpdateZoomLabel();
        }
    }

    public void FitToView(double padding = 12.0)
    {
        IsFitToView = true;
        if (StageWidth <= 0 || StageHeight <= 0)
        {
            UpdateZoomLabel();
            return;
        }

        FitBoundsCore(new Rect(0, 0, StageWidth, StageHeight), padding, MaxZoom, fromFit: true);
    }

    public void FitBounds(Rect logicalBounds, double padding = 28.0, double maxAutoScale = 6.0)
    {
        IsFitToView = false;
        if (StageWidth <= 0 || StageHeight <= 0)
        {
            UpdateZoomLabel();
            return;
        }

        FitBoundsCore(logicalBounds, padding, maxAutoScale, fromFit: false);
    }

    public void SetZoom(double newZoom, bool centerView = false)
    {
        if (StageWidth <= 0 || StageHeight <= 0)
            return;

        double oldScale = Math.Max(MinZoom, StageScale.ScaleX);
        double clamped = Math.Clamp(newZoom, MinZoom, MaxZoom);
        IsFitToView = false;

        if (centerView)
        {
            ApplyTransform(clamped, 0, 0);
        }
        else
        {
            double ratio = clamped / oldScale;
            ApplyTransform(clamped, StagePan.X * ratio, StagePan.Y * ratio);
        }
    }

    public void ResetView() => SetZoom(1.0, centerView: true);

    public Point GetStagePosition(MouseEventArgs e) => e.GetPosition(StageHost);

    public void SetViewportCursor(Cursor? cursor) => ViewportBorder.Cursor = cursor;

    public bool CaptureViewportMouse() => ViewportBorder.CaptureMouse();

    public void ReleaseViewportMouseCapture()
    {
        if (ViewportBorder.IsMouseCaptured)
            ViewportBorder.ReleaseMouseCapture();
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static object CoerceZoom(DependencyObject d, object baseValue) =>
        Math.Clamp((double)baseValue, MinZoom, MaxZoom);

    private static void OnZoomPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (ZoomPanViewport)d;
        if (control._isUpdatingZoomProperty)
            return;

        control.SetZoom((double)e.NewValue);
    }

    private static void OnUseCheckerBackgroundChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((ZoomPanViewport)d).ApplyBackground();

    private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((ZoomPanViewport)d).HandleSourceChanged(e.NewValue as ImageSource);

    private void ApplyBackground()
    {
        if (ViewportBorder is null || TxtEmptyHint is null)
            return;

        if (UseCheckerBackground && TryFindResource("CheckerBrush") is Brush checker)
        {
            ViewportBorder.Background = checker;
            TxtEmptyHint.Foreground = LightHintBrush;
        }
        else
        {
            ViewportBorder.Background = DarkBgBrush;
            TxtEmptyHint.Foreground = DarkHintBrush;
        }
    }

    private void HandleSourceChanged(ImageSource? newSource)
    {
        StageImage.Source = newSource;

        if (newSource is BitmapSource bmp && bmp.PixelWidth > 0 && bmp.PixelHeight > 0)
        {
            _hasExplicitStageSize = false;
            ApplyStageDimensions(bmp.PixelWidth, bmp.PixelHeight);

            if (IsFitToView)
                FitToView();
            else
                UpdateZoomLabel();
        }
        else if (newSource is not null && newSource.Width > 0 && newSource.Height > 0)
        {
            _hasExplicitStageSize = false;
            ApplyStageDimensions((int)Math.Round(newSource.Width), (int)Math.Round(newSource.Height));

            if (IsFitToView)
                FitToView();
            else
                UpdateZoomLabel();
        }
        else
        {
            if (!_hasExplicitStageSize)
                ApplyStageDimensions(0, 0);

            UpdateZoomLabel();
        }
    }

    private void ApplyStageDimensions(int width, int height)
    {
        StageWidth = width;
        StageHeight = height;

        if (width > 0 && height > 0)
        {
            StageHost.Width = width;
            StageHost.Height = height;
            Canvas.SetLeft(StageHost, -width / 2.0);
            Canvas.SetTop(StageHost, -height / 2.0);
            StageHost.Visibility = Visibility.Visible;
            TxtEmptyHint.Visibility = Visibility.Collapsed;
        }
        else
        {
            StageHost.Width = 0;
            StageHost.Height = 0;
            StageHost.Visibility = Visibility.Collapsed;
            TxtEmptyHint.Visibility = Visibility.Visible;
        }
    }

    private void FitBoundsCore(Rect bounds, double padding, double maxAutoScale, bool fromFit)
    {
        if (ViewportBorder.ActualWidth <= 10 || ViewportBorder.ActualHeight <= 10)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (StageWidth > 0 && StageHeight > 0 && (!fromFit || IsFitToView))
                    ApplyFitBoundsNow(bounds, padding, maxAutoScale);
            });
            return;
        }

        ApplyFitBoundsNow(bounds, padding, maxAutoScale);
    }

    private void ApplyFitBoundsNow(Rect bounds, double padding, double maxAutoScale)
    {
        if (ViewportBorder.ActualWidth <= 10 || ViewportBorder.ActualHeight <= 10)
            return;

        double boxW = Math.Max(1.0, bounds.Width);
        double boxH = Math.Max(1.0, bounds.Height);
        double availW = Math.Max(1.0, ViewportBorder.ActualWidth - padding);
        double availH = Math.Max(1.0, ViewportBorder.ActualHeight - padding);

        double newScale = Math.Clamp(Math.Min(availW / boxW, availH / boxH), MinZoom, maxAutoScale);
        double boxCenterX = bounds.X + boxW / 2.0;
        double boxCenterY = bounds.Y + boxH / 2.0;
        double hostCenterX = StageWidth / 2.0;
        double hostCenterY = StageHeight / 2.0;

        double panX = -(boxCenterX - hostCenterX) * newScale;
        double panY = -(boxCenterY - hostCenterY) * newScale;

        ApplyTransform(newScale, panX, panY);
    }

    private void ApplyTransform(double scale, double panX, double panY)
    {
        double clamped = Math.Clamp(scale, MinZoom, MaxZoom);
        StageScale.ScaleX = clamped;
        StageScale.ScaleY = clamped;
        StagePan.X = panX;
        StagePan.Y = panY;

        _isUpdatingZoomProperty = true;
        try
        {
            Zoom = clamped;
        }
        finally
        {
            _isUpdatingZoomProperty = false;
        }

        UpdateZoomLabel();
        ZoomChanged?.Invoke(this, clamped);
    }

    private void UpdateZoomLabel()
    {
        if (StageWidth <= 0 || StageHeight <= 0)
        {
            TxtZoom.Text = "—";
            return;
        }

        double pct = Math.Round(StageScale.ScaleX * 100);
        TxtZoom.Text = IsFitToView ? $"適應 ({pct}%)" : $"{pct}%";
    }

    private void BtnFit_Click(object sender, RoutedEventArgs e) => FitToView();
    private void BtnZoomOut_Click(object sender, RoutedEventArgs e) => SetZoom(StageScale.ScaleX / 1.25);
    private void BtnZoomIn_Click(object sender, RoutedEventArgs e) => SetZoom(StageScale.ScaleX * 1.25);
    private void BtnReset1x_Click(object sender, RoutedEventArgs e) => ResetView();

    private void ViewportBorder_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (IsFitToView && StageWidth > 0 && StageHeight > 0)
            FitToView();
    }

    private void ViewportBorder_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (StageWidth <= 0 || StageHeight <= 0)
            return;

        e.Handled = true;
        double oldScale = StageScale.ScaleX;
        double factor = e.Delta > 0 ? 1.25 : (1.0 / 1.25);
        double newScale = Math.Clamp(oldScale * factor, MinZoom, MaxZoom);

        if (Math.Abs(newScale - oldScale) < 1e-6)
            return;

        Point mousePos = e.GetPosition(ViewportBorder);
        double dx = mousePos.X - (ViewportBorder.ActualWidth / 2.0);
        double dy = mousePos.Y - (ViewportBorder.ActualHeight / 2.0);

        double ratio = newScale / oldScale;
        double newPanX = dx - (dx - StagePan.X) * ratio;
        double newPanY = dy - (dy - StagePan.Y) * ratio;

        IsFitToView = false;
        ApplyTransform(newScale, newPanX, newPanY);
    }

    private void ViewportBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var args = new ViewportMouseEventArgs(e, e.GetPosition(StageHost));
        StageLeftButtonDown?.Invoke(this, args);
        if (args.Handled)
        {
            e.Handled = true;
            return;
        }

        if (!AllowLeftButtonPan || StageWidth <= 0 || StageHeight <= 0)
            return;

        _isPanning = true;
        _panStartMouse = e.GetPosition(ViewportBorder);
        _panStartX = StagePan.X;
        _panStartY = StagePan.Y;
        ViewportBorder.Cursor = Cursors.Hand;
        ViewportBorder.CaptureMouse();
        e.Handled = true;
    }

    private void ViewportBorder_MouseMove(object sender, MouseEventArgs e)
    {
        if (_isPanning)
        {
            Point cur = e.GetPosition(ViewportBorder);
            StagePan.X = _panStartX + (cur.X - _panStartMouse.X);
            StagePan.Y = _panStartY + (cur.Y - _panStartMouse.Y);
            return;
        }

        var args = new ViewportMouseEventArgs(e, e.GetPosition(StageHost));
        StageMouseMove?.Invoke(this, args);
        if (args.Handled)
            e.Handled = true;
    }

    private void ViewportBorder_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isPanning)
        {
            EndPan();
            e.Handled = true;
            return;
        }

        var args = new ViewportMouseEventArgs(e, e.GetPosition(StageHost));
        StageLeftButtonUp?.Invoke(this, args);
        if (args.Handled)
            e.Handled = true;
    }

    private void ViewportBorder_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var args = new ViewportMouseEventArgs(e, e.GetPosition(StageHost));
        StageRightButtonDown?.Invoke(this, args);
        if (args.Handled)
            e.Handled = true;
    }

    private void ViewportBorder_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        var args = new ViewportMouseEventArgs(e, e.GetPosition(StageHost));
        StageRightButtonUp?.Invoke(this, args);
        if (args.Handled)
            e.Handled = true;
    }

    private void ViewportBorder_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isPanning)
            EndPan();

        StageMouseCaptureLost?.Invoke(this, EventArgs.Empty);
    }

    private void EndPan()
    {
        if (!_isPanning)
            return;

        _isPanning = false;
        ViewportBorder.Cursor = null;
        if (ViewportBorder.IsMouseCaptured)
            ViewportBorder.ReleaseMouseCapture();
    }
}