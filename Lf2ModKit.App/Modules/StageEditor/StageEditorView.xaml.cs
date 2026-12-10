using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Lf2ModKit.App.Behaviors;
using Lf2ModKit.App.Common;
using Lf2ModKit.App.Controls;
using Lf2ModKit.Core.BgEditor;
using Lf2ModKit.Core.StageEditor;
using Microsoft.Win32;

namespace Lf2ModKit.App.Modules.StageEditor;

public partial class StageEditorView : UserControl
{
    private enum DragTarget
    {
        None,
        BoundLine,
        SpawnX
    }

    private sealed record HostagePreset(int Act, int TargetCharId, string CharName)
    {
        public string ComboLabel => $"{CharName} (act: {Act})";
    }

    private static readonly HostagePreset[] HostagePresets =
    [
        new(0, 35, "Monk"),
        new(10, 32, "Mark"),
        new(20, 33, "Jack"),
        new(30, 34, "Sorcerer"),
        new(40, 30, "Bandit"),
        new(50, 31, "Hunter"),
        new(60, 36, "Jan")
    ];

    private sealed record StageSnapshot(
        string SerializedText,
        int SelectedStageId,
        int PhaseIndex,
        int SpawnIndex,
        List<Lf2rBgEntry> BgOrder,
        bool IsDataBgDirty);

    private readonly bool _isInitialized;
    private readonly Lf2rStageRenderer _renderer = new();
    private readonly DebounceDispatcher _renderDebounce = new(50);
    private readonly Canvas _guideOverlay = new() { IsHitTestVisible = false };

    private readonly ObservableCollection<PhaseRow> _phaseRows = new();
    private readonly ObservableCollection<SpawnRow> _spawnRows = new();
    private readonly ObservableCollection<CatalogDisplayItem> _catalogItems = new();
    private readonly Dictionary<int, Lf2rObjectAsset> _objectCatalog = new();
    private readonly Dictionary<int, ImageSource?> _portraitCache = new();
    private readonly Dictionary<int, ImageSource?> _standingCache = new();
    private readonly Dictionary<int, ImageSource?> _hostageSpriteCache = new();
    private readonly List<StageSnapshot> _undoStack = new();
    private readonly List<StageSnapshot> _redoStack = new();

    private Lf2rStageDocument _doc = new();
    private List<Lf2rStageDef> _sortedStages = new();
    private List<Lf2rBgEntry> _bgEntries = new();
    private Lf2rBgDocument? _currentBgDoc;
    private string? _currentBgFilePath;
    private string? _currentStageFilePath;
    private string? _currentDataFilePath;
    private string? _appRoot;
    private bool _isDataBgOrderDirty;

    private int _lastStageW;
    private int _lastStageH;
    private int _mapWidth = 2400;
    private int _mapZMin = 320;
    private int _mapZMax = 500;
    private IReadOnlyList<SpawnVisualLayout> _lastLayout = Array.Empty<SpawnVisualLayout>();

    private bool _isUpdatingStageHeader;
    private bool _isUpdatingPhaseBox;
    private bool _isUpdatingMapSelector;
    private DragTarget _dragTarget = DragTarget.None;
    private Point _dragStartStagePos;
    private int _dragStartValue;
    private StageSnapshot? _pendingTextUndo;
    private StageSnapshot? _dragPreSnapshot;

    public StageEditorView()
    {
        InitializeComponent();

        Viewport.OverlayContent = _guideOverlay;
        PhaseGrid.ItemsSource = _phaseRows;
        SpawnGrid.ItemsSource = _spawnRows;

        _isInitialized = true;
        UpdateUndoRedoButtons();
        PopulateStageHeader(null);
        PopulatePhaseInspector(null);
    }

    private void UserControl_Unloaded(object sender, RoutedEventArgs e)
    {
        _renderDebounce.Cancel();
    }

    #region Undo / Redo

    private StageSnapshot CaptureSnapshot() => new(
        Lf2rStageParser.SerializeStage(_doc),
        (CmbStages.SelectedItem as Lf2rStageDef)?.Id ?? 0,
        PhaseGrid.SelectedIndex,
        SpawnGrid.SelectedIndex,
        _bgEntries.ToList(),
        _isDataBgOrderDirty);

    private void PushUndoSnapshot(StageSnapshot snap)
    {
        if (_undoStack.Count > 0 &&
            _undoStack[^1].SerializedText == snap.SerializedText &&
            _undoStack[^1].BgOrder.SequenceEqual(snap.BgOrder))
        {
            return;
        }

        _undoStack.Add(snap);
        if (_undoStack.Count > 60)
            _undoStack.RemoveAt(0);

        _redoStack.Clear();
        UpdateUndoRedoButtons();
    }

    private void CommitPendingTextUndo()
    {
        if (_pendingTextUndo == null) return;
        string nowText = Lf2rStageParser.SerializeStage(_doc);
        if (_pendingTextUndo.SerializedText != nowText)
            PushUndoSnapshot(_pendingTextUndo);
        _pendingTextUndo = null;
    }

    private void ClearUndoHistory()
    {
        _undoStack.Clear();
        _redoStack.Clear();
        _pendingTextUndo = null;
        _dragPreSnapshot = null;
        UpdateUndoRedoButtons();
    }

    private void ApplySnapshot(StageSnapshot snap)
    {
        _doc = Lf2rStageParser.ParseStageText(snap.SerializedText);
        _bgEntries = snap.BgOrder.ToList();
        _isDataBgOrderDirty = snap.IsDataBgDirty;

        RefreshStageList(snap.SelectedStageId, snap.PhaseIndex, snap.SpawnIndex);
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
        if (BtnUndo != null) BtnUndo.IsEnabled = _undoStack.Count > 0;
        if (BtnRedo != null) BtnRedo.IsEnabled = _redoStack.Count > 0;
    }

    private void BtnUndo_Click(object sender, RoutedEventArgs e) => Undo();
    private void BtnRedo_Click(object sender, RoutedEventArgs e) => Redo();

