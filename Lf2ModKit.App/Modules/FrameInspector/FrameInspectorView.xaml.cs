using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using Lf2ModKit.Core.FrameInspector;
using Path = System.IO.Path;

namespace Lf2ModKit.App.Modules.FrameInspector;

public partial class FrameInspectorView : UserControl
{
    private const double MinZoom = 0.1;
    private const double MaxZoom = 16.0;
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

    private static readonly Brush SuccessBg = CreateFrozenBrush(0x1B, 0x3A, 0x24);
    private static readonly Brush SuccessFg = CreateFrozenBrush(0x81, 0xC7, 0x84);
    private static readonly Brush ErrorBg = CreateFrozenBrush(0x3E, 0x1A, 0x1E);
    private static readonly Brush ErrorFg = CreateFrozenBrush(0xFF, 0x8A, 0x80);

    private static readonly Brush ActiveBtnBg = CreateFrozenBrush(0x3A, 0x3A, 0x46);
    private static readonly Brush ActiveBtnBorder = CreateFrozenBrush(0x56, 0x9C, 0xD6);

    private static readonly Brush BorderGridBrush = CreateFrozenBrush(0x33, 0x33, 0x3D);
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

    private enum EditTargetKind { Center, Body, Itr, Point }
    private enum CanvasToolMode { SelectAndEdit, DrawNewBdy, DrawNewItr }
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

    private sealed record EditTargetItem(
        EditTargetKind Kind,
        int Index,
        string Label
    )
    {
        public override string ToString() => Label;
    }

    private sealed class SlotContext
    {
        public required string SlotTag { get; init; }
        public required TextBox TxtFilePath { get; init; }
        public required TextBox TxtJumpId { get; init; }
        public required Button BtnPlay { get; init; }
        public required ListBox ListFrames { get; init; }
        public required Border Viewport { get; init; }
        public required Grid CanvasHost { get; init; }
        public required ScaleTransform ScaleTransform { get; init; }
        public required TranslateTransform PanTransform { get; init; }
        public required TextBlock TxtZoom { get; init; }
        public required Image ImgSprite { get; init; }
        public required Canvas Overlay { get; init; }
        public required TextBlock TxtInfo { get; init; }

        public string? LoadedTxtPath { get; set; }
        public string? CurrentRawText { get; set; }
        public bool IsDirty { get; set; }
        public string? SpriteRootDir { get; set; }
        public Lf2ParsedDocument? Document { get; set; }
        public Dictionary<int, int> FrameIndexById { get; } = new();
        public bool SuppressListSelection { get; set; }

        public int CurrentHostW { get; set; } = 90;
        public int CurrentHostH { get; set; } = 90;
        public double CurrentDrawScale { get; set; } = 1.0;

        public bool IsPanning { get; set; }
        public Point LastMousePos { get; set; }

        public DispatcherTimer? PlayTimer { get; set; }
        public int PlayTickCountdown { get; set; }
        public int PlayAnchorIndex { get; set; }
        public string PlayAnchorActionName { get; set; } = "-";
        public bool PlayUsedNextChain { get; set; }
    }

    private sealed record FrameListEntry(int Id, string Text)
    {
        public override string ToString() => Text;
    }

    private readonly Lf2SpriteSheetService _spriteService = new();
    private readonly SlotContext _slotA;
    private readonly SlotContext _slotB;
    private readonly Stack<string> _undoStackA = new();

    private bool _isInitialized;
    private bool _suppressEditorList;
    private bool _suppressEditorFields;

    private CanvasToolMode _toolMode = CanvasToolMode.SelectAndEdit;
    private DragOperation _dragOp = DragOperation.None;
    private EditTargetItem? _activeDragTarget;
    private Point _dragStartLogical;
    private int _dragOrigX;
    private int _dragOrigY;
    private int _dragOrigW;
    private int _dragOrigH;
    private bool _dragSnapshotPushed;
    private Lf2Frame? _pendingDraggedFrame;

    private int _drawStartX;
    private int _drawStartY;
    private int _drawCurX;
    private int _drawCurY;

    public FrameInspectorView()
    {
        InitializeComponent();

        _slotA = new SlotContext
        {
            SlotTag = "A",
            TxtFilePath = TxtFilePathA,
            TxtJumpId = TxtJumpIdA,
            BtnPlay = BtnPlayA,
            ListFrames = ListFramesA,
            Viewport = ViewportA,
            CanvasHost = CanvasHostA,
            ScaleTransform = ScaleA,
            PanTransform = PanA,
            TxtZoom = TxtZoomA,
            ImgSprite = ImgSpriteA,
            Overlay = OverlayA,
            TxtInfo = TxtInfoA
        };

        _slotB = new SlotContext
        {
            SlotTag = "B",
            TxtFilePath = TxtFilePathB,
            TxtJumpId = TxtJumpIdB,
            BtnPlay = BtnPlayB,
            ListFrames = ListFramesB,
            Viewport = ViewportB,
            CanvasHost = CanvasHostB,
            ScaleTransform = ScaleB,
            PanTransform = PanB,
            TxtZoom = TxtZoomB,
            ImgSprite = ImgSpriteB,
            Overlay = OverlayB,
            TxtInfo = TxtInfoB
        };

        _isInitialized = true;
        UpdateCompareLayout();
        UpdateEditorLayout();
        UpdateToolModeVisuals();
    }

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

    private void EditMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        bool editing = ChkEditMode.IsChecked == true;
        if (editing)
        {
            StopPlayback(_slotA);
            SetStatusSuccess("已進入編輯模式：可拖曳框線／邊角，或切換「手拉 bdy / itr」在圖上拉新框。");
        }
        else
        {
            _toolMode = CanvasToolMode.SelectAndEdit;
            UpdateToolModeVisuals();
            _slotA.Viewport.Cursor = Cursors.Arrow;
            SetStatusSuccess("已退出編輯模式，可正常播放動畫與拖曳平移。");
        }

