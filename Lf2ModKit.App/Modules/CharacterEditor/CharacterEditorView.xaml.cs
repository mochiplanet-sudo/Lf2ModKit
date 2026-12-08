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
using Lf2ModKit.Core.CharacterEditor;
using Lf2ModKit.Core.FrameEditing;
using Lf2ModKit.Core.FrameInspector;
using Microsoft.Win32;
using Path = System.IO.Path;

namespace Lf2ModKit.App.Modules.CharacterEditor;

public partial class CharacterEditorView : UserControl
{
    private static readonly Brush ActiveBtnBg = CreateFrozenBrush(0x3A, 0x3A, 0x46);
    private static readonly Brush ActiveBtnBorder = CreateFrozenBrush(0x56, 0x9C, 0xD6);
    private static readonly Brush BodyTitleBrush = CreateFrozenBrush(0x4F, 0xC3, 0xF7);
    private static readonly Brush ItrTitleBrush = CreateFrozenBrush(0xFF, 0x52, 0x52);
    private static readonly Brush PopupHeaderBrush = CreateFrozenBrush(0xA8, 0xA8, 0xB4);

    private sealed record EditTargetItem(
        EditTargetRef Target,
        string Label
    )
    {
        public override string ToString() => Label;
    }

    private sealed record FrameListEntry(int Id, string Text)
    {
        public override string ToString() => Text;
    }

    private sealed record WeaponComboEntry(
        WeaponCatalogItem? Item,
        BitmapImage? Thumbnail,
        string DisplayLabel
    )
    {
        public Visibility ImageVisibility => Thumbnail != null ? Visibility.Visible : Visibility.Collapsed;
    }

    private sealed class BatchTargetCheckEntry
    {
        public int FrameIndex { get; init; }
        public string Label { get; init; } = string.Empty;
        public bool IsSelected { get; set; }
    }

    private readonly Lf2SpriteSheetService _spriteService = new();
    private readonly ExternalOverlayAssetService _overlayAssetService = new();
    private readonly FrameEditSession _session = new();
    private readonly FrameStageController _stage;

    private readonly Dictionary<(string TxtPath, string? RootDir, int FrameId), BitmapImage?> _weaponBitmapCache = new();
    private readonly Dictionary<int, SheetPreviewGroup> _sheetPickerCache = new();
    private readonly List<WeaponCatalogItem> _weaponCatalog = new();
    private readonly List<FrameClipboardItem> _frameClipboard = new();
    private readonly Stack<int> _navHistory = new();

    private ExternalOverlayAsset? _sampleWeaponAsset;
    private string? _lastScannedWeaponDir;
    private string? _lastSavedTxtPath;
    private double _currentDrawScale = 1.0;

    private DispatcherTimer? _playTimer;
    private int _playTickCountdown;
    private int _playAnchorIndex;
    private string _playAnchorActionName = "-";
    private bool _playUsedNextChain;
    private bool _playAnchorStartedWith999;

    private bool _isInitialized;
    private bool _suppressListSelection;
    private bool _suppressEditorList;
    private bool _suppressEditorFields;
    private bool _suppressWeaponCombo;
    private bool _isProgrammaticNav;

    public CharacterEditorView()
    {
        InitializeComponent();

        _stage = new FrameStageController(Viewport);
        _stage.StageCursorMoved += OnStageCursorMoved;
        _stage.TargetSelected += OnStageTargetSelected;
        _stage.UndoSnapshotRequested += OnStageUndoSnapshotRequested;
        _stage.DragPreviewChanged += OnStageDragPreviewChanged;
        _stage.DragCommitted += OnStageDragCommitted;
        _stage.NewBoxDrawn += OnStageNewBoxDrawn;

        Viewport.PreviewMouseLeftButtonDown += (_, _) =>
        {
            if (!IsKeyboardFocusWithin || Keyboard.FocusedElement is TextBoxBase)
            {
                Focus();
            }
        };

        RebuildWeaponCatalogCombo();
        _isInitialized = true;
        UpdateToolModeVisuals();
        LoadSelectedTargetIntoInspector();
    }

    private void UserControl_Unloaded(object sender, RoutedEventArgs e)
    {
        CloseAllPopups();
        StopPlayback();
    }

    private void CloseAllPopups()
    {
        PopupIncomingSources.IsOpen = false;
        PopupBatchApply.IsOpen = false;
    }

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
            if (e.Key == Key.S)
            {
                Focus();
                SaveTxt();
                e.Handled = true;
                return;
            }

            if (!isEditableTextBox && e.Key == Key.Z)
            {
                PerformUndo();
                e.Handled = true;
                return;
            }

            if (!isEditableTextBox && e.Key == Key.Y)
            {
                PerformRedo();
                e.Handled = true;
                return;
            }

            if (!isEditableTextBox && ListFrames.IsKeyboardFocusWithin)
            {
                if (e.Key == Key.C)
                {
                    CopySelectedFrames();
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.X)
                {
                    CutSelectedFrames();
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.V)
                {
                    PasteFrames();
                    e.Handled = true;
                    return;
                }
            }

            if (!isEditableTextBox && e.Key == Key.D)
            {
                DuplicateSelectedTarget(mirror: false);
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.Escape)
        {
            CloseAllPopups();
            _stage.ToolMode = CanvasToolMode.SelectAndEdit;
            UpdateToolModeVisuals();
            Viewport.SetViewportCursor(null);
            Focus();
            e.Handled = true;
            return;
        }

        if (isEditableTextBox) return;

        if (e.Key == Key.PageUp)
        {
            StepFrame(-1);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.PageDown)
        {
            StepFrame(+1);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Space)
        {
            TogglePlayback();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Delete)
        {
            if (ListFrames.IsKeyboardFocusWithin)
                DeleteSelectedFrames();
            else
                DeleteSelectedTarget();
            e.Handled = true;
            return;
        }

