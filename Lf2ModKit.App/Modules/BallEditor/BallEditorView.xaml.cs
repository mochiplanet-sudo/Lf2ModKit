using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Lf2ModKit.App.Common;
using Lf2ModKit.App.Modules.CharacterEditor;
using Lf2ModKit.Core.BallEditor;
using Lf2ModKit.Core.CharacterEditor;
using Lf2ModKit.Core.FrameEditing;
using Lf2ModKit.Core.FrameInspector;
using Microsoft.Win32;
using Path = System.IO.Path;

namespace Lf2ModKit.App.Modules.BallEditor;

public partial class BallEditorView : UserControl
{
    private const string MultiValueMarker = "(多值)";

    private static readonly Brush ActiveBtnBg = CreateFrozenBrush(0x3A, 0x3A, 0x46);
    private static readonly Brush ActiveBtnBorder = CreateFrozenBrush(0x56, 0x9C, 0xD6);
    private static readonly Brush BodyTitleBrush = CreateFrozenBrush(0x4F, 0xC3, 0xF7);
    private static readonly Brush ItrTitleBrush = CreateFrozenBrush(0xFF, 0x52, 0x52);
    private static readonly Brush PopupHeaderBrush = CreateFrozenBrush(0xA8, 0xA8, 0xB4);

