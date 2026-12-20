using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Lf2ModKit.App.Common;
using Lf2ModKit.Core.BallEditor;
using Lf2ModKit.Core.CharacterEditor;
using Lf2ModKit.Core.FrameEditing;
using Lf2ModKit.Core.FrameEditor;
using Lf2ModKit.Core.FrameInspector;
using Microsoft.Win32;
using Path = System.IO.Path;

namespace Lf2ModKit.App.Modules.FrameEditor;

public partial class FrameEditorView : UserControl
{
    private enum DocEditorKind
    {
        Character,
        Ball,
        Weapon
    }

    private sealed record FrameListEntry(int Id, string Text)
    {
        public override string ToString() => Text;
    }

    private sealed record WeaponComboEntry(
        WeaponCatalogItem? Item,
        BitmapImage? Thumbnail,
        string DisplayLabel)
    {
        public Visibility ImageVisibility => Thumbnail != null ? Visibility.Visible : Visibility.Collapsed;
    }

    private sealed record CachedSprite(BitmapImage? Bitmap, int PixelWidth, int PixelHeight, double Scale);

    private static readonly Brush PopupHeaderBrush = CreateFrozenBrush(0xA8, 0xA8, 0xB4);

    private readonly Lf2SpriteSheetService _spriteService = new();
    private readonly ExternalOverlayAssetService _overlayAssetService = new();
    private readonly FrameEditSession _session = new();
    private readonly FrameStageController _stage;

    private readonly DebounceDispatcher _rawEditDebounce = new(280);
    private readonly DebounceDispatcher _watcherDebounce = new(120);

    private readonly Dictionary<(string TxtPath, string? RootDir, int FrameId), BitmapImage?> _overlayBitmapCache = new();
    private readonly Dictionary<int, ExternalOverlayAsset?> _oidAssetCache = new();
    private readonly Dictionary<(string TxtPath, string? RootDir, int PicId), CachedSprite> _mainSpriteCache = new();
    private readonly Dictionary<int, SheetPreviewGroup> _sheetPickerCache = new();
    private readonly List<WeaponCatalogItem> _weaponCatalog = new();
    private readonly List<Lf2ObjectCatalogEntry> _objectCatalog = new();
    private readonly Stack<int> _navHistory = new();

    private FileSystemWatcher? _fileWatcher;
    private DateTime _lastKnownDiskWriteUtc;

    private DocEditorKind _docKind = DocEditorKind.Character;
    private int? _detectedOid;
    private string? _lastScannedWeaponDir;
    private string? _lastSavedTxtPath;
    private double _currentDrawScale = 1.0;

    private ExternalOverlayAsset? _sampleWeaponAsset;
    private EditTargetRef? _selectedTarget;

    private DispatcherTimer? _playTimer;
    private int _playTickCountdown;
    private int _playAnchorIndex;
    private string _playAnchorActionName = "-";
    private bool _playUsedNextChain;
    private bool _playAnchorStartedWithTerminal;
    private double _simOffsetX;
    private double _simOffsetY;
    private int _simVelX;
    private int _simVelY;

    private bool _isInitialized;
    private bool _suppressListSelection;
    private bool _suppressRawTextChanged;
    private bool _suppressWeaponCombo;
    private bool _isProgrammaticNav;
    private bool _isApplyingRawEdit;

    public FrameEditorView()
    {
        InitializeComponent();

        _stage = new FrameStageController(Viewport);
        _stage.StageCursorMoved += OnStageCursorMoved;
        _stage.TargetSelected += OnStageTargetSelected;
        _stage.UndoSnapshotRequested += OnStageUndoSnapshotRequested;
        _stage.DragPreviewChanged += OnStageDragPreviewChanged;
        _stage.DragCommitted += OnStageDragCommitted;

        Viewport.ZoomChanged += (_, z) => UpdateCanvasZoomBadge(z);

        RebuildWeaponCatalogCombo();
        _isInitialized = true;
        UpdateTargetButtonsState();
    }

    private void UserControl_Loaded(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        if (_fileWatcher != null && ChkAutoReload.IsChecked == true)
        {
            _fileWatcher.EnableRaisingEvents = true;
            CheckDiskModifiedWhileHidden();
        }
    }

    private void UserControl_Unloaded(object sender, RoutedEventArgs e)
    {
        PopupDisplayOptions.IsOpen = false;
        PopupIncomingSources.IsOpen = false;
        StopPlayback();

        _rawEditDebounce.Cancel();
        _watcherDebounce.Cancel();
        if (_fileWatcher != null)
            _fileWatcher.EnableRaisingEvents = false;
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    // === 畫布浮動控制項 ===

    private void BtnCanvasFit_Click(object sender, RoutedEventArgs e) => Viewport.FitToView(padding: 16.0);
    private void BtnFitAll_Click(object sender, RoutedEventArgs e) => _stage.FitView(includeOverlayBounds: true);
    private void BtnCanvasZoomOut_Click(object sender, RoutedEventArgs e) => Viewport.SetZoom(Viewport.Zoom / 1.25);
    private void BtnCanvasZoomIn_Click(object sender, RoutedEventArgs e) => Viewport.SetZoom(Viewport.Zoom * 1.25);
    private void BtnCanvasReset1x_Click(object sender, RoutedEventArgs e) => Viewport.ResetView();

    private void UpdateCanvasZoomBadge(double zoom)
    {
        if (Viewport.StageWidth <= 0 || Viewport.StageHeight <= 0)
        {
            TxtCanvasZoom.Text = "—";
            return;
        }
        double pct = Math.Round(zoom * 100);
        TxtCanvasZoom.Text = Viewport.IsFitToView ? $"適應 ({pct}%)" : $"{pct}%";
    }

    private void OnStageCursorMoved(int x, int y, bool inside) =>
        TxtCursorCoord.Text = inside ? $"游標: ({x}, {y})" : "游標: —";

    // === 鍵盤快捷鍵 ===

    private void UserControl_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_isInitialized || _session.Document == null) return;