        if (!ListFrames.IsKeyboardFocusWithin && !ListEditTargets.IsKeyboardFocusWithin)
        {
            int step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 5 : 1;
            int dx = e.Key switch
            {
                Key.Left => -step,
                Key.Right => step,
                _ => 0
            };
            int dy = e.Key switch
            {
                Key.Up => -step,
                Key.Down => step,
                _ => 0
            };

            if (dx != 0 || dy != 0)
            {
                NudgeSelectedTarget(dx, dy);
                e.Handled = true;
            }
        }
    }

    private void OnStageCursorMoved(int x, int y, bool inside)
    {
        TxtCursorCoord.Text = inside ? $"游標: ({x}, {y})" : "游標: —";
    }

    // === 工具列與模式切換 ===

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
        SetStatusSuccess("手拉受擊框模式：在預覽畫面上按住左鍵拖曳拉出矩形（按 Esc 取消）。");
    }

    private void BtnModeDrawItr_Click(object sender, RoutedEventArgs e)
    {
        StopPlayback();
        _stage.ToolMode = CanvasToolMode.DrawNewItr;
        UpdateToolModeVisuals();
        Viewport.SetViewportCursor(Cursors.Cross);
        SetStatusSuccess("手拉攻擊框模式：在預覽畫面上按住左鍵拖曳拉出矩形（按 Esc 取消）。");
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

    private void WeaponOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        RefreshExternalWeaponOverlay();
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
        _overlayAssetService.ClearCache();
        _weaponBitmapCache.Clear();
        _sheetPickerCache.Clear();

        if (!string.IsNullOrEmpty(_lastScannedWeaponDir))
        {
            ScanWeaponCatalogFromPath(_lastScannedWeaponDir, showStatus: false);
        }

        RenderCurrentFrame();
        SetStatusSuccess("已清空角色與道具圖檔快取並重新渲染目前影格。");
    }

    // === 檔案開啟、拖放與道具下拉選單 ===

    private void File_PreviewDragOver(object sender, DragEventArgs e) =>
        FileDropHelper.HandleDragOver(e, allowFiles: true, allowDirectories: true);

    private void Main_PreviewDrop(object sender, DragEventArgs e)
    {
        if (!FileDropHelper.TryGetDroppedPath(
                e,
                out string path,
                out bool isDirectory,
                allowFiles: true,
                allowDirectories: true))
        {
            return;
        }

        e.Handled = true;
        if (!isDirectory)
        {
            LoadCharacterTxt(path);
        }
        else
        {
            _session.SpriteRootDir = path;
            _spriteService.ClearCache();
            _sheetPickerCache.Clear();
            string? imgWarning = RenderCurrentFrame();
            if (imgWarning == null)
                SetStatusSuccess($"已設定角色圖檔目錄：{path}");
            else
                SetStatusError($"已設定角色圖檔目錄：{path}，但目前影格{imgWarning}，請確認資料夾層級。");
        }
    }

    private void Weapon_PreviewDrop(object sender, DragEventArgs e)
    {
        if (!FileDropHelper.TryGetDroppedPath(
                e,
                out string path,
                out bool isDirectory,
                allowFiles: true,
                allowDirectories: true))
        {
            return;
        }

        e.Handled = true;
        if (isDirectory)
        {
            bool looksLikeDataFolder =
                File.Exists(Path.Combine(path, "_data.txt")) ||
                File.Exists(Path.Combine(path, "data.txt")) ||
                Directory.EnumerateFiles(path, "*.txt", SearchOption.TopDirectoryOnly).Any();

            if (looksLikeDataFolder)
            {
                ScanWeaponCatalogFromPath(path, showStatus: true);
            }
            else if (_sampleWeaponAsset != null)
            {
                _sampleWeaponAsset = _sampleWeaponAsset with { SpriteRootDir = path };
                _overlayAssetService.ClearCache();
                _weaponBitmapCache.Clear();
                RefreshExternalWeaponOverlay();
                SetStatusSuccess($"已設定道具圖檔目錄：{path}");
            }
            else
            {
                SetStatusWarning("該資料夾內沒有找到道具 .txt，若要指定武器圖片資料夾請先選取一把武器。");
            }
            return;
        }

        string fileName = Path.GetFileName(path);
        if (fileName.Equals("_data.txt", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("data.txt", StringComparison.OrdinalIgnoreCase))
        {
            ScanWeaponCatalogFromPath(path, showStatus: true);
        }
        else
        {
            LoadSampleWeaponTxt(path);
        }
    }

    private void BtnOpenTxt_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "選擇要編輯的角色／物件設定檔 (.txt)",
            Filter = "LF2 文字設定檔 (*.txt)|*.txt|所有檔案 (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true)
        {
            LoadCharacterTxt(dlg.FileName);
        }
    }

    private void BtnReloadTxt_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_session.LoadedTxtPath) || !File.Exists(_session.LoadedTxtPath))
        {
            SetStatusError("尚未載入可重載的角色 .txt 檔案。");
            return;
        }

        if (_session.IsDirty)
        {
            MessageBoxResult confirm = MessageBox.Show(
                "目前有尚未儲存的編輯變更，重新載入將會捨棄未存檔修改，確定要從硬碟重讀嗎？",
                "確認重載 .txt",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (confirm != MessageBoxResult.Yes) return;
        }

        int? prevFrameId = ListFrames.SelectedItem is FrameListEntry curEntry ? curEntry.Id : null;
        LoadCharacterTxt(_session.LoadedTxtPath, preserveViewState: true, targetFrameId: prevFrameId);
    }

    private void BtnOpenRoot_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "選擇角色圖檔根目錄 (包含 sys/ 或 sprite/ 的資料夾)",
            InitialDirectory = _session.SpriteRootDir
                ?? (_session.LoadedTxtPath != null ? Path.GetDirectoryName(_session.LoadedTxtPath) : null)
        };

        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            _session.SpriteRootDir = dlg.FolderName;
            _spriteService.ClearCache();
            _sheetPickerCache.Clear();
            string? imgWarning = RenderCurrentFrame();
            if (imgWarning == null)
                SetStatusSuccess($"角色圖檔根目錄已設為：{dlg.FolderName}");
            else
                SetStatusError($"角色圖檔根目錄已設為：{dlg.FolderName}，但目前影格{imgWarning}，請依路徑確認資料夾層級。");
        }
    }

    private void BtnScanWeaponFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "選擇放置武器／道具 .txt 或 data.txt 的資料夾",
            InitialDirectory = _lastScannedWeaponDir
                ?? (_session.LoadedTxtPath != null ? Path.GetDirectoryName(_session.LoadedTxtPath) : null)
        };

        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            ScanWeaponCatalogFromPath(dlg.FolderName, showStatus: true);
        }
    }

    private void BtnOpenWeaponTxt_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "選擇單一範例道具設定檔 (.txt)",
            Filter = "LF2 文字設定檔 (*.txt)|*.txt|所有檔案 (*.*)|*.*",
            InitialDirectory = _sampleWeaponAsset != null
                ? Path.GetDirectoryName(_sampleWeaponAsset.TxtPath)
                : (_lastScannedWeaponDir ?? (_session.LoadedTxtPath != null ? Path.GetDirectoryName(_session.LoadedTxtPath) : null))
        };
        if (dlg.ShowDialog() == true)
        {
            LoadSampleWeaponTxt(dlg.FileName);
        }
    }

    private void CmbWeaponCatalog_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || _suppressWeaponCombo) return;
        if (CmbWeaponCatalog.SelectedItem is not WeaponComboEntry entry) return;

        if (entry.Item == null)
        {
            _sampleWeaponAsset = null;
            _weaponBitmapCache.Clear();
            RefreshExternalWeaponOverlay();
            SetStatusSuccess("已取消顯示範例道具。");
            return;
        }

        LoadSampleWeaponTxt(entry.Item.TxtPath, entry.Item.DataType, entry.Item.SpriteRootDir);
    }

    private void ScanWeaponCatalogFromPath(string folderOrDataTxtPath, bool showStatus)
    {
        string? preferredRoot = _sampleWeaponAsset?.SpriteRootDir ?? _session.SpriteRootDir;
        IReadOnlyList<WeaponCatalogItem> scanned = _overlayAssetService.ScanWeaponCatalog(folderOrDataTxtPath, preferredRoot);

        _weaponCatalog.Clear();
        _weaponCatalog.AddRange(scanned);
        _lastScannedWeaponDir = File.Exists(folderOrDataTxtPath)
            ? Path.GetDirectoryName(folderOrDataTxtPath)
            : folderOrDataTxtPath;

        RebuildWeaponCatalogCombo();

        if (showStatus)
        {
            if (scanned.Count == 0)
                SetStatusWarning($"資料夾內找不到可辨識的道具設定檔：{folderOrDataTxtPath}");
            else
                SetStatusSuccess($"已掃描 {scanned.Count} 項道具至下拉選單，展開即可依圖示選擇手中道具。");
        }
    }

    private void RebuildWeaponCatalogCombo()
    {
        var entries = new List<WeaponComboEntry>(_weaponCatalog.Count + 1)
        {
            new(null, null, _weaponCatalog.Count == 0
                ? "（尚未載入道具，可拖入道具夾或單檔）"
                : "（無）")
        };

        int activeIdx = 0;
        for (int i = 0; i < _weaponCatalog.Count; i++)
        {
            WeaponCatalogItem item = _weaponCatalog[i];
            BitmapImage? thumb = item.ThumbnailPngBytes != null
                ? ImageLoadHelper.LoadFromBytes(item.ThumbnailPngBytes)
                : null;
            string shortCat = item.Category switch
            {
                WeaponCategory.Heavy => "重",
                WeaponCategory.Drink => "飲",
                _ => "輕"
            };
            string label = $"{item.Name} [{shortCat}]";

            entries.Add(new WeaponComboEntry(item, thumb, label));

            if (_sampleWeaponAsset != null &&
                string.Equals(_sampleWeaponAsset.TxtPath, item.TxtPath, StringComparison.OrdinalIgnoreCase))
            {
                activeIdx = i + 1;
            }
        }

        _suppressWeaponCombo = true;
        CmbWeaponCatalog.ItemsSource = entries;
        CmbWeaponCatalog.SelectedIndex = activeIdx;
        _suppressWeaponCombo = false;
    }

    private void LoadCharacterTxt(
        string filePath,
        bool preserveViewState = false,
        int? targetFrameId = null)
    {
        CloseAllPopups();
        StopPlayback();

        if (!_session.LoadFromFile(filePath, _spriteService, out string? error) || _session.Document == null)
        {
            SetStatusError(error ?? "讀取設定檔失敗。");
            return;
        }

        _sheetPickerCache.Clear();
        _navHistory.Clear();

        int selectIdx = 0;
        if (targetFrameId.HasValue)
        {
            int foundIdx = _session.FindIndexById(targetFrameId.Value);
            if (foundIdx >= 0) selectIdx = foundIdx;
        }

        PopulateFrameList(selectIdx);
        if (ListFrames.SelectedItem != null)
        {
            ListFrames.ScrollIntoView(ListFrames.SelectedItem);
        }

        UpdateSessionUiState();
        RefreshEditTargetList(new EditTargetRef(EditTargetKind.Frame, 0));

        if (!preserveViewState)
        {
            Viewport.IsFitToView = true;
            if (_weaponCatalog.Count == 0)
            {
                string? nearbyWeaponDir = _overlayAssetService.TryFindNearbyWeaponFolder(filePath);
                if (nearbyWeaponDir != null)
                {
                    ScanWeaponCatalogFromPath(nearbyWeaponDir, showStatus: false);
                }
            }
        }

        string? imgWarning = RenderCurrentFrame();
        if (!preserveViewState)
        {
            _stage.FitView(includeOverlayBounds: true);
        }

        Lf2ParsedDocument doc = _session.Document;
        string fmtName = doc.Format == Lf2DataFormat.Remastered ? "LF2R 新版" : "經典舊版";
        string firstSheetPath = doc.Header.Sheets.Count > 0 ? doc.Header.Sheets[0].Path : "（無圖集定義）";

        if (preserveViewState)
        {
            int curId = doc.Frames[selectIdx].Id;
            if (imgWarning != null)
                SetStatusError($"已重載 [{fmtName}] {Path.GetFileName(filePath)}（停留在 f{curId}），但{imgWarning}。");
            else
                SetStatusSuccess($"已重新載入：{Path.GetFileName(filePath)}（停留在 f{curId}）。");
        }
        else if (imgWarning != null)
        {
            SetStatusError($"已載入 [{fmtName}] {doc.Header.Name}（共 {doc.Frames.Count} 格）。{imgWarning}，請點「圖目錄」依此路徑設定圖檔目錄。");
        }
        else
        {
            SetStatusError($"已載入 [{fmtName}] {doc.Header.Name}（共 {doc.Frames.Count} 格）。圖檔路徑：{firstSheetPath}，請確認是否需重設「圖目錄」（目前推測目錄：{_session.SpriteRootDir}）");
        }
    }

    private void LoadSampleWeaponTxt(string filePath, int? dataTypeHint = null, string? knownSpriteRoot = null)
    {
        string? preferredRoot = knownSpriteRoot ?? _sampleWeaponAsset?.SpriteRootDir ?? _session.SpriteRootDir;
        ExternalOverlayAsset? asset = _overlayAssetService.LoadAsset(filePath, preferredRoot, out string? error, dataTypeHint);
        if (asset == null)
        {
            SetStatusError(error ?? "載入範例道具失敗。");
            return;
        }

        _sampleWeaponAsset = asset;
        _weaponBitmapCache.Clear();

        if (!_weaponCatalog.Any(x => string.Equals(x.TxtPath, asset.TxtPath, StringComparison.OrdinalIgnoreCase)))
        {
            byte[]? thumb = _overlayAssetService.ExtractThumbnailBytes(asset);
            _weaponCatalog.Insert(0, new WeaponCatalogItem(
                Id: Path.GetFileNameWithoutExtension(asset.TxtPath),
                Name: asset.DisplayName,
                TxtPath: asset.TxtPath,
                SpriteRootDir: asset.SpriteRootDir,
                Category: asset.DetectedCategory,
                DataType: dataTypeHint,
                ThumbnailPngBytes: thumb));
        }

        RebuildWeaponCatalogCombo();

        if (ChkShowSampleWeapon.IsChecked != true)
        {
            ChkShowSampleWeapon.IsChecked = true;
        }
        else
        {
            RefreshExternalWeaponOverlay();
        }

        string catName = ExternalOverlayAssetService.GetCategoryDisplayName(asset.DetectedCategory);
        string? sheetPath = asset.FirstSheetPath ?? "（無圖集定義）";
        if (string.IsNullOrWhiteSpace(asset.SpriteRootDir))
        {
            SetStatusWarning($"已選用道具 [{catName}] {asset.DisplayName}，但未能自動推測圖檔目錄（路徑：{sheetPath}），可將圖片資料夾直接拖到道具列上。");
        }
        else
        {
            SetStatusSuccess($"已選用道具：[{catName}] {asset.DisplayName}（圖檔目錄：{asset.SpriteRootDir}）");
        }
    }

    private void PopulateFrameList(int selectIndex)
    {
        if (_session.Document == null) return;
        var entries = new List<FrameListEntry>(_session.Document.Frames.Count);
        foreach (Lf2Frame f in _session.Document.Frames)
        {
            entries.Add(new FrameListEntry(f.Id, $"{f.Id,3} {f.DisplayName} (p:{f.Pic})"));
        }

        _suppressListSelection = true;
        ListFrames.ItemsSource = entries;
        ListFrames.SelectedIndex = Math.Clamp(selectIndex, 0, entries.Count - 1);
        _suppressListSelection = false;
    }

    private void RefreshCurrentFrameListEntry()
    {
        int idx = ListFrames.SelectedIndex;
        Lf2Frame? f = _session.GetFrame(idx);
        if (f == null || ListFrames.ItemsSource is not List<FrameListEntry> entries || idx >= entries.Count)
            return;

        _suppressListSelection = true;
        entries[idx] = new FrameListEntry(f.Id, $"{f.Id,3} {f.DisplayName} (p:{f.Pic})");
        ListFrames.Items.Refresh();
        ListFrames.SelectedIndex = idx;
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

        int selCount = ListFrames.SelectedItems.Count;
        int effectiveCount = Math.Max(selCount, ListFrames.SelectedIndex >= 0 ? 1 : 0);
        bool hasDoc = _session.Document != null && effectiveCount > 0;
        int totalFrames = _session.Document?.Frames.Count ?? 0;

        BtnUndo.IsEnabled = _session.CanUndo;
        BtnRedo.IsEnabled = _session.CanRedo;
        BtnNavBack.IsEnabled = hasDoc;
        BtnBatchApply.IsEnabled = hasDoc && totalFrames > 1;

        BtnCopyFrames.IsEnabled = hasDoc;
        BtnCutFrames.IsEnabled = hasDoc && effectiveCount < totalFrames;
        BtnPasteFrames.IsEnabled = _session.Document != null && _frameClipboard.Count > 0;
        BtnDeleteFrames.IsEnabled = hasDoc && effectiveCount < totalFrames;
    }

    // === 影格清單 複製 / 剪下 / 貼上 / 刪除 ===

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

        if (indices.Count == 0 && ListFrames.SelectedIndex >= 0)
        {
            indices.Add(ListFrames.SelectedIndex);
        }

        indices.Sort();
        return indices;
    }

    private void BtnCopyFrames_Click(object sender, RoutedEventArgs e) => CopySelectedFrames();
    private void BtnCutFrames_Click(object sender, RoutedEventArgs e) => CutSelectedFrames();
    private void BtnPasteFrames_Click(object sender, RoutedEventArgs e) => PasteFrames();
    private void BtnDeleteFrames_Click(object sender, RoutedEventArgs e) => DeleteSelectedFrames();

    private void CopySelectedFrames()
    {
        if (_session.Document == null) return;
        List<int> indices = GetSelectedFrameIndices();
        if (indices.Count == 0) return;

        IReadOnlyList<FrameClipboardItem> items = _session.ExtractClipboardItems(indices);
        if (items.Count == 0) return;

        _frameClipboard.Clear();
        _frameClipboard.AddRange(items);
        UpdateSessionUiState();
        SetStatusSuccess($"已複製 {items.Count} 個影格（{FormatFrameIdList(items.Select(x => x.OriginalId))}），點選目標位置後按「貼上」或 Ctrl+V。");
    }

    private void CutSelectedFrames()
    {
        if (_session.Document == null) return;
        StopPlayback();
        CloseAllPopups();

        List<int> indices = GetSelectedFrameIndices();
        if (indices.Count == 0) return;

        if (indices.Count >= _session.Document.Frames.Count)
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
        if (ListFrames.SelectedItem != null)
        {
            ListFrames.ScrollIntoView(ListFrames.SelectedItem);
        }

        UpdateSessionUiState();
        RefreshEditTargetList(new EditTargetRef(EditTargetKind.Frame, 0));
        RenderCurrentFrame();
        SetStatusSuccess($"已剪下 {deletedCount} 個影格，點選目標影格後按「貼上」即可搬移至其後方。");
    }

    private void PasteFrames()
    {
        if (_session.Document == null) return;
        if (_frameClipboard.Count == 0)
        {
            SetStatusWarning("剪貼簿中沒有可貼上的影格。");
            return;
        }

        StopPlayback();
        CloseAllPopups();

        List<int> selected = GetSelectedFrameIndices();
        int anchorIdx = selected.Count > 0 ? selected[^1] : (_session.Document.Frames.Count - 1);

        if (!_session.PasteFramesAfter(anchorIdx, _frameClipboard, out IReadOnlyList<int> pastedIndices, out IReadOnlyList<int> pastedIds, out string? error))
        {
            SetStatusError(error ?? "貼上影格失敗。");
            return;
        }

        PopulateFrameList(pastedIndices[0]);

        if (pastedIndices.Count > 1 && ListFrames.ItemsSource is List<FrameListEntry> entries)
        {
            _suppressListSelection = true;
            ListFrames.SelectedItems.Clear();
            foreach (int pidx in pastedIndices)
            {
                if (pidx >= 0 && pidx < entries.Count)
                {
                    ListFrames.SelectedItems.Add(entries[pidx]);
                }
            }
            _suppressListSelection = false;
        }

        if (ListFrames.SelectedItem != null)
        {
            ListFrames.ScrollIntoView(ListFrames.SelectedItem);
        }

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
        if (indices.Count == 0) return;

        if (indices.Count >= _session.Document.Frames.Count)
        {
            SetStatusWarning("不能刪除全部影格，檔案中至少必須保留 1 個影格。");
            return;
        }

        string confirmText;
        if (indices.Count == 1)
        {
            int curIdx = indices[0];
            Lf2Frame cur = _session.Document.Frames[curIdx];
            var refs = _session.FindIncomingSourcesInDocument(curIdx)
                .Where(s => !s.IsSequentialFallback)
                .Take(4)
                .Select(s => $"f{s.FrameId} ({s.TriggerKey})")
                .ToList();

            string refHint = refs.Count > 0
                ? $"\n\n注意：目前仍有 {string.Join("、", refs)} 指向這格。"
                : string.Empty;

            confirmText = $"確定要刪除影格 f{cur.Id} [{cur.DisplayName}] 嗎？（可用 Ctrl+Z 復原）{refHint}";
        }
        else
        {
            var idList = indices.Select(i => _session.Document.Frames[i].Id);
            confirmText = $"確定要刪除選取的 {indices.Count} 個影格（{FormatFrameIdList(idList)}）嗎？（可用 Ctrl+Z 復原）";
        }

        if (MessageBox.Show(confirmText, "確認刪除影格", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        if (!_session.DeleteFrames(indices, out int nextIdx, out int deletedCount, out string? error))
        {
            SetStatusError(error ?? "刪除影格失敗。");
            return;
        }

        PopulateFrameList(nextIdx);
        if (ListFrames.SelectedItem != null)
        {
            ListFrames.ScrollIntoView(ListFrames.SelectedItem);
        }

        UpdateSessionUiState();
        RefreshEditTargetList(new EditTargetRef(EditTargetKind.Frame, 0));
        RenderCurrentFrame();
        SetStatusSuccess($"已刪除 {deletedCount} 個影格（可用 Ctrl+Z 復原）。");
    }

    private static string FormatFrameIdList(IEnumerable<int> ids)
    {
        var list = ids.ToList();
        if (list.Count <= 5)
            return string.Join(", ", list.Select(id => $"f{id}"));
        return $"{string.Join(", ", list.Take(4).Select(id => $"f{id}"))} … 共 {list.Count} 格";
    }

    // === 批次套用 ===

    private void BtnBatchApply_Click(object sender, RoutedEventArgs e)
    {
        if (_session.Document == null || ListFrames.SelectedIndex < 0) return;
        CloseAllPopups();
        StopPlayback();

        Lf2Frame cur = _session.Document.Frames[ListFrames.SelectedIndex];
        TxtBatchSourceInfo.Text = $"以 f{cur.Id} [{cur.DisplayName}] (圖:{cur.Pic}) 為範本";
        RefreshBatchTargetList();
        PopupBatchApply.IsOpen = true;
    }

    private void BatchScope_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || !PopupBatchApply.IsOpen) return;
        RefreshBatchTargetList();
    }

    private void RefreshBatchTargetList()
    {
        if (_session.Document == null || ListFrames.SelectedIndex < 0) return;

        int curIdx = ListFrames.SelectedIndex;
        BatchApplyScope scope = RbBatchSamePic.IsChecked == true
            ? BatchApplyScope.SamePic
            : (RbBatchContiguous.IsChecked == true ? BatchApplyScope.ContiguousAction : BatchApplyScope.AllFrames);

        IReadOnlyList<int> indices = _session.GetBatchCandidateIndices(curIdx, scope);
        var items = new List<BatchTargetCheckEntry>(indices.Count);

        foreach (int idx in indices)
        {
            Lf2Frame f = _session.Document.Frames[idx];
            string holdGroup = FrameEditSession.ClassifyFrameWeaponHoldGroup(f);
            string tag = holdGroup switch
            {
                "Heavy" => " [重]",
                "Drink" => " [飲]",
                _ => string.Empty
            };

            items.Add(new BatchTargetCheckEntry
            {
                FrameIndex = idx,
                Label = $"{f.Id,3} {f.DisplayName} (p:{f.Pic}){tag}",
                IsSelected = true
            });
        }

        ListBatchTargets.ItemsSource = items;
        UpdateBatchCountHint();
    }

    private void BatchTargetCheck_Click(object sender, RoutedEventArgs e) => UpdateBatchCountHint();

    private void BtnBatchSelectAll_Click(object sender, RoutedEventArgs e) => SetAllBatchTargets(true);
    private void BtnBatchUnselectAll_Click(object sender, RoutedEventArgs e) => SetAllBatchTargets(false);

    private void SetAllBatchTargets(bool selected)
    {
        if (ListBatchTargets.ItemsSource is not List<BatchTargetCheckEntry> items) return;
        foreach (BatchTargetCheckEntry item in items)
        {
            item.IsSelected = selected;
        }
        ListBatchTargets.Items.Refresh();
        UpdateBatchCountHint();
    }

    private void UpdateBatchCountHint()
    {
        if (ListBatchTargets.ItemsSource is not List<BatchTargetCheckEntry> items)
        {
            TxtBatchCountHint.Text = "目標影格：0 格";
            return;
        }
        int checkedCount = items.Count(x => x.IsSelected);
        TxtBatchCountHint.Text = $"已勾選 {checkedCount} / {items.Count} 格";
    }

    private void BtnCancelBatchApply_Click(object sender, RoutedEventArgs e)
    {
        PopupBatchApply.IsOpen = false;
    }

    private void BtnConfirmBatchApply_Click(object sender, RoutedEventArgs e)
    {
        if (_session.Document == null || ListFrames.SelectedIndex < 0) return;

        var options = new BatchApplyOptions(
            ApplyCenter: ChkBatchCenter.IsChecked == true,
            ApplyBodies: ChkBatchBodies.IsChecked == true,
            ApplyBloodPoints: ChkBatchBloodPoints.IsChecked == true,
            ApplyWeaponPoints: ChkBatchWeaponPoints.IsChecked == true,
            FilterWeaponPointsByCategory: ChkBatchFilterWpoint.IsChecked == true,
            ApplyWait: ChkBatchWait.IsChecked == true);

        if (!options.ApplyCenter && !options.ApplyBodies && !options.ApplyBloodPoints &&
            !options.ApplyWeaponPoints && !options.ApplyWait)
        {
            SetStatusWarning("請至少勾選一項要套用的屬性。");
            return;
        }

        var selectedIndices = (ListBatchTargets.ItemsSource as List<BatchTargetCheckEntry>)?
            .Where(x => x.IsSelected)
            .Select(x => x.FrameIndex)
            .ToList() ?? [];

        if (selectedIndices.Count == 0)
        {
            SetStatusWarning("請至少勾選一個目標影格。");
            return;
        }

        int curIdx = ListFrames.SelectedIndex;
        EditTargetRef? curSel = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;

        if (!_session.ApplyBatchFromFrame(curIdx, selectedIndices, options, out int updatedCount, out int skippedWpointCount, out string? error))
        {
            SetStatusWarning(error ?? "沒有可套用的變更。");
            return;
        }

        PopupBatchApply.IsOpen = false;
        PopulateFrameList(curIdx);
        UpdateSessionUiState();
        RefreshEditTargetList(curSel);
        RenderCurrentFrame();

        string skipNote = skippedWpointCount > 0
            ? $"（另有 {skippedWpointCount} 格因持武類型不同已保留原持武點）"
            : string.Empty;
        SetStatusSuccess($"已批次套用至 {updatedCount} 個影格{skipNote}。");
    }

    // === 影格導覽、手動 Next 追蹤與多來源退回 ===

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
        string? imgWarning = RenderCurrentFrame();
        if (imgWarning != null)
        {
            SetStatusError($"目前影格{imgWarning}，請確認「圖目錄」或檔案是否齊全。");
        }
    }

    private void NavigateToFrameIndex(int targetIndex, bool pushHistory)
    {
        if (_session.Document == null || targetIndex < 0 || targetIndex >= _session.Document.Frames.Count)
            return;

        if (pushHistory)
        {
            Lf2Frame? cur = _session.GetFrame(ListFrames.SelectedIndex);
            Lf2Frame target = _session.Document.Frames[targetIndex];
            if (cur != null && cur.Id != target.Id)
            {
                _navHistory.Push(cur.Id);
            }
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
        int cur = ListFrames.SelectedIndex;
        int next = (cur + delta + count) % count;
        NavigateToFrameIndex(next, pushHistory: false);
    }

    private void BtnNavBack_Click(object sender, RoutedEventArgs e)
    {
        if (_session.Document == null || ListFrames.SelectedIndex < 0) return;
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

        int curIdx = ListFrames.SelectedIndex;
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
            if (src.IsSequentialFallback)
                SetStatusSuccess($"已順延退回至同動作上一格 f{src.FrameId} [{src.ActionName}]。");
            else
                SetStatusSuccess($"已依文件反查退回至 f{src.FrameId} [{src.ActionName}]（來源：{src.TriggerKey}）。");
            return;
        }

        ShowIncomingSourcePicker(cur, sources);
    }

    private void ShowIncomingSourcePicker(Lf2Frame cur, IReadOnlyList<IncomingFrameSource> sources)
    {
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
                SetStatusSuccess($"已依來源退回至 f{captured.FrameId} [{captured.ActionName}]（{captured.TriggerKey}）。");
            };
            PanelIncomingSources.Children.Add(btn);
        }

        PopupIncomingSources.IsOpen = true;
    }

    private void BtnFollowNext_Click(object sender, RoutedEventArgs e)
    {
        Lf2Frame? cur = _session.GetFrame(ListFrames.SelectedIndex);
        if (cur == null || _session.Document == null) return;

        StopPlayback();
        FollowTargetFrameId(cur, cur.Next, allowSequentialFallback: true);
    }

    private void FollowTargetFrameId(Lf2Frame cur, int nextId, bool allowSequentialFallback)
    {
        if (_session.Document == null) return;

        if (nextId == 999)
        {
            SetStatusWarning($"f{cur.Id} [{cur.DisplayName}] 的 next=999，已是這組動作的最後一個影格。");
            return;
        }

        if (nextId > 0)
        {
            int nextIdx = _session.FindIndexById(nextId);
            if (nextIdx >= 0)
            {
                Lf2Frame target = _session.Document.Frames[nextIdx];
                NavigateToFrameIndex(nextIdx, pushHistory: true);
                SetStatusSuccess($"已從 f{cur.Id} 依 next 跳往 f{target.Id} [{target.DisplayName}]。");
                return;
            }

            SetStatusWarning($"f{cur.Id} 指定 next={nextId}，但檔案中找不到對應影格（可能為特殊系統狀態值）。");
            return;
        }

        if (allowSequentialFallback)
        {
            int curIdx = ListFrames.SelectedIndex;
            if (curIdx + 1 < _session.Document.Frames.Count &&
                string.Equals(_session.Document.Frames[curIdx + 1].DisplayName, cur.DisplayName, StringComparison.Ordinal))
            {
                Lf2Frame seqNext = _session.Document.Frames[curIdx + 1];
                NavigateToFrameIndex(curIdx + 1, pushHistory: true);
                SetStatusSuccess($"f{cur.Id} next=0，順延至同動作下一格 f{seqNext.Id}。");
            }
            else
            {
                SetStatusWarning($"f{cur.Id} [{cur.DisplayName}] 的 next=0，已是這組動作的最後一個影格。");
            }
        }
        else
        {
            SetStatusWarning($"f{cur.Id} 的 next=0，會依序接續下一格（或結束動作）。");
        }
    }

    private void BtnJump_Click(object sender, RoutedEventArgs e) => JumpToInputId();

    private void TxtJumpId_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) JumpToInputId();
    }

    private void JumpToInputId()
    {
        if (_session.Document == null) return;
        if (!int.TryParse(TxtJumpId.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
        {
            SetStatusError("影格編號必須為整數。");
            return;
        }

        int idx = _session.FindIndexById(id);
        if (idx < 0)
        {
            SetStatusError($"找不到 frame {id}。");
            return;
        }

        NavigateToFrameIndex(idx, pushHistory: true);
    }

    private void BtnPlay_Click(object sender, RoutedEventArgs e) => TogglePlayback();

    private void TogglePlayback()
    {
        if (_session.Document == null || _session.Document.Frames.Count == 0) return;

        if (_playTimer != null && _playTimer.IsEnabled)
        {
            StopPlayback();
            return;
        }

        CloseAllPopups();
        int curIdx = Math.Max(0, ListFrames.SelectedIndex);
        Lf2Frame? cur = _session.GetFrame(curIdx);
        if (cur == null) return;

        int startIdx = curIdx;

        if (ChkPlaySequential.IsChecked != true)
        {
            bool isLocomotionMultiFrame = (cur.State is 1 or 2) &&
                ((curIdx > 0 && IsSameActionSequential(_session.Document.Frames[curIdx - 1], cur)) ||
                 (curIdx + 1 < _session.Document.Frames.Count && IsSameActionSequential(cur, _session.Document.Frames[curIdx + 1])));

            if (cur.Next == 999 && !isLocomotionMultiFrame)
            {
                SetStatusWarning($"f{cur.Id} [{cur.DisplayName}] 的 next=999，已是動作結尾影格，不播放。");
                return;
            }

            startIdx = ResolveActionStartIndex(curIdx);
            if (startIdx != curIdx)
            {
                _isProgrammaticNav = true;
                try
                {
                    ListFrames.SelectedIndex = startIdx;
                    ListFrames.ScrollIntoView(ListFrames.SelectedItem);
                }
                finally
                {
                    _isProgrammaticNav = false;
                }
            }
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
        _playAnchorStartedWith999 = anchor.Next == 999;

        _playTickCountdown = GetCurrentWaitTicks();
        BtnPlay.Content = "■ 停止";
        _playTimer.Start();

        if (startIdx != curIdx)
            SetStatusSuccess($"播放中：已自動從動作起點 f{anchor.Id} [{anchor.DisplayName}] 開始播放。");
        else
            SetStatusSuccess($"播放中：起點 f{anchor.Id} [{anchor.DisplayName}]");
    }

    private static bool IsSameActionSequential(Lf2Frame prev, Lf2Frame next) =>
        string.Equals(prev.DisplayName, next.DisplayName, StringComparison.Ordinal) &&
        (prev.Next == 0 || prev.Next == 999);

    private int ResolveActionStartIndex(int curIdx)
    {
        if (_session.Document == null) return curIdx;

        int idx = curIdx;
        var visited = new HashSet<int> { idx };

        if (_navHistory.Count > 0)
        {
            foreach (int histId in _navHistory)
            {
                int histIdx = _session.FindIndexById(histId);
                if (histIdx >= 0 && !visited.Contains(histIdx))
                {
                    Lf2Frame histFrame = _session.Document.Frames[histIdx];
                    Lf2Frame curFrame = _session.Document.Frames[idx];
                    if (histFrame.Next == curFrame.Id ||
                        (histIdx + 1 == idx && IsSameActionSequential(histFrame, curFrame)))
                    {
                        visited.Add(histIdx);
                        idx = histIdx;
                        continue;
                    }
                }
                break;
            }
        }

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

    private void StopPlayback()
    {
        if (_playTimer != null)
        {
            _playTimer.Stop();
        }
        if (BtnPlay != null)
        {
            BtnPlay.Content = "▶ 播放";
        }
    }

    private int GetCurrentWaitTicks()
    {
        Lf2Frame? f = _session.GetFrame(ListFrames.SelectedIndex);
        return f == null ? 1 : Math.Max(1, f.Wait + 1);
    }

    private void OnPlayTick()
    {
        if (_session.Document == null || ListFrames.SelectedIndex < 0)
        {
            StopPlayback();
            return;
        }

        _playTickCountdown--;
        if (_playTickCountdown > 0) return;

        int curIdx = ListFrames.SelectedIndex;
        int total = _session.Document.Frames.Count;
        int nextIdx;

        if (ChkPlaySequential.IsChecked == true)
        {
            nextIdx = (curIdx + 1) % total;
        }
        else
        {
            Lf2Frame cur = _session.Document.Frames[curIdx];
            int targetId = cur.Next;
            int chainIdx = (targetId > 0 && targetId < 999) ? _session.FindIndexById(targetId) : -1;

            if (chainIdx >= 0)
            {
                if (chainIdx == _playAnchorIndex)
                {
                    _playUsedNextChain = false;
                    nextIdx = _playAnchorIndex;
                }
                else
                {
                    _playUsedNextChain = true;
                    nextIdx = chainIdx;
                }
            }
            else if (targetId == 999 && (_playUsedNextChain || !_playAnchorStartedWith999))
            {
                _playUsedNextChain = false;
                nextIdx = Math.Clamp(_playAnchorIndex, 0, total - 1);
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
            }
        }

        _isProgrammaticNav = true;
        try
        {
            ListFrames.SelectedIndex = nextIdx;
            ListFrames.ScrollIntoView(ListFrames.SelectedItem);
        }
        finally
        {
            _isProgrammaticNav = false;
        }

        _playTickCountdown = GetCurrentWaitTicks();
    }

    // === 畫布事件轉接 ===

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

    private void OnStageDragPreviewChanged(Lf2Frame updatedFrame, EditTargetRef target, bool isWpoint)
    {
        int curIdx = ListFrames.SelectedIndex;
        _session.SetPreviewFrame(curIdx, updatedFrame);

        LoadSelectedTargetIntoInspector();
        UpdateTargetItemText(target, updatedFrame);
        if (isWpoint)
        {
            RefreshExternalWeaponOverlay(updatedFrame);
        }
    }

    private void OnStageDragCommitted(Lf2Frame finalFrame, EditTargetRef target)
    {
        CommitFrameMutation(finalFrame, target, pushUndo: false, keepInspectorFocus: false);
    }

    private void OnStageNewBoxDrawn(int x, int y, int w, int h, CanvasToolMode usedMode)
    {
        _stage.ToolMode = CanvasToolMode.SelectAndEdit;
        UpdateToolModeVisuals();
        Viewport.SetViewportCursor(null);

        Lf2Frame? cur = _session.GetFrame(ListFrames.SelectedIndex);
        if (cur == null) return;

        if (usedMode == CanvasToolMode.DrawNewBdy)
        {
            var bdys = cur.Bodies.ToList();
            bdys.Add(new Lf2Box(Kind: 0, X: x, Y: y, W: w, H: h));
            CommitFrameMutation(cur with { Bodies = bdys }, new EditTargetRef(EditTargetKind.Body, bdys.Count - 1), pushUndo: true);
        }
        else
        {
            var itrs = cur.Itrs.ToList();
            itrs.Add(new Lf2Box(Kind: 0, X: x, Y: y, W: w, H: h, Dvx: 5, Fall: 20, Bdefend: 16, Injury: 20));
            CommitFrameMutation(cur with { Itrs = itrs }, new EditTargetRef(EditTargetKind.Itr, itrs.Count - 1), pushUndo: true);
        }
    }

    // === 目標清單與純輸入 Context Inspector ===

    private void RefreshEditTargetList(EditTargetRef? preserveTarget = null)
    {
        if (!_isInitialized) return;

        _suppressEditorList = true;
        var items = new List<EditTargetItem>();
        Lf2Frame? f = _session.GetFrame(ListFrames.SelectedIndex);

        if (f != null)
        {
            items.Add(new EditTargetItem(
                new EditTargetRef(EditTargetKind.Frame, 0),
                FormatTargetLabel(f, new EditTargetRef(EditTargetKind.Frame, 0))));

            items.Add(new EditTargetItem(
                new EditTargetRef(EditTargetKind.Center, 0),
                FormatTargetLabel(f, new EditTargetRef(EditTargetKind.Center, 0))));

            for (int i = 0; i < f.Bodies.Count; i++)
            {
                var r = new EditTargetRef(EditTargetKind.Body, i);
                items.Add(new EditTargetItem(r, FormatTargetLabel(f, r)));
            }

            for (int i = 0; i < f.Itrs.Count; i++)
            {
                var r = new EditTargetRef(EditTargetKind.Itr, i);
                items.Add(new EditTargetItem(r, FormatTargetLabel(f, r)));
            }

            for (int i = 0; i < f.Points.Count; i++)
            {
                var r = new EditTargetRef(EditTargetKind.Point, i);
                items.Add(new EditTargetItem(r, FormatTargetLabel(f, r)));
            }
        }

        ListEditTargets.ItemsSource = items;

        int selIdx = 0;
        if (preserveTarget != null)
        {
            int found = items.FindIndex(x => x.Target == preserveTarget);
            if (found >= 0) selIdx = found;
        }

        if (items.Count > 0)
        {
            ListEditTargets.SelectedIndex = selIdx;
        }
        _suppressEditorList = false;

        LoadSelectedTargetIntoInspector();
    }

    private static string FormatTargetLabel(Lf2Frame f, EditTargetRef r) => r.Kind switch
    {
        EditTargetKind.Frame => $"影格 f{f.Id} (圖:{f.Pic} 等:{f.Wait} 下:{f.Next})",
        EditTargetKind.Center => $"中心點 ({f.CenterX}, {f.CenterY})",
        EditTargetKind.Body when r.Index < f.Bodies.Count => FormatBoxLabel("受擊框", r.Index + 1, null, f.Bodies[r.Index]),
        EditTargetKind.Itr when r.Index < f.Itrs.Count => FormatBoxLabel("攻擊框", r.Index + 1, f.Itrs[r.Index].Kind, f.Itrs[r.Index]),
        EditTargetKind.Point when r.Index < f.Points.Count => FormatPointLabel(f.Points[r.Index]),
        _ => r.Kind.ToString()
    };

    private static string FormatBoxLabel(string prefix, int num, int? kind, Lf2Box b)
    {
        string xStr = FormatNum(b.ExactX ?? b.X);
        string yStr = FormatNum(b.ExactY ?? b.Y);
        string wStr = FormatNum(b.ExactW ?? b.W);
        string hStr = FormatNum(b.ExactH ?? b.H);
        string kindText = kind.HasValue ? $" 類{kind.Value}" : string.Empty;
        return $"{prefix} #{num}{kindText} ({xStr},{yStr} {wStr}x{hStr})";
    }

    private static string FormatPointLabel(Lf2Point p)
    {
        string xStr = FormatNum(p.X);
        string yStr = FormatNum(p.Y);

        return p.Tag.ToLowerInvariant() switch
        {
            "w" => $"持武點 w:{p.Weaponact ?? p.SubValue ?? 0} 遮:{p.Cover ?? 0} ({xStr}, {yStr})",
            "bp" => $"血點 bp ({xStr}, {yStr})",
            "c" => $"抓點 c:類{p.Kind ?? 1} ({xStr}, {yStr})",
            "o" => $"生點 o:{p.SubValue ?? 0} ({xStr}, {yStr})",
            _ => $"{p.Label ?? p.Tag} ({xStr}, {yStr})"
        };
    }

    private static string FormatNum(double v) =>
        v.ToString("0.#####", CultureInfo.InvariantCulture);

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

        Lf2Frame? f = _session.GetFrame(ListFrames.SelectedIndex);
        if (f != null)
        {
            EditTargetRef? sel = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;
            _stage.UpdateFrameAndSelection(f, sel);
        }
    }

    private void LoadSelectedTargetIntoInspector()
    {
        _suppressEditorFields = true;

        PanelFrameProps.Visibility = Visibility.Collapsed;
        PanelCenterProps.Visibility = Visibility.Collapsed;
        PanelBoxProps.Visibility = Visibility.Collapsed;
        PanelItrExtraProps.Visibility = Visibility.Collapsed;
        PanelPointProps.Visibility = Visibility.Collapsed;
        PanelWpointExtra.Visibility = Visibility.Collapsed;

        Lf2Frame? f = _session.GetFrame(ListFrames.SelectedIndex);
        EditTargetRef? target = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;

        bool canDupOrMirror = false;
        bool canDelete = false;

        if (f != null && target != null)
        {
            switch (target.Kind)
            {
                case EditTargetKind.Frame:
                    PanelFrameProps.Visibility = Visibility.Visible;
                    TxtFrameName.Text = f.RawName;
                    TxtFramePic.Text = f.Pic.ToString(CultureInfo.InvariantCulture);
                    TxtFrameState.Text = f.State.ToString(CultureInfo.InvariantCulture);
                    TxtFrameWait.Text = f.Wait.ToString(CultureInfo.InvariantCulture);
                    TxtFrameNext.Text = f.Next.ToString(CultureInfo.InvariantCulture);
                    TxtFrameDvx.Text = f.Dvx.ToString(CultureInfo.InvariantCulture);
                    TxtFrameDvy.Text = f.Dvy.ToString(CultureInfo.InvariantCulture);
                    TxtFrameDvz.Text = f.Dvz.ToString(CultureInfo.InvariantCulture);
                    TxtFrameMp.Text = f.Mp.ToString(CultureInfo.InvariantCulture);
                    TxtFrameCx.Text = f.CenterX.ToString(CultureInfo.InvariantCulture);
                    TxtFrameCy.Text = f.CenterY.ToString(CultureInfo.InvariantCulture);
                    TxtFrameSound.Text = f.Sound ?? string.Empty;
                    break;

                case EditTargetKind.Center:
                    PanelCenterProps.Visibility = Visibility.Visible;
                    TxtCenterX.Text = f.CenterX.ToString(CultureInfo.InvariantCulture);
                    TxtCenterY.Text = f.CenterY.ToString(CultureInfo.InvariantCulture);
                    break;

                case EditTargetKind.Body when target.Index < f.Bodies.Count:
                    Lf2Box b = f.Bodies[target.Index];
                    canDupOrMirror = canDelete = true;
                    PanelBoxProps.Visibility = Visibility.Visible;
                    TxtBoxPanelTitle.Text = $"受擊框 #{target.Index + 1} (bdy)";
                    TxtBoxPanelTitle.Foreground = BodyTitleBrush;
                    TxtBoxX.Text = FormatNum(b.ExactX ?? b.X);
                    TxtBoxY.Text = FormatNum(b.ExactY ?? b.Y);
                    TxtBoxW.Text = FormatNum(b.ExactW ?? b.W);
                    TxtBoxH.Text = FormatNum(b.ExactH ?? b.H);
                    TxtBoxKind.Text = b.Kind.ToString(CultureInfo.InvariantCulture);
                    break;

                case EditTargetKind.Itr when target.Index < f.Itrs.Count:
                    Lf2Box itr = f.Itrs[target.Index];
                    canDupOrMirror = canDelete = true;
                    PanelBoxProps.Visibility = Visibility.Visible;
                    PanelItrExtraProps.Visibility = Visibility.Visible;
                    TxtBoxPanelTitle.Text = $"攻擊框 #{target.Index + 1} (itr)";
                    TxtBoxPanelTitle.Foreground = ItrTitleBrush;
                    TxtBoxX.Text = FormatNum(itr.ExactX ?? itr.X);
                    TxtBoxY.Text = FormatNum(itr.ExactY ?? itr.Y);
                    TxtBoxW.Text = FormatNum(itr.ExactW ?? itr.W);
                    TxtBoxH.Text = FormatNum(itr.ExactH ?? itr.H);
                    TxtBoxKind.Text = itr.Kind.ToString(CultureInfo.InvariantCulture);
                    TxtItrInjury.Text = (itr.Injury ?? 0).ToString(CultureInfo.InvariantCulture);
                    TxtItrFall.Text = (itr.Fall ?? 0).ToString(CultureInfo.InvariantCulture);
                    TxtItrBdefend.Text = (itr.Bdefend ?? 0).ToString(CultureInfo.InvariantCulture);
                    TxtItrEffect.Text = (itr.Effect ?? 0).ToString(CultureInfo.InvariantCulture);
                    TxtItrDvx.Text = (itr.Dvx ?? 0).ToString(CultureInfo.InvariantCulture);
                    TxtItrDvy.Text = (itr.Dvy ?? 0).ToString(CultureInfo.InvariantCulture);
                    TxtItrVrest.Text = (itr.Vrest ?? 0).ToString(CultureInfo.InvariantCulture);
                    TxtItrArest.Text = (itr.Arest ?? 0).ToString(CultureInfo.InvariantCulture);
                    TxtItrZwidth.Text = (itr.Zwidth ?? 0).ToString(CultureInfo.InvariantCulture);
                    break;

                case EditTargetKind.Point when target.Index < f.Points.Count:
                    Lf2Point p = f.Points[target.Index];
                    canDelete = true;
                    PanelPointProps.Visibility = Visibility.Visible;
                    TxtPointPanelTitle.Text = p.Tag switch
                    {
                        "w" => "持武點參數 (wpoint)",
                        "bp" => "血點參數 (bpoint)",
                        "c" => "抓人點參數 (cpoint)",
                        "o" => "生成點參數 (opoint)",
                        _ => $"{p.Tag} 點位參數"
                    };

                    TxtPointX.Text = FormatNum(p.X);
                    TxtPointY.Text = FormatNum(p.Y);

                    PanelPointKindRow.Visibility = p.Kind.HasValue ? Visibility.Visible : Visibility.Collapsed;
                    if (p.Kind.HasValue) TxtPointKind.Text = p.Kind.Value.ToString(CultureInfo.InvariantCulture);

                    if (string.Equals(p.Tag, "w", StringComparison.OrdinalIgnoreCase))
                    {
                        PanelWpointExtra.Visibility = Visibility.Visible;
                        TxtWpointAct.Text = (p.Weaponact ?? p.SubValue ?? 0).ToString(CultureInfo.InvariantCulture);
                        CmbWpointCover.SelectedIndex = (p.Cover ?? 0) != 0 ? 1 : 0;
                    }
                    break;
            }
        }

        BtnDuplicateTarget.IsEnabled = canDupOrMirror;
        BtnMirrorTarget.IsEnabled = canDupOrMirror;
        BtnDeleteTarget.IsEnabled = canDelete;

        _suppressEditorFields = false;
    }

    // === 視覺挑選圖片編號 (pic) 與音效檔案選擇 ===

    private void BtnPickPic_Click(object sender, RoutedEventArgs e)
    {
        if (_session.Document == null)
        {
            SetStatusWarning("請先載入角色設定檔 (.txt)。");
            return;
        }

        if (_session.Document.Header.Sheets.Count == 0)
        {
            SetStatusError("設定檔中沒有任何圖集 (file) 定義。");
            return;
        }

        int curPic = TryParseInt(TxtFramePic.Text, out int parsed) ? parsed : (_session.GetFrame(ListFrames.SelectedIndex)?.Pic ?? 0);

        var picker = new SpritePickerWindow(
            _session.Document.Header,
            _session.SpriteRootDir,
            _spriteService,
            curPic,
            _sheetPickerCache)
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
        if (_session.Document == null)
        {
            SetStatusWarning("請先載入角色設定檔 (.txt)。");
            return;
        }

        var dlg = new OpenFileDialog
        {
            Title = "選擇影格音效檔案",
            Filter = "音效檔案 (*.wav;*.mp3;*.ogg)|*.wav;*.mp3;*.ogg|所有檔案 (*.*)|*.*",
            InitialDirectory = ResolveSoundInitialDirectory()
        };

        if (dlg.ShowDialog() == true)
        {
            TxtFrameSound.Text = FormatSoundPathForDocument(dlg.FileName);
            CommitFrameFields();
        }
    }

    private string? ResolveSoundInitialDirectory()
    {
        string? txtDir = _session.LoadedTxtPath != null ? Path.GetDirectoryName(_session.LoadedTxtPath) : null;
        string? appRoot = GetGameRootDirectory(txtDir);

        string curSound = TxtFrameSound.Text.Trim();
        if (!string.IsNullOrEmpty(curSound) && appRoot != null)
        {
            string rel = curSound.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            string tryDir = Path.GetDirectoryName(Path.Combine(appRoot, rel)) ?? appRoot;
            if (Directory.Exists(tryDir)) return tryDir;
        }

        if (appRoot != null)
        {
            foreach (string sub in new[] { "mp3", "sound", "data", "_res_mp3" })
            {
                string candidate = Path.Combine(appRoot, sub);
                if (Directory.Exists(candidate)) return candidate;
            }
            if (Directory.Exists(appRoot)) return appRoot;
        }

        return txtDir ?? _session.SpriteRootDir;
    }

    private string? GetGameRootDirectory(string? txtDir)
    {
        if (!string.IsNullOrEmpty(txtDir))
        {
            string folderName = Path.GetFileName(txtDir);
            if (folderName.Equals("data", StringComparison.OrdinalIgnoreCase) ||
                folderName.Equals("_res_data", StringComparison.OrdinalIgnoreCase))
            {
                return Path.GetDirectoryName(txtDir);
            }
            return txtDir;
        }

        if (!string.IsNullOrEmpty(_session.SpriteRootDir))
        {
            string folderName = Path.GetFileName(_session.SpriteRootDir);
            if (folderName.Equals("sprite", StringComparison.OrdinalIgnoreCase) ||
                folderName.Equals("_res_pngs", StringComparison.OrdinalIgnoreCase))
            {
                return Path.GetDirectoryName(_session.SpriteRootDir);
            }
            return _session.SpriteRootDir;
        }

        return null;
    }

    private string FormatSoundPathForDocument(string selectedFile)
    {
        string? txtDir = _session.LoadedTxtPath != null ? Path.GetDirectoryName(_session.LoadedTxtPath) : null;
        string? gameRoot = GetGameRootDirectory(txtDir);
        bool isRemastered = _session.Document?.Format == Lf2DataFormat.Remastered;

        if (!string.IsNullOrEmpty(gameRoot))
        {
            string rel = Path.GetRelativePath(gameRoot, selectedFile);
            if (!rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel))
            {
                if (isRemastered)
                {
                    string unixRel = rel.Replace('\\', '/');
                    if (unixRel.StartsWith("mp3/", StringComparison.OrdinalIgnoreCase))
                    {
                        unixRel = Path.ChangeExtension(unixRel, null) ?? unixRel;
                        return unixRel.Replace('\\', '/');
                    }
                    return unixRel;
                }

                return rel.Replace('/', '\\');
            }
        }

        return Path.GetFileName(selectedFile);
    }

    // === Inspector 欄位回寫（純輸入，支援小數與影格命名） ===

    private void FrameField_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitFrameFields();
            Focus();
        }
    }

    private void FrameField_Commit(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _suppressEditorFields) return;
        CommitFrameFields();
    }

    private void CommitFrameFields()
    {
        Lf2Frame? f = _session.GetFrame(ListFrames.SelectedIndex);
        if (f == null) return;

        if (!TryParseInt(TxtFramePic.Text, out int pic) ||
            !TryParseInt(TxtFrameState.Text, out int state) ||
            !TryParseInt(TxtFrameWait.Text, out int wait) ||
            !TryParseInt(TxtFrameNext.Text, out int next) ||
            !TryParseInt(TxtFrameDvx.Text, out int dvx) ||
            !TryParseInt(TxtFrameDvy.Text, out int dvy) ||
            !TryParseInt(TxtFrameDvz.Text, out int dvz) ||
            !TryParseInt(TxtFrameMp.Text, out int mp) ||
            !TryParseInt(TxtFrameCx.Text, out int cx) ||
            !TryParseInt(TxtFrameCy.Text, out int cy))
        {
            LoadSelectedTargetIntoInspector();
            return;
        }

        pic = Math.Max(0, pic);
        wait = Math.Max(0, wait);
        string? newSound = string.IsNullOrWhiteSpace(TxtFrameSound.Text) ? null : TxtFrameSound.Text.Trim();
        string newRawName = string.IsNullOrWhiteSpace(TxtFrameName.Text)
            ? "-"
            : string.Join('_', TxtFrameName.Text.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        bool nameChanged = !string.Equals(f.RawName, newRawName, StringComparison.Ordinal);
        bool picChanged = f.Pic != pic;
        bool centerChanged = f.CenterX != cx || f.CenterY != cy;

        if (!nameChanged && !picChanged && !centerChanged &&
            f.State == state && f.Wait == wait && f.Next == next &&
            f.Dvx == dvx && f.Dvy == dvy && f.Dvz == dvz &&
            f.Mp == mp && string.Equals(f.Sound, newSound, StringComparison.Ordinal))
        {
            return;
        }

        StopPlayback();
        Lf2Frame updated = f with
        {
            RawName = newRawName,
            Pic = pic,
            State = state,
            Wait = wait,
            Next = next,
            Dvx = dvx,
            Dvy = dvy,
            Dvz = dvz,
            Mp = mp,
            CenterX = cx,
            CenterY = cy,
            Sound = newSound
        };

        CommitFrameMutation(
            updated,
            new EditTargetRef(EditTargetKind.Frame, 0),
            pushUndo: true,
            keepInspectorFocus: true,
            reloadMainSprite: picChanged,
            refreshOnion: centerChanged);

        if (nameChanged)
        {
            PopulateFrameList(ListFrames.SelectedIndex);
        }
        else if (picChanged)
        {
            RefreshCurrentFrameListEntry();
        }
    }

    private void CenterField_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitCenterFields();
            Focus();
        }
    }

    private void CenterField_Commit(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _suppressEditorFields) return;
        CommitCenterFields();
    }

    private void CommitCenterFields()
    {
        Lf2Frame? f = _session.GetFrame(ListFrames.SelectedIndex);
        if (f == null) return;

        if (!TryParseInt(TxtCenterX.Text, out int cx) || !TryParseInt(TxtCenterY.Text, out int cy))
        {
            LoadSelectedTargetIntoInspector();
            return;
        }

        if (f.CenterX == cx && f.CenterY == cy) return;

        StopPlayback();
        CommitFrameMutation(
            f with { CenterX = cx, CenterY = cy },
            new EditTargetRef(EditTargetKind.Center, 0),
            pushUndo: true,
            keepInspectorFocus: true,
            refreshOnion: true);
    }

    private void BoxField_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitBoxFields();
            Focus();
        }
    }

    private void BoxField_Commit(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _suppressEditorFields) return;
        CommitBoxFields();
    }

    private void CommitBoxFields()
    {
        Lf2Frame? f = _session.GetFrame(ListFrames.SelectedIndex);
        EditTargetRef? target = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;
        if (f == null || target == null) return;

        if (!TryParseDouble(TxtBoxX.Text, out double bx) ||
            !TryParseDouble(TxtBoxY.Text, out double by) ||
            !TryParseDouble(TxtBoxW.Text, out double bw) ||
            !TryParseDouble(TxtBoxH.Text, out double bh) ||
            !TryParseInt(TxtBoxKind.Text, out int kind))
        {
            LoadSelectedTargetIntoInspector();
            return;
        }

        bw = Math.Max(0.1, bw);
        bh = Math.Max(0.1, bh);

        int rx = (int)Math.Round(bx, MidpointRounding.AwayFromZero);
        int ry = (int)Math.Round(by, MidpointRounding.AwayFromZero);
        int rw = Math.Max(1, (int)Math.Round(bw, MidpointRounding.AwayFromZero));
        int rh = Math.Max(1, (int)Math.Round(bh, MidpointRounding.AwayFromZero));

        Lf2Frame? updated = null;

        if (target.Kind == EditTargetKind.Body && target.Index < f.Bodies.Count)
        {
            var bdys = f.Bodies.ToList();
            Lf2Box oldB = bdys[target.Index];
            if (Math.Abs((oldB.ExactX ?? oldB.X) - bx) < 1e-9 &&
                Math.Abs((oldB.ExactY ?? oldB.Y) - by) < 1e-9 &&
                Math.Abs((oldB.ExactW ?? oldB.W) - bw) < 1e-9 &&
                Math.Abs((oldB.ExactH ?? oldB.H) - bh) < 1e-9 &&
                oldB.Kind == kind)
            {
                return;
            }

            bdys[target.Index] = oldB with
            {
                Kind = kind,
                X = rx,
                Y = ry,
                W = rw,
                H = rh,
                ExactX = bx,
                ExactY = by,
                ExactW = bw,
                ExactH = bh
            };
            updated = f with { Bodies = bdys };
        }
        else if (target.Kind == EditTargetKind.Itr && target.Index < f.Itrs.Count)
        {
            if (!TryParseInt(TxtItrInjury.Text, out int inj) ||
                !TryParseInt(TxtItrFall.Text, out int fall) ||
                !TryParseInt(TxtItrBdefend.Text, out int bdef) ||
                !TryParseInt(TxtItrEffect.Text, out int eff) ||
                !TryParseInt(TxtItrDvx.Text, out int dvx) ||
                !TryParseInt(TxtItrDvy.Text, out int dvy) ||
                !TryParseInt(TxtItrVrest.Text, out int vrest) ||
                !TryParseInt(TxtItrArest.Text, out int arest) ||
                !TryParseInt(TxtItrZwidth.Text, out int zw))
            {
                LoadSelectedTargetIntoInspector();
                return;
            }

            var itrs = f.Itrs.ToList();
            Lf2Box oldI = itrs[target.Index];
            if (Math.Abs((oldI.ExactX ?? oldI.X) - bx) < 1e-9 &&
                Math.Abs((oldI.ExactY ?? oldI.Y) - by) < 1e-9 &&
                Math.Abs((oldI.ExactW ?? oldI.W) - bw) < 1e-9 &&
                Math.Abs((oldI.ExactH ?? oldI.H) - bh) < 1e-9 &&
                oldI.Kind == kind &&
                (oldI.Injury ?? 0) == inj && (oldI.Fall ?? 0) == fall && (oldI.Bdefend ?? 0) == bdef &&
                (oldI.Effect ?? 0) == eff && (oldI.Dvx ?? 0) == dvx && (oldI.Dvy ?? 0) == dvy &&
                (oldI.Vrest ?? 0) == vrest && (oldI.Arest ?? 0) == arest && (oldI.Zwidth ?? 0) == zw)
            {
                return;
            }

            itrs[target.Index] = oldI with
            {
                Kind = kind,
                X = rx,
                Y = ry,
                W = rw,
                H = rh,
                ExactX = bx,
                ExactY = by,
                ExactW = bw,
                ExactH = bh,
                Injury = inj == 0 ? null : inj,
                Fall = fall == 0 ? null : fall,
                Bdefend = bdef == 0 ? null : bdef,
                Effect = eff == 0 ? null : eff,
                Dvx = dvx == 0 ? null : dvx,
                Dvy = dvy == 0 ? null : dvy,
                Vrest = vrest == 0 ? null : vrest,
                Arest = arest == 0 ? null : arest,
                Zwidth = zw == 0 ? null : zw
            };
            updated = f with { Itrs = itrs };
        }

        if (updated != null)
        {
            StopPlayback();
            CommitFrameMutation(updated, target, pushUndo: true, keepInspectorFocus: true);
        }
    }

    private void PointField_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitPointFields(sender);
            Focus();
        }
    }

    private void PointField_Commit(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _suppressEditorFields) return;
        CommitPointFields(sender);
    }

    private void CmbWpointCover_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || _suppressEditorFields) return;
        CommitPointFields(sender);
    }

    private void CommitPointFields(object sourceControl)
    {
        Lf2Frame? f = _session.GetFrame(ListFrames.SelectedIndex);
        EditTargetRef? target = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;
        if (f == null || target?.Kind != EditTargetKind.Point || target.Index >= f.Points.Count) return;

        if (!TryParseDouble(TxtPointX.Text, out double nx) ||
            !TryParseDouble(TxtPointY.Text, out double ny))
        {
            LoadSelectedTargetIntoInspector();
            return;
        }

        var pts = f.Points.ToList();
        Lf2Point oldP = pts[target.Index];

        int? newKind = oldP.Kind;
        if (oldP.Kind.HasValue)
        {
            if (!TryParseInt(TxtPointKind.Text, out int pk))
            {
                LoadSelectedTargetIntoInspector();
                return;
            }
            newKind = pk;
        }

        bool isW = string.Equals(oldP.Tag, "w", StringComparison.OrdinalIgnoreCase);
        if (isW)
        {
            if (!TryParseInt(TxtWpointAct.Text, out int newWact))
            {
                LoadSelectedTargetIntoInspector();
                return;
            }

            newWact = Math.Max(0, newWact);
            bool wactChanged = ReferenceEquals(sourceControl, TxtWpointAct)
                || (oldP.Weaponact ?? oldP.SubValue ?? 0) != newWact;
            int? finalWact = wactChanged ? newWact : (oldP.Weaponact ?? oldP.SubValue);

            int selectedCover = CmbWpointCover.SelectedIndex == 1 ? 1 : 0;
            int? newCover = ReferenceEquals(sourceControl, CmbWpointCover) ? selectedCover : oldP.Cover;

            if (Math.Abs(oldP.X - nx) < 1e-9 &&
                Math.Abs(oldP.Y - ny) < 1e-9 &&
                oldP.Kind == newKind &&
                (oldP.Weaponact ?? oldP.SubValue) == finalWact &&
                oldP.Cover == newCover)
            {
                return;
            }

            pts[target.Index] = oldP with
            {
                X = nx,
                Y = ny,
                Kind = newKind,
                SubValue = finalWact,
                Weaponact = finalWact,
                Cover = newCover,
                Label = finalWact.HasValue ? $"w:{finalWact.Value}" : "w"
            };
        }
        else
        {
            if (Math.Abs(oldP.X - nx) < 1e-9 &&
                Math.Abs(oldP.Y - ny) < 1e-9 &&
                oldP.Kind == newKind)
            {
                return;
            }

            pts[target.Index] = oldP with { X = nx, Y = ny, Kind = newKind };
        }

        StopPlayback();
        CommitFrameMutation(
            f with { Points = pts },
            target,
            pushUndo: true,
            keepInspectorFocus: true,
            recomputeWeapons: isW);
    }

    private static bool TryParseInt(string raw, out int value) =>
        int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    private static bool TryParseDouble(string raw, out double value) =>
        double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    // === 元素增刪複製與微調 ===

    private void BtnAddBdy_Click(object sender, RoutedEventArgs e)
    {
        Lf2Frame? f = _session.GetFrame(ListFrames.SelectedIndex);
        if (f == null) return;
        StopPlayback();
        var (updated, target) = FrameEditSession.CreateAddBody(f);
        CommitFrameMutation(updated, target, pushUndo: true);
    }

    private void BtnAddItr_Click(object sender, RoutedEventArgs e)
    {
        Lf2Frame? f = _session.GetFrame(ListFrames.SelectedIndex);
        if (f == null) return;
        StopPlayback();
        var (updated, target) = FrameEditSession.CreateAddItr(f);
        CommitFrameMutation(updated, target, pushUndo: true);
    }

    private void BtnAddWpoint_Click(object sender, RoutedEventArgs e)
    {
        Lf2Frame? f = _session.GetFrame(ListFrames.SelectedIndex);
        if (f == null) return;
        StopPlayback();
        var (updated, target) = FrameEditSession.CreateAddPoint(f, "w");
        CommitFrameMutation(updated, target, pushUndo: true, recomputeWeapons: true);
        SetStatusSuccess("已新增持武點 (wpoint)。");
    }

    private void BtnAddBpoint_Click(object sender, RoutedEventArgs e)
    {
        Lf2Frame? f = _session.GetFrame(ListFrames.SelectedIndex);
        if (f == null) return;
        StopPlayback();
        var (updated, target) = FrameEditSession.CreateAddPoint(f, "bp");
        CommitFrameMutation(updated, target, pushUndo: true);
        SetStatusSuccess("已新增血點 (bpoint)。");
    }

    private void BtnDuplicateTarget_Click(object sender, RoutedEventArgs e) => DuplicateSelectedTarget(mirror: false);
    private void BtnMirrorTarget_Click(object sender, RoutedEventArgs e) => DuplicateSelectedTarget(mirror: true);

    private void DuplicateSelectedTarget(bool mirror)
    {
        Lf2Frame? f = _session.GetFrame(ListFrames.SelectedIndex);
        EditTargetRef? sel = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;
        if (f == null || sel == null) return;

        var res = FrameEditSession.CreateDuplicateBox(f, sel, mirror);
        if (res == null) return;

        StopPlayback();
        CommitFrameMutation(res.Value.Frame, res.Value.Target, pushUndo: true);
        SetStatusSuccess(mirror ? "已以中心橫軸鏡像複製判定框。" : "已複製判定框。");
    }

    private void BtnDeleteTarget_Click(object sender, RoutedEventArgs e) => DeleteSelectedTarget();

    private void DeleteSelectedTarget()
    {
        Lf2Frame? f = _session.GetFrame(ListFrames.SelectedIndex);
        EditTargetRef? sel = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;
        if (f == null || sel == null) return;

        var res = FrameEditSession.CreateDeleteTarget(f, sel);
        if (res == null) return;

        StopPlayback();
        bool wasPoint = sel.Kind == EditTargetKind.Point;
        CommitFrameMutation(res.Value.Frame, res.Value.NextSelection, pushUndo: true, recomputeWeapons: wasPoint);
    }

    private void NudgeSelectedTarget(int dx, int dy)
    {
        Lf2Frame? f = _session.GetFrame(ListFrames.SelectedIndex);
        EditTargetRef? sel = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;
        if (f == null || sel == null) return;

        Lf2Frame? updated = FrameEditSession.CreateNudgeTarget(f, sel, dx, dy);
        if (updated == null) return;

        StopPlayback();
        bool isW = sel.Kind == EditTargetKind.Point
            && sel.Index < f.Points.Count
            && string.Equals(f.Points[sel.Index].Tag, "w", StringComparison.OrdinalIgnoreCase);

        CommitFrameMutation(
            updated,
            sel,
            pushUndo: true,
            keepInspectorFocus: false,
            recomputeWeapons: isW,
            refreshOnion: sel.Kind == EditTargetKind.Center);
    }

    private void BtnUndo_Click(object sender, RoutedEventArgs e) => PerformUndo();
    private void BtnRedo_Click(object sender, RoutedEventArgs e) => PerformRedo();

    private void PerformUndo()
    {
        if (!_session.CanUndo) return;
        CloseAllPopups();
        StopPlayback();
        int curFrameIdx = Math.Clamp(ListFrames.SelectedIndex, 0, Math.Max(0, (_session.Document?.Frames.Count ?? 1) - 1));
        EditTargetRef? curSel = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;

        if (!_session.Undo(out string? err))
        {
            SetStatusError(err ?? "復原失敗。");
            return;
        }

        int clampedIdx = Math.Clamp(curFrameIdx, 0, Math.Max(0, (_session.Document?.Frames.Count ?? 1) - 1));
        PopulateFrameList(clampedIdx);
        UpdateSessionUiState();
        RefreshEditTargetList(curSel);
        RenderCurrentFrame();
        SetStatusSuccess("已復原上一步操作。");
    }

    private void PerformRedo()
    {
        if (!_session.CanRedo) return;
        CloseAllPopups();
        StopPlayback();
        int curFrameIdx = Math.Clamp(ListFrames.SelectedIndex, 0, Math.Max(0, (_session.Document?.Frames.Count ?? 1) - 1));
        EditTargetRef? curSel = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;

        if (!_session.Redo(out string? err))
        {
            SetStatusError(err ?? "重做失敗。");
            return;
        }

        int clampedIdx = Math.Clamp(curFrameIdx, 0, Math.Max(0, (_session.Document?.Frames.Count ?? 1) - 1));
        PopulateFrameList(clampedIdx);
        UpdateSessionUiState();
        RefreshEditTargetList(curSel);
        RenderCurrentFrame();
        SetStatusSuccess("已重做上一步操作。");
    }

    private void CommitFrameMutation(
        Lf2Frame updatedFrame,
        EditTargetRef selectTarget,
        bool pushUndo,
        bool keepInspectorFocus = false,
        bool recomputeWeapons = false,
        bool reloadMainSprite = false,
        bool refreshOnion = false)
    {
        if (!_session.CommitFrameMutation(updatedFrame, pushUndo, out string? error))
        {
            SetStatusError(error ?? "局部更新失敗。");
            return;
        }

        UpdateSessionUiState();

        if (!keepInspectorFocus)
        {
            RefreshEditTargetList(selectTarget);
        }
        else
        {
            UpdateTargetItemText(selectTarget, updatedFrame);
            if (selectTarget.Kind == EditTargetKind.Point)
            {
                LoadSelectedTargetIntoInspector();
            }
        }

        if (reloadMainSprite)
        {
            RenderCurrentFrame();
            return;
        }

        Lf2Frame? parsedUpdated = _session.GetFrame(ListFrames.SelectedIndex) ?? updatedFrame;
        _stage.UpdateFrameAndSelection(parsedUpdated, selectTarget);

        if (refreshOnion)
        {
            RefreshOnionSkinOnly();
        }

        if (recomputeWeapons)
        {
            RefreshExternalWeaponOverlay(parsedUpdated);
        }
    }

    private void UpdateTargetItemText(EditTargetRef target, Lf2Frame f)
    {
        if (ListEditTargets.ItemsSource is not List<EditTargetItem> items) return;
        int listIdx = items.FindIndex(x => x.Target == target);
        if (listIdx < 0) return;

        string newLabel = FormatTargetLabel(f, target);
        _suppressEditorList = true;
        items[listIdx] = items[listIdx] with { Label = newLabel };
        ListEditTargets.Items.Refresh();
        ListEditTargets.SelectedIndex = listIdx;
        _suppressEditorList = false;

        if (target.Kind is EditTargetKind.Center or EditTargetKind.Frame)
        {
            int frameItemIdx = items.FindIndex(x => x.Target.Kind == EditTargetKind.Frame);
            if (frameItemIdx >= 0 && frameItemIdx != listIdx)
            {
                _suppressEditorList = true;
                items[frameItemIdx] = items[frameItemIdx] with { Label = FormatTargetLabel(f, items[frameItemIdx].Target) };
                ListEditTargets.Items.Refresh();
                ListEditTargets.SelectedIndex = listIdx;
                _suppressEditorList = false;
            }
        }
    }

    // === 存檔與開輸出夾 ===

    private void BtnSaveTxt_Click(object sender, RoutedEventArgs e) => SaveTxt();

    private void SaveTxt()
    {
        Focus();
        if (_session.CurrentRawText == null)
        {
            SetStatusError("尚未載入任何角色設定檔。");
            return;
        }

        if (_session.LoadedTxtPath == null)
        {
            SaveTxtAs();
            return;
        }

        if (!_session.Save(out string? err))
        {
            SetStatusError(err ?? "儲存失敗。");
            return;
        }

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
        if (_session.CurrentRawText == null)
        {
            SetStatusError("尚未載入任何角色設定檔。");
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = "另存修改後的設定檔 (.txt)",
            Filter = "LF2 文字設定檔 (*.txt)|*.txt|所有檔案 (*.*)|*.*",
            FileName = _session.LoadedTxtPath != null ? Path.GetFileName(_session.LoadedTxtPath) : "edited.txt",
            InitialDirectory = _session.LoadedTxtPath != null ? Path.GetDirectoryName(_session.LoadedTxtPath) : null
        };

        if (dlg.ShowDialog() == true)
        {
            if (!_session.SaveAs(dlg.FileName, out string? err))
            {
                SetStatusError(err ?? "另存失敗。");
                return;
            }

            _lastSavedTxtPath = dlg.FileName;
            BtnOpenOutputFolder.IsEnabled = true;
            UpdateSessionUiState();
            SaveFeedbackHelper.ShowSavedFeedback(BtnSaveAsTxt);
            SetStatusSuccess($"已另存至：{dlg.FileName}");
        }
    }

    private void BtnOpenOutputFolder_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastSavedTxtPath) ||
            !SaveFeedbackHelper.OpenOutputLocation(_lastSavedTxtPath, selectFile: true))
        {
            SetStatusError("找不到最近一次儲存的檔案位置。");
        }
    }

    // === 視角與舞台渲染 ===

    private void BtnFitAll_Click(object sender, RoutedEventArgs e) => _stage.FitView(includeOverlayBounds: true);

    private string? RenderCurrentFrame()
    {
        Lf2ParsedDocument? doc = _session.Document;
        int curIdx = ListFrames.SelectedIndex;
        Lf2Frame? frame = _session.GetFrame(curIdx);

        if (doc == null || frame == null)
        {
            _stage.Clear();
            return null;
        }

        TxtJumpId.Text = frame.Id.ToString(CultureInfo.InvariantCulture);

        CroppedSpriteResult? crop = _spriteService.CropFrame(
            doc.Header,
            frame.Pic,
            _session.SpriteRootDir,
            out string? imgWarning);

        int hostW;
        int hostH;
        double drawScale;
        BitmapImage? mainBitmap = null;

        if (crop != null)
        {
            hostW = crop.PixelWidth;
            hostH = crop.PixelHeight;
            drawScale = crop.Scale;
            mainBitmap = ImageLoadHelper.LoadFromBytes(crop.PngBytes);
        }
        else
        {
            Lf2SpriteSheetDef? sheet = doc.Header.Sheets.FirstOrDefault(s => frame.Pic >= s.StartPic && frame.Pic <= s.EndPic);
            int fallbackW = sheet?.CellW ?? (doc.Format == Lf2DataFormat.Remastered ? 90 : 79);
            int fallbackH = sheet?.CellH ?? (doc.Format == Lf2DataFormat.Remastered ? 90 : 79);
            int fallbackScale = Math.Max(1, doc.Header.Resized);

            hostW = fallbackW * fallbackScale;
            hostH = fallbackH * fallbackScale;
            drawScale = fallbackScale;
        }

        _currentDrawScale = drawScale;
        SyncStageLayerFlags();

        var (onionBmp, onionFrame, onionScale, onionW, onionH) = ResolveOnionData(curIdx);
        IReadOnlyList<StageExternalSprite> externalSprites = BuildWeaponSprites(frame, drawScale, imgWarning == null);
        EditTargetRef? selectedTarget = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;

        _stage.SetStage(
            frame: frame,
            hostW: hostW,
            hostH: hostH,
            drawScale: drawScale,
            mainBitmap: mainBitmap,
            selectedTarget: selectedTarget,
            onionBitmap: onionBmp,
            onionFrame: onionFrame,
            onionScale: onionScale,
            onionPixelW: onionW,
            onionPixelH: onionH,
            externalSprites: externalSprites);

        return imgWarning;
    }

    private void RefreshOnionSkinOnly()
    {
        var (onionBmp, onionFrame, onionScale, onionW, onionH) = ResolveOnionData(ListFrames.SelectedIndex);
        _stage.UpdateOnionSkin(onionBmp, onionFrame, onionScale, onionW, onionH);
    }

    private (BitmapImage? Bitmap, Lf2Frame? Frame, double Scale, int PixelW, int PixelH) ResolveOnionData(int curIdx)
    {
        if (ChkOnionSkin.IsChecked != true || _session.Document == null || curIdx <= 0)
            return (null, null, 1.0, 0, 0);

        Lf2Frame? prev = _session.GetFrame(curIdx - 1);
        if (prev == null) return (null, null, 1.0, 0, 0);

        CroppedSpriteResult? crop = _spriteService.CropFrame(
            _session.Document.Header,
            prev.Pic,
            _session.SpriteRootDir,
            out _);

        if (crop == null) return (null, null, 1.0, 0, 0);

        return (ImageLoadHelper.LoadFromBytes(crop.PngBytes), prev, crop.Scale, crop.PixelWidth, crop.PixelHeight);
    }

    private void RefreshExternalWeaponOverlay(Lf2Frame? overrideFrame = null)
    {
        Lf2Frame? frame = overrideFrame ?? _session.GetFrame(ListFrames.SelectedIndex);
        if (frame == null)
        {
            _stage.ClearExternalOverlays();
            return;
        }

        IReadOnlyList<StageExternalSprite> sprites = BuildWeaponSprites(frame, _currentDrawScale, updateStatusWhenReady: true);
        _stage.SetExternalOverlays(sprites);
    }

    private IReadOnlyList<StageExternalSprite> BuildWeaponSprites(
        Lf2Frame frame,
        double hostDrawScale,
        bool updateStatusWhenReady)
    {
        if (_sampleWeaponAsset == null || ChkShowSampleWeapon.IsChecked != true)
            return Array.Empty<StageExternalSprite>();

        bool isPlaying = _playTimer != null && _playTimer.IsEnabled;
        bool canReportStatus = updateStatusWhenReady && !_stage.IsDragging && !isPlaying;

        bool autoFilter = ChkFilterWeaponByAction.IsChecked == true;
        if (autoFilter &&
            !ExternalOverlayAssetService.IsWeaponCompatibleWithFrame(_sampleWeaponAsset.DetectedCategory, frame, out string? skipReason))
        {
            if (canReportStatus && !string.IsNullOrEmpty(skipReason))
            {
                SetStatusWarning(skipReason);
            }
            return Array.Empty<StageExternalSprite>();
        }

        List<Lf2Point> wpoints = frame.Points
            .Where(p => string.Equals(p.Tag, "w", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (wpoints.Count == 0)
            return Array.Empty<StageExternalSprite>();

        var sprites = new List<StageExternalSprite>(wpoints.Count);
        var notes = new List<string>();
        string? firstWarning = null;

        foreach (Lf2Point wp in wpoints)
        {
            OverlaySpritePlacement? placement = _overlayAssetService.ResolveWeaponPlacement(
                _sampleWeaponAsset,
                wp,
                hostDrawScale,
                out string? warning);

            if (placement == null)
            {
                if (!string.IsNullOrEmpty(warning))
                {
                    firstWarning ??= warning;
                }
                continue;
            }

            var key = (_sampleWeaponAsset.TxtPath, _sampleWeaponAsset.SpriteRootDir, placement.TargetFrameId);
            if (!_weaponBitmapCache.TryGetValue(key, out BitmapImage? bmp))
            {
                bmp = ImageLoadHelper.LoadFromBytes(placement.PngBytes);
                _weaponBitmapCache[key] = bmp;
            }

            if (bmp == null) continue;

            sprites.Add(new StageExternalSprite(placement, bmp));
            notes.Add($"{placement.Summary} 遮擋={(wp.Cover ?? 0)}");
        }

        if (canReportStatus)
        {
            if (firstWarning != null)
            {
                SetStatusWarning(firstWarning);
            }
            else if (notes.Count > 0)
            {
                SetStatusSuccess($"道具疊加：{string.Join("; ", notes)}");
            }
        }

        return sprites;
    }

    private void SetStatusSuccess(string message) =>
        StatusBannerHelper.SetSuccess(StatusBanner, TxtStatus, message);

    private void SetStatusWarning(string message) =>
        StatusBannerHelper.SetWarning(StatusBanner, TxtStatus, message);

    private void SetStatusError(string message) =>
        StatusBannerHelper.SetError(StatusBanner, TxtStatus, message);
}