        UpdateEditorLayout();
        RefreshEditTargetList();
        RedrawOverlayOnly(_slotA);
    }

    private void BtnModeSelect_Click(object sender, RoutedEventArgs e)
    {
        _toolMode = CanvasToolMode.SelectAndEdit;
        UpdateToolModeVisuals();
        _slotA.Viewport.Cursor = Cursors.Arrow;
    }

    private void BtnModeDrawBdy_Click(object sender, RoutedEventArgs e)
    {
        _toolMode = CanvasToolMode.DrawNewBdy;
        UpdateToolModeVisuals();
        _slotA.Viewport.Cursor = Cursors.Cross;
        SetStatusSuccess("手拉新 bdy 模式：在預覽畫面上按住左鍵拖曳拉出矩形。");
    }

    private void BtnModeDrawItr_Click(object sender, RoutedEventArgs e)
    {
        _toolMode = CanvasToolMode.DrawNewItr;
        UpdateToolModeVisuals();
        _slotA.Viewport.Cursor = Cursors.Cross;
        SetStatusSuccess("手拉新 itr 模式：在預覽畫面上按住左鍵拖曳拉出矩形。");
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

        Button active = _toolMode switch
        {
            CanvasToolMode.DrawNewBdy => BtnModeDrawBdy,
            CanvasToolMode.DrawNewItr => BtnModeDrawItr,
            _ => BtnModeSelect
        };

        active.Background = ActiveBtnBg;
        active.BorderBrush = ActiveBtnBorder;
    }

    private void Option_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        UpdateCompareLayout();
    }

    private void OverlayOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        RedrawOverlayOnly(_slotA);
        if (ChkCompareMode.IsChecked == true)
        {
            RedrawOverlayOnly(_slotB);
        }
    }

    private void UpdateEditorLayout()
    {
        bool edit = ChkEditMode.IsChecked == true;
        ColEditorSpace.Width = edit ? new GridLength(10) : new GridLength(0);
        ColEditor.Width = edit ? new GridLength(250) : new GridLength(0);
        BorderEditor.Visibility = edit ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateCompareLayout()
    {
        bool compare = ChkCompareMode.IsChecked == true;
        ChkSyncFrameId.Visibility = compare ? Visibility.Visible : Visibility.Collapsed;
        ColSplitterSpace.Width = compare ? new GridLength(10) : new GridLength(0);
        ColSlotB.Width = compare ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        BorderSlotB.Visibility = compare ? Visibility.Visible : Visibility.Collapsed;

        if (!compare)
        {
            StopPlayback(_slotB);
        }
    }

    private void BtnReloadImages_Click(object sender, RoutedEventArgs e)
    {
        _spriteService.ClearCache();
        RenderCurrentFrame(_slotA);
        if (ChkCompareMode.IsChecked == true)
        {
            RenderCurrentFrame(_slotB);
        }
        SetStatusSuccess("已清空圖檔快取並重新渲染目前影格。");
    }

    private void Slot_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void SlotA_PreviewDrop(object sender, DragEventArgs e) => HandleDrop(_slotA, e);
    private void SlotB_PreviewDrop(object sender, DragEventArgs e) => HandleDrop(_slotB, e);

    private void HandleDrop(SlotContext slot, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0) return;

        e.Handled = true;
        string path = paths[0];
        if (File.Exists(path))
        {
            LoadTxtIntoSlot(slot, path);
        }
        else if (Directory.Exists(path))
        {
            slot.SpriteRootDir = path;
            _spriteService.ClearCache();
            string? imgWarning = RenderCurrentFrame(slot);
            if (imgWarning == null)
                SetStatusSuccess($"Slot {slot.SlotTag} 已設定圖檔根目錄：{path}");
            else
                SetStatusError($"Slot {slot.SlotTag} 已設定圖檔根目錄：{path}，但目前影格{imgWarning}，請確認資料夾層級。");
        }
    }

    private void BtnOpenTxtA_Click(object sender, RoutedEventArgs e) => BrowseTxt(_slotA);
    private void BtnOpenTxtB_Click(object sender, RoutedEventArgs e) => BrowseTxt(_slotB);

    private void BrowseTxt(SlotContext slot)
    {
        var dlg = new OpenFileDialog
        {
            Title = $"選擇 Slot {slot.SlotTag} 的 LF2 / LF2R 設定檔 (.txt)",
            Filter = "LF2 文字設定檔 (*.txt)|*.txt|所有檔案 (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true)
        {
            LoadTxtIntoSlot(slot, dlg.FileName);
        }
    }

    private void BtnReloadTxtA_Click(object sender, RoutedEventArgs e) => ReloadTxtInSlot(_slotA);
    private void BtnReloadTxtB_Click(object sender, RoutedEventArgs e) => ReloadTxtInSlot(_slotB);

    private void ReloadTxtInSlot(SlotContext slot)
    {
        if (string.IsNullOrWhiteSpace(slot.LoadedTxtPath) || !File.Exists(slot.LoadedTxtPath))
        {
            SetStatusError($"Slot {slot.SlotTag} 尚未載入可重載的 .txt 檔案。");
            return;
        }

        if (slot.IsDirty)
        {
            MessageBoxResult confirm = MessageBox.Show(
                $"Slot {slot.SlotTag} 有尚未儲存的編輯變更，重新載入將會捨棄目前修改，確定要從硬碟重讀嗎？",
                "確認重載 .txt",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (confirm != MessageBoxResult.Yes) return;
        }

        int? prevFrameId = slot.ListFrames.SelectedItem is FrameListEntry curEntry ? curEntry.Id : null;
        LoadTxtIntoSlot(slot, slot.LoadedTxtPath, preserveViewState: true, targetFrameId: prevFrameId);
    }

    private void BtnOpenRootA_Click(object sender, RoutedEventArgs e) => BrowseSpriteRoot(_slotA);
    private void BtnOpenRootB_Click(object sender, RoutedEventArgs e) => BrowseSpriteRoot(_slotB);

    private void BrowseSpriteRoot(SlotContext slot)
    {
        var dlg = new OpenFolderDialog
        {
            Title = $"選擇 Slot {slot.SlotTag} 的圖檔根目錄 (包含 sys/ 或 sprite/ 的資料夾)",
            InitialDirectory = slot.SpriteRootDir
                ?? (slot.LoadedTxtPath != null ? Path.GetDirectoryName(slot.LoadedTxtPath) : null)
        };

        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            slot.SpriteRootDir = dlg.FolderName;
            _spriteService.ClearCache();
            string? imgWarning = RenderCurrentFrame(slot);
            if (imgWarning == null)
                SetStatusSuccess($"Slot {slot.SlotTag} 圖檔根目錄已設為：{dlg.FolderName}");
            else
                SetStatusError($"Slot {slot.SlotTag} 圖檔根目錄已設為：{dlg.FolderName}，但目前影格{imgWarning}，請依路徑確認資料夾層級。");
        }
    }

    private void LoadTxtIntoSlot(
        SlotContext slot,
        string filePath,
        bool preserveViewState = false,
        int? targetFrameId = null)
    {
        StopPlayback(slot);
        try
        {
            string rawText = File.ReadAllText(filePath, Encoding.UTF8);
            Lf2ParsedDocument doc = Lf2DataParser.Parse(rawText);

            if (doc.Frames.Count == 0)
            {
                SetStatusError($"Slot {slot.SlotTag} 未解析到任何 <frame> 或 <f> 影格：{Path.GetFileName(filePath)}");
                return;
            }

            slot.LoadedTxtPath = filePath;
            slot.CurrentRawText = rawText;
            slot.IsDirty = false;
            slot.Document = doc;
            UpdateSlotFilePathDisplay(slot);

            if (slot == _slotA)
            {
                _undoStackA.Clear();
                BtnUndo.IsEnabled = false;
            }

            bool keepExistingRoot = slot.SpriteRootDir != null
                && doc.Header.Sheets.Count > 0
                && Lf2SpriteSheetService.ResolveSheetFilePath(slot.SpriteRootDir, doc.Header.Sheets[0].Path) != null;

            if (!keepExistingRoot)
            {
                slot.SpriteRootDir = _spriteService.TryAutoDetectRootDirectory(filePath, doc.Header);
            }

            slot.FrameIndexById.Clear();
            for (int idx = 0; idx < doc.Frames.Count; idx++)
            {
                slot.FrameIndexById[doc.Frames[idx].Id] = idx;
            }

            int selectIdx = 0;
            if (targetFrameId.HasValue && slot.FrameIndexById.TryGetValue(targetFrameId.Value, out int foundIdx))
            {
                selectIdx = foundIdx;
            }

            PopulateFrameList(slot, selectIdx);
            if (slot.ListFrames.SelectedItem != null)
            {
                slot.ListFrames.ScrollIntoView(slot.ListFrames.SelectedItem);
            }

            if (slot == _slotA)
            {
                RefreshEditTargetList();
            }

            string? imgWarning = RenderCurrentFrame(slot);
            if (!preserveViewState)
            {
                FitView(slot, includeOverlayBounds: false);
            }

            string fmtName = doc.Format == Lf2DataFormat.Remastered ? "LF2R 新版" : "經典舊版";
            string firstSheetPath = doc.Header.Sheets.Count > 0 ? doc.Header.Sheets[0].Path : "（無圖集定義）";

            if (preserveViewState)
            {
                int curId = doc.Frames[selectIdx].Id;
                if (imgWarning != null)
                    SetStatusError($"Slot {slot.SlotTag} 已重載 [{fmtName}] {Path.GetFileName(filePath)}（停留在 f{curId}），但{imgWarning}。");
                else
                    SetStatusSuccess($"Slot {slot.SlotTag} 已重新載入：{Path.GetFileName(filePath)}（停留在 f{curId}）。");
            }
            else if (imgWarning != null)
            {
                SetStatusError($"Slot {slot.SlotTag} 已載入 [{fmtName}] {doc.Header.Name}（共 {doc.Frames.Count} 格）。{imgWarning}，請點「圖檔根目錄...」依此路徑設定圖檔目錄。");
            }
            else
            {
                SetStatusError($"Slot {slot.SlotTag} 已載入 [{fmtName}] {doc.Header.Name}（共 {doc.Frames.Count} 格）。圖檔路徑：{firstSheetPath}，請確認是否需重設「圖檔根目錄...」（目前推測目錄：{slot.SpriteRootDir}）");
            }
        }
        catch (Exception ex)
        {
            SetStatusError($"讀取 Slot {slot.SlotTag} 失敗：{ex.Message}");
        }
    }

    private static void PopulateFrameList(SlotContext slot, int selectIndex)
    {
        if (slot.Document == null) return;
        slot.FrameIndexById.Clear();
        var entries = new List<FrameListEntry>(slot.Document.Frames.Count);
        for (int idx = 0; idx < slot.Document.Frames.Count; idx++)
        {
            Lf2Frame f = slot.Document.Frames[idx];
            slot.FrameIndexById[f.Id] = idx;
            entries.Add(new FrameListEntry(f.Id, $"{f.Id,3} {f.DisplayName} (p:{f.Pic})"));
        }

        slot.SuppressListSelection = true;
        slot.ListFrames.ItemsSource = entries;
        slot.ListFrames.SelectedIndex = Math.Clamp(selectIndex, 0, entries.Count - 1);
        slot.SuppressListSelection = false;
    }

    private static void UpdateSlotFilePathDisplay(SlotContext slot)
    {
        if (slot.LoadedTxtPath == null) return;
        slot.TxtFilePath.Text = slot.IsDirty ? $"*[已修改] {slot.LoadedTxtPath}" : slot.LoadedTxtPath;
    }

    private void ListFramesA_SelectionChanged(object sender, SelectionChangedEventArgs e) => OnFrameSelected(_slotA, _slotB);
    private void ListFramesB_SelectionChanged(object sender, SelectionChangedEventArgs e) => OnFrameSelected(_slotB, _slotA);

    private void OnFrameSelected(SlotContext activeSlot, SlotContext otherSlot)
    {
        if (!_isInitialized || activeSlot.SuppressListSelection) return;

        if (activeSlot == _slotA && ChkEditMode.IsChecked == true)
        {
            RefreshEditTargetList();
        }

        string? imgWarning = RenderCurrentFrame(activeSlot);
        if (imgWarning != null)
        {
            SetStatusError($"Slot {activeSlot.SlotTag} 目前影格{imgWarning}，請確認「圖檔根目錄...」或檔案是否齊全。");
        }

        if (ChkCompareMode.IsChecked == true &&
            ChkSyncFrameId.IsChecked == true &&
            activeSlot.ListFrames.SelectedItem is FrameListEntry entry)
        {
            SyncFrameIdToSlot(otherSlot, entry.Id);
        }
    }

    private void SyncFrameIdToSlot(SlotContext targetSlot, int frameId)
    {
        if (targetSlot.Document == null) return;
        if (!targetSlot.FrameIndexById.TryGetValue(frameId, out int idx)) return;
        if (targetSlot.ListFrames.SelectedIndex == idx) return;

        targetSlot.SuppressListSelection = true;
        targetSlot.ListFrames.SelectedIndex = idx;
        targetSlot.ListFrames.ScrollIntoView(targetSlot.ListFrames.SelectedItem);
        targetSlot.SuppressListSelection = false;

        RenderCurrentFrame(targetSlot);
    }

    private void BtnPrevA_Click(object sender, RoutedEventArgs e) => StepFrame(_slotA, -1);
    private void BtnNextA_Click(object sender, RoutedEventArgs e) => StepFrame(_slotA, +1);
    private void BtnPrevB_Click(object sender, RoutedEventArgs e) => StepFrame(_slotB, -1);
    private void BtnNextB_Click(object sender, RoutedEventArgs e) => StepFrame(_slotB, +1);

    private static void StepFrame(SlotContext slot, int delta)
    {
        if (slot.Document == null || slot.ListFrames.Items.Count == 0) return;
        int count = slot.ListFrames.Items.Count;
        int cur = slot.ListFrames.SelectedIndex;
        int next = (cur + delta + count) % count;
        slot.ListFrames.SelectedIndex = next;
        slot.ListFrames.ScrollIntoView(slot.ListFrames.SelectedItem);
    }

    private void BtnJumpA_Click(object sender, RoutedEventArgs e) => JumpToInputId(_slotA);
    private void BtnJumpB_Click(object sender, RoutedEventArgs e) => JumpToInputId(_slotB);

    private void TxtJumpIdA_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) JumpToInputId(_slotA);
    }

    private void TxtJumpIdB_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) JumpToInputId(_slotB);
    }

    private void JumpToInputId(SlotContext slot)
    {
        if (slot.Document == null) return;
        if (!int.TryParse(slot.TxtJumpId.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
        {
            SetStatusError($"Slot {slot.SlotTag} 影格編號必須為整數。");
            return;
        }

        if (!slot.FrameIndexById.TryGetValue(id, out int idx))
        {
            SetStatusError($"Slot {slot.SlotTag} 找不到 frame {id}。");
            return;
        }

        slot.ListFrames.SelectedIndex = idx;
        slot.ListFrames.ScrollIntoView(slot.ListFrames.SelectedItem);
    }

    private void BtnPlayA_Click(object sender, RoutedEventArgs e) => TogglePlayback(_slotA);
    private void BtnPlayB_Click(object sender, RoutedEventArgs e) => TogglePlayback(_slotB);

    private void TogglePlayback(SlotContext slot)
    {
        if (slot.Document == null || slot.Document.Frames.Count == 0) return;
        if (slot == _slotA && ChkEditMode.IsChecked == true)
        {
            SetStatusError("編輯模式下不可播放動畫，請先取消勾選「編輯目前影格 (Slot A)」。");
            return;
        }

        if (slot.PlayTimer != null && slot.PlayTimer.IsEnabled)
        {
            StopPlayback(slot);
            return;
        }

        if (slot.PlayTimer == null)
        {
            slot.PlayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            slot.PlayTimer.Tick += (_, _) => OnPlayTick(slot);
        }

        int curIdx = Math.Max(0, slot.ListFrames.SelectedIndex);
        Lf2Frame anchor = slot.Document.Frames[curIdx];
        slot.PlayAnchorIndex = curIdx;
        slot.PlayAnchorActionName = anchor.DisplayName;
        slot.PlayUsedNextChain = false;

        slot.PlayTickCountdown = GetCurrentWaitTicks(slot);
        slot.BtnPlay.Content = "■ 停止";
        slot.PlayTimer.Start();
        SetStatusSuccess($"Slot {slot.SlotTag} 播放中：起點 f{anchor.Id} [{anchor.DisplayName}]");
    }

    private void StopPlayback(SlotContext slot)
    {
        if (slot.PlayTimer != null)
        {
            slot.PlayTimer.Stop();
        }
        slot.BtnPlay.Content = "▶ 播放";
    }

    private static int GetCurrentWaitTicks(SlotContext slot)
    {
        if (slot.Document == null || slot.ListFrames.SelectedIndex < 0) return 1;
        Lf2Frame f = slot.Document.Frames[slot.ListFrames.SelectedIndex];
        return Math.Max(1, f.Wait + 1);
    }

    private void OnPlayTick(SlotContext slot)
    {
        if (slot.Document == null || slot.ListFrames.SelectedIndex < 0)
        {
            StopPlayback(slot);
            return;
        }

        slot.PlayTickCountdown--;
        if (slot.PlayTickCountdown > 0) return;

        int curIdx = slot.ListFrames.SelectedIndex;
        int total = slot.Document.Frames.Count;
        int nextIdx;

        if (ChkPlaySequential.IsChecked == true)
        {
            nextIdx = (curIdx + 1) % total;
        }
        else
        {
            Lf2Frame cur = slot.Document.Frames[curIdx];
            int targetId = cur.Next;

            if (targetId > 0 && targetId < 999 && slot.FrameIndexById.TryGetValue(targetId, out int chainIdx))
            {
                slot.PlayUsedNextChain = true;
                nextIdx = chainIdx;
            }
            else if (!slot.PlayUsedNextChain &&
                     curIdx + 1 < total &&
                     string.Equals(slot.Document.Frames[curIdx + 1].DisplayName, slot.PlayAnchorActionName, StringComparison.Ordinal))
            {
                nextIdx = curIdx + 1;
            }
            else
            {
                slot.PlayUsedNextChain = false;
                nextIdx = Math.Clamp(slot.PlayAnchorIndex, 0, total - 1);
            }
        }

        slot.ListFrames.SelectedIndex = nextIdx;
        slot.ListFrames.ScrollIntoView(slot.ListFrames.SelectedItem);
        slot.PlayTickCountdown = GetCurrentWaitTicks(slot);
    }

    // === 縮放、平移與 8 向拖曳／手拉新框 ===

    private void ViewportA_PreviewMouseWheel(object sender, MouseWheelEventArgs e) => HandleMouseWheel(_slotA, e);
    private void ViewportB_PreviewMouseWheel(object sender, MouseWheelEventArgs e) => HandleMouseWheel(_slotB, e);

    private static void HandleMouseWheel(SlotContext slot, MouseWheelEventArgs e)
    {
        double oldScale = slot.ScaleTransform.ScaleX;
        double factor = e.Delta > 0 ? 1.15 : (1.0 / 1.15);
        double newScale = Math.Clamp(oldScale * factor, MinZoom, MaxZoom);

        if (Math.Abs(newScale - oldScale) < 1e-6)
        {
            e.Handled = true;
            return;
        }

        Point mousePos = e.GetPosition(slot.Viewport);
        double dx = mousePos.X - (slot.Viewport.ActualWidth / 2.0);
        double dy = mousePos.Y - (slot.Viewport.ActualHeight / 2.0);

        double ratio = newScale / oldScale;
        double newPanX = dx - (dx - slot.PanTransform.X) * ratio;
        double newPanY = dy - (dy - slot.PanTransform.Y) * ratio;

        ApplyViewTransform(slot, newScale, newPanX, newPanY);
        e.Handled = true;
    }

    private void ViewportA_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ChkEditMode.IsChecked == true &&
            _slotA.Document != null &&
            _slotA.ListFrames.SelectedIndex >= 0 &&
            TryBeginCanvasDrag(_slotA, e))
        {
            return;
        }

        HandlePanMouseDown(_slotA, e);
    }

    private void ViewportB_MouseDown(object sender, MouseButtonEventArgs e) => HandlePanMouseDown(_slotB, e);

    private static void HandlePanMouseDown(SlotContext slot, MouseButtonEventArgs e)
    {
        slot.IsPanning = true;
        slot.LastMousePos = e.GetPosition(slot.Viewport);
        slot.Viewport.Cursor = Cursors.Hand;
        slot.Viewport.CaptureMouse();
        e.Handled = true;
    }

    private void ViewportA_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragOp != DragOperation.None)
        {
            ContinueCanvasDrag(_slotA, e);
            return;
        }

        if (_slotA.IsPanning)
        {
            HandlePanMouseMove(_slotA, e);
            return;
        }

        if (ChkEditMode.IsChecked == true && _slotA.Document != null && _slotA.ListFrames.SelectedIndex >= 0)
        {
            UpdateHoverCursor(_slotA, e);
        }
    }

    private void ViewportB_MouseMove(object sender, MouseEventArgs e) => HandlePanMouseMove(_slotB, e);

    private static void HandlePanMouseMove(SlotContext slot, MouseEventArgs e)
    {
        if (!slot.IsPanning) return;
        Point cur = e.GetPosition(slot.Viewport);
        Vector delta = cur - slot.LastMousePos;
        slot.LastMousePos = cur;

        slot.PanTransform.X += delta.X;
        slot.PanTransform.Y += delta.Y;
    }

    private void ViewportA_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragOp != DragOperation.None)
        {
            EndCanvasDrag(_slotA);
            return;
        }

        HandlePanMouseUp(_slotA);
    }

    private void ViewportB_MouseUp(object sender, MouseButtonEventArgs e) => HandlePanMouseUp(_slotB);

    private static void HandlePanMouseUp(SlotContext slot)
    {
        if (!slot.IsPanning) return;
        slot.IsPanning = false;
        slot.Viewport.Cursor = Cursors.Arrow;
        if (slot.Viewport.IsMouseCaptured)
        {
            slot.Viewport.ReleaseMouseCapture();
        }
    }

    private void UpdateHoverCursor(SlotContext slot, MouseEventArgs e)
    {
        if (_toolMode != CanvasToolMode.SelectAndEdit)
        {
            slot.Viewport.Cursor = Cursors.Cross;
            return;
        }

        var (op, _, _, _, _, _) = HitTestEditTarget(slot, e.GetPosition(slot.Overlay));
        slot.Viewport.Cursor = GetCursorForOperation(op);
    }

    private static Cursor GetCursorForOperation(DragOperation op) => op switch
    {
        DragOperation.ResizeLeft or DragOperation.ResizeRight => Cursors.SizeWE,
        DragOperation.ResizeTop or DragOperation.ResizeBottom => Cursors.SizeNS,
        DragOperation.ResizeTopLeft or DragOperation.ResizeBottomRight => Cursors.SizeNWSE,
        DragOperation.ResizeTopRight or DragOperation.ResizeBottomLeft => Cursors.SizeNESW,
        DragOperation.MoveCenter or DragOperation.MovePoint or DragOperation.MoveBox => Cursors.SizeAll,
        DragOperation.DrawNewBox => Cursors.Cross,
        _ => Cursors.Arrow
    };

    private (DragOperation Op, EditTargetItem? Target, int X, int Y, int W, int H) HitTestEditTarget(SlotContext slot, Point overlayPos)
    {
        if (slot.Document == null || slot.ListFrames.SelectedIndex < 0)
            return (DragOperation.None, null, 0, 0, 0, 0);

        Lf2Frame frame = slot.Document.Frames[slot.ListFrames.SelectedIndex];
        double scale = slot.CurrentDrawScale;
        double totalZoom = Math.Max(0.1, scale * slot.ScaleTransform.ScaleX);
        double tol = 8.0 / totalZoom;

        double lx = overlayPos.X / scale;
        double ly = overlayPos.Y / scale;

        if (ListEditTargets.SelectedItem is EditTargetItem curSel &&
            (curSel.Kind == EditTargetKind.Body || curSel.Kind == EditTargetKind.Itr))
        {
            Lf2Box? selBox = curSel.Kind == EditTargetKind.Body
                ? (curSel.Index < frame.Bodies.Count ? frame.Bodies[curSel.Index] : null)
                : (curSel.Index < frame.Itrs.Count ? frame.Itrs[curSel.Index] : null);

            if (selBox != null)
            {
                DragOperation edgeOp = HitTestBoxEdges(selBox, lx, ly, tol);
                if (edgeOp != DragOperation.None)
                {
                    return (edgeOp, curSel, selBox.X, selBox.Y, selBox.W, selBox.H);
                }
            }
        }

        if (ChkShowCenter.IsChecked == true &&
            Math.Abs(lx - frame.CenterX) <= tol &&
            Math.Abs(ly - frame.CenterY) <= tol)
        {
            return (DragOperation.MoveCenter, new EditTargetItem(EditTargetKind.Center, 0, string.Empty), frame.CenterX, frame.CenterY, 0, 0);
        }

        if (ChkShowPoints.IsChecked == true)
        {
            for (int p = 0; p < frame.Points.Count; p++)
            {
                Lf2Point pt = frame.Points[p];
                if (Math.Abs(lx - pt.X) <= tol && Math.Abs(ly - pt.Y) <= tol)
                {
                    return (DragOperation.MovePoint, new EditTargetItem(EditTargetKind.Point, p, string.Empty), (int)Math.Round(pt.X), (int)Math.Round(pt.Y), 0, 0);
                }
            }
        }

        if (ChkShowItr.IsChecked == true)
        {
            for (int i = frame.Itrs.Count - 1; i >= 0; i--)
            {
                Lf2Box itr = frame.Itrs[i];
                if (lx >= itr.X && lx <= itr.X + itr.W && ly >= itr.Y && ly <= itr.Y + itr.H)
                {
                    return (DragOperation.MoveBox, new EditTargetItem(EditTargetKind.Itr, i, string.Empty), itr.X, itr.Y, itr.W, itr.H);
                }
            }
        }

        if (ChkShowBdy.IsChecked == true)
        {
            for (int i = frame.Bodies.Count - 1; i >= 0; i--)
            {
                Lf2Box bdy = frame.Bodies[i];
                if (lx >= bdy.X && lx <= bdy.X + bdy.W && ly >= bdy.Y && ly <= bdy.Y + bdy.H)
                {
                    return (DragOperation.MoveBox, new EditTargetItem(EditTargetKind.Body, i, string.Empty), bdy.X, bdy.Y, bdy.W, bdy.H);
                }
            }
        }

        return (DragOperation.None, null, 0, 0, 0, 0);
    }

    private static DragOperation HitTestBoxEdges(Lf2Box box, double lx, double ly, double tol)
    {
        if (lx < box.X - tol || lx > box.X + box.W + tol || ly < box.Y - tol || ly > box.Y + box.H + tol)
            return DragOperation.None;

        double edgeTol = Math.Min(tol, Math.Max(2.0, Math.Min(box.W, box.H) * 0.35));
        bool nearL = Math.Abs(lx - box.X) <= edgeTol;
        bool nearR = Math.Abs(lx - (box.X + box.W)) <= edgeTol;
        bool nearT = Math.Abs(ly - box.Y) <= edgeTol;
        bool nearB = Math.Abs(ly - (box.Y + box.H)) <= edgeTol;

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

    private bool TryBeginCanvasDrag(SlotContext slot, MouseButtonEventArgs e)
    {
        if (slot.Document == null || slot.ListFrames.SelectedIndex < 0) return false;
        double scale = slot.CurrentDrawScale;
        Point overlayPos = e.GetPosition(slot.Overlay);
        double lx = overlayPos.X / scale;
        double ly = overlayPos.Y / scale;

        if (_toolMode == CanvasToolMode.DrawNewBdy || _toolMode == CanvasToolMode.DrawNewItr)
        {
            _dragOp = DragOperation.DrawNewBox;
            _drawStartX = (int)Math.Round(lx);
            _drawStartY = (int)Math.Round(ly);
            _drawCurX = _drawStartX;
            _drawCurY = _drawStartY;
            slot.Viewport.Cursor = Cursors.Cross;
            slot.Viewport.CaptureMouse();
            RedrawOverlayOnly(slot);
            e.Handled = true;
            return true;
        }

        var (hitOp, hitTarget, ox, oy, ow, oh) = HitTestEditTarget(slot, overlayPos);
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

        SelectEditTarget(hitTarget.Kind, hitTarget.Index);
        slot.Viewport.Cursor = GetCursorForOperation(hitOp);
        slot.Viewport.CaptureMouse();
        e.Handled = true;
        return true;
    }

    private void ContinueCanvasDrag(SlotContext slot, MouseEventArgs e)
    {
        if (_dragOp == DragOperation.None || slot.Document == null || slot.ListFrames.SelectedIndex < 0)
            return;

        double scale = slot.CurrentDrawScale;
        Point overlayPos = e.GetPosition(slot.Overlay);

        if (_dragOp == DragOperation.DrawNewBox)
        {
            int cx = (int)Math.Round(overlayPos.X / scale);
            int cy = (int)Math.Round(overlayPos.Y / scale);
            if (cx == _drawCurX && cy == _drawCurY) return;
            _drawCurX = cx;
            _drawCurY = cy;
            RedrawOverlayOnly(slot);
            return;
        }

        if (_activeDragTarget == null) return;

        int dx = (int)Math.Round((overlayPos.X / scale) - _dragStartLogical.X);
        int dy = (int)Math.Round((overlayPos.Y / scale) - _dragStartLogical.Y);

        if (!_dragSnapshotPushed && (dx != 0 || dy != 0))
        {
            PushUndoSnapshot();
            _dragSnapshotPushed = true;
        }
        if (!_dragSnapshotPushed) return;

        int curIdx = slot.ListFrames.SelectedIndex;
        Lf2Frame frame = slot.Document.Frames[curIdx];
        Lf2Frame? updated = null;

        switch (_dragOp)
        {
            case DragOperation.MoveCenter:
                updated = frame with { CenterX = _dragOrigX + dx, CenterY = _dragOrigY + dy };
                break;

            case DragOperation.MovePoint when _activeDragTarget.Index < frame.Points.Count:
                var pts = frame.Points.ToList();
                pts[_activeDragTarget.Index] = pts[_activeDragTarget.Index] with
                {
                    X = _dragOrigX + dx,
                    Y = _dragOrigY + dy
                };
                updated = frame with { Points = pts };
                break;

            case DragOperation.MoveBox when _activeDragTarget.Kind == EditTargetKind.Body && _activeDragTarget.Index < frame.Bodies.Count:
                var bdysMove = frame.Bodies.ToList();
                bdysMove[_activeDragTarget.Index] = bdysMove[_activeDragTarget.Index] with
                {
                    X = _dragOrigX + dx,
                    Y = _dragOrigY + dy
                };
                updated = frame with { Bodies = bdysMove };
                break;

            case DragOperation.MoveBox when _activeDragTarget.Kind == EditTargetKind.Itr && _activeDragTarget.Index < frame.Itrs.Count:
                var itrsMove = frame.Itrs.ToList();
                itrsMove[_activeDragTarget.Index] = itrsMove[_activeDragTarget.Index] with
                {
                    X = _dragOrigX + dx,
                    Y = _dragOrigY + dy
                };
                updated = frame with { Itrs = itrsMove };
                break;

            case DragOperation.ResizeLeft:
            case DragOperation.ResizeRight:
            case DragOperation.ResizeTop:
            case DragOperation.ResizeBottom:
            case DragOperation.ResizeTopLeft:
            case DragOperation.ResizeTopRight:
            case DragOperation.ResizeBottomLeft:
            case DragOperation.ResizeBottomRight:
                (int nx, int ny, int nw, int nh) = ComputeResizedRect(_dragOp, _dragOrigX, _dragOrigY, _dragOrigW, _dragOrigH, dx, dy);
                if (_activeDragTarget.Kind == EditTargetKind.Body && _activeDragTarget.Index < frame.Bodies.Count)
                {
                    var bdys = frame.Bodies.ToList();
                    bdys[_activeDragTarget.Index] = bdys[_activeDragTarget.Index] with { X = nx, Y = ny, W = nw, H = nh };
                    updated = frame with { Bodies = bdys };
                }
                else if (_activeDragTarget.Kind == EditTargetKind.Itr && _activeDragTarget.Index < frame.Itrs.Count)
                {
                    var itrs = frame.Itrs.ToList();
                    itrs[_activeDragTarget.Index] = itrs[_activeDragTarget.Index] with { X = nx, Y = ny, W = nw, H = nh };
                    updated = frame with { Itrs = itrs };
                }
                break;
        }

        if (updated != null)
        {
            var frames = slot.Document.Frames.ToList();
            frames[curIdx] = updated;
            slot.Document = slot.Document with { Frames = frames };
            _pendingDraggedFrame = updated;

            LoadSelectedTargetIntoFields();
            UpdateTargetItemText(_activeDragTarget.Kind, _activeDragTarget.Index, updated);
            RedrawOverlayOnly(slot);
        }
    }

    private static (int X, int Y, int W, int H) ComputeResizedRect(
        DragOperation op,
        int origX,
        int origY,
        int origW,
        int origH,
        int dx,
        int dy)
    {
        int x = origX;
        int y = origY;
        int w = origW;
        int h = origH;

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

    private void EndCanvasDrag(SlotContext slot)
    {
        if (_dragOp == DragOperation.DrawNewBox && slot.Document != null && slot.ListFrames.SelectedIndex >= 0)
        {
            _dragOp = DragOperation.None;
            slot.Viewport.Cursor = Cursors.Arrow;
            if (slot.Viewport.IsMouseCaptured) slot.Viewport.ReleaseMouseCapture();

            int x = Math.Min(_drawStartX, _drawCurX);
            int y = Math.Min(_drawStartY, _drawCurY);
            int w = Math.Abs(_drawCurX - _drawStartX);
            int h = Math.Abs(_drawCurY - _drawStartY);

            CanvasToolMode usedMode = _toolMode;
            _toolMode = CanvasToolMode.SelectAndEdit;
            UpdateToolModeVisuals();

            if (w >= 1 && h >= 1)
            {
                Lf2Frame cur = slot.Document.Frames[slot.ListFrames.SelectedIndex];
                if (usedMode == CanvasToolMode.DrawNewBdy)
                {
                    var bdys = cur.Bodies.ToList();
                    bdys.Add(new Lf2Box(Kind: 0, X: x, Y: y, W: w, H: h));
                    ApplyFrameMutation(cur with { Bodies = bdys }, EditTargetKind.Body, bdys.Count - 1, pushUndo: true);
                }
                else
                {
                    var itrs = cur.Itrs.ToList();
                    itrs.Add(new Lf2Box(Kind: 0, X: x, Y: y, W: w, H: h, Dvx: 5, Fall: 20, Bdefend: 16, Injury: 20));
                    ApplyFrameMutation(cur with { Itrs = itrs }, EditTargetKind.Itr, itrs.Count - 1, pushUndo: true);
                }
            }
            else
            {
                RedrawOverlayOnly(slot);
            }
            return;
        }

        DragOperation prevOp = _dragOp;
        EditTargetItem? target = _activeDragTarget;
        Lf2Frame? pending = _pendingDraggedFrame;

        _dragOp = DragOperation.None;
        _activeDragTarget = null;
        _dragSnapshotPushed = false;
        _pendingDraggedFrame = null;
        slot.Viewport.Cursor = Cursors.Arrow;
        if (slot.Viewport.IsMouseCaptured)
        {
            slot.Viewport.ReleaseMouseCapture();
        }

        if (prevOp != DragOperation.None && pending != null && target != null)
        {
            CommitFrameTextPatch(pending, target.Kind, target.Index);
        }
    }

    // === 編輯面板操作 ===

    private void RefreshEditTargetList(EditTargetKind? preserveKind = null, int preserveIndex = 0)
    {
        if (!_isInitialized) return;

        _suppressEditorList = true;
        var items = new List<EditTargetItem>();

        if (_slotA.Document != null && _slotA.ListFrames.SelectedIndex >= 0)
        {
            Lf2Frame f = _slotA.Document.Frames[_slotA.ListFrames.SelectedIndex];
            items.Add(new EditTargetItem(EditTargetKind.Center, 0, $"Center ({f.CenterX}, {f.CenterY})"));

            for (int i = 0; i < f.Bodies.Count; i++)
            {
                Lf2Box b = f.Bodies[i];
                items.Add(new EditTargetItem(EditTargetKind.Body, i, $"bdy #{i + 1} ({b.X},{b.Y} {b.W}x{b.H})"));
            }

            for (int i = 0; i < f.Itrs.Count; i++)
            {
                Lf2Box itr = f.Itrs[i];
                items.Add(new EditTargetItem(EditTargetKind.Itr, i, $"itr #{i + 1} k{itr.Kind} ({itr.X},{itr.Y} {itr.W}x{itr.H})"));
            }

            for (int i = 0; i < f.Points.Count; i++)
            {
                Lf2Point p = f.Points[i];
                items.Add(new EditTargetItem(EditTargetKind.Point, i, $"{p.Label ?? p.Tag} ({Math.Round(p.X)}, {Math.Round(p.Y)})"));
            }
        }

        ListEditTargets.ItemsSource = items;

        int selIdx = 0;
        if (preserveKind.HasValue)
        {
            int found = items.FindIndex(x => x.Kind == preserveKind.Value && x.Index == preserveIndex);
            if (found >= 0) selIdx = found;
        }

        if (items.Count > 0)
        {
            ListEditTargets.SelectedIndex = selIdx;
        }
        _suppressEditorList = false;

        LoadSelectedTargetIntoFields();
    }

    private void SelectEditTarget(EditTargetKind kind, int index)
    {
        if (ListEditTargets.ItemsSource is not List<EditTargetItem> items) return;
        int idx = items.FindIndex(x => x.Kind == kind && x.Index == index);
        if (idx >= 0 && ListEditTargets.SelectedIndex != idx)
        {
            ListEditTargets.SelectedIndex = idx;
        }
    }

    private void ListEditTargets_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || _suppressEditorList) return;
        LoadSelectedTargetIntoFields();
        RedrawOverlayOnly(_slotA);
    }

    private void LoadSelectedTargetIntoFields()
    {
        _suppressEditorFields = true;

        TxtEditX.Text = string.Empty;
        TxtEditY.Text = string.Empty;
        TxtEditW.Text = string.Empty;
        TxtEditH.Text = string.Empty;
        TxtEditKind.Text = string.Empty;
        TxtEditInjury.Text = string.Empty;
        TxtEditFall.Text = string.Empty;
        TxtEditBdefend.Text = string.Empty;
        TxtEditDvx.Text = string.Empty;
        TxtEditDvy.Text = string.Empty;
        TxtEditVrest.Text = string.Empty;
        TxtEditArest.Text = string.Empty;
        TxtEditEffect.Text = string.Empty;
        TxtEditZwidth.Text = string.Empty;

        bool enableXY = false;
        bool enableWH = false;
        bool enableKind = false;
        bool enableItrAttrs = false;
        bool canCopyOrDelete = false;

        if (_slotA.Document != null &&
            _slotA.ListFrames.SelectedIndex >= 0 &&
            ListEditTargets.SelectedItem is EditTargetItem item)
        {
            Lf2Frame f = _slotA.Document.Frames[_slotA.ListFrames.SelectedIndex];
            switch (item.Kind)
            {
                case EditTargetKind.Center:
                    enableXY = true;
                    TxtEditX.Text = f.CenterX.ToString(CultureInfo.InvariantCulture);
                    TxtEditY.Text = f.CenterY.ToString(CultureInfo.InvariantCulture);
                    break;

                case EditTargetKind.Body when item.Index < f.Bodies.Count:
                    Lf2Box b = f.Bodies[item.Index];
                    enableXY = enableWH = enableKind = canCopyOrDelete = true;
                    TxtEditX.Text = b.X.ToString(CultureInfo.InvariantCulture);
                    TxtEditY.Text = b.Y.ToString(CultureInfo.InvariantCulture);
                    TxtEditW.Text = b.W.ToString(CultureInfo.InvariantCulture);
                    TxtEditH.Text = b.H.ToString(CultureInfo.InvariantCulture);
                    TxtEditKind.Text = b.Kind.ToString(CultureInfo.InvariantCulture);
                    break;

                case EditTargetKind.Itr when item.Index < f.Itrs.Count:
                    Lf2Box itr = f.Itrs[item.Index];
                    enableXY = enableWH = enableKind = enableItrAttrs = canCopyOrDelete = true;
                    TxtEditX.Text = itr.X.ToString(CultureInfo.InvariantCulture);
                    TxtEditY.Text = itr.Y.ToString(CultureInfo.InvariantCulture);
                    TxtEditW.Text = itr.W.ToString(CultureInfo.InvariantCulture);
                    TxtEditH.Text = itr.H.ToString(CultureInfo.InvariantCulture);
                    TxtEditKind.Text = itr.Kind.ToString(CultureInfo.InvariantCulture);
                    TxtEditInjury.Text = (itr.Injury ?? 0).ToString(CultureInfo.InvariantCulture);
                    TxtEditFall.Text = (itr.Fall ?? 0).ToString(CultureInfo.InvariantCulture);
                    TxtEditBdefend.Text = (itr.Bdefend ?? 0).ToString(CultureInfo.InvariantCulture);
                    TxtEditDvx.Text = (itr.Dvx ?? 0).ToString(CultureInfo.InvariantCulture);
                    TxtEditDvy.Text = (itr.Dvy ?? 0).ToString(CultureInfo.InvariantCulture);
                    TxtEditVrest.Text = (itr.Vrest ?? 0).ToString(CultureInfo.InvariantCulture);
                    TxtEditArest.Text = (itr.Arest ?? 0).ToString(CultureInfo.InvariantCulture);
                    TxtEditEffect.Text = (itr.Effect ?? 0).ToString(CultureInfo.InvariantCulture);
                    TxtEditZwidth.Text = (itr.Zwidth ?? 0).ToString(CultureInfo.InvariantCulture);
                    break;

                case EditTargetKind.Point when item.Index < f.Points.Count:
                    Lf2Point p = f.Points[item.Index];
                    enableXY = true;
                    enableKind = p.Kind.HasValue;
                    TxtEditX.Text = Math.Round(p.X).ToString(CultureInfo.InvariantCulture);
                    TxtEditY.Text = Math.Round(p.Y).ToString(CultureInfo.InvariantCulture);
                    if (p.Kind.HasValue) TxtEditKind.Text = p.Kind.Value.ToString(CultureInfo.InvariantCulture);
                    break;
            }
        }

        TxtEditX.IsEnabled = enableXY;
        TxtEditY.IsEnabled = enableXY;
        TxtEditW.IsEnabled = enableWH;
        TxtEditH.IsEnabled = enableWH;
        TxtEditKind.IsEnabled = enableKind;
        TxtEditInjury.IsEnabled = enableItrAttrs;
        TxtEditFall.IsEnabled = enableItrAttrs;
        TxtEditBdefend.IsEnabled = enableItrAttrs;
        TxtEditDvx.IsEnabled = enableItrAttrs;
        TxtEditDvy.IsEnabled = enableItrAttrs;
        TxtEditVrest.IsEnabled = enableItrAttrs;
        TxtEditArest.IsEnabled = enableItrAttrs;
        TxtEditEffect.IsEnabled = enableItrAttrs;
        TxtEditZwidth.IsEnabled = enableItrAttrs;

        BtnDuplicateTarget.IsEnabled = canCopyOrDelete;
        BtnMirrorTarget.IsEnabled = canCopyOrDelete;
        BtnDeleteTarget.IsEnabled = canCopyOrDelete;

        _suppressEditorFields = false;
    }

    private void EditField_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isInitialized || _suppressEditorFields) return;
        if (_slotA.Document == null || _slotA.ListFrames.SelectedIndex < 0) return;
        if (ListEditTargets.SelectedItem is not EditTargetItem item) return;

        if (!TryParseInt(TxtEditX.Text, out int x) || !TryParseInt(TxtEditY.Text, out int y))
            return;

        Lf2Frame f = _slotA.Document.Frames[_slotA.ListFrames.SelectedIndex];
        Lf2Frame? updated = null;

        switch (item.Kind)
        {
            case EditTargetKind.Center:
                if (f.CenterX == x && f.CenterY == y) return;
                updated = f with { CenterX = x, CenterY = y };
                break;

            case EditTargetKind.Body when item.Index < f.Bodies.Count:
                if (!TryParseInt(TxtEditW.Text, out int bw) || !TryParseInt(TxtEditH.Text, out int bh) ||
                    !TryParseInt(TxtEditKind.Text, out int bk))
                    return;
                bw = Math.Max(1, bw);
                bh = Math.Max(1, bh);

                var bdys = f.Bodies.ToList();
                Lf2Box oldB = bdys[item.Index];
                if (oldB.X == x && oldB.Y == y && oldB.W == bw && oldB.H == bh && oldB.Kind == bk) return;
                bdys[item.Index] = oldB with { Kind = bk, X = x, Y = y, W = bw, H = bh };
                updated = f with { Bodies = bdys };
                break;

            case EditTargetKind.Itr when item.Index < f.Itrs.Count:
                if (!TryParseInt(TxtEditW.Text, out int iw) || !TryParseInt(TxtEditH.Text, out int ih) ||
                    !TryParseInt(TxtEditKind.Text, out int ik) ||
                    !TryParseInt(TxtEditInjury.Text, out int inj) ||
                    !TryParseInt(TxtEditFall.Text, out int fall) ||
                    !TryParseInt(TxtEditBdefend.Text, out int bdef) ||
                    !TryParseInt(TxtEditDvx.Text, out int dvx) ||
                    !TryParseInt(TxtEditDvy.Text, out int dvy) ||
                    !TryParseInt(TxtEditVrest.Text, out int vrest) ||
                    !TryParseInt(TxtEditArest.Text, out int arest) ||
                    !TryParseInt(TxtEditEffect.Text, out int eff) ||
                    !TryParseInt(TxtEditZwidth.Text, out int zw))
                    return;
                iw = Math.Max(1, iw);
                ih = Math.Max(1, ih);

                var itrs = f.Itrs.ToList();
                Lf2Box oldI = itrs[item.Index];
                if (oldI.X == x && oldI.Y == y && oldI.W == iw && oldI.H == ih && oldI.Kind == ik &&
                    (oldI.Injury ?? 0) == inj && (oldI.Fall ?? 0) == fall && (oldI.Bdefend ?? 0) == bdef &&
                    (oldI.Dvx ?? 0) == dvx && (oldI.Dvy ?? 0) == dvy &&
                    (oldI.Vrest ?? 0) == vrest && (oldI.Arest ?? 0) == arest &&
                    (oldI.Effect ?? 0) == eff && (oldI.Zwidth ?? 0) == zw)
                    return;

                itrs[item.Index] = oldI with
                {
                    Kind = ik,
                    X = x,
                    Y = y,
                    W = iw,
                    H = ih,
                    Injury = inj == 0 ? null : inj,
                    Fall = fall == 0 ? null : fall,
                    Bdefend = bdef == 0 ? null : bdef,
                    Dvx = dvx == 0 ? null : dvx,
                    Dvy = dvy == 0 ? null : dvy,
                    Vrest = vrest == 0 ? null : vrest,
                    Arest = arest == 0 ? null : arest,
                    Effect = eff == 0 ? null : eff,
                    Zwidth = zw == 0 ? null : zw
                };
                updated = f with { Itrs = itrs };
                break;

            case EditTargetKind.Point when item.Index < f.Points.Count:
                var pts = f.Points.ToList();
                Lf2Point oldP = pts[item.Index];
                int? newKind = oldP.Kind;
                if (oldP.Kind.HasValue)
                {
                    if (!TryParseInt(TxtEditKind.Text, out int pk)) return;
                    newKind = pk;
                }
                if ((int)Math.Round(oldP.X) == x && (int)Math.Round(oldP.Y) == y && oldP.Kind == newKind) return;
                pts[item.Index] = oldP with { X = x, Y = y, Kind = newKind };
                updated = f with { Points = pts };
                break;
        }

        if (updated != null)
        {
            ApplyFrameMutation(updated, item.Kind, item.Index, pushUndo: true, keepEditorFieldsFocus: true);
        }
    }

    private void BtnAddBdy_Click(object sender, RoutedEventArgs e)
    {
        if (_slotA.Document == null || _slotA.ListFrames.SelectedIndex < 0) return;
        Lf2Frame f = _slotA.Document.Frames[_slotA.ListFrames.SelectedIndex];
        var bdys = f.Bodies.ToList();
        bdys.Add(new Lf2Box(Kind: 0, X: Math.Max(0, f.CenterX - 18), Y: Math.Max(0, f.CenterY - 60), W: 36, H: 60));
        Lf2Frame updated = f with { Bodies = bdys };
        ApplyFrameMutation(updated, EditTargetKind.Body, bdys.Count - 1, pushUndo: true);
    }

    private void BtnAddItr_Click(object sender, RoutedEventArgs e)
    {
        if (_slotA.Document == null || _slotA.ListFrames.SelectedIndex < 0) return;
        Lf2Frame f = _slotA.Document.Frames[_slotA.ListFrames.SelectedIndex];
        var itrs = f.Itrs.ToList();
        itrs.Add(new Lf2Box(Kind: 0, X: f.CenterX, Y: Math.Max(0, f.CenterY - 50), W: 40, H: 30, Dvx: 5, Fall: 20, Bdefend: 16, Injury: 20));
        Lf2Frame updated = f with { Itrs = itrs };
        ApplyFrameMutation(updated, EditTargetKind.Itr, itrs.Count - 1, pushUndo: true);
    }

    private void BtnDuplicateTarget_Click(object sender, RoutedEventArgs e) => DuplicateSelectedTarget(mirror: false);
    private void BtnMirrorTarget_Click(object sender, RoutedEventArgs e) => DuplicateSelectedTarget(mirror: true);

    private void DuplicateSelectedTarget(bool mirror)
    {
        if (_slotA.Document == null || _slotA.ListFrames.SelectedIndex < 0) return;
        if (ListEditTargets.SelectedItem is not EditTargetItem item) return;

        Lf2Frame f = _slotA.Document.Frames[_slotA.ListFrames.SelectedIndex];

        if (item.Kind == EditTargetKind.Body && item.Index < f.Bodies.Count)
        {
            Lf2Box src = f.Bodies[item.Index];
            int newX = mirror ? (2 * f.CenterX - (src.X + src.W)) : src.X;
            Lf2Box copy = src with
            {
                X = newX,
                ExtraAttrs = src.ExtraAttrs?.ToList()
            };

            var bdys = f.Bodies.ToList();
            int insertIdx = item.Index + 1;
            bdys.Insert(insertIdx, copy);
            ApplyFrameMutation(f with { Bodies = bdys }, EditTargetKind.Body, insertIdx, pushUndo: true);
            SetStatusSuccess(mirror ? "已鏡像複製 bdy。" : "已複製 bdy。");
        }
        else if (item.Kind == EditTargetKind.Itr && item.Index < f.Itrs.Count)
        {
            Lf2Box src = f.Itrs[item.Index];
            int newX = mirror ? (2 * f.CenterX - (src.X + src.W)) : src.X;
            int? newDvx = (mirror && src.Dvx.HasValue) ? -src.Dvx.Value : src.Dvx;
            Lf2Box copy = src with
            {
                X = newX,
                Dvx = newDvx,
                ExtraAttrs = src.ExtraAttrs?.ToList()
            };

            var itrs = f.Itrs.ToList();
            int insertIdx = item.Index + 1;
            itrs.Insert(insertIdx, copy);
            ApplyFrameMutation(f with { Itrs = itrs }, EditTargetKind.Itr, insertIdx, pushUndo: true);
            SetStatusSuccess(mirror ? "已以 CenterX 鏡像複製 itr 並反轉 dvx。" : "已複製 itr。");
        }
    }

    private void BtnDeleteTarget_Click(object sender, RoutedEventArgs e)
    {
        if (_slotA.Document == null || _slotA.ListFrames.SelectedIndex < 0) return;
        if (ListEditTargets.SelectedItem is not EditTargetItem item) return;

        Lf2Frame f = _slotA.Document.Frames[_slotA.ListFrames.SelectedIndex];
        Lf2Frame? updated = null;

        if (item.Kind == EditTargetKind.Body && item.Index < f.Bodies.Count)
        {
            var bdys = f.Bodies.ToList();
            bdys.RemoveAt(item.Index);
            updated = f with { Bodies = bdys };
        }
        else if (item.Kind == EditTargetKind.Itr && item.Index < f.Itrs.Count)
        {
            var itrs = f.Itrs.ToList();
            itrs.RemoveAt(item.Index);
            updated = f with { Itrs = itrs };
        }

        if (updated != null)
        {
            ApplyFrameMutation(updated, EditTargetKind.Center, 0, pushUndo: true);
        }
    }

    private void PushUndoSnapshot()
    {
        if (_slotA.CurrentRawText == null) return;
        _undoStackA.Push(_slotA.CurrentRawText);
        BtnUndo.IsEnabled = true;
    }

    private void BtnUndo_Click(object sender, RoutedEventArgs e)
    {
        if (_undoStackA.Count == 0 || _slotA.Document == null) return;
        int curFrameIdx = Math.Max(0, _slotA.ListFrames.SelectedIndex);

        _slotA.CurrentRawText = _undoStackA.Pop();
        _slotA.Document = Lf2DataParser.Parse(_slotA.CurrentRawText);
        _slotA.IsDirty = _undoStackA.Count > 0;
        BtnUndo.IsEnabled = _undoStackA.Count > 0;
        UpdateSlotFilePathDisplay(_slotA);

        PopulateFrameList(_slotA, curFrameIdx);
        RefreshEditTargetList();
        RedrawOverlayOnly(_slotA);
        SetStatusSuccess("已復原上一步編輯。");
    }

    private void ApplyFrameMutation(
        Lf2Frame updatedFrame,
        EditTargetKind selectKind,
        int selectIndex,
        bool pushUndo,
        bool keepEditorFieldsFocus = false)
    {
        if (_slotA.Document == null || _slotA.CurrentRawText == null) return;
        if (_slotA.ListFrames.SelectedIndex < 0) return;

        if (pushUndo) PushUndoSnapshot();

        CommitFrameTextPatch(updatedFrame, selectKind, selectIndex, keepEditorFieldsFocus);
    }

    private void CommitFrameTextPatch(
        Lf2Frame updatedFrame,
        EditTargetKind selectKind,
        int selectIndex,
        bool keepEditorFieldsFocus = false)
    {
        if (_slotA.Document == null || _slotA.CurrentRawText == null) return;
        int curIdx = _slotA.ListFrames.SelectedIndex;
        if (curIdx < 0) return;

        try
        {
            string patchedText = Lf2FramePatcher.PatchFrame(_slotA.CurrentRawText, _slotA.Document, updatedFrame);
            _slotA.CurrentRawText = patchedText;
            _slotA.Document = Lf2DataParser.Parse(patchedText);
            _slotA.IsDirty = true;
            UpdateSlotFilePathDisplay(_slotA);

            if (!keepEditorFieldsFocus)
            {
                RefreshEditTargetList(selectKind, selectIndex);
            }
            else
            {
                UpdateTargetItemText(selectKind, selectIndex, updatedFrame);
            }

            RedrawOverlayOnly(_slotA);
        }
        catch (Exception ex)
        {
            SetStatusError($"局部更新失敗：{ex.Message}");
        }
    }

    private void UpdateTargetItemText(EditTargetKind kind, int index, Lf2Frame f)
    {
        if (ListEditTargets.ItemsSource is not List<EditTargetItem> items) return;
        int listIdx = items.FindIndex(x => x.Kind == kind && x.Index == index);
        if (listIdx < 0) return;

        string newLabel = kind switch
        {
            EditTargetKind.Center => $"Center ({f.CenterX}, {f.CenterY})",
            EditTargetKind.Body when index < f.Bodies.Count => $"bdy #{index + 1} ({f.Bodies[index].X},{f.Bodies[index].Y} {f.Bodies[index].W}x{f.Bodies[index].H})",
            EditTargetKind.Itr when index < f.Itrs.Count => $"itr #{index + 1} k{f.Itrs[index].Kind} ({f.Itrs[index].X},{f.Itrs[index].Y} {f.Itrs[index].W}x{f.Itrs[index].H})",
            EditTargetKind.Point when index < f.Points.Count => $"{f.Points[index].Label ?? f.Points[index].Tag} ({Math.Round(f.Points[index].X)}, {Math.Round(f.Points[index].Y)})",
            _ => items[listIdx].Label
        };

        _suppressEditorList = true;
        items[listIdx] = items[listIdx] with { Label = newLabel };
        ListEditTargets.Items.Refresh();
        ListEditTargets.SelectedIndex = listIdx;
        _suppressEditorList = false;
    }

    private void BtnSaveTxt_Click(object sender, RoutedEventArgs e)
    {
        if (_slotA.CurrentRawText == null)
        {
            SetStatusError("Slot A 尚未載入任何檔案。");
            return;
        }

        if (_slotA.LoadedTxtPath == null)
        {
            BtnSaveAsTxt_Click(sender, e);
            return;
        }

        try
        {
            File.WriteAllText(_slotA.LoadedTxtPath, _slotA.CurrentRawText, Utf8NoBom);
            _slotA.IsDirty = false;
            UpdateSlotFilePathDisplay(_slotA);
            SetStatusSuccess($"已儲存變更至：{_slotA.LoadedTxtPath}");
        }
        catch (Exception ex)
        {
            SetStatusError($"儲存失敗：{ex.Message}");
        }
    }

    private void BtnSaveAsTxt_Click(object sender, RoutedEventArgs e)
    {
        if (_slotA.CurrentRawText == null)
        {
            SetStatusError("Slot A 尚未載入任何檔案。");
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = "另存修改後的設定檔 (.txt)",
            Filter = "LF2 文字設定檔 (*.txt)|*.txt|所有檔案 (*.*)|*.*",
            FileName = _slotA.LoadedTxtPath != null ? Path.GetFileName(_slotA.LoadedTxtPath) : "edited.txt",
            InitialDirectory = _slotA.LoadedTxtPath != null ? Path.GetDirectoryName(_slotA.LoadedTxtPath) : null
        };

        if (dlg.ShowDialog() == true)
        {
            try
            {
                File.WriteAllText(dlg.FileName, _slotA.CurrentRawText, Utf8NoBom);
                _slotA.LoadedTxtPath = dlg.FileName;
                _slotA.IsDirty = false;
                UpdateSlotFilePathDisplay(_slotA);
                SetStatusSuccess($"已另存至：{dlg.FileName}");
            }
            catch (Exception ex)
            {
                SetStatusError($"另存失敗：{ex.Message}");
            }
        }
    }

    private static bool TryParseInt(string raw, out int val) =>
        int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out val);

    // === 視角按鈕 ===

    private void BtnZoomOutA_Click(object sender, RoutedEventArgs e) => StepZoomCentered(_slotA, 1.0 / 1.25);
    private void BtnZoomInA_Click(object sender, RoutedEventArgs e) => StepZoomCentered(_slotA, 1.25);
    private void BtnFitCellA_Click(object sender, RoutedEventArgs e) => FitView(_slotA, includeOverlayBounds: false);
    private void BtnFitAllA_Click(object sender, RoutedEventArgs e) => FitView(_slotA, includeOverlayBounds: true);
    private void BtnResetZoomA_Click(object sender, RoutedEventArgs e) => ApplyViewTransform(_slotA, 1.0, 0, 0);

    private void BtnZoomOutB_Click(object sender, RoutedEventArgs e) => StepZoomCentered(_slotB, 1.0 / 1.25);
    private void BtnZoomInB_Click(object sender, RoutedEventArgs e) => StepZoomCentered(_slotB, 1.25);
    private void BtnFitCellB_Click(object sender, RoutedEventArgs e) => FitView(_slotB, includeOverlayBounds: false);
    private void BtnFitAllB_Click(object sender, RoutedEventArgs e) => FitView(_slotB, includeOverlayBounds: true);
    private void BtnResetZoomB_Click(object sender, RoutedEventArgs e) => ApplyViewTransform(_slotB, 1.0, 0, 0);

    private static void StepZoomCentered(SlotContext slot, double factor)
    {
        double oldScale = slot.ScaleTransform.ScaleX;
        double newScale = Math.Clamp(oldScale * factor, MinZoom, MaxZoom);
        double ratio = newScale / oldScale;
        ApplyViewTransform(slot, newScale, slot.PanTransform.X * ratio, slot.PanTransform.Y * ratio);
    }

    private void FitView(SlotContext slot, bool includeOverlayBounds)
    {
        if (slot.Viewport.ActualWidth <= 10 || slot.Viewport.ActualHeight <= 10)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => ApplyFitViewNow(slot, includeOverlayBounds));
            return;
        }
        ApplyFitViewNow(slot, includeOverlayBounds);
    }

    private void ApplyFitViewNow(SlotContext slot, bool includeOverlayBounds)
    {
        int hostW = Math.Max(1, slot.CurrentHostW);
        int hostH = Math.Max(1, slot.CurrentHostH);
        double drawScale = slot.CurrentDrawScale;

        double minX = 0;
        double minY = 0;
        double maxX = hostW;
        double maxY = hostH;

        if (includeOverlayBounds && slot.Document != null && slot.ListFrames.SelectedIndex >= 0)
        {
            Lf2Frame frame = slot.Document.Frames[slot.ListFrames.SelectedIndex];

            if (ChkShowBdy.IsChecked == true)
            {
                foreach (Lf2Box b in frame.Bodies)
                {
                    minX = Math.Min(minX, b.X * drawScale);
                    minY = Math.Min(minY, b.Y * drawScale);
                    maxX = Math.Max(maxX, (b.X + b.W) * drawScale);
                    maxY = Math.Max(maxY, (b.Y + b.H) * drawScale);
                }
            }

            if (ChkShowItr.IsChecked == true)
            {
                foreach (Lf2Box itr in frame.Itrs)
                {
                    minX = Math.Min(minX, itr.X * drawScale);
                    minY = Math.Min(minY, itr.Y * drawScale);
                    maxX = Math.Max(maxX, (itr.X + itr.W) * drawScale);
                    maxY = Math.Max(maxY, (itr.Y + itr.H) * drawScale);
                }
            }

            if (ChkShowCenter.IsChecked == true)
            {
                double cx = frame.CenterX * drawScale;
                double cy = frame.CenterY * drawScale;
                minX = Math.Min(minX, cx);
                minY = Math.Min(minY, cy);
                maxX = Math.Max(maxX, cx);
                maxY = Math.Max(maxY, cy);
            }

            if (ChkShowPoints.IsChecked == true)
            {
                double pad = 12 * drawScale;
                foreach (Lf2Point p in frame.Points)
                {
                    minX = Math.Min(minX, p.X * drawScale - pad);
                    minY = Math.Min(minY, p.Y * drawScale - pad);
                    maxX = Math.Max(maxX, p.X * drawScale + pad);
                    maxY = Math.Max(maxY, p.Y * drawScale + pad);
                }
            }
        }

        double boxW = Math.Max(10.0, maxX - minX);
        double boxH = Math.Max(10.0, maxY - minY);
        double availW = Math.Max(40.0, slot.Viewport.ActualWidth - 28.0);
        double availH = Math.Max(40.0, slot.Viewport.ActualHeight - 28.0);

        double newScale = Math.Clamp(Math.Min(availW / boxW, availH / boxH), MinZoom, 6.0);

        double boxCenterX = (minX + maxX) / 2.0;
        double boxCenterY = (minY + maxY) / 2.0;
        double hostCenterX = hostW / 2.0;
        double hostCenterY = hostH / 2.0;

        double panX = -(boxCenterX - hostCenterX) * newScale;
        double panY = -(boxCenterY - hostCenterY) * newScale;

        ApplyViewTransform(slot, newScale, panX, panY);
    }

    private static void ApplyViewTransform(SlotContext slot, double scale, double panX, double panY)
    {
        slot.ScaleTransform.ScaleX = scale;
        slot.ScaleTransform.ScaleY = scale;
        slot.PanTransform.X = panX;
        slot.PanTransform.Y = panY;
        slot.TxtZoom.Text = $"{Math.Round(scale * 100)}%";
    }

    // === 繪製影格與判定框 ===

    private string? RenderCurrentFrame(SlotContext slot)
    {
        if (slot.Document == null || slot.ListFrames.SelectedIndex < 0)
        {
            slot.Overlay.Children.Clear();
            slot.ImgSprite.Source = null;
            return null;
        }

        Lf2ParsedDocument doc = slot.Document;
        Lf2Frame frame = doc.Frames[slot.ListFrames.SelectedIndex];
        slot.TxtJumpId.Text = frame.Id.ToString(CultureInfo.InvariantCulture);

        CroppedSpriteResult? crop = _spriteService.CropFrame(
            doc.Header,
            frame.Pic,
            slot.SpriteRootDir,
            out string? imgWarning);

        double drawScale;
        int hostW;
        int hostH;

        if (crop != null)
        {
            hostW = crop.PixelWidth;
            hostH = crop.PixelHeight;
            drawScale = crop.Scale;
            slot.ImgSprite.Source = LoadBitmapFromPngBytes(crop.PngBytes);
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
            slot.ImgSprite.Source = null;
        }

        slot.CurrentHostW = hostW;
        slot.CurrentHostH = hostH;
        slot.CurrentDrawScale = drawScale;

        slot.CanvasHost.Width = hostW;
        slot.CanvasHost.Height = hostH;
        Canvas.SetLeft(slot.CanvasHost, -hostW / 2.0);
        Canvas.SetTop(slot.CanvasHost, -hostH / 2.0);
        slot.Overlay.Width = hostW;
        slot.Overlay.Height = hostH;

        RedrawOverlayOnly(slot);
        return imgWarning;
    }

    private void RedrawOverlayOnly(SlotContext slot)
    {
        slot.Overlay.Children.Clear();
        if (slot.Document == null || slot.ListFrames.SelectedIndex < 0) return;

        Lf2Frame frame = slot.Document.Frames[slot.ListFrames.SelectedIndex];
        EditTargetItem? selectedEdit = (slot == _slotA && ChkEditMode.IsChecked == true)
            ? ListEditTargets.SelectedItem as EditTargetItem
            : null;

        DrawOverlay(slot.Overlay, frame, slot.CurrentHostW, slot.CurrentHostH, slot.CurrentDrawScale, selectedEdit);

        if (slot == _slotA && _dragOp == DragOperation.DrawNewBox)
        {
            int x = Math.Min(_drawStartX, _drawCurX);
            int y = Math.Min(_drawStartY, _drawCurY);
            int w = Math.Max(1, Math.Abs(_drawCurX - _drawStartX));
            int h = Math.Max(1, Math.Abs(_drawCurY - _drawStartY));
            double s = slot.CurrentDrawScale;

            Brush previewStroke = _toolMode == CanvasToolMode.DrawNewItr ? ItrStrokeBrush : BdyStrokeBrush;
            var rubber = new Rectangle
            {
                Width = w * s,
                Height = h * s,
                Stroke = previewStroke,
                StrokeThickness = Math.Max(1.5, s * 0.8),
                StrokeDashArray = new DoubleCollection { 4, 2 }
            };
            Canvas.SetLeft(rubber, x * s);
            Canvas.SetTop(rubber, y * s);
            slot.Overlay.Children.Add(rubber);

            AddLabel(slot.Overlay, $"{x},{y} {w}x{h}", x * s + 2, y * s - Math.Max(10, s * 5), previewStroke, Math.Max(9.0, s * 4.5));
        }

        var info = new StringBuilder();
        info.Append($"f{frame.Id} [{frame.DisplayName}] | pic:{frame.Pic} state:{frame.State} wait:{frame.Wait} next:{frame.Next}");
        if (frame.Dvx != 0 || frame.Dvy != 0) info.Append($" dv:({frame.Dvx},{frame.Dvy})");
        if (frame.Mp != 0) info.Append($" mp:{frame.Mp}");
        info.Append($" | center:({frame.CenterX},{frame.CenterY})");
        if (!string.IsNullOrEmpty(frame.Sound)) info.Append($" | snd:{frame.Sound}");
        if (frame.Bodies.Count > 0) info.Append($" | bdy:{frame.Bodies.Count}");
        if (frame.Itrs.Count > 0)
        {
            string itrSummary = string.Join("; ", frame.Itrs.Select(i => $"k{i.Kind}({i.X},{i.Y},{i.W}x{i.H} inj:{i.Injury ?? 0})"));
            info.Append($" | itr:[{itrSummary}]");
        }

        slot.TxtInfo.Text = info.ToString();
    }

    private void DrawOverlay(
        Canvas canvas,
        Lf2Frame frame,
        int hostW,
        int hostH,
        double scale,
        EditTargetItem? selectedEdit)
    {
        double stroke = Math.Max(1.2, scale * 0.65);
        double fontSize = Math.Max(8.0, scale * 4.5);
        bool showLabels = ChkShowLabels.IsChecked == true;

        var frameOutline = new Rectangle
        {
            Width = hostW,
            Height = hostH,
            Stroke = BorderGridBrush,
            StrokeThickness = stroke
        };
        canvas.Children.Add(frameOutline);

        if (ChkShowBdy.IsChecked == true)
        {
            for (int i = 0; i < frame.Bodies.Count; i++)
            {
                Lf2Box b = frame.Bodies[i];
                bool isSel = selectedEdit?.Kind == EditTargetKind.Body && selectedEdit.Index == i;

                var rect = new Rectangle
                {
                    Width = Math.Max(1, b.W * scale),
                    Height = Math.Max(1, b.H * scale),
                    Stroke = isSel ? SelectedHighlightBrush : BdyStrokeBrush,
                    Fill = BdyFillBrush,
                    StrokeThickness = isSel ? stroke * 1.6 : stroke
                };
                Canvas.SetLeft(rect, b.X * scale);
                Canvas.SetTop(rect, b.Y * scale);
                canvas.Children.Add(rect);

                if (isSel)
                {
                    DrawEightHandles(canvas, b.X * scale, b.Y * scale, b.W * scale, b.H * scale, scale);
                }

                if (showLabels)
                {
                    AddLabel(canvas, $"bdy({b.X},{b.Y})", b.X * scale + 2, b.Y * scale + 1, BdyStrokeBrush, fontSize);
                }
            }
        }

        if (ChkShowItr.IsChecked == true)
        {
            for (int i = 0; i < frame.Itrs.Count; i++)
            {
                Lf2Box itr = frame.Itrs[i];
                bool isSel = selectedEdit?.Kind == EditTargetKind.Itr && selectedEdit.Index == i;

                var rect = new Rectangle
                {
                    Width = Math.Max(1, itr.W * scale),
                    Height = Math.Max(1, itr.H * scale),
                    Stroke = isSel ? SelectedHighlightBrush : ItrStrokeBrush,
                    Fill = ItrFillBrush,
                    StrokeThickness = isSel ? stroke * 1.6 : stroke
                };
                Canvas.SetLeft(rect, itr.X * scale);
                Canvas.SetTop(rect, itr.Y * scale);
                canvas.Children.Add(rect);

                if (isSel)
                {
                    DrawEightHandles(canvas, itr.X * scale, itr.Y * scale, itr.W * scale, itr.H * scale, scale);
                }

                if (showLabels)
                {
                    string lbl = itr.Injury.HasValue ? $"itr k{itr.Kind} inj:{itr.Injury}" : $"itr k{itr.Kind}";
                    AddLabel(canvas, lbl, itr.X * scale + 2, itr.Y * scale + 1, ItrStrokeBrush, fontSize);
                }
            }
        }

        if (ChkShowCenter.IsChecked == true)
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

            if (showLabels)
            {
                AddLabel(canvas, $"C({frame.CenterX},{frame.CenterY})", cx + r + 2, cy - fontSize - 2, CenterLineBrush, fontSize);
            }
        }

        if (ChkShowPoints.IsChecked == true)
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

                if (showLabels && !string.IsNullOrEmpty(p.Label))
                {
                    AddLabel(canvas, p.Label, px + r + 2, py - r, brush, fontSize);
                }
            }
        }
    }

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

    private static BitmapImage LoadBitmapFromPngBytes(byte[] pngBytes)
    {
        using var ms = new MemoryStream(pngBytes);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private void SetStatusSuccess(string message)
    {
        StatusBanner.Background = SuccessBg;
        TxtStatus.Foreground = SuccessFg;
        TxtStatus.Text = message;
    }

    private void SetStatusError(string message)
    {
        StatusBanner.Background = ErrorBg;
        TxtStatus.Foreground = ErrorFg;
        TxtStatus.Text = message;
    }
}