        bool isEditingText = Keyboard.FocusedElement is TextBoxBase tb && !tb.IsReadOnly;

        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (e.Key == Key.S)
            {
                _rawEditDebounce.Flush();
                SaveTxt();
                e.Handled = true;
                return;
            }
            if (!isEditingText && e.Key == Key.Z) { PerformUndo(); e.Handled = true; return; }
            if (!isEditingText && e.Key == Key.Y) { PerformRedo(); e.Handled = true; return; }
            if (!isEditingText && e.Key == Key.D) { DuplicateSelectedTarget(mirror: false); e.Handled = true; return; }
        }

        if (e.Key == Key.Escape)
        {
            PopupDisplayOptions.IsOpen = false;
            PopupIncomingSources.IsOpen = false;
            e.Handled = true;
            return;
        }

        if (isEditingText) return;

        if (e.Key == Key.PageUp) { StepFrame(-1); e.Handled = true; return; }
        if (e.Key == Key.PageDown) { StepFrame(+1); e.Handled = true; return; }
        if (e.Key == Key.Space) { TogglePlayback(); e.Handled = true; return; }

        if (e.Key == Key.Delete && !ListFrames.IsKeyboardFocusWithin)
        {
            DeleteSelectedTarget();
            e.Handled = true;
            return;
        }

        if (!ListFrames.IsKeyboardFocusWithin)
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

    // === 檔案開啟、拖放與外部監聽熱重載 ===

    private void File_PreviewDragOver(object sender, DragEventArgs e) =>
        FileDropHelper.HandleDragOver(e, allowFiles: true, allowDirectories: true);

    private void Main_PreviewDrop(object sender, DragEventArgs e)
    {
        if (!FileDropHelper.TryGetDroppedPath(e, out string path, out bool isDir, allowFiles: true, allowDirectories: true))
            return;

        e.Handled = true;
        if (!isDir)
        {
            LoadTxtFile(path);
        }
        else
        {
            _session.SpriteRootDir = path;
            _spriteService.ClearCache();
            _mainSpriteCache.Clear();
            _sheetPickerCache.Clear();
            string? warn = RenderCurrentFrame();
            if (warn == null) StatusBannerHelper.SetSuccess(StatusBanner, TxtStatus, $"已設定圖檔目錄：{path}");
            else StatusBannerHelper.SetError(StatusBanner, TxtStatus, $"已設定圖檔目錄：{path}，但目前影格{warn}。");
        }
    }

    private void BtnOpenTxt_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "選擇要編輯的 LF2 設定檔 (.txt)",
            Filter = "LF2 文字設定檔 (*.txt)|*.txt|所有檔案 (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true)
            LoadTxtFile(dlg.FileName);
    }

    private void BtnOpenExternal_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_session.LoadedTxtPath) || !File.Exists(_session.LoadedTxtPath))
        {
            StatusBannerHelper.SetWarning(StatusBanner, TxtStatus, "尚未載入本機 .txt 檔案。");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(_session.LoadedTxtPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusBannerHelper.SetError(StatusBanner, TxtStatus, $"無法用外部編輯器開啟：{ex.Message}");
        }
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
            _mainSpriteCache.Clear();
            _sheetPickerCache.Clear();
            string? warn = RenderCurrentFrame();
            if (warn == null) StatusBannerHelper.SetSuccess(StatusBanner, TxtStatus, $"圖檔根目錄已設為：{dlg.FolderName}");
            else StatusBannerHelper.SetError(StatusBanner, TxtStatus, $"圖檔根目錄已設為：{dlg.FolderName}，但目前影格{warn}。");
        }
    }

    private void BtnReloadImages_Click(object sender, RoutedEventArgs e)
    {
        _spriteService.ClearCache();
        _overlayAssetService.ClearCache();
        _overlayBitmapCache.Clear();
        _oidAssetCache.Clear();
        _mainSpriteCache.Clear();
        _sheetPickerCache.Clear();

        if (!string.IsNullOrEmpty(_lastScannedWeaponDir))
            ScanWeaponCatalogFromPath(_lastScannedWeaponDir, showStatus: false);

        RenderCurrentFrame();
        StatusBannerHelper.SetSuccess(StatusBanner, TxtStatus, "已清空圖片快取並重新渲染目前影格。");
    }

    private void AutoReload_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _fileWatcher == null) return;
        _fileWatcher.EnableRaisingEvents = ChkAutoReload.IsChecked == true;
    }

    private void OpointPreviewOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitialized) RefreshExternalOverlayOnly();
    }

    private void LoadTxtFile(string filePath, bool preserveViewState = false, int? targetFrameId = null)
    {
        PopupDisplayOptions.IsOpen = false;
        PopupIncomingSources.IsOpen = false;
        StopPlayback();

        if (!_session.LoadFromFile(filePath, _spriteService, out string? error) || _session.Document == null)
        {
            StatusBannerHelper.SetError(StatusBanner, TxtStatus, error ?? "讀取設定檔失敗。");
            return;
        }

        _lastKnownDiskWriteUtc = File.GetLastWriteTimeUtc(filePath);
        SetupFileWatcher(filePath);

        _sheetPickerCache.Clear();
        _mainSpriteCache.Clear();
        _oidAssetCache.Clear();
        if (!preserveViewState) _navHistory.Clear();

        DetectDocKindAndCatalog(filePath, _session.Document);
        ApplyDocKindUiPanels(filePath, preserveViewState);

        int selectIdx = 0;
        if (targetFrameId.HasValue)
        {
            int found = _session.FindIndexById(targetFrameId.Value);
            if (found >= 0) selectIdx = found;
        }

        PopulateFrameList(selectIdx);
        _selectedTarget = new EditTargetRef(EditTargetKind.Frame, 0);
        UpdateTargetButtonsState();

        SyncRawSourceFromSession(scrollToFrame: _session.GetFrame(selectIdx), preserveScroll: preserveViewState);
        UpdateSessionUiState();

        if (!preserveViewState) Viewport.IsFitToView = true;

        string? imgWarning = RenderCurrentFrame();
        if (!preserveViewState) _stage.FitView(includeOverlayBounds: true);

        Lf2ParsedDocument doc = _session.Document;
        string kindStr = _docKind switch
        {
            DocEditorKind.Ball => _detectedOid.HasValue ? $"氣功 oid:{_detectedOid}" : "氣功",
            DocEditorKind.Weapon => "道具",
            _ => "角色"
        };
        string fmt = doc.Format == Lf2DataFormat.Remastered ? "LF2R" : "Classic";

        if (imgWarning != null)
            StatusBannerHelper.SetWarning(StatusBanner, TxtStatus, $"已載入 [{fmt} {kindStr}] {doc.Header.Name}（共 {doc.Frames.Count} 格），但{imgWarning}。");
        else
            StatusBannerHelper.SetSuccess(StatusBanner, TxtStatus, $"{(preserveViewState ? "已重載" : "已載入")} [{fmt} {kindStr}] {doc.Header.Name}（共 {doc.Frames.Count} 格）。");
    }

    private void DetectDocKindAndCatalog(string txtPath, Lf2ParsedDocument doc)
    {
        string? manifest = BallCatalogService.FindDataManifestFile(txtPath);
        if (manifest != null)
        {
            _objectCatalog.Clear();
            _objectCatalog.AddRange(BallCatalogService.LoadObjectCatalog(manifest));
        }

        _detectedOid = null;
        int? dataType = null;
        string fullTarget = Path.GetFullPath(txtPath);
        string stem = Path.GetFileNameWithoutExtension(txtPath);

        foreach (var entry in _objectCatalog)
        {
            bool matched = !string.IsNullOrEmpty(entry.ResolvedTxtPath)
                ? string.Equals(Path.GetFullPath(entry.ResolvedTxtPath), fullTarget, StringComparison.OrdinalIgnoreCase)
                : string.Equals(Path.GetFileNameWithoutExtension(entry.FileToken), stem, StringComparison.OrdinalIgnoreCase);

            if (matched)
            {
                _detectedOid = entry.Id;
                dataType = entry.Type;
                break;
            }
        }

        if (dataType == 3) _docKind = DocEditorKind.Ball;
        else if (dataType is 1 or 2 or 4 or 6) _docKind = DocEditorKind.Weapon;
        else if (dataType == 0) _docKind = DocEditorKind.Character;
        else if (doc.Header.WeaponHp.HasValue || doc.Frames.Any(f => f.State is (>= 1000 and <= 2004))) _docKind = DocEditorKind.Weapon;
        else if (doc.Frames.Any(f => f.State is (>= 3000 and <= 3006))) _docKind = DocEditorKind.Ball;
        else _docKind = DocEditorKind.Character;

        TxtDocBadge.Text = _docKind switch
        {
            DocEditorKind.Ball => _detectedOid.HasValue ? $"氣功 oid:{_detectedOid}" : "氣功 (type 3)",
            DocEditorKind.Weapon => dataType.HasValue ? $"道具 type:{dataType}" : "道具",
            _ => _detectedOid.HasValue ? $"角色 id:{_detectedOid}" : "角色"
        };
    }

    private void ApplyDocKindUiPanels(string txtPath, bool preserveViewState)
    {
        PanelWeaponOverlay.Visibility = _docKind == DocEditorKind.Character ? Visibility.Visible : Visibility.Collapsed;
        ChkPlaySimulateMove.Visibility = _docKind == DocEditorKind.Ball ? Visibility.Visible : Visibility.Collapsed;

        if (_docKind == DocEditorKind.Character && !preserveViewState && _weaponCatalog.Count == 0)
        {
            string? nearbyWeaponDir = _overlayAssetService.TryFindNearbyWeaponFolder(txtPath);
            if (nearbyWeaponDir != null)
                ScanWeaponCatalogFromPath(nearbyWeaponDir, showStatus: false);
        }
    }

    private void SetupFileWatcher(string filePath)
    {
        if (_fileWatcher != null)
        {
            _fileWatcher.EnableRaisingEvents = false;
            _fileWatcher.Dispose();
            _fileWatcher = null;
        }

        string? dir = Path.GetDirectoryName(filePath);
        string name = Path.GetFileName(filePath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;

        _fileWatcher = new FileSystemWatcher(dir, name)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            IncludeSubdirectories = false
        };
        _fileWatcher.Changed += OnWatchedFileEvent;
        _fileWatcher.Created += OnWatchedFileEvent;
        _fileWatcher.Renamed += OnWatchedFileEvent;
        _fileWatcher.EnableRaisingEvents = ChkAutoReload.IsChecked == true;
    }

    private void OnWatchedFileEvent(object sender, FileSystemEventArgs e)
    {
        Dispatcher.BeginInvoke(() => _watcherDebounce.Debounce(HandleExternalFileModified, 120));
    }

    private void CheckDiskModifiedWhileHidden()
    {
        string? path = _session.LoadedTxtPath;
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

        DateTime diskUtc = File.GetLastWriteTimeUtc(path);
        if (diskUtc > _lastKnownDiskWriteUtc)
            HandleExternalFileModified();
    }

    private void HandleExternalFileModified()
    {
        string? path = _session.LoadedTxtPath;
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

        string? diskText = ReadFileSharedWithRetry(path);
        if (diskText == null) return;

        _lastKnownDiskWriteUtc = File.GetLastWriteTimeUtc(path);
        if (string.Equals(diskText, _session.CurrentRawText, StringComparison.Ordinal))
            return;

        if (_session.IsDirty)
        {
            MessageBoxResult res = MessageBox.Show(
                $"偵測到外部編輯器已修改「{Path.GetFileName(path)}」，但目前工具內也有尚未儲存的編輯。\n\n要放棄目前未存檔修改並載入外部新版嗎？",
                "外部檔案已變更",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (res != MessageBoxResult.Yes) return;
        }

        int? curFrameId = _session.GetFrame(ListFrames.SelectedIndex)?.Id;
        LoadTxtFile(path, preserveViewState: true, targetFrameId: curFrameId);
        StatusBannerHelper.SetSuccess(StatusBanner, TxtStatus,
            $"偵測到外部存檔，已自動同步刷新（停留在 f{curFrameId?.ToString() ?? "0"}）。");
    }

    private static string? ReadFileSharedWithRetry(string path)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                return sr.ReadToEnd();
            }
            catch (IOException) when (attempt == 0)
            {
                Thread.Sleep(40);
            }
            catch
            {
                return null;
            }
        }
        return null;
    }

    // === 底部全寬原始碼雙向同步與游標提示條 ===

    private void TxtRawSource_SelectionChanged(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        UpdateCaretHintAndLineInfo();
    }

    private void UpdateCaretHintAndLineInfo()
    {
        string text = TxtRawSource.Text;
        int caret = Math.Clamp(TxtRawSource.CaretIndex, 0, text.Length);

        int lineNo = 1;
        for (int i = 0; i < caret; i++)
        {
            if (text[i] == '\n') lineNo++;
        }

        TxtRawLineInfo.Text = string.IsNullOrEmpty(text) ? "第 — 行" : $"第 {lineNo} 行";
        TxtCaretHint.Text = Lf2ParamHintCatalog.GetHintAtCaret(text, caret);
    }

    private void TxtRawSource_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isInitialized || _suppressRawTextChanged || _session.Document == null)
            return;

        _rawEditDebounce.Debounce(ApplyRawTextEditsFromEditor, 280);
    }

    private void ApplyRawTextEditsFromEditor()
    {
        if (_session.Document == null) return;
        string newText = TxtRawSource.Text;
        if (string.Equals(newText, _session.CurrentRawText, StringComparison.Ordinal)) return;

        int? curFrameId = _session.GetFrame(ListFrames.SelectedIndex)?.Id;
        if (!_session.CommitRawTextMutation(newText, pushUndo: true, out string? error))
        {
            StatusBannerHelper.SetWarning(StatusBanner, TxtStatus, error ?? "文字尚未構成完整影格（暫停重繪，打完即恢復）。");
            return;
        }

        _isApplyingRawEdit = true;
        try
        {
            int nextIdx = curFrameId.HasValue ? _session.FindIndexById(curFrameId.Value) : -1;
            if (nextIdx < 0) nextIdx = Math.Clamp(ListFrames.SelectedIndex, 0, _session.Document.Frames.Count - 1);

            PopulateFrameList(nextIdx);
            UpdateSessionUiState();
            RenderCurrentFrame();
            StatusBannerHelper.SetSuccess(StatusBanner, TxtStatus, "已套用底部原始碼修改。");
        }
        finally
        {
            _isApplyingRawEdit = false;
        }
    }

    private void SyncRawSourceFromSession(Lf2Frame? scrollToFrame, bool preserveScroll)
    {
        string text = _session.CurrentRawText ?? string.Empty;
        double oldV = TxtRawSource.VerticalOffset;
        double oldH = TxtRawSource.HorizontalOffset;

        _suppressRawTextChanged = true;
        try
        {
            TxtRawSource.Text = text;
        }
        finally
        {
            _suppressRawTextChanged = false;
        }

        if (preserveScroll)
        {
            TxtRawSource.ScrollToVerticalOffset(oldV);
            TxtRawSource.ScrollToHorizontalOffset(oldH);
        }
        else if (scrollToFrame != null)
        {
            ScrollRawSourceToLine(scrollToFrame.StartLineIndex, moveCaret: true);
        }

        UpdateCaretHintAndLineInfo();
    }

    private void ScrollRawSourceToLine(int lineIndex, bool moveCaret)
    {
        if (lineIndex < 0 || string.IsNullOrEmpty(TxtRawSource.Text)) return;

        int charOffset = GetLineStartCharOffset(TxtRawSource.Text, lineIndex);
        if (moveCaret)
            TxtRawSource.CaretIndex = charOffset;

        void DoScroll()
        {
            Rect rect = TxtRawSource.GetRectFromCharacterIndex(charOffset);
            if (!rect.IsEmpty)
            {
                TxtRawSource.ScrollToVerticalOffset(Math.Max(0, TxtRawSource.VerticalOffset + rect.Top - 8));
                TxtRawSource.ScrollToHorizontalOffset(0);
            }
            else
            {
                TxtRawSource.ScrollToLine(lineIndex);
            }
        }

        if (TxtRawSource.IsLoaded) DoScroll();
        else Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(DoScroll));
    }

    private static int GetLineStartCharOffset(string text, int targetLine)
    {
        if (targetLine <= 0) return 0;
        int line = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                line++;
                if (line == targetLine) return Math.Min(i + 1, text.Length);
            }
        }
        return text.Length;
    }

    // === 影格清單與導覽 ===

    private void PopulateFrameList(int selectIndex)
    {
        if (_session.Document == null) return;
        var entries = _session.Document.Frames.Select(f => new FrameListEntry(f.Id, FormatFrameListText(f))).ToList();

        _suppressListSelection = true;
        ListFrames.ItemsSource = entries;
        if (entries.Count > 0)
            ListFrames.SelectedIndex = Math.Clamp(selectIndex, 0, entries.Count - 1);
        _suppressListSelection = false;
    }

    private string FormatFrameListText(Lf2Frame f)
    {
        string tag = _docKind switch
        {
            DocEditorKind.Ball => BallCatalogService.GetBallStateTag(f.State),
            DocEditorKind.Weapon => GetWeaponStateTag(f.State),
            _ => string.Empty
        };
        string tagPart = string.IsNullOrEmpty(tag) ? string.Empty : $" [{tag}]";
        return $"{f.Id,3} {f.DisplayName}{tagPart} (p:{f.Pic})";
    }

    private static string GetWeaponStateTag(int state) => state switch
    {
        1000 => "空",
        1001 => "手",
        1002 => "擲",
        1003 => "落",
        1004 => "地",
        2000 => "重飛",
        2001 => "重舉",
        2004 => "重地",
        _ => string.Empty
    };

    private void ListFrames_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || _suppressListSelection) return;

        PopupIncomingSources.IsOpen = false;
        if (!_isProgrammaticNav && (_playTimer == null || !_playTimer.IsEnabled) && _navHistory.Count > 0)
            _navHistory.Clear();

        _selectedTarget = new EditTargetRef(EditTargetKind.Frame, 0);
        UpdateTargetButtonsState();
        UpdateSessionUiState();

        Lf2Frame? f = _session.GetFrame(ListFrames.SelectedIndex);
        if (!_isApplyingRawEdit && ChkSyncCodeScroll.IsChecked == true && f != null && !TxtRawSource.IsKeyboardFocusWithin)
            ScrollRawSourceToLine(f.StartLineIndex, moveCaret: true);

        string? warn = RenderCurrentFrame();
        if (warn != null && (_playTimer == null || !_playTimer.IsEnabled))
            StatusBannerHelper.SetWarning(StatusBanner, TxtStatus, $"目前影格{warn}，請確認「圖目錄」。");
    }

    private void NavigateToFrameIndex(int targetIndex, bool pushHistory)
    {
        if (_session.Document == null || targetIndex < 0 || targetIndex >= _session.Document.Frames.Count)
            return;

        if (pushHistory)
        {
            Lf2Frame? cur = _session.GetFrame(ListFrames.SelectedIndex);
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
        int cur = Math.Max(0, ListFrames.SelectedIndex);
        NavigateToFrameIndex((cur + delta + count) % count, pushHistory: false);
    }

    private void BtnNavBack_Click(object sender, RoutedEventArgs e)
    {
        int curIdx = ListFrames.SelectedIndex;
        if (_session.Document == null || curIdx < 0) return;
        StopPlayback();

        while (_navHistory.Count > 0)
        {
            int prevId = _navHistory.Pop();
            int idx = _session.FindIndexById(prevId);
            if (idx >= 0) { NavigateToFrameIndex(idx, pushHistory: false); return; }
        }

        Lf2Frame cur = _session.Document.Frames[curIdx];
        var sources = _session.FindIncomingSourcesInDocument(curIdx);
        if (sources.Count == 0)
        {
            StatusBannerHelper.SetWarning(StatusBanner, TxtStatus, $"f{cur.Id} [{cur.DisplayName}] 已是動作起點。");
            return;
        }
        if (sources.Count == 1)
        {
            NavigateToFrameIndex(sources[0].FrameIndex, pushHistory: false);
            return;
        }

        PanelIncomingSources.Children.Clear();
        PanelIncomingSources.Children.Add(new TextBlock
        {
            Text = $"共有 {sources.Count} 處跳入 f{cur.Id}：",
            Foreground = PopupHeaderBrush,
            FontSize = 11,
            Margin = new Thickness(4, 2, 4, 4)
        });
        foreach (var src in sources)
        {
            var captured = src;
            var btn = new Button
            {
                Content = $"f{captured.FrameId} [{captured.ActionName}] ({captured.TriggerKey})",
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(8, 4, 8, 4),
                Margin = new Thickness(0, 1, 0, 1)
            };
            btn.Click += (_, _) =>
            {
                PopupIncomingSources.IsOpen = false;
                NavigateToFrameIndex(captured.FrameIndex, pushHistory: false);
            };
            PanelIncomingSources.Children.Add(btn);
        }
        PopupIncomingSources.IsOpen = true;
    }

    private void BtnFollowNext_Click(object sender, RoutedEventArgs e)
    {
        int curIdx = ListFrames.SelectedIndex;
        Lf2Frame? cur = _session.GetFrame(curIdx);
        if (cur == null || _session.Document == null) return;
        StopPlayback();

        if (cur.Next is 999 or 1000)
        {
            StatusBannerHelper.SetWarning(StatusBanner, TxtStatus, $"f{cur.Id} next={cur.Next}，已是結尾影格。");
            return;
        }
        if (cur.Next > 0)
        {
            int nextIdx = _session.FindIndexById(cur.Next);
            if (nextIdx >= 0) { NavigateToFrameIndex(nextIdx, pushHistory: true); return; }
        }
        if (curIdx + 1 < _session.Document.Frames.Count &&
            string.Equals(_session.Document.Frames[curIdx + 1].DisplayName, cur.DisplayName, StringComparison.Ordinal))
        {
            NavigateToFrameIndex(curIdx + 1, pushHistory: true);
        }
    }

    private void BtnJump_Click(object sender, RoutedEventArgs e) => JumpToInputId();
    private void TxtJumpId_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) JumpToInputId(); }

    private void JumpToInputId()
    {
        if (_session.Document == null) return;
        if (!int.TryParse(TxtJumpId.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
        {
            StatusBannerHelper.SetError(StatusBanner, TxtStatus, "影格編號必須為整數。");
            return;
        }
        int idx = _session.FindIndexById(id);
        if (idx < 0)
        {
            StatusBannerHelper.SetError(StatusBanner, TxtStatus, $"找不到 frame {id}。");
            return;
        }
        NavigateToFrameIndex(idx, pushHistory: true);
    }

    // === 播放與氣功模擬位移 ===

    private void BtnPlay_Click(object sender, RoutedEventArgs e) => TogglePlayback();

    private void PlaySimulateOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitialized && ChkPlaySimulateMove.IsChecked != true && (_playTimer == null || !_playTimer.IsEnabled))
        {
            _simOffsetX = 0;
            _simOffsetY = 0;
        }
    }

    private void TogglePlayback()
    {
        if (_session.Document == null || _session.Document.Frames.Count == 0) return;
        if (_playTimer != null && _playTimer.IsEnabled) { StopPlayback(); return; }

        PopupDisplayOptions.IsOpen = false;
        PopupIncomingSources.IsOpen = false;

        int curIdx = Math.Max(0, ListFrames.SelectedIndex);
        Lf2Frame? cur = _session.GetFrame(curIdx);
        if (cur == null) return;

        int startIdx = curIdx;
        if (ChkPlaySequential.IsChecked != true)
        {
            if (cur.Next is 999 or 1000 && !(cur.State is 1 or 2))
            {
                StatusBannerHelper.SetWarning(StatusBanner, TxtStatus, $"f{cur.Id} next={cur.Next}，已是結尾影格。");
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
        _simOffsetX = 0;
        _simOffsetY = 0;
        _simVelX = 0;
        _simVelY = 0;
        if (_docKind == DocEditorKind.Ball) UpdateSimVelocityForFrame(anchor);

        _playTickCountdown = GetCurrentWaitTicks(anchor);
        BtnPlay.Content = "■ 停止";
        _playTimer.Start();
    }

    private int ResolveActionStartIndex(int curIdx)
    {
        if (_session.Document == null) return curIdx;
        int idx = curIdx;
        var visited = new HashSet<int> { idx };
        for (int step = 0; step < 64; step++)
        {
            var sources = _session.FindIncomingSourcesInDocument(idx);
            var best = sources.FirstOrDefault(s =>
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

        bool hadSim = _simOffsetX != 0 || _simOffsetY != 0;
        _simOffsetX = 0;
        _simOffsetY = 0;
        _simVelX = 0;
        _simVelY = 0;

        if (wasRunning && hadSim) RenderCurrentFrame();
    }

    private int GetCurrentWaitTicks(Lf2Frame? f)
    {
        if (f == null) return 1;
        if (_docKind == DocEditorKind.Weapon && f.State == 1001 && f.Wait == 0) return 4;
        return Math.Max(1, f.Wait + 1);
    }

    private void OnPlayTick()
    {
        int curIdx = ListFrames.SelectedIndex;
        if (_session.Document == null || curIdx < 0) { StopPlayback(); return; }

        Lf2Frame cur = _session.Document.Frames[curIdx];
        bool simMove = _docKind == DocEditorKind.Ball && ChkPlaySimulateMove.IsChecked == true;

        if (simMove)
        {
            if (cur.Dvy is >= 501 and <= 599) _simVelY = cur.Dvy - 550;
            else if (cur.Dvy != 0) _simVelY += cur.Dvy;
            if (_simVelX != 0 || _simVelY != 0)
            {
                _simOffsetX += _simVelX;
                _simOffsetY += _simVelY;
            }
        }

        _playTickCountdown--;
        if (_playTickCountdown > 0)
        {
            if (simMove && (_simVelX != 0 || _simVelY != 0)) RenderCurrentFrame();
            return;
        }

        int total = _session.Document.Frames.Count;
        int nextIdx;
        bool resetLoop = false;

        if (ChkPlaySequential.IsChecked == true)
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
                if (chainIdx == _playAnchorIndex) { _playUsedNextChain = false; nextIdx = _playAnchorIndex; resetLoop = true; }
                else { _playUsedNextChain = true; nextIdx = chainIdx; }
            }
            else if ((targetId is 999 or 1000) && (_playUsedNextChain || !_playAnchorStartedWithTerminal))
            {
                _playUsedNextChain = false;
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
        if (_docKind == DocEditorKind.Ball) UpdateSimVelocityForFrame(_session.Document.Frames[nextIdx]);
        RenderCurrentFrame();
        _playTickCountdown = GetCurrentWaitTicks(_session.Document.Frames[nextIdx]);
    }

    // === 畫布工具列、拖曳與同步回寫底部原文 ===

    private void BtnDisplayOptions_Click(object sender, RoutedEventArgs e) =>
        PopupDisplayOptions.IsOpen = !PopupDisplayOptions.IsOpen;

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
        var (onionBmp, onionFrame, onionScale, onionW, onionH) = ResolveOnionData(ListFrames.SelectedIndex);
        _stage.UpdateOnionSkin(onionBmp, onionFrame, onionScale, onionW, onionH);
    }

    private void AnchorOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        SyncStageLayerFlags();
        _stage.RefreshAnchorMode();
        _stage.FitView(includeOverlayBounds: true);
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

    private void OnStageTargetSelected(EditTargetRef target)
    {
        StopPlayback();
        _selectedTarget = target;
        UpdateTargetButtonsState();
    }

    private void OnStageUndoSnapshotRequested()
    {
        StopPlayback();
        _rawEditDebounce.Flush();
        _session.PushUndoSnapshot();
        UpdateSessionUiState();
    }

    private void OnStageDragPreviewChanged(Lf2Frame updatedFrame, EditTargetRef target, bool isWpoint)
    {
        int curIdx = ListFrames.SelectedIndex;
        _session.SetPreviewFrame(curIdx, updatedFrame);
        if (target.Kind == EditTargetKind.Point || isWpoint)
            RefreshExternalOverlayOnly(updatedFrame);
    }

    private void OnStageDragCommitted(Lf2Frame finalFrame, EditTargetRef target)
    {
        CommitFrameAndSyncAll(finalFrame, target, pushUndo: false, refreshCanvas: target.Kind == EditTargetKind.Center);
    }

    private void BtnAddBdy_Click(object sender, RoutedEventArgs e) => ApplyFrameCreator(FrameEditSession.CreateAddBody);
    private void BtnAddItr_Click(object sender, RoutedEventArgs e) => ApplyFrameCreator(FrameEditSession.CreateAddItr);
    private void BtnAddWpoint_Click(object sender, RoutedEventArgs e) => ApplyFrameCreator(f => FrameEditSession.CreateAddPoint(f, "w"));
    private void BtnAddBpoint_Click(object sender, RoutedEventArgs e) => ApplyFrameCreator(f => FrameEditSession.CreateAddPoint(f, "bp"));
    private void BtnAddOpoint_Click(object sender, RoutedEventArgs e) => ApplyFrameCreator(f => FrameEditSession.CreateAddPoint(f, "o"));

    private void ApplyFrameCreator(Func<Lf2Frame, (Lf2Frame Frame, EditTargetRef Target)> mutator)
    {
        Lf2Frame? f = _session.GetFrame(ListFrames.SelectedIndex);
        if (f == null) return;
        StopPlayback();
        var res = mutator(f);
        CommitFrameAndSyncAll(res.Frame, res.Target, pushUndo: true, refreshCanvas: false);
    }

    private void BtnDuplicateTarget_Click(object sender, RoutedEventArgs e) => DuplicateSelectedTarget(mirror: false);
    private void BtnMirrorTarget_Click(object sender, RoutedEventArgs e) => DuplicateSelectedTarget(mirror: true);

    private void DuplicateSelectedTarget(bool mirror)
    {
        Lf2Frame? f = _session.GetFrame(ListFrames.SelectedIndex);
        if (f == null || _selectedTarget == null) return;
        StopPlayback();
        var res = FrameEditSession.CreateDuplicateBox(f, _selectedTarget, mirror);
        if (res != null)
            CommitFrameAndSyncAll(res.Value.Frame, res.Value.Target, pushUndo: true, refreshCanvas: false);
    }

    private void BtnDeleteTarget_Click(object sender, RoutedEventArgs e) => DeleteSelectedTarget();

    private void DeleteSelectedTarget()
    {
        Lf2Frame? f = _session.GetFrame(ListFrames.SelectedIndex);
        if (f == null || _selectedTarget == null) return;
        StopPlayback();
        var res = FrameEditSession.CreateDeleteTarget(f, _selectedTarget);
        if (res != null)
            CommitFrameAndSyncAll(res.Value.Frame, res.Value.NextSelection, pushUndo: true, refreshCanvas: false);
    }

    private void NudgeSelectedTarget(int dx, int dy)
    {
        Lf2Frame? f = _session.GetFrame(ListFrames.SelectedIndex);
        if (f == null || _selectedTarget == null) return;
        StopPlayback();
        Lf2Frame? nudged = FrameEditSession.CreateNudgeTarget(f, _selectedTarget, dx, dy);
        if (nudged != null)
            CommitFrameAndSyncAll(nudged, _selectedTarget, pushUndo: true, refreshCanvas: _selectedTarget.Kind == EditTargetKind.Center);
    }

    private void BtnPickPic_Click(object sender, RoutedEventArgs e)
    {
        if (_session.Document == null || _session.Document.Header.Sheets.Count == 0)
        {
            StatusBannerHelper.SetWarning(StatusBanner, TxtStatus, "請先載入含圖集定義的 .txt 檔案。");
            return;
        }

        Lf2Frame? f = _session.GetFrame(ListFrames.SelectedIndex);
        if (f == null) return;

        var picker = new SpritePickerWindow(_session.Document.Header, _session.SpriteRootDir, _spriteService, f.Pic, _sheetPickerCache)
        {
            Owner = Window.GetWindow(this)
        };
        if (picker.ShowDialog() == true && picker.SelectedPicId.HasValue)
        {
            CommitFrameAndSyncAll(f with { Pic = picker.SelectedPicId.Value }, new EditTargetRef(EditTargetKind.Frame, 0), pushUndo: true, refreshCanvas: true);
        }
    }

    private void CommitFrameAndSyncAll(Lf2Frame updatedFrame, EditTargetRef newTarget, bool pushUndo, bool refreshCanvas)
    {
        _rawEditDebounce.Flush();
        if (!_session.CommitFrameMutation(updatedFrame, pushUndo, out string? error))
        {
            StatusBannerHelper.SetError(StatusBanner, TxtStatus, error ?? "更新失敗。");
            return;
        }

        int curIdx = ListFrames.SelectedIndex;
        _selectedTarget = newTarget;
        UpdateTargetButtonsState();

        if (_session.Document != null && curIdx >= 0 && curIdx < _session.Document.Frames.Count &&
            ListFrames.ItemsSource is List<FrameListEntry> entries)
        {
            _suppressListSelection = true;
            entries[curIdx] = new FrameListEntry(updatedFrame.Id, FormatFrameListText(_session.Document.Frames[curIdx]));
            ListFrames.Items.Refresh();
            ListFrames.SelectedIndex = curIdx;
            _suppressListSelection = false;
        }

        SyncRawSourceFromSession(scrollToFrame: null, preserveScroll: true);
        UpdateSessionUiState();

        if (refreshCanvas)
        {
            RenderCurrentFrame();
        }
        else
        {
            Lf2Frame? parsed = _session.GetFrame(curIdx);
            if (parsed != null)
            {
                _stage.UpdateFrameAndSelection(parsed, newTarget);
                RefreshExternalOverlayOnly(parsed);
            }
        }
    }

    private void UpdateTargetButtonsState()
    {
        bool isBox = _selectedTarget?.Kind is EditTargetKind.Body or EditTargetKind.Itr;
        bool canDel = isBox || _selectedTarget?.Kind == EditTargetKind.Point;
        BtnDuplicateTarget.IsEnabled = isBox;
        BtnMirrorTarget.IsEnabled = isBox;
        BtnDeleteTarget.IsEnabled = canDel;
    }

    // === 復原、重做與存檔 ===

    private void BtnUndo_Click(object sender, RoutedEventArgs e) => PerformUndo();
    private void BtnRedo_Click(object sender, RoutedEventArgs e) => PerformRedo();

    private void PerformUndo()
    {
        if (!_session.CanUndo) return;
        StopPlayback();
        int curId = _session.GetFrame(ListFrames.SelectedIndex)?.Id ?? 0;
        if (!_session.Undo(out string? err))
        {
            StatusBannerHelper.SetError(StatusBanner, TxtStatus, err ?? "復原失敗。");
            return;
        }
        int nextIdx = Math.Max(0, _session.FindIndexById(curId));
        PopulateFrameList(nextIdx);
        SyncRawSourceFromSession(scrollToFrame: null, preserveScroll: true);
        UpdateSessionUiState();
        RenderCurrentFrame();
    }

    private void PerformRedo()
    {
        if (!_session.CanRedo) return;
        StopPlayback();
        int curId = _session.GetFrame(ListFrames.SelectedIndex)?.Id ?? 0;
        if (!_session.Redo(out string? err))
        {
            StatusBannerHelper.SetError(StatusBanner, TxtStatus, err ?? "重做失敗。");
            return;
        }
        int nextIdx = Math.Max(0, _session.FindIndexById(curId));
        PopulateFrameList(nextIdx);
        SyncRawSourceFromSession(scrollToFrame: null, preserveScroll: true);
        UpdateSessionUiState();
        RenderCurrentFrame();
    }

    private void BtnSaveTxt_Click(object sender, RoutedEventArgs e) => SaveTxt();

    private void SaveTxt()
    {
        _rawEditDebounce.Flush();
        if (_session.CurrentRawText == null)
        {
            StatusBannerHelper.SetError(StatusBanner, TxtStatus, "尚未載入任何設定檔。");
            return;
        }
        if (_session.LoadedTxtPath == null) { SaveTxtAs(); return; }

        if (!_session.Save(out string? err))
        {
            StatusBannerHelper.SetError(StatusBanner, TxtStatus, err ?? "儲存失敗。");
            return;
        }

        _lastKnownDiskWriteUtc = File.GetLastWriteTimeUtc(_session.LoadedTxtPath);
        _lastSavedTxtPath = _session.LoadedTxtPath;
        BtnOpenOutputFolder.IsEnabled = true;
        UpdateSessionUiState();
        SaveFeedbackHelper.ShowSavedFeedback(BtnSaveTxt, feedbackText: "\uE73E");
        StatusBannerHelper.SetSuccess(StatusBanner, TxtStatus, $"已儲存至：{_session.LoadedTxtPath}");
    }

    private void BtnSaveAsTxt_Click(object sender, RoutedEventArgs e) => SaveTxtAs();

    private void SaveTxtAs()
    {
        _rawEditDebounce.Flush();
        if (_session.CurrentRawText == null) return;

        var dlg = new SaveFileDialog
        {
            Title = "另存設定檔 (.txt)",
            Filter = "LF2 文字設定檔 (*.txt)|*.txt|所有檔案 (*.*)|*.*",
            FileName = _session.LoadedTxtPath != null ? Path.GetFileName(_session.LoadedTxtPath) : "edited.txt",
            InitialDirectory = _session.LoadedTxtPath != null ? Path.GetDirectoryName(_session.LoadedTxtPath) : null
        };
        if (dlg.ShowDialog() == true)
        {
            if (!_session.SaveAs(dlg.FileName, out string? err))
            {
                StatusBannerHelper.SetError(StatusBanner, TxtStatus, err ?? "另存失敗。");
                return;
            }
            _lastKnownDiskWriteUtc = File.GetLastWriteTimeUtc(dlg.FileName);
            SetupFileWatcher(dlg.FileName);
            _lastSavedTxtPath = dlg.FileName;
            BtnOpenOutputFolder.IsEnabled = true;
            if (_session.Document != null) DetectDocKindAndCatalog(dlg.FileName, _session.Document);
            UpdateSessionUiState();
            SaveFeedbackHelper.ShowSavedFeedback(BtnSaveAsTxt, feedbackText: "\uE73E");
            StatusBannerHelper.SetSuccess(StatusBanner, TxtStatus, $"已另存至：{dlg.FileName}");
        }
    }

    private void BtnOpenOutputFolder_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_lastSavedTxtPath))
            SaveFeedbackHelper.OpenOutputLocation(_lastSavedTxtPath, selectFile: true);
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

        BtnUndo.IsEnabled = _session.CanUndo;
        BtnRedo.IsEnabled = _session.CanRedo;
        BtnNavBack.IsEnabled = _session.Document != null && ListFrames.SelectedIndex >= 0;
    }

    // === 舞台渲染、手持道具與 opoint (oid + action) 即時生成預覽 ===

    private string? RenderCurrentFrame()
    {
        Lf2ParsedDocument? doc = _session.Document;
        int curIdx = ListFrames.SelectedIndex;
        Lf2Frame? frame = _session.GetFrame(curIdx);
        if (doc == null || frame == null)
        {
            _stage.Clear();
            UpdateCanvasZoomBadge(1.0);
            return null;
        }

        TxtJumpId.Text = frame.Id.ToString(CultureInfo.InvariantCulture);

        string txtKey = _session.LoadedTxtPath ?? string.Empty;
        var cacheKey = (txtKey, _session.SpriteRootDir, frame.Pic);
        string? imgWarning = null;

        if (!_mainSpriteCache.TryGetValue(cacheKey, out CachedSprite? cached))
        {
            CroppedSpriteResult? crop = _spriteService.CropFrame(doc.Header, frame.Pic, _session.SpriteRootDir, out imgWarning);
            if (crop != null)
            {
                cached = new CachedSprite(ImageLoadHelper.LoadFromBytes(crop.PngBytes), crop.PixelWidth, crop.PixelHeight, crop.Scale);
                _mainSpriteCache[cacheKey] = cached;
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

        bool simMove = _docKind == DocEditorKind.Ball && _playTimer != null && _playTimer.IsEnabled && ChkPlaySimulateMove.IsChecked == true;
        Lf2Frame stageFrame = simMove && (_simOffsetX != 0 || _simOffsetY != 0)
            ? frame with
            {
                CenterX = frame.CenterX - (int)Math.Round(_simOffsetX, MidpointRounding.AwayFromZero),
                CenterY = frame.CenterY - (int)Math.Round(_simOffsetY, MidpointRounding.AwayFromZero)
            }
            : frame;

        var (onionBmp, onionFrame, onionScale, onionW, onionH) = ResolveOnionData(curIdx);
        var overlays = BuildExternalOverlays(stageFrame, drawScale);

        _stage.SetStage(
            frame: stageFrame,
            hostW: hostW,
            hostH: hostH,
            drawScale: drawScale,
            mainBitmap: mainBitmap,
            selectedTarget: _selectedTarget,
            onionBitmap: onionBmp,
            onionFrame: onionFrame,
            onionScale: onionScale,
            onionPixelW: onionW,
            onionPixelH: onionH,
            externalSprites: overlays);

        UpdateCanvasZoomBadge(Viewport.Zoom);
        return imgWarning;
    }

    private (BitmapImage? Bitmap, Lf2Frame? Frame, double Scale, int PixelW, int PixelH) ResolveOnionData(int curIdx)
    {
        if (ChkOnionSkin.IsChecked != true || _session.Document == null || curIdx <= 0)
            return (null, null, 1.0, 0, 0);

        Lf2Frame? prev = _session.GetFrame(curIdx - 1);
        if (prev == null) return (null, null, 1.0, 0, 0);

        CroppedSpriteResult? crop = _spriteService.CropFrame(_session.Document.Header, prev.Pic, _session.SpriteRootDir, out _);
        return crop == null ? (null, null, 1.0, 0, 0) : (ImageLoadHelper.LoadFromBytes(crop.PngBytes), prev, crop.Scale, crop.PixelWidth, crop.PixelHeight);
    }

    private void RefreshExternalOverlayOnly(Lf2Frame? overrideFrame = null)
    {
        Lf2Frame? frame = overrideFrame ?? _session.GetFrame(ListFrames.SelectedIndex);
        if (frame == null) { _stage.ClearExternalOverlays(); return; }
        _stage.SetExternalOverlays(BuildExternalOverlays(frame, _currentDrawScale));
    }

    private IReadOnlyList<StageExternalSprite> BuildExternalOverlays(Lf2Frame frame, double drawScale)
    {
        var sprites = new List<StageExternalSprite>();

        // 1. 角色手持道具疊加
        if (_docKind == DocEditorKind.Character && _sampleWeaponAsset != null && ChkShowSampleWeapon.IsChecked == true)
        {
            bool compatible = ChkFilterWeaponByAction.IsChecked != true ||
                              ExternalOverlayAssetService.IsWeaponCompatibleWithFrame(_sampleWeaponAsset.DetectedCategory, frame, out _);

            if (compatible)
            {
                foreach (Lf2Point wp in frame.Points.Where(p => string.Equals(p.Tag, "w", StringComparison.OrdinalIgnoreCase)))
                {
                    OverlaySpritePlacement? p = _overlayAssetService.ResolveWeaponPlacement(_sampleWeaponAsset, wp, drawScale, out _);
                    if (p == null) continue;
                    BitmapImage? bmp = GetCachedOverlayBitmap(_sampleWeaponAsset, p);
                    if (bmp != null) sprites.Add(new StageExternalSprite(p, bmp));
                }
            }
        }

        // 2. opoint (oid + action) 生成物件即時預覽
        if (ChkShowOpointPreview.IsChecked == true)
        {
            foreach (Lf2Point op in frame.Points.Where(p => string.Equals(p.Tag, "o", StringComparison.OrdinalIgnoreCase) && p.SubValue.HasValue))
            {
                int oid = op.SubValue!.Value;
                if (oid <= 0) continue;

                ExternalOverlayAsset? spawnedAsset = ResolveAssetByOid(oid);
                if (spawnedAsset == null) continue;

                int targetAction = op.Action ?? 0;
                bool flipH = (op.Facing ?? 0) >= 10;

                OverlaySpritePlacement? p = _overlayAssetService.ResolveFramePlacement(
                    asset: spawnedAsset,
                    targetFrameId: targetAction,
                    anchorX: op.X,
                    anchorY: op.Y,
                    zOrder: 1,
                    flipHorizontal: flipH,
                    hostDrawScale: drawScale,
                    warningMessage: out _);

                if (p == null) continue;
                BitmapImage? bmp = GetCachedOverlayBitmap(spawnedAsset, p);
                if (bmp != null) sprites.Add(new StageExternalSprite(p, bmp));
            }
        }

        return sprites;
    }

    private ExternalOverlayAsset? ResolveAssetByOid(int oid)
    {
        if (_oidAssetCache.TryGetValue(oid, out ExternalOverlayAsset? cached))
            return cached;

        Lf2ObjectCatalogEntry? entry = _objectCatalog.FirstOrDefault(e => e.Id == oid);
        if (entry == null || string.IsNullOrEmpty(entry.ResolvedTxtPath) || !File.Exists(entry.ResolvedTxtPath))
        {
            _oidAssetCache[oid] = null;
            return null;
        }

        ExternalOverlayAsset? loaded = _overlayAssetService.LoadAsset(entry.ResolvedTxtPath, _session.SpriteRootDir, out _, entry.Type);
        _oidAssetCache[oid] = loaded;
        return loaded;
    }

    private BitmapImage? GetCachedOverlayBitmap(ExternalOverlayAsset asset, OverlaySpritePlacement p)
    {
        var key = (asset.TxtPath, asset.SpriteRootDir, p.TargetFrameId);
        if (!_overlayBitmapCache.TryGetValue(key, out BitmapImage? bmp))
        {
            bmp = ImageLoadHelper.LoadFromBytes(p.PngBytes);
            _overlayBitmapCache[key] = bmp;
        }
        return bmp;
    }

    // === 角色手持武器選單 ===

    private void Weapon_PreviewDrop(object sender, DragEventArgs e)
    {
        if (!FileDropHelper.TryGetDroppedPath(e, out string path, out bool isDir, allowFiles: true, allowDirectories: true))
            return;
        e.Handled = true;
        if (isDir) ScanWeaponCatalogFromPath(path, showStatus: true);
        else LoadSampleWeaponTxt(path);
    }

    private void BtnScanWeaponFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "選擇道具 .txt 或 _data.txt 資料夾",
            InitialDirectory = _lastScannedWeaponDir ?? (_session.LoadedTxtPath != null ? Path.GetDirectoryName(_session.LoadedTxtPath) : null)
        };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            ScanWeaponCatalogFromPath(dlg.FolderName, showStatus: true);
    }

    private void BtnOpenWeaponTxt_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "選擇單一道具設定檔 (.txt)",
            Filter = "LF2 文字設定檔 (*.txt)|*.txt|所有檔案 (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true) LoadSampleWeaponTxt(dlg.FileName);
    }

    private void CmbWeaponCatalog_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || _suppressWeaponCombo) return;
        if (CmbWeaponCatalog.SelectedItem is not WeaponComboEntry entry) return;
        if (entry.Item == null)
        {
            _sampleWeaponAsset = null;
            RefreshExternalOverlayOnly();
            return;
        }
        LoadSampleWeaponTxt(entry.Item.TxtPath, entry.Item.DataType, entry.Item.SpriteRootDir);
    }

    private void WeaponOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitialized) RefreshExternalOverlayOnly();
    }

    private void ScanWeaponCatalogFromPath(string folderOrDataTxtPath, bool showStatus)
    {
        string? preferredRoot = _sampleWeaponAsset?.SpriteRootDir ?? _session.SpriteRootDir;
        var scanned = _overlayAssetService.ScanWeaponCatalog(folderOrDataTxtPath, preferredRoot);
        _weaponCatalog.Clear();
        _weaponCatalog.AddRange(scanned);
        _lastScannedWeaponDir = File.Exists(folderOrDataTxtPath) ? Path.GetDirectoryName(folderOrDataTxtPath) : folderOrDataTxtPath;
        RebuildWeaponCatalogCombo();
        if (showStatus) StatusBannerHelper.SetSuccess(StatusBanner, TxtStatus, $"已掃描 {scanned.Count} 項道具。");
    }

    private void RebuildWeaponCatalogCombo()
    {
        var entries = new List<WeaponComboEntry>(_weaponCatalog.Count + 1)
        {
            new(null, null, _weaponCatalog.Count == 0 ? "（未載入道具）" : "（無）")
        };
        int activeIdx = 0;
        for (int i = 0; i < _weaponCatalog.Count; i++)
        {
            var item = _weaponCatalog[i];
            BitmapImage? thumb = item.ThumbnailPngBytes != null ? ImageLoadHelper.LoadFromBytes(item.ThumbnailPngBytes) : null;
            entries.Add(new WeaponComboEntry(item, thumb, item.Name));
            if (_sampleWeaponAsset != null && string.Equals(_sampleWeaponAsset.TxtPath, item.TxtPath, StringComparison.OrdinalIgnoreCase))
                activeIdx = i + 1;
        }
        _suppressWeaponCombo = true;
        CmbWeaponCatalog.ItemsSource = entries;
        CmbWeaponCatalog.SelectedIndex = activeIdx;
        _suppressWeaponCombo = false;
    }

    private void LoadSampleWeaponTxt(string filePath, int? dataTypeHint = null, string? knownSpriteRoot = null)
    {
        string? preferredRoot = knownSpriteRoot ?? _sampleWeaponAsset?.SpriteRootDir ?? _session.SpriteRootDir;
        ExternalOverlayAsset? asset = _overlayAssetService.LoadAsset(filePath, preferredRoot, out string? error, dataTypeHint);
        if (asset == null) { StatusBannerHelper.SetError(StatusBanner, TxtStatus, error ?? "載入道具失敗。"); return; }

        _sampleWeaponAsset = asset;
        if (!_weaponCatalog.Any(x => string.Equals(x.TxtPath, asset.TxtPath, StringComparison.OrdinalIgnoreCase)))
        {
            _weaponCatalog.Insert(0, new WeaponCatalogItem(
                Path.GetFileNameWithoutExtension(asset.TxtPath), asset.DisplayName, asset.TxtPath,
                asset.SpriteRootDir, asset.DetectedCategory, dataTypeHint, _overlayAssetService.ExtractThumbnailBytes(asset)));
        }
        RebuildWeaponCatalogCombo();
        if (ChkShowSampleWeapon.IsChecked != true) ChkShowSampleWeapon.IsChecked = true;
        else RefreshExternalOverlayOnly();
    }
}