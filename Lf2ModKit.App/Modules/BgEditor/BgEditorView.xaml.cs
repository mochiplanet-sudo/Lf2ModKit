using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Lf2ModKit.App.Behaviors;
using Lf2ModKit.App.Common;
using Lf2ModKit.App.Controls;
using Lf2ModKit.Core.BgEditor;
using Lf2ModKit.Core.Common;
using Microsoft.Win32;

namespace Lf2ModKit.App.Modules.BgEditor;

public partial class BgEditorView : UserControl
{
    private enum DragTarget
    {
        None,
        ZMin,
        ZMax,
        LayerMove,
        LayerWidth,
        LayerHeight
    }

    private sealed record EditorSnapshot(
        string SerializedText,
        int SelectedIndex,
        List<string?> PendingPaths,
        List<bool> LockStates,
        List<bool> VisibleStates);

    private sealed record CachedAnimFrame(
        ImageSource Image,
        IReadOnlyList<RenderedLayerRect> Bounds);

    private static readonly string[] SupportedImageExtensions = [".png", ".bmp", ".jpg", ".jpeg", ".webp"];
    private const int MaxUndoSteps = 60;
    private const int MaxCachedAnimFrames = 120;
    private const double TargetFpsIntervalMs = 1000.0 / 30.0;
    private const double CruiseSpeedPxPerSec = 360.0;
    private const double CruiseEdgePauseSec = 0.50;

    private readonly bool _isInitialized;
    private readonly Lf2rBgRenderer _renderer = new();
    private readonly DebounceDispatcher _renderDebounce = new(65);
    private readonly DispatcherTimer _animTimer;
    private readonly Stopwatch _animStopwatch = new();
    private readonly DispatcherTimer _cruiseTimer;
    private readonly Stopwatch _cruiseStopwatch = new();
    private readonly Dictionary<int, CachedAnimFrame> _animFrameCache = new();
    private readonly ObservableCollection<BgLayerRow> _layerRows = new();
    private readonly Canvas _guideOverlay = new() { IsHitTestVisible = false };

    private readonly Button _btnUndo = new()
    {
        Content = "↶ 復原",
        Padding = new Thickness(7, 2, 7, 2),
        Margin = new Thickness(8, 0, 4, 0),
        ToolTip = "復原上一步動作 (Ctrl+Z)"
    };
    private readonly Button _btnRedo = new()
    {
        Content = "↷ 重做",
        Padding = new Thickness(7, 2, 7, 2),
        Margin = new Thickness(0, 0, 10, 0),
        ToolTip = "重做動作 (Ctrl+Y)"
    };
    private readonly RadioButton _rbViewportMode = new()
    {
        Content = "鏡頭視窗",
        GroupName = "BgViewMode",
        IsChecked = true,
        Margin = new Thickness(0, 0, 8, 0),
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly RadioButton _rbPanoramaMode = new()
    {
        Content = "全景總覽",
        GroupName = "BgViewMode",
        Margin = new Thickness(0, 0, 10, 0),
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly CheckBox _chkShowZBoundary = new()
    {
        Content = "行走範圍",
        IsChecked = true,
        VerticalAlignment = VerticalAlignment.Center,
        ToolTip = "顯示行走範圍 zboundary（綠色界線可直接上下拖曳）"
    };

    private readonly List<EditorSnapshot> _undoStack = new();
    private readonly List<EditorSnapshot> _redoStack = new();
    private EditorSnapshot? _pendingTextUndoSnapshot;
    private EditorSnapshot? _dragPreSnapshot;

    private Lf2rBgDocument _doc = new();
    private string? _currentBgFilePath;
    private string? _currentMapFolder;
    private string? _explicitAppRoot;
    private int _lastStageW;
    private int _lastStageH;
    private string? _lastStatusKey;
    private IReadOnlyList<RenderedLayerRect> _lastLayerBounds = Array.Empty<RenderedLayerRect>();

    private bool _isUpdatingHeader;
    private bool _isUpdatingInspector;
    private bool _isSyncingCamera;
    private bool _isUpdatingAnimTick;
    private DragTarget _dragTarget = DragTarget.None;
    private Point _dragStartStagePos;
    private int _dragStartValueA;
    private int _dragStartValueB;
    private int _cameraX;
    private int _animTick;
    private int _animStartTick;

    private double _cruisePosition;
    private int _cruiseDirection = 1;
    private double _cruisePauseRemainingSec;
    private double _lastCruiseElapsedSec;

    public BgEditorView()
    {
        InitializeComponent();
        InitViewportToolbar();

        Viewport.OverlayContent = _guideOverlay;
        LayerGrid.ItemsSource = _layerRows;

        _animTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _animTimer.Tick += AnimTimer_Tick;

        _cruiseTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _cruiseTimer.Tick += CruiseTimer_Tick;

        _isInitialized = true;
        UpdateUndoRedoButtons();
        PopulateHeaderControls();
        RebuildLayerRows(null);
        RenderNow(fitToView: true);
    }

    private void InitViewportToolbar()
    {
        _btnUndo.Click += (_, _) => Undo();
        _btnRedo.Click += (_, _) => Redo();
        _rbViewportMode.Checked += ViewOption_Changed;
        _rbPanoramaMode.Checked += ViewOption_Changed;
        _chkShowZBoundary.Checked += OverlayOption_Changed;
        _chkShowZBoundary.Unchecked += OverlayOption_Changed;

        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        panel.Children.Add(_btnUndo);
        panel.Children.Add(_btnRedo);
        panel.Children.Add(_rbViewportMode);
        panel.Children.Add(_rbPanoramaMode);
        panel.Children.Add(_chkShowZBoundary);

        Viewport.ToolbarExtraContent = panel;
    }

    private void UserControl_Unloaded(object sender, RoutedEventArgs e)
    {
        _renderDebounce.Cancel();
        StopAnimation();
        StopCruise();
        _animFrameCache.Clear();
    }

    #region Undo / Redo 復原系統

    private EditorSnapshot CaptureSnapshot() => new(
        Lf2rBgParser.Serialize(_doc),
        LayerGrid.SelectedIndex,
        _doc.Layers.Select(l => l.PendingSourcePath).ToList(),
        _doc.Layers.Select(l => l.IsLocked).ToList(),
        _doc.Layers.Select(l => l.IsVisible).ToList());

    private void PushUndoSnapshot(EditorSnapshot snapshot)
    {
        if (_undoStack.Count > 0 && _undoStack[^1].SerializedText == snapshot.SerializedText)
            return;

        _undoStack.Add(snapshot);
        if (_undoStack.Count > MaxUndoSteps)
            _undoStack.RemoveAt(0);

        _redoStack.Clear();
        UpdateUndoRedoButtons();
    }

    private void CommitPendingTextUndo()
    {
        if (_pendingTextUndoSnapshot == null)
            return;

        string nowText = Lf2rBgParser.Serialize(_doc);
        if (_pendingTextUndoSnapshot.SerializedText != nowText)
            PushUndoSnapshot(_pendingTextUndoSnapshot);

        _pendingTextUndoSnapshot = null;
    }

    private void ClearUndoHistory()
    {
        _undoStack.Clear();
        _redoStack.Clear();
        _pendingTextUndoSnapshot = null;
        _dragPreSnapshot = null;
        UpdateUndoRedoButtons();
    }

    private void ApplySnapshot(EditorSnapshot snap)
    {
        var restored = Lf2rBgParser.ParseText(snap.SerializedText);
        for (int i = 0; i < restored.Layers.Count; i++)
        {
            restored.Layers[i].PendingSourcePath = i < snap.PendingPaths.Count ? snap.PendingPaths[i] : null;
            restored.Layers[i].IsLocked = i < snap.LockStates.Count ? snap.LockStates[i] : true;
            restored.Layers[i].IsVisible = i < snap.VisibleStates.Count ? snap.VisibleStates[i] : true;
        }

        _doc = restored;
        _animFrameCache.Clear();
        _lastStatusKey = null;
        PopulateHeaderControls();
        int? sel = snap.SelectedIndex >= 0 && snap.SelectedIndex < _doc.Layers.Count
            ? snap.SelectedIndex
            : (_doc.Layers.Count > 0 ? 0 : null);
        RebuildLayerRows(sel);
        RenderNow(fitToView: false);
        UpdateUndoRedoButtons();
    }

    private void Undo()
    {
        CommitPendingTextUndo();
        if (_undoStack.Count == 0) return;

        var current = CaptureSnapshot();
        var prev = _undoStack[^1];
        _undoStack.RemoveAt(_undoStack.Count - 1);
        _redoStack.Add(current);
        ApplySnapshot(prev);
    }

    private void Redo()
    {
        if (_redoStack.Count == 0) return;

        var current = CaptureSnapshot();
        var next = _redoStack[^1];
        _redoStack.RemoveAt(_redoStack.Count - 1);
        _undoStack.Add(current);
        ApplySnapshot(next);
    }

    private void UpdateUndoRedoButtons()
    {
        _btnUndo.IsEnabled = _undoStack.Count > 0;
        _btnRedo.IsEnabled = _redoStack.Count > 0;
    }

    private void UserControl_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) != ModifierKeys.Control)
            return;

