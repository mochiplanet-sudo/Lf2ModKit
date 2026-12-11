using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Lf2ModKit.App.Common;
using Lf2ModKit.App.Modules.CharacterEditor;
using Lf2ModKit.Core.FrameEditing;
using Lf2ModKit.Core.FrameInspector;
using Lf2ModKit.Core.WeaponEditor;
using Microsoft.Win32;
using Path = System.IO.Path;

namespace Lf2ModKit.App.Modules.WeaponEditor;

public partial class WeaponEditorView : UserControl
{
    private const string MultiValueMarker = FrameMultiEditHelper.MultiValueMarker;

    private static readonly Brush ActiveBtnBg = CreateFrozenBrush(0x3A, 0x3A, 0x46);
    private static readonly Brush ActiveBtnBorder = CreateFrozenBrush(0x56, 0x9C, 0xD6);
    private static readonly Brush BodyTitleBrush = CreateFrozenBrush(0x4F, 0xC3, 0xF7);
    private static readonly Brush ItrTitleBrush = CreateFrozenBrush(0xFF, 0x52, 0x52);
    private static readonly Brush PopupHeaderBrush = CreateFrozenBrush(0xA8, 0xA8, 0xB4);

    private static readonly Regex ManifestIdRegex = new(@"\bid:?\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ManifestTypeRegex = new(@"\btype:?\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ManifestFileRegex = new(@"\bfile:?\s*(\S+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private sealed record EditTargetItem(EditTargetRef Target, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record FrameListEntry(int Id, string Text)
    {
        public override string ToString() => Text;
    }

    private sealed class WslRowModel
    {
        public int EntryId { get; set; }
        public string Label { get; set; } = string.Empty;
        public string Injury { get; set; } = string.Empty;
        public string Fall { get; set; } = string.Empty;
        public string Bdefend { get; set; } = string.Empty;
        public string Dvx { get; set; } = string.Empty;
        public string Dvy { get; set; } = string.Empty;
        public string Vrest { get; set; } = string.Empty;
        public string Arest { get; set; } = string.Empty;
        public string Effect { get; set; } = string.Empty;
        public IReadOnlyList<KeyValuePair<string, string>>? ExtraAttrs { get; set; }
    }

    private readonly Lf2SpriteSheetService _spriteService = new();
    private readonly FrameEditSession _session = new();
    private readonly FrameStageController _stage;

    private readonly Dictionary<int, SheetPreviewGroup> _sheetPickerCache = new();
    private readonly Dictionary<TextBox, string> _loadedFieldSnapshots = new();
    private readonly List<FrameClipboardItem> _frameClipboard = new();
    private readonly Stack<int> _navHistory = new();

    private WeaponWslDocument _currentWsl = new(false, Array.Empty<WeaponWslEntry>());
    private List<WslRowModel> _wslRows = new();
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
    private bool _suppressHeaderFields;
    private bool _suppressWslGrid;
    private bool _isProgrammaticNav;

    public WeaponEditorView()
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

        _isInitialized = true;
        UpdateToolModeVisuals();
        LoadHeaderAndWslIntoInspector();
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
        if (e.Key == Key.Space) { TogglePlayback(); e.Handled = true; return; }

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
        _sheetPickerCache.Clear();
        RenderCurrentFrame();
        SetStatusSuccess("已清空道具圖檔快取並重新渲染。");
    }

    // === 開檔、拖放與道具類型辨識 ===

    private void File_PreviewDragOver(object sender, DragEventArgs e) =>
        FileDropHelper.HandleDragOver(e, allowFiles: true, allowDirectories: true);

    private void Main_PreviewDrop(object sender, DragEventArgs e)
    {
        if (!FileDropHelper.TryGetDroppedPath(e, out string path, out bool isDir, allowFiles: true, allowDirectories: true))
            return;

        e.Handled = true;
        if (!isDir)
        {
            LoadWeaponTxt(path);
        }
        else
        {
            _session.SpriteRootDir = path;
            _spriteService.ClearCache();
            _sheetPickerCache.Clear();
            string? warn = RenderCurrentFrame();
            if (warn == null) SetStatusSuccess($"已設定道具圖檔目錄：{path}");
            else SetStatusError($"已設定圖檔目錄：{path}，但目前影格{warn}。");
        }
    }

    private void BtnOpenTxt_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "選擇要編輯的道具／武器設定檔 (.txt)",
            Filter = "LF2 文字設定檔 (*.txt)|*.txt|所有檔案 (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true) LoadWeaponTxt(dlg.FileName);
    }