    private static readonly HashSet<string> CommonHitHeaderKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "hit_a", "hit_d", "hit_j", "hit_Fa"
    };

    private sealed record EditTargetItem(EditTargetRef Target, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record FrameListEntry(int Id, string Text)
    {
        public override string ToString() => Text;
    }

    private sealed record CachedBallSprite(BitmapImage? Bitmap, int PixelWidth, int PixelHeight, double Scale);

    private readonly Lf2SpriteSheetService _spriteService = new();
    private readonly ExternalOverlayAssetService _refAssetService = new();
    private readonly BallCatalogService _catalogService = new();
    private readonly FrameEditSession _session = new();
    private readonly FrameStageController _stage;

    private readonly Dictionary<int, SheetPreviewGroup> _sheetPickerCache = new();
    private readonly Dictionary<(string TxtPath, string? RootDir, int FrameId), BitmapImage?> _refBitmapCache = new();
    private readonly Dictionary<(string TxtPath, string? RootDir, int PicId), CachedBallSprite> _ballBitmapCache = new();
    private readonly Dictionary<TextBox, string> _loadedFieldSnapshots = new();
    private readonly List<Lf2ObjectCatalogEntry> _objectCatalog = new();
    private readonly List<FrameClipboardItem> _frameClipboard = new();
    private readonly Stack<int> _navHistory = new();

    private ExternalOverlayAsset? _refAsset;
    private string? _lastSavedTxtPath;
    private int? _detectedBallOid;
    private double _currentDrawScale = 1.0;

    // 唯讀參考底圖 Alt+拖曳偏移
    private double _refOffsetX;
    private double _refOffsetY;
    private bool _isRefDragging;
    private Point _refDragStartStagePos;
    private double _refDragOrigX;
    private double _refDragOrigY;

    // 播放與飛→碰試播狀態
    private DispatcherTimer? _playTimer;
    private int _playTickCountdown;
    private int _playAnchorIndex;
    private string _playAnchorActionName = "-";
    private bool _playUsedNextChain;
    private bool _playAnchorStartedWithTerminal;
    private int? _collisionTargetFrameId;
    private bool _collisionSwitched;
    private int _playTicksInFlight;
    private double _simOffsetX;
    private double _simOffsetY;
    private int _simVelX;
    private int _simVelY;

    private bool _isInitialized;
    private bool _suppressListSelection;
    private bool _suppressEditorList;
    private bool _suppressEditorFields;
    private bool _suppressHeaderFields;
    private bool _suppressRefCombo;
    private bool _isProgrammaticNav;

    public BallEditorView()
    {
        InitializeComponent();

        _stage = new FrameStageController(Viewport);
        _stage.StageCursorMoved += OnStageCursorMoved;
        _stage.TargetSelected += OnStageTargetSelected;
        _stage.UndoSnapshotRequested += OnStageUndoSnapshotRequested;
        _stage.DragPreviewChanged += OnStageDragPreviewChanged;
        _stage.DragCommitted += OnStageDragCommitted;
        _stage.NewBoxDrawn += OnStageNewBoxDrawn;

        Viewport.PreviewMouseLeftButtonDown += OnViewportPreviewMouseLeftButtonDown;
        Viewport.PreviewMouseMove += OnViewportPreviewMouseMove;
        Viewport.PreviewMouseLeftButtonUp += OnViewportPreviewMouseLeftButtonUp;
        Viewport.LostMouseCapture += OnViewportLostMouseCapture;

        Viewport.PreviewMouseLeftButtonDown += (_, _) =>
        {
            if (!IsKeyboardFocusWithin || Keyboard.FocusedElement is TextBoxBase)
            {
                Focus();
            }
        };

        _isInitialized = true;
        UpdateToolModeVisuals();
        LoadHeaderIntoInspector();
        LoadSelectedTargetIntoInspector();
    }

    private void UserControl_Unloaded(object sender, RoutedEventArgs e)
    {
        CloseAllPopups();
        StopPlayback();
        CancelRefDrag();
    }

    private void CloseAllPopups() => PopupIncomingSources.IsOpen = false;

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    // === 鍵盤快捷鍵 ===

    private void UserControl_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_isInitialized || _session.Document == null) return;

        bool isEditableTextBox = Keyboard.FocusedElement is TextBoxBase tb && !tb.IsReadOnly;

        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (e.Key == Key.S) { Focus(); SaveTxt(); e.Handled = true; return; }
            if (!isEditableTextBox && e.Key == Key.Z) { PerformUndo(); e.Handled = true; return; }
            if (!isEditableTextBox && e.Key == Key.Y) { PerformRedo(); e.Handled = true; return; }
            if (!isEditableTextBox && ListFrames.IsKeyboardFocusWithin)
            {
                if (e.Key == Key.C) { CopySelectedFrames(); e.Handled = true; return; }
                if (e.Key == Key.X) { CutSelectedFrames(); e.Handled = true; return; }
                if (e.Key == Key.V) { PasteFrames(); e.Handled = true; return; }
            }
            if (!isEditableTextBox && e.Key == Key.D) { DuplicateSelectedTarget(mirror: false); e.Handled = true; return; }
        }

        if (e.Key == Key.Escape)
        {
            CloseAllPopups();
            CancelRefDrag();
            _stage.ToolMode = CanvasToolMode.SelectAndEdit;
            UpdateToolModeVisuals();
            Viewport.SetViewportCursor(null);
            Focus();
            e.Handled = true;
            return;
        }

        if (isEditableTextBox) return;

        if (e.Key == Key.PageUp) { StepFrame(-1); e.Handled = true; return; }
        if (e.Key == Key.PageDown) { StepFrame(+1); e.Handled = true; return; }
        if (e.Key == Key.Space) { TogglePlayback(collisionTargetId: null); e.Handled = true; return; }

        if (e.Key == Key.Delete)
        {
            if (ListFrames.IsKeyboardFocusWithin) DeleteSelectedFrames();
            else DeleteSelectedTarget();
            e.Handled = true;
            return;
        }

        if (!ListFrames.IsKeyboardFocusWithin && !ListEditTargets.IsKeyboardFocusWithin)
        {
            int step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 5 : 1;
            int dx = e.Key == Key.Left ? -step : (e.Key == Key.Right ? step : 0);
            int dy = e.Key == Key.Up ? -step : (e.Key == Key.Down ? step : 0);
            if (dx != 0 || dy != 0)
            {
                NudgeSelectedTarget(dx, dy);
                e.Handled = true;
            }
        }
    }

    private void OnStageCursorMoved(int x, int y, bool inside) =>
        TxtCursorCoord.Text = inside ? $"游標: ({x}, {y})" : "游標: —";

    // === 模式與圖層開關 ===

    private void BtnModeSelect_Click(object sender, RoutedEventArgs e)
    {
        _stage.ToolMode = CanvasToolMode.SelectAndEdit;
        UpdateToolModeVisuals();
        Viewport.SetViewportCursor(null);
    }

    private void BtnModeDrawBdy_Click(object sender, RoutedEventArgs e)
    {
        StopPlayback();
        _stage.ToolMode = CanvasToolMode.DrawNewBdy;
        UpdateToolModeVisuals();
        Viewport.SetViewportCursor(Cursors.Cross);
        SetStatusSuccess("手拉受擊框模式：在畫布按住左鍵拖曳拉出矩形（按 Esc 取消）。");
    }

    private void BtnModeDrawItr_Click(object sender, RoutedEventArgs e)
    {
        StopPlayback();
        _stage.ToolMode = CanvasToolMode.DrawNewItr;
        UpdateToolModeVisuals();
        Viewport.SetViewportCursor(Cursors.Cross);
        SetStatusSuccess("手拉攻擊框模式：在畫布按住左鍵拖曳拉出矩形（按 Esc 取消）。");
    }

    private void UpdateToolModeVisuals()
    {
        if (!_isInitialized) return;
        BtnModeSelect.ClearValue(BackgroundProperty);
        BtnModeSelect.ClearValue(BorderBrushProperty);
        BtnModeDrawBdy.ClearValue(BackgroundProperty);
        BtnModeDrawBdy.ClearValue(BorderBrushProperty);
        BtnModeDrawItr.ClearValue(BackgroundProperty);
        BtnModeDrawItr.ClearValue(BorderBrushProperty);

        Button active = _stage.ToolMode switch
        {
            CanvasToolMode.DrawNewBdy => BtnModeDrawBdy,
            CanvasToolMode.DrawNewItr => BtnModeDrawItr,
            _ => BtnModeSelect
        };
        active.Background = ActiveBtnBg;
        active.BorderBrush = ActiveBtnBorder;
    }

    private void OverlayOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        SyncStageLayerFlags();
        _stage.RedrawVectorOverlay();
    }

    private void OnionOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        SyncStageLayerFlags();
        RefreshOnionSkinOnly();
    }

    private void AnchorOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        SyncStageLayerFlags();
        _stage.RefreshAnchorMode();
        _stage.FitView(includeOverlayBounds: true);
    }

    private void PlaySimulateOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        if (ChkPlaySimulateMove.IsChecked != true && (_playTimer == null || !_playTimer.IsEnabled))
        {
            _simOffsetX = 0;
            _simOffsetY = 0;
        }
    }

    private void SyncStageLayerFlags()
    {
        _stage.ShowCenter = ChkShowCenter.IsChecked == true;
        _stage.ShowBdy = ChkShowBdy.IsChecked == true;
        _stage.ShowItr = ChkShowItr.IsChecked == true;
        _stage.ShowPoints = ChkShowPoints.IsChecked == true;
        _stage.ShowLabels = ChkShowLabels.IsChecked == true;
        _stage.ShowOnionSkin = ChkOnionSkin.IsChecked == true;
        _stage.AnchorToCenter = ChkAnchorCenter.IsChecked == true;
    }

    private void BtnReloadImages_Click(object sender, RoutedEventArgs e)
    {
        _spriteService.ClearCache();
        _refAssetService.ClearCache();
        _catalogService.ClearCache();
        _refBitmapCache.Clear();
        _ballBitmapCache.Clear();
        _sheetPickerCache.Clear();
        RenderCurrentFrame();
        SetStatusSuccess("已清空圖片快取並重新渲染目前影格。");
    }

    // === 開檔、拖放與 _data.txt oid 反查 ===

    private void File_PreviewDragOver(object sender, DragEventArgs e) =>
        FileDropHelper.HandleDragOver(e, allowFiles: true, allowDirectories: true);

    private void Main_PreviewDrop(object sender, DragEventArgs e)
    {
        if (!FileDropHelper.TryGetDroppedPath(e, out string path, out bool isDir, allowFiles: true, allowDirectories: true))
            return;

        e.Handled = true;
        if (!isDir)
        {
            LoadBallTxt(path);
        }
        else
        {
            _session.SpriteRootDir = path;
            _spriteService.ClearCache();
            _ballBitmapCache.Clear();
            _sheetPickerCache.Clear();
            string? warn = RenderCurrentFrame();
            if (warn == null) SetStatusSuccess($"已設定氣功圖檔目錄：{path}");
            else SetStatusError($"已設定圖檔目錄：{path}，但目前影格{warn}。");
        }
    }

    private void Ref_PreviewDrop(object sender, DragEventArgs e)
    {
        if (!FileDropHelper.TryGetDroppedPath(e, out string path, out bool isDir, allowFiles: true, allowDirectories: true))
            return;

        e.Handled = true;
        if (!isDir)
        {
            LoadReferenceTxt(path);
        }
        else if (_refAsset != null)
        {
            _refAsset = _refAsset with { SpriteRootDir = path };
            _refAssetService.ClearCache();
            _catalogService.ClearCache();
            _refBitmapCache.Clear();
            RefreshRefOverlayOnly();
            SetStatusSuccess($"已設定參考底圖目錄：{path}");
        }
        else
        {
            SetStatusWarning("請先匯入參考角色 .txt，再指定圖檔資料夾。");
        }
    }

    private void BtnOpenTxt_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "選擇要編輯的氣功／飛行道具設定檔 (.txt)",
            Filter = "LF2 文字設定檔 (*.txt)|*.txt|所有檔案 (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true) LoadBallTxt(dlg.FileName);
    }

    private void BtnReloadTxt_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_session.LoadedTxtPath) || !File.Exists(_session.LoadedTxtPath))
        {
            SetStatusError("尚未載入可重載的氣功 .txt 檔案。");
            return;
        }
        if (_session.IsDirty &&
            MessageBox.Show("目前氣功檔有尚未儲存的變更，確定要捨棄並從硬碟重讀嗎？", "確認重載 .txt",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        int? prevId = _session.GetFrame(GetPrimarySelectedFrameIndex())?.Id;
        LoadBallTxt(_session.LoadedTxtPath, preserveViewState: true, targetFrameId: prevId);
    }

    private void BtnOpenRoot_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "選擇圖檔根目錄 (_res_pngs 或 sprite)",
            InitialDirectory = _session.SpriteRootDir
                ?? (_session.LoadedTxtPath != null ? Path.GetDirectoryName(_session.LoadedTxtPath) : null)
        };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            _session.SpriteRootDir = dlg.FolderName;
            _spriteService.ClearCache();
            _ballBitmapCache.Clear();
            _sheetPickerCache.Clear();
            string? warn = RenderCurrentFrame();
            if (warn == null) SetStatusSuccess($"氣功圖檔根目錄已設為：{dlg.FolderName}");
            else SetStatusError($"圖檔根目錄已設為：{dlg.FolderName}，但目前影格{warn}。");
        }
    }

    private void LoadBallTxt(string filePath, bool preserveViewState = false, int? targetFrameId = null)
    {
        CloseAllPopups();
        StopPlayback();
        CancelRefDrag();

        if (!_session.LoadFromFile(filePath, _spriteService, out string? error) || _session.Document == null)
        {
            SetStatusError(error ?? "讀取設定檔失敗。");
            return;
        }

        _sheetPickerCache.Clear();
        _ballBitmapCache.Clear();
        _navHistory.Clear();
        RefreshObjectCatalogAndDetectedOid(filePath);

        int selectIdx = 0;
        if (targetFrameId.HasValue)
        {
            int found = _session.FindIndexById(targetFrameId.Value);
            if (found >= 0) selectIdx = found;
        }

        PopulateFrameList(selectIdx);
        if (ListFrames.SelectedItem != null) ListFrames.ScrollIntoView(ListFrames.SelectedItem);

        UpdateSessionUiState();
        LoadHeaderIntoInspector();
        RefreshEditTargetList(new EditTargetRef(EditTargetKind.Frame, 0));

        if (!preserveViewState) Viewport.IsFitToView = true;

        string? imgWarning = RenderCurrentFrame();
        if (!preserveViewState) _stage.FitView(includeOverlayBounds: true);

        Lf2ParsedDocument doc = _session.Document;
        string fmt = doc.Format == Lf2DataFormat.Remastered ? "LF2R 新版" : "經典舊版";
        string oidNote = _detectedBallOid.HasValue ? $"｜oid={_detectedBallOid.Value}" : string.Empty;

        if (imgWarning != null)
            SetStatusWarning($"已載入 [{fmt}] {doc.Header.Name}{oidNote}（共 {doc.Frames.Count} 格），但{imgWarning}。");
        else
            SetStatusSuccess($"{(preserveViewState ? "已重載" : "已載入")} [{fmt}] {doc.Header.Name}{oidNote}（共 {doc.Frames.Count} 格）。");
    }

    private void RefreshObjectCatalogAndDetectedOid(string ballTxtPath)
    {
        string? manifestPath = BallCatalogService.FindDataManifestFile(ballTxtPath);
        if (manifestPath != null)
        {
            _objectCatalog.Clear();
            _objectCatalog.AddRange(BallCatalogService.LoadObjectCatalog(manifestPath));
        }

        if (BallCatalogService.TryResolveObjectIdForTxt(_objectCatalog, ballTxtPath, out int oid))
        {
            _detectedBallOid = oid;
            TxtDetectedOid.Text = $"oid: {oid}";
        }
        else
        {
            _detectedBallOid = null;
            TxtDetectedOid.Text = "oid: —";
        }
    }

    // === 唯讀參考角色底圖 ===

    private void BtnOpenRefTxt_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "選擇唯讀參考角色或來源檔 (.txt)",
            Filter = "LF2 文字設定檔 (*.txt)|*.txt|所有檔案 (*.*)|*.*",
            InitialDirectory = _refAsset != null
                ? Path.GetDirectoryName(_refAsset.TxtPath)
                : (_session.LoadedTxtPath != null ? Path.GetDirectoryName(_session.LoadedTxtPath) : null)
        };
        if (dlg.ShowDialog() == true) LoadReferenceTxt(dlg.FileName);
    }

    private void LoadReferenceTxt(string filePath)
    {
        ExternalOverlayAsset? asset = _refAssetService.LoadAsset(filePath, _session.SpriteRootDir, out string? error);
        if (asset == null) { SetStatusError(error ?? "載入參考底圖失敗。"); return; }

        _refAsset = asset;
        _refBitmapCache.Clear();
        _refOffsetX = 0;
        _refOffsetY = 0;
        BtnResetRefOffset.IsEnabled = false;

        int initialIdx = FindBestReferenceFrameIndex(asset.Document);
        var labels = asset.Document.Frames.Select(f =>
        {
            int oCount = f.Points.Count(p => string.Equals(p.Tag, "o", StringComparison.OrdinalIgnoreCase));
            return oCount > 0 ? $"f{f.Id} {f.DisplayName} [氣功×{oCount}]" : $"f{f.Id} {f.DisplayName}";
        }).ToList();

        _suppressRefCombo = true;
        CmbRefFrames.ItemsSource = labels;
        CmbRefFrames.SelectedIndex = Math.Clamp(initialIdx, 0, Math.Max(0, labels.Count - 1));
        CmbRefFrames.IsEnabled = true;
        _suppressRefCombo = false;

        if (ChkShowRefOverlay.IsChecked != true) ChkShowRefOverlay.IsChecked = true;
        else RefreshRefOverlayOnly();

        Lf2Frame sel = asset.Document.Frames[CmbRefFrames.SelectedIndex];
        SetStatusSuccess($"已載入唯讀參考底圖：{asset.DisplayName} f{sel.Id}（按住 Alt+左鍵拖曳可微調預覽位置）。");
    }

    private int FindBestReferenceFrameIndex(Lf2ParsedDocument doc)
    {
        if (_detectedBallOid.HasValue)
        {
            for (int i = 0; i < doc.Frames.Count; i++)
            {
                if (doc.Frames[i].Points.Any(p => string.Equals(p.Tag, "o", StringComparison.OrdinalIgnoreCase) && p.SubValue == _detectedBallOid.Value))
                    return i;
            }
        }
        for (int i = 0; i < doc.Frames.Count; i++)
        {
            if (doc.Frames[i].Points.Any(p => string.Equals(p.Tag, "o", StringComparison.OrdinalIgnoreCase)))
                return i;
        }
        return 0;
    }

    private void CmbRefFrames_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitialized && !_suppressRefCombo) RefreshRefOverlayOnly();
    }

    private void RefOverlayOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitialized) RefreshRefOverlayOnly();
    }

    private void BtnResetRefOffset_Click(object sender, RoutedEventArgs e)
    {
        _refOffsetX = 0;
        _refOffsetY = 0;
        BtnResetRefOffset.IsEnabled = false;
        RefreshRefOverlayOnly();
    }

    private void OnViewportPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_refAsset == null || ChkShowRefOverlay.IsChecked != true || !Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))
            return;
        if (e.OriginalSource is DependencyObject dep && FindVisualAncestor<ButtonBase>(dep) != null)
            return;

        _isRefDragging = true;
        _refDragStartStagePos = Viewport.GetStagePosition(e);
        _refDragOrigX = _refOffsetX;
        _refDragOrigY = _refOffsetY;
        Viewport.SetViewportCursor(Cursors.SizeAll);
        Viewport.CaptureViewportMouse();
        e.Handled = true;
    }

    private void OnViewportPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isRefDragging) return;
        Point curPos = Viewport.GetStagePosition(e);
        double scale = Math.Max(0.1, _currentDrawScale);
        _refOffsetX = Math.Round(_refDragOrigX + (curPos.X - _refDragStartStagePos.X) / scale);
        _refOffsetY = Math.Round(_refDragOrigY + (curPos.Y - _refDragStartStagePos.Y) / scale);
        BtnResetRefOffset.IsEnabled = _refOffsetX != 0 || _refOffsetY != 0;
        RefreshRefOverlayOnly();
        e.Handled = true;
    }

    private void OnViewportPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isRefDragging) { CancelRefDrag(); e.Handled = true; }
    }

    private void OnViewportLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isRefDragging) CancelRefDrag();
    }

    private void CancelRefDrag()
    {
        if (!_isRefDragging) return;
        _isRefDragging = false;
        Viewport.ReleaseViewportMouseCapture();
        Viewport.SetViewportCursor(null);
    }

    private static T? FindVisualAncestor<T>(DependencyObject? dep) where T : DependencyObject
    {
        while (dep != null)
        {
            if (dep is T match) return match;
            dep = VisualTreeHelper.GetParent(dep);
        }
        return null;
    }

    // === 影格清單、多選追蹤與 ＋新增招式段落 ===

    private List<int> GetSelectedFrameIndices()
    {
        var indices = new List<int>();
        if (ListFrames.ItemsSource is List<FrameListEntry> entries)
        {
            foreach (object obj in ListFrames.SelectedItems)
            {
                if (obj is FrameListEntry entry)
                {
                    int idx = entries.IndexOf(entry);
                    if (idx >= 0) indices.Add(idx);
                }
            }
        }
        if (indices.Count == 0 && ListFrames.SelectedIndex >= 0) indices.Add(ListFrames.SelectedIndex);
        indices.Sort();
        return indices;
    }

    private int GetPrimarySelectedFrameIndex()
    {
        if (ListFrames.ItemsSource is List<FrameListEntry> entries && ListFrames.SelectedItems.Count > 0)
        {
            if (ListFrames.SelectedItems[^1] is FrameListEntry lastEntry)
            {
                int idx = entries.IndexOf(lastEntry);
                if (idx >= 0) return idx;
            }
        }
        return ListFrames.SelectedIndex;
    }

    private List<Lf2Frame> GetSelectedFrames(out List<int> indices, out int primaryIndex)
    {
        indices = GetSelectedFrameIndices();
        primaryIndex = GetPrimarySelectedFrameIndex();
        if (_session.Document == null) return [];

        if (primaryIndex < 0 && indices.Count > 0) primaryIndex = indices[^1];
        return indices
            .Where(i => i >= 0 && i < _session.Document.Frames.Count)
            .Select(i => _session.Document.Frames[i])
            .ToList();
    }

    private void PopulateFrameList(int selectIndex) =>
        PopulateFrameList([selectIndex], selectIndex);

    private void PopulateFrameList(IReadOnlyList<int> selectedIndices, int primaryIndex)
    {
        if (_session.Document == null) return;
        var entries = _session.Document.Frames.Select(f => new FrameListEntry(f.Id, FormatFrameListText(f))).ToList();

        _suppressListSelection = true;
        ListFrames.ItemsSource = entries;
        RestoreSelectionInternal(entries, selectedIndices, primaryIndex);
        _suppressListSelection = false;
    }

    private void RestoreSelectionInternal(List<FrameListEntry> entries, IReadOnlyList<int> selectedIndices, int primaryIndex)
    {
        if (entries.Count == 0) return;
        ListFrames.SelectedItems.Clear();

        var valid = selectedIndices.Where(i => i >= 0 && i < entries.Count).Distinct().ToList();
        if (valid.Count == 0) valid.Add(Math.Clamp(primaryIndex, 0, entries.Count - 1));

        int clampedPrimary = valid.Contains(primaryIndex) ? primaryIndex : valid[^1];
        foreach (int idx in valid)
        {
            if (idx != clampedPrimary) ListFrames.SelectedItems.Add(entries[idx]);
        }
        ListFrames.SelectedItems.Add(entries[clampedPrimary]);
    }

    private static string FormatFrameListText(Lf2Frame f)
    {
        string tag = BallCatalogService.GetBallStateTag(f.State);
        string tagPart = string.IsNullOrEmpty(tag) ? string.Empty : $" [{tag}]";
        return $"{f.Id,3} {f.DisplayName}{tagPart} (p:{f.Pic})";
    }

    private void RefreshFrameListEntries(IReadOnlyList<int> indicesToRefresh)
    {
        if (_session.Document == null || ListFrames.ItemsSource is not List<FrameListEntry> entries) return;

        var selected = GetSelectedFrameIndices();
        int primary = GetPrimarySelectedFrameIndex();

        _suppressListSelection = true;
        foreach (int idx in indicesToRefresh)
        {
            if (idx >= 0 && idx < entries.Count && idx < _session.Document.Frames.Count)
            {
                entries[idx] = new FrameListEntry(_session.Document.Frames[idx].Id, FormatFrameListText(_session.Document.Frames[idx]));
            }
        }
        ListFrames.Items.Refresh();
        RestoreSelectionInternal(entries, selected, primary);
        _suppressListSelection = false;
    }

    private void UpdateSessionUiState()
    {
        if (_session.LoadedTxtPath != null)
        {
            string fileName = Path.GetFileName(_session.LoadedTxtPath);
            string? parentDir = Path.GetFileName(Path.GetDirectoryName(_session.LoadedTxtPath));
            string shortPath = string.IsNullOrEmpty(parentDir) ? fileName : $@"..\{parentDir}\{fileName}";
            TxtFilePath.Text = _session.IsDirty ? $"*[已修改] {shortPath}" : shortPath;
            TxtFilePath.ToolTip = _session.LoadedTxtPath;
        }

        var selected = GetSelectedFrameIndices();
        int effectiveCount = selected.Count;
        bool hasDoc = _session.Document != null && effectiveCount > 0;
        int totalFrames = _session.Document?.Frames.Count ?? 0;

        BtnUndo.IsEnabled = _session.CanUndo;
        BtnRedo.IsEnabled = _session.CanRedo;
        BtnNavBack.IsEnabled = hasDoc;
        BtnNewActionBlock.IsEnabled = _session.Document != null;

        BtnCopyFrames.IsEnabled = hasDoc;
        BtnCutFrames.IsEnabled = hasDoc && effectiveCount < totalFrames;
        BtnPasteFrames.IsEnabled = _session.Document != null && _frameClipboard.Count > 0;
        BtnDeleteFrames.IsEnabled = hasDoc && effectiveCount < totalFrames;
        Lf2Frame? primaryFrame = _session.GetFrame(GetPrimarySelectedFrameIndex());
        bool hasHardcodedHit = _session.Document != null &&
            (_session.FindIndexById(10) >= 0 || _session.FindIndexById(40) >= 0 || _session.FindIndexById(20) >= 0);
        BtnPreviewCollision.IsEnabled = primaryFrame != null && primaryFrame.Id is >= 0 and < 50 && hasHardcodedHit;

        if (_session.Document != null && effectiveCount > 1)
        {
            var ids = selected.Select(i => _session.Document.Frames[i].Id);
            BannerMultiSelect.Visibility = Visibility.Visible;
            TxtMultiSelectHint.Text = $"已多選 {effectiveCount} 格（{FormatFrameIdList(ids)}）：編輯欄位或操作元件將同步覆寫至全部選取格。";
        }
        else
        {
            BannerMultiSelect.Visibility = Visibility.Collapsed;
        }
    }

    private void BtnNewActionBlock_Click(object sender, RoutedEventArgs e)
    {
        if (_session.Document == null) return;
        StopPlayback();
        CloseAllPopups();

        int suggestedId = BallCatalogService.FindNextAvailableBlockStartId(_session.Document, 50);
        var dlg = new NewBallActionWindow(suggestedId) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;

        IReadOnlyList<FrameClipboardItem> items = BallCatalogService.BuildNewActionClipboardItems(
            _session.Document, dlg.StartId, dlg.ActionName, dlg.FrameCount, dlg.SelectedPreset);

        int anchorIdx = _session.Document.Frames.Count - 1;
        if (!_session.PasteFramesAfter(anchorIdx, items, out IReadOnlyList<int> pastedIndices, out IReadOnlyList<int> pastedIds, out string? error))
        {
            SetStatusError(error ?? "新增招式段落失敗。");
            return;
        }

        PopulateFrameList(pastedIndices[0]);
        if (ListFrames.SelectedItem != null) ListFrames.ScrollIntoView(ListFrames.SelectedItem);
        UpdateSessionUiState();
        RefreshEditTargetList(new EditTargetRef(EditTargetKind.Frame, 0));
        RenderCurrentFrame();
        SetStatusSuccess($"已新增招式段落 [{dlg.ActionName}]（{FormatFrameIdList(pastedIds)}），可用 Ctrl+Z 復原。");
    }

    private void BtnCopyFrames_Click(object sender, RoutedEventArgs e) => CopySelectedFrames();
    private void BtnCutFrames_Click(object sender, RoutedEventArgs e) => CutSelectedFrames();
    private void BtnPasteFrames_Click(object sender, RoutedEventArgs e) => PasteFrames();
    private void BtnDeleteFrames_Click(object sender, RoutedEventArgs e) => DeleteSelectedFrames();

    private void CopySelectedFrames()
    {
        if (_session.Document == null) return;
        IReadOnlyList<FrameClipboardItem> items = _session.ExtractClipboardItems(GetSelectedFrameIndices());
        if (items.Count == 0) return;

        _frameClipboard.Clear();
        _frameClipboard.AddRange(items);
        UpdateSessionUiState();
        SetStatusSuccess($"已複製 {items.Count} 個影格（{FormatFrameIdList(items.Select(x => x.OriginalId))}）。");
    }

    private void CutSelectedFrames()
    {
        if (_session.Document == null) return;
        StopPlayback();
        CloseAllPopups();

        List<int> indices = GetSelectedFrameIndices();
        if (indices.Count == 0 || indices.Count >= _session.Document.Frames.Count)
        {
            SetStatusWarning("不能剪下全部影格，檔案中至少必須保留 1 個影格。");
            return;
        }

        IReadOnlyList<FrameClipboardItem> items = _session.ExtractClipboardItems(indices);
        if (items.Count == 0) return;
        if (!_session.DeleteFrames(indices, out int nextIdx, out int deletedCount, out string? error))
        {
            SetStatusError(error ?? "剪下影格失敗。");
            return;
        }

        _frameClipboard.Clear();
        _frameClipboard.AddRange(items);

        PopulateFrameList(nextIdx);
        if (ListFrames.SelectedItem != null) ListFrames.ScrollIntoView(ListFrames.SelectedItem);
        UpdateSessionUiState();
        RefreshEditTargetList(new EditTargetRef(EditTargetKind.Frame, 0));
        RenderCurrentFrame();
        SetStatusSuccess($"已剪下 {deletedCount} 個影格。");
    }

    private void PasteFrames()
    {
        if (_session.Document == null || _frameClipboard.Count == 0) return;
        StopPlayback();
        CloseAllPopups();

        List<int> selected = GetSelectedFrameIndices();
        int anchorIdx = selected.Count > 0 ? selected[^1] : (_session.Document.Frames.Count - 1);

        if (!_session.PasteFramesAfter(anchorIdx, _frameClipboard, out IReadOnlyList<int> pastedIndices, out IReadOnlyList<int> pastedIds, out string? error))
        {
            SetStatusError(error ?? "貼上影格失敗。");
            return;
        }

        PopulateFrameList(pastedIndices, pastedIndices[0]);
        if (ListFrames.SelectedItem != null) ListFrames.ScrollIntoView(ListFrames.SelectedItem);
        UpdateSessionUiState();
        RefreshEditTargetList(new EditTargetRef(EditTargetKind.Frame, 0));
        RenderCurrentFrame();
        SetStatusSuccess($"已貼上 {pastedIds.Count} 個影格（{FormatFrameIdList(pastedIds)}）。");
    }

    private void DeleteSelectedFrames()
    {
        if (_session.Document == null) return;
        StopPlayback();
        CloseAllPopups();

        List<int> indices = GetSelectedFrameIndices();
        if (indices.Count == 0 || indices.Count >= _session.Document.Frames.Count)
        {
            SetStatusWarning("不能刪除全部影格，檔案中至少必須保留 1 個影格。");
            return;
        }

        string msg = indices.Count == 1
            ? $"確定要刪除影格 f{_session.Document.Frames[indices[0]].Id} 嗎？（可用 Ctrl+Z 復原）"
            : $"確定要刪除選取的 {indices.Count} 個影格（{FormatFrameIdList(indices.Select(i => _session.Document.Frames[i].Id))}）嗎？";

        if (MessageBox.Show(msg, "確認刪除影格", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        if (!_session.DeleteFrames(indices, out int nextIdx, out int deletedCount, out string? error))
        {
            SetStatusError(error ?? "刪除影格失敗。");
            return;
        }

        PopulateFrameList(nextIdx);
        if (ListFrames.SelectedItem != null) ListFrames.ScrollIntoView(ListFrames.SelectedItem);
        UpdateSessionUiState();
        RefreshEditTargetList(new EditTargetRef(EditTargetKind.Frame, 0));
        RenderCurrentFrame();
        SetStatusSuccess($"已刪除 {deletedCount} 個影格。");
    }

    private static string FormatFrameIdList(IEnumerable<int> ids)
    {
        var list = ids.ToList();
        return list.Count <= 5
            ? string.Join(", ", list.Select(id => $"f{id}"))
            : $"{string.Join(", ", list.Take(4).Select(id => $"f{id}"))} … 共 {list.Count} 格";
    }

    // === 導覽、跟隨 Next、播放與飛→碰試播 ===

    private void ListFrames_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || _suppressListSelection) return;

        CloseAllPopups();
        if (!_isProgrammaticNav && (_playTimer == null || !_playTimer.IsEnabled) && _navHistory.Count > 0)
        {
            _navHistory.Clear();
        }

        EditTargetRef? prevTarget = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;
        RefreshEditTargetList(prevTarget);
        UpdateSessionUiState();
        string? warn = RenderCurrentFrame();
        if (warn != null) SetStatusWarning($"目前影格{warn}，請確認「圖目錄」。");
    }

    private void NavigateToFrameIndex(int targetIndex, bool pushHistory)
    {
        if (_session.Document == null || targetIndex < 0 || targetIndex >= _session.Document.Frames.Count)
            return;

        if (pushHistory)
        {
            Lf2Frame? cur = _session.GetFrame(GetPrimarySelectedFrameIndex());
            Lf2Frame target = _session.Document.Frames[targetIndex];
            if (cur != null && cur.Id != target.Id) _navHistory.Push(cur.Id);
        }

        _isProgrammaticNav = true;
        try
        {
            ListFrames.SelectedIndex = targetIndex;
            ListFrames.ScrollIntoView(ListFrames.SelectedItem);
        }
        finally
        {
            _isProgrammaticNav = false;
        }
    }

    private void StepFrame(int delta)
    {
        if (_session.Document == null || ListFrames.Items.Count == 0) return;
        int count = ListFrames.Items.Count;
        int cur = Math.Max(0, GetPrimarySelectedFrameIndex());
        NavigateToFrameIndex((cur + delta + count) % count, pushHistory: false);
    }

    private void BtnNavBack_Click(object sender, RoutedEventArgs e)
    {
        int curIdx = GetPrimarySelectedFrameIndex();
        if (_session.Document == null || curIdx < 0) return;
        StopPlayback();

        while (_navHistory.Count > 0)
        {
            int prevId = _navHistory.Pop();
            int idx = _session.FindIndexById(prevId);
            if (idx >= 0)
            {
                NavigateToFrameIndex(idx, pushHistory: false);
                SetStatusSuccess($"已退回至 f{prevId}。");
                return;
            }
        }

        Lf2Frame cur = _session.Document.Frames[curIdx];
        IReadOnlyList<IncomingFrameSource> sources = _session.FindIncomingSourcesInDocument(curIdx);

        if (sources.Count == 0)
        {
            SetStatusWarning($"f{cur.Id} [{cur.DisplayName}] 已是這組動作的起始影格，找不到指向它的來源。");
            return;
        }

        if (sources.Count == 1)
        {
            IncomingFrameSource src = sources[0];
            NavigateToFrameIndex(src.FrameIndex, pushHistory: false);
            SetStatusSuccess($"已退回至 f{src.FrameId} [{src.ActionName}]（{src.TriggerKey}）。");
            return;
        }

        PanelIncomingSources.Children.Clear();
        PanelIncomingSources.Children.Add(new TextBlock
        {
            Text = $"共有 {sources.Count} 處跳入 f{cur.Id}，選擇要退回的來源：",
            Foreground = PopupHeaderBrush,
            FontSize = 11,
            Margin = new Thickness(4, 2, 4, 4)
        });

        foreach (IncomingFrameSource src in sources)
        {
            IncomingFrameSource captured = src;
            var btn = new Button
            {
                Content = $"f{captured.FrameId} [{captured.ActionName}]  ({captured.TriggerKey})",
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(8, 4, 8, 4),
                Margin = new Thickness(0, 1, 0, 1)
            };
            btn.Click += (_, _) =>
            {
                PopupIncomingSources.IsOpen = false;
                NavigateToFrameIndex(captured.FrameIndex, pushHistory: false);
                SetStatusSuccess($"已依來源退回至 f{captured.FrameId} [{captured.ActionName}]。");
            };
            PanelIncomingSources.Children.Add(btn);
        }

        PopupIncomingSources.IsOpen = true;
    }

    private void BtnFollowNext_Click(object sender, RoutedEventArgs e)
    {
        int curIdx = GetPrimarySelectedFrameIndex();
        Lf2Frame? cur = _session.GetFrame(curIdx);
        if (cur == null || _session.Document == null) return;
        StopPlayback();

        if (cur.Next == 1000) { SetStatusWarning($"f{cur.Id} [{cur.DisplayName}] 的 next=1000，代表氣功消散銷毀，已達此分支終點。"); return; }
        if (cur.Next == 999) { SetStatusWarning($"f{cur.Id} [{cur.DisplayName}] 的 next=999，已是這組動作的最後一個影格。"); return; }
        if (cur.Next > 0)
        {
            int nextIdx = _session.FindIndexById(cur.Next);
            if (nextIdx >= 0) { NavigateToFrameIndex(nextIdx, pushHistory: true); SetStatusSuccess($"已跳往 f{cur.Next}。"); return; }
            SetStatusWarning($"f{cur.Id} 指定 next={cur.Next}，但檔案中找不到對應影格。");
            return;
        }

        if (curIdx + 1 < _session.Document.Frames.Count &&
            string.Equals(_session.Document.Frames[curIdx + 1].DisplayName, cur.DisplayName, StringComparison.Ordinal))
        {
            NavigateToFrameIndex(curIdx + 1, pushHistory: true);
        }
        else
        {
            SetStatusWarning($"f{cur.Id} 的 next=0，已是這組動作的最後一個影格。");
        }
    }

    private void BtnJump_Click(object sender, RoutedEventArgs e) => JumpToInputId();
    private void TxtJumpId_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) JumpToInputId(); }

    private void JumpToInputId()
    {
        if (_session.Document == null) return;
        if (!int.TryParse(TxtJumpId.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
        {
            SetStatusError("影格編號必須為整數。");
            return;
        }
        int idx = _session.FindIndexById(id);
        if (idx < 0) { SetStatusError($"找不到 frame {id}。"); return; }
        NavigateToFrameIndex(idx, pushHistory: true);
    }

    private void BtnPlay_Click(object sender, RoutedEventArgs e) => TogglePlayback(collisionTargetId: null);

    private void BtnPreviewCollision_Click(object sender, RoutedEventArgs e)
    {
        if (_session.Document == null) return;
        Lf2Frame? primaryFrame = _session.GetFrame(GetPrimarySelectedFrameIndex());
        if (primaryFrame == null || primaryFrame.Id < 0 || primaryFrame.Id >= 50)
        {
            SetStatusWarning("「擊中預覽」僅適用於 0～49 號基礎飛行道具影格。");
            return;
        }

        int[] priorityTargets = [10, 40, 20];
        int targetId = priorityTargets.FirstOrDefault(id => _session.FindIndexById(id) >= 0);
        if (targetId <= 0)
        {
            SetStatusWarning("檔案中找不到寫死的擊中／消散影格（f10 / f40 / f20），無法進行擊中預覽。");
            return;
        }

        if (_playTimer != null && _playTimer.IsEnabled) StopPlayback();
        TogglePlayback(collisionTargetId: targetId);
    }

    private void TogglePlayback(int? collisionTargetId)
    {
        if (_session.Document == null || _session.Document.Frames.Count == 0) return;
        if (_playTimer != null && _playTimer.IsEnabled) { StopPlayback(); return; }

        CloseAllPopups();
        CancelRefDrag();

        int curIdx = Math.Max(0, GetPrimarySelectedFrameIndex());
        Lf2Frame? cur = _session.GetFrame(curIdx);
        if (cur == null) return;

        int startIdx = curIdx;
        if (collisionTargetId.HasValue)
        {
            int f0Idx = _session.FindIndexById(0);
            startIdx = f0Idx >= 0 ? f0Idx : ResolveActionStartIndex(curIdx);
            NavigateToFrameIndex(startIdx, pushHistory: false);
        }
        else if (ChkPlaySequential.IsChecked != true)
        {
            if (cur.Next is 999 or 1000)
            {
                SetStatusWarning($"f{cur.Id} [{cur.DisplayName}] 的 next={cur.Next}，已是結尾影格，不播放。");
                return;
            }
            startIdx = ResolveActionStartIndex(curIdx);
            NavigateToFrameIndex(startIdx, pushHistory: false);
        }

        if (_playTimer == null)
        {
            _playTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            _playTimer.Tick += (_, _) => OnPlayTick();
        }

        Lf2Frame anchor = _session.Document.Frames[startIdx];
        _playAnchorIndex = startIdx;
        _playAnchorActionName = anchor.DisplayName;
        _playUsedNextChain = false;
        _playAnchorStartedWithTerminal = anchor.Next is 999 or 1000;
        _collisionTargetFrameId = collisionTargetId;
        _collisionSwitched = false;
        _playTicksInFlight = 0;
        _simOffsetX = 0;
        _simOffsetY = 0;
        _simVelX = 0;
        _simVelY = 0;
        UpdateSimVelocityForFrame(anchor);

        _playTickCountdown = GetCurrentWaitTicks();
        BtnPlay.Content = "■ 停止";
        _playTimer.Start();

        SetStatusSuccess(collisionTargetId.HasValue
            ? $"飛→碰試播中：從 f{anchor.Id} 飛行後銜接 f{collisionTargetId.Value}。"
            : $"播放中：起點 f{anchor.Id} [{anchor.DisplayName}]");
    }

    private int ResolveActionStartIndex(int curIdx)
    {
        if (_session.Document == null) return curIdx;
        int idx = curIdx;
        var visited = new HashSet<int> { idx };
        for (int step = 0; step < 64; step++)
        {
            IReadOnlyList<IncomingFrameSource> sources = _session.FindIncomingSourcesInDocument(idx);
            IncomingFrameSource? best = sources.FirstOrDefault(s =>
                !visited.Contains(s.FrameIndex) &&
                s.FrameIndex < idx &&
                (s.IsSequentialFallback || s.TriggerKey.Equals("next", StringComparison.OrdinalIgnoreCase)));
            if (best == null) break;
            visited.Add(best.FrameIndex);
            idx = best.FrameIndex;
        }
        return idx;
    }

    private void UpdateSimVelocityForFrame(Lf2Frame f)
    {
        if (f.Dvx is >= 501 and <= 599) _simVelX = f.Dvx - 550;
        else if (f.Dvx != 0) _simVelX = f.Dvx;

        if (f.Dvy is >= 501 and <= 599) _simVelY = f.Dvy - 550;

        if (f.Dvx == 0 && f.Dvy == 0 && f.State is 3001 or 3002 or 3004 or 13)
        {
            _simVelX = 0;
            _simVelY = 0;
        }
    }

    private void StopPlayback()
    {
        bool wasRunning = _playTimer != null && _playTimer.IsEnabled;
        if (_playTimer != null) _playTimer.Stop();
        if (BtnPlay != null) BtnPlay.Content = "▶ 播放";

        _collisionTargetFrameId = null;
        _collisionSwitched = false;
        bool hadSim = _simOffsetX != 0 || _simOffsetY != 0;
        _simOffsetX = 0;
        _simOffsetY = 0;
        _simVelX = 0;
        _simVelY = 0;

        if (wasRunning && hadSim) RenderCurrentFrame();
    }

    private int GetCurrentWaitTicks()
    {
        Lf2Frame? f = _session.GetFrame(GetPrimarySelectedFrameIndex());
        return f == null ? 1 : Math.Max(1, f.Wait + 1);
    }

    private void OnPlayTick()
    {
        int curIdx = GetPrimarySelectedFrameIndex();
        if (_session.Document == null || curIdx < 0) { StopPlayback(); return; }

        Lf2Frame cur = _session.Document.Frames[curIdx];
        if (ChkPlaySimulateMove.IsChecked == true)
        {
            if (cur.Dvy is >= 501 and <= 599) _simVelY = cur.Dvy - 550;
            else if (cur.Dvy != 0) _simVelY += cur.Dvy;

            if (_simVelX != 0 || _simVelY != 0)
            {
                _simOffsetX += _simVelX;
                _simOffsetY += _simVelY;
            }
        }

        if (_collisionTargetFrameId.HasValue && !_collisionSwitched)
        {
            _playTicksInFlight++;
            if (_playTicksInFlight >= 16)
            {
                int targetIdx = _session.FindIndexById(_collisionTargetFrameId.Value);
                if (targetIdx >= 0)
                {
                    _collisionSwitched = true;
                    _playUsedNextChain = false;
                    NavigateToFrameIndex(targetIdx, pushHistory: false);
                    UpdateSimVelocityForFrame(_session.Document.Frames[targetIdx]);
                    RenderCurrentFrame();
                    _playTickCountdown = GetCurrentWaitTicks();
                    return;
                }
            }
        }

        _playTickCountdown--;
        if (_playTickCountdown > 0)
        {
            if (ChkPlaySimulateMove.IsChecked == true && (_simVelX != 0 || _simVelY != 0))
                RenderCurrentFrame();
            return;
        }

        int total = _session.Document.Frames.Count;
        int nextIdx;
        bool resetLoop = false;

        if (ChkPlaySequential.IsChecked == true && !_collisionTargetFrameId.HasValue)
        {
            nextIdx = (curIdx + 1) % total;
            if (nextIdx == 0) resetLoop = true;
        }
        else
        {
            int targetId = cur.Next;
            int chainIdx = (targetId > 0 && targetId < 999) ? _session.FindIndexById(targetId) : -1;

            if (chainIdx >= 0)
            {
                if (chainIdx == _playAnchorIndex)
                {
                    _playUsedNextChain = false;
                    nextIdx = _playAnchorIndex;
                    resetLoop = true;
                }
                else
                {
                    _playUsedNextChain = true;
                    nextIdx = chainIdx;
                }
            }
            else if ((targetId is 999 or 1000) && (_playUsedNextChain || !_playAnchorStartedWithTerminal || _collisionSwitched))
            {
                _playUsedNextChain = false;
                _collisionSwitched = false;
                _playTicksInFlight = 0;
                nextIdx = Math.Clamp(_playAnchorIndex, 0, total - 1);
                resetLoop = true;
            }
            else if (curIdx + 1 < total &&
                     string.Equals(_session.Document.Frames[curIdx + 1].DisplayName, _playAnchorActionName, StringComparison.Ordinal))
            {
                nextIdx = curIdx + 1;
            }
            else
            {
                _playUsedNextChain = false;
                _collisionSwitched = false;
                _playTicksInFlight = 0;
                nextIdx = Math.Clamp(_playAnchorIndex, 0, total - 1);
                resetLoop = true;
            }
        }

        if (resetLoop || Math.Abs(_simOffsetX) > 2400 || Math.Abs(_simOffsetY) > 1200)
        {
            _simOffsetX = 0;
            _simOffsetY = 0;
            _simVelX = 0;
            _simVelY = 0;
        }

        NavigateToFrameIndex(nextIdx, pushHistory: false);
        UpdateSimVelocityForFrame(_session.Document.Frames[nextIdx]);
        RenderCurrentFrame();
        _playTickCountdown = GetCurrentWaitTicks();
    }

    // === 畫布互動與多選同步 ===

    private void OnStageTargetSelected(EditTargetRef target)
    {
        StopPlayback();
        Focus();
        SelectEditTarget(target);
        LoadSelectedTargetIntoInspector();
    }

    private void OnStageUndoSnapshotRequested()
    {
        StopPlayback();
        _session.PushUndoSnapshot();
        UpdateSessionUiState();
    }

    private void OnStageDragPreviewChanged(Lf2Frame updatedFrame, EditTargetRef target, bool _)
    {
        int primaryIdx = GetPrimarySelectedFrameIndex();
        _session.SetPreviewFrame(primaryIdx, updatedFrame);
        LoadSelectedTargetIntoInspector(overridePrimaryFrame: updatedFrame);
        UpdateTargetItemText(target, updatedFrame);
        if (target.Kind == EditTargetKind.Center) RefreshRefOverlayOnly(overrideBallFrame: updatedFrame);
    }

    private void OnStageDragCommitted(Lf2Frame finalFrame, EditTargetRef target)
    {
        var selectedFrames = GetSelectedFrames(out var indices, out int primaryIdx);
        if (indices.Count <= 1)
        {
            CommitSingleFrameMutation(finalFrame, target, pushUndo: false, keepInspectorFocus: false);
            return;
        }

        // 從拖曳前的快照還原原本狀態來比對是否有差異
        string? preDragRaw = _session.PeekUndoSnapshot();
        if (preDragRaw != null)
        {
            Lf2ParsedDocument preDoc = Lf2DataParser.Parse(preDragRaw);
            var origFrames = indices
                .Where(i => i >= 0 && i < preDoc.Frames.Count)
                .Select(i => preDoc.Frames[i])
                .ToList();
            Lf2Frame? origPrimary = (primaryIdx >= 0 && primaryIdx < preDoc.Frames.Count) ? preDoc.Frames[primaryIdx] : null;

            if (origPrimary != null && HasTargetDifferences(origFrames, origPrimary, target, out string diffTitle))
            {
                if (!ConfirmMultiOverwrite($"選取的 {indices.Count} 格中，部分影格原本的「{diffTitle}」位置、大小或數量不同，確定要同步覆寫為目前調整後的設定嗎？"))
                {
                    _session.RollbackLastUndoSnapshot();
                    UpdateSessionUiState();
                    RefreshEditTargetList(target);
                    RenderCurrentFrame();
                    return;
                }
            }

            var updatedFrames = origFrames.Select(f => ApplyTargetClone(f, finalFrame, target)).ToList();
            CommitMultiFrameChanges(updatedFrames, indices, primaryIdx, target, pushUndo: false, refreshCanvas: true);
            return;
        }

        CommitSingleFrameMutation(finalFrame, target, pushUndo: false, keepInspectorFocus: false);
    }

    private void OnStageNewBoxDrawn(int x, int y, int w, int h, CanvasToolMode usedMode)
    {
        _stage.ToolMode = CanvasToolMode.SelectAndEdit;
        UpdateToolModeVisuals();
        Viewport.SetViewportCursor(null);

        var frames = GetSelectedFrames(out var indices, out int primaryIdx);
        if (frames.Count == 0) return;

        bool isBdy = usedMode == CanvasToolMode.DrawNewBdy;
        if (frames.Count > 1)
        {
            bool diffCount = frames.Select(f => isBdy ? f.Bodies.Count : f.Itrs.Count).Distinct().Count() > 1;
            if (diffCount && !ConfirmMultiOverwrite($"選取的 {frames.Count} 格原本{(isBdy ? "受擊框" : "攻擊框")}數量不一致，確定要在全部 {frames.Count} 格都新增這個框嗎？"))
                return;
        }

        EditTargetRef? newTarget = null;
        var updated = new List<Lf2Frame>(frames.Count);
        foreach (Lf2Frame f in frames)
        {
            if (isBdy)
            {
                var bdys = f.Bodies.ToList();
                bdys.Add(new Lf2Box(Kind: 0, X: x, Y: y, W: w, H: h));
                updated.Add(f with { Bodies = bdys });
                if (ReferenceEquals(f, _session.GetFrame(primaryIdx)))
                    newTarget = new EditTargetRef(EditTargetKind.Body, bdys.Count - 1);
            }
            else
            {
                var itrs = f.Itrs.ToList();
                itrs.Add(new Lf2Box(Kind: 0, X: x, Y: y, W: w, H: h, Dvx: 7, Fall: 20, Bdefend: 16, Injury: 30));
                updated.Add(f with { Itrs = itrs });
                if (ReferenceEquals(f, _session.GetFrame(primaryIdx)))
                    newTarget = new EditTargetRef(EditTargetKind.Itr, itrs.Count - 1);
            }
        }

        CommitMultiFrameChanges(updated, indices, primaryIdx, newTarget ?? new EditTargetRef(EditTargetKind.Frame, 0), pushUndo: true, refreshCanvas: true);
    }

    // === 全檔頭檔設定 (<bmp>) ===

    private void LoadHeaderIntoInspector()
    {
        _suppressHeaderFields = true;
        Lf2BmpHeader? h = _session.Document?.Header;
        TxtHeaderName.Text = h?.Name ?? string.Empty;
        TxtHeaderDefaultCx.Text = h != null ? h.DefaultCenterX.ToString(CultureInfo.InvariantCulture) : string.Empty;
        TxtHeaderDefaultCy.Text = h != null ? h.DefaultCenterY.ToString(CultureInfo.InvariantCulture) : string.Empty;
        TxtHeaderResized.Text = h != null ? h.Resized.ToString(CultureInfo.InvariantCulture) : string.Empty;
        TxtHeaderHitSound.Text = h?.WeaponHitSound ?? string.Empty;
        TxtHeaderDropSound.Text = h?.WeaponDropSound ?? string.Empty;
        TxtHeaderBrokenSound.Text = h?.WeaponBrokenSound ?? string.Empty;
        _suppressHeaderFields = false;
    }

    private void HeaderField_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { CommitHeaderFields(); Focus(); }
    }

    private void HeaderField_Commit(object sender, RoutedEventArgs e)
    {
        if (_isInitialized && !_suppressHeaderFields) CommitHeaderFields();
    }

    private void CommitHeaderFields()
    {
        Lf2BmpHeader? h = _session.Document?.Header;
        if (h == null) return;

        if (!TryParseInt(TxtHeaderDefaultCx.Text, out int dcx) ||
            !TryParseInt(TxtHeaderDefaultCy.Text, out int dcy) ||
            !TryParseInt(TxtHeaderResized.Text, out int resized))
        {
            LoadHeaderIntoInspector();
            return;
        }

        resized = Math.Max(1, resized);
        string name = string.IsNullOrWhiteSpace(TxtHeaderName.Text)
            ? "Unknown"
            : string.Join('_', TxtHeaderName.Text.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        string? hitSnd = string.IsNullOrWhiteSpace(TxtHeaderHitSound.Text) ? null : TxtHeaderHitSound.Text.Trim();
        string? dropSnd = string.IsNullOrWhiteSpace(TxtHeaderDropSound.Text) ? null : TxtHeaderDropSound.Text.Trim();
        string? brkSnd = string.IsNullOrWhiteSpace(TxtHeaderBrokenSound.Text) ? null : TxtHeaderBrokenSound.Text.Trim();

        if (string.Equals(h.Name, name, StringComparison.Ordinal) &&
            h.DefaultCenterX == dcx && h.DefaultCenterY == dcy && h.Resized == resized &&
            string.Equals(h.WeaponHitSound, hitSnd, StringComparison.Ordinal) &&
            string.Equals(h.WeaponDropSound, dropSnd, StringComparison.Ordinal) &&
            string.Equals(h.WeaponBrokenSound, brkSnd, StringComparison.Ordinal))
        {
            return;
        }

        Lf2BmpHeader updated = h with
        {
            Name = name, DefaultCenterX = dcx, DefaultCenterY = dcy, Resized = resized,
            WeaponHitSound = hitSnd, WeaponDropSound = dropSnd, WeaponBrokenSound = brkSnd
        };

        var selected = GetSelectedFrameIndices();
        int primary = GetPrimarySelectedFrameIndex();
        EditTargetRef? sel = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;

        if (!_session.CommitHeaderMutation(updated, pushUndo: true, out string? err))
        {
            SetStatusError(err ?? "頭檔更新失敗。");
            LoadHeaderIntoInspector();
            return;
        }

        PopulateFrameList(selected, primary);
        UpdateSessionUiState();
        RefreshEditTargetList(sel);
        RenderCurrentFrame();
        SetStatusSuccess("已更新氣功全檔屬性。");
    }

    private void BtnBrowseHeaderHitSound_Click(object sender, RoutedEventArgs e) => BrowseHeaderSound(TxtHeaderHitSound);
    private void BtnBrowseHeaderDropSound_Click(object sender, RoutedEventArgs e) => BrowseHeaderSound(TxtHeaderDropSound);
    private void BtnBrowseHeaderBrokenSound_Click(object sender, RoutedEventArgs e) => BrowseHeaderSound(TxtHeaderBrokenSound);

    private void BrowseHeaderSound(TextBox targetBox)
    {
        if (_session.Document == null) { SetStatusWarning("請先載入氣功設定檔 (.txt)。"); return; }

        var dlg = new OpenFileDialog
        {
            Title = "選擇氣功頭檔音效",
            Filter = "音效檔案 (*.wav;*.mp3;*.ogg)|*.wav;*.mp3;*.ogg|所有檔案 (*.*)|*.*",
            InitialDirectory = BallCatalogService.ResolveSoundInitialDirectory(_session.LoadedTxtPath, _session.SpriteRootDir, targetBox.Text)
        };
        if (dlg.ShowDialog() == true)
        {
            targetBox.Text = BallCatalogService.FormatSoundPathForDocument(dlg.FileName, _session.LoadedTxtPath, _session.SpriteRootDir, _session.Document.Format);
            CommitHeaderFields();
        }
    }

    // === 目標清單與多選混合值顯示 ===

    private void RefreshEditTargetList(EditTargetRef? preserveTarget = null)
    {
        if (!_isInitialized) return;

        _suppressEditorList = true;
        var items = new List<EditTargetItem>();
        Lf2Frame? f = _session.GetFrame(GetPrimarySelectedFrameIndex());

        if (f != null)
        {
            items.Add(new EditTargetItem(new EditTargetRef(EditTargetKind.Frame, 0), FormatTargetLabel(f, new EditTargetRef(EditTargetKind.Frame, 0))));
            items.Add(new EditTargetItem(new EditTargetRef(EditTargetKind.Center, 0), FormatTargetLabel(f, new EditTargetRef(EditTargetKind.Center, 0))));
            for (int i = 0; i < f.Bodies.Count; i++) items.Add(new EditTargetItem(new EditTargetRef(EditTargetKind.Body, i), FormatTargetLabel(f, new EditTargetRef(EditTargetKind.Body, i))));
            for (int i = 0; i < f.Itrs.Count; i++) items.Add(new EditTargetItem(new EditTargetRef(EditTargetKind.Itr, i), FormatTargetLabel(f, new EditTargetRef(EditTargetKind.Itr, i))));
            for (int i = 0; i < f.Points.Count; i++) items.Add(new EditTargetItem(new EditTargetRef(EditTargetKind.Point, i), FormatTargetLabel(f, new EditTargetRef(EditTargetKind.Point, i))));
        }

        ListEditTargets.ItemsSource = items;
        int selIdx = preserveTarget != null ? Math.Max(0, items.FindIndex(x => x.Target == preserveTarget)) : 0;
        if (items.Count > 0) ListEditTargets.SelectedIndex = selIdx;
        _suppressEditorList = false;

        LoadSelectedTargetIntoInspector();
    }

    private static string FormatTargetLabel(Lf2Frame f, EditTargetRef r) => r.Kind switch
    {
        EditTargetKind.Frame => $"影格 f{f.Id} (圖:{f.Pic} 狀:{f.State} 下:{f.Next})",
        EditTargetKind.Center => $"中心點 ({f.CenterX}, {f.CenterY})",
        EditTargetKind.Body when r.Index < f.Bodies.Count => FormatBoxLabel("受擊框", r.Index + 1, null, f.Bodies[r.Index]),
        EditTargetKind.Itr when r.Index < f.Itrs.Count => FormatBoxLabel("攻擊框", r.Index + 1, f.Itrs[r.Index].Kind, f.Itrs[r.Index]),
        EditTargetKind.Point when r.Index < f.Points.Count => FormatPointLabel(f.Points[r.Index]),
        _ => r.Kind.ToString()
    };

    private static string FormatBoxLabel(string prefix, int num, int? kind, Lf2Box b)
    {
        string kindText = kind.HasValue ? $" 類{kind.Value}" : string.Empty;
        return $"{prefix} #{num}{kindText} ({FormatNum(b.ExactX ?? b.X)},{FormatNum(b.ExactY ?? b.Y)} {FormatNum(b.ExactW ?? b.W)}x{FormatNum(b.ExactH ?? b.H)})";
    }

    private static string FormatPointLabel(Lf2Point p) => p.Tag.ToLowerInvariant() switch
    {
        "o" => $"子氣功 oid:{p.SubValue ?? 0}{(p.Action.HasValue ? $" f{p.Action.Value}" : "")} ({FormatNum(p.X)}, {FormatNum(p.Y)})",
        "w" => $"持武點 w:{p.Weaponact ?? p.SubValue ?? 0} ({FormatNum(p.X)}, {FormatNum(p.Y)})",
        "bp" => $"血點 bp ({FormatNum(p.X)}, {FormatNum(p.Y)})",
        "c" => $"抓點 c:類{p.Kind ?? 1} ({FormatNum(p.X)}, {FormatNum(p.Y)})",
        _ => $"{p.Label ?? p.Tag} ({FormatNum(p.X)}, {FormatNum(p.Y)})"
    };

    private static string FormatNum(double v) => v.ToString("0.#####", CultureInfo.InvariantCulture);

    private void SelectEditTarget(EditTargetRef target)
    {
        if (ListEditTargets.ItemsSource is not List<EditTargetItem> items) return;
        int idx = items.FindIndex(x => x.Target == target);
        if (idx >= 0 && ListEditTargets.SelectedIndex != idx)
        {
            _suppressEditorList = true;
            ListEditTargets.SelectedIndex = idx;
            _suppressEditorList = false;
        }
    }

    private void ListEditTargets_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || _suppressEditorList) return;
        LoadSelectedTargetIntoInspector();
        Lf2Frame? f = _session.GetFrame(GetPrimarySelectedFrameIndex());
        if (f != null) _stage.UpdateFrameAndSelection(f, (ListEditTargets.SelectedItem as EditTargetItem)?.Target);
    }

    private void SetFieldText(TextBox tb, string text)
    {
        tb.Text = text;
        _loadedFieldSnapshots[tb] = text;
    }

    private bool IsFieldEdited(TextBox tb) =>
        _loadedFieldSnapshots.TryGetValue(tb, out string? orig) &&
        !string.Equals(tb.Text, orig, StringComparison.Ordinal);

    private void RestoreEditedFields(IEnumerable<TextBox> boxes)
    {
        _suppressEditorFields = true;
        foreach (TextBox tb in boxes)
        {
            if (_loadedFieldSnapshots.TryGetValue(tb, out string? orig))
                tb.Text = orig;
        }
        _suppressEditorFields = false;
    }

    private static string CommonOrMulti<T>(IReadOnlyList<T> items, Func<T, string> selector)
    {
        if (items.Count == 0) return string.Empty;
        string first = selector(items[0]);
        for (int i = 1; i < items.Count; i++)
        {
            if (!string.Equals(first, selector(items[i]), StringComparison.Ordinal))
                return MultiValueMarker;
        }
        return first;
    }

    private void LoadSelectedTargetIntoInspector(Lf2Frame? overridePrimaryFrame = null)
    {
        _suppressEditorFields = true;
        _loadedFieldSnapshots.Clear();

        PanelFrameProps.Visibility = Visibility.Collapsed;
        PanelCenterProps.Visibility = Visibility.Collapsed;
        PanelBoxProps.Visibility = Visibility.Collapsed;
        PanelItrExtraProps.Visibility = Visibility.Collapsed;
        PanelPointProps.Visibility = Visibility.Collapsed;
        PanelOpointExtra.Visibility = Visibility.Collapsed;

        var selectedFrames = GetSelectedFrames(out _, out int primaryIdx);
        Lf2Frame? f = overridePrimaryFrame ?? _session.GetFrame(primaryIdx);
        if (overridePrimaryFrame != null && selectedFrames.Count > 0)
        {
            selectedFrames = [overridePrimaryFrame];
        }

        EditTargetRef? target = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;
        bool canDupOrMirror = false;
        bool canDelete = false;

        if (f != null && target != null)
        {
            switch (target.Kind)
            {
                case EditTargetKind.Frame:
                    PanelFrameProps.Visibility = Visibility.Visible;
                    SetFieldText(TxtFrameName, CommonOrMulti(selectedFrames, x => x.RawName));
                    SetFieldText(TxtFramePic, CommonOrMulti(selectedFrames, x => x.Pic.ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtFrameState, CommonOrMulti(selectedFrames, x => x.State.ToString(CultureInfo.InvariantCulture)));
                    TxtStateHint.Text = TxtFrameState.Text == MultiValueMarker ? "多值" : BallCatalogService.DescribeFrameState(f.State);
                    TxtStateHint.ToolTip = TxtStateHint.Text;
                    SetFieldText(TxtFrameWait, CommonOrMulti(selectedFrames, x => x.Wait.ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtFrameNext, CommonOrMulti(selectedFrames, x => x.Next.ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtFrameDvx, CommonOrMulti(selectedFrames, x => x.Dvx.ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtFrameDvy, CommonOrMulti(selectedFrames, x => x.Dvy.ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtFrameDvz, CommonOrMulti(selectedFrames, x => x.Dvz.ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtFrameMp, CommonOrMulti(selectedFrames, x => x.Mp.ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtFrameCx, CommonOrMulti(selectedFrames, x => x.CenterX.ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtFrameCy, CommonOrMulti(selectedFrames, x => x.CenterY.ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtFrameSound, CommonOrMulti(selectedFrames, x => x.Sound ?? string.Empty));
                    SetFieldText(TxtHitA, CommonOrMulti(selectedFrames, x => FindExtraHeaderAttr(x, "hit_a")));
                    SetFieldText(TxtHitD, CommonOrMulti(selectedFrames, x => FindExtraHeaderAttr(x, "hit_d")));
                    SetFieldText(TxtHitJ, CommonOrMulti(selectedFrames, x => FindExtraHeaderAttr(x, "hit_j")));
                    SetFieldText(TxtHitFa, CommonOrMulti(selectedFrames, x => FindExtraHeaderAttr(x, "hit_Fa")));
                    SetFieldText(TxtExtraHeaderAttrs, CommonOrMulti(selectedFrames, FormatRemainingExtraHeaderAttrs));
                    break;

                case EditTargetKind.Center:
                    PanelCenterProps.Visibility = Visibility.Visible;
                    SetFieldText(TxtCenterX, CommonOrMulti(selectedFrames, x => x.CenterX.ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtCenterY, CommonOrMulti(selectedFrames, x => x.CenterY.ToString(CultureInfo.InvariantCulture)));
                    break;

                case EditTargetKind.Body when target.Index < f.Bodies.Count:
                {
                    var boxes = selectedFrames.Where(x => target.Index < x.Bodies.Count).Select(x => x.Bodies[target.Index]).ToList();
                    canDupOrMirror = canDelete = true;
                    PanelBoxProps.Visibility = Visibility.Visible;
                    TxtBoxPanelTitle.Text = $"受擊框 #{target.Index + 1} (bdy)";
                    TxtBoxPanelTitle.Foreground = BodyTitleBrush;
                    SetFieldText(TxtBoxX, CommonOrMulti(boxes, b => FormatNum(b.ExactX ?? b.X)));
                    SetFieldText(TxtBoxY, CommonOrMulti(boxes, b => FormatNum(b.ExactY ?? b.Y)));
                    SetFieldText(TxtBoxW, CommonOrMulti(boxes, b => FormatNum(b.ExactW ?? b.W)));
                    SetFieldText(TxtBoxH, CommonOrMulti(boxes, b => FormatNum(b.ExactH ?? b.H)));
                    SetFieldText(TxtBoxKind, CommonOrMulti(boxes, b => b.Kind.ToString(CultureInfo.InvariantCulture)));
                    break;
                }

                case EditTargetKind.Itr when target.Index < f.Itrs.Count:
                {
                    var boxes = selectedFrames.Where(x => target.Index < x.Itrs.Count).Select(x => x.Itrs[target.Index]).ToList();
                    canDupOrMirror = canDelete = true;
                    PanelBoxProps.Visibility = Visibility.Visible;
                    PanelItrExtraProps.Visibility = Visibility.Visible;
                    TxtBoxPanelTitle.Text = $"攻擊框 #{target.Index + 1} ({BallCatalogService.DescribeItrKind(f.Itrs[target.Index].Kind)})";
                    TxtBoxPanelTitle.Foreground = ItrTitleBrush;
                    SetFieldText(TxtBoxX, CommonOrMulti(boxes, it => FormatNum(it.ExactX ?? it.X)));
                    SetFieldText(TxtBoxY, CommonOrMulti(boxes, it => FormatNum(it.ExactY ?? it.Y)));
                    SetFieldText(TxtBoxW, CommonOrMulti(boxes, it => FormatNum(it.ExactW ?? it.W)));
                    SetFieldText(TxtBoxH, CommonOrMulti(boxes, it => FormatNum(it.ExactH ?? it.H)));
                    SetFieldText(TxtBoxKind, CommonOrMulti(boxes, it => it.Kind.ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtItrInjury, CommonOrMulti(boxes, it => (it.Injury ?? 0).ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtItrFall, CommonOrMulti(boxes, it => (it.Fall ?? 0).ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtItrBdefend, CommonOrMulti(boxes, it => (it.Bdefend ?? 0).ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtItrEffect, CommonOrMulti(boxes, it => (it.Effect ?? 0).ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtItrDvx, CommonOrMulti(boxes, it => (it.Dvx ?? 0).ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtItrDvy, CommonOrMulti(boxes, it => (it.Dvy ?? 0).ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtItrVrest, CommonOrMulti(boxes, it => (it.Vrest ?? 0).ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtItrArest, CommonOrMulti(boxes, it => (it.Arest ?? 0).ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtItrZwidth, CommonOrMulti(boxes, it => (it.Zwidth ?? 0).ToString(CultureInfo.InvariantCulture)));
                    break;
                }

                case EditTargetKind.Point when target.Index < f.Points.Count:
                {
                    Lf2Point p = f.Points[target.Index];
                    var pts = selectedFrames.Where(x => target.Index < x.Points.Count && string.Equals(x.Points[target.Index].Tag, p.Tag, StringComparison.OrdinalIgnoreCase))
                        .Select(x => x.Points[target.Index]).ToList();
                    canDelete = true;
                    PanelPointProps.Visibility = Visibility.Visible;
                    TxtPointPanelTitle.Text = p.Tag == "o" ? "子氣功生成參數 (opoint)" : $"{p.Tag} 點位參數";
                    SetFieldText(TxtPointX, CommonOrMulti(pts, pt => FormatNum(pt.X)));
                    SetFieldText(TxtPointY, CommonOrMulti(pts, pt => FormatNum(pt.Y)));
                    PanelPointKindRow.Visibility = p.Kind.HasValue ? Visibility.Visible : Visibility.Collapsed;
                    if (p.Kind.HasValue) SetFieldText(TxtPointKind, CommonOrMulti(pts, pt => (pt.Kind ?? 1).ToString(CultureInfo.InvariantCulture)));

                    if (string.Equals(p.Tag, "o", StringComparison.OrdinalIgnoreCase))
                    {
                        PanelOpointExtra.Visibility = Visibility.Visible;
                        SetFieldText(TxtOpointOid, CommonOrMulti(pts, pt => (pt.SubValue ?? 0).ToString(CultureInfo.InvariantCulture)));
                        SetFieldText(TxtOpointAction, CommonOrMulti(pts, pt => pt.Action.HasValue ? pt.Action.Value.ToString(CultureInfo.InvariantCulture) : string.Empty));
                        SetFieldText(TxtOpointFacing, CommonOrMulti(pts, pt => pt.Facing.HasValue ? pt.Facing.Value.ToString(CultureInfo.InvariantCulture) : string.Empty));
                    }
                    break;
                }
            }
        }

        BtnDuplicateTarget.IsEnabled = canDupOrMirror;
        BtnMirrorTarget.IsEnabled = canDupOrMirror;
        BtnDeleteTarget.IsEnabled = canDelete;
        _suppressEditorFields = false;
    }

    private static string FindExtraHeaderAttr(Lf2Frame f, string key)
    {
        if (f.ExtraHeaderAttrs == null) return string.Empty;
        foreach (var pair in f.ExtraHeaderAttrs)
        {
            if (pair.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) return pair.Value;
        }
        return string.Empty;
    }

    private static string FormatRemainingExtraHeaderAttrs(Lf2Frame f)
    {
        if (f.ExtraHeaderAttrs == null || f.ExtraHeaderAttrs.Count == 0) return string.Empty;
        return string.Join(' ', f.ExtraHeaderAttrs
            .Where(p => !CommonHitHeaderKeys.Contains(p.Key))
            .Select(p => $"{p.Key} {p.Value}"));
    }

    // === 挑圖與音效 ===

    private void BtnPickPic_Click(object sender, RoutedEventArgs e)
    {
        if (_session.Document == null || _session.Document.Header.Sheets.Count == 0)
        {
            SetStatusWarning("請先載入含圖集定義的氣功設定檔 (.txt)。");
            return;
        }

        int curPic = TryParseInt(TxtFramePic.Text, out int parsed) ? parsed : (_session.GetFrame(GetPrimarySelectedFrameIndex())?.Pic ?? 0);
        var picker = new SpritePickerWindow(_session.Document.Header, _session.SpriteRootDir, _spriteService, curPic, _sheetPickerCache)
        {
            Owner = Window.GetWindow(this)
        };
        if (picker.ShowDialog() == true && picker.SelectedPicId.HasValue)
        {
            TxtFramePic.Text = picker.SelectedPicId.Value.ToString(CultureInfo.InvariantCulture);
            CommitFrameFields();
        }
    }

    private void BtnBrowseSound_Click(object sender, RoutedEventArgs e)
    {
        if (_session.Document == null) { SetStatusWarning("請先載入氣功設定檔 (.txt)。"); return; }

        var dlg = new OpenFileDialog
        {
            Title = "選擇影格音效檔案",
            Filter = "音效檔案 (*.wav;*.mp3;*.ogg)|*.wav;*.mp3;*.ogg|所有檔案 (*.*)|*.*",
            InitialDirectory = BallCatalogService.ResolveSoundInitialDirectory(_session.LoadedTxtPath, _session.SpriteRootDir, TxtFrameSound.Text)
        };
        if (dlg.ShowDialog() == true)
        {
            TxtFrameSound.Text = BallCatalogService.FormatSoundPathForDocument(dlg.FileName, _session.LoadedTxtPath, _session.SpriteRootDir, _session.Document.Format);
            CommitFrameFields();
        }
    }

    // === Inspector 欄位增量回寫（只改有動到的欄位＋衝突提示） ===

    private void FrameField_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { CommitFrameFields(); Focus(); } }
    private void FrameField_Commit(object sender, RoutedEventArgs e) { if (_isInitialized && !_suppressEditorFields) CommitFrameFields(); }

    private void CommitFrameFields()
    {
        TextBox[] allBoxes = [TxtFrameName, TxtFramePic, TxtFrameState, TxtFrameWait, TxtFrameNext, TxtFrameDvx, TxtFrameDvy, TxtFrameDvz, TxtFrameMp, TxtFrameCx, TxtFrameCy, TxtFrameSound, TxtHitA, TxtHitD, TxtHitJ, TxtHitFa, TxtExtraHeaderAttrs];
        var editedBoxes = allBoxes.Where(IsFieldEdited).ToList();
        if (editedBoxes.Count == 0) return;

        var selectedFrames = GetSelectedFrames(out var indices, out int primaryIdx);
        if (selectedFrames.Count == 0) return;

        // 驗證有變更的欄位
        int pic = 0, state = 0, wait = 0, next = 0, dvx = 0, dvy = 0, dvz = 0, mp = 0, cx = 0, cy = 0;
        if ((IsFieldEdited(TxtFramePic) && !TryParseInt(TxtFramePic.Text, out pic)) ||
            (IsFieldEdited(TxtFrameState) && !TryParseInt(TxtFrameState.Text, out state)) ||
            (IsFieldEdited(TxtFrameWait) && !TryParseInt(TxtFrameWait.Text, out wait)) ||
            (IsFieldEdited(TxtFrameNext) && !TryParseInt(TxtFrameNext.Text, out next)) ||
            (IsFieldEdited(TxtFrameDvx) && !TryParseInt(TxtFrameDvx.Text, out dvx)) ||
            (IsFieldEdited(TxtFrameDvy) && !TryParseInt(TxtFrameDvy.Text, out dvy)) ||
            (IsFieldEdited(TxtFrameDvz) && !TryParseInt(TxtFrameDvz.Text, out dvz)) ||
            (IsFieldEdited(TxtFrameMp) && !TryParseInt(TxtFrameMp.Text, out mp)) ||
            (IsFieldEdited(TxtFrameCx) && !TryParseInt(TxtFrameCx.Text, out cx)) ||
            (IsFieldEdited(TxtFrameCy) && !TryParseInt(TxtFrameCy.Text, out cy)))
        {
            RestoreEditedFields(allBoxes);
            return;
        }

        if (selectedFrames.Count > 1)
        {
            var conflictBoxes = editedBoxes.Where(b => _loadedFieldSnapshots[b] == MultiValueMarker).ToList();
            if (conflictBoxes.Count > 0 &&
                !ConfirmMultiOverwrite($"選取的 {selectedFrames.Count} 格中，有欄位的原本數值不一致，確定要將輸入值同步覆寫至全部 {selectedFrames.Count} 格嗎？"))
            {
                RestoreEditedFields(allBoxes);
                return;
            }
        }

        StopPlayback();
        bool picEdited = IsFieldEdited(TxtFramePic);
        bool centerEdited = IsFieldEdited(TxtFrameCx) || IsFieldEdited(TxtFrameCy);
        bool extraEdited = IsFieldEdited(TxtHitA) || IsFieldEdited(TxtHitD) || IsFieldEdited(TxtHitJ) || IsFieldEdited(TxtHitFa) || IsFieldEdited(TxtExtraHeaderAttrs);

        string newRawName = string.IsNullOrWhiteSpace(TxtFrameName.Text)
            ? "-"
            : string.Join('_', TxtFrameName.Text.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        string? newSound = string.IsNullOrWhiteSpace(TxtFrameSound.Text) ? null : TxtFrameSound.Text.Trim();

        var updatedFrames = new List<Lf2Frame>(selectedFrames.Count);
        foreach (Lf2Frame f in selectedFrames)
        {
            var nextF = f with
            {
                RawName = IsFieldEdited(TxtFrameName) ? newRawName : f.RawName,
                Pic = picEdited ? Math.Max(0, pic) : f.Pic,
                State = IsFieldEdited(TxtFrameState) ? state : f.State,
                Wait = IsFieldEdited(TxtFrameWait) ? Math.Max(0, wait) : f.Wait,
                Next = IsFieldEdited(TxtFrameNext) ? next : f.Next,
                Dvx = IsFieldEdited(TxtFrameDvx) ? dvx : f.Dvx,
                Dvy = IsFieldEdited(TxtFrameDvy) ? dvy : f.Dvy,
                Dvz = IsFieldEdited(TxtFrameDvz) ? dvz : f.Dvz,
                Mp = IsFieldEdited(TxtFrameMp) ? mp : f.Mp,
                CenterX = IsFieldEdited(TxtFrameCx) ? cx : f.CenterX,
                CenterY = IsFieldEdited(TxtFrameCy) ? cy : f.CenterY,
                Sound = IsFieldEdited(TxtFrameSound) ? newSound : f.Sound,
                ExtraHeaderAttrs = extraEdited ? BuildPatchedExtraHeaderAttrs(f) : f.ExtraHeaderAttrs
            };
            updatedFrames.Add(nextF);
        }

        CommitMultiFrameChanges(
            updatedFrames, indices, primaryIdx, new EditTargetRef(EditTargetKind.Frame, 0),
            pushUndo: true, refreshCanvas: picEdited || centerEdited, keepFocus: true);
    }

    private List<KeyValuePair<string, string>> BuildPatchedExtraHeaderAttrs(Lf2Frame frame)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();

        if (frame.ExtraHeaderAttrs != null)
        {
            foreach (var p in frame.ExtraHeaderAttrs)
            {
                if (!map.ContainsKey(p.Key)) order.Add(p.Key);
                map[p.Key] = p.Value;
            }
        }

        void SyncKey(TextBox tb, string key)
        {
            if (!IsFieldEdited(tb)) return;
            string t = tb.Text.Trim();
            if (string.IsNullOrEmpty(t)) map.Remove(key);
            else
            {
                if (!map.ContainsKey(key)) order.Add(key);
                map[key] = t;
            }
        }

        SyncKey(TxtHitA, "hit_a");
        SyncKey(TxtHitD, "hit_d");
        SyncKey(TxtHitJ, "hit_j");
        SyncKey(TxtHitFa, "hit_Fa");

        if (IsFieldEdited(TxtExtraHeaderAttrs))
        {
            foreach (string k in order.Where(k => !CommonHitHeaderKeys.Contains(k)).ToList())
                map.Remove(k);

            string[] tokens = TxtExtraHeaderAttrs.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i + 1 < tokens.Length; i += 2)
            {
                string k = tokens[i].TrimEnd(':');
                if (!CommonHitHeaderKeys.Contains(k))
                {
                    if (!map.ContainsKey(k)) order.Add(k);
                    map[k] = tokens[i + 1];
                }
            }
        }

        var result = new List<KeyValuePair<string, string>>();
        foreach (string k in order)
        {
            if (map.TryGetValue(k, out string? v)) result.Add(new KeyValuePair<string, string>(k, v));
        }
        return result;
    }

    private void CenterField_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { CommitCenterFields(); Focus(); } }
    private void CenterField_Commit(object sender, RoutedEventArgs e) { if (_isInitialized && !_suppressEditorFields) CommitCenterFields(); }

    private void CommitCenterFields()
    {
        TextBox[] allBoxes = [TxtCenterX, TxtCenterY];
        var edited = allBoxes.Where(IsFieldEdited).ToList();
        if (edited.Count == 0) return;

        var selectedFrames = GetSelectedFrames(out var indices, out int primaryIdx);
        if (selectedFrames.Count == 0) return;

        int cx = 0, cy = 0;
        if ((IsFieldEdited(TxtCenterX) && !TryParseInt(TxtCenterX.Text, out cx)) ||
            (IsFieldEdited(TxtCenterY) && !TryParseInt(TxtCenterY.Text, out cy)))
        {
            RestoreEditedFields(allBoxes);
            return;
        }

        if (selectedFrames.Count > 1 && edited.Any(b => _loadedFieldSnapshots[b] == MultiValueMarker) &&
            !ConfirmMultiOverwrite($"選取的 {selectedFrames.Count} 格中心點原本不一致，確定要同步覆寫嗎？"))
        {
            RestoreEditedFields(allBoxes);
            return;
        }

        StopPlayback();
        var updated = selectedFrames.Select(f => f with
        {
            CenterX = IsFieldEdited(TxtCenterX) ? cx : f.CenterX,
            CenterY = IsFieldEdited(TxtCenterY) ? cy : f.CenterY
        }).ToList();

        CommitMultiFrameChanges(updated, indices, primaryIdx, new EditTargetRef(EditTargetKind.Center, 0),
            pushUndo: true, refreshCanvas: true, keepFocus: true);
    }

    private void BoxField_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { CommitBoxFields(); Focus(); } }
    private void BoxField_Commit(object sender, RoutedEventArgs e) { if (_isInitialized && !_suppressEditorFields) CommitBoxFields(); }

    private void CommitBoxFields()
    {
        TextBox[] allBoxes = [TxtBoxX, TxtBoxY, TxtBoxW, TxtBoxH, TxtBoxKind, TxtItrInjury, TxtItrFall, TxtItrBdefend, TxtItrEffect, TxtItrDvx, TxtItrDvy, TxtItrVrest, TxtItrArest, TxtItrZwidth];
        var edited = allBoxes.Where(IsFieldEdited).ToList();
        if (edited.Count == 0) return;

        var selectedFrames = GetSelectedFrames(out var indices, out int primaryIdx);
        Lf2Frame? primary = _session.GetFrame(primaryIdx);
        EditTargetRef? target = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;
        if (primary == null || target == null || (target.Kind != EditTargetKind.Body && target.Kind != EditTargetKind.Itr)) return;

        double bx = 0, by = 0, bw = 0, bh = 0;
        int kind = 0, inj = 0, fall = 0, bdef = 0, eff = 0, dvx = 0, dvy = 0, vrest = 0, arest = 0, zw = 0;
        if ((IsFieldEdited(TxtBoxX) && !TryParseDouble(TxtBoxX.Text, out bx)) ||
            (IsFieldEdited(TxtBoxY) && !TryParseDouble(TxtBoxY.Text, out by)) ||
            (IsFieldEdited(TxtBoxW) && !TryParseDouble(TxtBoxW.Text, out bw)) ||
            (IsFieldEdited(TxtBoxH) && !TryParseDouble(TxtBoxH.Text, out bh)) ||
            (IsFieldEdited(TxtBoxKind) && !TryParseInt(TxtBoxKind.Text, out kind)) ||
            (IsFieldEdited(TxtItrInjury) && !TryParseInt(TxtItrInjury.Text, out inj)) ||
            (IsFieldEdited(TxtItrFall) && !TryParseInt(TxtItrFall.Text, out fall)) ||
            (IsFieldEdited(TxtItrBdefend) && !TryParseInt(TxtItrBdefend.Text, out bdef)) ||
            (IsFieldEdited(TxtItrEffect) && !TryParseInt(TxtItrEffect.Text, out eff)) ||
            (IsFieldEdited(TxtItrDvx) && !TryParseInt(TxtItrDvx.Text, out dvx)) ||
            (IsFieldEdited(TxtItrDvy) && !TryParseInt(TxtItrDvy.Text, out dvy)) ||
            (IsFieldEdited(TxtItrVrest) && !TryParseInt(TxtItrVrest.Text, out vrest)) ||
            (IsFieldEdited(TxtItrArest) && !TryParseInt(TxtItrArest.Text, out arest)) ||
            (IsFieldEdited(TxtItrZwidth) && !TryParseInt(TxtItrZwidth.Text, out zw)))
        {
            RestoreEditedFields(allBoxes);
            return;
        }

        if (IsFieldEdited(TxtBoxW)) bw = Math.Max(0.1, bw);
        if (IsFieldEdited(TxtBoxH)) bh = Math.Max(0.1, bh);

        bool isBdy = target.Kind == EditTargetKind.Body;
        int missingCount = selectedFrames.Count(f => target.Index >= (isBdy ? f.Bodies.Count : f.Itrs.Count));
        if (selectedFrames.Count > 1 && (missingCount > 0 || edited.Any(b => _loadedFieldSnapshots[b] == MultiValueMarker)))
        {
            string warn = missingCount > 0
                ? $"選取的 {selectedFrames.Count} 格中有 {missingCount} 格原本沒有「{(isBdy ? "受擊框" : "攻擊框")} #{target.Index + 1}」，確定要同步補寫到全部 {selectedFrames.Count} 格嗎？"
                : $"選取的 {selectedFrames.Count} 格中，該欄位的原本數值不一致，確定要全部同步覆寫嗎？";
            if (!ConfirmMultiOverwrite(warn))
            {
                RestoreEditedFields(allBoxes);
                return;
            }
        }

        StopPlayback();
        Lf2Box primaryBox = isBdy ? primary.Bodies[target.Index] : primary.Itrs[target.Index];
        Lf2Box ApplyBoxEdits(Lf2Box src)
        {
            double nx = IsFieldEdited(TxtBoxX) ? bx : (src.ExactX ?? src.X);
            double ny = IsFieldEdited(TxtBoxY) ? by : (src.ExactY ?? src.Y);
            double nw = IsFieldEdited(TxtBoxW) ? bw : (src.ExactW ?? src.W);
            double nh = IsFieldEdited(TxtBoxH) ? bh : (src.ExactH ?? src.H);
            var nextBox = src with
            {
                Kind = IsFieldEdited(TxtBoxKind) ? kind : src.Kind,
                X = (int)Math.Round(nx, MidpointRounding.AwayFromZero),
                Y = (int)Math.Round(ny, MidpointRounding.AwayFromZero),
                W = Math.Max(1, (int)Math.Round(nw, MidpointRounding.AwayFromZero)),
                H = Math.Max(1, (int)Math.Round(nh, MidpointRounding.AwayFromZero)),
                ExactX = nx, ExactY = ny, ExactW = nw, ExactH = nh
            };

            if (!isBdy)
            {
                nextBox = nextBox with
                {
                    Injury = IsFieldEdited(TxtItrInjury) ? (inj == 0 ? null : inj) : src.Injury,
                    Fall = IsFieldEdited(TxtItrFall) ? (fall == 0 ? null : fall) : src.Fall,
                    Bdefend = IsFieldEdited(TxtItrBdefend) ? (bdef == 0 ? null : bdef) : src.Bdefend,
                    Effect = IsFieldEdited(TxtItrEffect) ? (eff == 0 ? null : eff) : src.Effect,
                    Dvx = IsFieldEdited(TxtItrDvx) ? (dvx == 0 ? null : dvx) : src.Dvx,
                    Dvy = IsFieldEdited(TxtItrDvy) ? (dvy == 0 ? null : dvy) : src.Dvy,
                    Vrest = IsFieldEdited(TxtItrVrest) ? (vrest == 0 ? null : vrest) : src.Vrest,
                    Arest = IsFieldEdited(TxtItrArest) ? (arest == 0 ? null : arest) : src.Arest,
                    Zwidth = IsFieldEdited(TxtItrZwidth) ? (zw == 0 ? null : zw) : src.Zwidth
                };
            }
            return nextBox;
        }

        var updated = new List<Lf2Frame>(selectedFrames.Count);
        foreach (Lf2Frame f in selectedFrames)
        {
            if (isBdy)
            {
                var list = f.Bodies.ToList();
                if (target.Index < list.Count) list[target.Index] = ApplyBoxEdits(list[target.Index]);
                else list.Add(ApplyBoxEdits(primaryBox with { ExtraAttrs = primaryBox.ExtraAttrs?.ToList() }));
                updated.Add(f with { Bodies = list });
            }
            else
            {
                var list = f.Itrs.ToList();
                if (target.Index < list.Count) list[target.Index] = ApplyBoxEdits(list[target.Index]);
                else list.Add(ApplyBoxEdits(primaryBox with { ExtraAttrs = primaryBox.ExtraAttrs?.ToList() }));
                updated.Add(f with { Itrs = list });
            }
        }

        CommitMultiFrameChanges(updated, indices, primaryIdx, target, pushUndo: true, refreshCanvas: false, keepFocus: true);
    }

    private void PointField_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { CommitPointFields(); Focus(); } }
    private void PointField_Commit(object sender, RoutedEventArgs e) { if (_isInitialized && !_suppressEditorFields) CommitPointFields(); }

    private void CommitPointFields()
    {
        TextBox[] allBoxes = [TxtPointX, TxtPointY, TxtPointKind, TxtOpointOid, TxtOpointAction, TxtOpointFacing];
        var edited = allBoxes.Where(IsFieldEdited).ToList();
        if (edited.Count == 0) return;

        var selectedFrames = GetSelectedFrames(out var indices, out int primaryIdx);
        Lf2Frame? primary = _session.GetFrame(primaryIdx);
        EditTargetRef? target = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;
        if (primary == null || target?.Kind != EditTargetKind.Point || target.Index >= primary.Points.Count) return;

        double nx = 0, ny = 0;
        int pk = 0, newOid = 0;
        int? newAction = null, newFacing = null;
        if ((IsFieldEdited(TxtPointX) && !TryParseDouble(TxtPointX.Text, out nx)) ||
            (IsFieldEdited(TxtPointY) && !TryParseDouble(TxtPointY.Text, out ny)) ||
            (IsFieldEdited(TxtPointKind) && !TryParseInt(TxtPointKind.Text, out pk)) ||
            (IsFieldEdited(TxtOpointOid) && !TryParseInt(TxtOpointOid.Text, out newOid)))
        {
            RestoreEditedFields(allBoxes);
            return;
        }
        if (IsFieldEdited(TxtOpointAction))
        {
            newAction = ParseNullableInt(TxtOpointAction.Text, out bool ok);
            if (!ok) { RestoreEditedFields(allBoxes); return; }
        }
        if (IsFieldEdited(TxtOpointFacing))
        {
            newFacing = ParseNullableInt(TxtOpointFacing.Text, out bool ok);
            if (!ok) { RestoreEditedFields(allBoxes); return; }
        }

        Lf2Point primaryPt = primary.Points[target.Index];
        int missingCount = selectedFrames.Count(f => target.Index >= f.Points.Count || !string.Equals(f.Points[target.Index].Tag, primaryPt.Tag, StringComparison.OrdinalIgnoreCase));
        if (selectedFrames.Count > 1 && (missingCount > 0 || edited.Any(b => _loadedFieldSnapshots[b] == MultiValueMarker)))
        {
            string warn = missingCount > 0
                ? $"選取的 {selectedFrames.Count} 格中有 {missingCount} 格原本沒有這個點位，確定要同步補寫到全部 {selectedFrames.Count} 格嗎？"
                : $"選取的 {selectedFrames.Count} 格中，該點位欄位的原本數值不一致，確定要全部同步覆寫嗎？";
            if (!ConfirmMultiOverwrite(warn))
            {
                RestoreEditedFields(allBoxes);
                return;
            }
        }

        StopPlayback();
        Lf2Point ApplyPtEdits(Lf2Point src)
        {
            var res = src with
            {
                X = IsFieldEdited(TxtPointX) ? nx : src.X,
                Y = IsFieldEdited(TxtPointY) ? ny : src.Y,
                Kind = IsFieldEdited(TxtPointKind) ? pk : src.Kind
            };
            if (string.Equals(src.Tag, "o", StringComparison.OrdinalIgnoreCase))
            {
                int finalOid = IsFieldEdited(TxtOpointOid) ? newOid : (src.SubValue ?? 0);
                res = res with
                {
                    SubValue = finalOid,
                    Action = IsFieldEdited(TxtOpointAction) ? newAction : src.Action,
                    Facing = IsFieldEdited(TxtOpointFacing) ? newFacing : src.Facing,
                    Label = $"o:{finalOid}"
                };
            }
            return res;
        }

        var updated = new List<Lf2Frame>(selectedFrames.Count);
        foreach (Lf2Frame f in selectedFrames)
        {
            var pts = f.Points.ToList();
            if (target.Index < pts.Count && string.Equals(pts[target.Index].Tag, primaryPt.Tag, StringComparison.OrdinalIgnoreCase))
                pts[target.Index] = ApplyPtEdits(pts[target.Index]);
            else
                pts.Add(ApplyPtEdits(primaryPt with { ExtraAttrs = primaryPt.ExtraAttrs?.ToList() }));
            updated.Add(f with { Points = pts });
        }

        CommitMultiFrameChanges(updated, indices, primaryIdx, target, pushUndo: true, refreshCanvas: false, keepFocus: true);
    }

    private static bool TryParseInt(string raw, out int value) =>
        int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    private static bool TryParseDouble(string raw, out double value) =>
        double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private static int? ParseNullableInt(string raw, out bool ok)
    {
        string t = raw.Trim();
        if (string.IsNullOrEmpty(t)) { ok = true; return null; }
        if (int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v)) { ok = true; return v; }
        ok = false;
        return null;
    }

    // === 元素增刪複製微調（支援多選同步與差異確認） ===

    private void BtnAddBdy_Click(object sender, RoutedEventArgs e) => AddElementAcrossSelection(f => FrameEditSession.CreateAddBody(f), "受擊框", f => f.Bodies.Count);
    private void BtnAddItr_Click(object sender, RoutedEventArgs e) => AddElementAcrossSelection(f => FrameEditSession.CreateAddItr(f), "攻擊框", f => f.Itrs.Count);
    private void BtnAddOpoint_Click(object sender, RoutedEventArgs e) => AddElementAcrossSelection(f => FrameEditSession.CreateAddPoint(f, "o"), "子氣功", f => f.Points.Count);

    private void AddElementAcrossSelection(
        Func<Lf2Frame, (Lf2Frame Frame, EditTargetRef Target)> mutator,
        string elementName,
        Func<Lf2Frame, int> countSelector)
    {
        var frames = GetSelectedFrames(out var indices, out int primaryIdx);
        if (frames.Count == 0) return;

        if (frames.Count > 1 && frames.Select(countSelector).Distinct().Count() > 1 &&
            !ConfirmMultiOverwrite($"選取的 {frames.Count} 格原本「{elementName}」數量不同，確定要在全部 {frames.Count} 格都新增嗎？"))
        {
            return;
        }

        StopPlayback();
        EditTargetRef? selTarget = null;
        var updated = new List<Lf2Frame>(frames.Count);
        for (int i = 0; i < frames.Count; i++)
        {
            var res = mutator(frames[i]);
            updated.Add(res.Frame);
            if (indices[i] == primaryIdx) selTarget = res.Target;
        }

        CommitMultiFrameChanges(updated, indices, primaryIdx, selTarget ?? new EditTargetRef(EditTargetKind.Frame, 0), pushUndo: true, refreshCanvas: false);
    }

    private void BtnDuplicateTarget_Click(object sender, RoutedEventArgs e) => DuplicateSelectedTarget(mirror: false);
    private void BtnMirrorTarget_Click(object sender, RoutedEventArgs e) => DuplicateSelectedTarget(mirror: true);

    private void DuplicateSelectedTarget(bool mirror)
    {
        var frames = GetSelectedFrames(out var indices, out int primaryIdx);
        Lf2Frame? primary = _session.GetFrame(primaryIdx);
        EditTargetRef? sel = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;
        if (primary == null || sel == null || frames.Count == 0) return;

        if (frames.Count > 1 && HasTargetDifferences(frames, primary, sel, out string diffTitle) &&
            !ConfirmMultiOverwrite($"選取的 {frames.Count} 格原本「{diffTitle}」不一致（或部分影格缺少該框），確定要同步{(mirror ? "鏡像" : "複製")}嗎？"))
        {
            return;
        }

        StopPlayback();
        EditTargetRef? nextTarget = null;
        var updated = new List<Lf2Frame>(frames.Count);
        for (int i = 0; i < frames.Count; i++)
        {
            var res = FrameEditSession.CreateDuplicateBox(frames[i], sel, mirror);
            if (res != null)
            {
                updated.Add(res.Value.Frame);
                if (indices[i] == primaryIdx) nextTarget = res.Value.Target;
            }
        }

        if (updated.Count > 0)
            CommitMultiFrameChanges(updated, indices, primaryIdx, nextTarget ?? sel, pushUndo: true, refreshCanvas: false);
    }

    private void BtnDeleteTarget_Click(object sender, RoutedEventArgs e) => DeleteSelectedTarget();

    private void DeleteSelectedTarget()
    {
        var frames = GetSelectedFrames(out var indices, out int primaryIdx);
        Lf2Frame? primary = _session.GetFrame(primaryIdx);
        EditTargetRef? sel = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;
        if (primary == null || sel == null || frames.Count == 0) return;

        if (frames.Count > 1 && HasTargetDifferences(frames, primary, sel, out string diffTitle) &&
            !ConfirmMultiOverwrite($"選取的 {frames.Count} 格原本「{diffTitle}」位置或數量不盡相同，確定要一起刪除這個元件嗎？"))
        {
            return;
        }

        StopPlayback();
        EditTargetRef? nextTarget = null;
        var updated = new List<Lf2Frame>(frames.Count);
        for (int i = 0; i < frames.Count; i++)
        {
            var res = FrameEditSession.CreateDeleteTarget(frames[i], sel);
            if (res != null)
            {
                updated.Add(res.Value.Frame);
                if (indices[i] == primaryIdx) nextTarget = res.Value.NextSelection;
            }
        }

        if (updated.Count > 0)
            CommitMultiFrameChanges(updated, indices, primaryIdx, nextTarget ?? new EditTargetRef(EditTargetKind.Frame, 0), pushUndo: true, refreshCanvas: false);
    }

    private void NudgeSelectedTarget(int dx, int dy)
    {
        var frames = GetSelectedFrames(out var indices, out int primaryIdx);
        Lf2Frame? primary = _session.GetFrame(primaryIdx);
        EditTargetRef? sel = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;
        if (primary == null || sel == null || frames.Count == 0) return;

        Lf2Frame? nudgedPrimary = FrameEditSession.CreateNudgeTarget(primary, sel, dx, dy);
        if (nudgedPrimary == null) return;

        if (frames.Count > 1 && HasTargetDifferences(frames, primary, sel, out string diffTitle) &&
            !ConfirmMultiOverwrite($"選取的 {frames.Count} 格中，部分影格原本的「{diffTitle}」不同，確定要同步覆寫並對齊微調後的位置嗎？"))
        {
            return;
        }

        StopPlayback();
        var updated = frames.Select(f => ApplyTargetClone(f, nudgedPrimary, sel)).ToList();
        CommitMultiFrameChanges(updated, indices, primaryIdx, sel, pushUndo: true, refreshCanvas: sel.Kind == EditTargetKind.Center);
    }

    private static bool ConfirmMultiOverwrite(string message) =>
        MessageBox.Show(message, "多選同步確認", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

    private static bool HasTargetDifferences(
        IReadOnlyList<Lf2Frame> frames,
        Lf2Frame primary,
        EditTargetRef target,
        out string title)
    {
        switch (target.Kind)
        {
            case EditTargetKind.Center:
                title = "中心點";
                return frames.Any(f => f.CenterX != primary.CenterX || f.CenterY != primary.CenterY);

            case EditTargetKind.Body:
                title = $"受擊框 #{target.Index + 1}";
                if (target.Index >= primary.Bodies.Count) return true;
                Lf2Box pBdy = primary.Bodies[target.Index];
                return frames.Any(f => target.Index >= f.Bodies.Count || !AreBoxesGeomEqual(f.Bodies[target.Index], pBdy));

            case EditTargetKind.Itr:
                title = $"攻擊框 #{target.Index + 1}";
                if (target.Index >= primary.Itrs.Count) return true;
                Lf2Box pItr = primary.Itrs[target.Index];
                return frames.Any(f => target.Index >= f.Itrs.Count || !AreBoxesGeomEqual(f.Itrs[target.Index], pItr));

            case EditTargetKind.Point:
                title = $"點位 #{target.Index + 1}";
                if (target.Index >= primary.Points.Count) return true;
                Lf2Point pPt = primary.Points[target.Index];
                return frames.Any(f => target.Index >= f.Points.Count ||
                    !string.Equals(f.Points[target.Index].Tag, pPt.Tag, StringComparison.OrdinalIgnoreCase) ||
                    Math.Abs(f.Points[target.Index].X - pPt.X) > 1e-9 ||
                    Math.Abs(f.Points[target.Index].Y - pPt.Y) > 1e-9);

            default:
                title = "影格";
                return false;
        }
    }

    private static bool AreBoxesGeomEqual(Lf2Box a, Lf2Box b) =>
        Math.Abs((a.ExactX ?? a.X) - (b.ExactX ?? b.X)) < 1e-9 &&
        Math.Abs((a.ExactY ?? a.Y) - (b.ExactY ?? b.Y)) < 1e-9 &&
        Math.Abs((a.ExactW ?? a.W) - (b.ExactW ?? b.W)) < 1e-9 &&
        Math.Abs((a.ExactH ?? a.H) - (b.ExactH ?? b.H)) < 1e-9;

    private static Lf2Frame ApplyTargetClone(Lf2Frame dst, Lf2Frame src, EditTargetRef target)
    {
        switch (target.Kind)
        {
            case EditTargetKind.Center:
                return dst with { CenterX = src.CenterX, CenterY = src.CenterY };

            case EditTargetKind.Body when target.Index < src.Bodies.Count:
            {
                Lf2Box copy = src.Bodies[target.Index] with { ExtraAttrs = src.Bodies[target.Index].ExtraAttrs?.ToList() };
                var list = dst.Bodies.ToList();
                if (target.Index < list.Count) list[target.Index] = copy;
                else list.Add(copy);
                return dst with { Bodies = list };
            }

            case EditTargetKind.Itr when target.Index < src.Itrs.Count:
            {
                Lf2Box copy = src.Itrs[target.Index] with { ExtraAttrs = src.Itrs[target.Index].ExtraAttrs?.ToList() };
                var list = dst.Itrs.ToList();
                if (target.Index < list.Count) list[target.Index] = copy;
                else list.Add(copy);
                return dst with { Itrs = list };
            }

            case EditTargetKind.Point when target.Index < src.Points.Count:
            {
                Lf2Point copy = src.Points[target.Index] with { ExtraAttrs = src.Points[target.Index].ExtraAttrs?.ToList() };
                var list = dst.Points.ToList();
                if (target.Index < list.Count) list[target.Index] = copy;
                else list.Add(copy);
                return dst with { Points = list };
            }

            default:
                return dst;
        }
    }

    private void CommitSingleFrameMutation(Lf2Frame updatedFrame, EditTargetRef selectTarget, bool pushUndo, bool keepInspectorFocus)
    {
        int primaryIdx = GetPrimarySelectedFrameIndex();
        CommitMultiFrameChanges([updatedFrame], [primaryIdx], primaryIdx, selectTarget, pushUndo, refreshCanvas: false, keepFocus: keepInspectorFocus);
    }

    private void CommitMultiFrameChanges(
        IReadOnlyList<Lf2Frame> updatedFrames,
        IReadOnlyList<int> selectedIndices,
        int primaryIndex,
        EditTargetRef selectTarget,
        bool pushUndo,
        bool refreshCanvas,
        bool keepFocus = false)
    {
        if (!_session.CommitMultiFrameMutation(updatedFrames, pushUndo, out string? error))
        {
            SetStatusError(error ?? "局部更新失敗。");
            return;
        }

        RefreshFrameListEntries(selectedIndices);
        UpdateSessionUiState();

        if (!keepFocus) RefreshEditTargetList(selectTarget);
        else LoadSelectedTargetIntoInspector();

        if (refreshCanvas)
        {
            RenderCurrentFrame();
            return;
        }

        Lf2Frame? parsedPrimary = _session.GetFrame(primaryIndex);
        if (parsedPrimary != null)
            _stage.UpdateFrameAndSelection(parsedPrimary, selectTarget);
    }

    private void UpdateTargetItemText(EditTargetRef target, Lf2Frame f)
    {
        if (ListEditTargets.ItemsSource is not List<EditTargetItem> items) return;
        int listIdx = items.FindIndex(x => x.Target == target);
        if (listIdx < 0) return;

        _suppressEditorList = true;
        items[listIdx] = items[listIdx] with { Label = FormatTargetLabel(f, target) };
        ListEditTargets.Items.Refresh();
        ListEditTargets.SelectedIndex = listIdx;
        _suppressEditorList = false;
    }

    // === 復原重做與存檔 ===

    private void BtnUndo_Click(object sender, RoutedEventArgs e) => PerformUndo();
    private void BtnRedo_Click(object sender, RoutedEventArgs e) => PerformRedo();

    private void PerformUndo()
    {
        if (!_session.CanUndo) return;
        CloseAllPopups();
        StopPlayback();

        var selected = GetSelectedFrameIndices();
        int primary = GetPrimarySelectedFrameIndex();
        EditTargetRef? sel = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;

        if (!_session.Undo(out string? err)) { SetStatusError(err ?? "復原失敗。"); return; }

        PopulateFrameList(selected, primary);
        UpdateSessionUiState();
        LoadHeaderIntoInspector();
        RefreshEditTargetList(sel);
        RenderCurrentFrame();
        SetStatusSuccess("已復原上一步操作。");
    }

    private void PerformRedo()
    {
        if (!_session.CanRedo) return;
        CloseAllPopups();
        StopPlayback();

        var selected = GetSelectedFrameIndices();
        int primary = GetPrimarySelectedFrameIndex();
        EditTargetRef? sel = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;

        if (!_session.Redo(out string? err)) { SetStatusError(err ?? "重做失敗。"); return; }

        PopulateFrameList(selected, primary);
        UpdateSessionUiState();
        LoadHeaderIntoInspector();
        RefreshEditTargetList(sel);
        RenderCurrentFrame();
        SetStatusSuccess("已重做上一步操作。");
    }

    private void BtnSaveTxt_Click(object sender, RoutedEventArgs e) => SaveTxt();

    private void SaveTxt()
    {
        Focus();
        if (_session.CurrentRawText == null) { SetStatusError("尚未載入氣功設定檔。"); return; }
        if (_session.LoadedTxtPath == null) { SaveTxtAs(); return; }
        if (!_session.Save(out string? err)) { SetStatusError(err ?? "儲存失敗。"); return; }

        _lastSavedTxtPath = _session.LoadedTxtPath;
        BtnOpenOutputFolder.IsEnabled = true;
        UpdateSessionUiState();
        SaveFeedbackHelper.ShowSavedFeedback(BtnSaveTxt);
        SetStatusSuccess($"已儲存變更至：{_session.LoadedTxtPath}");
    }

    private void BtnSaveAsTxt_Click(object sender, RoutedEventArgs e) => SaveTxtAs();

    private void SaveTxtAs()
    {
        Focus();
        if (_session.CurrentRawText == null) { SetStatusError("尚未載入氣功設定檔。"); return; }

        var dlg = new SaveFileDialog
        {
            Title = "另存氣功設定檔 (.txt)",
            Filter = "LF2 文字設定檔 (*.txt)|*.txt|所有檔案 (*.*)|*.*",
            FileName = _session.LoadedTxtPath != null ? Path.GetFileName(_session.LoadedTxtPath) : "ball_edited.txt",
            InitialDirectory = _session.LoadedTxtPath != null ? Path.GetDirectoryName(_session.LoadedTxtPath) : null
        };
        if (dlg.ShowDialog() == true)
        {
            if (!_session.SaveAs(dlg.FileName, out string? err)) { SetStatusError(err ?? "另存失敗。"); return; }
            _lastSavedTxtPath = dlg.FileName;
            BtnOpenOutputFolder.IsEnabled = true;
            RefreshObjectCatalogAndDetectedOid(dlg.FileName);
            UpdateSessionUiState();
            SaveFeedbackHelper.ShowSavedFeedback(BtnSaveAsTxt);
            SetStatusSuccess($"已另存至：{dlg.FileName}");
        }
    }

    private void BtnOpenOutputFolder_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastSavedTxtPath) || !SaveFeedbackHelper.OpenOutputLocation(_lastSavedTxtPath, selectFile: true))
            SetStatusError("找不到最近一次儲存的檔案位置。");
    }

    // === 舞台渲染 ===

    private void BtnFitAll_Click(object sender, RoutedEventArgs e) => _stage.FitView(includeOverlayBounds: true);

    private string? RenderCurrentFrame()
    {
        Lf2ParsedDocument? doc = _session.Document;
        int curIdx = GetPrimarySelectedFrameIndex();
        Lf2Frame? frame = _session.GetFrame(curIdx);

        if (doc == null || frame == null) { _stage.Clear(); return null; }

        TxtJumpId.Text = frame.Id.ToString(CultureInfo.InvariantCulture);

        string txtKey = _session.LoadedTxtPath ?? string.Empty;
        var cacheKey = (txtKey, _session.SpriteRootDir, frame.Pic);
        string? imgWarning = null;

        if (!_ballBitmapCache.TryGetValue(cacheKey, out CachedBallSprite? cached))
        {
            CroppedSpriteResult? crop = _spriteService.CropFrame(doc.Header, frame.Pic, _session.SpriteRootDir, out imgWarning);
            if (crop != null)
            {
                cached = new CachedBallSprite(
                    ImageLoadHelper.LoadFromBytes(crop.PngBytes),
                    crop.PixelWidth,
                    crop.PixelHeight,
                    crop.Scale);
                _ballBitmapCache[cacheKey] = cached;
            }
        }

        int hostW, hostH;
        double drawScale;
        BitmapImage? mainBitmap = null;

        if (cached != null)
        {
            hostW = cached.PixelWidth;
            hostH = cached.PixelHeight;
            drawScale = cached.Scale;
            mainBitmap = cached.Bitmap;
        }
        else
        {
            Lf2SpriteSheetDef? sheet = doc.Header.Sheets.FirstOrDefault(s => frame.Pic >= s.StartPic && frame.Pic <= s.EndPic);
            int fallbackScale = Math.Max(1, doc.Header.Resized);
            hostW = (sheet?.CellW ?? (doc.Format == Lf2DataFormat.Remastered ? 90 : 79)) * fallbackScale;
            hostH = (sheet?.CellH ?? (doc.Format == Lf2DataFormat.Remastered ? 90 : 79)) * fallbackScale;
            drawScale = fallbackScale;
        }

        _currentDrawScale = drawScale;
        SyncStageLayerFlags();

        bool isSimulatingMove = _playTimer != null && _playTimer.IsEnabled && ChkPlaySimulateMove.IsChecked == true;
        Lf2Frame stageFrame = isSimulatingMove && (_simOffsetX != 0 || _simOffsetY != 0)
            ? frame with
            {
                CenterX = frame.CenterX - (int)Math.Round(_simOffsetX, MidpointRounding.AwayFromZero),
                CenterY = frame.CenterY - (int)Math.Round(_simOffsetY, MidpointRounding.AwayFromZero)
            }
            : frame;

        var (onionBmp, onionFrame, onionScale, onionW, onionH) = ResolveOnionData(curIdx);
        IReadOnlyList<StageExternalSprite> refSprites = BuildRefOverlaySprites(stageFrame, drawScale);

        _stage.SetStage(
            frame: stageFrame,
            hostW: hostW,
            hostH: hostH,
            drawScale: drawScale,
            mainBitmap: mainBitmap,
            selectedTarget: (ListEditTargets.SelectedItem as EditTargetItem)?.Target,
            onionBitmap: onionBmp,
            onionFrame: onionFrame,
            onionScale: onionScale,
            onionPixelW: onionW,
            onionPixelH: onionH,
            externalSprites: refSprites);

        return imgWarning;
    }

    private void RefreshOnionSkinOnly()
    {
        var (onionBmp, onionFrame, onionScale, onionW, onionH) = ResolveOnionData(GetPrimarySelectedFrameIndex());
        _stage.UpdateOnionSkin(onionBmp, onionFrame, onionScale, onionW, onionH);
    }

    private (BitmapImage? Bitmap, Lf2Frame? Frame, double Scale, int PixelW, int PixelH) ResolveOnionData(int curIdx)
    {
        if (ChkOnionSkin.IsChecked != true || _session.Document == null || curIdx <= 0)
            return (null, null, 1.0, 0, 0);

        Lf2Frame? prev = _session.GetFrame(curIdx - 1);
        if (prev == null) return (null, null, 1.0, 0, 0);

        CroppedSpriteResult? crop = _spriteService.CropFrame(_session.Document.Header, prev.Pic, _session.SpriteRootDir, out _);
        if (crop == null) return (null, null, 1.0, 0, 0);

        return (ImageLoadHelper.LoadFromBytes(crop.PngBytes), prev, crop.Scale, crop.PixelWidth, crop.PixelHeight);
    }

    private void RefreshRefOverlayOnly(Lf2Frame? overrideBallFrame = null)
    {
        Lf2Frame? ballFrame = overrideBallFrame ?? _session.GetFrame(GetPrimarySelectedFrameIndex());
        if (ballFrame == null) { _stage.ClearExternalOverlays(); return; }
        _stage.SetExternalOverlays(BuildRefOverlaySprites(ballFrame, _currentDrawScale));
    }

    private IReadOnlyList<StageExternalSprite> BuildRefOverlaySprites(Lf2Frame ballFrame, double ballDrawScale)
    {
        if (ChkShowRefOverlay.IsChecked != true || _refAsset == null || CmbRefFrames.SelectedIndex < 0)
            return Array.Empty<StageExternalSprite>();

        int refIdx = CmbRefFrames.SelectedIndex;
        if (refIdx >= _refAsset.Document.Frames.Count) return Array.Empty<StageExternalSprite>();

        Lf2Frame refFrame = _refAsset.Document.Frames[refIdx];
        OverlaySpritePlacement? placement = _catalogService.BuildReferencePlacement(
            ballFrame, ballDrawScale, _refAsset, refFrame, _detectedBallOid, _refOffsetX, _refOffsetY, out string? warn);

        if (placement == null)
        {
            if (!_isRefDragging && !string.IsNullOrEmpty(warn)) SetStatusWarning(warn);
            return Array.Empty<StageExternalSprite>();
        }

        var key = (_refAsset.TxtPath, _refAsset.SpriteRootDir, refFrame.Id);
        if (!_refBitmapCache.TryGetValue(key, out BitmapImage? bmp))
        {
            bmp = ImageLoadHelper.LoadFromBytes(placement.PngBytes);
            _refBitmapCache[key] = bmp;
        }

        return bmp != null ? [new StageExternalSprite(placement, bmp)] : Array.Empty<StageExternalSprite>();
    }

    private void SetStatusSuccess(string message) => StatusBannerHelper.SetSuccess(StatusBanner, TxtStatus, message);
    private void SetStatusWarning(string message) => StatusBannerHelper.SetWarning(StatusBanner, TxtStatus, message);
    private void SetStatusError(string message) => StatusBannerHelper.SetError(StatusBanner, TxtStatus, message);
}