        if (Keyboard.FocusedElement is TextBox)
            return;

        if (e.Key == Key.Z)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift)
                Redo();
            else
                Undo();
            e.Handled = true;
        }
        else if (e.Key == Key.Y)
        {
            Redo();
            e.Handled = true;
        }
    }

    private void EditableTextBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!_isInitialized) return;
        _pendingTextUndoSnapshot ??= CaptureSnapshot();
    }

    #endregion

    #region 開啟、新建、匯入圖片與儲存

    private void UserControl_DragOver(object sender, DragEventArgs e)
        => FileDropHelper.HandleDragOver(e, allowFiles: true, allowDirectories: true,
            ".txt", ".png", ".bmp", ".jpg", ".jpeg", ".webp");

    private void UserControl_Drop(object sender, DragEventArgs e)
    {
        var droppedImages = FileDropHelper.GetDroppedFiles(e, SupportedImageExtensions);
        if (droppedImages.Count > 0)
        {
            ImportImagesAsLayers(droppedImages);
            return;
        }

        if (!FileDropHelper.TryGetDroppedPath(e, out string path, out bool isDir,
                allowFiles: true, allowDirectories: true, ".txt"))
            return;

        if (isDir)
            OpenMapFolder(path);
        else
            LoadBgFile(path);
    }

    private void BtnOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "選擇地圖資料夾（例如 _res_bg\\lf）"
        };

        if (!string.IsNullOrWhiteSpace(_explicitAppRoot))
        {
            string resBg = System.IO.Path.Combine(_explicitAppRoot, "_res_bg");
            dialog.InitialDirectory = Directory.Exists(resBg) ? resBg : _explicitAppRoot;
        }

        if (dialog.ShowDialog() == true)
            OpenMapFolder(dialog.FolderName);
    }

    private void OpenMapFolder(string folderPath)
    {
        string? bgFile = Lf2rBgParser.FindBgFileInFolder(folderPath);
        if (bgFile != null)
        {
            LoadBgFile(bgFile);
            return;
        }

        var ans = MessageBox.Show(
            $"資料夾內找不到 bg_x3.txt / bg.txt：\n{folderPath}\n\n要直接在此建立初始範本 bg_x3.txt 嗎？",
            "建立範本",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (ans == MessageBoxResult.Yes)
        {
            string name = new DirectoryInfo(folderPath).Name;
            string created = Lf2rBgRenderer.CreateNewMapFolder(folderPath, name);
            LoadBgFile(created);
        }
    }

    private void BtnNewMap_Click(object sender, RoutedEventArgs e)
    {
        var folderDialog = new OpenFolderDialog
        {
            Title = "選擇新地圖要建立在哪個目錄下（通常是 _res_bg）"
        };

        if (!string.IsNullOrWhiteSpace(_explicitAppRoot))
        {
            string resBg = System.IO.Path.Combine(_explicitAppRoot, "_res_bg");
            folderDialog.InitialDirectory = Directory.Exists(resBg) ? resBg : _explicitAppRoot;
        }

        if (folderDialog.ShowDialog() != true)
            return;

        string? mapName = PromptMapName("new_map");
        if (string.IsNullOrWhiteSpace(mapName))
            return;

        string targetFolder = System.IO.Path.Combine(folderDialog.FolderName, mapName);
        if (Directory.Exists(targetFolder) && Lf2rBgParser.FindBgFileInFolder(targetFolder) != null)
        {
            var ans = MessageBox.Show(
                $"資料夾 {mapName} 內已存在地圖設定檔，要直接開啟它嗎？",
                "資料夾已存在",
                MessageBoxButton.YesNo,
                MessageBoxImage.Information);
            if (ans == MessageBoxResult.Yes)
                OpenMapFolder(targetFolder);
            return;
        }

        try
        {
            string createdBg = Lf2rBgRenderer.CreateNewMapFolder(targetFolder, mapName);
            LoadBgFile(createdBg);
            _lastStatusKey = null;
            StatusBannerHelper.SetSuccess(StatusBanner, TxtStatus,
                $"已建立新地圖範本：{targetFolder}（可把圖片拖進視窗匯入）");
        }
        catch (Exception ex)
        {
            _lastStatusKey = null;
            StatusBannerHelper.SetError(StatusBanner, TxtStatus, $"建立新地圖失敗：{ex.Message}");
        }
    }

    private void BtnReload_Click(object sender, RoutedEventArgs e)
    {
        _renderer.ClearCache();
        _animFrameCache.Clear();
        _lastStatusKey = null;
        if (!string.IsNullOrWhiteSpace(_currentBgFilePath) && File.Exists(_currentBgFilePath))
            LoadBgFile(_currentBgFilePath);
        else
            RenderNow(fitToView: false);
    }

    private void LoadBgFile(string filePath)
    {
        try
        {
            StopCruise();
            var parsed = Lf2rBgParser.ParseFile(filePath);
            _doc = parsed;
            _currentBgFilePath = filePath;
            _currentMapFolder = System.IO.Path.GetDirectoryName(filePath);
            _explicitAppRoot = Lf2rBgParser.ResolveAppRoot(filePath);
            TxtBgFilePath.Text = filePath;
            _lastStatusKey = null;

            ClearUndoHistory();
            _renderer.ClearCache();
            _animFrameCache.Clear();
            PopulateHeaderControls();
            RebuildLayerRows(_doc.Layers.Count > 0 ? 0 : null);
            RenderNow(fitToView: true);
        }
        catch (Exception ex)
        {
            _lastStatusKey = null;
            StatusBannerHelper.SetError(StatusBanner, TxtStatus, $"讀取地圖失敗：{ex.Message}");
        }
    }

    private void BtnImportImages_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "匯入圖片成為圖層（儲存時會自動複製進地圖資料夾）",
            Multiselect = true,
            InitialDirectory = _currentMapFolder ?? string.Empty,
            Filter = "圖片檔案 (*.png;*.bmp;*.jpg;*.webp)|*.png;*.bmp;*.jpg;*.webp|所有檔案 (*.*)|*.*"
        };

        if (dialog.ShowDialog() == true && dialog.FileNames.Length > 0)
            ImportImagesAsLayers(dialog.FileNames);
    }

    private void ImportImagesAsLayers(IReadOnlyList<string> filePaths)
    {
        CommitPendingTextUndo();
        var preSnap = CaptureSnapshot();

        int insertIdx = LayerGrid.SelectedIndex >= 0 ? LayerGrid.SelectedIndex + 1 : _doc.Layers.Count;
        int importedCount = 0;

        foreach (string srcPath in filePaths)
        {
            if (!File.Exists(srcPath)) continue;

            SkiaImageHelper.TryGetDimensions(srcPath, out int pxW, out _);
            int upscale = Math.Max(1, _doc.Upscale);
            int logicalW = pxW > 0 ? Math.Max(794, pxW / upscale) : _doc.Width;

            bool isInsideCurrentFolder = !string.IsNullOrWhiteSpace(_currentMapFolder) &&
                string.Equals(
                    System.IO.Path.GetFullPath(System.IO.Path.GetDirectoryName(srcPath) ?? string.Empty),
                    System.IO.Path.GetFullPath(_currentMapFolder),
                    StringComparison.OrdinalIgnoreCase);

            string relPath;
            string? pendingPath = null;

            if (isInsideCurrentFolder)
            {
                relPath = Lf2rBgParser.ToRelativeAssetPath(srcPath, _currentBgFilePath, _explicitAppRoot);
            }
            else
            {
                string folderToken = !string.IsNullOrWhiteSpace(_currentMapFolder)
                    ? new DirectoryInfo(_currentMapFolder).Name
                    : (string.IsNullOrWhiteSpace(_doc.Name) ? "New_Map" : _doc.Name.Trim());
                string noExt = System.IO.Path.GetFileNameWithoutExtension(srcPath);
                relPath = $"_res_bg/{folderToken}/{noExt}";
                pendingPath = srcPath;
            }

            var layer = new Lf2rBgLayer
            {
                ImagePath = relPath,
                PendingSourcePath = pendingPath,
                IsVisible = true,
                IsLocked = false,
                Transparency = 0,
                Width = Math.Min(_doc.Width, logicalW),
                X = 0,
                Y = 128
            };

            _doc.Layers.Insert(insertIdx, layer);
            insertIdx++;
            importedCount++;
        }

        if (importedCount == 0) return;

        _animFrameCache.Clear();
        _lastStatusKey = null;
        PushUndoSnapshot(preSnap);
        RebuildLayerRows(insertIdx - 1);
        RenderNow(fitToView: false);

        int pendingTotal = _doc.Layers.Count(l => !string.IsNullOrWhiteSpace(l.PendingSourcePath));
        if (pendingTotal > 0)
        {
            _lastStatusKey = null;
            StatusBannerHelper.SetSuccess(StatusBanner, TxtStatus,
                $"已匯入 {importedCount} 張圖片（新層預設解鎖可直接拖移；有 {pendingTotal} 張外部圖待存檔自動複製進資料夾）。");
        }
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        CommitPendingTextUndo();
        if (string.IsNullOrWhiteSpace(_currentBgFilePath))
        {
            BtnSaveAs_Click(sender, e);
            return;
        }

        SaveToPath(_currentBgFilePath);
    }

    private void BtnSaveAs_Click(object sender, RoutedEventArgs e)
    {
        CommitPendingTextUndo();
        var dialog = new SaveFileDialog
        {
            InitialDirectory = _currentMapFolder ?? string.Empty,
            FileName = !string.IsNullOrWhiteSpace(_currentBgFilePath)
                ? System.IO.Path.GetFileName(_currentBgFilePath)
                : "bg_x3.txt",
            Filter = "文字檔案 (*.txt)|*.txt"
        };

        if (dialog.ShowDialog() == true)
        {
            _currentBgFilePath = dialog.FileName;
            _currentMapFolder = System.IO.Path.GetDirectoryName(dialog.FileName);
            _explicitAppRoot = Lf2rBgParser.ResolveAppRoot(dialog.FileName);
            TxtBgFilePath.Text = dialog.FileName;
            SaveToPath(dialog.FileName);
        }
    }

    private void SaveToPath(string targetPath)
    {
        try
        {
            string targetFolder = System.IO.Path.GetDirectoryName(targetPath)!;
            Directory.CreateDirectory(targetFolder);

            int copiedCount = 0;
            foreach (var layer in _doc.Layers)
            {
                if (string.IsNullOrWhiteSpace(layer.PendingSourcePath) || !File.Exists(layer.PendingSourcePath))
                    continue;

                string fileName = System.IO.Path.GetFileName(layer.PendingSourcePath);
                string destPath = System.IO.Path.Combine(targetFolder, fileName);

                if (!string.Equals(
                        System.IO.Path.GetFullPath(layer.PendingSourcePath),
                        System.IO.Path.GetFullPath(destPath),
                        StringComparison.OrdinalIgnoreCase))
                {
                    File.Copy(layer.PendingSourcePath, destPath, overwrite: true);
                    copiedCount++;
                }

                layer.ImagePath = Lf2rBgParser.ToRelativeAssetPath(destPath, targetPath, _explicitAppRoot);
                layer.PendingSourcePath = null;
            }

            string text = Lf2rBgParser.Serialize(_doc);
            File.WriteAllText(targetPath, text, new UTF8Encoding(false));

            foreach (var row in _layerRows)
                row.NotifyAll();
            if (LayerGrid.SelectedItem is BgLayerRow selectedRow)
                PopulateInspector(selectedRow.Layer);

            SaveFeedbackHelper.ShowSavedFeedback(BtnSave);
            _lastStatusKey = null;
            string extraMsg = copiedCount > 0 ? $"（已自動複製 {copiedCount} 張圖片至資料夾）" : string.Empty;
            StatusBannerHelper.SetSuccess(StatusBanner, TxtStatus, $"已儲存：{targetPath}{extraMsg}");
        }
        catch (Exception ex)
        {
            _lastStatusKey = null;
            StatusBannerHelper.SetError(StatusBanner, TxtStatus, $"儲存失敗：{ex.Message}");
        }
    }

    private void BtnOpenLocation_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_currentBgFilePath) && File.Exists(_currentBgFilePath))
            SaveFeedbackHelper.OpenOutputLocation(_currentBgFilePath, selectFile: true);
        else
            StatusBannerHelper.SetWarning(StatusBanner, TxtStatus, "尚未開啟本機檔案。");
    }

    private void BtnCopyTxt_Click(object sender, RoutedEventArgs e)
    {
        string text = Lf2rBgParser.Serialize(_doc);
        if (!ClipboardHelper.CopyWithFeedback(text, BtnCopyTxt))
            StatusBannerHelper.SetError(StatusBanner, TxtStatus, "複製到剪貼簿失敗。");
    }

    #endregion

    #region 地圖全域屬性與進階摺疊

    private void BtnToggleAdvanced_Click(object sender, RoutedEventArgs e)
    {
        bool open = PanelAdvancedHeader.Visibility != Visibility.Visible;
        PanelAdvancedHeader.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        BtnToggleAdvanced.Content = open ? "進階設定 ▴" : "進階設定 ▾";
    }

    private void PopulateHeaderControls()
    {
        _isUpdatingHeader = true;
        try
        {
            TxtMapName.Text = _doc.Name;
            TxtMapWidth.Text = _doc.Width.ToString(CultureInfo.InvariantCulture);
            TxtZMin.Text = _doc.ZBoundaryMin.ToString(CultureInfo.InvariantCulture);
            TxtZMax.Text = _doc.ZBoundaryMax.ToString(CultureInfo.InvariantCulture);
            TxtUpscale.Text = Math.Max(1, _doc.Upscale).ToString(CultureInfo.InvariantCulture);
            TxtShadowPath.Text = _doc.ShadowPath;
            TxtShadowW.Text = _doc.ShadowWidth.ToString(CultureInfo.InvariantCulture);
            TxtShadowH.Text = _doc.ShadowHeight.ToString(CultureInfo.InvariantCulture);
            UpdateCameraBounds();
        }
        finally
        {
            _isUpdatingHeader = false;
        }
    }

    private void HeaderInput_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_isInitialized || _isUpdatingHeader) return;

        _doc.Name = TxtMapName.Text.Trim();
        _doc.ShadowPath = TxtShadowPath.Text.Trim();

        bool needRender = false;
        if (TryParseInt(TxtMapWidth.Text, out int w) && w >= 794)
        {
            _doc.Width = w;
            UpdateCameraBounds();
            needRender = true;
        }
        if (TryParseInt(TxtZMin.Text, out int z1))
        {
            _doc.ZBoundaryMin = Math.Clamp(z1, 0, 550);
            DrawGuidesOverlay();
        }
        if (TryParseInt(TxtZMax.Text, out int z2))
        {
            _doc.ZBoundaryMax = Math.Clamp(z2, 0, 550);
            DrawGuidesOverlay();
        }
        if (TryParseInt(TxtUpscale.Text, out int up) && up >= 1 && up <= 16)
        {
            _doc.Upscale = up;
            if (LayerGrid.SelectedItem is BgLayerRow row)
                UpdateRightEdgeHint(row.Layer);
            needRender = true;
        }
        if (TryParseInt(TxtShadowW.Text, out int sw) && sw >= 1)
            _doc.ShadowWidth = sw;
        if (TryParseInt(TxtShadowH.Text, out int sh) && sh >= 1)
            _doc.ShadowHeight = sh;

        if (needRender)
            ScheduleRender();
    }

    private void HeaderText_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        CommitPendingTextUndo();
    }

    private void LayerText_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        CommitPendingTextUndo();
    }

    private void NumericBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        CommitPendingTextUndo();
        PopulateHeaderControls();
        if (LayerGrid.SelectedItem is BgLayerRow row)
            PopulateInspector(row.Layer);
    }

    private void UpdateCameraBounds()
    {
        int maxCam = Math.Max(0, _doc.Width - Lf2rBgRenderer.ScreenLogicalWidth);
        _isSyncingCamera = true;
        try
        {
            SldCameraX.Maximum = maxCam;
            _cameraX = Math.Clamp(_cameraX, 0, maxCam);
            SldCameraX.Value = _cameraX;
            TxtCameraX.Text = _cameraX.ToString(CultureInfo.InvariantCulture);
        }
        finally
        {
            _isSyncingCamera = false;
        }
    }

    #endregion

    #region 圖層清單、顯示/鎖定開關與屬性編輯

    private void RebuildLayerRows(int? selectIndex)
    {
        _layerRows.Clear();
        for (int i = 0; i < _doc.Layers.Count; i++)
            _layerRows.Add(new BgLayerRow(i, _doc.Layers[i]));

        if (selectIndex.HasValue && selectIndex.Value >= 0 && selectIndex.Value < _layerRows.Count)
            LayerGrid.SelectedIndex = selectIndex.Value;
        else
            PopulateInspector(null);
    }

    private void LayerGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized) return;
        var row = LayerGrid.SelectedItem as BgLayerRow;
        PopulateInspector(row?.Layer);
        DrawGuidesOverlay();
    }

    private void BtnToggleRowVisible_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.DataContext is not BgLayerRow row)
            return;

        row.Layer.IsVisible = !row.Layer.IsVisible;
        row.NotifyAll();
        _animFrameCache.Clear();
        RenderNow(fitToView: false);
    }

    private void BtnShowAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _layerRows)
        {
            row.Layer.IsVisible = true;
            row.NotifyAll();
        }
        _animFrameCache.Clear();
        RenderNow(fitToView: false);
    }

    private void BtnToggleRowLock_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.DataContext is not BgLayerRow row)
            return;

        row.Layer.IsLocked = !row.Layer.IsLocked;
        row.NotifyAll();
        DrawGuidesOverlay();
    }

    private void BtnLockAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _layerRows)
        {
            row.Layer.IsLocked = true;
            row.NotifyAll();
        }
        DrawGuidesOverlay();
    }

    private void BtnUnlockAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _layerRows)
        {
            row.Layer.IsLocked = false;
            row.NotifyAll();
        }
        DrawGuidesOverlay();
    }

    private void PopulateInspector(Lf2rBgLayer? layer)
    {
        _isUpdatingInspector = true;
        try
        {
            InspectorCard.IsEnabled = layer != null;
            if (layer == null)
            {
                TxtLayerImagePath.Text = string.Empty;
                ChkIsRect.IsChecked = false;
                ChkHasAnim.IsChecked = false;
                UpdateInspectorFieldStates();
                UpdateRightEdgeHint(null);
                return;
            }

            TxtLayerImagePath.Text = layer.ImagePath;
            TxtLayerX.Text = layer.X.ToString(CultureInfo.InvariantCulture);
            TxtLayerY.Text = layer.Y.ToString(CultureInfo.InvariantCulture);
            TxtLayerWidth.Text = layer.Width.ToString(CultureInfo.InvariantCulture);
            TxtLayerLoop.Text = (layer.Loop ?? 0).ToString(CultureInfo.InvariantCulture);
            ChkLayerTransparency.IsChecked = (layer.Transparency ?? 0) == 1;

            bool hasAnim = layer.Cc is > 0;
            ChkHasAnim.IsChecked = hasAnim;
            TxtLayerCc.Text = (layer.Cc ?? 18).ToString(CultureInfo.InvariantCulture);
            TxtLayerC1.Text = (layer.C1 ?? 0).ToString(CultureInfo.InvariantCulture);
            TxtLayerC2.Text = (layer.C2 ?? 1).ToString(CultureInfo.InvariantCulture);

            bool isRect = layer.RectColor565.HasValue;
            ChkIsRect.IsChecked = isRect;
            int rectVal = layer.RectColor565 ?? 4706;
            TxtLayerRect.Text = rectVal.ToString(CultureInfo.InvariantCulture);
            TxtLayerHeight.Text = (layer.Height ?? 172).ToString(CultureInfo.InvariantCulture);
            UpdateRectHexDisplay(rectVal);
            UpdateInspectorFieldStates();
            UpdateRightEdgeHint(layer);
        }
        finally
        {
            _isUpdatingInspector = false;
        }
    }

    private void UpdateInspectorFieldStates()
    {
        bool isRect = ChkIsRect.IsChecked == true;
        PanelRect.Visibility = isRect ? Visibility.Visible : Visibility.Collapsed;
        TxtLayerLoop.IsEnabled = !isRect;
        ChkLayerTransparency.IsEnabled = !isRect;

        ChkHasAnim.IsEnabled = !isRect;
        bool showAnim = !isRect && ChkHasAnim.IsChecked == true;
        PanelAnim.Visibility = showAnim ? Visibility.Visible : Visibility.Collapsed;
        TxtNoAnimHint.Visibility = !isRect && !showAnim ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateRightEdgeHint(Lf2rBgLayer? layer)
    {
        if (layer == null || layer.RectColor565.HasValue)
        {
            TxtRightEdgeHint.Text = string.Empty;
            BtnSnapRightEdge.Visibility = Visibility.Collapsed;
            return;
        }

        if (layer.Loop is > 0)
        {
            TxtRightEdgeHint.Text = $"已設 loop {layer.Loop}（水平重複平鋪，不會露白）";
            TxtRightEdgeHint.Foreground = new SolidColorBrush(Color.FromRgb(154, 154, 166));
            BtnSnapRightEdge.Visibility = Visibility.Collapsed;
            return;
        }

        if (!Lf2rBgRenderer.TryGetLayerLogicalWidth(
                layer, _currentBgFilePath, _explicitAppRoot, Math.Max(1, _doc.Upscale), out int imgLogicalW))
        {
            TxtRightEdgeHint.Text = string.Empty;
            BtnSnapRightEdge.Visibility = Visibility.Collapsed;
            return;
        }

        int maxSafeWidth = layer.X + imgLogicalW;
        int shortage = layer.Width - maxSafeWidth;
        int moveDist = layer.Width - Lf2rBgRenderer.ScreenLogicalWidth;

        if (shortage > 0)
        {
            TxtRightEdgeHint.Text = $"⚠ 若右側沒接圖，鏡頭到底會少 {shortage} px（不露白建議 ≦ {maxSafeWidth}）";
            TxtRightEdgeHint.Foreground = new SolidColorBrush(Color.FromRgb(255, 183, 77));
            BtnSnapRightEdge.Tag = maxSafeWidth;
            BtnSnapRightEdge.Visibility = Visibility.Visible;
        }
        else if (shortage == 0)
        {
            TxtRightEdgeHint.Text = $"右緣剛好切齊最右端（全程移動 {moveDist:+#;-#;0} px）";
            TxtRightEdgeHint.Foreground = new SolidColorBrush(Color.FromRgb(129, 199, 132));
            BtnSnapRightEdge.Visibility = Visibility.Collapsed;
        }
        else
        {
            TxtRightEdgeHint.Text = $"右緣可覆蓋到底（餘 {-shortage} px｜全程移動 {moveDist:+#;-#;0} px）";
            TxtRightEdgeHint.Foreground = new SolidColorBrush(Color.FromRgb(154, 154, 166));
            BtnSnapRightEdge.Tag = maxSafeWidth;
            BtnSnapRightEdge.Visibility = Visibility.Visible;
        }
    }

    private void BtnSnapRightEdge_Click(object sender, RoutedEventArgs e)
    {
        if (LayerGrid.SelectedItem is not BgLayerRow) return;
        if (BtnSnapRightEdge.Tag is not int targetWidth) return;

        CommitPendingTextUndo();
        PushUndoSnapshot(CaptureSnapshot());
        TxtLayerWidth.Text = Math.Max(0, targetWidth).ToString(CultureInfo.InvariantCulture);
    }

    private void LayerInput_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_isInitialized || _isUpdatingInspector) return;
        if (LayerGrid.SelectedItem is not BgLayerRow row) return;

        var layer = row.Layer;
        if (sender == TxtLayerImagePath)
        {
            layer.ImagePath = TxtLayerImagePath.Text.Trim();
            layer.PendingSourcePath = null;
        }

        if (TryParseInt(TxtLayerX.Text, out int x)) layer.X = x;
        if (TryParseInt(TxtLayerY.Text, out int y)) layer.Y = y;
        if (TryParseInt(TxtLayerWidth.Text, out int w) && w >= 0) layer.Width = w;
        if (TryParseInt(TxtLayerLoop.Text, out int loop)) layer.Loop = loop > 0 ? loop : null;

        if (ChkHasAnim.IsChecked == true && ChkIsRect.IsChecked != true)
        {
            if (TryParseInt(TxtLayerCc.Text, out int cc) && cc > 0) layer.Cc = cc;
            if (TryParseInt(TxtLayerC1.Text, out int c1)) layer.C1 = c1;
            if (TryParseInt(TxtLayerC2.Text, out int c2)) layer.C2 = c2;
        }

        if (ChkIsRect.IsChecked == true)
        {
            if (TryParseInt(TxtLayerRect.Text, out int rect))
            {
                layer.RectColor565 = Math.Clamp(rect, 0, 65535);
                UpdateRectHexDisplay(layer.RectColor565.Value);
            }
            if (TryParseInt(TxtLayerHeight.Text, out int h) && h > 0) layer.Height = h;
        }

        UpdateRightEdgeHint(layer);
        row.NotifyAll();
        ScheduleRender();
    }

    private void LayerCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _isUpdatingInspector) return;
        if (LayerGrid.SelectedItem is not BgLayerRow row) return;

        CommitPendingTextUndo();
        PushUndoSnapshot(CaptureSnapshot());

        var layer = row.Layer;
        if (sender == ChkIsRect)
        {
            if (ChkIsRect.IsChecked == true)
            {
                layer.RectColor565 = TryParseInt(TxtLayerRect.Text, out int r) ? Math.Clamp(r, 0, 65535) : 4706;
                layer.Height = TryParseInt(TxtLayerHeight.Text, out int h) && h > 0 ? h : 172;
            }
            else
            {
                layer.RectColor565 = null;
                layer.Height = null;
            }
        }
        else if (sender == ChkLayerTransparency)
        {
            layer.Transparency = ChkLayerTransparency.IsChecked == true ? 1 : 0;
        }
        else if (sender == ChkHasAnim)
        {
            if (ChkHasAnim.IsChecked == true)
            {
                layer.Cc = TryParseInt(TxtLayerCc.Text, out int cc) && cc > 0 ? cc : 18;
                layer.C1 = TryParseInt(TxtLayerC1.Text, out int c1) ? c1 : 0;
                layer.C2 = TryParseInt(TxtLayerC2.Text, out int c2) ? c2 : 1;
            }
            else
            {
                layer.Cc = null;
                layer.C1 = null;
                layer.C2 = null;
            }
        }

        UpdateInspectorFieldStates();
        UpdateRightEdgeHint(layer);
        row.NotifyAll();
        ScheduleRender();
    }

    private void TxtRectHex_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _isUpdatingInspector) return;
        if (Lf2rBgParser.TryParseHexRgb(TxtRectHex.Text, out byte r, out byte g, out byte b))
            TxtLayerRect.Text = Lf2rBgParser.EncodeRgb565(r, g, b).ToString(CultureInfo.InvariantCulture);
        else if (TryParseInt(TxtLayerRect.Text, out int c565))
            UpdateRectHexDisplay(c565);

        CommitPendingTextUndo();
    }

    private void UpdateRectHexDisplay(int color565)
    {
        var (r, g, b) = Lf2rBgParser.DecodeRgb565(color565);
        RectSwatch.Background = new SolidColorBrush(Color.FromRgb(r, g, b));
        if (!TxtRectHex.IsKeyboardFocusWithin)
            TxtRectHex.Text = $"#{r:X2}{g:X2}{b:X2}";
    }

    private void BtnBrowseLayerImage_Click(object sender, RoutedEventArgs e)
    {
        if (LayerGrid.SelectedItem is not BgLayerRow row) return;

        var dialog = new OpenFileDialog
        {
            Title = "選擇圖層圖片",
            InitialDirectory = _currentMapFolder ?? string.Empty,
            Filter = "圖片檔案 (*.png;*.bmp;*.jpg;*.webp)|*.png;*.bmp;*.jpg;*.webp|所有檔案 (*.*)|*.*"
        };

        if (dialog.ShowDialog() != true)
            return;

        CommitPendingTextUndo();
        PushUndoSnapshot(CaptureSnapshot());

        string srcPath = dialog.FileName;
        bool isInsideCurrentFolder = !string.IsNullOrWhiteSpace(_currentMapFolder) &&
            string.Equals(
                System.IO.Path.GetFullPath(System.IO.Path.GetDirectoryName(srcPath) ?? string.Empty),
                System.IO.Path.GetFullPath(_currentMapFolder),
                StringComparison.OrdinalIgnoreCase);

        _isUpdatingInspector = true;
        try
        {
            if (isInsideCurrentFolder)
            {
                row.Layer.PendingSourcePath = null;
                row.Layer.ImagePath = Lf2rBgParser.ToRelativeAssetPath(srcPath, _currentBgFilePath, _explicitAppRoot);
            }
            else
            {
                string folderToken = !string.IsNullOrWhiteSpace(_currentMapFolder)
                    ? new DirectoryInfo(_currentMapFolder).Name
                    : (string.IsNullOrWhiteSpace(_doc.Name) ? "New_Map" : _doc.Name.Trim());
                row.Layer.PendingSourcePath = srcPath;
                row.Layer.ImagePath = $"_res_bg/{folderToken}/{System.IO.Path.GetFileNameWithoutExtension(srcPath)}";
            }
            TxtLayerImagePath.Text = row.Layer.ImagePath;
            UpdateRightEdgeHint(row.Layer);
            row.NotifyAll();
        }
        finally
        {
            _isUpdatingInspector = false;
        }

        _animFrameCache.Clear();
        RenderNow(fitToView: false);
    }

    private void BtnAddLayer_Click(object sender, RoutedEventArgs e)
    {
        CommitPendingTextUndo();
        PushUndoSnapshot(CaptureSnapshot());

        var newLayer = new Lf2rBgLayer
        {
            ImagePath = "_res_bg/new_layer_x3",
            IsVisible = true,
            IsLocked = false,
            Transparency = 0,
            Width = _doc.Width,
            X = 0,
            Y = 128
        };

        int insertIdx = LayerGrid.SelectedIndex >= 0 ? LayerGrid.SelectedIndex + 1 : _doc.Layers.Count;
        _doc.Layers.Insert(insertIdx, newLayer);
        RebuildLayerRows(insertIdx);
        ScheduleRender();
    }

    private void BtnDuplicateLayer_Click(object sender, RoutedEventArgs e)
    {
        int idx = LayerGrid.SelectedIndex;
        if (idx < 0 || idx >= _doc.Layers.Count) return;

        CommitPendingTextUndo();
        PushUndoSnapshot(CaptureSnapshot());

        var copy = _doc.Layers[idx].Clone();
        copy.IsLocked = false;
        _doc.Layers.Insert(idx + 1, copy);
        RebuildLayerRows(idx + 1);
        ScheduleRender();
    }

    private void BtnDeleteLayer_Click(object sender, RoutedEventArgs e)
    {
        int idx = LayerGrid.SelectedIndex;
        if (idx < 0 || idx >= _doc.Layers.Count) return;

        CommitPendingTextUndo();
        PushUndoSnapshot(CaptureSnapshot());

        _doc.Layers.RemoveAt(idx);
        int nextIdx = Math.Clamp(idx, 0, Math.Max(0, _doc.Layers.Count - 1));
        RebuildLayerRows(_doc.Layers.Count > 0 ? nextIdx : null);
        ScheduleRender();
    }

    private void BtnMoveUp_Click(object sender, RoutedEventArgs e)
    {
        int idx = LayerGrid.SelectedIndex;
        if (idx <= 0 || idx >= _doc.Layers.Count) return;

        CommitPendingTextUndo();
        PushUndoSnapshot(CaptureSnapshot());

        (_doc.Layers[idx - 1], _doc.Layers[idx]) = (_doc.Layers[idx], _doc.Layers[idx - 1]);
        RebuildLayerRows(idx - 1);
        ScheduleRender();
    }

    private void BtnMoveDown_Click(object sender, RoutedEventArgs e)
    {
        int idx = LayerGrid.SelectedIndex;
        if (idx < 0 || idx >= _doc.Layers.Count - 1) return;

        CommitPendingTextUndo();
        PushUndoSnapshot(CaptureSnapshot());

        (_doc.Layers[idx + 1], _doc.Layers[idx]) = (_doc.Layers[idx], _doc.Layers[idx + 1]);
        RebuildLayerRows(idx + 1);
        ScheduleRender();
    }

    #endregion

    #region 鏡頭巡航、30 FPS 動畫與實色像素穿透拖曳

    private void ViewOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        _animFrameCache.Clear();
        RenderNow(fitToView: true);
    }

    private void OverlayOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        DrawGuidesOverlay();
    }

    private void SldCameraX_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isInitialized || _isSyncingCamera) return;
        StopCruise();

        int nextCam = (int)Math.Round(e.NewValue);
        if (nextCam == _cameraX)
            return;

        _isSyncingCamera = true;
        try
        {
            _cameraX = nextCam;
            TxtCameraX.Text = _cameraX.ToString(CultureInfo.InvariantCulture);
        }
        finally
        {
            _isSyncingCamera = false;
        }

        _animFrameCache.Clear();
        RenderNow(fitToView: false);
    }

    private void TxtCameraX_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isInitialized || _isSyncingCamera) return;
        if (!TryParseInt(TxtCameraX.Text, out int val)) return;

        StopCruise();
        _isSyncingCamera = true;
        try
        {
            int maxCam = Math.Max(0, _doc.Width - Lf2rBgRenderer.ScreenLogicalWidth);
            _cameraX = Math.Clamp(val, 0, maxCam);
            SldCameraX.Value = _cameraX;
        }
        finally
        {
            _isSyncingCamera = false;
        }
        ScheduleRender();
    }

    private void BtnCruiseCamera_Click(object sender, RoutedEventArgs e)
    {
        if (_cruiseTimer.IsEnabled)
            StopCruise();
        else
            StartCruise();
    }

    private void StartCruise()
    {
        int maxCam = Math.Max(0, _doc.Width - Lf2rBgRenderer.ScreenLogicalWidth);
        if (maxCam <= 0)
        {
            StatusBannerHelper.SetWarning(StatusBanner, TxtStatus, "地圖寬度小於等於 794，沒有可移動的鏡頭距離。");
            return;
        }

        _cruisePosition = Math.Clamp(_cameraX, 0, maxCam);
        _cruiseDirection = _cameraX >= maxCam ? -1 : 1;
        _cruisePauseRemainingSec = 0;
        _lastCruiseElapsedSec = 0;
        _cruiseStopwatch.Restart();
        _cruiseTimer.Start();
        BtnCruiseCamera.Content = "⏸ 停巡航";
    }

    private void StopCruise()
    {
        _cruiseTimer.Stop();
        _cruiseStopwatch.Stop();
        if (BtnCruiseCamera != null)
            BtnCruiseCamera.Content = "▶ 巡航";
    }

    private void CruiseTimer_Tick(object? sender, EventArgs e)
    {
        int maxCam = Math.Max(0, _doc.Width - Lf2rBgRenderer.ScreenLogicalWidth);
        if (maxCam <= 0)
        {
            StopCruise();
            return;
        }

        double nowSec = _cruiseStopwatch.Elapsed.TotalSeconds;
        double dt = Math.Clamp(nowSec - _lastCruiseElapsedSec, 0.0, 0.1);
        _lastCruiseElapsedSec = nowSec;

        if (_cruisePauseRemainingSec > 0)
        {
            _cruisePauseRemainingSec -= dt;
            return;
        }

        _cruisePosition += _cruiseDirection * CruiseSpeedPxPerSec * dt;
        if (_cruisePosition >= maxCam)
        {
            _cruisePosition = maxCam;
            _cruiseDirection = -1;
            _cruisePauseRemainingSec = CruiseEdgePauseSec;
        }
        else if (_cruisePosition <= 0)
        {
            _cruisePosition = 0;
            _cruiseDirection = 1;
            _cruisePauseRemainingSec = CruiseEdgePauseSec;
        }

        int nextCam = (int)Math.Round(_cruisePosition);
        if (nextCam == _cameraX)
            return;

        _cameraX = nextCam;
        _isSyncingCamera = true;
        try
        {
            SldCameraX.Value = _cameraX;
            TxtCameraX.Text = _cameraX.ToString(CultureInfo.InvariantCulture);
        }
        finally
        {
            _isSyncingCamera = false;
        }

        _animFrameCache.Clear();
        RenderNow(fitToView: false);
    }

    private void TxtAnimTick_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isInitialized || _isUpdatingAnimTick) return;
        if (!TryParseInt(TxtAnimTick.Text, out int val)) return;
        _animTick = Math.Max(0, val);
        if (_animFrameCache.TryGetValue(_animTick, out var cached))
        {
            Viewport.Source = cached.Image;
            _lastLayerBounds = cached.Bounds;
            DrawGuidesOverlay();
            return;
        }

        RenderNow(fitToView: false);
    }

    private void BtnPlayAnim_Click(object sender, RoutedEventArgs e)
    {
        if (_animTimer.IsEnabled)
            StopAnimation();
        else
            StartAnimation();
    }

    private void StartAnimation()
    {
        bool hasAnimatedLayer = _doc.Layers.Any(l => l.Cc.HasValue && l.Cc.Value > 0);
        if (!hasAnimatedLayer)
            StatusBannerHelper.SetWarning(StatusBanner, TxtStatus, "目前地圖沒有勾選「動畫 (cc / c1 / c2)」，畫面不會隨幀數變化。");

        _animStartTick = _animTick;
        _animStopwatch.Restart();
        _animTimer.Start();
        BtnPlayAnim.Content = "⏸ 暫停";
    }

    private void StopAnimation()
    {
        _animTimer.Stop();
        _animStopwatch.Stop();
        if (BtnPlayAnim != null)
            BtnPlayAnim.Content = "▶ 播放";
    }

    private void AnimTimer_Tick(object? sender, EventArgs e)
    {
        int maxCc = _doc.Layers
            .Where(l => l.Cc.HasValue && l.Cc.Value > 0)
            .Select(l => l.Cc!.Value)
            .DefaultIfEmpty(32)
            .Max();

        int elapsedTicks = (int)(_animStopwatch.Elapsed.TotalMilliseconds / TargetFpsIntervalMs);
        int nextTick = (_animStartTick + elapsedTicks) % Math.Max(1, maxCc);
        if (nextTick == _animTick)
            return;

        _animTick = nextTick;

        _isUpdatingAnimTick = true;
        try
        {
            TxtAnimTick.Text = _animTick.ToString(CultureInfo.InvariantCulture);
        }
        finally
        {
            _isUpdatingAnimTick = false;
        }

        if (!_cruiseTimer.IsEnabled && _animFrameCache.TryGetValue(_animTick, out var cached))
        {
            Viewport.Source = cached.Image;
            _lastLayerBounds = cached.Bounds;
            DrawGuidesOverlay();
            return;
        }

        RenderNow(fitToView: false, cacheAnimFrame: !_cruiseTimer.IsEnabled);
    }

    private BgRenderOptions CurrentRenderOptions() => new(
        CameraX: _cameraX,
        AnimationTick: _animTick,
        PanoramaMode: _rbPanoramaMode.IsChecked == true,
        ShowShadowSample: false,
        SelectedLayerIndex: LayerGrid.SelectedIndex >= 0 ? LayerGrid.SelectedIndex : null);

    private void Viewport_StageLeftButtonDown(object? sender, ViewportMouseEventArgs e)
    {
        Focus();
        CommitPendingTextUndo();

        var hit = HitTestDragTarget(e.StagePosition, out int? hitLayerIndex);
        if (hit == DragTarget.None)
            return;

        _dragPreSnapshot = CaptureSnapshot();
        _dragTarget = hit;
        _dragStartStagePos = e.StagePosition;

        if (hit == DragTarget.ZMin)
        {
            _dragStartValueA = _doc.ZBoundaryMin;
        }
        else if (hit == DragTarget.ZMax)
        {
            _dragStartValueA = _doc.ZBoundaryMax;
        }
        else
        {
            if (hitLayerIndex.HasValue && hitLayerIndex.Value != LayerGrid.SelectedIndex)
                LayerGrid.SelectedIndex = hitLayerIndex.Value;

            if (LayerGrid.SelectedItem is BgLayerRow row)
            {
                if (hit == DragTarget.LayerWidth)
                    _dragStartValueA = row.Layer.Width;
                else if (hit == DragTarget.LayerHeight)
                    _dragStartValueA = row.Layer.Height ?? 172;
                else
                {
                    _dragStartValueA = row.Layer.X;
                    _dragStartValueB = row.Layer.Y;
                }
            }
        }

        Viewport.CaptureViewportMouse();
        e.Handled = true;
    }

    private void Viewport_StageMouseMove(object? sender, ViewportMouseEventArgs e)
    {
        if (_dragTarget == DragTarget.None)
        {
            var hover = HitTestDragTarget(e.StagePosition, out _);
            Viewport.SetViewportCursor(hover switch
            {
                DragTarget.ZMin or DragTarget.ZMax or DragTarget.LayerHeight => Cursors.SizeNS,
                DragTarget.LayerWidth => Cursors.SizeWE,
                DragTarget.LayerMove => Cursors.SizeAll,
                _ => null
            });
            return;
        }

        double dx = e.StagePosition.X - _dragStartStagePos.X;
        double dy = e.StagePosition.Y - _dragStartStagePos.Y;

        if (_dragTarget == DragTarget.ZMin)
        {
            int next = Math.Clamp(_dragStartValueA + (int)Math.Round(dy), 0, Math.Max(0, _doc.ZBoundaryMax - 5));
            _doc.ZBoundaryMin = next;
            _isUpdatingHeader = true;
            TxtZMin.Text = next.ToString(CultureInfo.InvariantCulture);
            _isUpdatingHeader = false;
            DrawGuidesOverlay();
            e.Handled = true;
            return;
        }

        if (_dragTarget == DragTarget.ZMax)
        {
            int next = Math.Clamp(_dragStartValueA + (int)Math.Round(dy), Math.Min(550, _doc.ZBoundaryMin + 5), 550);
            _doc.ZBoundaryMax = next;
            _isUpdatingHeader = true;
            TxtZMax.Text = next.ToString(CultureInfo.InvariantCulture);
            _isUpdatingHeader = false;
            DrawGuidesOverlay();
            e.Handled = true;
            return;
        }

        if (LayerGrid.SelectedItem is not BgLayerRow row)
            return;

        _isUpdatingInspector = true;
        try
        {
            if (_dragTarget == DragTarget.LayerWidth)
            {
                row.Layer.Width = Math.Max(10, _dragStartValueA + (int)Math.Round(dx));
                TxtLayerWidth.Text = row.Layer.Width.ToString(CultureInfo.InvariantCulture);
            }
            else if (_dragTarget == DragTarget.LayerHeight && row.Layer.RectColor565.HasValue)
            {
                row.Layer.Height = Math.Max(10, _dragStartValueA + (int)Math.Round(dy));
                TxtLayerHeight.Text = row.Layer.Height.Value.ToString(CultureInfo.InvariantCulture);
            }
            else if (_dragTarget == DragTarget.LayerMove)
            {
                row.Layer.X = _dragStartValueA + (int)Math.Round(dx);
                row.Layer.Y = _dragStartValueB + (int)Math.Round(dy);
                TxtLayerX.Text = row.Layer.X.ToString(CultureInfo.InvariantCulture);
                TxtLayerY.Text = row.Layer.Y.ToString(CultureInfo.InvariantCulture);
            }

            UpdateRightEdgeHint(row.Layer);
            row.NotifyAll();
        }
        finally
        {
            _isUpdatingInspector = false;
        }

        _animFrameCache.Clear();
        RenderNow(fitToView: false);
        e.Handled = true;
    }

    private void Viewport_StageLeftButtonUp(object? sender, ViewportMouseEventArgs e)
    {
        if (_dragTarget == DragTarget.None) return;
        FinishDrag();
        Viewport.ReleaseViewportMouseCapture();
        e.Handled = true;
    }

    private void Viewport_StageMouseCaptureLost(object? sender, EventArgs e)
    {
        if (_dragTarget != DragTarget.None)
            FinishDrag();
    }

    private void FinishDrag()
    {
        _dragTarget = DragTarget.None;
        if (_dragPreSnapshot != null)
        {
            PushUndoSnapshot(_dragPreSnapshot);
            _dragPreSnapshot = null;
        }
    }

    private DragTarget HitTestDragTarget(Point stagePos, out int? hitLayerIndex)
    {
        hitLayerIndex = null;
        double tol = 8.0 / Math.Max(0.25, Viewport.Zoom);

        if (_chkShowZBoundary.IsChecked == true && stagePos.X >= 0 && stagePos.X <= _lastStageW)
        {
            double distMin = Math.Abs(stagePos.Y - _doc.ZBoundaryMin);
            double distMax = Math.Abs(stagePos.Y - _doc.ZBoundaryMax);
            if (distMin <= tol && distMin <= distMax) return DragTarget.ZMin;
            if (distMax <= tol) return DragTarget.ZMax;
        }

        if (LayerGrid.SelectedItem is BgLayerRow selectedRow && selectedRow.Layer.IsVisible && !selectedRow.Layer.IsLocked &&
            selectedRow.Layer.RectColor565.HasValue)
        {
            var sel = _lastLayerBounds.FirstOrDefault(r => r.LayerIndex == selectedRow.Index);
            if (sel != null)
            {
                if (Math.Abs(stagePos.X - (sel.CanvasX + sel.CanvasWidth)) <= tol &&
                    stagePos.Y >= sel.CanvasY && stagePos.Y <= sel.CanvasY + sel.CanvasHeight)
                {
                    hitLayerIndex = selectedRow.Index;
                    return DragTarget.LayerWidth;
                }

                if (Math.Abs(stagePos.Y - (sel.CanvasY + sel.CanvasHeight)) <= tol &&
                    stagePos.X >= sel.CanvasX && stagePos.X <= sel.CanvasX + sel.CanvasWidth)
                {
                    hitLayerIndex = selectedRow.Index;
                    return DragTarget.LayerHeight;
                }
            }
        }

        int? hitIdx = _renderer.HitTestUnlockedLayer(
            _doc, _currentBgFilePath, _explicitAppRoot, CurrentRenderOptions(), stagePos.X, stagePos.Y);

        if (hitIdx.HasValue)
        {
            hitLayerIndex = hitIdx.Value;
            return DragTarget.LayerMove;
        }

        return DragTarget.None;
    }

    #endregion

    #region 渲染與輔助線疊加

    private void ScheduleRender()
    {
        _animFrameCache.Clear();
        _renderDebounce.Debounce(() => RenderNow(fitToView: false));
    }

    private void RenderNow(bool fitToView, bool cacheAnimFrame = false)
    {
        try
        {
            var result = _renderer.RenderPreviewRaw(_doc, _currentBgFilePath, _explicitAppRoot, CurrentRenderOptions());
            _lastLayerBounds = result.LayerBounds;

            var bmp = BitmapSource.Create(
                result.CanvasWidth,
                result.CanvasHeight,
                96,
                96,
                PixelFormats.Pbgra32,
                null,
                result.BgraBytes,
                result.Stride);
            bmp.Freeze();

            Viewport.Source = bmp;

            if (cacheAnimFrame && _animFrameCache.Count < MaxCachedAnimFrames)
                _animFrameCache[_animTick] = new CachedAnimFrame(bmp, result.LayerBounds);

            if (fitToView || _lastStageW != result.CanvasWidth || _lastStageH != result.CanvasHeight)
            {
                _lastStageW = result.CanvasWidth;
                _lastStageH = result.CanvasHeight;
                Viewport.SetStageSize(result.CanvasWidth, result.CanvasHeight);
                _guideOverlay.Width = result.CanvasWidth;
                _guideOverlay.Height = result.CanvasHeight;
                Viewport.FitToView();
            }

            DrawGuidesOverlay();

            if (result.MissingAssets.Count > 0)
            {
                string missingPreview = string.Join("、", result.MissingAssets.Take(3));
                string suffix = result.MissingAssets.Count > 3 ? $" 等 {result.MissingAssets.Count} 張" : "";
                string msg = $"找不到圖檔：{missingPreview}{suffix}";
                string key = "W|" + msg;
                if (_lastStatusKey != key)
                {
                    _lastStatusKey = key;
                    StatusBannerHelper.SetWarning(StatusBanner, TxtStatus, msg);
                }
            }
            else if (!string.IsNullOrWhiteSpace(_currentBgFilePath))
            {
                string msg = $"已載入 {_doc.Name}｜圖層 {_doc.Layers.Count}｜寬度 {_doc.Width}";
                string key = "S|" + msg;
                if (_lastStatusKey != key)
                {
                    _lastStatusKey = key;
                    StatusBannerHelper.SetSuccess(StatusBanner, TxtStatus, msg);
                }
            }
        }
        catch (Exception ex)
        {
            _lastStatusKey = null;
            StatusBannerHelper.SetError(StatusBanner, TxtStatus, $"預覽算圖失敗：{ex.Message}");
        }
    }

    private void DrawGuidesOverlay()
    {
        _guideOverlay.Children.Clear();
        if (_lastStageW <= 0 || _lastStageH <= 0) return;

        var hudMask = new Border
        {
            Width = _lastStageW,
            Height = 128,
            Background = new SolidColorBrush(Color.FromArgb(65, 0, 0, 0)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(180, 255, 213, 79)),
            BorderThickness = new Thickness(0, 0, 0, 1)
        };
        Canvas.SetLeft(hudMask, 0);
        Canvas.SetTop(hudMask, 0);
        _guideOverlay.Children.Add(hudMask);

        if (_chkShowZBoundary.IsChecked == true)
        {
            int zMin = Math.Min(_doc.ZBoundaryMin, _doc.ZBoundaryMax);
            int zMax = Math.Max(_doc.ZBoundaryMin, _doc.ZBoundaryMax);
            double zHeight = Math.Max(2, zMax - zMin);

            var zBand = new Border
            {
                Width = _lastStageW,
                Height = zHeight,
                Background = new SolidColorBrush(Color.FromArgb(35, 0, 230, 118)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(230, 0, 230, 118)),
                BorderThickness = new Thickness(0, 2, 0, 2)
            };
            Canvas.SetLeft(zBand, 0);
            Canvas.SetTop(zBand, zMin);
            _guideOverlay.Children.Add(zBand);
        }

        if (_rbPanoramaMode.IsChecked == true)
        {
            int maxCam = Math.Max(0, _doc.Width - Lf2rBgRenderer.ScreenLogicalWidth);
            int camX = Math.Clamp(_cameraX, 0, maxCam);
            var camBox = new Border
            {
                Width = Lf2rBgRenderer.ScreenLogicalWidth,
                Height = Lf2rBgRenderer.ScreenLogicalHeight,
                BorderBrush = new SolidColorBrush(Color.FromArgb(230, 79, 195, 247)),
                BorderThickness = new Thickness(2)
            };
            Canvas.SetLeft(camBox, camX);
            Canvas.SetTop(camBox, 0);
            _guideOverlay.Children.Add(camBox);
        }

        if (LayerGrid.SelectedItem is BgLayerRow selRow && selRow.Layer.IsVisible)
        {
            foreach (var rect in _lastLayerBounds)
            {
                if (rect.LayerIndex != selRow.Index) continue;

                var borderColor = selRow.Layer.IsLocked
                    ? Color.FromArgb(140, 180, 180, 190)
                    : Color.FromArgb(240, 255, 167, 38);
                var fillColor = selRow.Layer.IsLocked
                    ? Color.FromArgb(0, 0, 0, 0)
                    : Color.FromArgb(22, 255, 167, 38);

                var selBox = new Border
                {
                    Width = Math.Max(4, rect.CanvasWidth),
                    Height = Math.Max(4, rect.CanvasHeight),
                    BorderBrush = new SolidColorBrush(borderColor),
                    BorderThickness = new Thickness(1.5),
                    Background = new SolidColorBrush(fillColor)
                };
                Canvas.SetLeft(selBox, rect.CanvasX);
                Canvas.SetTop(selBox, rect.CanvasY);
                _guideOverlay.Children.Add(selBox);
                break;
            }
        }
    }

    #endregion

    private static string? PromptMapName(string defaultName)
    {
        var win = new Window
        {
            Title = "新建地圖資料夾",
            Width = 340,
            Height = 148,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Application.Current.MainWindow,
            ResizeMode = ResizeMode.NoResize,
            WindowStyle = WindowStyle.ToolWindow,
            Background = new SolidColorBrush(Color.FromRgb(30, 30, 34)),
            Foreground = new SolidColorBrush(Color.FromRgb(230, 230, 230))
        };

        var root = new StackPanel { Margin = new Thickness(14) };
        root.Children.Add(new TextBlock
        {
            Text = "輸入新地圖資料夾代號（例如 testalien）：",
            Margin = new Thickness(0, 0, 0, 8)
        });

        var box = new TextBox
        {
            Text = defaultName,
            Padding = new Thickness(6, 4, 6, 4),
            Margin = new Thickness(0, 0, 0, 10)
        };
        TextBoxBehavior.SetSelectAllOnFocus(box, true);
        root.Children.Add(box);

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var btnOk = new Button { Content = "建立", Width = 72, IsDefault = true, Margin = new Thickness(0, 0, 6, 0) };
        var btnCancel = new Button { Content = "取消", Width = 72, IsCancel = true };

        string? result = null;
        btnOk.Click += (_, _) =>
        {
            result = box.Text.Trim();
            win.DialogResult = true;
        };
        btnRow.Children.Add(btnOk);
        btnRow.Children.Add(btnCancel);
        root.Children.Add(btnRow);

        win.Content = root;
        box.Focus();
        return win.ShowDialog() == true ? result : null;
    }

    private static bool TryParseInt(string s, out int val)
        => int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out val);

    private sealed class BgLayerRow : INotifyPropertyChanged
    {
        public BgLayerRow(int index, Lf2rBgLayer layer)
        {
            Index = index;
            Layer = layer;
        }

        public int Index { get; }
        public Lf2rBgLayer Layer { get; }

        public string EyeIcon => Layer.IsVisible ? "👁" : "—";
        public double EyeOpacity => Layer.IsVisible ? 1.0 : 0.45;
        public string LockIcon => Layer.IsLocked ? "🔒" : "🔓";

        public string NameDisplay
        {
            get
            {
                if (Layer.RectColor565.HasValue)
                    return $"[純色:{Layer.RectColor565.Value}]";
                string file = System.IO.Path.GetFileName(Layer.ImagePath);
                return !string.IsNullOrWhiteSpace(Layer.PendingSourcePath) ? $"*{file}" : file;
            }
        }

        public int X => Layer.X;
        public int Y => Layer.Y;
        public int Width => Layer.Width;
        public string LoopDisplay => Layer.Loop is > 0 ? Layer.Loop.Value.ToString() : "-";
        public string AnimDisplay => Layer.Cc is > 0 ? $"{Layer.C1 ?? 0}-{Layer.C2 ?? 0}/{Layer.Cc}" : "-";

        public event PropertyChangedEventHandler? PropertyChanged;

        public void NotifyAll()
        {
            OnPropertyChanged(nameof(EyeIcon));
            OnPropertyChanged(nameof(EyeOpacity));
            OnPropertyChanged(nameof(LockIcon));
            OnPropertyChanged(nameof(NameDisplay));
            OnPropertyChanged(nameof(X));
            OnPropertyChanged(nameof(Y));
            OnPropertyChanged(nameof(Width));
            OnPropertyChanged(nameof(LoopDisplay));
            OnPropertyChanged(nameof(AnimDisplay));
        }

        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}