    private void EditableTextBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!_isInitialized) return;
        _pendingTextUndo ??= CaptureSnapshot();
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

    #endregion

    #region 開啟、載入圖鑑與儲存

    private void UserControl_DragOver(object sender, DragEventArgs e)
        => FileDropHelper.HandleDragOver(e, allowFiles: true, allowDirectories: true, ".txt");

    private async void UserControl_Drop(object sender, DragEventArgs e)
    {
        if (!FileDropHelper.TryGetDroppedPath(e, out string path, out bool isDir,
                allowFiles: true, allowDirectories: true, ".txt"))
            return;

        if (isDir)
            await LoadAppDirectoryAsync(path);
        else
            await LoadStageFileAndRelatedAsync(path);
    }

    private async void BtnOpenAppFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "選擇 LF2R 的 app 資料夾（包含 _res_data、_res_bg、_res_pngs）"
        };

        if (!string.IsNullOrWhiteSpace(_appRoot))
            dialog.InitialDirectory = _appRoot;

        if (dialog.ShowDialog() == true)
            await LoadAppDirectoryAsync(dialog.FolderName);
    }

    private async void BtnReload_Click(object sender, RoutedEventArgs e)
    {
        _renderer.ClearCache();
        if (!string.IsNullOrWhiteSpace(_currentStageFilePath) && File.Exists(_currentStageFilePath))
            await LoadStageFileAndRelatedAsync(_currentStageFilePath);
    }

    private async Task LoadAppDirectoryAsync(string folderPath)
    {
        string root = Lf2rStageParser.ResolveAppRootFromPath(folderPath);
        string[] candidates =
        [
            System.IO.Path.Combine(folderPath, "_stage.txt"),
            System.IO.Path.Combine(folderPath, "_res_data", "_stage.txt"),
            System.IO.Path.Combine(root, "_res_data", "_stage.txt"),
            System.IO.Path.Combine(root, "_stage.txt")
        ];

        string? stagePath = candidates.FirstOrDefault(File.Exists);
        if (stagePath == null)
        {
            StatusBannerHelper.SetError(StatusBanner, TxtStatus, $"找不到 _stage.txt，請選擇 LF2R 的 app 或 _res_data 資料夾：{folderPath}");
            return;
        }

        _appRoot = root;
        await LoadStageFileAndRelatedAsync(stagePath);
    }

    private async Task LoadStageFileAndRelatedAsync(string stagePath)
    {
        SetLoadingState(true, "正在載入 _stage.txt 與角色大頭貼／站立圖...");
        try
        {
            var parsedDoc = await Task.Run(() => Lf2rStageParser.ParseStageFile(stagePath));
            _doc = parsedDoc;
            _currentStageFilePath = stagePath;
            TxtStageFilePath.Text = stagePath;

            string root = Lf2rStageParser.ResolveAppRootFromPath(stagePath);
            _appRoot = root;

            string? dataPath = FindDataTxt(stagePath, root);
            _currentDataFilePath = dataPath;
            _isDataBgOrderDirty = false;

            ClearUndoHistory();
            _renderer.ClearCache();

            if (dataPath != null && File.Exists(dataPath))
            {
                _bgEntries = Lf2rBgParser.ParseDataBackgrounds(dataPath, includeCommented: false).ToList();
                var catalog = await Task.Run(() => Lf2rStageParser.LoadObjectCatalog(dataPath));
                ApplyLoadedCatalog(catalog);
            }
            else
            {
                _bgEntries.Clear();
                StatusBannerHelper.SetWarning(StatusBanner, TxtStatus, "已載入 _stage.txt，但找不到 _data.txt（無法顯示地圖與角色圖）。");
            }

            int defaultStageId = _doc.Stages.Count > 0 ? _doc.Stages.Min(s => s.Id) : 0;
            RefreshStageList(defaultStageId, 0, 0);
        }
        catch (Exception ex)
        {
            StatusBannerHelper.SetError(StatusBanner, TxtStatus, $"載入 _stage.txt 失敗：{ex.Message}");
        }
        finally
        {
            SetLoadingState(false);
        }
    }

    private void SetLoadingState(bool isLoading, string? message = null)
    {
        if (!string.IsNullOrWhiteSpace(message))
            TxtLoadingMessage.Text = message;

        LoadingOverlay.Visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
        Mouse.OverrideCursor = isLoading ? Cursors.Wait : null;
    }

    private static string? FindDataTxt(string stagePath, string appRoot)
    {
        string? stageDir = System.IO.Path.GetDirectoryName(stagePath);
        string[] candidates =
        [
            stageDir != null ? System.IO.Path.Combine(stageDir, "_data.txt") : string.Empty,
            System.IO.Path.Combine(appRoot, "_res_data", "_data.txt"),
            System.IO.Path.Combine(appRoot, "_data.txt")
        ];

        return candidates.FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p));
    }

    private void ApplyLoadedCatalog(IReadOnlyList<Lf2rObjectAsset> catalog)
    {
        _objectCatalog.Clear();
        _portraitCache.Clear();
        _standingCache.Clear();
        _hostageSpriteCache.Clear();
        _catalogItems.Clear();

        foreach (var item in catalog)
        {
            _objectCatalog[item.Id] = item;
            ImageSource? portrait = item.PortraitPngBytes != null
                ? ImageLoadHelper.LoadFromBytes(item.PortraitPngBytes)
                : null;
            ImageSource? standing = item.StandingPngBytes != null
                ? ImageLoadHelper.LoadFromBytes(item.StandingPngBytes)
                : null;
            _portraitCache[item.Id] = portrait;
            _standingCache[item.Id] = standing;

            if (item.Id == 300 && item.VariantFramesByAct != null)
            {
                foreach (var kv in item.VariantFramesByAct)
                    _hostageSpriteCache[kv.Key] = ImageLoadHelper.LoadFromBytes(kv.Value.PngBytes);
            }

            if (item.Type != 3 && item.Id is not (300 or 998 or 999))
                _catalogItems.Add(new CatalogDisplayItem(item, portrait));
        }

        if (_objectCatalog.TryGetValue(300, out var criminalAsset))
        {
            _portraitCache.TryGetValue(300, out var fallbackPortrait);
            foreach (var h in HostagePresets)
            {
                _hostageSpriteCache.TryGetValue(h.Act, out var hostageImg);
                _catalogItems.Add(new CatalogDisplayItem(
                    criminalAsset,
                    hostageImg ?? fallbackPortrait,
                    presetAct: h.Act,
                    customLabel: $"人質：{h.CharName}"));
            }
        }
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        CommitPendingTextUndo();
        if (string.IsNullOrWhiteSpace(_currentStageFilePath))
        {
            BtnSaveAs_Click(sender, e);
            return;
        }
        SaveToPath(_currentStageFilePath);
    }

    private void BtnSaveAs_Click(object sender, RoutedEventArgs e)
    {
        CommitPendingTextUndo();
        var dialog = new SaveFileDialog
        {
            InitialDirectory = System.IO.Path.GetDirectoryName(_currentStageFilePath) ?? _appRoot ?? string.Empty,
            FileName = !string.IsNullOrWhiteSpace(_currentStageFilePath)
                ? System.IO.Path.GetFileName(_currentStageFilePath)
                : "_stage.txt",
            Filter = "文字檔案 (*.txt)|*.txt"
        };

        if (dialog.ShowDialog() == true)
        {
            _currentStageFilePath = dialog.FileName;
            TxtStageFilePath.Text = dialog.FileName;
            SaveToPath(dialog.FileName);
        }
    }

    private void SaveToPath(string path)
    {
        try
        {
            var saveWarnings = new List<string>();
            foreach (var st in _doc.Stages)
            {
                if (st.Id >= 50) continue;
                for (int i = 1; i < st.Phases.Count; i++)
                {
                    if (st.Phases[i].Bound <= st.Phases[i - 1].Bound)
                    {
                        saveWarnings.Add($"{st.DisplayTitle} 第 {i - 1} 與第 {i} 波推進界線相同或未遞增（{st.Phases[i - 1].Bound} → {st.Phases[i].Bound}），遊戲可能會卡死無法過關。");
                        break;
                    }
                }
            }

            if (CmbStages.SelectedItem is Lf2rStageDef curStage && _currentBgDoc != null)
            {
                for (int i = 0; i < curStage.Phases.Count; i++)
                {
                    if (curStage.Phases[i].Bound > _mapWidth)
                    {
                        saveWarnings.Add($"{curStage.DisplayTitle} 第 {i} 波推進界線 ({curStage.Phases[i].Bound}) 大於地圖寬度 ({_mapWidth})，玩家會走不到界線。");
                        break;
                    }
                }
            }

            if (saveWarnings.Count > 0)
            {
                var ans = MessageBox.Show(
                    string.Join("\n", saveWarnings.Take(5)) + "\n\n確定還是要儲存嗎？",
                    "偵測到可能卡關的設定",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);

                if (ans != MessageBoxResult.Yes)
                    return;
            }

            string text = Lf2rStageParser.SerializeStage(_doc);
            File.WriteAllText(path, text, new UTF8Encoding(false));

            string extraDataMsg = string.Empty;
            if (_isDataBgOrderDirty && !string.IsNullOrWhiteSpace(_currentDataFilePath) && File.Exists(_currentDataFilePath))
            {
                Lf2rStageParser.SaveDataBackgroundOrder(_currentDataFilePath, _bgEntries);
                _isDataBgOrderDirty = false;
                extraDataMsg = "（並已同步更新 _data.txt 關卡地圖順序）";
            }

            SaveFeedbackHelper.ShowSavedFeedback(BtnSave);
            StatusBannerHelper.SetSuccess(StatusBanner, TxtStatus, $"已儲存：{path}{extraDataMsg}");
        }
        catch (Exception ex)
        {
            StatusBannerHelper.SetError(StatusBanner, TxtStatus, $"儲存失敗：{ex.Message}");
        }
    }

    private void BtnOpenLocation_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_currentStageFilePath) && File.Exists(_currentStageFilePath))
            SaveFeedbackHelper.OpenOutputLocation(_currentStageFilePath, selectFile: true);
        else
            StatusBannerHelper.SetWarning(StatusBanner, TxtStatus, "尚未開啟本機檔案。");
    }

    private void BtnCopyTxt_Click(object sender, RoutedEventArgs e)
    {
        CommitPendingTextUndo();
        string text = Lf2rStageParser.SerializeStage(_doc);
        if (!ClipboardHelper.CopyWithFeedback(text, BtnCopyTxt))
            StatusBannerHelper.SetError(StatusBanner, TxtStatus, "複製失敗。");
    }

    #endregion

    #region 關卡排序與大關地圖管理

    private void RefreshStageList(int selectStageId, int selectPhaseIdx, int selectSpawnIdx)
    {
        // 只排序顯示清單，底層 _doc.Stages 維持原檔順序以保留既有的 <end> 位置
        _sortedStages = _doc.Stages.OrderBy(s => s.Id).ToList();
        CmbStages.ItemsSource = null;
        CmbStages.ItemsSource = _sortedStages;

        if (_sortedStages.Count == 0)
        {
            PopulateStageHeader(null);
            RebuildPhaseRows(null, null);
            RefreshMapBackground(fitToView: true);
            return;
        }

        int foundIdx = _sortedStages.FindIndex(s => s.Id == selectStageId);
        int targetIdx = foundIdx >= 0 ? foundIdx : 0;
        CmbStages.SelectedIndex = targetIdx;
        OnStageSelected(_sortedStages[targetIdx], selectPhaseIdx, selectSpawnIdx);
    }

    private void CmbStages_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || CmbStages.SelectedItem is not Lf2rStageDef stage)
            return;

        OnStageSelected(stage, 0, 0);
    }

    private void OnStageSelected(Lf2rStageDef stage, int phaseIdx, int spawnIdx)
    {
        PopulateStageHeader(stage);
        SelectDefaultMapForStage(stage.Id);
        RebuildPhaseRows(stage, phaseIdx, spawnIdx);
        RefreshMapBackground(fitToView: true);
    }

    private void SelectDefaultMapForStage(int stageId)
    {
        _isUpdatingMapSelector = true;
        try
        {
            CmbStageMap.ItemsSource = null;
            CmbStageMap.ItemsSource = _bgEntries;

            if (_bgEntries.Count == 0)
            {
                _currentBgDoc = null;
                _currentBgFilePath = null;
                TxtMapSummary.Text = "未載入地圖";
                return;
            }

            int targetIdx = Lf2rStageParser.GetDefaultBackgroundIndexForStage(stageId, _bgEntries.Count);
            CmbStageMap.SelectedIndex = targetIdx;
            LoadSelectedBgMap(_bgEntries[targetIdx]);
        }
        finally
        {
            _isUpdatingMapSelector = false;
        }
    }

    private void CmbStageMap_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || _isUpdatingMapSelector || CmbStages.SelectedItem is not Lf2rStageDef stage)
            return;

        int chosenIdx = CmbStageMap.SelectedIndex;
        if (chosenIdx < 0 || chosenIdx >= _bgEntries.Count)
            return;

        int slotIdx = Lf2rStageParser.GetDefaultBackgroundIndexForStage(stage.Id, _bgEntries.Count);
        if (slotIdx < 0 || slotIdx == chosenIdx)
            return;

        CommitPendingTextUndo();
        PushUndoSnapshot(CaptureSnapshot());

        (_bgEntries[slotIdx], _bgEntries[chosenIdx]) = (_bgEntries[chosenIdx], _bgEntries[slotIdx]);
        _isDataBgOrderDirty = true;

        _isUpdatingMapSelector = true;
        try
        {
            CmbStageMap.ItemsSource = null;
            CmbStageMap.ItemsSource = _bgEntries;
            CmbStageMap.SelectedIndex = slotIdx;
        }
        finally
        {
            _isUpdatingMapSelector = false;
        }

        var chosenEntry = _bgEntries[slotIdx];
        LoadSelectedBgMap(chosenEntry);
        RefreshMapBackground(fitToView: true);

        string groupLabel = Lf2rStageParser.GetStageWorldGroupLabel(stage.Id);
        StatusBannerHelper.SetSuccess(StatusBanner, TxtStatus,
            $"已將 {groupLabel} 地圖切換為 {chosenEntry.FilePath}（按「儲存」後會同步寫回 _data.txt）");
    }

    private void LoadSelectedBgMap(Lf2rBgEntry entry)
    {
        string? resolvedBg = Lf2rStageParser.ResolveBgTxtPath(entry.FilePath, _appRoot);
        if (resolvedBg != null && File.Exists(resolvedBg))
        {
            _currentBgFilePath = resolvedBg;
            _currentBgDoc = Lf2rBgParser.ParseFile(resolvedBg);
            TxtMapSummary.Text = $"地圖：{_currentBgDoc.Name}（寬 {_currentBgDoc.Width} / 行走:{_currentBgDoc.ZBoundaryMin}~{_currentBgDoc.ZBoundaryMax}）";
        }
        else
        {
            _currentBgFilePath = null;
            _currentBgDoc = null;
            TxtMapSummary.Text = $"找不到地圖檔：{entry.FilePath}";
        }
    }

    private void PopulateStageHeader(Lf2rStageDef? stage)
    {
        _isUpdatingStageHeader = true;
        try
        {
            if (stage == null)
            {
                TxtStageId.Text = string.Empty;
                TxtStageComment.Text = string.Empty;
                return;
            }

            TxtStageId.Text = stage.Id.ToString(CultureInfo.InvariantCulture);
            TxtStageComment.Text = stage.Comment;
        }
        finally
        {
            _isUpdatingStageHeader = false;
        }
    }

    private void StageHeader_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_isInitialized || _isUpdatingStageHeader || CmbStages.SelectedItem is not Lf2rStageDef stage)
            return;

        stage.Comment = TxtStageComment.Text.Trim();
    }

    private void StageHeaderBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        CommitPendingTextUndo();
        CmbStages.Items.Refresh();
    }

    #endregion

    #region 波次 (<phase>) 管理

    private void RebuildPhaseRows(Lf2rStageDef? stage, int? selectPhaseIdx, int? selectSpawnIdx = 0)
    {
        _phaseRows.Clear();
        if (stage == null)
        {
            PopulatePhaseInspector(null);
            RebuildSpawnRows(null, null);
            return;
        }

        int players = GetSimulatedPlayers();
        for (int i = 0; i < stage.Phases.Count; i++)
            _phaseRows.Add(new PhaseRow(i, stage.Phases[i], players));

        if (selectPhaseIdx.HasValue && selectPhaseIdx.Value >= 0 && selectPhaseIdx.Value < _phaseRows.Count)
        {
            PhaseGrid.SelectedIndex = selectPhaseIdx.Value;
            var phase = stage.Phases[selectPhaseIdx.Value];
            PopulatePhaseInspector(phase);
            RebuildSpawnRows(phase, selectSpawnIdx);
        }
        else if (_phaseRows.Count > 0)
        {
            PhaseGrid.SelectedIndex = 0;
            PopulatePhaseInspector(stage.Phases[0]);
            RebuildSpawnRows(stage.Phases[0], selectSpawnIdx);
        }
        else
        {
            PopulatePhaseInspector(null);
            RebuildSpawnRows(null, null);
        }
    }

    private void PhaseGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized) return;
        var row = PhaseGrid.SelectedItem as PhaseRow;
        PopulatePhaseInspector(row?.Phase);
        RebuildSpawnRows(row?.Phase, row?.Phase.Spawns.Count > 0 ? 0 : null);
        RebuildStageVisuals();
        UpdateStatusSummary();
    }

    private void PopulatePhaseInspector(Lf2rPhaseDef? phase)
    {
        _isUpdatingPhaseBox = true;
        try
        {
            bool has = phase != null;
            TxtPhaseBound.IsEnabled = has;
            TxtPhaseMusic.IsEnabled = has;
            TxtPhaseGoto.IsEnabled = has;

            if (phase == null)
            {
                TxtPhaseBound.Text = string.Empty;
                TxtPhaseMusic.Text = string.Empty;
                TxtPhaseGoto.Text = string.Empty;
                return;
            }

            TxtPhaseBound.Text = phase.Bound.ToString(CultureInfo.InvariantCulture);
            string m = phase.Music ?? string.Empty;
            TxtPhaseMusic.Text = phase.Music ?? string.Empty;
            TxtPhaseGoto.Text = phase.WhenClearGotoPhase?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        }
        finally
        {
            _isUpdatingPhaseBox = false;
        }
    }

    private void PhaseInput_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_isInitialized || _isUpdatingPhaseBox || PhaseGrid.SelectedItem is not PhaseRow row)
            return;

        if (TryParseInt(TxtPhaseBound.Text, out int bound))
            row.Phase.Bound = Math.Max(0, bound);

        string musicRaw = TxtPhaseMusic.Text.Trim();
        row.Phase.Music = string.IsNullOrWhiteSpace(TxtPhaseMusic.Text) ? null : TxtPhaseMusic.Text.Trim();
        row.Phase.WhenClearGotoPhase = TryParseInt(TxtPhaseGoto.Text, out int g) ? g : null;

        row.NotifyAll(GetSimulatedPlayers());
        RebuildStageVisuals();
        UpdateStatusSummary();
    }

    private void PhaseBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        CommitPendingTextUndo();
    }

    private void BtnBrowsePhaseMusic_Click(object sender, RoutedEventArgs e)
    {
        if (PhaseGrid.SelectedItem is not PhaseRow row) return;

        string initialDir = string.Empty;
        if (!string.IsNullOrWhiteSpace(_appRoot))
        {
            string mp3Dir = System.IO.Path.Combine(_appRoot, "mp3");
            initialDir = Directory.Exists(mp3Dir) ? mp3Dir : _appRoot;
        }

        var dialog = new OpenFileDialog
        {
            Title = "選擇波次 BGM 音樂檔案",
            InitialDirectory = initialDir,
            Filter = "音樂檔案 (*.mp3;*.ogg;*.wav;*.wma;*.m4a)|*.mp3;*.ogg;*.wav;*.wma;*.m4a|所有檔案 (*.*)|*.*"
        };

        if (dialog.ShowDialog() != true)
            return;

        string relPath = dialog.FileName;
        if (!string.IsNullOrWhiteSpace(_appRoot))
        {
            string fullRoot = System.IO.Path.GetFullPath(_appRoot).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar;
            string fullTarget = System.IO.Path.GetFullPath(dialog.FileName);
            if (fullTarget.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                relPath = fullTarget[fullRoot.Length..];
        }

        string ext = System.IO.Path.GetExtension(relPath);
        if (!string.IsNullOrEmpty(ext))
            relPath = relPath[..^ext.Length];
            relPath = relPath.Replace('\\', '/');

        CommitPendingTextUndo();
        PushUndoSnapshot(CaptureSnapshot());
        TxtPhaseMusic.Text = relPath;
        CommitPendingTextUndo();
    }

    private void BtnAddPhase_Click(object sender, RoutedEventArgs e)
    {
        if (CmbStages.SelectedItem is not Lf2rStageDef stage) return;
        CommitPendingTextUndo();
        PushUndoSnapshot(CaptureSnapshot());

        int insertIdx = PhaseGrid.SelectedIndex >= 0 ? PhaseGrid.SelectedIndex + 1 : stage.Phases.Count;
        int nextBound = ComputeNextPhaseBound(stage, insertIdx);
        var phase = new Lf2rPhaseDef { Bound = nextBound };
        stage.Phases.Insert(insertIdx, phase);

        RebuildPhaseRows(stage, insertIdx, null);
        RebuildStageVisuals();
        UpdateStatusSummary();
    }

    private void BtnDupPhase_Click(object sender, RoutedEventArgs e)
    {
        if (CmbStages.SelectedItem is not Lf2rStageDef stage) return;
        int idx = PhaseGrid.SelectedIndex;
        if (idx < 0 || idx >= stage.Phases.Count) return;

        CommitPendingTextUndo();
        PushUndoSnapshot(CaptureSnapshot());

        int insertIdx = idx + 1;
        var copy = stage.Phases[idx].Clone();
        copy.Bound = ComputeNextPhaseBound(stage, insertIdx);
        stage.Phases.Insert(insertIdx, copy);
        RebuildPhaseRows(stage, insertIdx, 0);
        RebuildStageVisuals();
        UpdateStatusSummary();
    }

    private void BtnMovePhaseUp_Click(object sender, RoutedEventArgs e)
    {
        if (CmbStages.SelectedItem is not Lf2rStageDef stage) return;
        int idx = PhaseGrid.SelectedIndex;
        if (idx <= 0 || idx >= stage.Phases.Count) return;

        CommitPendingTextUndo();
        PushUndoSnapshot(CaptureSnapshot());

        (stage.Phases[idx - 1], stage.Phases[idx]) = (stage.Phases[idx], stage.Phases[idx - 1]);
        RebuildPhaseRows(stage, idx - 1, 0);
        RebuildStageVisuals();
    }

    private void BtnMovePhaseDown_Click(object sender, RoutedEventArgs e)
    {
        if (CmbStages.SelectedItem is not Lf2rStageDef stage) return;
        int idx = PhaseGrid.SelectedIndex;
        if (idx < 0 || idx >= stage.Phases.Count - 1) return;

        CommitPendingTextUndo();
        PushUndoSnapshot(CaptureSnapshot());

        (stage.Phases[idx + 1], stage.Phases[idx]) = (stage.Phases[idx], stage.Phases[idx + 1]);
        RebuildPhaseRows(stage, idx + 1, 0);
        RebuildStageVisuals();
    }

    private void BtnDeletePhase_Click(object sender, RoutedEventArgs e)
    {
        if (CmbStages.SelectedItem is not Lf2rStageDef stage) return;
        int idx = PhaseGrid.SelectedIndex;
        if (idx < 0 || idx >= stage.Phases.Count) return;

        CommitPendingTextUndo();
        PushUndoSnapshot(CaptureSnapshot());

        stage.Phases.RemoveAt(idx);
        int nextIdx = Math.Clamp(idx, 0, Math.Max(0, stage.Phases.Count - 1));
        RebuildPhaseRows(stage, stage.Phases.Count > 0 ? nextIdx : null, 0);
        RebuildStageVisuals();
        UpdateStatusSummary();
    }

    #endregion

    #region 兵力 / 道具清單與參數彈窗

    private void RebuildSpawnRows(Lf2rPhaseDef? phase, int? selectSpawnIdx)
    {
        _spawnRows.Clear();
        if (phase == null)
            return;

        for (int i = 0; i < phase.Spawns.Count; i++)
        {
            var sp = phase.Spawns[i];
            _objectCatalog.TryGetValue(sp.Id, out var asset);
            var portrait = GetSpawnVisualImage(sp, forMapStanding: false);
            _spawnRows.Add(new SpawnRow(i, sp, asset, portrait));
        }

        if (selectSpawnIdx.HasValue && selectSpawnIdx.Value >= 0 && selectSpawnIdx.Value < _spawnRows.Count)
            SpawnGrid.SelectedIndex = selectSpawnIdx.Value;
    }

    private ImageSource? GetSpawnVisualImage(Lf2rStageSpawn sp, bool forMapStanding)
    {
        if (sp.Id == 300 && sp.Act.HasValue &&
            _hostageSpriteCache.TryGetValue(sp.Act.Value, out var hostageImg) && hostageImg != null)
        {
            return hostageImg;
        }

        if (forMapStanding)
            return _standingCache.TryGetValue(sp.Id, out var st) ? st : null;

        return _portraitCache.TryGetValue(sp.Id, out var pt) ? pt : null;
    }

    private void SpawnGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized) return;
        RebuildStageVisuals();
    }

    private void SpawnGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SpawnGrid.SelectedItem is SpawnRow row)
            OpenSpawnParamsPopup(row);
    }

    private void BtnRowSettings_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.DataContext is SpawnRow row)
        {
            SpawnGrid.SelectedIndex = row.Index;
            OpenSpawnParamsPopup(row);
        }
    }

    private void BtnPickAndAdd_Click(object sender, RoutedEventArgs e)
    {
        if (PhaseGrid.SelectedItem is not PhaseRow phaseRow) return;
        var picked = ShowPortraitPickerDialog("放入角色 / 道具");
        if (picked == null) return;

        CommitPendingTextUndo();
        PushUndoSnapshot(CaptureSnapshot());

        Lf2rStageSpawn newSpawn;
        if (picked.IsHostagePreset || picked.Asset.Id == 300)
        {
            newSpawn = new Lf2rStageSpawn
            {
                Id = 300,
                Hp = 100,
                Act = picked.PresetAct ?? 40,
                X = Math.Max(100, phaseRow.Phase.Bound / 2),
                Y = 0,
                Reserve = 5
            };
        }
        else
        {
            bool isItem = picked.Asset.Type is 1 or 2 or 4 or 6;
            newSpawn = new Lf2rStageSpawn
            {
                Id = picked.Asset.Id,
                Hp = isItem ? null : 100,
                X = isItem ? Math.Max(100, phaseRow.Phase.Bound / 2) : null,
                Ratio = isItem ? null : 1
            };
        }

        int insertIdx = SpawnGrid.SelectedIndex >= 0 ? SpawnGrid.SelectedIndex + 1 : phaseRow.Phase.Spawns.Count;
        phaseRow.Phase.Spawns.Insert(insertIdx, newSpawn);
        RebuildSpawnRows(phaseRow.Phase, insertIdx);
        phaseRow.NotifyAll(GetSimulatedPlayers());
        RebuildStageVisuals();
        UpdateStatusSummary();
    }

    private void BtnDupSpawn_Click(object sender, RoutedEventArgs e)
    {
        if (PhaseGrid.SelectedItem is not PhaseRow phaseRow) return;
        int idx = SpawnGrid.SelectedIndex;
        if (idx < 0 || idx >= phaseRow.Phase.Spawns.Count) return;

        CommitPendingTextUndo();
        PushUndoSnapshot(CaptureSnapshot());

        phaseRow.Phase.Spawns.Insert(idx + 1, phaseRow.Phase.Spawns[idx].Clone());
        RebuildSpawnRows(phaseRow.Phase, idx + 1);
        phaseRow.NotifyAll(GetSimulatedPlayers());
        RebuildStageVisuals();
        UpdateStatusSummary();
    }

    private void BtnMoveSpawnUp_Click(object sender, RoutedEventArgs e)
    {
        if (PhaseGrid.SelectedItem is not PhaseRow phaseRow) return;
        int idx = SpawnGrid.SelectedIndex;
        if (idx <= 0 || idx >= phaseRow.Phase.Spawns.Count) return;

        CommitPendingTextUndo();
        PushUndoSnapshot(CaptureSnapshot());

        var list = phaseRow.Phase.Spawns;
        (list[idx - 1], list[idx]) = (list[idx], list[idx - 1]);
        RebuildSpawnRows(phaseRow.Phase, idx - 1);
        RebuildStageVisuals();
    }

    private void BtnMoveSpawnDown_Click(object sender, RoutedEventArgs e)
    {
        if (PhaseGrid.SelectedItem is not PhaseRow phaseRow) return;
        int idx = SpawnGrid.SelectedIndex;
        if (idx < 0 || idx >= phaseRow.Phase.Spawns.Count - 1) return;

        CommitPendingTextUndo();
        PushUndoSnapshot(CaptureSnapshot());

        var list = phaseRow.Phase.Spawns;
        (list[idx + 1], list[idx]) = (list[idx], list[idx + 1]);
        RebuildSpawnRows(phaseRow.Phase, idx + 1);
        RebuildStageVisuals();
    }

    private void BtnDeleteSpawn_Click(object sender, RoutedEventArgs e)
    {
        if (PhaseGrid.SelectedItem is not PhaseRow phaseRow) return;
        int idx = SpawnGrid.SelectedIndex;
        if (idx < 0 || idx >= phaseRow.Phase.Spawns.Count) return;

        CommitPendingTextUndo();
        PushUndoSnapshot(CaptureSnapshot());

        phaseRow.Phase.Spawns.RemoveAt(idx);
        int nextIdx = Math.Clamp(idx, 0, Math.Max(0, phaseRow.Phase.Spawns.Count - 1));
        RebuildSpawnRows(phaseRow.Phase, phaseRow.Phase.Spawns.Count > 0 ? nextIdx : null);
        phaseRow.NotifyAll(GetSimulatedPlayers());
        RebuildStageVisuals();
        UpdateStatusSummary();
    }

    #endregion

    #region 60 FPS 畫布互動（單擊拖拉 X、雙擊開參數視窗、拖拉推進界線）

    private void CmbSimPlayers_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized) return;
        int players = GetSimulatedPlayers();
        foreach (var row in _phaseRows)
            row.NotifyAll(players);
        RebuildStageVisuals();
        UpdateStatusSummary();
    }

    private void OverlayOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        RebuildStageVisuals();
    }

    private int GetSimulatedPlayers()
        => CmbSimPlayers != null ? Math.Clamp(CmbSimPlayers.SelectedIndex + 1, 1, 8) : 1;

    private void Viewport_StageLeftButtonDown(object? sender, ViewportMouseEventArgs e)
    {
        Focus();
        CommitPendingTextUndo();

        var hit = HitTestStageTarget(e.StagePosition, out int? hitSpawnIdx);
        if (hit == DragTarget.None)
            return;

        if (hit == DragTarget.SpawnX && hitSpawnIdx.HasValue &&
            e.MouseArgs is MouseButtonEventArgs mb && mb.ClickCount >= 2)
        {
            SpawnGrid.SelectedIndex = hitSpawnIdx.Value;
            if (SpawnGrid.SelectedItem is SpawnRow dblRow)
                OpenSpawnParamsPopup(dblRow);
            e.Handled = true;
            return;
        }

        _dragPreSnapshot = CaptureSnapshot();
        _dragTarget = hit;
        _dragStartStagePos = e.StagePosition;

        if (hit == DragTarget.BoundLine && PhaseGrid.SelectedItem is PhaseRow pRow)
        {
            _dragStartValue = pRow.Phase.Bound;
        }
        else if (hit == DragTarget.SpawnX && hitSpawnIdx.HasValue)
        {
            if (hitSpawnIdx.Value != SpawnGrid.SelectedIndex)
                SpawnGrid.SelectedIndex = hitSpawnIdx.Value;

            if (SpawnGrid.SelectedItem is SpawnRow sRow)
                _dragStartValue = sRow.Spawn.X ?? Math.Max(0, (PhaseGrid.SelectedItem as PhaseRow)?.Phase.Bound - 40 ?? 600);
        }

        Viewport.CaptureViewportMouse();
        e.Handled = true;
    }

    private void Viewport_StageMouseMove(object? sender, ViewportMouseEventArgs e)
    {
        if (_dragTarget == DragTarget.None)
        {
            var hover = HitTestStageTarget(e.StagePosition, out _);
            Viewport.SetViewportCursor(hover switch
            {
                DragTarget.BoundLine or DragTarget.SpawnX => Cursors.SizeWE,
                _ => null
            });
            return;
        }

        int dx = (int)Math.Round(e.StagePosition.X - _dragStartStagePos.X);

        if (_dragTarget == DragTarget.BoundLine && PhaseGrid.SelectedItem is PhaseRow pRow)
        {
            int nextBound = Math.Clamp(_dragStartValue + dx, 0, _mapWidth);
            _isUpdatingPhaseBox = true;
            pRow.Phase.Bound = nextBound;
            TxtPhaseBound.Text = nextBound.ToString(CultureInfo.InvariantCulture);
            _isUpdatingPhaseBox = false;
            pRow.NotifyAll(GetSimulatedPlayers());
            RebuildStageVisuals();
            e.Handled = true;
            return;
        }

        if (_dragTarget == DragTarget.SpawnX && SpawnGrid.SelectedItem is SpawnRow sRow)
        {
            int nextX = _dragStartValue + dx;
            sRow.Spawn.X = nextX;
            sRow.NotifyAll();
            RebuildStageVisuals();
            e.Handled = true;
        }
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
        UpdateStatusSummary();
    }

    private DragTarget HitTestStageTarget(Point stagePos, out int? hitSpawnIndex)
    {
        hitSpawnIndex = null;
        double tol = 9.0 / Math.Max(0.25, Viewport.Zoom);

        if (PhaseGrid.SelectedItem is PhaseRow pRow &&
            stagePos.Y >= 0 && stagePos.Y <= _lastStageH &&
            Math.Abs(stagePos.X - pRow.Phase.Bound) <= tol)
        {
            return DragTarget.BoundLine;
        }

        for (int i = _lastLayout.Count - 1; i >= 0; i--)
        {
            var m = _lastLayout[i];
            if (stagePos.X >= m.BoxX - 4 && stagePos.X <= m.BoxX + m.BoxWidth + 4 &&
                stagePos.Y >= m.BoxY - 4 && stagePos.Y <= m.BoxY + m.BoxHeight + 4)
            {
                hitSpawnIndex = m.SpawnIndex;
                return DragTarget.SpawnX;
            }
        }

        return DragTarget.None;
    }

    #endregion

    #region 算圖底圖與即時 Canvas 站立圖繪製

    private void RefreshMapBackground(bool fitToView)
    {
        try
        {
            var bgRes = _renderer.RenderMapBackground(_currentBgDoc, _currentBgFilePath, _appRoot);
            _mapWidth = bgRes.MapWidth;
            _mapZMin = bgRes.ZMin;
            _mapZMax = bgRes.ZMax;

            Viewport.Source = ImageLoadHelper.LoadFromBytes(bgRes.PngBytes);

            if (fitToView || _lastStageW != bgRes.CanvasWidth || _lastStageH != bgRes.CanvasHeight)
            {
                _lastStageW = bgRes.CanvasWidth;
                _lastStageH = bgRes.CanvasHeight;
                Viewport.SetStageSize(bgRes.CanvasWidth, bgRes.CanvasHeight);
                _guideOverlay.Width = bgRes.CanvasWidth;
                _guideOverlay.Height = bgRes.CanvasHeight;
                Viewport.FitToView();
            }

            RebuildStageVisuals();
            UpdateStatusSummary();
        }
        catch (Exception ex)
        {
            StatusBannerHelper.SetError(StatusBanner, TxtStatus, $"地圖算圖失敗：{ex.Message}");
        }
    }

    private void RebuildStageVisuals()
    {
        _guideOverlay.Children.Clear();
        if (_lastStageW <= 0 || _lastStageH <= 0) return;

        if (ChkShowZBand.IsChecked == true && _currentBgDoc != null)
        {
            int zMin = Math.Min(_mapZMin, _mapZMax);
            int zMax = Math.Max(_mapZMin, _mapZMax);
            var zBand = new Border
            {
                Width = _lastStageW,
                Height = Math.Max(2, zMax - zMin),
                Background = new SolidColorBrush(Color.FromArgb(20, 0, 230, 118)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(140, 0, 230, 118)),
                BorderThickness = new Thickness(0, 1, 0, 1)
            };
            Canvas.SetLeft(zBand, 0);
            Canvas.SetTop(zBand, zMin);
            _guideOverlay.Children.Add(zBand);
        }

        var phase = (PhaseGrid.SelectedItem as PhaseRow)?.Phase;
        if (phase != null)
        {
            int bound = Math.Clamp(phase.Bound, 0, _lastStageW);

            if (bound < _lastStageW)
            {
                var unreachedMask = new Border
                {
                    Width = _lastStageW - bound,
                    Height = _lastStageH,
                    Background = new SolidColorBrush(Color.FromArgb(145, 0, 0, 0))
                };
                Canvas.SetLeft(unreachedMask, bound);
                Canvas.SetTop(unreachedMask, 0);
                _guideOverlay.Children.Add(unreachedMask);
            }

            int camLeft = Math.Max(0, bound - Lf2rBgRenderer.ScreenLogicalWidth);
            int camWidth = Math.Max(40, bound - camLeft);
            var camFrame = new Border
            {
                Width = camWidth,
                Height = _lastStageH - 128,
                BorderBrush = new SolidColorBrush(Color.FromArgb(160, 79, 195, 247)),
                BorderThickness = new Thickness(1.5, 1.5, 0, 1.5)
            };
            Canvas.SetLeft(camFrame, camLeft);
            Canvas.SetTop(camFrame, 128);
            _guideOverlay.Children.Add(camFrame);

            var boundLine = new Border
            {
                Width = 3,
                Height = _lastStageH,
                Background = new SolidColorBrush(Color.FromArgb(225, 255, 82, 82))
            };
            Canvas.SetLeft(boundLine, bound - 1.5);
            Canvas.SetTop(boundLine, 0);
            _guideOverlay.Children.Add(boundLine);

            var boundBadge = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(220, 183, 28, 28)),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(5, 2, 5, 2),
                Child = new TextBlock
                {
                    Text = $"推進界線: {phase.Bound}",
                    FontSize = 11,
                    FontWeight = FontWeights.Bold,
                    Foreground = Brushes.White
                }
            };
            Canvas.SetLeft(boundBadge, Math.Max(4, Math.Min(_lastStageW - 115, bound + 6)));
            Canvas.SetTop(boundBadge, 134);
            _guideOverlay.Children.Add(boundBadge);
        }

        _lastLayout = Lf2rStageRenderer.ComputePhaseLayout(phase, _mapWidth, _mapZMin, _mapZMax, _objectCatalog);
        if (phase == null) return;

        int selIdx = SpawnGrid.SelectedIndex;
        bool showLabels = ChkShowLabels.IsChecked == true;

        foreach (var item in _lastLayout)
        {
            if (item.SpawnIndex < 0 || item.SpawnIndex >= phase.Spawns.Count) continue;
            var sp = phase.Spawns[item.SpawnIndex];
            bool isSelected = item.SpawnIndex == selIdx;

            var standingImg = GetSpawnVisualImage(sp, forMapStanding: true);
            if (standingImg != null)
            {
                var img = new Image
                {
                    Source = standingImg,
                    Width = item.BoxWidth,
                    Height = item.BoxHeight,
                    Stretch = Stretch.Fill
                };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.NearestNeighbor);
                Canvas.SetLeft(img, item.BoxX);
                Canvas.SetTop(img, item.BoxY);
                _guideOverlay.Children.Add(img);
            }
            else
            {
                var tokenBg = sp.Role switch
                {
                    Lf2rSpawnRole.Boss => Color.FromArgb(200, 183, 28, 28),
                    Lf2rSpawnRole.Soldier => Color.FromArgb(200, 21, 101, 192),
                    _ when sp.Id == 1000 => Color.FromArgb(200, 106, 27, 154),
                    _ when sp.Id == 300 => Color.FromArgb(200, 46, 125, 50),
                    _ => Color.FromArgb(200, 66, 66, 74)
                };
                string tokenTxt = sp.Id switch
                {
                    1000 => "隨機主角",
                    3000 => "隨機雜兵",
                    300 => "人質",
                    _ => $"id:{sp.Id}"
                };

                var token = new Border
                {
                    Width = item.BoxWidth,
                    Height = item.BoxHeight,
                    Background = new SolidColorBrush(tokenBg),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(235, 235, 240)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Child = new TextBlock
                    {
                        Text = tokenTxt,
                        FontSize = 10,
                        Foreground = Brushes.White,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextWrapping = TextWrapping.Wrap,
                        TextAlignment = TextAlignment.Center
                    }
                };
                Canvas.SetLeft(token, item.BoxX);
                Canvas.SetTop(token, item.BoxY);
                _guideOverlay.Children.Add(token);
            }

            Color borderColor = isSelected
                ? Color.FromRgb(255, 213, 79)
                : sp.Role switch
                {
                    Lf2rSpawnRole.Boss => Color.FromRgb(239, 83, 80),
                    Lf2rSpawnRole.Soldier => Color.FromRgb(66, 165, 245),
                    _ => Color.FromRgb(102, 187, 106)
                };

            if (isSelected || showLabels)
            {
                var frameBox = new Border
                {
                    Width = Math.Max(8, item.BoxWidth),
                    Height = Math.Max(8, item.BoxHeight),
                    BorderBrush = new SolidColorBrush(borderColor),
                    BorderThickness = new Thickness(isSelected ? 2.5 : 1),
                    Background = new SolidColorBrush(isSelected ? Color.FromArgb(28, 255, 213, 79) : Colors.Transparent)
                };
                Canvas.SetLeft(frameBox, item.BoxX);
                Canvas.SetTop(frameBox, item.BoxY);
                _guideOverlay.Children.Add(frameBox);
            }

            if (showLabels)
            {
                string tag = sp.Role switch
                {
                    Lf2rSpawnRole.Boss => "[魔王] ",
                    Lf2rSpawnRole.Soldier => "[小兵] ",
                    _ => ""
                };
                string xInfo = item.IsLeftAmbush ? $"◀外 {sp.X}" : (sp.X.HasValue ? $"X:{sp.X}" : "右側進場");
                string hpInfo = sp.Hp.HasValue ? $" 血:{sp.Hp}" : "";
                string ratioInfo = sp.Ratio.HasValue ? $" ×{sp.Ratio:0.##}" : "";

                var label = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(205, 20, 20, 24)),
                    BorderBrush = new SolidColorBrush(borderColor),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(4, 1, 4, 1),
                    Child = new TextBlock
                    {
                        Text = $"{tag}{GetSpawnDisplayName(sp)}{hpInfo}{ratioInfo} ({xInfo})",
                        FontSize = 10,
                        Foreground = Brushes.White
                    }
                };
                Canvas.SetLeft(label, Math.Max(2, item.BoxX));
                Canvas.SetTop(label, Math.Max(2, item.BoxY - 19));
                _guideOverlay.Children.Add(label);
            }
        }
    }

    private int ComputeNextPhaseBound(Lf2rStageDef stage, int insertIdx)
    {
        if (stage.Phases.Count == 0)
            return 1500;

        int prevIdx = Math.Clamp(insertIdx - 1, 0, stage.Phases.Count - 1);
        int prevBound = stage.Phases[prevIdx].Bound;

        if (stage.Id >= 50)
            return prevBound;

        if (insertIdx > 0 && insertIdx < stage.Phases.Count)
        {
            int nextBound = stage.Phases[insertIdx].Bound;
            if (nextBound - prevBound >= 2)
                return (prevBound + nextBound) / 2;
            return prevBound;
        }

        int softCap = Math.Min(_mapWidth, 3000);
        if (prevBound + 300 <= softCap)
            return prevBound + 300;
        if (prevBound < _mapWidth)
            return Math.Min(_mapWidth, prevBound + 200);

        return prevBound;
    }

    private List<string> GetStageProgressionWarnings(Lf2rStageDef? stage)
    {
        var warnings = new List<string>();
        if (stage == null)
            return warnings;

        if (stage.Id < 50)
        {
            for (int i = 1; i < stage.Phases.Count; i++)
            {
                if (stage.Phases[i].Bound <= stage.Phases[i - 1].Bound)
                {
                    warnings.Add($"⚠ 第 {i - 1} 與第 {i} 波推進界線相同或未遞增（{stage.Phases[i - 1].Bound} → {stage.Phases[i].Bound}），請調降前一波或調高後一波以免卡關");
                    break;
                }
            }
        }

        if (_currentBgDoc != null)
        {
            for (int i = 0; i < stage.Phases.Count; i++)
            {
                if (stage.Phases[i].Bound > _mapWidth)
                {
                    warnings.Add($"⚠ 第 {i} 波推進界線 ({stage.Phases[i].Bound}) 大於地圖寬度 ({_mapWidth})");
                    break;
                }
            }
        }

        return warnings;
    }

    private void UpdateStatusSummary()
    {
        var stage = CmbStages.SelectedItem as Lf2rStageDef;
        var phase = (PhaseGrid.SelectedItem as PhaseRow)?.Phase;
        if (stage == null || phase == null) return;

        var warnings = GetStageProgressionWarnings(stage);
        if (warnings.Count > 0)
        {
            StatusBannerHelper.SetWarning(StatusBanner, TxtStatus, string.Join(" ｜ ", warnings));
            return;
        }

        int loadedSprites = _objectCatalog.Values.Count(a => a.StandingPngBytes != null);
        string dirtyTag = _isDataBgOrderDirty ? "｜*_data.txt 地圖待存檔" : "";
        StatusBannerHelper.SetSuccess(StatusBanner, TxtStatus,
            $"{stage.DisplayTitle}｜波次 #{PhaseGrid.SelectedIndex}（推進界線: {phase.Bound}）｜項目 {phase.Spawns.Count}｜試算 {GetSimulatedPlayers()}P｜角色圖 {loadedSprites} 張{dirtyTag}");
    }

    private string GetObjectShortName(int id)
        => _objectCatalog.TryGetValue(id, out var asset) ? asset.Name : $"id:{id}";
    
    private string GetSpawnDisplayName(Lf2rStageSpawn sp)
    {
        if (sp.Id == 300 && sp.Act.HasValue)
        {
            var preset = HostagePresets.FirstOrDefault(h => h.Act == sp.Act.Value);
            if (preset != null)
                return $"人質: {preset.CharName}";
        }
        return GetObjectShortName(sp.Id);
    }

    #endregion

    #region 角色參數設定彈窗 & 大頭貼圖鑑選角

    private void OpenSpawnParamsPopup(SpawnRow row)
    {
        var sp = row.Spawn;
        int chosenId = sp.Id;

        var win = new Window
        {
            Title = "角色 / 道具參數設定",
            Width = 455,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Application.Current.MainWindow,
            ResizeMode = ResizeMode.NoResize,
            WindowStyle = WindowStyle.ToolWindow,
            Background = new SolidColorBrush(Color.FromRgb(30, 30, 34)),
            Foreground = new SolidColorBrush(Color.FromRgb(230, 230, 230))
        };

        var root = new StackPanel { Margin = new Thickness(14) };

        var headerDock = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        _portraitCache.TryGetValue(chosenId, out var initPortrait);
        var portraitImg = new Image
        {
            Source = initPortrait,
            Width = 42,
            Height = 42,
            Stretch = Stretch.Uniform,
            Margin = new Thickness(0, 0, 10, 0)
        };
        RenderOptions.SetBitmapScalingMode(portraitImg, BitmapScalingMode.NearestNeighbor);
        DockPanel.SetDock(portraitImg, Dock.Left);
        headerDock.Children.Add(portraitImg);

        var btnChangeChar = new Button
        {
            Content = "更換...",
            Padding = new Thickness(12, 4, 12, 4),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "從大頭貼清單挑選要替換的角色或道具"
        };
        DockPanel.SetDock(btnChangeChar, Dock.Right);
        headerDock.Children.Add(btnChangeChar);

        var lblObjTitle = new TextBlock
        {
            FontSize = 14,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center
        };
        headerDock.Children.Add(lblObjTitle);
        root.Children.Add(headerDock);

        var paramGrid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        paramGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(88) });
        paramGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        paramGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        paramGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(88) });
        paramGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int r = 0; r < 6; r++)
            paramGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        TextBox MakeBox(string val, string tip)
        {
            var tb = new TextBox
            {
                Text = val,
                Padding = new Thickness(6, 4, 6, 4),
                Margin = new Thickness(0, 0, 0, 6),
                ToolTip = tip
            };
            TextBoxBehavior.SetSelectAllOnFocus(tb, true);
            return tb;
        }

        void AddField(int r, int colLabel, string label, string tip, TextBox box)
        {
            var tb = new TextBlock
            {
                Text = label,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 6),
                ToolTip = tip
            };
            Grid.SetRow(tb, r);
            Grid.SetColumn(tb, colLabel);
            Grid.SetRow(box, r);
            Grid.SetColumn(box, colLabel + 1);
            paramGrid.Children.Add(tb);
            paramGrid.Children.Add(box);
        }

        const string tipHp = "對應參數：hp\n角色或人質的血量（武器／補品道具可留空）";
        const string tipX = "對應參數：x\n留空＝預設從推進界線右側場外進場；\n填正數＝指定 X 座標（可能附帶向右 0~300px 隨機偏移）；\n填負數（如 -1000）＝從畫面外生成（實際位置隨當下鏡頭在左或右進場）";
        const string tipRatio = "對應參數：ratio\n依玩家人數倍率決定生出幾隻。\n例如 0.5 代表 2 人才生 1 隻（1 人時不會出現）；2 代表每位玩家多生 2 隻；留空＝固定 1 隻";
        const string tipTimes = "對應參數：times\n同一列重複出現的次數（不填預設 1 次）。\n若要讓小兵在 <boss> 存活期間無限補兵，這裡需留空；場上沒有 <boss> 時可正常設定次數";
        const string tipId = "對應參數：id\n物件編號（對應 _data.txt）。\n常用特殊碼：1000=隨機主角、3000=隨機雜兵、300=人質";
        const string tipY = "對應參數：y\n出場垂直高度。填負數（例如 -500）會從天上降下來（僅對人物有效）";
        const string tipAct = "對應參數：act\n剛出場時的動作影格編號（例如 211 一出現就跳）。\n當物件編號=300（人質）時，由這個值決定出現哪隻角色（0=Monk, 10=Mark, 20=Jack, 30=Sorcerer, 40=Bandit, 50=Hunter, 60=Jan）";
        const string tipRes = "對應參數：reserve\n人質（id:300）的復活／備用次數";
        const string tipJoin = "對應參數：join\n敵人被打倒或達成條件後加入我方隊伍時擁有的血量（設定此項才會觸發倒戈加入我方）";
        const string tipJoinRes = "對應參數：join_reserve\n加入我方時的復活次數參數；實測 LF2 / LF2R 引擎多數情況不吃此欄位，加入後通常仍只有 1 命（多命友軍請改用 id:300 人質搭 reserve）";
        const string tipComment = "對應語法：#...\n寫在 _stage.txt 行尾的備註文字，不影響遊戲運作";

        var txtHp = MakeBox(sp.Hp?.ToString(CultureInfo.InvariantCulture) ?? "", tipHp);
        var txtX = MakeBox(sp.X?.ToString(CultureInfo.InvariantCulture) ?? "", tipX);
        var txtRatio = MakeBox(sp.Ratio?.ToString("0.###", CultureInfo.InvariantCulture) ?? "", tipRatio);
        var txtTimes = MakeBox(sp.Times?.ToString(CultureInfo.InvariantCulture) ?? "", tipTimes);
        var txtId = MakeBox(chosenId.ToString(CultureInfo.InvariantCulture), tipId);
        var txtY = MakeBox(sp.Y?.ToString(CultureInfo.InvariantCulture) ?? "", tipY);
        var txtAct = MakeBox(sp.Act?.ToString(CultureInfo.InvariantCulture) ?? "", tipAct);
        var txtReserve = MakeBox(sp.Reserve?.ToString(CultureInfo.InvariantCulture) ?? "", tipRes);
        var txtJoin = MakeBox(sp.Join?.ToString(CultureInfo.InvariantCulture) ?? "", tipJoin);
        var txtJoinRes = MakeBox(sp.JoinReserve?.ToString(CultureInfo.InvariantCulture) ?? "", tipJoinRes);
        var txtComment = MakeBox(sp.Comment, tipComment);

        AddField(0, 0, "血量：", tipHp, txtHp);
        AddField(0, 3, "出場位置：", tipX, txtX);
        AddField(1, 0, "人數倍率：", tipRatio, txtRatio);
        AddField(1, 3, "重複次數：", tipTimes, txtTimes);
        AddField(2, 0, "物件編號：", tipId, txtId);
        AddField(2, 3, "空降高度：", tipY, txtY);
        AddField(3, 0, "出場動作：", tipAct, txtAct);
        AddField(3, 3, "復活次數：", tipRes, txtReserve);
        AddField(4, 0, "加入血量：", tipJoin, txtJoin);
        AddField(4, 3, "加入復活數：", tipJoinRes, txtJoinRes);
        AddField(5, 0, "行尾備註：", tipComment, txtComment);

        root.Children.Add(paramGrid);

        // 人質專用被救角色選單（只在物件編號為 300 時顯示）
        var hostagePanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 10),
            Visibility = chosenId == 300 ? Visibility.Visible : Visibility.Collapsed
        };
        hostagePanel.Children.Add(new TextBlock
        {
            Text = "被救人質：",
            Width = 88,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "直接選擇要被救出的人質角色，會自動對應設定出場動作 (act)"
        });
        var cmbHostage = new ComboBox
        {
            Width = 175,
            ItemsSource = HostagePresets,
            DisplayMemberPath = "ComboLabel"
        };
        hostagePanel.Children.Add(cmbHostage);
        root.Children.Add(hostagePanel);

        bool syncingHostage = false;
        void SyncHostageFromInputs()
        {
            syncingHostage = true;
            try
            {
                hostagePanel.Visibility = chosenId == 300 ? Visibility.Visible : Visibility.Collapsed;
                if (chosenId == 300 && TryParseInt(txtAct.Text, out int actVal))
                {
                    var preset = HostagePresets.FirstOrDefault(h => h.Act == actVal);
                    cmbHostage.SelectedItem = preset;
                    if (preset != null)
                    {
                        _hostageSpriteCache.TryGetValue(preset.Act, out var hs);
                        portraitImg.Source = hs ?? (_portraitCache.TryGetValue(300, out var p300) ? p300 : null);
                        lblObjTitle.Text = $"人質：{preset.CharName} (編號: 300)";
                        return;
                    }
                }

                _portraitCache.TryGetValue(chosenId, out var p);
                portraitImg.Source = p;
                lblObjTitle.Text = $"{GetObjectShortName(chosenId)} (編號: {chosenId})";
            }
            finally
            {
                syncingHostage = false;
            }
        }

        cmbHostage.SelectionChanged += (_, _) =>
        {
            if (syncingHostage || cmbHostage.SelectedItem is not HostagePreset preset) return;
            txtAct.Text = preset.Act.ToString(CultureInfo.InvariantCulture);
            SyncHostageFromInputs();
        };

        txtAct.TextChanged += (_, _) =>
        {
            if (!syncingHostage)
                SyncHostageFromInputs();
        };

        SyncHostageFromInputs();

        // 身分選擇
        var rolePanel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 12) };
        rolePanel.Children.Add(new TextBlock
        {
            Text = "單位身分：",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            ToolTip = "決定該角色在波次中的角色標籤（一般 / <boss> / <soldier>）"
        });
        var rbNormal = new RadioButton
        {
            Content = "一般 / 道具",
            GroupName = "PopupRole",
            IsChecked = sp.Role == Lf2rSpawnRole.Normal,
            Margin = new Thickness(0, 0, 14, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "普通敵人、人質或補品道具（不加標籤）"
        };
        var rbBoss = new RadioButton
        {
            Content = "魔王",
            GroupName = "PopupRole",
            IsChecked = sp.Role == Lf2rSpawnRole.Boss,
            Margin = new Thickness(0, 0, 14, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "對應標籤：<boss>\n只要場上還有魔王存活，同波的小兵就會持續無限補兵"
        };
        var rbSoldier = new RadioButton
        {
            Content = "小兵",
            GroupName = "PopupRole",
            IsChecked = sp.Role == Lf2rSpawnRole.Soldier,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "對應標籤：<soldier>\n只要場上還有魔王存活就會無限補兵（欲無限補兵時不可填重複次數）；場上無魔王時可正常搭配次數使用"
        };
        rolePanel.Children.Add(rbNormal);
        rolePanel.Children.Add(rbBoss);
        rolePanel.Children.Add(rbSoldier);
        root.Children.Add(rolePanel);

        btnChangeChar.Click += (_, _) =>
        {
            var picked = ShowPortraitPickerDialog("更換角色 / 道具", win);
            if (picked == null) return;
            chosenId = picked.Asset.Id;
            txtId.Text = chosenId.ToString(CultureInfo.InvariantCulture);
            if (picked.IsHostagePreset)
            {
                txtAct.Text = picked.PresetAct!.Value.ToString(CultureInfo.InvariantCulture);
                if (string.IsNullOrWhiteSpace(txtHp.Text)) txtHp.Text = "100";
                if (string.IsNullOrWhiteSpace(txtY.Text)) txtY.Text = "0";
                if (string.IsNullOrWhiteSpace(txtReserve.Text)) txtReserve.Text = "5";
            }
            SyncHostageFromInputs();
        };

        txtId.TextChanged += (_, _) =>
        {
            if (TryParseInt(txtId.Text, out int newId))
            {
                chosenId = newId;
                SyncHostageFromInputs();
            }
        };

        var bottomBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 4, 0, 0)
        };
        var btnOk = new Button { Content = "套用", Width = 78, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var btnCancel = new Button { Content = "取消", Width = 78, IsCancel = true };
        btnOk.Click += (_, _) => win.DialogResult = true;
        bottomBar.Children.Add(btnOk);
        bottomBar.Children.Add(btnCancel);
        root.Children.Add(bottomBar);

        win.Content = root;
        if (win.ShowDialog() != true)
            return;

        CommitPendingTextUndo();
        PushUndoSnapshot(CaptureSnapshot());

        sp.Id = TryParseInt(txtId.Text, out int finalId) ? finalId : chosenId;
        sp.Hp = TryParseInt(txtHp.Text, out int hp) ? hp : null;
        sp.X = TryParseInt(txtX.Text, out int x) ? x : null;
        sp.Ratio = TryParseDouble(txtRatio.Text, out double ratio) ? ratio : null;
        sp.Times = TryParseInt(txtTimes.Text, out int times) ? times : null;
        sp.Y = TryParseInt(txtY.Text, out int y) ? y : null;
        sp.Act = TryParseInt(txtAct.Text, out int act) ? act : null;
        sp.Reserve = TryParseInt(txtReserve.Text, out int res) ? res : null;
        sp.Join = TryParseInt(txtJoin.Text, out int join) ? join : null;
        sp.JoinReserve = TryParseInt(txtJoinRes.Text, out int jr) ? jr : null;
        sp.Comment = txtComment.Text.Trim();
        sp.Role = rbBoss.IsChecked == true ? Lf2rSpawnRole.Boss : (rbSoldier.IsChecked == true ? Lf2rSpawnRole.Soldier : Lf2rSpawnRole.Normal);

        _objectCatalog.TryGetValue(sp.Id, out var asset);
        row.UpdateAsset(asset, GetSpawnVisualImage(sp, forMapStanding: false));

        if (PhaseGrid.SelectedItem is PhaseRow pRow)
            pRow.NotifyAll(GetSimulatedPlayers());
        RebuildStageVisuals();
        UpdateStatusSummary();
    }

    private CatalogDisplayItem? ShowPortraitPickerDialog(string title, Window? owner = null)
    {
        var win = new Window
        {
            Title = title,
            Width = 660,
            Height = 520,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner ?? Application.Current.MainWindow,
            Background = new SolidColorBrush(Color.FromRgb(30, 30, 34)),
            Foreground = new SolidColorBrush(Color.FromRgb(230, 230, 230))
        };

        var root = new Grid { Margin = new Thickness(12) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var topBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        var txtSearch = new TextBox { Width = 190, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 10, 0) };
        TextBoxBehavior.SetSelectAllOnFocus(txtSearch, true);

        var rbAll = new RadioButton { Content = "全部", IsChecked = true, GroupName = "PickerFilter", Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        var rbChar = new RadioButton { Content = "角色", GroupName = "PickerFilter", Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        var rbItem = new RadioButton { Content = "道具/武器", GroupName = "PickerFilter", Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        var rbSpecial = new RadioButton { Content = "特殊/人質(1000/3000/300)", GroupName = "PickerFilter", VerticalAlignment = VerticalAlignment.Center };

        topBar.Children.Add(new TextBlock { Text = "搜尋：", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) });
        topBar.Children.Add(txtSearch);
        topBar.Children.Add(rbAll);
        topBar.Children.Add(rbChar);
        topBar.Children.Add(rbItem);
        topBar.Children.Add(rbSpecial);
        Grid.SetRow(topBar, 0);
        root.Children.Add(topBar);

        var wrap = new WrapPanel();
        var scroll = new ScrollViewer
        {
            Content = wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = new SolidColorBrush(Color.FromRgb(22, 22, 26))
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);

        var bottomBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0)
        };
        var btnCancel = new Button { Content = "取消", Width = 80, IsCancel = true };
        bottomBar.Children.Add(btnCancel);
        Grid.SetRow(bottomBar, 2);
        root.Children.Add(bottomBar);

        CatalogDisplayItem? chosen = null;

        void RebuildCards()
        {
            wrap.Children.Clear();
            string q = txtSearch.Text.Trim();

            foreach (var item in _catalogItems)
            {
                if (rbChar.IsChecked == true && (item.Asset.Type != 0 || item.Asset.IsSpecialBuiltIn || item.IsHostagePreset)) continue;
                if (rbItem.IsChecked == true && (item.Asset.Type is 0 or 3 or 5 || item.IsHostagePreset)) continue;
                if (rbSpecial.IsChecked == true && !item.Asset.IsSpecialBuiltIn && !item.IsHostagePreset && item.Asset.Id != 300) continue;

                if (!string.IsNullOrEmpty(q) &&
                    !item.DisplayLabel.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !item.Asset.Id.ToString(CultureInfo.InvariantCulture).Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var cardStack = new StackPanel { Width = 104 };
                var img = new Image
                {
                    Source = item.PortraitImage,
                    Width = 48,
                    Height = 48,
                    Stretch = Stretch.Uniform,
                    Margin = new Thickness(0, 0, 0, 4)
                };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.NearestNeighbor);
                cardStack.Children.Add(img);
                cardStack.Children.Add(new TextBlock
                {
                    Text = item.IsHostagePreset ? item.DisplayLabel : $"{item.Asset.Id} {item.Asset.Name}",
                    FontSize = 11,
                    TextAlignment = TextAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    ToolTip = item.DisplayLabel
                });

                var btn = new Button
                {
                    Content = cardStack,
                    Padding = new Thickness(6),
                    Margin = new Thickness(4)
                };
                btn.Click += (_, _) =>
                {
                    chosen = item;
                    win.DialogResult = true;
                };
                wrap.Children.Add(btn);
            }
        }

        txtSearch.TextChanged += (_, _) => RebuildCards();
        rbAll.Checked += (_, _) => RebuildCards();
        rbChar.Checked += (_, _) => RebuildCards();
        rbItem.Checked += (_, _) => RebuildCards();
        rbSpecial.Checked += (_, _) => RebuildCards();

        RebuildCards();
        win.Content = root;
        txtSearch.Focus();
        return win.ShowDialog() == true ? chosen : null;
    }

    #endregion

    private static bool TryParseInt(string s, out int val)
        => int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out val);

    private static bool TryParseDouble(string s, out double val)
        => double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out val);

    private sealed class CatalogDisplayItem
    {
        public CatalogDisplayItem(Lf2rObjectAsset asset, ImageSource? portrait, int? presetAct = null, string? customLabel = null)
        {
            Asset = asset;
            PortraitImage = portrait;
            PresetAct = presetAct;
            DisplayLabel = customLabel ?? asset.DisplayLabel;
        }

        public Lf2rObjectAsset Asset { get; }
        public ImageSource? PortraitImage { get; }
        public int? PresetAct { get; }
        public bool IsHostagePreset => PresetAct.HasValue;
        public string DisplayLabel { get; }
    }

    private sealed class PhaseRow : INotifyPropertyChanged
    {
        private int _players;

        public PhaseRow(int index, Lf2rPhaseDef phase, int simulatedPlayers)
        {
            Index = index;
            Phase = phase;
            _players = simulatedPlayers;
        }

        public int Index { get; }
        public Lf2rPhaseDef Phase { get; }
        public int Bound => Phase.Bound;
        public string MusicDisplay => string.IsNullOrWhiteSpace(Phase.Music)
            ? "-"
            : (Phase.Music!.StartsWith("mp3/", StringComparison.OrdinalIgnoreCase) ? Phase.Music[4..] : Phase.Music);
        public string Comment => Phase.Comment;

        public string SimCountText
        {
            get
            {
                int total = 0;
                foreach (var sp in Phase.Spawns)
                {
                    int r = sp.Ratio.HasValue ? (int)Math.Floor(_players * sp.Ratio.Value) : 1;
                    int t = sp.Times ?? 1;
                    total += (sp.Role == Lf2rSpawnRole.Soldier && !sp.Times.HasValue)
                        ? Math.Max(1, r)
                        : Math.Max(0, r) * Math.Max(1, t);
                }
                return $"{total}隻";
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public void NotifyAll(int simulatedPlayers)
        {
            _players = simulatedPlayers;
            OnPropertyChanged(nameof(Bound));
            OnPropertyChanged(nameof(MusicDisplay));
            OnPropertyChanged(nameof(SimCountText));
            OnPropertyChanged(nameof(Comment));
        }

        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private sealed class SpawnRow : INotifyPropertyChanged
    {
        private Lf2rObjectAsset? _asset;

        public SpawnRow(int index, Lf2rStageSpawn spawn, Lf2rObjectAsset? asset, ImageSource? portrait)
        {
            Index = index;
            Spawn = spawn;
            _asset = asset;
            PortraitImage = portrait;
        }

        public int Index { get; }
        public Lf2rStageSpawn Spawn { get; }
        public ImageSource? PortraitImage { get; private set; }

        public string NameDisplay
        {
            get
            {
                if (Spawn.Id == 300 && Spawn.Act.HasValue)
                {
                    var preset = HostagePresets.FirstOrDefault(h => h.Act == Spawn.Act.Value);
                    if (preset != null)
                        return $"人質: {preset.CharName} (300)";
                }

                return _asset != null
                    ? $"{_asset.Name} ({Spawn.Id})"
                    : (string.IsNullOrWhiteSpace(Spawn.Comment) ? $"id:{Spawn.Id}" : $"{Spawn.Comment} ({Spawn.Id})");
            }
        }

        public string RoleDisplay => Spawn.Role switch
        {
            Lf2rSpawnRole.Boss => "魔王",
            Lf2rSpawnRole.Soldier => "小兵",
            _ => "一般"
        };

        public string HpDisplay => Spawn.Hp?.ToString(CultureInfo.InvariantCulture) ?? "-";
        public string XDisplay => Spawn.X?.ToString(CultureInfo.InvariantCulture) ?? "右";

        public void UpdateAsset(Lf2rObjectAsset? asset, ImageSource? portrait)
        {
            _asset = asset;
            PortraitImage = portrait;
            NotifyAll();
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public void NotifyAll()
        {
            OnPropertyChanged(nameof(PortraitImage));
            OnPropertyChanged(nameof(NameDisplay));
            OnPropertyChanged(nameof(RoleDisplay));
            OnPropertyChanged(nameof(HpDisplay));
            OnPropertyChanged(nameof(XDisplay));
        }

        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}