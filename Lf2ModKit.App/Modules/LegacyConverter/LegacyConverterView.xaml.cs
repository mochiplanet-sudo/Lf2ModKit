using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Lf2ModKit.Core.LegacyConverter;

namespace Lf2ModKit.App.Modules.LegacyConverter;

public partial class LegacyConverterView : UserControl
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
    private static readonly Brush SuccessBg = CreateFrozenBrush(0x1B, 0x3A, 0x24);
    private static readonly Brush SuccessFg = CreateFrozenBrush(0x81, 0xC7, 0x84);
    private static readonly Brush ErrorBg = CreateFrozenBrush(0x3E, 0x1A, 0x1E);
    private static readonly Brush ErrorFg = CreateFrozenBrush(0xFF, 0x8A, 0x80);
    private static readonly Brush ActiveTabBg = CreateFrozenBrush(0x3A, 0x3A, 0x46);
    private static readonly Brush ActiveTabBorder = CreateFrozenBrush(0x56, 0x9C, 0xD6);

    private bool _isInitialized;
    private bool _suppressSourceChanged;
    private bool _showingReferencesTab;
    private string? _loadedFilePath;
    private string? _lastExportParentDir;

    private string? _lastOutputTargetPath;
    private bool _lastOutputIsFolder;
    private DispatcherTimer? _exportFeedbackTimer;

    public LegacyConverterView()
    {
        InitializeComponent();
        _isInitialized = true;
        UpdateRightTabVisuals();
        UpdatePackOptionVisuals();
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private void UserControl_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void UserControl_PreviewDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return;

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0)
            return;

        e.Handled = true;
        string target = paths[0];

        if (File.Exists(target))
        {
            LoadSingleFile(target);
        }
        else if (Directory.Exists(target))
        {
            SetStatusError("請拖入單一 .txt 檔案；若要設定「資源搜尋目錄」，請勾選打包選項後點「選擇目錄...」。");
        }
    }

    private void BtnOpenFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "選擇經典版 LF2 設定檔 (.txt)",
            Filter = "LF2 文字設定檔 (*.txt)|*.txt|所有檔案 (*.*)|*.*"
        };

        if (dlg.ShowDialog() == true)
        {
            LoadSingleFile(dlg.FileName);
        }
    }

    private void BtnBrowsePackRoot_Click(object sender, RoutedEventArgs e)
    {
        string? initDir = !string.IsNullOrWhiteSpace(TxtPackSourceRoot.Text) && Directory.Exists(TxtPackSourceRoot.Text)
            ? TxtPackSourceRoot.Text
            : (_loadedFilePath != null ? Path.GetDirectoryName(_loadedFilePath) : null);

        var dlg = new OpenFolderDialog
        {
            Title = "選擇舊版／LF2 資源搜尋根目錄（設定後切換其他 .txt 不會被覆蓋）",
            InitialDirectory = initDir
        };

        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            TxtPackSourceRoot.Text = dlg.FolderName;
            SetStatusSuccess($"資源搜尋目錄已設為：{dlg.FolderName}");
        }
    }

    private void BtnClearSource_Click(object sender, RoutedEventArgs e)
    {
        _loadedFilePath = null;
        TxtSourcePath.Text = "（未指定檔案，可將 .txt 拖入視窗，或直接貼在下方左側欄）";
        ResetExportFeedbackImmediate();

        _suppressSourceChanged = true;
        TxtSource.Clear();
        _suppressSourceChanged = false;

        TxtOutput.Clear();
        TxtReferences.Clear();
        BtnTabRefs.Content = "資源清單 (0)";
        TxtDetectSummary.Text = "偵測資訊：等待輸入來源...";
        SetStatusSuccess("已清空來源與預覽內容。");
    }

    private void BtnTabPreview_Click(object sender, RoutedEventArgs e)
    {
        _showingReferencesTab = false;
        UpdateRightTabVisuals();
    }

    private void BtnTabRefs_Click(object sender, RoutedEventArgs e)
    {
        _showingReferencesTab = true;
        UpdateRightTabVisuals();
    }

    private void UpdateRightTabVisuals()
    {
        if (!_isInitialized) return;

        TxtOutput.Visibility = _showingReferencesTab ? Visibility.Collapsed : Visibility.Visible;
        TxtReferences.Visibility = _showingReferencesTab ? Visibility.Visible : Visibility.Collapsed;
        BtnCopy.Content = _showingReferencesTab ? "複製清單" : "複製結果";

        if (_showingReferencesTab)
        {
            BtnTabRefs.Background = ActiveTabBg;
            BtnTabRefs.BorderBrush = ActiveTabBorder;
            BtnTabRefs.FontWeight = FontWeights.Bold;

            BtnTabPreview.ClearValue(BackgroundProperty);
            BtnTabPreview.ClearValue(BorderBrushProperty);
            BtnTabPreview.FontWeight = FontWeights.Normal;
        }
        else
        {
            BtnTabPreview.Background = ActiveTabBg;
            BtnTabPreview.BorderBrush = ActiveTabBorder;
            BtnTabPreview.FontWeight = FontWeights.Bold;

            BtnTabRefs.ClearValue(BackgroundProperty);
            BtnTabRefs.ClearValue(BorderBrushProperty);
            BtnTabRefs.FontWeight = FontWeights.Normal;
        }
    }

    private void PackOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        ResetExportFeedbackImmediate();
        UpdatePackOptionVisuals();
        if (ChkPackAssets.IsChecked == true)
        {
            AutoFillPackSourceRootIfEmpty();
        }
    }

    private void UpdatePackOptionVisuals()
    {
        if (!_isInitialized) return;
        bool pack = ChkPackAssets.IsChecked == true;
        RowPackRoot.Visibility = pack ? Visibility.Visible : Visibility.Collapsed;
        UpdateExportButtonText();
    }

    private void UpdateExportButtonText()
    {
        if (!_isInitialized) return;
        BtnExport.Content = ChkPackAssets.IsChecked == true ? "另存+打包..." : "另存...";
    }

    private void ShowExportFeedback(string label, bool isWarning)
    {
        if (_exportFeedbackTimer == null)
        {
            _exportFeedbackTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.4) };
            _exportFeedbackTimer.Tick += (_, _) => ResetExportFeedbackImmediate();
        }
        else
        {
            _exportFeedbackTimer.Stop();
        }

        BtnExport.IsHitTestVisible = false;
        BtnExport.Content = label;
        BtnExport.Background = isWarning ? ErrorBg : SuccessBg;
        BtnExport.BorderBrush = isWarning ? ErrorFg : SuccessFg;
        BtnExport.Foreground = isWarning ? ErrorFg : SuccessFg;
        BtnExport.FontWeight = FontWeights.Bold;

        _exportFeedbackTimer.Start();
    }

    private void ResetExportFeedbackImmediate()
    {
        if (_exportFeedbackTimer != null)
        {
            _exportFeedbackTimer.Stop();
        }

        BtnExport.IsHitTestVisible = true;
        BtnExport.ClearValue(BackgroundProperty);
        BtnExport.ClearValue(BorderBrushProperty);
        BtnExport.ClearValue(ForegroundProperty);
        BtnExport.FontWeight = FontWeights.Normal;
        UpdateExportButtonText();
    }

    private void AutoFillPackSourceRootIfEmpty()
    {
        if (!string.IsNullOrWhiteSpace(TxtPackSourceRoot.Text) &&
            Directory.Exists(TxtPackSourceRoot.Text.Trim()))
        {
            return;
        }

        string? startDir = _loadedFilePath != null ? Path.GetDirectoryName(_loadedFilePath) : null;
        if (string.IsNullOrWhiteSpace(startDir)) return;

        string? detected = TryAutoDetectAssetRoot(startDir);
        if (!string.IsNullOrWhiteSpace(detected))
        {
            TxtPackSourceRoot.Text = detected;
        }
    }

    private static string? TryAutoDetectAssetRoot(string startDir)
    {
        string? cur = startDir;
        for (int depth = 0; depth < 6 && !string.IsNullOrEmpty(cur); depth++)
        {
            if (Directory.Exists(Path.Combine(cur, "sprite")) &&
                Directory.Exists(Path.Combine(cur, "data")))
            {
                return cur;
            }
            cur = Path.GetDirectoryName(cur);
        }

        cur = startDir;
        for (int depth = 0; depth < 6 && !string.IsNullOrEmpty(cur); depth++)
        {
            if (Directory.Exists(Path.Combine(cur, "sprite")) ||
                Directory.Exists(Path.Combine(cur, "data")) ||
                Directory.Exists(Path.Combine(cur, "_res_pngs")))
            {
                return cur;
            }
            cur = Path.GetDirectoryName(cur);
        }

        return startDir;
    }

    private void BtnCopyOutput_Click(object sender, RoutedEventArgs e)
    {
        string textToCopy = _showingReferencesTab ? TxtReferences.Text : TxtOutput.Text;
        string label = _showingReferencesTab ? "資源清單" : "右側結果";

        if (string.IsNullOrEmpty(textToCopy))
        {
            SetStatusError($"目前沒有可複製的{label}。");
            return;
        }

        Clipboard.SetText(textToCopy);
        SetStatusSuccess($"已將{label}複製到剪貼簿。");
    }

    private void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        if (_exportFeedbackTimer?.IsEnabled == true)
            return;

        if (string.IsNullOrEmpty(TxtOutput.Text))
        {
            SetStatusError("目前沒有可匯出的轉換內容。");
            return;
        }

        if (ChkPackAssets.IsChecked == true)
        {
            RunPackToApp();
            return;
        }

        string defaultName = _loadedFilePath != null
            ? LegacyConverterService.GetRemasteredAppTxtFileName(Path.GetFileName(_loadedFilePath))
            : "converted-r.txt";

        var dlg = new SaveFileDialog
        {
            Title = "另存新版 LF2R 設定檔",
            Filter = "LF2R 文字設定檔 (*.txt)|*.txt|所有檔案 (*.*)|*.*",
            FileName = defaultName,
            InitialDirectory = _loadedFilePath != null ? Path.GetDirectoryName(_loadedFilePath) : null
        };

        if (dlg.ShowDialog() == true)
        {
            try
            {
                File.WriteAllText(dlg.FileName, TxtOutput.Text, Utf8NoBom);
                _lastOutputTargetPath = dlg.FileName;
                _lastOutputIsFolder = false;
                BtnOpenOutputFolder.IsEnabled = true;

                ShowExportFeedback("已儲存!", isWarning: false);
                SetStatusSuccess($"已匯出至：{dlg.FileName}");
            }
            catch (Exception ex)
            {
                SetStatusError($"寫檔失敗：{ex.Message}");
            }
        }
    }

    private void BtnOpenOutputFolder_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastOutputTargetPath))
        {
            SetStatusError("尚未進行任何儲存或打包。");
            return;
        }

        try
        {
            if (_lastOutputIsFolder)
            {
                if (!Directory.Exists(_lastOutputTargetPath))
                {
                    SetStatusError($"找不到輸出資料夾：{_lastOutputTargetPath}");
                    return;
                }
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_lastOutputTargetPath}\"") { UseShellExecute = true });
            }
            else if (File.Exists(_lastOutputTargetPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_lastOutputTargetPath}\"") { UseShellExecute = true });
            }
            else
            {
                string? parent = Path.GetDirectoryName(_lastOutputTargetPath);
                if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{parent}\"") { UseShellExecute = true });
                }
                else
                {
                    SetStatusError($"找不到輸出路徑：{_lastOutputTargetPath}");
                }
            }
        }
        catch (Exception ex)
        {
            SetStatusError($"開啟資料夾失敗：{ex.Message}");
        }
    }

    private void RunPackToApp()
    {
        if (string.IsNullOrWhiteSpace(TxtOutput.Text))
        {
            SetStatusError("請先載入或貼上舊版內容並產生轉換結果。");
            return;
        }

        string sourceRoot = TxtPackSourceRoot.Text.Trim();
        if (string.IsNullOrEmpty(sourceRoot) || !Directory.Exists(sourceRoot))
        {
            var srcDlg = new OpenFolderDialog
            {
                Title = "請選擇舊版／LF2 資源搜尋根目錄（用來抓取圖檔與音效）",
                InitialDirectory = _loadedFilePath != null ? Path.GetDirectoryName(_loadedFilePath) : null
            };

            if (srcDlg.ShowDialog() != true || string.IsNullOrWhiteSpace(srcDlg.FolderName))
                return;

            sourceRoot = srcDlg.FolderName;
            TxtPackSourceRoot.Text = sourceRoot;
        }

        var dstDlg = new OpenFolderDialog
        {
            Title = "選擇輸出位置（若選取的資料夾內已有 app，將直接合併寫入）",
            InitialDirectory = _lastExportParentDir ?? Path.GetDirectoryName(sourceRoot) ?? sourceRoot
        };

        if (dstDlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dstDlg.FolderName))
            return;

        _lastExportParentDir = dstDlg.FolderName;
        bool skipVanilla = ChkSkipVanillaSounds.IsChecked == true;

        try
        {
            LegacyPackResult packResult = LegacyConverterService.PackSingleToAppStructure(
                TxtSource.Text,
                TxtOutput.Text,
                _loadedFilePath,
                sourceRoot,
                _lastExportParentDir,
                skipVanilla);

            TxtReferences.Text = LegacyConverterService.FormatPackReport(packResult);
            _showingReferencesTab = true;
            UpdateRightTabVisuals();

            _lastOutputTargetPath = packResult.PackageFolder;
            _lastOutputIsFolder = true;
            BtnOpenOutputFolder.IsEnabled = true;

            int ready = packResult.Assets.Count(a => a.Status == PackAssetStatus.CopiedReady);
            int rawTodo = packResult.Assets.Count(a => a.Status == PackAssetStatus.CopiedRawTodo);
            int dup = packResult.Assets.Count(a => a.Status == PackAssetStatus.DuplicateConflict);
            int skipped = packResult.Assets.Count(a => a.Status == PackAssetStatus.SkippedVanilla);
            int missing = packResult.Assets.Count(a => a.Status == PackAssetStatus.Missing);

            if (missing > 0 || dup > 0)
            {
                ShowExportFeedback("已建夾(有缺)", isWarning: true);
                SetStatusError($"已打包至 {packResult.PackageFolder}（就緒 {ready}、待轉 {rawTodo}、略過原版 {skipped}），另有缺檔 {missing} 項／同名衝突 {dup} 筆，請查看右側清單！");
            }
            else
            {
                ShowExportFeedback("已打包!", isWarning: false);
                SetStatusSuccess($"已打包至 {packResult.PackageFolder}：就緒 {ready}、待轉檔 _raw_todo {rawTodo}、略過原版音效 {skipped}、缺檔 0 項。");
            }
        }
        catch (Exception ex)
        {
            SetStatusError($"打包失敗：{ex.Message}");
        }
    }

    private void TxtSource_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isInitialized || _suppressSourceChanged)
            return;

        RunSingleConversion();
    }

    private void Option_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized)
            return;

        bool allowScaleInputs = ChkAutoScale.IsChecked == true;
        TxtOffset.IsEnabled = allowScaleInputs;
        TxtCanvas.IsEnabled = allowScaleInputs;

        RunSingleConversion();
    }

    private void LoadSingleFile(string filePath)
    {
        try
        {
            string content = File.ReadAllText(filePath, Encoding.UTF8);
            _loadedFilePath = filePath;
            TxtSourcePath.Text = filePath;
            ResetExportFeedbackImmediate();
            AutoFillPackSourceRootIfEmpty();

            _suppressSourceChanged = true;
            TxtSource.Text = content;
            _suppressSourceChanged = false;

            RunSingleConversion();
        }
        catch (Exception ex)
        {
            SetStatusError($"讀取檔案失敗：{ex.Message}");
        }
    }

    private void RunSingleConversion()
    {
        string source = TxtSource.Text;
        if (string.IsNullOrWhiteSpace(source))
        {
            TxtOutput.Clear();
            TxtReferences.Clear();
            BtnTabRefs.Content = "資源清單 (0)";
            TxtDetectSummary.Text = "偵測資訊：等待輸入來源...";
            SetStatusSuccess("就緒：可拖入 .txt 檔或貼上舊版內容。");
            return;
        }

        if (!TryBuildOptions(out LegacyConvertOptions? options, out string? error))
        {
            SetStatusError(error!);
            return;
        }

        try
        {
            LegacyConvertResult result = LegacyConverterService.ConvertText(source, options);
            TxtOutput.Text = result.Content;

            string sourceLabel = _loadedFilePath != null ? Path.GetFileName(_loadedFilePath) : "手動輸入內容";
            TxtReferences.Text = LegacyConverterService.FormatDependencyReport(result.Dependencies, sourceLabel);
            BtnTabRefs.Content = $"資源清單 ({result.Dependencies.TotalCount})";

            if (!result.HasBmpSection && result.FrameCount == 0)
            {
                TxtDetectSummary.Text = "偵測資訊：未找到 <bmp_begin> 或 <frame> 區塊。";
                SetStatusError("輸入內容未包含經典版 LF2 標籤 (<bmp_begin> / <frame>)，請確認來源格式。");
                return;
            }

            string typeLabel = result.IsCharacter ? "角色" : "氣功／物件";
            string canvasLabel = result.OriginalCanvasW.HasValue && result.AppliedCanvasW.HasValue
                ? $"{result.OriginalCanvasW}×{result.OriginalCanvasH} → {result.AppliedCanvasW}×{result.AppliedCanvasH}"
                : "未偵測到 file()";

            string multiSizeWarn = result.DistinctCanvasSizes.Count > 1
                ? $" ｜ ⚠ 多尺寸圖集 ({string.Join(" / ", result.DistinctCanvasSizes)})"
                : string.Empty;

            TxtDetectSummary.Text =
                $"偵測類型：{typeLabel} ｜ 影格數：{result.FrameCount} ｜ 畫布：{canvasLabel} ｜ 套用偏移：({result.OffsetX}, {result.OffsetY}) ｜ 預設中心：({result.DefaultCenterX}, {result.DefaultCenterY}) ｜ resized：{result.AppliedResized} ｜ TODO 提醒：{result.TodoItems.Count} 項{multiSizeWarn}";

            if (result.TodoItems.Count > 0)
            {
                SetStatusSuccess($"轉換完成（共 {result.FrameCount} 格，抓出 {result.Dependencies.TotalCount} 項引用資源）。右側可直接改好檔名與路徑後按「另存」。");
            }
            else
            {
                SetStatusSuccess($"轉換完成（共 {result.FrameCount} 格，抓出 {result.Dependencies.TotalCount} 項引用資源）。");
            }
        }
        catch (Exception ex)
        {
            SetStatusError($"轉換失敗：{ex.Message}");
        }
    }

    private bool TryBuildOptions(out LegacyConvertOptions? options, out string? errorMessage)
    {
        options = null;
        errorMessage = null;

        bool noOffset = ChkAutoScale.IsChecked != true;
        bool includeTodo = ChkIncludeTodo.IsChecked == true;

        int? offsetX = null, offsetY = null;
        if (!noOffset && !string.IsNullOrWhiteSpace(TxtOffset.Text))
        {
            if (!TryParseIntPair(TxtOffset.Text, out int ox, out int oy))
            {
                errorMessage = "「偏移 X,Y」格式錯誤，請輸入兩個以逗號分隔的整數（例如 5,2）。";
                return false;
            }
            offsetX = ox;
            offsetY = oy;
        }

        int? canvasW = null, canvasH = null;
        if (!noOffset && !string.IsNullOrWhiteSpace(TxtCanvas.Text))
        {
            if (!TryParseIntPair(TxtCanvas.Text, out int cw, out int ch) || cw <= 0 || ch <= 0)
            {
                errorMessage = "「畫布 W,H」格式錯誤，請輸入兩個正整數（例如 92,52）。";
                return false;
            }
            canvasW = cw;
            canvasH = ch;
        }

        int? baseCx = null, baseCy = null;
        if (!string.IsNullOrWhiteSpace(TxtBaseCenter.Text))
        {
            if (!TryParseIntPair(TxtBaseCenter.Text, out int cx, out int cy))
            {
                errorMessage = "「基準中心 X,Y」格式錯誤，請輸入兩個以逗號分隔的整數（例如 55,23）。";
                return false;
            }
            baseCx = cx;
            baseCy = cy;
        }

        int? resized = null;
        if (!string.IsNullOrWhiteSpace(TxtResized.Text))
        {
            if (!int.TryParse(TxtResized.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int r) || r <= 0)
            {
                errorMessage = "「resized」必須為正整數（例如 1 或 3）。";
                return false;
            }
            resized = r;
        }

        options = new LegacyConvertOptions
        {
            NoOffset = noOffset,
            OffsetX = offsetX,
            OffsetY = offsetY,
            CanvasW = canvasW,
            CanvasH = canvasH,
            BaseCenterX = baseCx,
            BaseCenterY = baseCy,
            Resized = resized,
            IncludeTodoComments = includeTodo,
            InferredName = _loadedFilePath != null
                ? LegacyConverterService.InferObjectNameFromFilePath(_loadedFilePath)
                : null
        };

        return true;
    }

    private static bool TryParseIntPair(string raw, out int a, out int b)
    {
        a = 0;
        b = 0;
        string[] parts = raw.Split(',', StringSplitOptions.TrimEntries);
        return parts.Length == 2
            && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out a)
            && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out b);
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