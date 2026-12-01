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

    private static readonly Brush SuccessBg = CreateFrozenBrush(0x1B, 0x3A, 0x24);
    private static readonly Brush SuccessFg = CreateFrozenBrush(0x81, 0xC7, 0x84);
    private static readonly Brush ErrorBg = CreateFrozenBrush(0x3E, 0x1A, 0x1E);
    private static readonly Brush ErrorFg = CreateFrozenBrush(0xFF, 0x8A, 0x80);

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

    private sealed class SlotContext
    {
        public required string SlotTag { get; init; }
        public required TextBox TxtFilePath { get; init; }
        public required TextBox TxtJumpId { get; init; }
        public required Button BtnPlay { get; init; }
        public required CheckBox ChkBlackKey { get; init; }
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
        public string? SpriteRootDir { get; set; }
        public Lf2ParsedDocument? Document { get; set; }
        public Dictionary<int, int> FrameIndexById { get; } = new();
        public bool SuppressListSelection { get; set; }
        public bool SuppressBlackKeyChanged { get; set; }

        public int CurrentHostW { get; set; } = 90;
        public int CurrentHostH { get; set; } = 90;
        public double CurrentDrawScale { get; set; } = 1.0;

        public bool IsPanning { get; set; }
        public Point LastMousePos { get; set; }

        public DispatcherTimer? PlayTimer { get; set; }
        public int PlayTickCountdown { get; set; }
    }

    private sealed record FrameListEntry(int Id, string Text)
    {
        public override string ToString() => Text;
    }

    private readonly Lf2SpriteSheetService _spriteService = new();
    private readonly SlotContext _slotA;
    private readonly SlotContext _slotB;
    private bool _isInitialized;

    public FrameInspectorView()
    {
        InitializeComponent();

        _slotA = new SlotContext
        {
            SlotTag = "A",
            TxtFilePath = TxtFilePathA,
            TxtJumpId = TxtJumpIdA,
            BtnPlay = BtnPlayA,
            ChkBlackKey = ChkBlackKeyA,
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
            ChkBlackKey = ChkBlackKeyB,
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

    private void Option_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        UpdateCompareLayout();
    }

    private void OverlayOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        RenderCurrentFrame(_slotA);
        if (ChkCompareMode.IsChecked == true)
        {
            RenderCurrentFrame(_slotB);
        }
    }

    private void UpdateCompareLayout()
    {
        bool compare = ChkCompareMode.IsChecked == true;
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
                SetStatusError($"Slot {slot.SlotTag} 已設定圖檔根目錄：{path}，但目前影格仍找不到對應圖檔（{imgWarning}）。");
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
                SetStatusError($"Slot {slot.SlotTag} 圖檔根目錄已設為：{dlg.FolderName}，但目前影格仍找不到對應圖檔（{imgWarning}）。");
        }
    }

    private void LoadTxtIntoSlot(SlotContext slot, string filePath)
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
            slot.Document = doc;
            slot.TxtFilePath.Text = filePath;

            bool keepExistingRoot = slot.SpriteRootDir != null
                && doc.Header.Sheets.Count > 0
                && Lf2SpriteSheetService.ResolveSheetFilePath(slot.SpriteRootDir, doc.Header.Sheets[0].Path) != null;

            if (!keepExistingRoot)
            {
                slot.SpriteRootDir = _spriteService.TryAutoDetectRootDirectory(filePath, doc.Header);
            }

            slot.SuppressBlackKeyChanged = true;
            slot.ChkBlackKey.IsChecked = doc.Format == Lf2DataFormat.Classic;
            slot.SuppressBlackKeyChanged = false;

            slot.FrameIndexById.Clear();
            var entries = new List<FrameListEntry>(doc.Frames.Count);
            for (int idx = 0; idx < doc.Frames.Count; idx++)
            {
                Lf2Frame f = doc.Frames[idx];
                slot.FrameIndexById[f.Id] = idx;
                entries.Add(new FrameListEntry(f.Id, $"{f.Id,3} {f.DisplayName} (p:{f.Pic})"));
            }

            slot.SuppressListSelection = true;
            slot.ListFrames.ItemsSource = entries;
            slot.ListFrames.SelectedIndex = 0;
            slot.SuppressListSelection = false;

            RenderCurrentFrame(slot);
            string? imgWarning = RenderCurrentFrame(slot);
            FitView(slot, includeOverlayBounds: false);

            string fmtName = doc.Format == Lf2DataFormat.Remastered ? "LF2R 新版" : "經典舊版";
            string firstSheetPath = doc.Header.Sheets.Count > 0 ? doc.Header.Sheets[0].Path : "（無圖集定義）";

            if (imgWarning != null)
            {
                string cleanWarn = imgWarning.Replace("（請確認圖檔根目錄）", string.Empty);
                SetStatusError($"Slot {slot.SlotTag} 已載入 [{fmtName}] {doc.Header.Name}（共 {doc.Frames.Count} 格）。{cleanWarn}，請點「圖檔根目錄...」依此路徑設定圖檔目錄。");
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

    private void ListFramesA_SelectionChanged(object sender, SelectionChangedEventArgs e) => OnFrameSelected(_slotA, _slotB);
    private void ListFramesB_SelectionChanged(object sender, SelectionChangedEventArgs e) => OnFrameSelected(_slotB, _slotA);

    private void OnFrameSelected(SlotContext activeSlot, SlotContext otherSlot)
    {
        if (!_isInitialized || activeSlot.SuppressListSelection) return;
        string? imgWarning = RenderCurrentFrame(activeSlot);
        if (imgWarning != null)
        {
            string cleanWarn = imgWarning.Replace("（請確認圖檔根目錄）", string.Empty);
            SetStatusError($"Slot {activeSlot.SlotTag} 目前影格{cleanWarn}，請確認「圖檔根目錄...」或檔案是否齊全。");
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

    private void SlotA_DisplayOptionChanged(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _slotA.SuppressBlackKeyChanged) return;
        RenderCurrentFrame(_slotA);
    }

    private void SlotB_DisplayOptionChanged(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _slotB.SuppressBlackKeyChanged) return;
        RenderCurrentFrame(_slotB);
    }

    private void BtnPlayA_Click(object sender, RoutedEventArgs e) => TogglePlayback(_slotA);
    private void BtnPlayB_Click(object sender, RoutedEventArgs e) => TogglePlayback(_slotB);

    private void TogglePlayback(SlotContext slot)
    {
        if (slot.Document == null) return;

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

        slot.PlayTickCountdown = GetCurrentWaitTicks(slot);
        slot.BtnPlay.Content = "■ 停止";
        slot.PlayTimer.Start();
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

        Lf2Frame cur = slot.Document.Frames[slot.ListFrames.SelectedIndex];
        int targetId = cur.Next;

        if (targetId <= 0 || targetId >= 999 || !slot.FrameIndexById.TryGetValue(targetId, out int nextIdx))
        {
            nextIdx = slot.FrameIndexById.TryGetValue(0, out int standIdx) ? standIdx : 0;
        }

        slot.ListFrames.SelectedIndex = nextIdx;
        slot.ListFrames.ScrollIntoView(slot.ListFrames.SelectedItem);
        slot.PlayTickCountdown = GetCurrentWaitTicks(slot);
    }

    // === 縮放與平移控制 ===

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

    private void ViewportA_MouseDown(object sender, MouseButtonEventArgs e) => HandleMouseDown(_slotA, e);
    private void ViewportB_MouseDown(object sender, MouseButtonEventArgs e) => HandleMouseDown(_slotB, e);

    private static void HandleMouseDown(SlotContext slot, MouseButtonEventArgs e)
    {
        slot.IsPanning = true;
        slot.LastMousePos = e.GetPosition(slot.Viewport);
        slot.Viewport.Cursor = Cursors.Hand;
        slot.Viewport.CaptureMouse();
        e.Handled = true;
    }

    private void ViewportA_MouseMove(object sender, MouseEventArgs e) => HandleMouseMove(_slotA, e);
    private void ViewportB_MouseMove(object sender, MouseEventArgs e) => HandleMouseMove(_slotB, e);

    private static void HandleMouseMove(SlotContext slot, MouseEventArgs e)
    {
        if (!slot.IsPanning) return;
        Point cur = e.GetPosition(slot.Viewport);
        Vector delta = cur - slot.LastMousePos;
        slot.LastMousePos = cur;

        slot.PanTransform.X += delta.X;
        slot.PanTransform.Y += delta.Y;
    }

    private void ViewportA_MouseUp(object sender, MouseButtonEventArgs e) => HandleMouseUp(_slotA);
    private void ViewportB_MouseUp(object sender, MouseButtonEventArgs e) => HandleMouseUp(_slotB);

    private static void HandleMouseUp(SlotContext slot)
    {
        if (!slot.IsPanning) return;
        slot.IsPanning = false;
        slot.Viewport.Cursor = Cursors.Arrow;
        if (slot.Viewport.IsMouseCaptured)
        {
            slot.Viewport.ReleaseMouseCapture();
        }
    }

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
        slot.Overlay.Children.Clear();

        if (slot.Document == null || slot.ListFrames.SelectedIndex < 0)
        {
            slot.ImgSprite.Source = null;
            return null;
        }

        Lf2ParsedDocument doc = slot.Document;
        Lf2Frame frame = doc.Frames[slot.ListFrames.SelectedIndex];
        slot.TxtJumpId.Text = frame.Id.ToString(CultureInfo.InvariantCulture);

        bool removeBlack = slot.ChkBlackKey.IsChecked == true;
        CroppedSpriteResult? crop = _spriteService.CropFrame(
            doc.Header,
            frame.Pic,
            slot.SpriteRootDir,
            removeBlack,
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
        slot.Overlay.Width = hostW;
        slot.Overlay.Height = hostH;

        DrawOverlay(slot.Overlay, frame, hostW, hostH, drawScale);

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
        return imgWarning;
    }

    private void DrawOverlay(Canvas canvas, Lf2Frame frame, int hostW, int hostH, double scale)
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
            foreach (Lf2Box b in frame.Bodies)
            {
                var rect = new Rectangle
                {
                    Width = Math.Max(1, b.W * scale),
                    Height = Math.Max(1, b.H * scale),
                    Stroke = BdyStrokeBrush,
                    Fill = BdyFillBrush,
                    StrokeThickness = stroke
                };
                Canvas.SetLeft(rect, b.X * scale);
                Canvas.SetTop(rect, b.Y * scale);
                canvas.Children.Add(rect);

                if (showLabels)
                {
                    AddLabel(canvas, $"bdy({b.X},{b.Y})", b.X * scale + 2, b.Y * scale + 1, BdyStrokeBrush, fontSize);
                }
            }
        }

        if (ChkShowItr.IsChecked == true)
        {
            foreach (Lf2Box itr in frame.Itrs)
            {
                var rect = new Rectangle
                {
                    Width = Math.Max(1, itr.W * scale),
                    Height = Math.Max(1, itr.H * scale),
                    Stroke = ItrStrokeBrush,
                    Fill = ItrFillBrush,
                    StrokeThickness = stroke
                };
                Canvas.SetLeft(rect, itr.X * scale);
                Canvas.SetTop(rect, itr.Y * scale);
                canvas.Children.Add(rect);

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

            var hLine = new Line
            {
                X1 = 0, Y1 = cy, X2 = hostW, Y2 = cy,
                Stroke = CenterLineBrush,
                StrokeThickness = stroke,
                StrokeDashArray = new DoubleCollection { 4, 3 }
            };
            var vLine = new Line
            {
                X1 = cx, Y1 = 0, X2 = cx, Y2 = hostH,
                Stroke = CenterLineBrush,
                StrokeThickness = stroke,
                StrokeDashArray = new DoubleCollection { 4, 3 }
            };
            canvas.Children.Add(hLine);
            canvas.Children.Add(vLine);

            double r = Math.Max(2.5, scale * 1.6);
            var dot = new Ellipse
            {
                Width = r * 2,
                Height = r * 2,
                Stroke = CenterLineBrush,
                StrokeThickness = stroke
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
            double r = Math.Max(2.5, scale * 1.5);
            foreach (Lf2Point p in frame.Points)
            {
                Brush brush = p.Tag switch
                {
                    "bp" => BpBrush,
                    "w" => WpBrush,
                    "c" => CpBrush,
                    "o" => OpBrush,
                    _ => WpBrush
                };

                double px = p.X * scale;
                double py = p.Y * scale;

                var marker = new Ellipse
                {
                    Width = r * 2,
                    Height = r * 2,
                    Fill = brush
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