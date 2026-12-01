using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Lf2ModKit.Core.SpriteBgRemover;
using Microsoft.Win32;

namespace Lf2ModKit.App.Modules.SpriteBgRemover;

public partial class SpriteBgRemoverView : UserControl
{
    private sealed class RuleViewItem : INotifyPropertyChanged
    {
        private string _summary = string.Empty;
        private Brush _cardBorderBrush = new SolidColorBrush(Color.FromRgb(51, 51, 55));

        public int Id { get; init; }
        public string Title { get; init; } = string.Empty;
        public Brush AccentBrush { get; init; } = Brushes.White;
        public LocalBgRule Rule { get; set; } = null!;

        public string Summary
        {
            get => _summary;
            set
            {
                if (_summary == value) return;
                _summary = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Summary)));
            }
        }

        public Brush CardBorderBrush
        {
            get => _cardBorderBrush;
            set
            {
                _cardBorderBrush = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CardBorderBrush)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly bool _isInitialized;
    private readonly DispatcherTimer _debounceTimer;
    private readonly ObservableCollection<RuleViewItem> _ruleItems = new();
    private readonly List<PixelRect> _draftRects = new();

    private bool _isLoadingControls;
    private BgRemovalParams _globalParams = new();
    private int _nextRuleId = 1;
    private int? _editingRuleId;
    private int? _highlightedRuleId;

    private int _imgWidth;
    private int _imgHeight;
    private bool _isFit = true;
    private double _zoom = 1.0;

    private bool _isPanning;
    private Point _panStartMouse;
    private double _panStartH;
    private double _panStartV;

    private bool _isSelecting;
    private bool _selAdditive;
    private Point _selStartScreen;
    private Point _selStartStage;
    private Point _selCurrentStage;

    private BgRemovalOptions? _lastOptions;
    private BgRemovalResult? _lastResult;
    private byte[]? _lastOutputPngBytes;

    public SpriteBgRemoverView()
    {
        InitializeComponent();
        RulesItemsControl.ItemsSource = _ruleItems;

        _debounceTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(180)
        };
        _debounceTimer.Tick += (_, _) =>
        {
            _debounceTimer.Stop();
            CommitParamChangesAndPreview();
        };

        _isInitialized = true;
        ApplyPreviewBackground();
        UpdateEditingHeaderUi();
        UpdateDraftUi();
        UpdatePreview();
    }

    #region 參數微調與快捷鈕

    private void BtnPresetWhole_Click(object sender, RoutedEventArgs e) => SetCellInputs(0, 0);
    private void BtnPreset79_Click(object sender, RoutedEventArgs e) => SetCellInputs(79, 79);
    private void BtnPreset90_Click(object sender, RoutedEventArgs e) => SetCellInputs(90, 90);

    private void SetCellInputs(int w, int h)
    {
        _isLoadingControls = true;
        try
        {
            TxtCellW.Text = w.ToString();
            TxtCellH.Text = h.ToString();
        }
        finally
        {
            _isLoadingControls = false;
        }
        _debounceTimer.Stop();
        CommitParamChangesAndPreview();
    }

    private void BtnOuterTolMinus_Click(object sender, RoutedEventArgs e) => StepIntTextBox(TxtOuterTol, -1, 0, 30);
    private void BtnOuterTolPlus_Click(object sender, RoutedEventArgs e) => StepIntTextBox(TxtOuterTol, 1, 0, 30);
    private void BtnStrengthMinus_Click(object sender, RoutedEventArgs e) => StepIntTextBox(TxtStrength, -10, 0, 100);
    private void BtnStrengthPlus_Click(object sender, RoutedEventArgs e) => StepIntTextBox(TxtStrength, 10, 0, 100);
    private void BtnColorTolMinus_Click(object sender, RoutedEventArgs e) => StepIntTextBox(TxtColorTol, -5, 0, 120);
    private void BtnColorTolPlus_Click(object sender, RoutedEventArgs e) => StepIntTextBox(TxtColorTol, 5, 0, 120);
    private void BtnPassesMinus_Click(object sender, RoutedEventArgs e) => StepIntTextBox(TxtEdgePasses, -1, 1, 4);
    private void BtnPassesPlus_Click(object sender, RoutedEventArgs e) => StepIntTextBox(TxtEdgePasses, 1, 1, 4);
    private void BtnAlphaCutMinus_Click(object sender, RoutedEventArgs e) => StepIntTextBox(TxtAlphaCut, -2, 0, 64);
    private void BtnAlphaCutPlus_Click(object sender, RoutedEventArgs e) => StepIntTextBox(TxtAlphaCut, 2, 0, 64);

    private void StepIntTextBox(TextBox box, int delta, int min, int max)
    {
        int current = int.TryParse(box.Text, out int val) ? val : min;
        _isLoadingControls = true;
        try
        {
            box.Text = Math.Clamp(current + delta, min, max).ToString();
        }
        finally
        {
            _isLoadingControls = false;
        }
        _debounceTimer.Stop();
        CommitParamChangesAndPreview();
    }

    private void TextBox_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_isInitialized || _isLoadingControls) return;
        _debounceTimer.Stop();
        _debounceTimer.Start();
    }

    private void CheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _isLoadingControls) return;
        _debounceTimer.Stop();
        CommitParamChangesAndPreview();
    }

    private void ChkShowGrid_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        RefreshGridOverlay();
    }

    private void ChkCheckerBg_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        ApplyPreviewBackground();
    }

    private void ApplyPreviewBackground()
    {
        if (ChkCheckerBg.IsChecked == true && TryFindResource("CheckerBrush") is Brush checker)
            PreviewBorder.Background = checker;
        else
            PreviewBorder.Background = new SolidColorBrush(Color.FromRgb(20, 20, 20));
    }

    #endregion

    #region 縮放、平移與右鍵框選

    private void BtnZoomFit_Click(object sender, RoutedEventArgs e) => SetFitZoom();
    private void BtnZoomOut_Click(object sender, RoutedEventArgs e) => SetFixedZoom(_zoom / 1.25);
    private void BtnZoomIn_Click(object sender, RoutedEventArgs e) => SetFixedZoom(_zoom * 1.25);
    private void BtnZoom1x_Click(object sender, RoutedEventArgs e) => SetFixedZoom(1.0);
    private void BtnZoom2x_Click(object sender, RoutedEventArgs e) => SetFixedZoom(2.0);
    private void BtnZoom4x_Click(object sender, RoutedEventArgs e) => SetFixedZoom(4.0);
    private void BtnZoom8x_Click(object sender, RoutedEventArgs e) => SetFixedZoom(8.0);

    private void PreviewScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isFit && _imgWidth > 0 && _imgHeight > 0)
            ApplyZoom();
    }

    private void PreviewScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_imgWidth <= 0 || _imgHeight <= 0) return;
        e.Handled = true;

        Point posInStage = e.GetPosition(PreviewStage);
        Point posInViewport = e.GetPosition(PreviewScrollViewer);

        double factor = e.Delta > 0 ? 1.25 : (1.0 / 1.25);
        _isFit = false;
        _zoom = Math.Clamp(_zoom * factor, 0.25, 16.0);

        ApplyZoom();
        PreviewScrollViewer.UpdateLayout();

        if (PreviewScrollViewer.ScrollableWidth > 0)
            PreviewScrollViewer.ScrollToHorizontalOffset(
                Math.Clamp(posInStage.X * _zoom - posInViewport.X, 0, PreviewScrollViewer.ScrollableWidth));
        if (PreviewScrollViewer.ScrollableHeight > 0)
            PreviewScrollViewer.ScrollToVerticalOffset(
                Math.Clamp(posInStage.Y * _zoom - posInViewport.Y, 0, PreviewScrollViewer.ScrollableHeight));
    }

    private void PreviewScrollViewer_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isSelecting) return;
        if (e.OriginalSource is DependencyObject dep && IsInsideScrollBar(dep))
            return;
        if (PreviewScrollViewer.ScrollableWidth <= 0 && PreviewScrollViewer.ScrollableHeight <= 0)
            return;

        _isPanning = true;
        _panStartMouse = e.GetPosition(PreviewScrollViewer);
        _panStartH = PreviewScrollViewer.HorizontalOffset;
        _panStartV = PreviewScrollViewer.VerticalOffset;
        PreviewScrollViewer.Cursor = Cursors.Hand;
        PreviewScrollViewer.CaptureMouse();
        e.Handled = true;
    }

    private void PreviewScrollViewer_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_imgWidth <= 0 || _imgHeight <= 0 || _isPanning) return;
        if (e.OriginalSource is DependencyObject dep && IsInsideScrollBar(dep))
            return;

        _isSelecting = true;
        _selAdditive = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        _selStartScreen = e.GetPosition(PreviewScrollViewer);
        _selStartStage = ClampToImage(e.GetPosition(PreviewStage));
        _selCurrentStage = _selStartStage;

        PreviewScrollViewer.Cursor = Cursors.Cross;
        PreviewScrollViewer.CaptureMouse();
        RefreshSelectionOverlay(includeLiveDrag: true);
        e.Handled = true;
    }

    private void PreviewScrollViewer_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_isPanning)
        {
            Point cur = e.GetPosition(PreviewScrollViewer);
            PreviewScrollViewer.ScrollToHorizontalOffset(_panStartH - (cur.X - _panStartMouse.X));
            PreviewScrollViewer.ScrollToVerticalOffset(_panStartV - (cur.Y - _panStartMouse.Y));
        }
        else if (_isSelecting)
        {
            _selCurrentStage = ClampToImage(e.GetPosition(PreviewStage));
            RefreshSelectionOverlay(includeLiveDrag: true);
        }
    }

    private void PreviewScrollViewer_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        EndPan();
    }

    private void PreviewScrollViewer_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isSelecting) return;

        Point endScreen = e.GetPosition(PreviewScrollViewer);
        _selCurrentStage = ClampToImage(e.GetPosition(PreviewStage));
        bool dragged = Math.Abs(endScreen.X - _selStartScreen.X) >= 3.0 ||
                       Math.Abs(endScreen.Y - _selStartScreen.Y) >= 3.0;

        EndSelection(commitRect: dragged);
        e.Handled = true;
    }

    private void PreviewScrollViewer_LostMouseCapture(object sender, MouseEventArgs e)
    {
        EndPan();
        if (_isSelecting)
            EndSelection(commitRect: false);
    }

    private void EndPan()
    {
        if (!_isPanning) return;
        _isPanning = false;
        PreviewScrollViewer.Cursor = null;
        if (PreviewScrollViewer.IsMouseCaptured)
            PreviewScrollViewer.ReleaseMouseCapture();
    }

    private void EndSelection(bool commitRect)
    {
        _isSelecting = false;
        PreviewScrollViewer.Cursor = null;
        if (PreviewScrollViewer.IsMouseCaptured)
            PreviewScrollViewer.ReleaseMouseCapture();

        if (commitRect)
        {
            var rect = BuildPixelRect(_selStartStage, _selCurrentStage);
            if (rect.Width > 0 && rect.Height > 0)
            {
                if (!_selAdditive)
                    _draftRects.Clear();
                _draftRects.Add(rect);
            }
        }
        else if (!_selAdditive)
        {
            _draftRects.Clear();
        }

        UpdateDraftUi();
        RefreshSelectionOverlay(includeLiveDrag: false);
    }

    private Point ClampToImage(Point pt) =>
        new(Math.Clamp(pt.X, 0.0, _imgWidth), Math.Clamp(pt.Y, 0.0, _imgHeight));

    private static PixelRect BuildPixelRect(Point a, Point b)
    {
        int x1 = (int)Math.Floor(Math.Min(a.X, b.X));
        int y1 = (int)Math.Floor(Math.Min(a.Y, b.Y));
        int x2 = (int)Math.Ceiling(Math.Max(a.X, b.X));
        int y2 = (int)Math.Ceiling(Math.Max(a.Y, b.Y));
        return new PixelRect(x1, y1, Math.Max(0, x2 - x1), Math.Max(0, y2 - y1));
    }

    private void SetFitZoom()
    {
        _isFit = true;
        ApplyZoom();
        PreviewScrollViewer.ScrollToHorizontalOffset(0);
        PreviewScrollViewer.ScrollToVerticalOffset(0);
    }

    private void SetFixedZoom(double newZoom)
    {
        if (_imgWidth <= 0 || _imgHeight <= 0) return;

        double oldZoom = Math.Max(0.1, _zoom);
        double centerX = (PreviewScrollViewer.HorizontalOffset + PreviewScrollViewer.ViewportWidth * 0.5) / oldZoom;
        double centerY = (PreviewScrollViewer.VerticalOffset + PreviewScrollViewer.ViewportHeight * 0.5) / oldZoom;

        _isFit = false;
        _zoom = Math.Clamp(newZoom, 0.25, 16.0);
        ApplyZoom();
        PreviewScrollViewer.UpdateLayout();

        if (PreviewScrollViewer.ScrollableWidth > 0)
            PreviewScrollViewer.ScrollToHorizontalOffset(
                Math.Clamp(centerX * _zoom - PreviewScrollViewer.ViewportWidth * 0.5, 0, PreviewScrollViewer.ScrollableWidth));
        if (PreviewScrollViewer.ScrollableHeight > 0)
            PreviewScrollViewer.ScrollToVerticalOffset(
                Math.Clamp(centerY * _zoom - PreviewScrollViewer.ViewportHeight * 0.5, 0, PreviewScrollViewer.ScrollableHeight));
    }

    private void ApplyZoom()
    {
        if (_imgWidth <= 0 || _imgHeight <= 0)
        {
            PreviewStage.LayoutTransform = Transform.Identity;
            TxtZoom.Text = "—";
            return;
        }

        if (_isFit)
        {
            if (PreviewScrollViewer.ViewportWidth <= 0 || PreviewScrollViewer.ViewportHeight <= 0)
                return;

            double vw = Math.Max(1.0, PreviewScrollViewer.ViewportWidth - 12.0);
            double vh = Math.Max(1.0, PreviewScrollViewer.ViewportHeight - 12.0);
            _zoom = Math.Clamp(Math.Min(vw / _imgWidth, vh / _imgHeight), 0.1, 16.0);
        }
        else
        {
            _zoom = Math.Clamp(_zoom, 0.25, 16.0);
        }

        PreviewStage.LayoutTransform = new ScaleTransform(_zoom, _zoom);
        TxtZoom.Text = _isFit
            ? $"適應 ({Math.Round(_zoom * 100)}%)"
            : $"{Math.Round(_zoom * 100)}%";

        double stroke = GetOverlayStroke();
        UpdateShapeStroke(GridOverlay, stroke);
        UpdateBorderStroke(RulesOverlay, stroke);
        UpdateBorderStroke(SelectionOverlay, stroke);
    }

    private double GetOverlayStroke() => Math.Clamp(1.0 / Math.Max(0.1, _zoom), 0.15, 2.0);

    private static void UpdateShapeStroke(Canvas overlay, double stroke)
    {
        foreach (UIElement child in overlay.Children)
        {
            if (child is System.Windows.Shapes.Line line)
                line.StrokeThickness = stroke;
        }
    }

    private static void UpdateBorderStroke(Canvas overlay, double stroke)
    {
        var thickness = new Thickness(stroke);
        foreach (UIElement child in overlay.Children)
        {
            if (child is Border border)
                border.BorderThickness = thickness;
        }
    }

    private static bool IsInsideScrollBar(DependencyObject? dep)
    {
        while (dep is not null)
        {
            if (dep is ScrollBar)
                return true;
            dep = VisualTreeHelper.GetParent(dep);
        }
        return false;
    }

    #endregion

    #region 局部規則管理與即時編輯切換

    private void BtnBackToGlobal_Click(object sender, RoutedEventArgs e)
    {
        SwitchToGlobalMode();
    }

    private void SwitchToGlobalMode()
    {
        _editingRuleId = null;
        LoadParamsToControls(_globalParams);
        UpdateEditingHeaderUi();
        RefreshRulesOverlay();
    }

    private void BtnClearDraft_Click(object sender, RoutedEventArgs e)
    {
        _draftRects.Clear();
        UpdateDraftUi();
        RefreshSelectionOverlay(includeLiveDrag: false);
    }

    private void BtnAddOverrideRule_Click(object sender, RoutedEventArgs e)
    {
        if (_draftRects.Count == 0) return;
        AddRuleAndEdit(isProtected: false, _globalParams);
    }

    private void BtnAddProtectRule_Click(object sender, RoutedEventArgs e)
    {
        if (_draftRects.Count == 0) return;

        var protectParams = new BgRemovalParams(
            RemovePureBlack: _globalParams.RemovePureBlack,
            OuterBgTolerance: 0,
            DecontaminateEdge: false,
            DecontaminateStrength: 0,
            ColorMatchTolerance: 45,
            EdgePasses: 1,
            IncludeDiagonalEdges: false,
            AlphaCutThreshold: 0);

        AddRuleAndEdit(isProtected: true, protectParams);
    }

    private void AddRuleAndEdit(bool isProtected, BgRemovalParams initialParams)
    {
        int id = _nextRuleId++;
        var rects = _draftRects.ToList();
        string title = isProtected
            ? $"#{id} 保護區（{rects.Count} 框）"
            : $"#{id} 覆寫（{rects.Count} 框）";

        var rule = new LocalBgRule(title, isProtected, initialParams, rects);
        var item = new RuleViewItem
        {
            Id = id,
            Title = title,
            Summary = FormatRuleSummary(rule),
            AccentBrush = isProtected
                ? new SolidColorBrush(Color.FromRgb(206, 147, 216))
                : new SolidColorBrush(Color.FromRgb(255, 213, 79)),
            Rule = rule
        };

        _ruleItems.Add(item);
        _draftRects.Clear();
        _editingRuleId = id;
        _highlightedRuleId = id;

        LoadParamsToControls(initialParams);
        UpdateDraftUi();
        UpdateRulesListUi();
        UpdateEditingHeaderUi();
        RefreshSelectionOverlay(includeLiveDrag: false);
        UpdatePreview();
    }

    private void BtnEditRule_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int id }) return;
        var item = _ruleItems.FirstOrDefault(r => r.Id == id);
        if (item is null) return;

        _editingRuleId = id;
        _highlightedRuleId = id;
        LoadParamsToControls(item.Rule.Params);
        UpdateEditingHeaderUi();
        RefreshRulesOverlay();
    }

    private void BtnHighlightRule_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int id }) return;
        _highlightedRuleId = _highlightedRuleId == id ? null : id;
        RefreshRulesOverlay();
    }

    private void BtnDeleteRule_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int id }) return;
        var item = _ruleItems.FirstOrDefault(r => r.Id == id);
        if (item is null) return;

        _ruleItems.Remove(item);
        if (_highlightedRuleId == id)
            _highlightedRuleId = null;

        if (_editingRuleId == id)
        {
            _editingRuleId = null;
            LoadParamsToControls(_globalParams);
        }

        UpdateRulesListUi();
        UpdateEditingHeaderUi();
        UpdatePreview();
    }

    private void BtnClearAllRules_Click(object sender, RoutedEventArgs e)
    {
        _ruleItems.Clear();
        _highlightedRuleId = null;
        if (_editingRuleId is not null)
        {
            _editingRuleId = null;
            LoadParamsToControls(_globalParams);
        }

        UpdateRulesListUi();
        UpdateEditingHeaderUi();
        UpdatePreview();
    }

    private void LoadParamsToControls(BgRemovalParams p)
    {
        _isLoadingControls = true;
        try
        {
            ChkRemovePureBlack.IsChecked = p.RemovePureBlack;
            TxtOuterTol.Text = p.OuterBgTolerance.ToString();
            ChkDecontaminateEdge.IsChecked = p.DecontaminateEdge;
            TxtStrength.Text = p.DecontaminateStrength.ToString();
            TxtColorTol.Text = p.ColorMatchTolerance.ToString();
            TxtEdgePasses.Text = p.EdgePasses.ToString();
            ChkDiagonalEdges.IsChecked = p.IncludeDiagonalEdges;
            TxtAlphaCut.Text = p.AlphaCutThreshold.ToString();
        }
        finally
        {
            _isLoadingControls = false;
        }

        UpdateDecontaminateControlsEnabled();
    }

    private void UpdateEditingHeaderUi()
    {
        var editingItem = _editingRuleId is int id
            ? _ruleItems.FirstOrDefault(r => r.Id == id)
            : null;

        if (editingItem is null)
        {
            TxtEditingTarget.Text = "參數調整：全域設定";
            TxtEditingTarget.Foreground = new SolidColorBrush(Color.FromRgb(230, 230, 230));
            ParamCardBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(51, 51, 55));
            BtnBackToGlobal.Visibility = Visibility.Collapsed;
        }
        else
        {
            TxtEditingTarget.Text = $"正在編輯：{editingItem.Title}";
            TxtEditingTarget.Foreground = new SolidColorBrush(Color.FromRgb(255, 213, 79));
            ParamCardBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(255, 179, 0));
            BtnBackToGlobal.Visibility = Visibility.Visible;
        }

        var normalBorder = new SolidColorBrush(Color.FromRgb(51, 51, 55));
        var activeBorder = new SolidColorBrush(Color.FromRgb(255, 179, 0));
        foreach (var item in _ruleItems)
            item.CardBorderBrush = item.Id == _editingRuleId ? activeBorder : normalBorder;
    }

    private void UpdateDraftUi()
    {
        bool hasDraft = _draftRects.Count > 0;
        TxtDraftInfo.Text = $"目前選取草稿：{_draftRects.Count} 個矩形框";
        BtnClearDraft.IsEnabled = hasDraft;
        BtnAddOverrideRule.IsEnabled = hasDraft;
        BtnAddProtectRule.IsEnabled = hasDraft;
    }

    private void UpdateRulesListUi()
    {
        bool hasRules = _ruleItems.Count > 0;
        TxtNoRulesHint.Visibility = hasRules ? Visibility.Collapsed : Visibility.Visible;
        BtnClearAllRules.IsEnabled = hasRules;
    }

    private static string FormatRuleSummary(LocalBgRule rule)
    {
        var p = rule.Params;
        if (rule.IsProtected && !p.DecontaminateEdge && p.OuterBgTolerance == 0)
            return p.RemovePureBlack ? "僅清除純黑 (0,0,0)，跳過外圍容差與去黑暈" : "完全保留選區原像素（不處理）";

        string blackPart = p.RemovePureBlack ? "純黑去背" : "保留純黑";
        string outerPart = p.OuterBgTolerance > 0 ? $"｜外容差 {p.OuterBgTolerance}" : "";
        string deconPart = p.DecontaminateEdge
            ? $"｜去暈 {p.DecontaminateStrength}%（容許 {p.ColorMatchTolerance}、{p.EdgePasses} 層{(p.IncludeDiagonalEdges ? "、含斜角" : "")}）"
            : "｜不去暈";
        string cutPart = p.AlphaCutThreshold > 0 ? $"｜裁切 <{p.AlphaCutThreshold}" : "";
        return $"{blackPart}{outerPart}{deconPart}{cutPart}";
    }

    #endregion

    #region 圖檔載入與預覽渲染

    private void BtnBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "圖片檔案 (*.png;*.bmp)|*.png;*.bmp|所有檔案 (*.*)|*.*"
        };

        if (dialog.ShowDialog() == true)
            LoadImageFile(dialog.FileName);
    }

    private void BtnReload_Click(object sender, RoutedEventArgs e)
    {
        string path = TxtImagePath.Text.Trim();
        if (!string.IsNullOrWhiteSpace(path))
            LoadImageFile(path);
    }

    private void UserControl_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void UserControl_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            LoadImageFile(files[0]);
    }

    private void LoadImageFile(string path)
    {
        if (!File.Exists(path))
        {
            SetStatus(false, $"找不到檔案：{path}");
            return;
        }

        _debounceTimer.Stop();
        _isLoadingControls = true;
        try
        {
            TxtImagePath.Text = path;
        }
        finally
        {
            _isLoadingControls = false;
        }

        CommitParamChangesAndPreview();
    }

    private void UpdateDecontaminateControlsEnabled()
    {
        bool deconEnabled = ChkDecontaminateEdge.IsChecked == true;
        TxtStrength.IsEnabled = deconEnabled;
        TxtColorTol.IsEnabled = deconEnabled;
        TxtEdgePasses.IsEnabled = deconEnabled;
        ChkDiagonalEdges.IsEnabled = deconEnabled;
    }

    private void CommitParamChangesAndPreview()
    {
        UpdateDecontaminateControlsEnabled();

        if (!TryReadCurrentParams(out var currentParams, out string paramErr))
        {
            _lastOptions = null;
            _lastResult = null;
            _lastOutputPngBytes = null;
            BtnExportPng.IsEnabled = false;
            ClearPreview();
            SetStatus(false, paramErr);
            return;
        }

        if (_editingRuleId is int editId)
        {
            var item = _ruleItems.FirstOrDefault(r => r.Id == editId);
            if (item is not null)
            {
                item.Rule = item.Rule with { Params = currentParams };
                item.Summary = FormatRuleSummary(item.Rule);
            }
            else
            {
                _editingRuleId = null;
                _globalParams = currentParams;
                UpdateEditingHeaderUi();
            }
        }
        else
        {
            _globalParams = currentParams;
        }

        UpdatePreview();
    }

    private void UpdatePreview()
    {
        UpdateDecontaminateControlsEnabled();

        if (!TryReadCellSize(out int cellW, out int cellH, out string cellErr))
        {
            _lastOptions = null;
            _lastResult = null;
            _lastOutputPngBytes = null;
            BtnExportPng.IsEnabled = false;
            ClearPreview();
            SetStatus(false, cellErr);
            return;
        }

        var rules = _ruleItems.Select(x => x.Rule).ToList();
        var opt = new BgRemovalOptions(cellW, cellH, _globalParams, rules);
        _lastOptions = opt;

        string path = TxtImagePath.Text.Trim();
        if (!File.Exists(path))
        {
            _lastResult = null;
            _lastOutputPngBytes = null;
            BtnExportPng.IsEnabled = false;
            ClearPreview();
            SetStatus(true, "請選擇或拖入要進行去背與去黑暈的圖檔（支援 .bmp / .png）。");
            return;
        }

        var result = SpriteBgRemoverService.Process(path, opt);
        _lastResult = result;
        SetStatus(result.IsValid, result.Message);

        if (result.IsValid && result.PreviewPngBytes is not null)
        {
            _lastOutputPngBytes = result.PreviewPngBytes;
            BtnExportPng.IsEnabled = true;
            ShowResultPreview(result);
        }
        else
        {
            _lastOutputPngBytes = null;
            BtnExportPng.IsEnabled = false;
            ClearPreview();
        }
    }

    private void ShowResultPreview(BgRemovalResult result)
    {
        var bmp = new BitmapImage();
        using (var ms = new MemoryStream(result.PreviewPngBytes!))
        {
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
        }
        bmp.Freeze();

        bool sizeChanged = _imgWidth != result.ImgWidth || _imgHeight != result.ImgHeight;
        _imgWidth = result.ImgWidth;
        _imgHeight = result.ImgHeight;

        PreviewImage.Source = bmp;
        PreviewStage.Width = _imgWidth;
        PreviewStage.Height = _imgHeight;
        GridOverlay.Width = _imgWidth;
        GridOverlay.Height = _imgHeight;
        RulesOverlay.Width = _imgWidth;
        RulesOverlay.Height = _imgHeight;
        SelectionOverlay.Width = _imgWidth;
        SelectionOverlay.Height = _imgHeight;

        TxtEmptyHint.Visibility = Visibility.Collapsed;
        TxtImgInfo.Text = $"{_imgWidth}×{_imgHeight} px";

        if (sizeChanged && (_draftRects.Count > 0 || _ruleItems.Count > 0))
        {
            _draftRects.Clear();
            _ruleItems.Clear();
            _editingRuleId = null;
            _highlightedRuleId = null;
            LoadParamsToControls(_globalParams);
            UpdateDraftUi();
            UpdateRulesListUi();
            UpdateEditingHeaderUi();
        }

        RefreshGridOverlay();
        RefreshRulesOverlay();
        RefreshSelectionOverlay(includeLiveDrag: false);
        ApplyZoom();
    }

    private void RefreshGridOverlay()
    {
        GridOverlay.Children.Clear();
        if (ChkShowGrid.IsChecked != true || _lastResult is not { IsValid: true } res || _lastOptions is not { } opt)
            return;

        if (opt.CellWidth < 8 || opt.CellHeight < 8)
            return;

        double stroke = GetOverlayStroke();
        var brush = new SolidColorBrush(Color.FromArgb(140, 0, 200, 83));
        double totalW = res.Columns * res.UsedCellWidth;
        double totalH = res.Rows * res.UsedCellHeight;

        for (int c = 0; c <= res.Columns; c++)
        {
            double x = c * res.UsedCellWidth;
            GridOverlay.Children.Add(new System.Windows.Shapes.Line
            {
                X1 = x, Y1 = 0,
                X2 = x, Y2 = totalH,
                Stroke = brush,
                StrokeThickness = stroke
            });
        }

        for (int r = 0; r <= res.Rows; r++)
        {
            double y = r * res.UsedCellHeight;
            GridOverlay.Children.Add(new System.Windows.Shapes.Line
            {
                X1 = 0, Y1 = y,
                X2 = totalW, Y2 = y,
                Stroke = brush,
                StrokeThickness = stroke
            });
        }
    }

    private void RefreshRulesOverlay()
    {
        RulesOverlay.Children.Clear();
        if (_imgWidth <= 0 || _imgHeight <= 0) return;

        double stroke = GetOverlayStroke();
        foreach (var item in _ruleItems)
        {
            bool highlighted = _highlightedRuleId == item.Id || _editingRuleId == item.Id;
            Color strokeColor = item.Rule.IsProtected
                ? Color.FromArgb((byte)(highlighted ? 245 : 170), 186, 104, 200)
                : Color.FromArgb((byte)(highlighted ? 245 : 170), 255, 193, 7);
            Color fillColor = item.Rule.IsProtected
                ? Color.FromArgb((byte)(highlighted ? 50 : 20), 186, 104, 200)
                : Color.FromArgb((byte)(highlighted ? 50 : 20), 255, 193, 7);

            var borderBrush = new SolidColorBrush(strokeColor);
            var fillBrush = new SolidColorBrush(fillColor);

            foreach (var rect in item.Rule.Rects)
            {
                var box = new Border
                {
                    Width = rect.Width,
                    Height = rect.Height,
                    BorderBrush = borderBrush,
                    Background = fillBrush,
                    BorderThickness = new Thickness(stroke)
                };
                Canvas.SetLeft(box, rect.X);
                Canvas.SetTop(box, rect.Y);
                RulesOverlay.Children.Add(box);
            }
        }
    }

    private void RefreshSelectionOverlay(bool includeLiveDrag)
    {
        SelectionOverlay.Children.Clear();
        if (_imgWidth <= 0 || _imgHeight <= 0) return;

        double stroke = GetOverlayStroke();
        var draftBorder = new SolidColorBrush(Color.FromArgb(240, 0, 229, 255));
        var draftFill = new SolidColorBrush(Color.FromArgb(45, 0, 229, 255));

        if (!includeLiveDrag || _selAdditive)
        {
            foreach (var rect in _draftRects)
            {
                var box = new Border
                {
                    Width = rect.Width,
                    Height = rect.Height,
                    BorderBrush = draftBorder,
                    Background = draftFill,
                    BorderThickness = new Thickness(stroke)
                };
                Canvas.SetLeft(box, rect.X);
                Canvas.SetTop(box, rect.Y);
                SelectionOverlay.Children.Add(box);
            }
        }

        if (includeLiveDrag)
        {
            var live = BuildPixelRect(_selStartStage, _selCurrentStage);
            if (live.Width > 0 && live.Height > 0)
            {
                var liveBox = new Border
                {
                    Width = live.Width,
                    Height = live.Height,
                    BorderBrush = new SolidColorBrush(Color.FromArgb(255, 128, 216, 255)),
                    Background = new SolidColorBrush(Color.FromArgb(60, 0, 229, 255)),
                    BorderThickness = new Thickness(stroke)
                };
                Canvas.SetLeft(liveBox, live.X);
                Canvas.SetTop(liveBox, live.Y);
                SelectionOverlay.Children.Add(liveBox);
            }
        }
    }

    private bool TryReadCellSize(out int cellW, out int cellH, out string error)
    {
        cellW = 0;
        cellH = 0;

        if (!int.TryParse(TxtCellW.Text, out cellW) || cellW < 0 ||
            !int.TryParse(TxtCellH.Text, out cellH) || cellH < 0)
        {
            error = "分格寬高請輸入 0 或正整數。";
            return false;
        }

        if ((cellW == 0) != (cellH == 0))
        {
            error = "分格寬與高請同時填 0（整張處理）或同時填入大於 0 的數字。";
            return false;
        }

        if (cellW > 0 && (cellW < 4 || cellH < 4))
        {
            error = "分格寬高最小為 4 px（填 0 代表整張直接處理）。";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private bool TryReadCurrentParams(out BgRemovalParams p, out string error)
    {
        p = null!;
        if (!int.TryParse(TxtOuterTol.Text, out int outerTol) || outerTol < 0 || outerTol > 30 ||
            !int.TryParse(TxtStrength.Text, out int strength) || strength < 0 || strength > 100 ||
            !int.TryParse(TxtColorTol.Text, out int colorTol) || colorTol < 0 || colorTol > 120 ||
            !int.TryParse(TxtEdgePasses.Text, out int passes) || passes < 1 || passes > 4 ||
            !int.TryParse(TxtAlphaCut.Text, out int alphaCut) || alphaCut < 0 || alphaCut > 64)
        {
            error = "請輸入有效的參數範圍：外容差 0～30、強度 0～100、色線容許 0～120、層數 1～4、殘影裁切 0～64。";
            return false;
        }

        p = new BgRemovalParams(
            RemovePureBlack: ChkRemovePureBlack.IsChecked == true,
            OuterBgTolerance: outerTol,
            DecontaminateEdge: ChkDecontaminateEdge.IsChecked == true,
            DecontaminateStrength: strength,
            ColorMatchTolerance: colorTol,
            EdgePasses: passes,
            IncludeDiagonalEdges: ChkDiagonalEdges.IsChecked == true,
            AlphaCutThreshold: alphaCut);
        error = string.Empty;
        return true;
    }

    private void ClearPreview()
    {
        PreviewImage.Source = null;
        _imgWidth = 0;
        _imgHeight = 0;
        PreviewStage.Width = double.NaN;
        PreviewStage.Height = double.NaN;
        PreviewStage.LayoutTransform = Transform.Identity;
        GridOverlay.Children.Clear();
        RulesOverlay.Children.Clear();
        SelectionOverlay.Children.Clear();
        TxtEmptyHint.Visibility = Visibility.Visible;
        TxtImgInfo.Text = string.Empty;
        TxtZoom.Text = "—";
    }

    private void SetStatus(bool isOk, string message)
    {
        StatusBanner.Background = isOk
            ? new SolidColorBrush(Color.FromRgb(27, 58, 36))
            : new SolidColorBrush(Color.FromRgb(62, 26, 30));

        TxtStatus.Foreground = isOk
            ? new SolidColorBrush(Color.FromRgb(129, 199, 132))
            : new SolidColorBrush(Color.FromRgb(255, 138, 128));

        TxtStatus.Text = message;
    }

    private void BtnExportPng_Click(object sender, RoutedEventArgs e)
    {
        if (_lastOutputPngBytes is null || _lastOutputPngBytes.Length == 0)
            return;

        string srcPath = TxtImagePath.Text.Trim();
        string defaultDir = File.Exists(srcPath) ? (Path.GetDirectoryName(srcPath) ?? "") : "";
        string defaultName = File.Exists(srcPath)
            ? Path.GetFileNameWithoutExtension(srcPath) + "_nobg.png"
            : "nobg.png";

        var dialog = new SaveFileDialog
        {
            InitialDirectory = defaultDir,
            FileName = defaultName,
            Filter = "PNG 圖片 (*.png)|*.png"
        };

        if (dialog.ShowDialog() == true)
        {
            File.WriteAllBytes(dialog.FileName, _lastOutputPngBytes);
            SetStatus(true, $"已匯出去背 PNG：{dialog.FileName}");
        }
    }

    #endregion
}