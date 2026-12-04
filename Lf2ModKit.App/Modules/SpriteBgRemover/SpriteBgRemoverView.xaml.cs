using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Lf2ModKit.App.Common;
using Lf2ModKit.App.Controls;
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
    private readonly DebounceDispatcher _debounce = new();
    private readonly ObservableCollection<RuleViewItem> _ruleItems = new();
    private readonly List<PixelRect> _draftRects = new();

    private readonly Grid _overlayContainer = new() { IsHitTestVisible = false };
    private readonly Canvas _gridOverlay = new() { IsHitTestVisible = false };
    private readonly Canvas _rulesOverlay = new() { IsHitTestVisible = false };
    private readonly Canvas _selectionOverlay = new() { IsHitTestVisible = false };

    private bool _isLoadingControls;
    private BgRemovalParams _globalParams = new();
    private int _nextRuleId = 1;
    private int? _editingRuleId;
    private int? _highlightedRuleId;

    private int _imgWidth;
    private int _imgHeight;

    private bool _isSelecting;
    private bool _selAdditive;
    private Point _selStartScreen;
    private Point _selStartStage;
    private Point _selCurrentStage;

    private BgRemovalOptions? _lastOptions;
    private BgRemovalResult? _lastResult;
    private byte[]? _lastOutputPngBytes;
    private string? _lastSavedPngPath;

    public SpriteBgRemoverView()
    {
        InitializeComponent();
        RulesItemsControl.ItemsSource = _ruleItems;

        _overlayContainer.Children.Add(_gridOverlay);
        _overlayContainer.Children.Add(_rulesOverlay);
        _overlayContainer.Children.Add(_selectionOverlay);
        PreviewViewport.OverlayContent = _overlayContainer;

        _isInitialized = true;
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
        _debounce.Cancel();
        CommitParamChangesAndPreview();
    }

    private void TextBox_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_isInitialized || _isLoadingControls) return;
        _debounce.Debounce(CommitParamChangesAndPreview);
    }

    private void NumericParam_ValueChanged(object sender, RoutedPropertyChangedEventArgs<int> e)
    {
        if (!_isInitialized || _isLoadingControls) return;
        _debounce.Debounce(CommitParamChangesAndPreview);
    }

    private void CheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _isLoadingControls) return;
        _debounce.Cancel();
        CommitParamChangesAndPreview();
    }

    private void ChkShowGrid_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        RefreshGridOverlay();
    }

    #endregion

    #region 縮放與右鍵框選

    private void BtnZoom2x_Click(object sender, RoutedEventArgs e) => PreviewViewport.SetZoom(2.0);
    private void BtnZoom4x_Click(object sender, RoutedEventArgs e) => PreviewViewport.SetZoom(4.0);
    private void BtnZoom8x_Click(object sender, RoutedEventArgs e) => PreviewViewport.SetZoom(8.0);

    private void PreviewViewport_ZoomChanged(object? sender, double scale)
    {
        double stroke = GetOverlayStroke();
        UpdateShapeStroke(_gridOverlay, stroke);
        UpdateBorderStroke(_rulesOverlay, stroke);
        UpdateBorderStroke(_selectionOverlay, stroke);
    }

    private void PreviewViewport_StageRightButtonDown(object? sender, ViewportMouseEventArgs e)
    {
        if (_imgWidth <= 0 || _imgHeight <= 0)
            return;

        _isSelecting = true;
        PreviewViewport.AllowLeftButtonPan = false;
        _selAdditive = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        _selStartScreen = e.MouseArgs.GetPosition(PreviewViewport);
        _selStartStage = ClampToImage(e.StagePosition);
        _selCurrentStage = _selStartStage;

        PreviewViewport.SetViewportCursor(Cursors.Cross);
        PreviewViewport.CaptureViewportMouse();
        RefreshSelectionOverlay(includeLiveDrag: true);
        e.Handled = true;
    }

    private void PreviewViewport_StageMouseMove(object? sender, ViewportMouseEventArgs e)
    {
        if (!_isSelecting)
            return;

        _selCurrentStage = ClampToImage(e.StagePosition);
        RefreshSelectionOverlay(includeLiveDrag: true);
    }

    private void PreviewViewport_StageRightButtonUp(object? sender, ViewportMouseEventArgs e)
    {
        if (!_isSelecting)
            return;

        Point endScreen = e.MouseArgs.GetPosition(PreviewViewport);
        _selCurrentStage = ClampToImage(e.StagePosition);
        bool dragged = Math.Abs(endScreen.X - _selStartScreen.X) >= 3.0 ||
                       Math.Abs(endScreen.Y - _selStartScreen.Y) >= 3.0;

        EndSelection(commitRect: dragged);
        e.Handled = true;
    }

    private void PreviewViewport_StageMouseCaptureLost(object? sender, EventArgs e)
    {
        if (_isSelecting)
            EndSelection(commitRect: false);
    }

    private void EndSelection(bool commitRect)
    {
        _isSelecting = false;
        PreviewViewport.AllowLeftButtonPan = true;
        PreviewViewport.SetViewportCursor(null);
        PreviewViewport.ReleaseViewportMouseCapture();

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

    private double GetOverlayStroke() => Math.Clamp(1.0 / Math.Max(0.1, PreviewViewport.Zoom), 0.15, 2.0);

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
            NumOuterTol.Value = p.OuterBgTolerance;
            ChkDecontaminateEdge.IsChecked = p.DecontaminateEdge;
            NumStrength.Value = p.DecontaminateStrength;
            NumColorTol.Value = p.ColorMatchTolerance;
            NumEdgePasses.Value = p.EdgePasses;
            ChkDiagonalEdges.IsChecked = p.IncludeDiagonalEdges;
            NumAlphaCut.Value = p.AlphaCutThreshold;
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

    private void UserControl_DragOver(object sender, DragEventArgs e) =>
        FileDropHelper.HandleDragOver(e, allowFiles: true, allowDirectories: false, ".png", ".bmp");

    private void UserControl_Drop(object sender, DragEventArgs e)
    {
        if (FileDropHelper.TryGetDroppedFile(e, out string filePath, ".png", ".bmp"))
        {
            e.Handled = true;
            LoadImageFile(filePath);
        }
    }

    private void LoadImageFile(string path)
    {
        if (!File.Exists(path))
        {
            SetStatus(false, $"找不到檔案：{path}");
            return;
        }

        if (!string.Equals(PreviewViewport.Tag as string, path, StringComparison.OrdinalIgnoreCase))
        {
            PreviewViewport.Tag = path;
            PreviewViewport.IsFitToView = true;
        }

        _debounce.Cancel();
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
        NumStrength.IsEnabled = deconEnabled;
        NumColorTol.IsEnabled = deconEnabled;
        NumEdgePasses.IsEnabled = deconEnabled;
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

        if (!string.Equals(PreviewViewport.Tag as string, path, StringComparison.OrdinalIgnoreCase))
        {
            PreviewViewport.Tag = path;
            PreviewViewport.IsFitToView = true;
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
        var bmp = ImageLoadHelper.LoadFromBytes(result.PreviewPngBytes!);
        if (bmp is null)
        {
            ClearPreview();
            return;
        }

        bool sizeChanged = _imgWidth != result.ImgWidth || _imgHeight != result.ImgHeight;
        _imgWidth = result.ImgWidth;
        _imgHeight = result.ImgHeight;

        PreviewViewport.Source = bmp;
        _gridOverlay.Width = _imgWidth;
        _gridOverlay.Height = _imgHeight;
        _rulesOverlay.Width = _imgWidth;
        _rulesOverlay.Height = _imgHeight;
        _selectionOverlay.Width = _imgWidth;
        _selectionOverlay.Height = _imgHeight;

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
    }

    private void RefreshGridOverlay()
    {
        _gridOverlay.Children.Clear();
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
            _gridOverlay.Children.Add(new System.Windows.Shapes.Line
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
            _gridOverlay.Children.Add(new System.Windows.Shapes.Line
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
        _rulesOverlay.Children.Clear();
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
                _rulesOverlay.Children.Add(box);
            }
        }
    }

    private void RefreshSelectionOverlay(bool includeLiveDrag)
    {
        _selectionOverlay.Children.Clear();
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
                _selectionOverlay.Children.Add(box);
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
                _selectionOverlay.Children.Add(liveBox);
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
        int outerTol = NumOuterTol.Value;
        int strength = NumStrength.Value;
        int colorTol = NumColorTol.Value;
        int passes = NumEdgePasses.Value;
        int alphaCut = NumAlphaCut.Value;

        if (outerTol < 0 || outerTol > 30 ||
            strength < 0 || strength > 100 ||
            colorTol < 0 || colorTol > 120 ||
            passes < 1 || passes > 4 ||
            alphaCut < 0 || alphaCut > 64)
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
        PreviewViewport.Source = null;
        _imgWidth = 0;
        _imgHeight = 0;
        _gridOverlay.Children.Clear();
        _rulesOverlay.Children.Clear();
        _selectionOverlay.Children.Clear();
        TxtImgInfo.Text = string.Empty;
    }

    private void SetStatus(bool isOk, string message) =>
        StatusBannerHelper.SetStatus(
            StatusBanner,
            TxtStatus,
            isOk ? StatusLevel.Success : StatusLevel.Error,
            message);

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
            try
            {
                File.WriteAllBytes(dialog.FileName, _lastOutputPngBytes);
                _lastSavedPngPath = dialog.FileName;
                BtnOpenOutputFolder.IsEnabled = true;
                SaveFeedbackHelper.ShowSavedFeedback(BtnExportPng);
                SetStatus(true, $"已匯出去背 PNG：{dialog.FileName}");
            }
            catch (Exception ex)
            {
                SetStatus(false, $"匯出失敗：{ex.Message}");
            }
        }
    }

    private void BtnOpenOutputFolder_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastSavedPngPath) ||
            !SaveFeedbackHelper.OpenOutputLocation(_lastSavedPngPath, selectFile: true))
        {
            SetStatus(false, "找不到最近一次匯出的檔案位置。");
        }
    }

    #endregion
}