using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Lf2ModKit.App.Common;
using Lf2ModKit.Core.ModAnalyzer;
using Microsoft.Win32;
using System.Threading;

namespace Lf2ModKit.App.Modules.ModAnalyzer;

public partial class ModAnalyzerView : UserControl
{
    private enum ViewPage
    {
        Welcome,
        Catalog,
        ObjectGraph,
        FileAudit
    }

    private sealed record NavHistoryEntry(ViewPage Page, int? ObjectId, string? AssetFullPath);

    private static readonly Brush BrushNormalBorder = CreateFrozenBrush(0x3E, 0x3E, 0x46);
    private static readonly Brush BrushMainNodeBorder = CreateFrozenBrush(0x5A, 0x8D, 0xEE);
    private static readonly Brush BrushWarnBorder = CreateFrozenBrush(0xE5, 0xA9, 0x3B);
    private static readonly Brush BrushErrorBorder = CreateFrozenBrush(0xE5, 0x48, 0x4D);
    private static readonly Brush BrushWarnBadgeBg = CreateFrozenBrush(0x5A, 0x43, 0x15);
    private static readonly Brush BrushErrorBadgeBg = CreateFrozenBrush(0x63, 0x20, 0x24);
    private static readonly Brush BrushOkBadgeBg = CreateFrozenBrush(0x1E, 0x42, 0x29);

    private static readonly Brush BrushNodeCardBg = CreateFrozenBrush(0x23, 0x23, 0x2A);
    private static readonly Brush BrushMainNodeCardBg = CreateFrozenBrush(0x28, 0x2D, 0x3A);
    private static readonly Brush BrushAssetNodeCardBg = CreateFrozenBrush(0x25, 0x21, 0x30);
    private static readonly Brush BrushAssetNodeBorder = CreateFrozenBrush(0x7B, 0x61, 0xA8);
    private static readonly Brush BrushPngBorder = CreateFrozenBrush(0x38, 0xBD, 0xF8);
    private static readonly Brush BrushPngBg = CreateFrozenBrush(0x19, 0x26, 0x33);
    private static readonly Brush BrushJsonBorder = CreateFrozenBrush(0xC0, 0x84, 0xFC);
    private static readonly Brush BrushJsonBg = CreateFrozenBrush(0x26, 0x1D, 0x34);
    private static readonly Brush BrushAudioBorder = CreateFrozenBrush(0x34, 0xD3, 0x99);
    private static readonly Brush BrushAudioBg = CreateFrozenBrush(0x18, 0x2B, 0x24);
    private static readonly Brush BrushStageNodeBorder = CreateFrozenBrush(0x4E, 0x9A, 0x6E);

    private static readonly Brush BrushEdgeOutgoing = CreateFrozenBrush(0x5C, 0xA8, 0xE6);
    private static readonly Brush BrushEdgeIncoming = CreateFrozenBrush(0x6A, 0xB8, 0x7A);
    private static readonly Brush BrushEdgeAsset = CreateFrozenBrush(0x9D, 0x84, 0xD6);

    private readonly DebounceDispatcher _catalogSearchDebounce = new(160);
    private readonly DebounceDispatcher _auditSearchDebounce = new(160);
    private readonly Stack<NavHistoryEntry> _navHistory = new();

    private readonly CanvasPanZoomController _objGraphPanZoom;
    private readonly CanvasPanZoomController _fileGraphPanZoom;
    private readonly HoverAnimController _hoverAnimator;
    private readonly CanvasPanZoomController _renameGraphPanZoom;
    private ModRenamePlan? _currentRenamePlan;
    private string? _expandedRenameGroupKey;

    private bool _isInitialized;
    private ViewPage _currentPage = ViewPage.Welcome;
    private ModScanReport? _report;

    private List<CatalogCardVm> _allCatalogCards = new();
    private Dictionary<int, BitmapImage?> _thumbByObjectId = new();
    private Dictionary<int, ModObjectSummary> _objectById = new();
    private Dictionary<string, ModObjectSummary> _objectByTxtPath = new(StringComparer.OrdinalIgnoreCase);

    private List<AuditFileRowVm> _allAuditRows = new();
    private ModObjectSummary? _currentGraphObject;
    private ModObjectSummary? _overlayTargetObject;
    private AuditFileRowVm? _currentAuditFile;

    private bool _exportModeIsAll;
    private List<int> _exportTargetIndices = new();
    private string? _lastExportDir;

    public ModAnalyzerView()
    {
        InitializeComponent();
        _objGraphPanZoom = new CanvasPanZoomController(ObjGraphViewport, ObjGraphCanvas);
        _fileGraphPanZoom = new CanvasPanZoomController(FileGraphViewport, FileGraphCanvas);
        _renameGraphPanZoom = new CanvasPanZoomController(RenameGraphViewport, RenameGraphCanvas);
        _hoverAnimator = new HoverAnimController(Dispatcher);

        _isInitialized = true;
        SwitchPage(ViewPage.Welcome, pushHistory: false);
        RefreshBaselineUiState();

        Unloaded += (_, _) =>
        {
            _catalogSearchDebounce.Cancel();
            _auditSearchDebounce.Cancel();
            _hoverAnimator.StopAll();
        };
    }

    // === 拖放與資料夾匯入 ===

    private void Root_DragOver(object sender, DragEventArgs e)
    {
        FileDropHelper.HandleDragOver(e, allowFiles: true, allowDirectories: true, ".txt");
    }

    private async void Root_Drop(object sender, DragEventArgs e)
    {
        if (FileDropHelper.TryGetDroppedPath(e, out string path, out _, allowFiles: true, allowDirectories: true, ".txt"))
            await RunScanAsync(path);
    }