    private void BtnReloadTxt_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_session.LoadedTxtPath) || !File.Exists(_session.LoadedTxtPath))
        {
            SetStatusError("尚未載入可重載的道具 .txt 檔案。");
            return;
        }
        if (_session.IsDirty &&
            MessageBox.Show("目前道具有尚未儲存的變更，確定要捨棄並從硬碟重讀嗎？", "確認重載 .txt",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        int? prevId = _session.GetFrame(GetPrimarySelectedFrameIndex())?.Id;
        LoadWeaponTxt(_session.LoadedTxtPath, preserveViewState: true, targetFrameId: prevId);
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
            _sheetPickerCache.Clear();
            string? warn = RenderCurrentFrame();
            if (warn == null) SetStatusSuccess($"道具圖檔根目錄已設為：{dlg.FolderName}");
            else SetStatusError($"圖檔根目錄已設為：{dlg.FolderName}，但目前影格{warn}。");
        }
    }

    private void LoadWeaponTxt(string filePath, bool preserveViewState = false, int? targetFrameId = null)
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
        DetectWeaponTypeBadge(filePath, _session.Document);

        int selectIdx = 0;
        if (targetFrameId.HasValue)
        {
            int found = _session.FindIndexById(targetFrameId.Value);
            if (found >= 0) selectIdx = found;
        }

        PopulateFrameList(selectIdx);
        if (ListFrames.SelectedItem != null) ListFrames.ScrollIntoView(ListFrames.SelectedItem);

        UpdateSessionUiState();
        LoadHeaderAndWslIntoInspector();
        RefreshEditTargetList(new EditTargetRef(EditTargetKind.Frame, 0));

        if (!preserveViewState) Viewport.IsFitToView = true;

        string? imgWarning = RenderCurrentFrame();
        if (!preserveViewState) _stage.FitView(includeOverlayBounds: true);

        Lf2ParsedDocument doc = _session.Document;
        string fmt = doc.Format == Lf2DataFormat.Remastered ? "LF2R 新版" : "經典舊版";
        if (imgWarning != null)
            SetStatusWarning($"已載入 [{fmt}] {doc.Header.Name}（{TxtWeaponTypeBadge.Text}，共 {doc.Frames.Count} 格），但{imgWarning}。");
        else
            SetStatusSuccess($"{(preserveViewState ? "已重載" : "已載入")} [{fmt}] {doc.Header.Name}（{TxtWeaponTypeBadge.Text}，共 {doc.Frames.Count} 格）。");
    }

    private void DetectWeaponTypeBadge(string weaponTxtPath, Lf2ParsedDocument doc)
    {
        int? dataType = FindWeaponTypeInManifest(weaponTxtPath);
        if (dataType.HasValue)
        {
            TxtWeaponTypeBadge.Text = dataType.Value switch
            {
                1 => "type: 1 輕武器",
                2 => "type: 2 重物",
                4 => "type: 4 投擲",
                6 => "type: 6 飲品",
                _ => $"type: {dataType.Value}"
            };
            return;
        }

        bool isHeavy = doc.Frames.Any(f => f.State is 2000 or 2001 or 2004);
        TxtWeaponTypeBadge.Text = isHeavy ? "推測: 重物" : "推測: 輕武/投擲";
    }

    // === 影格清單與多選追蹤 ===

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
        string tag = WeaponWslService.GetWeaponStateTag(f.State);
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

    // === 導覽、跟隨 Next 與播放 ===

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
            if (idx >= 0) { NavigateToFrameIndex(idx, pushHistory: false); SetStatusSuccess($"已退回至 f{prevId}。"); return; }
        }

        Lf2Frame cur = _session.Document.Frames[curIdx];
        IReadOnlyList<IncomingFrameSource> sources = _session.FindIncomingSourcesInDocument(curIdx);
        if (sources.Count == 0) { SetStatusWarning($"f{cur.Id} [{cur.DisplayName}] 已是這組動作起點。"); return; }
        if (sources.Count == 1)
        {
            NavigateToFrameIndex(sources[0].FrameIndex, pushHistory: false);
            SetStatusSuccess($"已退回至 f{sources[0].FrameId} [{sources[0].ActionName}]。");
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
        foreach (IncomingFrameSource src in sources)
        {
            IncomingFrameSource captured = src;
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
        int curIdx = GetPrimarySelectedFrameIndex();
        Lf2Frame? cur = _session.GetFrame(curIdx);
        if (cur == null || _session.Document == null) return;
        StopPlayback();

        if (cur.Next == 999) { SetStatusWarning($"f{cur.Id} [{cur.DisplayName}] 的 next=999，已是結尾影格。"); return; }
        if (cur.Next > 0)
        {
            int nextIdx = _session.FindIndexById(cur.Next);
            if (nextIdx >= 0) { NavigateToFrameIndex(nextIdx, pushHistory: true); return; }
            SetStatusWarning($"找不到 next={cur.Next} 對應的影格。");
            return;
        }

        if (curIdx + 1 < _session.Document.Frames.Count &&
            string.Equals(_session.Document.Frames[curIdx + 1].DisplayName, cur.DisplayName, StringComparison.Ordinal))
        {
            NavigateToFrameIndex(curIdx + 1, pushHistory: true);
        }
        else
        {
            SetStatusWarning($"f{cur.Id} 的 next=0，已是該組最後一個影格。");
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

    private void BtnPlay_Click(object sender, RoutedEventArgs e) => TogglePlayback();

    private void TogglePlayback()
    {
        if (_session.Document == null || _session.Document.Frames.Count == 0) return;
        if (_playTimer != null && _playTimer.IsEnabled) { StopPlayback(); return; }

        CloseAllPopups();
        int curIdx = Math.Max(0, GetPrimarySelectedFrameIndex());
        Lf2Frame? cur = _session.GetFrame(curIdx);
        if (cur == null) return;

        int startIdx = curIdx;
        if (ChkPlaySequential.IsChecked != true)
        {
            if (cur.Next == 999)
            {
                SetStatusWarning($"f{cur.Id} [{cur.DisplayName}] 的 next=999，已是結尾影格，不播放。");
                return;
            }
            startIdx = FrameMultiEditHelper.ResolveActionStartIndex(_session, curIdx);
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
        _playAnchorStartedWith999 = anchor.Next == 999;

        _playTickCountdown = GetCurrentWaitTicks(anchor);
        BtnPlay.Content = "■ 停止";
        _playTimer.Start();
        SetStatusSuccess($"播放中：起點 f{anchor.Id} [{anchor.DisplayName}]");
    }

    private void StopPlayback()
    {
        if (_playTimer != null) _playTimer.Stop();
        if (BtnPlay != null) BtnPlay.Content = "▶ 播放";
    }

    private static int GetCurrentWaitTicks(Lf2Frame? f)
    {
        if (f == null) return 1;
        if (f.State == 1001 && f.Wait == 0) return 4;
        return Math.Max(1, f.Wait + 1);
    }

    private void OnPlayTick()
    {
        int curIdx = GetPrimarySelectedFrameIndex();
        if (_session.Document == null || curIdx < 0) { StopPlayback(); return; }

        _playTickCountdown--;
        if (_playTickCountdown > 0) return;

        Lf2Frame cur = _session.Document.Frames[curIdx];
        int total = _session.Document.Frames.Count;
        int nextIdx;

        if (ChkPlaySequential.IsChecked == true)
        {
            nextIdx = (curIdx + 1) % total;
        }
        else
        {
            int targetId = cur.Next;
            int chainIdx = (targetId > 0 && targetId < 999) ? _session.FindIndexById(targetId) : -1;

            if (chainIdx >= 0)
            {
                if (chainIdx == _playAnchorIndex) { _playUsedNextChain = false; nextIdx = _playAnchorIndex; }
                else { _playUsedNextChain = true; nextIdx = chainIdx; }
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

        NavigateToFrameIndex(nextIdx, pushHistory: false);
        _playTickCountdown = GetCurrentWaitTicks(_session.GetFrame(nextIdx));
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
    }

    private void OnStageDragCommitted(Lf2Frame finalFrame, EditTargetRef target)
    {
        var selectedFrames = GetSelectedFrames(out var indices, out int primaryIdx);
        if (indices.Count <= 1)
        {
            CommitMultiFrameChanges([finalFrame], [primaryIdx], primaryIdx, target, pushUndo: false, refreshCanvas: false);
            return;
        }

        string? preDragRaw = _session.PeekUndoSnapshot();
        if (preDragRaw != null)
        {
            Lf2ParsedDocument preDoc = Lf2DataParser.Parse(preDragRaw);
            var origFrames = indices.Where(i => i >= 0 && i < preDoc.Frames.Count).Select(i => preDoc.Frames[i]).ToList();
            Lf2Frame? origPrimary = (primaryIdx >= 0 && primaryIdx < preDoc.Frames.Count) ? preDoc.Frames[primaryIdx] : null;

            if (origPrimary != null && FrameMultiEditHelper.HasTargetDifferences(origFrames, origPrimary, target, out string diffTitle))
            {
                if (!ConfirmMultiOverwrite($"選取的 {indices.Count} 格中，部分影格原本的「{diffTitle}」位置、大小或數量不同，確定要同步覆寫嗎？"))
                {
                    _session.RollbackLastUndoSnapshot();
                    UpdateSessionUiState();
                    RefreshEditTargetList(target);
                    RenderCurrentFrame();
                    return;
                }
            }

            var updatedFrames = origFrames.Select(f => FrameMultiEditHelper.ApplyTargetClone(f, finalFrame, target)).ToList();
            CommitMultiFrameChanges(updatedFrames, indices, primaryIdx, target, pushUndo: false, refreshCanvas: true);
            return;
        }

        CommitMultiFrameChanges([finalFrame], [primaryIdx], primaryIdx, target, pushUndo: false, refreshCanvas: false);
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
            if (diffCount && !ConfirmMultiOverwrite($"選取的 {frames.Count} 格原本{(isBdy ? "受擊框" : "攻擊框")}數量不一致，確定要在全部 {frames.Count} 格都新增嗎？"))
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
                bool isOnHand = f.State is 1001 or 2001;
                itrs.Add(isOnHand
                    ? new Lf2Box(Kind: 5, X: x, Y: y, W: w, H: h, Dvx: 8, Fall: 20, Bdefend: 16, Injury: 789)
                    : new Lf2Box(Kind: 0, X: x, Y: y, W: w, H: h, Dvx: 8, Fall: 70, Bdefend: 16, Injury: 50));
                updated.Add(f with { Itrs = itrs });
                if (ReferenceEquals(f, _session.GetFrame(primaryIdx)))
                    newTarget = new EditTargetRef(EditTargetKind.Itr, itrs.Count - 1);
            }
        }

        CommitMultiFrameChanges(updated, indices, primaryIdx, newTarget ?? new EditTargetRef(EditTargetKind.Frame, 0), pushUndo: true, refreshCanvas: true);
    }

    // === 全檔頭檔設定 (<bmp>) 與 <wsl> 強度表 ===

    private void LoadHeaderAndWslIntoInspector()
    {
        _suppressHeaderFields = true;
        Lf2BmpHeader? h = _session.Document?.Header;
        TxtHeaderName.Text = h?.Name ?? string.Empty;
        TxtHeaderResized.Text = h != null ? h.Resized.ToString(CultureInfo.InvariantCulture) : string.Empty;
        TxtHeaderDefaultCx.Text = h != null ? h.DefaultCenterX.ToString(CultureInfo.InvariantCulture) : string.Empty;
        TxtHeaderDefaultCy.Text = h != null ? h.DefaultCenterY.ToString(CultureInfo.InvariantCulture) : string.Empty;
        TxtHeaderWeaponHp.Text = h?.WeaponHp?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        TxtHeaderDropHurt.Text = h?.WeaponDropHurt?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        TxtHeaderHitSound.Text = h?.WeaponHitSound ?? string.Empty;
        TxtHeaderDropSound.Text = h?.WeaponDropSound ?? string.Empty;
        TxtHeaderBrokenSound.Text = h?.WeaponBrokenSound ?? string.Empty;
        _suppressHeaderFields = false;

        _suppressWslGrid = true;
        if (_session.Document != null && _session.CurrentRawText != null)
        {
            _currentWsl = WeaponWslService.ParseWsl(_session.CurrentRawText, _session.Document.Format);
            if (_currentWsl.HasWsl)
            {
                _wslRows = _currentWsl.Entries.Select(ToWslRowModel).ToList();
                GridWsl.ItemsSource = _wslRows;
                GridWsl.Visibility = Visibility.Visible;
                TxtWslHint.Text = $"共 {_wslRows.Count} 組揮砍強度（修改儲存格即生效）";
            }
            else
            {
                _wslRows = new List<WslRowModel>();
                GridWsl.ItemsSource = null;
                GridWsl.Visibility = Visibility.Collapsed;
                TxtWslHint.Text = "無 <wsl> 強度表（重物 type: 2 不適用）";
            }
        }
        else
        {
            _currentWsl = new WeaponWslDocument(false, Array.Empty<WeaponWslEntry>());
            _wslRows = new List<WslRowModel>();
            GridWsl.ItemsSource = null;
            GridWsl.Visibility = Visibility.Collapsed;
            TxtWslHint.Text = "未載入檔案";
        }
        _suppressWslGrid = false;
    }

    private static WslRowModel ToWslRowModel(WeaponWslEntry e) => new()
    {
        EntryId = e.EntryId,
        Label = e.Label,
        Injury = e.Injury?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
        Fall = e.Fall?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
        Bdefend = e.Bdefend?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
        Dvx = e.Dvx?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
        Dvy = e.Dvy?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
        Vrest = e.Vrest?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
        Arest = e.Arest?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
        Effect = e.Effect?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
        ExtraAttrs = e.ExtraAttrs
    };

    private void GridWsl_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (_suppressWslGrid || e.EditAction != DataGridEditAction.Commit) return;
        Dispatcher.BeginInvoke(new Action(CommitWslGridChanges), DispatcherPriority.Background);
    }

    private void CommitWslGridChanges()
    {
        if (_suppressWslGrid || _session.Document == null || _session.CurrentRawText == null || !_currentWsl.HasWsl)
            return;

        var newEntries = new List<WeaponWslEntry>(_wslRows.Count);
        foreach (WslRowModel row in _wslRows)
        {
            int? inj = ParseNullableInt(row.Injury, out bool ok1);
            int? fall = ParseNullableInt(row.Fall, out bool ok2);
            int? bdef = ParseNullableInt(row.Bdefend, out bool ok3);
            int? dvx = ParseNullableInt(row.Dvx, out bool ok4);
            int? dvy = ParseNullableInt(row.Dvy, out bool ok5);
            int? vrest = ParseNullableInt(row.Vrest, out bool ok6);
            int? arest = ParseNullableInt(row.Arest, out bool ok7);
            int? eff = ParseNullableInt(row.Effect, out bool ok8);

            if (!ok1 || !ok2 || !ok3 || !ok4 || !ok5 || !ok6 || !ok7 || !ok8)
            {
                SetStatusWarning("<wsl> 欄位必須為整數（或留空）。");
                LoadHeaderAndWslIntoInspector();
                return;
            }

            string label = string.IsNullOrWhiteSpace(row.Label)
                ? $"act{row.EntryId}"
                : string.Join('_', row.Label.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

            newEntries.Add(new WeaponWslEntry(
                EntryId: row.EntryId,
                Label: label,
                Dvx: dvx, Dvy: dvy, Fall: fall, Arest: arest, Vrest: vrest, Bdefend: bdef, Injury: inj, Effect: eff,
                ExtraAttrs: row.ExtraAttrs));
        }

        string patched = WeaponWslService.PatchWsl(_session.CurrentRawText, _session.Document, newEntries);
        if (string.Equals(patched, _session.CurrentRawText, StringComparison.Ordinal)) return;

        var selected = GetSelectedFrameIndices();
        int primary = GetPrimarySelectedFrameIndex();
        EditTargetRef? selTarget = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;

        if (!_session.CommitRawTextMutation(patched, pushUndo: true, out string? err))
        {
            SetStatusError(err ?? "更新 <wsl> 失敗。");
            LoadHeaderAndWslIntoInspector();
            return;
        }

        PopulateFrameList(selected, primary);
        UpdateSessionUiState();
        LoadHeaderAndWslIntoInspector();
        RefreshEditTargetList(selTarget);
        SetStatusSuccess("已更新 <wsl> 揮砍強度表。");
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
            LoadHeaderAndWslIntoInspector();
            return;
        }

        int? hp = ParseNullableInt(TxtHeaderWeaponHp.Text, out bool okHp);
        int? dropHurt = ParseNullableInt(TxtHeaderDropHurt.Text, out bool okDrop);
        if (!okHp || !okDrop) { LoadHeaderAndWslIntoInspector(); return; }

        resized = Math.Max(1, resized);
        string name = string.IsNullOrWhiteSpace(TxtHeaderName.Text)
            ? "Unknown"
            : string.Join('_', TxtHeaderName.Text.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        string? hitSnd = string.IsNullOrWhiteSpace(TxtHeaderHitSound.Text) ? null : TxtHeaderHitSound.Text.Trim();
        string? dropSnd = string.IsNullOrWhiteSpace(TxtHeaderDropSound.Text) ? null : TxtHeaderDropSound.Text.Trim();
        string? brkSnd = string.IsNullOrWhiteSpace(TxtHeaderBrokenSound.Text) ? null : TxtHeaderBrokenSound.Text.Trim();

        if (string.Equals(h.Name, name, StringComparison.Ordinal) &&
            h.DefaultCenterX == dcx && h.DefaultCenterY == dcy && h.Resized == resized &&
            h.WeaponHp == hp && h.WeaponDropHurt == dropHurt &&
            string.Equals(h.WeaponHitSound, hitSnd, StringComparison.Ordinal) &&
            string.Equals(h.WeaponDropSound, dropSnd, StringComparison.Ordinal) &&
            string.Equals(h.WeaponBrokenSound, brkSnd, StringComparison.Ordinal))
        {
            return;
        }

        Lf2BmpHeader updated = h with
        {
            Name = name, DefaultCenterX = dcx, DefaultCenterY = dcy, Resized = resized,
            WeaponHp = hp, WeaponDropHurt = dropHurt,
            WeaponHitSound = hitSnd, WeaponDropSound = dropSnd, WeaponBrokenSound = brkSnd
        };

        var selected = GetSelectedFrameIndices();
        int primary = GetPrimarySelectedFrameIndex();
        EditTargetRef? sel = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;

        if (!_session.CommitHeaderMutation(updated, pushUndo: true, out string? err))
        {
            SetStatusError(err ?? "頭檔更新失敗。");
            LoadHeaderAndWslIntoInspector();
            return;
        }

        PopulateFrameList(selected, primary);
        UpdateSessionUiState();
        RefreshEditTargetList(sel);
        RenderCurrentFrame();
        SetStatusSuccess("已更新道具全檔屬性。");
    }

    private void BtnBrowseHeaderHitSound_Click(object sender, RoutedEventArgs e) => BrowseHeaderSound(TxtHeaderHitSound);
    private void BtnBrowseHeaderDropSound_Click(object sender, RoutedEventArgs e) => BrowseHeaderSound(TxtHeaderDropSound);
    private void BtnBrowseHeaderBrokenSound_Click(object sender, RoutedEventArgs e) => BrowseHeaderSound(TxtHeaderBrokenSound);

    private void BrowseHeaderSound(TextBox targetBox)
    {
        if (_session.Document == null) { SetStatusWarning("請先載入道具設定檔 (.txt)。"); return; }

        var dlg = new OpenFileDialog
        {
            Title = "選擇道具頭檔音效",
            Filter = "音效檔案 (*.wav;*.mp3;*.ogg)|*.wav;*.mp3;*.ogg|所有檔案 (*.*)|*.*",
            InitialDirectory = ResolveSoundInitialDirectory(targetBox.Text)
        };
        if (dlg.ShowDialog() == true)
        {
            targetBox.Text = FormatSoundPathForDocument(dlg.FileName);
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
        "w" => $"握點 w:類{p.Kind ?? 2} ({FormatNum(p.X)}, {FormatNum(p.Y)})",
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

    private void LoadSelectedTargetIntoInspector(Lf2Frame? overridePrimaryFrame = null)
    {
        _suppressEditorFields = true;
        _loadedFieldSnapshots.Clear();

        PanelFrameProps.Visibility = Visibility.Collapsed;
        PanelCenterProps.Visibility = Visibility.Collapsed;
        PanelBoxProps.Visibility = Visibility.Collapsed;
        BannerItrKind5Hint.Visibility = Visibility.Collapsed;
        PanelItrExtraProps.Visibility = Visibility.Collapsed;
        PanelPointProps.Visibility = Visibility.Collapsed;
        PanelWpointExtra.Visibility = Visibility.Collapsed;

        var selectedFrames = GetSelectedFrames(out _, out int primaryIdx);
        Lf2Frame? f = overridePrimaryFrame ?? _session.GetFrame(primaryIdx);
        if (overridePrimaryFrame != null && selectedFrames.Count > 0) selectedFrames = [overridePrimaryFrame];

        EditTargetRef? target = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;
        bool canDupOrMirror = false;
        bool canDelete = false;

        if (f != null && target != null)
        {
            switch (target.Kind)
            {
                case EditTargetKind.Frame:
                    PanelFrameProps.Visibility = Visibility.Visible;
                    SetFieldText(TxtFrameName, FrameMultiEditHelper.CommonOrMulti(selectedFrames, x => x.RawName));
                    SetFieldText(TxtFramePic, FrameMultiEditHelper.CommonOrMulti(selectedFrames, x => x.Pic.ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtFrameState, FrameMultiEditHelper.CommonOrMulti(selectedFrames, x => x.State.ToString(CultureInfo.InvariantCulture)));
                    TxtStateHint.Text = TxtFrameState.Text == MultiValueMarker ? "多值" : WeaponWslService.DescribeWeaponState(f.State);
                    TxtStateHint.ToolTip = TxtStateHint.Text;
                    SetFieldText(TxtFrameWait, FrameMultiEditHelper.CommonOrMulti(selectedFrames, x => x.Wait.ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtFrameNext, FrameMultiEditHelper.CommonOrMulti(selectedFrames, x => x.Next.ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtFrameCx, FrameMultiEditHelper.CommonOrMulti(selectedFrames, x => x.CenterX.ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtFrameCy, FrameMultiEditHelper.CommonOrMulti(selectedFrames, x => x.CenterY.ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtFrameSound, FrameMultiEditHelper.CommonOrMulti(selectedFrames, x => x.Sound ?? string.Empty));
                    break;

                case EditTargetKind.Center:
                    PanelCenterProps.Visibility = Visibility.Visible;
                    SetFieldText(TxtCenterX, FrameMultiEditHelper.CommonOrMulti(selectedFrames, x => x.CenterX.ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtCenterY, FrameMultiEditHelper.CommonOrMulti(selectedFrames, x => x.CenterY.ToString(CultureInfo.InvariantCulture)));
                    break;

                case EditTargetKind.Body when target.Index < f.Bodies.Count:
                {
                    var boxes = selectedFrames.Where(x => target.Index < x.Bodies.Count).Select(x => x.Bodies[target.Index]).ToList();
                    canDupOrMirror = canDelete = true;
                    PanelBoxProps.Visibility = Visibility.Visible;
                    TxtBoxPanelTitle.Text = $"受擊框 #{target.Index + 1} (bdy)";
                    TxtBoxPanelTitle.Foreground = BodyTitleBrush;
                    SetFieldText(TxtBoxX, FrameMultiEditHelper.CommonOrMulti(boxes, b => FormatNum(b.ExactX ?? b.X)));
                    SetFieldText(TxtBoxY, FrameMultiEditHelper.CommonOrMulti(boxes, b => FormatNum(b.ExactY ?? b.Y)));
                    SetFieldText(TxtBoxW, FrameMultiEditHelper.CommonOrMulti(boxes, b => FormatNum(b.ExactW ?? b.W)));
                    SetFieldText(TxtBoxH, FrameMultiEditHelper.CommonOrMulti(boxes, b => FormatNum(b.ExactH ?? b.H)));
                    SetFieldText(TxtBoxKind, FrameMultiEditHelper.CommonOrMulti(boxes, b => b.Kind.ToString(CultureInfo.InvariantCulture)));
                    break;
                }

                case EditTargetKind.Itr when target.Index < f.Itrs.Count:
                {
                    var boxes = selectedFrames.Where(x => target.Index < x.Itrs.Count).Select(x => x.Itrs[target.Index]).ToList();
                    canDupOrMirror = canDelete = true;
                    PanelBoxProps.Visibility = Visibility.Visible;
                    PanelItrExtraProps.Visibility = Visibility.Visible;
                    if (f.Itrs[target.Index].Kind == 5) BannerItrKind5Hint.Visibility = Visibility.Visible;

                    TxtBoxPanelTitle.Text = $"攻擊框 #{target.Index + 1} ({WeaponWslService.DescribeWeaponItrKind(f.Itrs[target.Index].Kind)})";
                    TxtBoxPanelTitle.Foreground = ItrTitleBrush;
                    SetFieldText(TxtBoxX, FrameMultiEditHelper.CommonOrMulti(boxes, it => FormatNum(it.ExactX ?? it.X)));
                    SetFieldText(TxtBoxY, FrameMultiEditHelper.CommonOrMulti(boxes, it => FormatNum(it.ExactY ?? it.Y)));
                    SetFieldText(TxtBoxW, FrameMultiEditHelper.CommonOrMulti(boxes, it => FormatNum(it.ExactW ?? it.W)));
                    SetFieldText(TxtBoxH, FrameMultiEditHelper.CommonOrMulti(boxes, it => FormatNum(it.ExactH ?? it.H)));
                    SetFieldText(TxtBoxKind, FrameMultiEditHelper.CommonOrMulti(boxes, it => it.Kind.ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtItrInjury, FrameMultiEditHelper.CommonOrMulti(boxes, it => (it.Injury ?? 0).ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtItrFall, FrameMultiEditHelper.CommonOrMulti(boxes, it => (it.Fall ?? 0).ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtItrBdefend, FrameMultiEditHelper.CommonOrMulti(boxes, it => (it.Bdefend ?? 0).ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtItrEffect, FrameMultiEditHelper.CommonOrMulti(boxes, it => (it.Effect ?? 0).ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtItrDvx, FrameMultiEditHelper.CommonOrMulti(boxes, it => (it.Dvx ?? 0).ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtItrDvy, FrameMultiEditHelper.CommonOrMulti(boxes, it => (it.Dvy ?? 0).ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtItrVrest, FrameMultiEditHelper.CommonOrMulti(boxes, it => (it.Vrest ?? 0).ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtItrArest, FrameMultiEditHelper.CommonOrMulti(boxes, it => (it.Arest ?? 0).ToString(CultureInfo.InvariantCulture)));
                    SetFieldText(TxtItrZwidth, FrameMultiEditHelper.CommonOrMulti(boxes, it => (it.Zwidth ?? 0).ToString(CultureInfo.InvariantCulture)));
                    break;
                }

                case EditTargetKind.Point when target.Index < f.Points.Count:
                {
                    Lf2Point p = f.Points[target.Index];
                    var pts = selectedFrames.Where(x => target.Index < x.Points.Count && string.Equals(x.Points[target.Index].Tag, p.Tag, StringComparison.OrdinalIgnoreCase))
                        .Select(x => x.Points[target.Index]).ToList();
                    canDelete = true;
                    PanelPointProps.Visibility = Visibility.Visible;
                    TxtPointPanelTitle.Text = p.Tag == "w" ? "武器握點參數 (wpoint)" : $"{p.Tag} 點位參數";
                    SetFieldText(TxtPointX, FrameMultiEditHelper.CommonOrMulti(pts, pt => FormatNum(pt.X)));
                    SetFieldText(TxtPointY, FrameMultiEditHelper.CommonOrMulti(pts, pt => FormatNum(pt.Y)));
                    PanelPointKindRow.Visibility = p.Kind.HasValue ? Visibility.Visible : Visibility.Collapsed;
                    if (p.Kind.HasValue) SetFieldText(TxtPointKind, FrameMultiEditHelper.CommonOrMulti(pts, pt => (pt.Kind ?? 2).ToString(CultureInfo.InvariantCulture)));

                    if (string.Equals(p.Tag, "w", StringComparison.OrdinalIgnoreCase))
                    {
                        PanelWpointExtra.Visibility = Visibility.Visible;
                        SetFieldText(TxtWpointAct, FrameMultiEditHelper.CommonOrMulti(pts, pt => (pt.Weaponact ?? pt.SubValue)?.ToString(CultureInfo.InvariantCulture) ?? string.Empty));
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

    // === 挑圖與音效 ===

    private void BtnPickPic_Click(object sender, RoutedEventArgs e)
    {
        if (_session.Document == null || _session.Document.Header.Sheets.Count == 0)
        {
            SetStatusWarning("請先載入含圖集定義的道具設定檔 (.txt)。");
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
        if (_session.Document == null) { SetStatusWarning("請先載入道具設定檔 (.txt)。"); return; }

        var dlg = new OpenFileDialog
        {
            Title = "選擇影格音效檔案",
            Filter = "音效檔案 (*.wav;*.mp3;*.ogg)|*.wav;*.mp3;*.ogg|所有檔案 (*.*)|*.*",
            InitialDirectory = ResolveSoundInitialDirectory(TxtFrameSound.Text)
        };
        if (dlg.ShowDialog() == true)
        {
            TxtFrameSound.Text = FormatSoundPathForDocument(dlg.FileName);
            CommitFrameFields();
        }
    }

    // === Inspector 欄位增量回寫 ===

    private void FrameField_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { CommitFrameFields(); Focus(); } }
    private void FrameField_Commit(object sender, RoutedEventArgs e) { if (_isInitialized && !_suppressEditorFields) CommitFrameFields(); }

    private void CommitFrameFields()
    {
        TextBox[] allBoxes = [TxtFrameName, TxtFramePic, TxtFrameState, TxtFrameWait, TxtFrameNext, TxtFrameCx, TxtFrameCy, TxtFrameSound];
        var editedBoxes = allBoxes.Where(IsFieldEdited).ToList();
        if (editedBoxes.Count == 0) return;

        var selectedFrames = GetSelectedFrames(out var indices, out int primaryIdx);
        if (selectedFrames.Count == 0) return;

        int pic = 0, state = 0, wait = 0, next = 0, cx = 0, cy = 0;
        if ((IsFieldEdited(TxtFramePic) && !TryParseInt(TxtFramePic.Text, out pic)) ||
            (IsFieldEdited(TxtFrameState) && !TryParseInt(TxtFrameState.Text, out state)) ||
            (IsFieldEdited(TxtFrameWait) && !TryParseInt(TxtFrameWait.Text, out wait)) ||
            (IsFieldEdited(TxtFrameNext) && !TryParseInt(TxtFrameNext.Text, out next)) ||
            (IsFieldEdited(TxtFrameCx) && !TryParseInt(TxtFrameCx.Text, out cx)) ||
            (IsFieldEdited(TxtFrameCy) && !TryParseInt(TxtFrameCy.Text, out cy)))
        {
            RestoreEditedFields(allBoxes);
            return;
        }

        if (selectedFrames.Count > 1 && editedBoxes.Any(b => _loadedFieldSnapshots[b] == MultiValueMarker) &&
            !ConfirmMultiOverwrite($"選取的 {selectedFrames.Count} 格中，有欄位的原本數值不一致，確定要將輸入值同步覆寫至全部 {selectedFrames.Count} 格嗎？"))
        {
            RestoreEditedFields(allBoxes);
            return;
        }

        StopPlayback();
        bool picEdited = IsFieldEdited(TxtFramePic);
        bool centerEdited = IsFieldEdited(TxtFrameCx) || IsFieldEdited(TxtFrameCy);
        string newRawName = string.IsNullOrWhiteSpace(TxtFrameName.Text)
            ? "-"
            : string.Join('_', TxtFrameName.Text.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        string? newSound = string.IsNullOrWhiteSpace(TxtFrameSound.Text) ? null : TxtFrameSound.Text.Trim();

        var updated = selectedFrames.Select(f => f with
        {
            RawName = IsFieldEdited(TxtFrameName) ? newRawName : f.RawName,
            Pic = picEdited ? Math.Max(0, pic) : f.Pic,
            State = IsFieldEdited(TxtFrameState) ? state : f.State,
            Wait = IsFieldEdited(TxtFrameWait) ? Math.Max(0, wait) : f.Wait,
            Next = IsFieldEdited(TxtFrameNext) ? next : f.Next,
            CenterX = IsFieldEdited(TxtFrameCx) ? cx : f.CenterX,
            CenterY = IsFieldEdited(TxtFrameCy) ? cy : f.CenterY,
            Sound = IsFieldEdited(TxtFrameSound) ? newSound : f.Sound
        }).ToList();

        CommitMultiFrameChanges(updated, indices, primaryIdx, new EditTargetRef(EditTargetKind.Frame, 0),
            pushUndo: true, refreshCanvas: picEdited || centerEdited, keepFocus: true);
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
            if (!ConfirmMultiOverwrite(warn)) { RestoreEditedFields(allBoxes); return; }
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
        TextBox[] allBoxes = [TxtPointX, TxtPointY, TxtPointKind, TxtWpointAct];
        var edited = allBoxes.Where(IsFieldEdited).ToList();
        if (edited.Count == 0) return;

        var selectedFrames = GetSelectedFrames(out var indices, out int primaryIdx);
        Lf2Frame? primary = _session.GetFrame(primaryIdx);
        EditTargetRef? target = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;
        if (primary == null || target?.Kind != EditTargetKind.Point || target.Index >= primary.Points.Count) return;

        double nx = 0, ny = 0;
        int pk = 0;
        int? newWact = null;
        if ((IsFieldEdited(TxtPointX) && !TryParseDouble(TxtPointX.Text, out nx)) ||
            (IsFieldEdited(TxtPointY) && !TryParseDouble(TxtPointY.Text, out ny)) ||
            (IsFieldEdited(TxtPointKind) && !TryParseInt(TxtPointKind.Text, out pk)))
        {
            RestoreEditedFields(allBoxes);
            return;
        }
        if (IsFieldEdited(TxtWpointAct)) { newWact = ParseNullableInt(TxtWpointAct.Text, out bool ok); if (!ok) { RestoreEditedFields(allBoxes); return; } }

        Lf2Point primaryPt = primary.Points[target.Index];
        int missingCount = selectedFrames.Count(f => target.Index >= f.Points.Count || !string.Equals(f.Points[target.Index].Tag, primaryPt.Tag, StringComparison.OrdinalIgnoreCase));
        if (selectedFrames.Count > 1 && (missingCount > 0 || edited.Any(b => _loadedFieldSnapshots[b] == MultiValueMarker)))
        {
            string warn = missingCount > 0
                ? $"選取的 {selectedFrames.Count} 格中有 {missingCount} 格原本沒有這個點位，確定要同步補寫到全部 {selectedFrames.Count} 格嗎？"
                : $"選取的 {selectedFrames.Count} 格中，該點位欄位的原本數值不一致，確定要全部同步覆寫嗎？";
            if (!ConfirmMultiOverwrite(warn)) { RestoreEditedFields(allBoxes); return; }
        }

        StopPlayback();
        bool isW = string.Equals(primaryPt.Tag, "w", StringComparison.OrdinalIgnoreCase);

        Lf2Point ApplyPtEdits(Lf2Point src)
        {
            var res = src with
            {
                X = IsFieldEdited(TxtPointX) ? nx : src.X,
                Y = IsFieldEdited(TxtPointY) ? ny : src.Y,
                Kind = IsFieldEdited(TxtPointKind) ? pk : src.Kind
            };
            if (isW)
            {
                int? finalAct = IsFieldEdited(TxtWpointAct) ? newWact : (src.Weaponact ?? src.SubValue);
                res = res with
                {
                    Weaponact = finalAct,
                    SubValue = finalAct,
                    Label = finalAct.HasValue ? $"w:{finalAct.Value}" : $"w:k{res.Kind ?? 2}"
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

    // === 增刪複製微調（多選同步與差異確認） ===

    private void BtnAddBdy_Click(object sender, RoutedEventArgs e) => AddElementAcrossSelection(FrameEditSession.CreateAddBody, "受擊框", f => f.Bodies.Count);
    private void BtnAddItr_Click(object sender, RoutedEventArgs e) => AddElementAcrossSelection(CreateAddWeaponItr, "攻擊框", f => f.Itrs.Count);
    private void BtnAddWpoint_Click(object sender, RoutedEventArgs e) => AddElementAcrossSelection(CreateAddWeaponHoldPoint, "握點", f => f.Points.Count);

    private static (Lf2Frame Frame, EditTargetRef Target) CreateAddWeaponItr(Lf2Frame f)
    {
        var itrs = f.Itrs.ToList();
        bool isOnHand = f.State is 1001 or 2001;
        itrs.Add(isOnHand
            ? new Lf2Box(Kind: 5, X: 10, Y: 10, W: 30, H: 30, Dvx: 8, Fall: 20, Bdefend: 16, Injury: 789)
            : new Lf2Box(Kind: 0, X: 10, Y: 10, W: 30, H: 30, Dvx: 8, Fall: 70, Bdefend: 16, Injury: 50));
        return (f with { Itrs = itrs }, new EditTargetRef(EditTargetKind.Itr, itrs.Count - 1));
    }

    private static (Lf2Frame Frame, EditTargetRef Target) CreateAddWeaponHoldPoint(Lf2Frame f)
    {
        var pts = f.Points.ToList();
        pts.Add(new Lf2Point(Tag: "w", X: f.CenterX, Y: f.CenterY, Kind: 2, Label: "w:k2"));
        return (f with { Points = pts }, new EditTargetRef(EditTargetKind.Point, pts.Count - 1));
    }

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

        CommitMultiFrameChanges(updated, indices, primaryIdx, selTarget ?? new EditTargetRef(EditTargetKind.Frame, 0),
            pushUndo: true, refreshCanvas: false);
    }

    private void BtnDuplicateTarget_Click(object sender, RoutedEventArgs e) => DuplicateSelectedTarget(mirror: false);
    private void BtnMirrorTarget_Click(object sender, RoutedEventArgs e) => DuplicateSelectedTarget(mirror: true);

    private void DuplicateSelectedTarget(bool mirror)
    {
        var frames = GetSelectedFrames(out var indices, out int primaryIdx);
        Lf2Frame? primary = _session.GetFrame(primaryIdx);
        EditTargetRef? sel = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;
        if (primary == null || sel == null || frames.Count == 0) return;

        if (frames.Count > 1 && FrameMultiEditHelper.HasTargetDifferences(frames, primary, sel, out string diffTitle) &&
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

        if (frames.Count > 1 && FrameMultiEditHelper.HasTargetDifferences(frames, primary, sel, out string diffTitle) &&
            !ConfirmMultiOverwrite($"選取的 {frames.Count} 格原本「{diffTitle}」位置或數量不盡相同，確定要一起刪除嗎？"))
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
            CommitMultiFrameChanges(updated, indices, primaryIdx, nextTarget ?? new EditTargetRef(EditTargetKind.Frame, 0),
                pushUndo: true, refreshCanvas: false);
    }

    private void NudgeSelectedTarget(int dx, int dy)
    {
        var frames = GetSelectedFrames(out var indices, out int primaryIdx);
        Lf2Frame? primary = _session.GetFrame(primaryIdx);
        EditTargetRef? sel = (ListEditTargets.SelectedItem as EditTargetItem)?.Target;
        if (primary == null || sel == null || frames.Count == 0) return;

        Lf2Frame? nudgedPrimary = FrameEditSession.CreateNudgeTarget(primary, sel, dx, dy);
        if (nudgedPrimary == null) return;

        if (frames.Count > 1 && FrameMultiEditHelper.HasTargetDifferences(frames, primary, sel, out string diffTitle) &&
            !ConfirmMultiOverwrite($"選取的 {frames.Count} 格中，部分影格原本的「{diffTitle}」不同，確定要同步覆寫並對齊微調後的位置嗎？"))
        {
            return;
        }

        StopPlayback();
        var updated = frames.Select(f => FrameMultiEditHelper.ApplyTargetClone(f, nudgedPrimary, sel)).ToList();
        CommitMultiFrameChanges(updated, indices, primaryIdx, sel, pushUndo: true, refreshCanvas: sel.Kind == EditTargetKind.Center);
    }

    private static bool ConfirmMultiOverwrite(string message) =>
        MessageBox.Show(message, "多選同步確認", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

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

        if (refreshCanvas) { RenderCurrentFrame(); return; }

        Lf2Frame? parsedPrimary = _session.GetFrame(primaryIndex);
        if (parsedPrimary != null) _stage.UpdateFrameAndSelection(parsedPrimary, selectTarget);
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
        LoadHeaderAndWslIntoInspector();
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
        LoadHeaderAndWslIntoInspector();
        RefreshEditTargetList(sel);
        RenderCurrentFrame();
        SetStatusSuccess("已重做上一步操作。");
    }

    private void BtnSaveTxt_Click(object sender, RoutedEventArgs e) => SaveTxt();

    private void SaveTxt()
    {
        Focus();
        if (_session.CurrentRawText == null) { SetStatusError("尚未載入道具設定檔。"); return; }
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
        if (_session.CurrentRawText == null) { SetStatusError("尚未載入道具設定檔。"); return; }

        var dlg = new SaveFileDialog
        {
            Title = "另存道具設定檔 (.txt)",
            Filter = "LF2 文字設定檔 (*.txt)|*.txt|所有檔案 (*.*)|*.*",
            FileName = _session.LoadedTxtPath != null ? Path.GetFileName(_session.LoadedTxtPath) : "weapon_edited.txt",
            InitialDirectory = _session.LoadedTxtPath != null ? Path.GetDirectoryName(_session.LoadedTxtPath) : null
        };
        if (dlg.ShowDialog() == true)
        {
            if (!_session.SaveAs(dlg.FileName, out string? err)) { SetStatusError(err ?? "另存失敗。"); return; }
            _lastSavedTxtPath = dlg.FileName;
            BtnOpenOutputFolder.IsEnabled = true;
            if (_session.Document != null) DetectWeaponTypeBadge(dlg.FileName, _session.Document);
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

        CroppedSpriteResult? crop = _spriteService.CropFrame(doc.Header, frame.Pic, _session.SpriteRootDir, out string? imgWarning);
        int hostW, hostH;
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
            int fallbackScale = Math.Max(1, doc.Header.Resized);
            hostW = (sheet?.CellW ?? (doc.Format == Lf2DataFormat.Remastered ? 55 : 48)) * fallbackScale;
            hostH = (sheet?.CellH ?? (doc.Format == Lf2DataFormat.Remastered ? 55 : 48)) * fallbackScale;
            drawScale = fallbackScale;
        }

        _currentDrawScale = drawScale;
        SyncStageLayerFlags();

        var (onionBmp, onionFrame, onionScale, onionW, onionH) = ResolveOnionData(curIdx);

        _stage.SetStage(
            frame: frame,
            hostW: hostW,
            hostH: hostH,
            drawScale: drawScale,
            mainBitmap: mainBitmap,
            selectedTarget: (ListEditTargets.SelectedItem as EditTargetItem)?.Target,
            onionBitmap: onionBmp,
            onionFrame: onionFrame,
            onionScale: onionScale,
            onionPixelW: onionW,
            onionPixelH: onionH);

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

    // === 內部小工具（音效路徑與 _data.txt 類型反查） ===

    private string? GetGameRootDirectory()
    {
        if (!string.IsNullOrWhiteSpace(_session.LoadedTxtPath))
        {
            string? dir = Path.GetDirectoryName(_session.LoadedTxtPath);
            for (int i = 0; i < 4 && !string.IsNullOrEmpty(dir); i++)
            {
                string name = Path.GetFileName(dir);
                if (name.Equals("_res_data", StringComparison.OrdinalIgnoreCase) || name.Equals("data", StringComparison.OrdinalIgnoreCase))
                    return Path.GetDirectoryName(dir) ?? dir;
                if (Directory.Exists(Path.Combine(dir, "_res_data")) || Directory.Exists(Path.Combine(dir, "mp3")))
                    return dir;
                dir = Path.GetDirectoryName(dir);
            }
            return Path.GetDirectoryName(_session.LoadedTxtPath);
        }
        return _session.SpriteRootDir;
    }

    private string? ResolveSoundInitialDirectory(string currentSound)
    {
        string? gameRoot = GetGameRootDirectory();
        if (!string.IsNullOrWhiteSpace(currentSound) && !string.IsNullOrEmpty(gameRoot))
        {
            string rel = currentSound.Trim().Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            string tryDir = Path.GetDirectoryName(Path.Combine(gameRoot, rel)) ?? gameRoot;
            if (Directory.Exists(tryDir)) return tryDir;
        }
        if (!string.IsNullOrEmpty(gameRoot))
        {
            foreach (string sub in new[] { "mp3", "sound", "data", "_res_mp3" })
            {
                string cand = Path.Combine(gameRoot, sub);
                if (Directory.Exists(cand)) return cand;
            }
            if (Directory.Exists(gameRoot)) return gameRoot;
        }
        return _session.LoadedTxtPath != null ? Path.GetDirectoryName(_session.LoadedTxtPath) : _session.SpriteRootDir;
    }

    private string FormatSoundPathForDocument(string selectedFile)
    {
        string? gameRoot = GetGameRootDirectory();
        bool isRemastered = _session.Document?.Format == Lf2DataFormat.Remastered;
        if (!string.IsNullOrEmpty(gameRoot))
        {
            string rel = Path.GetRelativePath(gameRoot, selectedFile);
            if (!rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel))
            {
                if (isRemastered)
                {
                    string unixRel = rel.Replace('\\', '/');
                    return unixRel.StartsWith("mp3/", StringComparison.OrdinalIgnoreCase)
                        ? (Path.ChangeExtension(unixRel, null) ?? unixRel).Replace('\\', '/')
                        : unixRel;
                }
                return rel.Replace('/', '\\');
            }
        }
        return Path.GetFileName(selectedFile);
    }

    private static int? FindWeaponTypeInManifest(string weaponTxtPath)
    {
        string? cur = Path.GetDirectoryName(weaponTxtPath);
        string? manifestPath = null;
        for (int depth = 0; depth < 3 && !string.IsNullOrEmpty(cur); depth++)
        {
            string p1 = Path.Combine(cur, "_res_data", "_data.txt");
            string p2 = Path.Combine(cur, "_data.txt");
            string p3 = Path.Combine(cur, "data", "data.txt");
            string p4 = Path.Combine(cur, "data.txt");
            manifestPath = File.Exists(p1) ? p1 : (File.Exists(p2) ? p2 : (File.Exists(p3) ? p3 : (File.Exists(p4) ? p4 : null)));
            if (manifestPath != null) break;
            cur = Path.GetDirectoryName(cur);
        }
        if (manifestPath == null) return null;

        string targetStem = Path.GetFileNameWithoutExtension(weaponTxtPath);
        string[] lines = File.ReadAllText(manifestPath, Encoding.UTF8).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        int? curType = null;
        string? curFile = null;

        foreach (string raw in lines)
        {
            int hash = raw.IndexOf('#');
            string clean = (hash >= 0 ? raw[..hash] : raw).Trim();
            if (string.IsNullOrEmpty(clean) || clean.StartsWith("//", StringComparison.Ordinal)) continue;

            if (clean.Equals("<object>", StringComparison.OrdinalIgnoreCase) || clean.Equals("<object", StringComparison.OrdinalIgnoreCase))
            {
                curType = null; curFile = null; continue;
            }
            if (clean.Equals("<object_end>", StringComparison.OrdinalIgnoreCase) || clean.Equals("object>", StringComparison.OrdinalIgnoreCase))
            {
                if (curType.HasValue && !string.IsNullOrEmpty(curFile) &&
                    Path.GetFileNameWithoutExtension(curFile).Equals(targetStem, StringComparison.OrdinalIgnoreCase))
                    return curType.Value;
                curType = null; curFile = null; continue;
            }

            Match tm = ManifestTypeRegex.Match(clean);
            if (tm.Success && int.TryParse(tm.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int tv))
                curType = tv;
            Match fm = ManifestFileRegex.Match(clean);
            if (fm.Success) curFile = fm.Groups[1].Value.TrimEnd('>');

            if (ManifestIdRegex.IsMatch(clean) && tm.Success && fm.Success && curType.HasValue && !string.IsNullOrEmpty(curFile))
            {
                if (Path.GetFileNameWithoutExtension(curFile).Equals(targetStem, StringComparison.OrdinalIgnoreCase))
                    return curType.Value;
                curType = null; curFile = null;
            }
        }
        return null;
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

    private void SetStatusSuccess(string message) => StatusBannerHelper.SetSuccess(StatusBanner, TxtStatus, message);
    private void SetStatusWarning(string message) => StatusBannerHelper.SetWarning(StatusBanner, TxtStatus, message);
    private void SetStatusError(string message) => StatusBannerHelper.SetError(StatusBanner, TxtStatus, message);
}