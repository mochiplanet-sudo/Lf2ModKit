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
    private const string MultiValueMarker = "(多值)";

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

    private readonly Lf2SpriteSheetService _spriteService = new();
    private readonly ExternalOverlayAssetService _overlayAssetService = new();
    private readonly FrameEditSession _session = new();
    private readonly FrameStageController _stage;

    private readonly Dictionary<(string TxtPath, string? RootDir, int FrameId), BitmapImage?> _weaponBitmapCache = new();
    private readonly Dictionary<int, SheetPreviewGroup> _sheetPickerCache = new();
    private readonly Dictionary<TextBox, string> _loadedFieldSnapshots = new();
    private readonly List<WeaponCatalogItem> _weaponCatalog = new();
    private readonly List<FrameClipboardItem> _frameClipboard = new();
    private readonly Stack<int> _navHistory = new();

    private ExternalOverlayAsset? _sampleWeaponAsset;
    private string? _lastScannedWeaponDir;
    private string? _lastSavedTxtPath;
    private double _currentDrawScale = 1.0;
    private int _loadedWpointCoverSnapshot = -2;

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

        int? prevFrameId = _session.GetFrame(GetPrimarySelectedFrameIndex())?.Id;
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

    // === 影格清單多選與選取狀態保留 ===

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
        var entries = _session.Document.Frames
            .Select(f => new FrameListEntry(f.Id, FormatFrameListText(f)))
            .ToList();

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

    private static string FormatFrameListText(Lf2Frame f) =>
        $"{f.Id,3} {f.DisplayName} (p:{f.Pic})";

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
                Lf2Frame f = _session.Document.Frames[idx];
                entries[idx] = new FrameListEntry(f.Id, FormatFrameListText(f));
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

        BtnCopyFrames.IsEnabled = hasDoc;
        BtnCutFrames.IsEnabled = hasDoc && effectiveCount < totalFrames;
        BtnPasteFrames.IsEnabled = _session.Document != null && _frameClipboard.Count > 0;
        BtnDeleteFrames.IsEnabled = hasDoc && effectiveCount < totalFrames;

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

    // === 影格清單 複製 / 剪下 / 貼上 / 刪除 ===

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

        PopulateFrameList(pastedIndices, pastedIndices[0]);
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
            Lf2Frame? cur = _session.GetFrame(GetPrimarySelectedFrameIndex());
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
        int cur = Math.Max(0, GetPrimarySelectedFrameIndex());
        int next = (cur + delta + count) % count;
        NavigateToFrameIndex(next, pushHistory: false);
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
        int curIdx = GetPrimarySelectedFrameIndex();
        Lf2Frame? cur = _session.GetFrame(curIdx);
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
            int curIdx = GetPrimarySelectedFrameIndex();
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
        int curIdx = Math.Max(0, GetPrimarySelectedFrameIndex());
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
            if (startIdx != curIdx || ListFrames.SelectedItems.Count > 1)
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
        else if (ListFrames.SelectedItems.Count > 1)
        {
            _isProgrammaticNav = true;
            try
            {
                ListFrames.SelectedIndex = curIdx;
                ListFrames.ScrollIntoView(ListFrames.SelectedItem);
            }
            finally
            {
                _isProgrammaticNav = false;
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
        Lf2Frame? f = _session.GetFrame(GetPrimarySelectedFrameIndex());
        return f == null ? 1 : Math.Max(1, f.Wait + 1);
    }

    private void OnPlayTick()
    {
        int curIdx = GetPrimarySelectedFrameIndex();
        if (_session.Document == null || curIdx < 0)
        {
            StopPlayback();
            return;
        }

        _playTickCountdown--;
        if (_playTickCountdown > 0) return;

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

    // === 畫布事件轉接（支援多選同步覆寫與差異確認） ===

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
        int primaryIdx = GetPrimarySelectedFrameIndex();
        _session.SetPreviewFrame(primaryIdx, updatedFrame);

        LoadSelectedTargetIntoInspector(overridePrimaryFrame: updatedFrame);
        UpdateTargetItemText(target, updatedFrame);
        if (isWpoint)
        {
            RefreshExternalWeaponOverlay(updatedFrame);
        }
    }

    private void OnStageDragCommitted(Lf2Frame finalFrame, EditTargetRef target)
    {
        var selectedFrames = GetSelectedFrames(out var indices, out int primaryIdx);
        bool isWpoint = target.Kind == EditTargetKind.Point &&
            target.Index < finalFrame.Points.Count &&
            string.Equals(finalFrame.Points[target.Index].Tag, "w", StringComparison.OrdinalIgnoreCase);

        if (indices.Count <= 1)
        {
            CommitSingleFrameMutation(finalFrame, target, pushUndo: false, keepInspectorFocus: false);
            return;
        }

        string? preDragRaw = _session.PeekUndoSnapshot();
        if (preDragRaw != null)
        {
            Lf2ParsedDocument preDoc = Lf2DataParser.Parse(preDragRaw);
            var origFrames = indices
                .Where(i => i >= 0 && i < preDoc.Frames.Count)
                .Select(i => preDoc.Frames[i])
                .ToList();
            Lf2Frame? origPrimary = (primaryIdx >= 0 && primaryIdx < preDoc.Frames.Count)
                ? preDoc.Frames[primaryIdx]
                : null;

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
            CommitMultiFrameChanges(
                updatedFrames,
                indices,
                primaryIdx,
                target,
                pushUndo: false,
                refreshCanvas: target.Kind == EditTargetKind.Center,
                refreshWeapons: isWpoint);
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
            {
                _stage.RedrawVectorOverlay();
                return;
            }
        }

        EditTargetRef? newTarget = null;
        var updated = new List<Lf2Frame>(frames.Count);
        for (int i = 0; i < frames.Count; i++)
        {
            Lf2Frame f = frames[i];
            if (isBdy)
            {
                var bdys = f.Bodies.ToList();
                bdys.Add(new Lf2Box(Kind: 0, X: x, Y: y, W: w, H: h));
                updated.Add(f with { Bodies = bdys });
                if (indices[i] == primaryIdx)
                    newTarget = new EditTargetRef(EditTargetKind.Body, bdys.Count - 1);
            }
            else
            {
                var itrs = f.Itrs.ToList();
                itrs.Add(new Lf2Box(Kind: 0, X: x, Y: y, W: w, H: h, Dvx: 5, Fall: 20, Bdefend: 16, Injury: 20));
                updated.Add(f with { Itrs = itrs });
                if (indices[i] == primaryIdx)
                    newTarget = new EditTargetRef(EditTargetKind.Itr, itrs.Count - 1);
            }
        }

        CommitMultiFrameChanges(
            updated,
            indices,
            primaryIdx,
            newTarget ?? new EditTargetRef(EditTargetKind.Frame, 0),
            pushUndo: true,
            refreshCanvas: false);
    }

    // === 目標清單與多選混合值 Context Inspector ===

    private void RefreshEditTargetList(EditTargetRef? preserveTarget = null)
    {
        if (!_isInitialized) return;

        _suppressEditorList = true;
        var items = new List<EditTargetItem>();
        Lf2Frame? f = _session.GetFrame(GetPrimarySelectedFrameIndex());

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

        Lf2Frame? f = _session.GetFrame(GetPrimarySelectedFrameIndex());
        if (f != null)
        {
            EditTargetRef? sel = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;
            _stage.UpdateFrameAndSelection(f, sel);
        }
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
        _loadedWpointCoverSnapshot = -2;

        PanelFrameProps.Visibility = Visibility.Collapsed;
        PanelCenterProps.Visibility = Visibility.Collapsed;
        PanelBoxProps.Visibility = Visibility.Collapsed;
        PanelItrExtraProps.Visibility = Visibility.Collapsed;
        PanelPointProps.Visibility = Visibility.Collapsed;
        PanelWpointExtra.Visibility = Visibility.Collapsed;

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
                    SetFieldText(TxtFrameWait, CommonOrMulti(selectedFrames, x => x.Wait.ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtFrameNext, CommonOrMulti(selectedFrames, x => x.Next.ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtFrameDvx, CommonOrMulti(selectedFrames, x => x.Dvx.ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtFrameDvy, CommonOrMulti(selectedFrames, x => x.Dvy.ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtFrameDvz, CommonOrMulti(selectedFrames, x => x.Dvz.ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtFrameMp, CommonOrMulti(selectedFrames, x => x.Mp.ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtFrameCx, CommonOrMulti(selectedFrames, x => x.CenterX.ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtFrameCy, CommonOrMulti(selectedFrames, x => x.CenterY.ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtFrameSound, CommonOrMulti(selectedFrames, x => x.Sound ?? string.Empty));
                    break;

                case EditTargetKind.Center:
                    PanelCenterProps.Visibility = Visibility.Visible;
                    SetFieldText(TxtCenterX, CommonOrMulti(selectedFrames, x => x.CenterX.ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtCenterY, CommonOrMulti(selectedFrames, x => x.CenterY.ToString(CultureInfo.InvariantCulture)));
                    break;

                case EditTargetKind.Body when target.Index < f.Bodies.Count:
                {
                    var boxes = selectedFrames
                        .Where(x => target.Index < x.Bodies.Count)
                        .Select(x => x.Bodies[target.Index])
                        .ToList();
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
                    var boxes = selectedFrames
                        .Where(x => target.Index < x.Itrs.Count)
                        .Select(x => x.Itrs[target.Index])
                        .ToList();
                    canDupOrMirror = canDelete = true;
                    PanelBoxProps.Visibility = Visibility.Visible;
                    PanelItrExtraProps.Visibility = Visibility.Visible;
                    TxtBoxPanelTitle.Text = $"攻擊框 #{target.Index + 1} (itr)";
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
                    var pts = selectedFrames
                        .Where(x => target.Index < x.Points.Count &&
                                    string.Equals(x.Points[target.Index].Tag, p.Tag, StringComparison.OrdinalIgnoreCase))
                        .Select(x => x.Points[target.Index])
                        .ToList();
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

                    SetFieldText(TxtPointX, CommonOrMulti(pts, pt => FormatNum(pt.X)));
                    SetFieldText(TxtPointY, CommonOrMulti(pts, pt => FormatNum(pt.Y)));

                    PanelPointKindRow.Visibility = p.Kind.HasValue ? Visibility.Visible : Visibility.Collapsed;
                    if (p.Kind.HasValue)
                    {
                        SetFieldText(TxtPointKind, CommonOrMulti(pts, pt => (pt.Kind ?? 1).ToString(CultureInfo.InvariantCulture)));
                    }

                    if (string.Equals(p.Tag, "w", StringComparison.OrdinalIgnoreCase))
                    {
                        PanelWpointExtra.Visibility = Visibility.Visible;
                        SetFieldText(TxtWpointAct, CommonOrMulti(pts, pt => (pt.Weaponact ?? pt.SubValue ?? 0).ToString(CultureInfo.InvariantCulture)));

                        var distinctCovers = pts
                            .Select(pt => (pt.Cover ?? 0) != 0 ? 1 : 0)
                            .Distinct()
                            .ToList();

                        if (distinctCovers.Count == 1)
                        {
                            _loadedWpointCoverSnapshot = distinctCovers[0];
                            CmbWpointCover.SelectedIndex = distinctCovers[0];
                        }
                        else
                        {
                            _loadedWpointCoverSnapshot = -1;
                            CmbWpointCover.SelectedIndex = -1;
                        }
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

        int curPic = TryParseInt(TxtFramePic.Text, out int parsed)
            ? parsed
            : (_session.GetFrame(GetPrimarySelectedFrameIndex())?.Pic ?? 0);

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
        if (!string.IsNullOrEmpty(curSound) && curSound != MultiValueMarker && appRoot != null)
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

    // === Inspector 欄位增量回寫（只改有動到的欄位＋多選差異確認） ===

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
        TextBox[] allBoxes =
        [
            TxtFrameName, TxtFramePic, TxtFrameState, TxtFrameMp,
            TxtFrameWait, TxtFrameNext, TxtFrameDvx, TxtFrameDvy,
            TxtFrameCx, TxtFrameCy, TxtFrameDvz, TxtFrameSound
        ];
        var editedBoxes = allBoxes.Where(IsFieldEdited).ToList();
        if (editedBoxes.Count == 0) return;

        var selectedFrames = GetSelectedFrames(out var indices, out int primaryIdx);
        if (selectedFrames.Count == 0) return;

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

        if (selectedFrames.Count > 1 &&
            editedBoxes.Any(b => _loadedFieldSnapshots[b] == MultiValueMarker) &&
            !ConfirmMultiOverwrite($"選取的 {selectedFrames.Count} 格中，有欄位的原本數值不一致，確定要將輸入值同步覆寫至全部 {selectedFrames.Count} 格嗎？"))
        {
            RestoreEditedFields(allBoxes);
            return;
        }

        StopPlayback();
        bool nameEdited = IsFieldEdited(TxtFrameName);
        bool picEdited = IsFieldEdited(TxtFramePic);
        bool centerEdited = IsFieldEdited(TxtFrameCx) || IsFieldEdited(TxtFrameCy);

        string newRawName = string.IsNullOrWhiteSpace(TxtFrameName.Text)
            ? "-"
            : string.Join('_', TxtFrameName.Text.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        string? newSound = string.IsNullOrWhiteSpace(TxtFrameSound.Text) ? null : TxtFrameSound.Text.Trim();

        var updatedFrames = new List<Lf2Frame>(selectedFrames.Count);
        foreach (Lf2Frame f in selectedFrames)
        {
            updatedFrames.Add(f with
            {
                RawName = nameEdited ? newRawName : f.RawName,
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
                Sound = IsFieldEdited(TxtFrameSound) ? newSound : f.Sound
            });
        }

        CommitMultiFrameChanges(
            updatedFrames,
            indices,
            primaryIdx,
            new EditTargetRef(EditTargetKind.Frame, 0),
            pushUndo: true,
            refreshCanvas: picEdited || centerEdited,
            keepFocus: true,
            refreshAllListEntries: nameEdited);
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

        if (selectedFrames.Count > 1 &&
            edited.Any(b => _loadedFieldSnapshots[b] == MultiValueMarker) &&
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

        CommitMultiFrameChanges(
            updated,
            indices,
            primaryIdx,
            new EditTargetRef(EditTargetKind.Center, 0),
            pushUndo: true,
            refreshCanvas: true,
            keepFocus: true);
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
        TextBox[] allBoxes =
        [
            TxtBoxX, TxtBoxY, TxtBoxW, TxtBoxH, TxtBoxKind,
            TxtItrInjury, TxtItrFall, TxtItrBdefend, TxtItrEffect,
            TxtItrDvx, TxtItrDvy, TxtItrVrest, TxtItrArest, TxtItrZwidth
        ];
        var edited = allBoxes.Where(IsFieldEdited).ToList();
        if (edited.Count == 0) return;

        var selectedFrames = GetSelectedFrames(out var indices, out int primaryIdx);
        Lf2Frame? primary = _session.GetFrame(primaryIdx);
        EditTargetRef? target = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;
        if (primary == null || target == null || (target.Kind != EditTargetKind.Body && target.Kind != EditTargetKind.Itr))
            return;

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
                ExactX = nx,
                ExactY = ny,
                ExactW = nw,
                ExactH = nh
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

        CommitMultiFrameChanges(
            updated,
            indices,
            primaryIdx,
            target,
            pushUndo: true,
            refreshCanvas: false,
            keepFocus: true);
    }

    private void PointField_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitPointFields();
            Focus();
        }
    }

    private void PointField_Commit(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _suppressEditorFields) return;
        CommitPointFields();
    }

    private void CmbWpointCover_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || _suppressEditorFields) return;
        CommitPointFields();
    }

    private void CommitPointFields()
    {
        TextBox[] allBoxes = [TxtPointX, TxtPointY, TxtPointKind, TxtWpointAct];
        var edited = allBoxes.Where(IsFieldEdited).ToList();

        var selectedFrames = GetSelectedFrames(out var indices, out int primaryIdx);
        Lf2Frame? primary = _session.GetFrame(primaryIdx);
        EditTargetRef? target = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;
        if (primary == null || target?.Kind != EditTargetKind.Point || target.Index >= primary.Points.Count)
            return;

        Lf2Point primaryPt = primary.Points[target.Index];
        bool isW = string.Equals(primaryPt.Tag, "w", StringComparison.OrdinalIgnoreCase);
        bool coverChanged = isW &&
                            CmbWpointCover.SelectedIndex >= 0 &&
                            CmbWpointCover.SelectedIndex != _loadedWpointCoverSnapshot;

        if (edited.Count == 0 && !coverChanged) return;

        double nx = 0, ny = 0;
        int pk = 0, newWact = 0;
        if ((IsFieldEdited(TxtPointX) && !TryParseDouble(TxtPointX.Text, out nx)) ||
            (IsFieldEdited(TxtPointY) && !TryParseDouble(TxtPointY.Text, out ny)) ||
            (IsFieldEdited(TxtPointKind) && !TryParseInt(TxtPointKind.Text, out pk)) ||
            (IsFieldEdited(TxtWpointAct) && !TryParseInt(TxtWpointAct.Text, out newWact)))
        {
            RestoreEditedFields(allBoxes);
            RestoreCoverSelection();
            return;
        }

        if (IsFieldEdited(TxtWpointAct)) newWact = Math.Max(0, newWact);

        int missingCount = selectedFrames.Count(f =>
            target.Index >= f.Points.Count ||
            !string.Equals(f.Points[target.Index].Tag, primaryPt.Tag, StringComparison.OrdinalIgnoreCase));

        bool hasMultiConflict = missingCount > 0 ||
                                edited.Any(b => _loadedFieldSnapshots[b] == MultiValueMarker) ||
                                (coverChanged && _loadedWpointCoverSnapshot == -1);

        if (selectedFrames.Count > 1 && hasMultiConflict)
        {
            string warn = missingCount > 0
                ? $"選取的 {selectedFrames.Count} 格中有 {missingCount} 格原本沒有這個點位，確定要同步補寫到全部 {selectedFrames.Count} 格嗎？"
                : $"選取的 {selectedFrames.Count} 格中，該點位欄位的原本設定不一致，確定要全部同步覆寫嗎？";
            if (!ConfirmMultiOverwrite(warn))
            {
                RestoreEditedFields(allBoxes);
                RestoreCoverSelection();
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

            if (string.Equals(src.Tag, "w", StringComparison.OrdinalIgnoreCase))
            {
                int? finalWact = IsFieldEdited(TxtWpointAct)
                    ? newWact
                    : (src.Weaponact ?? src.SubValue);
                int? finalCover = coverChanged
                    ? CmbWpointCover.SelectedIndex
                    : src.Cover;

                res = res with
                {
                    SubValue = finalWact,
                    Weaponact = finalWact,
                    Cover = finalCover,
                    Label = finalWact.HasValue ? $"w:{finalWact.Value}" : "w"
                };
            }
            return res;
        }

        var updated = new List<Lf2Frame>(selectedFrames.Count);
        foreach (Lf2Frame f in selectedFrames)
        {
            var pts = f.Points.ToList();
            if (target.Index < pts.Count &&
                string.Equals(pts[target.Index].Tag, primaryPt.Tag, StringComparison.OrdinalIgnoreCase))
            {
                pts[target.Index] = ApplyPtEdits(pts[target.Index]);
            }
            else
            {
                pts.Add(ApplyPtEdits(primaryPt with { ExtraAttrs = primaryPt.ExtraAttrs?.ToList() }));
            }
            updated.Add(f with { Points = pts });
        }

        CommitMultiFrameChanges(
            updated,
            indices,
            primaryIdx,
            target,
            pushUndo: true,
            refreshCanvas: false,
            keepFocus: true,
            refreshWeapons: isW);
    }

    private void RestoreCoverSelection()
    {
        _suppressEditorFields = true;
        CmbWpointCover.SelectedIndex = _loadedWpointCoverSnapshot >= 0 ? _loadedWpointCoverSnapshot : -1;
        _suppressEditorFields = false;
    }

    private static bool TryParseInt(string raw, out int value) =>
        int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    private static bool TryParseDouble(string raw, out double value) =>
        double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    // === 元素增刪複製微調（支援多選同步覆寫與差異確認） ===

    private void BtnAddBdy_Click(object sender, RoutedEventArgs e) =>
        AddElementAcrossSelection(f => FrameEditSession.CreateAddBody(f), "受擊框", f => f.Bodies.Count, isWpoint: false);

    private void BtnAddItr_Click(object sender, RoutedEventArgs e) =>
        AddElementAcrossSelection(f => FrameEditSession.CreateAddItr(f), "攻擊框", f => f.Itrs.Count, isWpoint: false);

    private void BtnAddWpoint_Click(object sender, RoutedEventArgs e) =>
        AddElementAcrossSelection(f => FrameEditSession.CreateAddPoint(f, "w"), "持武點", f => f.Points.Count, isWpoint: true);

    private void BtnAddBpoint_Click(object sender, RoutedEventArgs e) =>
        AddElementAcrossSelection(f => FrameEditSession.CreateAddPoint(f, "bp"), "血點", f => f.Points.Count, isWpoint: false);

    private void AddElementAcrossSelection(
        Func<Lf2Frame, (Lf2Frame Frame, EditTargetRef Target)> mutator,
        string elementName,
        Func<Lf2Frame, int> countSelector,
        bool isWpoint)
    {
        var frames = GetSelectedFrames(out var indices, out int primaryIdx);
        if (frames.Count == 0) return;

        if (frames.Count > 1 &&
            frames.Select(countSelector).Distinct().Count() > 1 &&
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

        CommitMultiFrameChanges(
            updated,
            indices,
            primaryIdx,
            selTarget ?? new EditTargetRef(EditTargetKind.Frame, 0),
            pushUndo: true,
            refreshCanvas: false,
            refreshWeapons: isWpoint);
    }

    private void BtnDuplicateTarget_Click(object sender, RoutedEventArgs e) => DuplicateSelectedTarget(mirror: false);
    private void BtnMirrorTarget_Click(object sender, RoutedEventArgs e) => DuplicateSelectedTarget(mirror: true);

    private void DuplicateSelectedTarget(bool mirror)
    {
        var frames = GetSelectedFrames(out var indices, out int primaryIdx);
        Lf2Frame? primary = _session.GetFrame(primaryIdx);
        EditTargetRef? sel = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;
        if (primary == null || sel == null || frames.Count == 0) return;

        if (frames.Count > 1 &&
            HasTargetDifferences(frames, primary, sel, out string diffTitle) &&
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
        {
            CommitMultiFrameChanges(
                updated,
                indices,
                primaryIdx,
                nextTarget ?? sel,
                pushUndo: true,
                refreshCanvas: false);
            SetStatusSuccess(mirror ? "已以中心橫軸鏡像複製判定框。" : "已複製判定框。");
        }
    }

    private void BtnDeleteTarget_Click(object sender, RoutedEventArgs e) => DeleteSelectedTarget();

    private void DeleteSelectedTarget()
    {
        var frames = GetSelectedFrames(out var indices, out int primaryIdx);
        Lf2Frame? primary = _session.GetFrame(primaryIdx);
        EditTargetRef? sel = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;
        if (primary == null || sel == null || frames.Count == 0) return;

        if (frames.Count > 1 &&
            HasTargetDifferences(frames, primary, sel, out string diffTitle) &&
            !ConfirmMultiOverwrite($"選取的 {frames.Count} 格原本「{diffTitle}」位置或數量不盡相同，確定要一起刪除這個元件嗎？"))
        {
            return;
        }

        StopPlayback();
        bool wasPoint = sel.Kind == EditTargetKind.Point;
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
        {
            CommitMultiFrameChanges(
                updated,
                indices,
                primaryIdx,
                nextTarget ?? new EditTargetRef(EditTargetKind.Frame, 0),
                pushUndo: true,
                refreshCanvas: false,
                refreshWeapons: wasPoint);
        }
    }

    private void NudgeSelectedTarget(int dx, int dy)
    {
        var frames = GetSelectedFrames(out var indices, out int primaryIdx);
        Lf2Frame? primary = _session.GetFrame(primaryIdx);
        EditTargetRef? sel = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;
        if (primary == null || sel == null || frames.Count == 0) return;

        Lf2Frame? nudgedPrimary = FrameEditSession.CreateNudgeTarget(primary, sel, dx, dy);
        if (nudgedPrimary == null) return;

        if (frames.Count > 1 &&
            HasTargetDifferences(frames, primary, sel, out string diffTitle) &&
            !ConfirmMultiOverwrite($"選取的 {frames.Count} 格中，部分影格原本的「{diffTitle}」不同，確定要同步覆寫並對齊微調後的位置嗎？"))
        {
            return;
        }

        StopPlayback();
        bool isW = sel.Kind == EditTargetKind.Point &&
            sel.Index < primary.Points.Count &&
            string.Equals(primary.Points[sel.Index].Tag, "w", StringComparison.OrdinalIgnoreCase);

        var updated = frames.Select(f => ApplyTargetClone(f, nudgedPrimary, sel)).ToList();
        CommitMultiFrameChanges(
            updated,
            indices,
            primaryIdx,
            sel,
            pushUndo: true,
            refreshCanvas: sel.Kind == EditTargetKind.Center,
            refreshWeapons: isW);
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
                return frames.Any(f => target.Index >= f.Points.Count || !ArePointsEqual(f.Points[target.Index], pPt));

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

    private static bool ArePointsEqual(Lf2Point a, Lf2Point b) =>
        string.Equals(a.Tag, b.Tag, StringComparison.OrdinalIgnoreCase) &&
        Math.Abs(a.X - b.X) < 1e-9 &&
        Math.Abs(a.Y - b.Y) < 1e-9 &&
        a.Kind == b.Kind &&
        (a.Weaponact ?? a.SubValue) == (b.Weaponact ?? b.SubValue) &&
        (a.Cover ?? 0) == (b.Cover ?? 0);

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
        bool keepFocus = false,
        bool refreshWeapons = false,
        bool refreshAllListEntries = false)
    {
        if (!_session.CommitMultiFrameMutation(updatedFrames, pushUndo, out string? error))
        {
            SetStatusError(error ?? "局部更新失敗。");
            return;
        }

        if (refreshAllListEntries)
            PopulateFrameList(selectedIndices, primaryIndex);
        else
            RefreshFrameListEntries(selectedIndices);

        UpdateSessionUiState();

        if (!keepFocus)
            RefreshEditTargetList(selectTarget);
        else
            LoadSelectedTargetIntoInspector();

        if (refreshCanvas)
        {
            RenderCurrentFrame();
            return;
        }

        Lf2Frame? parsedPrimary = _session.GetFrame(primaryIndex);
        if (parsedPrimary != null)
        {
            _stage.UpdateFrameAndSelection(parsedPrimary, selectTarget);
            if (refreshWeapons)
            {
                RefreshExternalWeaponOverlay(parsedPrimary);
            }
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

    // === 復原與重做 ===

    private void BtnUndo_Click(object sender, RoutedEventArgs e) => PerformUndo();
    private void BtnRedo_Click(object sender, RoutedEventArgs e) => PerformRedo();

    private void PerformUndo()
    {
        if (!_session.CanUndo) return;
        CloseAllPopups();
        StopPlayback();

        var selected = GetSelectedFrameIndices();
        int primary = GetPrimarySelectedFrameIndex();
        EditTargetRef? curSel = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;

        if (!_session.Undo(out string? err))
        {
            SetStatusError(err ?? "復原失敗。");
            return;
        }

        PopulateFrameList(selected, primary);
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

        var selected = GetSelectedFrameIndices();
        int primary = GetPrimarySelectedFrameIndex();
        EditTargetRef? curSel = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;

        if (!_session.Redo(out string? err))
        {
            SetStatusError(err ?? "重做失敗。");
            return;
        }

        PopulateFrameList(selected, primary);
        UpdateSessionUiState();
        RefreshEditTargetList(curSel);
        RenderCurrentFrame();
        SetStatusSuccess("已重做上一步操作。");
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
        int curIdx = GetPrimarySelectedFrameIndex();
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
        var (onionBmp, onionFrame, onionScale, onionW, onionPixelH) = ResolveOnionData(GetPrimarySelectedFrameIndex());
        _stage.UpdateOnionSkin(onionBmp, onionFrame, onionScale, onionW, onionPixelH);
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
        Lf2Frame? frame = overrideFrame ?? _session.GetFrame(GetPrimarySelectedFrameIndex());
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