    private async void BtnSelectFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "選擇 LF2R 的 app 或 _res_data 資料夾"
        };

        if (_report != null && Directory.Exists(_report.AppRootDir))
            dlg.InitialDirectory = _report.AppRootDir;

        if (dlg.ShowDialog() == true)
            await RunScanAsync(dlg.FolderName);
    }

    private async void BtnRescan_Click(object sender, RoutedEventArgs e)
    {
        if (_report != null && Directory.Exists(_report.AppRootDir))
            await RunScanAsync(_report.AppRootDir, keepPage: true);
    }

    private async Task RunScanAsync(string targetPath, bool keepPage = false)
    {
        int? prevObjId = keepPage ? _currentGraphObject?.Id : null;
        string? prevAssetPath = keepPage ? _currentAuditFile?.Item.FullPath : null;
        ViewPage prevPage = keepPage ? _currentPage : ViewPage.Catalog;

        SetLoading(true, "正在掃描 _data.txt、關卡、背景與依賴圖譜...");
        try
        {
            var progress = new Progress<string>(msg => TxtLoadingMessage.Text = msg);
            ModScanReport report = await Task.Run(() => ModAnalyzerService.AnalyzeFolder(targetPath, progress));
            ApplyReport(report, prevPage, prevObjId, prevAssetPath);
        }
        catch (Exception ex)
        {
            SetStatusError($"掃描失敗：{ex.Message}");
        }
        finally
        {
            SetLoading(false);
        }
    }

    private void ApplyReport(ModScanReport report, ViewPage targetPage, int? targetObjId, string? targetAssetPath)
    {
        _report = report;
        _hoverAnimator.ClearCache();

        if (!report.IsValid)
        {
            SetStatusWarning(report.Message);
            return;
        }

        _objectById = new Dictionary<int, ModObjectSummary>();
        _objectByTxtPath = new Dictionary<string, ModObjectSummary>(StringComparer.OrdinalIgnoreCase);
        _thumbByObjectId = new Dictionary<int, BitmapImage?>();

        foreach (var obj in report.Objects)
        {
            _objectById.TryAdd(obj.Id, obj);
            if (!string.IsNullOrWhiteSpace(obj.ResolvedTxtPath))
                _objectByTxtPath.TryAdd(obj.ResolvedTxtPath, obj);
            _thumbByObjectId.TryAdd(obj.Id, LoadThumbnail(obj.ThumbnailBytes));
        }

        bool isMulti = ChkCatalogMultiSelect.IsChecked == true;
        _allCatalogCards = report.Objects
            .Select(o => new CatalogCardVm(o, _thumbByObjectId.GetValueOrDefault(o.Id), isMulti))
            .ToList();

        _allAuditRows = report.AllAssets
            .Select(a => new AuditFileRowVm(a))
            .ToList();

        TxtHeaderSummary.Text = $"{report.AppRootDir}  ｜  {report.Message}";
        RbAuditOrphans.Content = $"只看孤兒 ({report.OrphanCount})";

        ApplyCatalogFilter();
        UpdateCatalogSelectedCount();
        ApplyAuditFilter();
        RefreshWhitelistGrid();
        RefreshBaselineUiState();

        if (!targetPage.Equals(ViewPage.Welcome) && targetPage == ViewPage.ObjectGraph && targetObjId.HasValue && _objectById.TryGetValue(targetObjId.Value, out var matchedObj))
        {
            OpenObjectGraph(matchedObj, pushHistory: false);
        }
        else if (targetPage == ViewPage.FileAudit)
        {
            OpenFileAudit(targetAssetPath, pushHistory: false);
        }
        else
        {
            _navHistory.Clear();
            SwitchPage(ViewPage.Catalog, pushHistory: false);
        }

        if (report.TotalErrorCount > 0 || report.TotalNameMismatchCount > 0)
            SetStatusWarning(report.Message);
        else
            SetStatusSuccess(report.Message);
    }

    // === 頁面與導航管理 ===

    private void SwitchPage(ViewPage page, bool pushHistory)
    {
        _hoverAnimator.StopAll();
        if (pushHistory && _currentPage != ViewPage.Welcome)
        {
            _navHistory.Push(new NavHistoryEntry(
                _currentPage,
                _currentPage == ViewPage.ObjectGraph ? _currentGraphObject?.Id : null,
                _currentPage == ViewPage.FileAudit ? _currentAuditFile?.Item.FullPath : null));
        }

        _currentPage = page;
        PanelTopBar.Visibility = page == ViewPage.Welcome ? Visibility.Collapsed : Visibility.Visible;
        PanelWelcome.Visibility = page == ViewPage.Welcome ? Visibility.Visible : Visibility.Collapsed;
        PanelCatalog.Visibility = page == ViewPage.Catalog ? Visibility.Visible : Visibility.Collapsed;
        PanelObjectGraph.Visibility = page == ViewPage.ObjectGraph ? Visibility.Visible : Visibility.Collapsed;
        PanelFileAudit.Visibility = page == ViewPage.FileAudit ? Visibility.Visible : Visibility.Collapsed;

        BtnBackCatalog.Visibility = page is ViewPage.ObjectGraph or ViewPage.FileAudit ? Visibility.Visible : Visibility.Collapsed;
        BtnNavBack.Visibility = _navHistory.Count > 0 && page != ViewPage.Catalog ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BtnBackCatalog_Click(object sender, RoutedEventArgs e)
    {
        _navHistory.Clear();
        SwitchPage(ViewPage.Catalog, pushHistory: false);
    }

    private void BtnNavBack_Click(object sender, RoutedEventArgs e)
    {
        if (_navHistory.Count == 0)
        {
            SwitchPage(ViewPage.Catalog, pushHistory: false);
            return;
        }

        var prev = _navHistory.Pop();
        if (prev.Page == ViewPage.ObjectGraph && prev.ObjectId.HasValue && _objectById.TryGetValue(prev.ObjectId.Value, out var obj))
        {
            OpenObjectGraph(obj, pushHistory: false);
        }
        else if (prev.Page == ViewPage.FileAudit)
        {
            OpenFileAudit(prev.AssetFullPath, pushHistory: false);
        }
        else
        {
            SwitchPage(ViewPage.Catalog, pushHistory: false);
        }
    }

    private void BtnGoFileAudit_Click(object sender, RoutedEventArgs e)
    {
        OpenFileAudit(null, pushHistory: _currentPage != ViewPage.FileAudit);
    }

    // === 1. 方形卡片圖鑑頁 ===

    private void TxtCatalogSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isInitialized) return;
        _catalogSearchDebounce.Debounce(ApplyCatalogFilter);
    }

    private void CatalogFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        ApplyCatalogFilter();
    }

    private void ApplyCatalogFilter()
    {
        string keyword = TxtCatalogSearch.Text.Trim();
        string typeTag = (CmbCatalogType.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";
        bool onlyIssues = ChkCatalogOnlyIssues.IsChecked == true;
        bool onlyModChanged = ChkCatalogOnlyModChanged.IsEnabled && ChkCatalogOnlyModChanged.IsChecked == true;

        IEnumerable<CatalogCardVm> query = _allCatalogCards;

        if (typeTag == "0")
            query = query.Where(c => c.Summary.TypeCode == 0);
        else if (typeTag == "weapon")
            query = query.Where(c => c.Summary.TypeCode is 1 or 2 or 4 or 6);
        else if (typeTag == "3")
            query = query.Where(c => c.Summary.TypeCode == 3);
        else if (typeTag == "5")
            query = query.Where(c => c.Summary.TypeCode is not (0 or 1 or 2 or 3 or 4 or 6));

        if (onlyIssues)
            query = query.Where(c => c.Summary.HasIssues);
        if (onlyModChanged)
            query = query.Where(c => c.Summary.IsModChangedOrAdded);

        if (!string.IsNullOrEmpty(keyword))
        {
            query = query.Where(c =>
                c.Summary.Id.ToString().Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                c.Summary.ObjectName.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                c.Summary.DataFileStem.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                c.Summary.FileRef.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        }

        ItemsCatalog.ItemsSource = query.ToList();
    }

    private void ChkCatalogMultiSelect_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        bool multi = ChkCatalogMultiSelect.IsChecked == true;
        foreach (var card in _allCatalogCards)
            card.IsMultiSelectMode = multi;

        BtnExportSelectedCatalog.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        UpdateCatalogSelectedCount();
    }

    private void CatalogCardCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        UpdateCatalogSelectedCount();
    }

    private void UpdateCatalogSelectedCount()
    {
        int count = _allCatalogCards.Count(c => c.IsSelected);
        BtnExportSelectedCatalog.Content = $"匯出已選 ({count})...";
    }

    private void CatalogCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: CatalogCardVm card })
            return;

        if (ChkCatalogMultiSelect.IsChecked == true)
        {
            card.IsSelected = !card.IsSelected;
            UpdateCatalogSelectedCount();
            return;
        }

        OpenObjectGraph(card.Summary, pushHistory: true);
    }

    private void CatalogIssueBadge_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: CatalogCardVm card })
            ShowIssuesOverlay(card.Summary);
    }

    private void CatalogCard_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: CatalogCardVm card })
            return;

        // 角色維持頭像／站立不動；氣功與道具等非角色物件懸停時播放動作序列
        if (card.Summary.TypeCode == 0 || !card.Summary.FileExists || string.IsNullOrWhiteSpace(card.Summary.ResolvedTxtPath))
            return;

        _hoverAnimator.RequestPlay(
            targetKey: card,
            txtPath: card.Summary.ResolvedTxtPath,
            actionId: null,
            applyFrame: img => card.SetActiveThumbnail(img),
            restoreStatic: () => card.ResetThumbnail());
    }

    private void CatalogCard_MouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CatalogCardVm card })
            _hoverAnimator.StopIfTarget(card);
    }

    // === 2. 物件關聯節點圖（畫布渲染） ===

    private void OpenObjectGraph(ModObjectSummary obj, bool pushHistory)
    {
        _currentGraphObject = obj;
        SwitchPage(ViewPage.ObjectGraph, pushHistory);

        TxtGraphObjectTitle.Text = $"[{obj.Id}] {obj.ObjectName}  ({obj.DataFileStem}.txt)";
        UpdateGraphIssueButton(obj);
        RenderObjectGraph();
    }

    private void UpdateGraphIssueButton(ModObjectSummary obj)
    {
        if (obj.ErrorCount > 0)
        {
            BtnGraphIssueBadge.Content = $"錯誤 {obj.ErrorCount}" + (obj.WarningCount + obj.NameMismatchCount > 0 ? $" · 警 {obj.WarningCount + obj.NameMismatchCount}" : string.Empty);
            BtnGraphIssueBadge.Background = BrushErrorBadgeBg;
            BtnGraphIssueBadge.BorderBrush = BrushErrorBorder;
        }
        else if (obj.WarningCount > 0 || obj.NameMismatchCount > 0)
        {
            BtnGraphIssueBadge.Content = $"警告 / 名稱 {obj.WarningCount + obj.NameMismatchCount}";
            BtnGraphIssueBadge.Background = BrushWarnBadgeBg;
            BtnGraphIssueBadge.BorderBrush = BrushWarnBorder;
        }
        else
        {
            BtnGraphIssueBadge.Content = "健檢正常";
            BtnGraphIssueBadge.Background = BrushOkBadgeBg;
            BtnGraphIssueBadge.BorderBrush = BrushStageNodeBorder;
        }
    }

    private void BtnGraphIssueBadge_Click(object sender, RoutedEventArgs e)
    {
        if (_currentGraphObject != null)
            ShowIssuesOverlay(_currentGraphObject);
    }

    private void ChkShowAssetNodes_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _currentGraphObject == null) return;
        RenderObjectGraph();
    }

    private void BtnGraphFit_Click(object sender, RoutedEventArgs e)
    {
        _objGraphPanZoom.FitContent();
    }

    private void BtnGraphOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_currentGraphObject?.ResolvedTxtPath != null && File.Exists(_currentGraphObject.ResolvedTxtPath))
            SaveFeedbackHelper.OpenOutputLocation(_currentGraphObject.ResolvedTxtPath, selectFile: true);
    }

    private void RenderObjectGraph()
    {
        ObjGraphCanvas.Children.Clear();
        if (_currentGraphObject == null || _report == null) return;

        var centerObj = _currentGraphObject;
        bool showAssets = ChkShowAssetNodes.IsChecked == true;

        const double mainW = 204;
        const double mainH = 108;
        const double sideNodeW = 216;
        const double sideNodeH = 62;
        const double assetNodeW = 198;
        const double assetNodeH = 46;
        const double gapY = 14;
        const double gapX = 78;

        // 1. 準備反向節點（左側，排除自己對自己的自循環；預設隱藏關卡引用，勾選才顯示）
        bool showStages = ChkShowStageNodes.IsChecked == true;
        var incomingItems = centerObj.IncomingRefs
            .Where(r => r.SourceObjectId != centerObj.Id &&
                        (showStages || !string.Equals(r.SourceKind, "關卡", StringComparison.Ordinal)))
            .ToList();
        double leftColH = incomingItems.Count == 0
            ? 0
            : incomingItems.Count * sideNodeH + (incomingItems.Count - 1) * gapY;

        // 2. 準備正向樹節點（右側依 Depth 分層）
        var outColumns = new Dictionary<int, List<GraphOutNodeItem>>();
        BuildOutgoingHierarchy(centerObj, outColumns);

        double maxRightColH = 0;
        foreach (var colList in outColumns.Values)
        {
            double h = colList.Count * sideNodeH + Math.Max(0, colList.Count - 1) * gapY;
            if (h > maxRightColH) maxRightColH = h;
        }

        // 3. 準備實檔節點（下方左右兩欄沿中央幹線分岔，線條不穿越卡片）
        var assetItems = showAssets
            ? _allAuditRows
                .Where(a => centerObj.DirectAssetPaths.Contains(a.Item.FullPath, StringComparer.OrdinalIgnoreCase) &&
                            !string.Equals(a.Item.FullPath, centerObj.ResolvedTxtPath, StringComparison.OrdinalIgnoreCase))
                .Select(a => a.Item)
                .ToList()
            : new List<ModAssetInventoryItem>();

        int assetRows = assetItems.Count == 0 ? 0 : (int)Math.Ceiling(assetItems.Count / 2.0);
        const double assetColGap = 52;
        double assetAreaW = assetItems.Count == 0 ? 0 : (assetItems.Count == 1 ? assetNodeW : assetNodeW * 2 + assetColGap);
        double assetAreaH = assetRows == 0 ? 0 : 48 + assetRows * assetNodeH + Math.Max(0, assetRows - 1) * 10;

        // 計算整個邏輯畫布尺寸與中心點座標
        double leftAreaW = incomingItems.Count > 0 ? sideNodeW + gapX : 0;
        double rightAreaW = outColumns.Count > 0 ? outColumns.Count * (sideNodeW + gapX) : 0;
        double mainAreaH = Math.Max(mainH, Math.Max(leftColH, maxRightColH));

        const double pad = 44;
        double mainX = pad + leftAreaW;
        double mainY = pad + (mainAreaH - mainH) / 2.0;

        if (assetItems.Count >= 2)
        {
            double assetLeft = mainX + mainW / 2.0 - assetAreaW / 2.0;
            if (assetLeft < pad)
                mainX += pad - assetLeft;
        }

        double totalW = Math.Max(mainX + mainW + rightAreaW + pad,
            assetItems.Count > 0 ? mainX + mainW / 2.0 + assetAreaW / 2.0 + pad : 0);
        double totalH = pad + mainAreaH + assetAreaH + pad;

        ObjGraphCanvas.Width = totalW;
        ObjGraphCanvas.Height = totalH;

        var edgeElements = new List<UIElement>();
        var nodeElements = new List<UIElement>();

        var mainCenterLeft = new Point(mainX, mainY + mainH / 2.0);
        var mainCenterRight = new Point(mainX + mainW, mainY + mainH / 2.0);
        var mainCenterBottom = new Point(mainX + mainW / 2.0, mainY + mainH);

        nodeElements.Add(BuildMainObjectNodeCard(centerObj, mainX, mainY, mainW, mainH));

        // 繪製反向節點（左）
        if (incomingItems.Count > 0)
        {
            double startY = pad + (mainAreaH - leftColH) / 2.0;
            double x = mainX - gapX - sideNodeW;
            for (int i = 0; i < incomingItems.Count; i++)
            {
                var inc = incomingItems[i];
                double y = startY + i * (sideNodeH + gapY);

                var fromPt = new Point(x + sideNodeW, y + sideNodeH / 2.0);
                edgeElements.Add(CreateBezierEdge(fromPt, mainCenterLeft, BrushEdgeIncoming));

                ModObjectSummary? callerObj = inc.SourceObjectId.HasValue
                    ? _objectById.GetValueOrDefault(inc.SourceObjectId.Value)
                    : null;
                BitmapImage? thumb = callerObj != null ? _thumbByObjectId.GetValueOrDefault(callerObj.Id) : null;

                var card = BuildSmallGraphCard(
                    title: callerObj != null ? $"[{callerObj.Id}] {callerObj.ObjectName}" : inc.SourceName,
                    subtitle: inc.Detail,
                    thumb: thumb,
                    borderBrush: callerObj != null ? GetObjectBorderBrush(callerObj) : BrushStageNodeBorder,
                    bgBrush: BrushNodeCardBg,
                    width: sideNodeW,
                    height: sideNodeH,
                    tooltip: $"{inc.SourceFileName}\n{inc.Detail}",
                    onClick: callerObj != null ? () => OpenObjectGraph(callerObj, pushHistory: true) : null,
                    animTxtPath: callerObj is { TypeCode: not 0, FileExists: true } ? callerObj.ResolvedTxtPath : null,
                    animActionId: null);

                Canvas.SetLeft(card, x);
                Canvas.SetTop(card, y);
                nodeElements.Add(card);
            }
        }

        // 繪製正向依賴（右）
        var nodeRightPorts = new Dictionary<string, Point> { ["ROOT"] = mainCenterRight };

        foreach (var depth in outColumns.Keys.OrderBy(k => k))
        {
            var colList = outColumns[depth];
            double colH = colList.Count * sideNodeH + Math.Max(0, colList.Count - 1) * gapY;
            double startY = pad + (mainAreaH - colH) / 2.0;
            double x = mainX + mainW + gapX + (depth - 1) * (sideNodeW + gapX);

            for (int i = 0; i < colList.Count; i++)
            {
                var item = colList[i];
                double y = startY + i * (sideNodeH + gapY);
                var toPt = new Point(x, y + sideNodeH / 2.0);
                var fromPt = nodeRightPorts.TryGetValue(item.ParentKey, out var pPt) ? pPt : mainCenterRight;

                edgeElements.Add(CreateBezierEdge(fromPt, toPt, BrushEdgeOutgoing));
                nodeRightPorts[item.NodeKey] = new Point(x + sideNodeW, y + sideNodeH / 2.0);

                ModObjectSummary? targetObj = item.Node.Exists ? _objectById.GetValueOrDefault(item.Node.TargetOid) : null;
                Brush border = targetObj != null
                    ? GetObjectBorderBrush(targetObj)
                    : (item.Node.Exists ? BrushNormalBorder : BrushErrorBorder);

                var card = BuildSmallGraphCard(
                    title: targetObj != null ? $"[{targetObj.Id}] {targetObj.ObjectName}" : $"[{item.Node.TargetOid}] 不存在",
                    subtitle: item.Node.ActionSummary,
                    thumb: LoadThumbnail(item.Node.ThumbnailBytes),
                    borderBrush: border,
                    bgBrush: BrushNodeCardBg,
                    width: sideNodeW,
                    height: sideNodeH,
                    tooltip: targetObj != null ? $"{targetObj.DataFileStem}.txt（點擊進入）" : "找不到此 OID 物件",
                    onClick: targetObj != null ? () => OpenObjectGraph(targetObj, pushHistory: true) : null,
                    animTxtPath: targetObj is { FileExists: true } ? targetObj.ResolvedTxtPath : null,
                    animActionId: item.Node.ActionFrameId);

                Canvas.SetLeft(card, x);
                Canvas.SetTop(card, y);
                nodeElements.Add(card);
            }
        }

        // 繪製實檔節點（下方幹線＋左右分色卡片）
        if (assetItems.Count > 0)
        {
            double trunkX = mainCenterBottom.X;
            double firstRowY = pad + mainAreaH + 44;

            if (assetItems.Count == 1)
            {
                var asset = assetItems[0];
                var (border, bg, kindTag) = GetAssetNodeStyle(asset.FullPath);
                double x = trunkX - assetNodeW / 2.0;
                double y = firstRowY;

                edgeElements.Add(CreateBezierEdge(mainCenterBottom, new Point(trunkX, y), border, verticalOut: true));
                var card = BuildSmallGraphCard(
                    title: asset.FileName,
                    subtitle: $"{kindTag} · {asset.SizeDisplay}",
                    thumb: null,
                    borderBrush: border,
                    bgBrush: bg,
                    width: assetNodeW,
                    height: assetNodeH,
                    tooltip: $"{asset.RelativePath}（點擊反查誰用到它）",
                    onClick: () => OpenFileAudit(asset.FullPath, pushHistory: true));

                Canvas.SetLeft(card, x);
                Canvas.SetTop(card, y);
                nodeElements.Add(card);
            }
            else
            {
                double lastRowCenterY = firstRowY + (assetRows - 1) * (assetNodeH + 10) + assetNodeH / 2.0;
                edgeElements.Add(new Line
                {
                    X1 = trunkX,
                    Y1 = mainCenterBottom.Y,
                    X2 = trunkX,
                    Y2 = lastRowCenterY,
                    Stroke = BrushNormalBorder,
                    StrokeThickness = 1.6,
                    IsHitTestVisible = false
                });

                for (int i = 0; i < assetItems.Count; i++)
                {
                    var asset = assetItems[i];
                    var (border, bg, kindTag) = GetAssetNodeStyle(asset.FullPath);
                    int r = i / 2;
                    bool isLeftCol = (i % 2) == 0;

                    double y = firstRowY + r * (assetNodeH + 10);
                    double rowCenterY = y + assetNodeH / 2.0;
                    double x = isLeftCol
                        ? trunkX - assetColGap / 2.0 - assetNodeW
                        : trunkX + assetColGap / 2.0;

                    double edgeEndX = isLeftCol ? x + assetNodeW : x;
                    edgeElements.Add(new Line
                    {
                        X1 = trunkX,
                        Y1 = rowCenterY,
                        X2 = edgeEndX,
                        Y2 = rowCenterY,
                        Stroke = border,
                        StrokeThickness = 1.6,
                        Opacity = 0.85,
                        IsHitTestVisible = false
                    });

                    var card = BuildSmallGraphCard(
                        title: asset.FileName,
                        subtitle: $"{kindTag} · {asset.SizeDisplay}",
                        thumb: null,
                        borderBrush: border,
                        bgBrush: bg,
                        width: assetNodeW,
                        height: assetNodeH,
                        tooltip: $"{asset.RelativePath}（點擊反查誰用到它）",
                        onClick: () => OpenFileAudit(asset.FullPath, pushHistory: true));

                    Canvas.SetLeft(card, x);
                    Canvas.SetTop(card, y);
                    nodeElements.Add(card);
                }
            }
        }

        foreach (var el in edgeElements) ObjGraphCanvas.Children.Add(el);
        foreach (var el in nodeElements) ObjGraphCanvas.Children.Add(el);

        Dispatcher.InvokeAsync(() => _objGraphPanZoom.FitContent(), DispatcherPriority.Loaded);
    }

    private static (Brush Border, Brush Bg, string KindTag) GetAssetNodeStyle(string fullPath)
    {
        string ext = System.IO.Path.GetExtension(fullPath);
        if (IsImageExtension(fullPath))
            return (BrushPngBorder, BrushPngBg, "圖檔");
        if (ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
            return (BrushJsonBorder, BrushJsonBg, "JSON");
        if (ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".wav", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".ogg", StringComparison.OrdinalIgnoreCase))
            return (BrushAudioBorder, BrushAudioBg, "音檔");

        return (BrushAssetNodeBorder, BrushAssetNodeCardBg, "設定");
    }

    private sealed record GraphOutNodeItem(string NodeKey, string ParentKey, int Depth, ModOidDepNode Node);

    private void BuildOutgoingHierarchy(ModObjectSummary rootObj, Dictionary<int, List<GraphOutNodeItem>> columns)
    {
        bool hideRebound = ChkHideReboundSelfRef.IsChecked == true;
        var expandedOids = new HashSet<int> { rootObj.Id };
        var queue = new Queue<(ModObjectSummary Source, string ParentKey, int Depth)>();
        queue.Enqueue((rootObj, "ROOT", 1));
        int seq = 0;

        while (queue.Count > 0)
        {
            var (source, parentKey, depth) = queue.Dequeue();
            if (depth > 5) continue;

            var directOut = source.OutgoingOidNodes
                .Where(n => n.Depth == 1 && !(hideRebound && n.IsReboundSelfRef))
                .ToList();

            foreach (var node in directOut)
            {
                string nodeKey = $"N_{seq++}_{node.TargetOid}";
                if (!columns.TryGetValue(depth, out var col))
                {
                    col = new List<GraphOutNodeItem>();
                    columns[depth] = col;
                }
                col.Add(new GraphOutNodeItem(nodeKey, parentKey, depth, node));

                if (node.Exists && !expandedOids.Contains(node.TargetOid) && _objectById.TryGetValue(node.TargetOid, out var childObj))
                {
                    expandedOids.Add(node.TargetOid);
                    queue.Enqueue((childObj, nodeKey, depth + 1));
                }
            }
        }
    }

    private UIElement BuildMainObjectNodeCard(ModObjectSummary obj, double x, double y, double w, double h)
    {
        Brush border = obj.ErrorCount > 0
            ? BrushErrorBorder
            : (obj.WarningCount > 0 || obj.NameMismatchCount > 0 ? BrushWarnBorder : BrushMainNodeBorder);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var thumbBox = new Border
        {
            Width = 54,
            Height = 54,
            Background = CreateFrozenBrush(0x18, 0x18, 0x1D),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(2),
            VerticalAlignment = VerticalAlignment.Center
        };
        var mainStaticThumb = _thumbByObjectId.GetValueOrDefault(obj.Id);
        var mainImg = new Image
        {
            Source = mainStaticThumb,
            Stretch = Stretch.Uniform
        };
        thumbBox.Child = mainImg;
        Grid.SetColumn(thumbBox, 0);
        grid.Children.Add(thumbBox);

        var textStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };
        textStack.Children.Add(new TextBlock
        {
            Text = $"[{obj.Id}] {obj.ObjectName}",
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        textStack.Children.Add(new TextBlock
        {
            Text = $"{obj.DataFileStem}.txt",
            Foreground = CreateFrozenBrush(0xA6, 0xA6, 0xB4),
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 2, 0, 0)
        });
        textStack.Children.Add(new TextBlock
        {
            Text = $"{obj.TypeLabel} · {obj.FrameCount} 幀",
            Foreground = CreateFrozenBrush(0x88, 0x88, 0x94),
            FontSize = 10,
            Margin = new Thickness(0, 2, 0, 0)
        });

        if (obj.HasIssues)
        {
            var badgeBtn = new Button
            {
                Content = obj.IssueSummaryBadge,
                Background = obj.ErrorCount > 0 ? BrushErrorBadgeBg : BrushWarnBadgeBg,
                BorderBrush = border,
                Foreground = Brushes.White,
                FontSize = 10,
                Padding = new Thickness(6, 1, 6, 1),
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 4, 0, 0),
                ToolTip = "點擊查看問題明細"
            };
            badgeBtn.Click += (_, ev) =>
            {
                ev.Handled = true;
                ShowIssuesOverlay(obj);
            };
            textStack.Children.Add(badgeBtn);
        }

        Grid.SetColumn(textStack, 1);
        grid.Children.Add(textStack);

        var card = new Border
        {
            Width = w,
            Height = h,
            Background = BrushMainNodeCardBg,
            BorderBrush = border,
            BorderThickness = new Thickness(2.5),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(10, 8, 10, 8),
            Child = grid,
            ToolTip = obj.FileRef
        };

        if (obj.TypeCode != 0 && obj.FileExists && !string.IsNullOrWhiteSpace(obj.ResolvedTxtPath))
        {
            string txtPath = obj.ResolvedTxtPath;
            card.MouseEnter += (_, _) => _hoverAnimator.RequestPlay(
                card, txtPath, null,
                frame => mainImg.Source = frame,
                () => mainImg.Source = mainStaticThumb);
            card.MouseLeave += (_, _) => _hoverAnimator.StopIfTarget(card);
        }

        Canvas.SetLeft(card, x);
        Canvas.SetTop(card, y);
        return card;
    }

    private UIElement BuildSmallGraphCard(
        string title,
        string subtitle,
        BitmapImage? thumb,
        Brush borderBrush,
        Brush bgBrush,
        double width,
        double height,
        string tooltip,
        Action? onClick,
        string? animTxtPath = null,
        int? animActionId = null)
    {
        var grid = new Grid();
        Image? thumbImg = null;
        if (thumb != null)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var thumbBox = new Border
            {
                Width = 36,
                Height = 36,
                Background = CreateFrozenBrush(0x17, 0x17, 0x1C),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Center
            };
            thumbImg = new Image { Source = thumb, Stretch = Stretch.Uniform };
            thumbBox.Child = thumbImg;
            Grid.SetColumn(thumbBox, 0);
            grid.Children.Add(thumbBox);
        }
        else
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        var stack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = thumb != null ? new Thickness(6, 0, 0, 0) : new Thickness(0)
        };
        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontWeight = FontWeights.SemiBold,
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        stack.Children.Add(new TextBlock
        {
            Text = subtitle,
            Foreground = CreateFrozenBrush(0x9E, 0x9E, 0xAA),
            FontSize = 10,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 2, 0, 0)
        });

        Grid.SetColumn(stack, thumb != null ? 1 : 0);
        grid.Children.Add(stack);

        var card = new Border
        {
            Width = width,
            Height = height,
            Background = bgBrush,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1.6),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 5, 8, 5),
            Child = grid,
            ToolTip = tooltip,
            Cursor = onClick != null ? Cursors.Hand : Cursors.Arrow
        };

        if (onClick != null)
        {
            card.MouseLeftButtonDown += (_, ev) => ev.Handled = true;
            card.MouseLeftButtonUp += (_, ev) =>
            {
                ev.Handled = true;
                onClick();
            };
        }

        if (thumbImg != null && !string.IsNullOrWhiteSpace(animTxtPath))
        {
            BitmapImage? staticRef = thumb;
            Image imgRef = thumbImg;
            string txtRef = animTxtPath;
            int? actRef = animActionId;

            card.MouseEnter += (_, _) => _hoverAnimator.RequestPlay(
                card, txtRef, actRef,
                frame => imgRef.Source = frame,
                () => imgRef.Source = staticRef);
            card.MouseLeave += (_, _) => _hoverAnimator.StopIfTarget(card);
        }

        return card;
    }

    private static System.Windows.Shapes.Path CreateBezierEdge(Point from, Point to, Brush stroke, bool verticalOut = false)
    {
        Point c1, c2;
        if (verticalOut)
        {
            double dy = Math.Max(22, Math.Abs(to.Y - from.Y) * 0.5);
            c1 = new Point(from.X, from.Y + dy);
            c2 = new Point(to.X, to.Y - dy);
        }
        else
        {
            double dx = Math.Max(28, Math.Abs(to.X - from.X) * 0.45);
            double dir = to.X >= from.X ? 1 : -1;
            c1 = new Point(from.X + dx * dir, from.Y);
            c2 = new Point(to.X - dx * dir, to.Y);
        }

        var fig = new PathFigure { StartPoint = from, IsClosed = false };
        fig.Segments.Add(new BezierSegment(c1, c2, to, true));

        var geom = new PathGeometry();
        geom.Figures.Add(fig);

        return new System.Windows.Shapes.Path
        {
            Data = geom,
            Stroke = stroke,
            StrokeThickness = 1.6,
            Opacity = 0.85,
            IsHitTestVisible = false
        };
    }

    // === 3. 檔案反查與孤兒清理 ===

    private void OpenFileAudit(string? targetFullPath, bool pushHistory)
    {
        SwitchPage(ViewPage.FileAudit, pushHistory);

        if (!string.IsNullOrWhiteSpace(targetFullPath))
        {
            RbAuditAll.IsChecked = true;
            _auditSearchDebounce.Cancel();
            TxtAuditSearch.Text = string.Empty;
            ApplyAuditFilter();

            var match = _allAuditRows.FirstOrDefault(r => string.Equals(r.Item.FullPath, targetFullPath, StringComparison.OrdinalIgnoreCase));
            if (match != null)
            {
                GridAuditFiles.SelectedItem = match;
                GridAuditFiles.ScrollIntoView(match);
                return;
            }
        }

        if (GridAuditFiles.Items.Count > 0 && GridAuditFiles.SelectedItem == null)
            GridAuditFiles.SelectedIndex = 0;
        else if (GridAuditFiles.SelectedItem is AuditFileRowVm cur)
            BindSelectedAuditFile(cur);
    }

    private void TxtAuditSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isInitialized) return;
        _auditSearchDebounce.Debounce(ApplyAuditFilter);
    }

    private void AuditMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        bool orphanMode = RbAuditOrphans.IsChecked == true;
        PanelOrphanActions.Visibility = orphanMode ? Visibility.Visible : Visibility.Collapsed;
        ColAuditCheck.Visibility = orphanMode ? Visibility.Visible : Visibility.Collapsed;
        ApplyAuditFilter();
        UpdateAuditBackupButtonState();
    }

    private void AuditFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        ApplyAuditFilter();
    }

    private void ApplyAuditFilter()
    {
        string keyword = TxtAuditSearch.Text.Trim();
        bool orphanMode = RbAuditOrphans.IsChecked == true;
        bool hideSystem = ChkAuditHideSystem.IsChecked == true;
        bool hideVanilla = ChkAuditHideVanilla.Visibility == Visibility.Visible && ChkAuditHideVanilla.IsChecked == true;

        IEnumerable<AuditFileRowVm> query = _allAuditRows;
        if (orphanMode)
        {
            query = query.Where(a => !a.Item.IsUsed && !a.Item.IsWhitelisted);
            if (hideSystem)
                query = query.Where(a => string.IsNullOrEmpty(a.Item.SystemNote));
            if (hideVanilla)
                query = query.Where(a => a.Item.VanillaStatus != ModVanillaStatus.VanillaUnchanged);
        }

        if (!string.IsNullOrEmpty(keyword))
        {
            query = query.Where(a =>
                a.Item.RelativePath.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                a.Item.UsageSummary.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        }

        var list = query.ToList();
        GridAuditFiles.ItemsSource = list;

        if (list.Count > 0 && (GridAuditFiles.SelectedItem == null || !list.Contains(GridAuditFiles.SelectedItem)))
            GridAuditFiles.SelectedIndex = 0;
        else if (list.Count == 0)
            BindSelectedAuditFile(null);
        
        if (_report != null)
        {
            RbAuditOrphans.Content = orphanMode
                ? $"只看孤兒 ({list.Count}/{_report.OrphanCount})"
                : $"只看孤兒 ({_report.OrphanCount})";
        }
        UpdateAuditBackupButtonState();
    }

    private void GridAuditFiles_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized) return;
        BindSelectedAuditFile(GridAuditFiles.SelectedItem as AuditFileRowVm);
    }

    private void BindSelectedAuditFile(AuditFileRowVm? row)
    {
        _currentAuditFile = row;
        if (row == null)
        {
            TxtAuditFileTitle.Text = "請從左側選取一個檔案查看引用關係";
            BtnAuditToggleWhitelist.IsEnabled = false;
            BtnAuditOpenFolder.IsEnabled = false;
            FileGraphCanvas.Children.Clear();
        }
        else
        {
            var item = row.Item;
            string vanillaTag = string.IsNullOrEmpty(item.VanillaStatusLabel) ? string.Empty : $" · {item.VanillaStatusLabel}";
            TxtAuditFileTitle.Text = $"{item.RelativePath}  ({item.SizeDisplay} · {item.StatusBadge}{vanillaTag})";
            BtnAuditToggleWhitelist.IsEnabled = true;
            BtnAuditToggleWhitelist.Content = item.IsWhitelisted ? "移出白名單" : "加入白名單";
            BtnAuditOpenFolder.IsEnabled = File.Exists(item.FullPath);
            RenderFileAuditGraph(item);
        }

        UpdateAuditBackupButtonState();
    }

    private void RenderFileAuditGraph(ModAssetInventoryItem asset)
    {
        FileGraphCanvas.Children.Clear();

        const double mainW = 212;
        const double mainH = 96;
        const double refW = 218;
        const double refH = 62;
        const double gapX = 86;
        const double gapY = 14;
        const double pad = 44;

        var refs = asset.UsedByRefs.ToList();
        double rightH = refs.Count == 0 ? 74 : refs.Count * refH + Math.Max(0, refs.Count - 1) * gapY;
        double areaH = Math.Max(mainH, rightH);

        double mainX = pad;
        double mainY = pad + (areaH - mainH) / 2.0;
        double rightX = mainX + mainW + gapX;

        FileGraphCanvas.Width = rightX + refW + pad;
        FileGraphCanvas.Height = pad + areaH + pad;

        BitmapImage? imgThumb = IsImageExtension(asset.FullPath) ? LoadImageFromFile(asset.FullPath) : null;
        var (typeBorder, typeBg, kindTag) = GetAssetNodeStyle(asset.FullPath);
        Brush centerBorder = asset.IsUsed
            ? typeBorder
            : (asset.IsWhitelisted ? BrushStageNodeBorder : BrushWarnBorder);
        Brush centerBg = asset.IsUsed ? typeBg : BrushMainNodeCardBg;

        string centerVanillaTag = string.IsNullOrEmpty(asset.VanillaStatusLabel) ? string.Empty : $" · {asset.VanillaStatusLabel}";
        var centerCard = BuildSmallGraphCard(
            title: asset.FileName,
            subtitle: $"{kindTag} · {asset.StatusBadge}{centerVanillaTag} · {asset.SizeDisplay}",
            thumb: imgThumb,
            borderBrush: centerBorder,
            bgBrush: centerBg,
            width: mainW,
            height: mainH,
            tooltip: asset.FullPath,
            onClick: null);
        Canvas.SetLeft(centerCard, mainX);
        Canvas.SetTop(centerCard, mainY);

        var fromPt = new Point(mainX + mainW, mainY + mainH / 2.0);
        var edges = new List<UIElement>();
        var nodes = new List<UIElement> { centerCard };

        if (refs.Count == 0)
        {
            double y = pad + (areaH - 64) / 2.0;
            var emptyCard = BuildSmallGraphCard(
                title: "目前無設定檔直接引用",
                subtitle: string.IsNullOrEmpty(asset.SystemNote) ? "可加入白名單或於孤兒模式移至備份夾" : asset.SystemNote,
                thumb: null,
                borderBrush: BrushNormalBorder,
                bgBrush: BrushNodeCardBg,
                width: refW,
                height: 64,
                tooltip: asset.RelativePath,
                onClick: null);
            Canvas.SetLeft(emptyCard, rightX);
            Canvas.SetTop(emptyCard, y);
            edges.Add(CreateBezierEdge(fromPt, new Point(rightX, y + 32), BrushNormalBorder));
            nodes.Add(emptyCard);
        }
        else
        {
            double startY = pad + (areaH - rightH) / 2.0;
            for (int i = 0; i < refs.Count; i++)
            {
                var r = refs[i];
                double y = startY + i * (refH + gapY);
                var toPt = new Point(rightX, y + refH / 2.0);
                edges.Add(CreateBezierEdge(fromPt, toPt, BrushEdgeOutgoing));

                ModObjectSummary? refObj = _objectByTxtPath.GetValueOrDefault(r.SourceFilePath);
                BitmapImage? refThumb = refObj != null ? _thumbByObjectId.GetValueOrDefault(refObj.Id) : null;

                var card = BuildSmallGraphCard(
                    title: $"[{r.SourceKind}] {r.SourceName}",
                    subtitle: r.Detail,
                    thumb: refThumb,
                    borderBrush: refObj != null ? GetObjectBorderBrush(refObj) : BrushStageNodeBorder,
                    bgBrush: BrushNodeCardBg,
                    width: refW,
                    height: refH,
                    tooltip: $"{r.SourceFilePath}\n{r.Detail}" + (refObj != null ? "\n（點擊進入該物件關聯圖）" : string.Empty),
                    onClick: refObj != null ? () => OpenObjectGraph(refObj, pushHistory: true) : null);
                Canvas.SetLeft(card, rightX);
                Canvas.SetTop(card, y);
                nodes.Add(card);
            }
        }

        foreach (var e in edges) FileGraphCanvas.Children.Add(e);
        foreach (var n in nodes) FileGraphCanvas.Children.Add(n);

        Dispatcher.InvokeAsync(() => _fileGraphPanZoom.FitContent(), DispatcherPriority.Loaded);
    }

    private void BtnAuditFit_Click(object sender, RoutedEventArgs e)
    {
        _fileGraphPanZoom.FitContent();
    }

    private void BtnAuditOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_currentAuditFile != null && File.Exists(_currentAuditFile.Item.FullPath))
            SaveFeedbackHelper.OpenOutputLocation(_currentAuditFile.Item.FullPath, selectFile: true);
    }

    private async void BtnAuditToggleWhitelist_Click(object sender, RoutedEventArgs e)
    {
        if (_currentAuditFile == null || _report == null) return;
        var item = _currentAuditFile.Item;

        bool changed = item.IsWhitelisted
            ? ModAnalyzerService.RemoveWhitelistRule(item.RelativePath)
            : ModAnalyzerService.AddWhitelistRule(item.RelativePath);

        if (changed)
        {
            await RunScanAsync(_report.AppRootDir, keepPage: true);
            SetStatusSuccess(item.IsWhitelisted
                ? $"已從白名單移除：{item.RelativePath}"
                : $"已加入白名單：{item.RelativePath}");
        }
        else
        {
            SetStatusWarning("該項目為前綴規則 * 匹配或已存在，請點擊「白名單規則」管理。");
        }
    }

    private void BtnAuditSelectAll_Click(object sender, RoutedEventArgs e)
    {
        if (GridAuditFiles.ItemsSource is not IEnumerable<AuditFileRowVm> visible) return;
        foreach (var row in visible) row.IsSelected = true;
        UpdateAuditBackupButtonState();
    }

    private void BtnAuditUnselectAll_Click(object sender, RoutedEventArgs e)
    {
        if (GridAuditFiles.ItemsSource is not IEnumerable<AuditFileRowVm> visible) return;
        foreach (var row in visible) row.IsSelected = false;
        UpdateAuditBackupButtonState();
    }

    private async void BtnAuditMoveBackup_Click(object sender, RoutedEventArgs e)
    {
        if (_report == null) return;

        bool orphanMode = RbAuditOrphans.IsChecked == true;
        var selected = orphanMode
            ? _allAuditRows.Where(r => r.IsSelected && !r.Item.IsUsed && !r.Item.IsWhitelisted).Select(r => r.Item).ToList()
            : new List<ModAssetInventoryItem>();

        if (selected.Count == 0 &&
            _currentAuditFile != null &&
            !_currentAuditFile.Item.IsUsed &&
            !_currentAuditFile.Item.IsWhitelisted)
        {
            selected.Add(_currentAuditFile.Item);
        }

        if (selected.Count == 0)
        {
            SetStatusWarning("請先勾選或選取要隔離備份的未使用檔案。");
            return;
        }

        string confirmText = selected.Count == 1
            ? $"即將把未使用檔案「{selected[0].RelativePath}」搬移至 _unused_backup 資料夾（保留相對目錄結構，不會永久刪除）。\n\n確定執行？"
            : $"即將把 {selected.Count} 個未使用檔案搬移至 _unused_backup 資料夾（保留相對目錄結構，不會永久刪除）。\n\n確定執行？";

        var confirm = MessageBox.Show(confirmText, "隔離備份確認", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        SetLoading(true, "正在搬移未使用檔案到 _unused_backup...");
        ModBackupResult res;
        try
        {
            res = await Task.Run(() => ModAnalyzerEditService.MoveOrphansToBackup(_report, selected));
        }
        finally
        {
            SetLoading(false);
        }

        if (res.Success)
        {
            await RunScanAsync(_report.AppRootDir, keepPage: true);
            SetStatusSuccess(res.Message);
        }
        else
        {
            SetStatusError(res.Message);
        }
    }

    // === 浮層 1：健檢問題明細 ===

    private void ShowIssuesOverlay(ModObjectSummary obj)
    {
        _overlayTargetObject = obj;
        TxtIssueOverlayTitle.Text = $"[{obj.Id}] {obj.ObjectName} — 健檢與名稱檢查明細";

        var merged = new List<ModHealthIssue>(obj.HealthIssues);
        foreach (var c in obj.ConsistencyItems.Where(x => !x.IsAdvisoryOnly && !x.IsMatch))
        {
            merged.Add(new ModHealthIssue(
                ModHealthSeverity.Warning,
                "名稱不一致",
                c.TargetLabel,
                $"目前：{c.CurrentValue}｜預期：{c.ExpectedValue}",
                c.Detail));
        }

        if (merged.Count == 0)
            merged.Add(new ModHealthIssue(ModHealthSeverity.Ok, "健檢通過", "-", "未發現斷鏈、越界、缺檔或名稱不符"));

        GridOverlayIssues.ItemsSource = merged;
        BtnIssueGoRename.Visibility = obj.NameMismatchCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        BtnIssueOpenTxt.Visibility = obj.FileExists && !string.IsNullOrWhiteSpace(obj.ResolvedTxtPath)
            ? Visibility.Visible
            : Visibility.Collapsed;
        BtnIssueGoGraph.Visibility = _currentPage == ViewPage.ObjectGraph && _currentGraphObject?.EntryIndex == obj.EntryIndex
            ? Visibility.Collapsed
            : Visibility.Visible;
        OverlayIssues.Visibility = Visibility.Visible;
    }

    private void BtnCloseIssuesOverlay_Click(object sender, RoutedEventArgs e)
    {
        OverlayIssues.Visibility = Visibility.Collapsed;
    }

    private void BtnIssueGoGraph_Click(object sender, RoutedEventArgs e)
    {
        OverlayIssues.Visibility = Visibility.Collapsed;
        if (_overlayTargetObject != null)
            OpenObjectGraph(_overlayTargetObject, pushHistory: true);
    }

    private void BtnIssueGoRename_Click(object sender, RoutedEventArgs e)
    {
        OverlayIssues.Visibility = Visibility.Collapsed;
        if (_overlayTargetObject != null)
            OpenRenameOverlay(_overlayTargetObject);
    }

    private void BtnIssueOpenTxt_Click(object sender, RoutedEventArgs e)
    {
        if (_overlayTargetObject?.ResolvedTxtPath != null && File.Exists(_overlayTargetObject.ResolvedTxtPath))
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = _overlayTargetObject.ResolvedTxtPath,
                UseShellExecute = true
            });
        }
    }

    // === 浮層 2：改名與名稱修復 ===

    private void BtnOpenRenameDrawer_Click(object sender, RoutedEventArgs e)
    {
        if (_currentGraphObject != null)
            OpenRenameOverlay(_currentGraphObject);
    }

    private void OpenRenameOverlay(ModObjectSummary obj)
    {
        _overlayTargetObject = obj;
        _currentRenamePlan = null;
        _expandedRenameGroupKey = null;
        TxtRenameOverlayTitle.Text = $"改名與名稱修復 — [{obj.Id}] {obj.ObjectName}";

        int mismatchCount = obj.ConsistencyItems.Count(c => !c.IsAdvisoryOnly && !c.IsMatch);
        TxtRenameSummaryHint.Text = mismatchCount > 0
            ? $"目前偵測到 {mismatchCount} 處名稱或鍵名與規則不符；修改後點「1. 預覽會動到的檔案」即可確認。"
            : "目前檔名與鍵名皆一致；若要更名，修改下方名稱後點「1. 預覽會動到的檔案」。";

        TxtEditDataStem.Text = obj.DataFileStem;
        TxtEditBmpName.Text = obj.ConsistencyItems.FirstOrDefault(c => c.FieldKind == "bmp_name")?.CurrentValue ?? obj.ObjectName;

        RenameGraphCanvas.Children.Clear();
        RenameConflictBanner.Visibility = Visibility.Collapsed;
        BtnApplyRename.IsEnabled = false;

        OverlayRename.Visibility = Visibility.Visible;

        RenameOverlayBanner.Visibility = Visibility.Collapsed;
    }

    private void BtnPreviewRename_Click(object sender, RoutedEventArgs e)
    {
        if (_report == null || _overlayTargetObject == null) return;
        var req = BuildRenameRequest();
        if (req == null) return;

        var plan = ModAnalyzerEditService.BuildRenamePlan(_report, req);
        _currentRenamePlan = plan;
        _expandedRenameGroupKey = null;
        RenderRenameGraph();

        if (plan.ConflictWarnings.Count > 0)
        {
            TxtRenameConflicts.Text = string.Join("\n", plan.ConflictWarnings);
            RenameConflictBanner.Visibility = Visibility.Visible;
        }
        else
        {
            RenameConflictBanner.Visibility = Visibility.Collapsed;
        }

        BtnApplyRename.IsEnabled = plan.CanExecute;
        if (plan.CanExecute)
            SetStatusSuccess(plan.Summary);
        else
            SetStatusWarning(plan.Summary);
        
        ShowInlineBanner(RenameOverlayBanner, TxtRenameOverlayBanner, plan.Summary, isSuccess: plan.CanExecute);
    }

    private void BtnRenameGraphFit_Click(object sender, RoutedEventArgs e)
    {
        _renameGraphPanZoom.FitContent();
    }

    private void RenameGraphViewport_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => _renameGraphPanZoom.OnMouseLeftButtonDown(e);
    private void RenameGraphViewport_MouseMove(object sender, MouseEventArgs e) => _renameGraphPanZoom.OnMouseMove(e);
    private void RenameGraphViewport_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => _renameGraphPanZoom.OnMouseLeftButtonUp(e);
    private void RenameGraphViewport_MouseWheel(object sender, MouseWheelEventArgs e) => _renameGraphPanZoom.OnMouseWheel(e);

    private void RenderRenameGraph()
    {
        RenameGraphCanvas.Children.Clear();
        if (_currentRenamePlan == null || _overlayTargetObject == null || _currentRenamePlan.Operations.Count == 0)
            return;

        var groups = _currentRenamePlan.Operations
            .GroupBy(op => op.SourceGroupKey ?? op.TargetPath, StringComparer.OrdinalIgnoreCase)
            .Select(g => new
            {
                GroupKey = g.Key,
                Ops = g.ToList(),
                HasConflict = g.Any(x => x.HasConflict),
                DisplayName = System.IO.Path.GetFileName(g.Key),
                FinalFileName = System.IO.Path.GetFileName(g.Last().TargetPath)
            })
            .ToList();

        const double rootW = 176;
        const double rootH = 68;
        const double fileW = 200;
        const double fileH = 54;
        const double detailW = 236;
        const double detailH = 56;
        const double gapX = 70;
        const double gapY = 12;
        const double pad = 32;

        var expandedGroup = groups.FirstOrDefault(g =>
            string.Equals(g.GroupKey, _expandedRenameGroupKey, StringComparison.OrdinalIgnoreCase));
        int detailCount = expandedGroup?.Ops.Count ?? 0;

        double filesColH = groups.Count * fileH + Math.Max(0, groups.Count - 1) * gapY;
        double detailsColH = detailCount == 0 ? 0 : detailCount * detailH + Math.Max(0, detailCount - 1) * gapY;
        double areaH = Math.Max(rootH, Math.Max(filesColH, detailsColH));

        double rootX = pad;
        double rootY = pad + (areaH - rootH) / 2.0;
        double fileX = rootX + rootW + gapX;
        double detailX = fileX + fileW + gapX;

        RenameGraphCanvas.Width = (detailCount > 0 ? detailX + detailW : fileX + fileW) + pad;
        RenameGraphCanvas.Height = pad + areaH + pad;

        string targetStem = TxtEditDataStem.Text.Trim();
        if (targetStem.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) targetStem = targetStem[..^4];

        var rootCard = BuildSmallGraphCard(
            title: $"{_overlayTargetObject.DataFileStem} → {targetStem}",
            subtitle: $"會動到 {groups.Count} 個檔案",
            thumb: _thumbByObjectId.GetValueOrDefault(_overlayTargetObject.Id),
            borderBrush: BrushMainNodeBorder,
            bgBrush: BrushMainNodeCardBg,
            width: rootW,
            height: rootH,
            tooltip: _overlayTargetObject.ObjectName,
            onClick: null);
        Canvas.SetLeft(rootCard, rootX);
        Canvas.SetTop(rootCard, rootY);

        var rootOutPt = new Point(rootX + rootW, rootY + rootH / 2.0);
        var edges = new List<UIElement>();
        var nodes = new List<UIElement> { rootCard };

        double filesStartY = pad + (areaH - filesColH) / 2.0;
        Point? expandedFileOutPt = null;

        for (int i = 0; i < groups.Count; i++)
        {
            var grp = groups[i];
            double y = filesStartY + i * (fileH + gapY);
            var inPt = new Point(fileX, y + fileH / 2.0);

            bool isExpanded = expandedGroup != null && string.Equals(grp.GroupKey, expandedGroup.GroupKey, StringComparison.OrdinalIgnoreCase);
            var (typeBorder, typeBg, kindTag) = GetAssetNodeStyle(grp.GroupKey);

            Brush border = grp.HasConflict
                ? BrushWarnBorder
                : (isExpanded ? BrushMainNodeBorder : typeBorder);
            Brush bg = grp.HasConflict ? BrushWarnBadgeBg : typeBg;

            edges.Add(CreateBezierEdge(rootOutPt, inPt, grp.HasConflict ? BrushWarnBorder : BrushEdgeOutgoing));

            string title = string.Equals(grp.DisplayName, grp.FinalFileName, StringComparison.Ordinal)
                ? grp.DisplayName
                : $"{grp.DisplayName} → {grp.FinalFileName}";
            string sub = grp.HasConflict
                ? $"{kindTag} · 有共用衝突（點擊看細項）"
                : $"{kindTag} · {grp.Ops.Count} 項變更{(isExpanded ? " [展開中]" : "（點擊看細項）")}";

            string capturedKey = grp.GroupKey;
            var fileCard = BuildSmallGraphCard(
                title: title,
                subtitle: sub,
                thumb: null,
                borderBrush: border,
                bgBrush: bg,
                width: fileW,
                height: fileH,
                tooltip: grp.GroupKey,
                onClick: () =>
                {
                    _expandedRenameGroupKey = isExpanded ? null : capturedKey;
                    RenderRenameGraph();
                });

            Canvas.SetLeft(fileCard, fileX);
            Canvas.SetTop(fileCard, y);
            nodes.Add(fileCard);

            if (isExpanded)
                expandedFileOutPt = new Point(fileX + fileW, y + fileH / 2.0);
        }

        if (expandedGroup != null && expandedFileOutPt.HasValue)
        {
            double detailStartY = pad + (areaH - detailsColH) / 2.0;
            for (int j = 0; j < expandedGroup.Ops.Count; j++)
            {
                var op = expandedGroup.Ops[j];
                double dy = detailStartY + j * (detailH + gapY);
                var toPt = new Point(detailX, dy + detailH / 2.0);

                edges.Add(CreateBezierEdge(expandedFileOutPt.Value, toPt, op.HasConflict ? BrushWarnBorder : BrushEdgeAsset));

                var detailCard = BuildSmallGraphCard(
                    title: op.OperationKind,
                    subtitle: string.IsNullOrEmpty(op.ConflictDetail) ? op.Description : $"{op.Description}｜{op.ConflictDetail}",
                    thumb: null,
                    borderBrush: op.HasConflict ? BrushWarnBorder : BrushNormalBorder,
                    bgBrush: BrushNodeCardBg,
                    width: detailW,
                    height: detailH,
                    tooltip: $"{op.Description}\n{op.ConflictDetail}".Trim(),
                    onClick: null);

                Canvas.SetLeft(detailCard, detailX);
                Canvas.SetTop(detailCard, dy);
                nodes.Add(detailCard);
            }
        }

        foreach (var e in edges) RenameGraphCanvas.Children.Add(e);
        foreach (var n in nodes) RenameGraphCanvas.Children.Add(n);

        Dispatcher.InvokeAsync(() => _renameGraphPanZoom.FitContent(), DispatcherPriority.Loaded);
    }

    private void BtnCloseRenameOverlay_Click(object sender, RoutedEventArgs e)
    {
        OverlayRename.Visibility = Visibility.Collapsed;
    }

    private ModRenameRequest? BuildRenameRequest()
    {
        if (_overlayTargetObject == null) return null;
        return new ModRenameRequest(
            ObjectEntryIndex: _overlayTargetObject.EntryIndex,
            NewDataFileStem: TxtEditDataStem.Text,
            NewBmpName: TxtEditBmpName.Text,
            RenameExclusiveSheets: ChkRenameExclusiveSheets.IsChecked == true,
            FixJsonMetaAndKeys: ChkFixJsonMetaAndKeys.IsChecked == true,
            AlsoUpdateSharedReferences: ChkAlsoUpdateShared.IsChecked == true);
    }

    private async void BtnApplyRename_Click(object sender, RoutedEventArgs e)
    {
        if (_report == null || _overlayTargetObject == null) return;
        var req = BuildRenameRequest();
        if (req == null) return;

        var plan = ModAnalyzerEditService.BuildRenamePlan(_report, req);
        if (!plan.CanExecute)
        {
            ShowInlineBanner(RenameOverlayBanner, TxtRenameOverlayBanner, plan.Summary);
            return;
        }

        if (plan.ConflictWarnings.Count > 0 && req.AlsoUpdateSharedReferences)
        {
            var confirm = MessageBox.Show(
                "這次修改將同步改寫共用此圖集的其他 .txt / .json：\n\n" +
                string.Join("\n", plan.ConflictWarnings) +
                "\n\n確定繼續？",
                "共用衝突確認",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (confirm != MessageBoxResult.Yes) return;
        }

        int keepId = _overlayTargetObject.Id;
        SetLoading(true, "正在執行改名與名稱修復...");
        ModRenameResult res;
        try
        {
            res = await Task.Run(() => ModAnalyzerEditService.ExecuteRename(_report, req));
        }
        finally
        {
            SetLoading(false);
        }

        if (!res.Success)
        {
            ShowInlineBanner(RenameOverlayBanner, TxtRenameOverlayBanner, res.Message, isError: true);
            return;
        }

        OverlayRename.Visibility = Visibility.Collapsed;
        await RunScanAsync(_report.AppRootDir, keepPage: true);
        if (_objectById.TryGetValue(keepId, out var updatedObj) && _currentPage == ViewPage.ObjectGraph)
            OpenObjectGraph(updatedObj, pushHistory: false);

        SetStatusSuccess(res.Message);
    }

    // === 浮層 3：乾淨匯出 ===

    private void BtnExportAllClean_Click(object sender, RoutedEventArgs e)
    {
        if (_report == null) return;
        OpenExportOverlay(exportAll: true, indices: Array.Empty<int>(),
            desc: $"將匯出目前全部 {_report.Objects.Count} 個物件、關卡、背景與 {_report.UsedAssetCount} 個使用中實檔（自動略過 {_report.OrphanCount} 個孤兒檔）。");
    }

    private void BtnExportSelectedCatalog_Click(object sender, RoutedEventArgs e)
    {
        var selected = _allCatalogCards.Where(c => c.IsSelected).Select(c => c.Summary).ToList();
        if (selected.Count == 0)
        {
            SetStatusWarning("請先勾選至少一個物件卡片。");
            return;
        }

        var depIds = new HashSet<int>();
        foreach (var s in selected)
        {
            depIds.Add(s.Id);
            foreach (var d in s.OutgoingOidNodes.Where(n => n.Exists))
                depIds.Add(d.TargetOid);
        }

        OpenExportOverlay(exportAll: false, indices: selected.Select(s => s.EntryIndex).ToList(),
            desc: $"已選取 {selected.Count} 個主物件，含遞迴連帶依賴（子氣功／子物件與對應圖音）共計 {depIds.Count} 個物件。");
    }

    private void BtnGraphExport_Click(object sender, RoutedEventArgs e)
    {
        if (_currentGraphObject == null) return;
        var depIds = new HashSet<int> { _currentGraphObject.Id };
        foreach (var d in _currentGraphObject.OutgoingOidNodes.Where(n => n.Exists))
            depIds.Add(d.TargetOid);

        OpenExportOverlay(exportAll: false, indices: [_currentGraphObject.EntryIndex],
            desc: $"即將匯出 [{_currentGraphObject.Id}] {_currentGraphObject.ObjectName} 及其連帶依賴（共 {depIds.Count} 個物件與關聯圖音檔）。");
    }

    private void OpenExportOverlay(bool exportAll, IReadOnlyList<int> indices, string desc)
    {
        _exportModeIsAll = exportAll;
        _exportTargetIndices = indices.ToList();
        TxtExportOverlayTitle.Text = exportAll ? "匯出完整乾淨包" : "匯出指定物件與連帶依賴";
        TxtExportOverlayDesc.Text = desc;
        PanelExportPartialOptions.Visibility = exportAll ? Visibility.Collapsed : Visibility.Visible;
        bool hasBaseline = _report?.BaselineSummary?.HasBaseline == true;
        ChkExcludeUnchangedVanilla.Visibility = hasBaseline ? Visibility.Visible : Visibility.Collapsed;
        if (!hasBaseline)
            ChkExcludeUnchangedVanilla.IsChecked = false;
        PanelExportResultDetail.Visibility = Visibility.Collapsed;
        BtnOpenExportOutput.IsEnabled = !string.IsNullOrWhiteSpace(_lastExportDir) && Directory.Exists(_lastExportDir);
        OverlayExport.Visibility = Visibility.Visible;
        ExportOverlayBanner.Visibility = Visibility.Collapsed;
    }

    private void BtnCloseExportOverlay_Click(object sender, RoutedEventArgs e)
    {
        OverlayExport.Visibility = Visibility.Collapsed;
    }

    private void BtnBrowseExportDir_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "選擇匯出目標資料夾" };
        if (!string.IsNullOrWhiteSpace(TxtExportTargetDir.Text) && Directory.Exists(TxtExportTargetDir.Text))
            dlg.InitialDirectory = TxtExportTargetDir.Text;

        if (dlg.ShowDialog() == true)
            TxtExportTargetDir.Text = dlg.FolderName;
    }

    private async void BtnExecuteExport_Click(object sender, RoutedEventArgs e)
    {
        if (_report == null) return;

        string targetDir = TxtExportTargetDir.Text.Trim();
        if (string.IsNullOrWhiteSpace(targetDir))
        {
            ShowInlineBanner(ExportOverlayBanner, TxtExportOverlayBanner, "請先指定匯出目標資料夾。");
            return;
        }

        bool deleteExclusive = !_exportModeIsAll && ChkDeleteSourceAfterExport.IsChecked == true;
        if (deleteExclusive)
        {
            var confirm = MessageBox.Show(
                "已勾選「匯出後刪除來源專屬檔案」！\n\n" +
                "將複製所有關聯檔到目標資料夾，並刪除來源資料夾內僅屬於本次匯出的專屬檔與 _data.txt 登錄行。\n" +
                "（仍被其他物件、關卡或白名單引用的共用檔會自動保護保留）\n\n確定執行？",
                "抽離刪除確認",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (confirm != MessageBoxResult.Yes) return;
        }

        var req = new ModExportRequest(
            TargetDir: targetDir,
            ExportAllActive: _exportModeIsAll,
            SelectedObjectEntryIndices: _exportTargetIndices,
            GenerateAnnotatedDataTxt: ChkGenerateAnnotatedDataTxt.IsChecked == true,
            DeleteExclusiveSourceAfterExport: deleteExclusive,
            ExcludeUnchangedVanillaFiles: ChkExcludeUnchangedVanilla.Visibility == Visibility.Visible && ChkExcludeUnchangedVanilla.IsChecked == true);

        SetLoading(true, "正在複製檔案與產生資料...");
        ModExportResult res;
        try
        {
            res = await Task.Run(() => ModAnalyzerEditService.ExportCleanPackage(_report, req));
        }
        finally
        {
            SetLoading(false);
        }

        if (!res.Success)
        {
            SetStatusError(res.Message);
            return;
        }

        _lastExportDir = res.OutputDir;
        BtnOpenExportOutput.IsEnabled = Directory.Exists(_lastExportDir);

        if (res.RetainedSharedNotes.Count > 0)
        {
            TxtExportRetainedHeader.Text = $"因仍被其他項目共用或受白名單保護而保留未刪（共 {res.RetainedSharedNotes.Count} 項）：";
            TxtExportResultDetail.Text = "• " + string.Join("\n• ", res.RetainedSharedNotes);
            PanelExportResultDetail.Visibility = Visibility.Visible;
        }
        else
        {
            PanelExportResultDetail.Visibility = Visibility.Collapsed;
        }

        if (deleteExclusive)
            await RunScanAsync(_report.AppRootDir, keepPage: false);

        SetStatusSuccess(res.Message);

        if (!res.Success)
        {
            StatusBannerHelper.SetError(ExportOverlayBanner, TxtExportOverlayBanner, res.Message);
            ExportOverlayBanner.Visibility = Visibility.Visible;
            SetStatusError(res.Message);
            return;
        }

        _lastExportDir = res.OutputDir;
        BtnOpenExportOutput.IsEnabled = Directory.Exists(_lastExportDir);

        if (res.RetainedSharedNotes.Count > 0)
        {
            TxtExportRetainedHeader.Text = $"因仍被其他項目共用或受白名單保護而保留未刪（共 {res.RetainedSharedNotes.Count} 項）：";
            TxtExportResultDetail.Text = "• " + string.Join("\n• ", res.RetainedSharedNotes);
            PanelExportResultDetail.Visibility = Visibility.Visible;
        }
        else
        {
            PanelExportResultDetail.Visibility = Visibility.Collapsed;
        }

        if (deleteExclusive)
            await RunScanAsync(_report.AppRootDir, keepPage: false);

        StatusBannerHelper.SetSuccess(ExportOverlayBanner, TxtExportOverlayBanner, res.Message);
        ExportOverlayBanner.Visibility = Visibility.Visible;
        SaveFeedbackHelper.ShowSavedFeedback(BtnExecuteExport, "已匯出!", 2400);
        SetStatusSuccess(res.Message);
    }

    private void BtnOpenExportOutput_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_lastExportDir) && Directory.Exists(_lastExportDir))
            SaveFeedbackHelper.OpenOutputLocation(_lastExportDir, selectFile: false);
    }

    // === 浮層 4：自訂白名單管理 ===

    private void BtnAuditManageWhitelist_Click(object sender, RoutedEventArgs e)
    {
        WhitelistOverlayBanner.Visibility = Visibility.Collapsed;
        RefreshWhitelistGrid();
        OverlayWhitelist.Visibility = Visibility.Visible;
    }

    private void BtnCloseWhitelistOverlay_Click(object sender, RoutedEventArgs e)
    {
        OverlayWhitelist.Visibility = Visibility.Collapsed;
    }

    private void RefreshWhitelistGrid()
    {
        GridWhitelistRules.ItemsSource = ModAnalyzerService.LoadWhitelist();
    }

    private async void BtnAddWhitelistRule_Click(object sender, RoutedEventArgs e)
    {
        string rule = TxtNewWhitelistRule.Text.Trim();
        if (string.IsNullOrWhiteSpace(rule)) return;

        if (ModAnalyzerService.AddWhitelistRule(rule))
        {
            TxtNewWhitelistRule.Text = string.Empty;
            if (_report != null)
                await RunScanAsync(_report.AppRootDir, keepPage: true);
            else
                RefreshWhitelistGrid();
            ShowInlineBanner(WhitelistOverlayBanner, TxtWhitelistOverlayBanner, $"已新增白名單規則：{rule}", isSuccess: true);
        }
        else
        {
            ShowInlineBanner(WhitelistOverlayBanner, TxtWhitelistOverlayBanner, "規則已存在或格式無效。");
        }
    }

    private async void BtnRemoveWhitelistRule_Click(object sender, RoutedEventArgs e)
    {
        if (GridWhitelistRules.SelectedItem is not string rule) return;
        if (ModAnalyzerService.RemoveWhitelistRule(rule))
        {
            if (_report != null)
                await RunScanAsync(_report.AppRootDir, keepPage: true);
            else
                RefreshWhitelistGrid();
            ShowInlineBanner(WhitelistOverlayBanner, TxtWhitelistOverlayBanner, $"已移除白名單規則：{rule}", isSuccess: true);
        }
    }

    // === 浮層 5：Steam 原版基準指紋 ===

    private void RefreshBaselineUiState()
    {
        var summary = ModAnalyzerService.GetBaselineSummary();
        bool has = summary.HasBaseline;

        if (has)
        {
            string localTime = summary.CreatedAtUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "-";
            TxtBaselineStatus.Text = $"已建立原版基準：共收錄 {summary.FileCount} 個原版檔案\n建立時間：{localTime}\n來源路徑：{summary.SourcePath}";
            BtnOpenBaseline.Content = $"原版基準 ({summary.FileCount})";
            BtnWelcomeBaseline.Content = $"更新 Steam 原版基準 ({summary.FileCount} 檔)...";
        }
        else
        {
            TxtBaselineStatus.Text = "尚未建立 Steam 原版基準。";
            BtnOpenBaseline.Content = "原版基準...";
            BtnWelcomeBaseline.Content = "先設定 Steam 原版基準...";
        }

        BtnClearBaseline.IsEnabled = has;
        ChkCatalogOnlyModChanged.IsEnabled = has;
        ChkCatalogOnlyModChanged.ToolTip = has ? "只顯示相較於 Steam 原版有新增或修改的物件" : "需先設定 Steam 原版基準";
        if (!has) ChkCatalogOnlyModChanged.IsChecked = false;

        ChkAuditHideVanilla.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        ChkExcludeUnchangedVanilla.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BtnOpenBaseline_Click(object sender, RoutedEventArgs e)
    {
        RefreshBaselineUiState();
        OverlayBaseline.Visibility = Visibility.Visible;
        BaselineOverlayBanner.Visibility = Visibility.Collapsed;
    }

    private void BtnCloseBaselineOverlay_Click(object sender, RoutedEventArgs e)
    {
        OverlayBaseline.Visibility = Visibility.Collapsed;
    }

    private async void BtnBuildBaseline_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "選擇乾淨未改動的 Steam 原版 resources\\app 資料夾"
        };

        if (dlg.ShowDialog() != true)
            return;

        SetLoading(true, "正在計算 Steam 原版檔案指紋...");
        ModVanillaBaselineSummary summary;
        try
        {
            var progress = new Progress<string>(msg => TxtLoadingMessage.Text = msg);
            summary = await Task.Run(() => ModAnalyzerService.BuildAndSaveVanillaBaseline(dlg.FolderName, progress));
        }
        catch (Exception ex)
        {
            SetLoading(false);
            ShowInlineBanner(BaselineOverlayBanner, TxtBaselineOverlayBanner, $"建立基準失敗：{ex.Message}", isError: true);
            return;
        }
        finally
        {
            SetLoading(false);
        }

        RefreshBaselineUiState();

        if (_report != null && _report.IsValid)
            await RunScanAsync(_report.AppRootDir, keepPage: true);

        ShowInlineBanner(BaselineOverlayBanner, TxtBaselineOverlayBanner, $"Steam 原版基準已建立：共收錄 {summary.FileCount} 個檔案。", isSuccess: true);
    }

    private async void BtnClearBaseline_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            "確定要清除本機保存的 Steam 原版基準指紋嗎？",
            "清除基準確認",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        ModAnalyzerService.ClearBaseline();
        RefreshBaselineUiState();

        if (_report != null && _report.IsValid)
            await RunScanAsync(_report.AppRootDir, keepPage: true);

        ShowInlineBanner(BaselineOverlayBanner, TxtBaselineOverlayBanner, "已清除 Steam 原版基準指紋。", isSuccess: true);
    }

    // === 畫布平移縮放事件轉發 ===

    private void ObjGraphViewport_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => _objGraphPanZoom.OnMouseLeftButtonDown(e);
    private void ObjGraphViewport_MouseMove(object sender, MouseEventArgs e) => _objGraphPanZoom.OnMouseMove(e);
    private void ObjGraphViewport_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => _objGraphPanZoom.OnMouseLeftButtonUp(e);
    private void ObjGraphViewport_MouseWheel(object sender, MouseWheelEventArgs e) => _objGraphPanZoom.OnMouseWheel(e);

    private void FileGraphViewport_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => _fileGraphPanZoom.OnMouseLeftButtonDown(e);
    private void FileGraphViewport_MouseMove(object sender, MouseEventArgs e) => _fileGraphPanZoom.OnMouseMove(e);
    private void FileGraphViewport_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => _fileGraphPanZoom.OnMouseLeftButtonUp(e);
    private void FileGraphViewport_MouseWheel(object sender, MouseWheelEventArgs e) => _fileGraphPanZoom.OnMouseWheel(e);

    // === 輔助方法 ===

    private void SetLoading(bool isLoading, string? msg = null)
    {
        if (!string.IsNullOrEmpty(msg))
            TxtLoadingMessage.Text = msg;
        LoadingOverlay.Visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetStatusSuccess(string msg)
    {
        StatusBannerHelper.SetSuccess(StatusBanner, TxtStatus, msg);
        StatusBanner.Visibility = Visibility.Visible;
    }

    private void SetStatusWarning(string msg)
    {
        StatusBannerHelper.SetWarning(StatusBanner, TxtStatus, msg);
        StatusBanner.Visibility = Visibility.Visible;
    }

    private void SetStatusError(string msg)
    {
        StatusBannerHelper.SetError(StatusBanner, TxtStatus, msg);
        StatusBanner.Visibility = Visibility.Visible;
    }

    private static void ShowInlineBanner(Border banner, TextBlock textBlock, string msg, bool isError = false, bool isSuccess = false)
    {
        if (isError) StatusBannerHelper.SetError(banner, textBlock, msg);
        else if (isSuccess) StatusBannerHelper.SetSuccess(banner, textBlock, msg);
        else StatusBannerHelper.SetWarning(banner, textBlock, msg);
        banner.Visibility = Visibility.Visible;
    }

    private static BitmapImage? LoadThumbnail(byte[]? bytes) =>
        bytes is { Length: > 0 } ? ImageLoadHelper.LoadFromBytes(bytes) : null;

    private static BitmapImage? LoadImageFromFile(string path) =>
        File.Exists(path) ? ImageLoadHelper.LoadFromFile(path) : null;

    private static bool IsImageExtension(string path)
    {
        string ext = System.IO.Path.GetExtension(path);
        return ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".webp", StringComparison.OrdinalIgnoreCase);
    }

    private static Brush GetObjectBorderBrush(ModObjectSummary obj)
    {
        if (obj.ErrorCount > 0) return BrushErrorBorder;
        if (obj.WarningCount > 0 || obj.NameMismatchCount > 0) return BrushWarnBorder;
        return BrushNormalBorder;
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    // === 內部畫布平移縮放控制器 ===

    private sealed class CanvasPanZoomController
    {
        private readonly Border _viewport;
        private readonly Canvas _canvas;
        private readonly ScaleTransform _scale = new(1, 1);
        private readonly TranslateTransform _translate = new(0, 0);

        private bool _isPanning;
        private Point _panStart;
        private double _startOffsetX;
        private double _startOffsetY;

        public CanvasPanZoomController(Border viewport, Canvas canvas)
        {
            _viewport = viewport;
            _canvas = canvas;

            var group = new TransformGroup();
            group.Children.Add(_scale);
            group.Children.Add(_translate);
            _canvas.RenderTransform = group;
        }

        public void FitContent()
        {
            double vw = _viewport.ActualWidth;
            double vh = _viewport.ActualHeight;
            double cw = _canvas.Width;
            double ch = _canvas.Height;

            if (vw <= 10 || vh <= 10 || double.IsNaN(cw) || double.IsNaN(ch) || cw <= 0 || ch <= 0)
                return;

            double scale = Math.Min(vw / cw, vh / ch) * 0.94;
            scale = Math.Clamp(scale, 0.25, 1.15);

            _scale.ScaleX = scale;
            _scale.ScaleY = scale;
            _translate.X = (vw - cw * scale) / 2.0;
            _translate.Y = (vh - ch * scale) / 2.0;
        }

        public void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            if (e.Handled) return;
            _isPanning = true;
            _panStart = e.GetPosition(_viewport);
            _startOffsetX = _translate.X;
            _startOffsetY = _translate.Y;
            _viewport.CaptureMouse();
            _viewport.Cursor = Cursors.SizeAll;
        }

        public void OnMouseMove(MouseEventArgs e)
        {
            if (!_isPanning) return;
            Point cur = e.GetPosition(_viewport);
            _translate.X = _startOffsetX + (cur.X - _panStart.X);
            _translate.Y = _startOffsetY + (cur.Y - _panStart.Y);
        }

        public void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            if (!_isPanning) return;
            _isPanning = false;
            _viewport.ReleaseMouseCapture();
            _viewport.Cursor = Cursors.Arrow;
        }

        public void OnMouseWheel(MouseWheelEventArgs e)
        {
            double oldScale = _scale.ScaleX;
            double factor = e.Delta > 0 ? 1.12 : 1.0 / 1.12;
            double newScale = Math.Clamp(oldScale * factor, 0.22, 2.5);
            if (Math.Abs(newScale - oldScale) < 0.0001) return;

            Point mousePos = e.GetPosition(_viewport);
            double logicalX = (mousePos.X - _translate.X) / oldScale;
            double logicalY = (mousePos.Y - _translate.Y) / oldScale;

            _scale.ScaleX = newScale;
            _scale.ScaleY = newScale;
            _translate.X = mousePos.X - logicalX * newScale;
            _translate.Y = mousePos.Y - logicalY * newScale;
            e.Handled = true;
        }
    }

    // === ViewModels ===

    private sealed class CatalogCardVm : INotifyPropertyChanged
    {
        private readonly BitmapImage? _staticThumbnail;
        private ImageSource? _activeThumbnail;
        private bool _isSelected;
        private bool _isMultiSelectMode;

        public ModObjectSummary Summary { get; }
        public ImageSource? Thumbnail => _activeThumbnail;
        public string ObjectName => Summary.ObjectName;
        public string Subtitle => $"[{Summary.Id}] {Summary.DataFileStem}";
        public string FullTooltip => $"{Summary.TypeLabel}｜{Summary.FileRef}\n影格：{Summary.FrameCount}｜錯誤：{Summary.ErrorCount}｜警告：{Summary.WarningCount}｜名稱不符：{Summary.NameMismatchCount}";

        public Brush CardBorderBrush => Summary.ErrorCount > 0
            ? BrushErrorBorder
            : (Summary.WarningCount > 0 || Summary.NameMismatchCount > 0 ? BrushWarnBorder : BrushNormalBorder);

        public Brush IssueBadgeBg => Summary.ErrorCount > 0 ? BrushErrorBadgeBg : BrushWarnBadgeBg;
        public string IssueBadgeText => Summary.IssueSummaryBadge;
        public Visibility HasIssueVisibility => Summary.HasIssues ? Visibility.Visible : Visibility.Collapsed;
        public Visibility MultiSelectVisibility => _isMultiSelectMode ? Visibility.Visible : Visibility.Collapsed;

        public bool IsMultiSelectMode
        {
            get => _isMultiSelectMode;
            set
            {
                if (_isMultiSelectMode == value) return;
                _isMultiSelectMode = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MultiSelectVisibility)));
            }
        }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }

        public CatalogCardVm(ModObjectSummary summary, BitmapImage? thumbnail, bool multiSelect)
        {
            Summary = summary;
            _staticThumbnail = thumbnail;
            _activeThumbnail = thumbnail;
            _isMultiSelectMode = multiSelect;
        }

        public void SetActiveThumbnail(ImageSource? frame)
        {
            _activeThumbnail = frame ?? _staticThumbnail;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
        }

        public void ResetThumbnail()
        {
            if (ReferenceEquals(_activeThumbnail, _staticThumbnail)) return;
            _activeThumbnail = _staticThumbnail;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed class AuditFileRowVm : INotifyPropertyChanged
    {
        private bool _isSelected;

        public ModAssetInventoryItem Item { get; }
        public string StatusBadge => string.IsNullOrEmpty(Item.VanillaStatusLabel) || Item.VanillaStatus == ModVanillaStatus.VanillaUnchanged
            ? Item.StatusBadge
            : $"{Item.StatusBadge}·{Item.VanillaStatusLabel}";
        public string RelativePath => Item.RelativePath;
        public string UsageTooltip => Item.UsageTooltip;

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }

        public AuditFileRowVm(ModAssetInventoryItem item)
        {
            Item = item;
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed class HoverAnimController
    {
        private sealed record PreparedFrame(BitmapSource Image, int DurationMs);

        private readonly DispatcherTimer _hoverDelayTimer;
        private readonly DispatcherTimer _frameTimer;
        private readonly Dictionary<string, List<PreparedFrame>> _cache = new(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<string> _cacheOrder = new();

        private CancellationTokenSource? _loadCts;
        private object? _activeTarget;
        private string? _pendingTxtPath;
        private int? _pendingActionId;
        private Action<ImageSource>? _applyFrame;
        private Action? _restoreStatic;
        private List<PreparedFrame>? _playingFrames;
        private int _frameIndex;

        public HoverAnimController(Dispatcher dispatcher)
        {
            _hoverDelayTimer = new DispatcherTimer(DispatcherPriority.Normal, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(120)
            };
            _hoverDelayTimer.Tick += HoverDelayTimer_Tick;

            _frameTimer = new DispatcherTimer(DispatcherPriority.Render, dispatcher);
            _frameTimer.Tick += FrameTimer_Tick;
        }

        public void RequestPlay(
            object targetKey,
            string txtPath,
            int? actionId,
            Action<ImageSource> applyFrame,
            Action restoreStatic)
        {
            StopAll();

            _activeTarget = targetKey;
            _pendingTxtPath = txtPath;
            _pendingActionId = actionId;
            _applyFrame = applyFrame;
            _restoreStatic = restoreStatic;

            string key = BuildCacheKey(txtPath, actionId);
            if (_cache.TryGetValue(key, out var cachedFrames))
            {
                StartPlayback(cachedFrames);
                return;
            }

            _hoverDelayTimer.Start();
        }

        public void StopIfTarget(object targetKey)
        {
            if (ReferenceEquals(_activeTarget, targetKey))
                StopAll();
        }

        public void StopAll()
        {
            _hoverDelayTimer.Stop();
            _frameTimer.Stop();
            _loadCts?.Cancel();
            _loadCts?.Dispose();
            _loadCts = null;

            _playingFrames = null;
            _frameIndex = 0;

            var restore = _restoreStatic;
            _activeTarget = null;
            _pendingTxtPath = null;
            _pendingActionId = null;
            _applyFrame = null;
            _restoreStatic = null;

            restore?.Invoke();
        }

        public void ClearCache()
        {
            StopAll();
            _cache.Clear();
            _cacheOrder.Clear();
        }

        private async void HoverDelayTimer_Tick(object? sender, EventArgs e)
        {
            _hoverDelayTimer.Stop();
            if (_activeTarget == null || string.IsNullOrWhiteSpace(_pendingTxtPath))
                return;

            object targetSnapshot = _activeTarget;
            string txtPath = _pendingTxtPath;
            int? actionId = _pendingActionId;

            _loadCts?.Cancel();
            _loadCts?.Dispose();
            _loadCts = new CancellationTokenSource();
            CancellationToken ct = _loadCts.Token;

            List<PreparedFrame> prepared;
            try
            {
                prepared = await Task.Run(() =>
                {
                    if (ct.IsCancellationRequested)
                        return new List<PreparedFrame>();

                    var rawFrames = ModAnalyzerService.LoadHoverAnimationFrames(txtPath, actionId, maxFrames: 18, targetEdge: 64);
                    var list = new List<PreparedFrame>(rawFrames.Count);
                    foreach (var f in rawFrames)
                    {
                        if (ct.IsCancellationRequested) break;
                        var bmp = BitmapSource.Create(
                            f.PixelWidth,
                            f.PixelHeight,
                            96,
                            96,
                            PixelFormats.Pbgra32,
                            null,
                            f.BgraPremulPixels,
                            f.PixelWidth * 4);
                        bmp.Freeze();
                        int ms = Math.Clamp(f.WaitTicks * 45, 70, 320);
                        list.Add(new PreparedFrame(bmp, ms));
                    }
                    return list;
                }, ct);
            }
            catch
            {
                return;
            }

            if (ct.IsCancellationRequested || !ReferenceEquals(_activeTarget, targetSnapshot) || prepared.Count <= 1)
                return;

            string key = BuildCacheKey(txtPath, actionId);
            if (!_cache.ContainsKey(key))
            {
                _cache[key] = prepared;
                _cacheOrder.Enqueue(key);
                while (_cacheOrder.Count > 14)
                {
                    string oldest = _cacheOrder.Dequeue();
                    _cache.Remove(oldest);
                }
            }

            StartPlayback(prepared);
        }

        private void StartPlayback(List<PreparedFrame> frames)
        {
            if (frames.Count <= 1 || _applyFrame == null) return;

            _playingFrames = frames;
            _frameIndex = 0;
            _applyFrame(frames[0].Image);
            _frameTimer.Interval = TimeSpan.FromMilliseconds(frames[0].DurationMs);
            _frameTimer.Start();
        }

        private void FrameTimer_Tick(object? sender, EventArgs e)
        {
            if (_playingFrames == null || _playingFrames.Count == 0 || _applyFrame == null)
            {
                _frameTimer.Stop();
                return;
            }

            _frameIndex = (_frameIndex + 1) % _playingFrames.Count;
            var cur = _playingFrames[_frameIndex];
            _applyFrame(cur.Image);
            _frameTimer.Interval = TimeSpan.FromMilliseconds(cur.DurationMs);
        }

        private static string BuildCacheKey(string txtPath, int? actionId) =>
            $"{txtPath}::{(actionId.HasValue ? actionId.Value.ToString() : "default")}";
    }

    private void AuditRowCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        UpdateAuditBackupButtonState();
    }

    private void UpdateAuditBackupButtonState()
    {
        bool orphanMode = RbAuditOrphans.IsChecked == true;
        int checkedCount = orphanMode
            ? _allAuditRows.Count(r => r.IsSelected && !r.Item.IsUsed && !r.Item.IsWhitelisted)
            : 0;

        if (checkedCount > 0)
        {
            BtnAuditMoveBackup.Content = $"移至備份夾 ({checkedCount})";
            BtnAuditMoveBackup.IsEnabled = true;
            return;
        }

        bool canMoveCurrent = _currentAuditFile != null &&
                              !_currentAuditFile.Item.IsUsed &&
                              !_currentAuditFile.Item.IsWhitelisted;

        BtnAuditMoveBackup.Content = "移至此檔至備份夾";
        BtnAuditMoveBackup.IsEnabled = canMoveCurrent;
    }
}