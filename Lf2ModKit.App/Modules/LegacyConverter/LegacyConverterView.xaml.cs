using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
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
    private string? _loadedFolderPath;

    public LegacyConverterView()
    {
        InitializeComponent();
        _isInitialized = true;
        UpdateRightTabVisuals();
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

        if (Directory.Exists(target))
        {
            LoadFolder(target);
        }
        else if (File.Exists(target))
        {
            LoadSingleFile(target);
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

    private void BtnOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "選擇包含經典版 .txt 的來源資料夾"
        };

        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            LoadFolder(dlg.FolderName);
        }
    }

    private void BtnClearSource_Click(object sender, RoutedEventArgs e)
    {
        _loadedFilePath = null;
        _loadedFolderPath = null;
        TxtSourcePath.Text = "（未指定檔案或資料夾，可將 .txt 或資料夾拖入視窗，或直接貼在下方左側欄）";
        BtnExport.Content = "另存...";

        _suppressSourceChanged = true;
        TxtSource.Clear();
        _suppressSourceChanged = false;

        TxtOutput.Clear();
        TxtReferences.Clear();
        BtnTabRefs.Content = "引用資源清單 (0)";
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

    private void BtnCopyOutput_Click(object sender, RoutedEventArgs e)
    {
        string textToCopy = _showingReferencesTab ? TxtReferences.Text : TxtOutput.Text;
        string label = _showingReferencesTab ? "引用資源清單" : "右側結果";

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
        if (!TryBuildOptions(out LegacyConvertOptions? options, out string? error))
        {
            SetStatusError(error!);
            return;
        }

        if (_loadedFolderPath != null)
        {
            RunBatchExport(options!);
            return;
        }

        if (string.IsNullOrEmpty(TxtOutput.Text))
        {
            SetStatusError("目前沒有可匯出的轉換內容。");
            return;
        }

        string defaultName = _loadedFilePath != null
            ? LegacyConverterService.GetSuggestedOutputFileName(Path.GetFileName(_loadedFilePath))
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
                SetStatusSuccess($"已匯出至：{dlg.FileName}");
            }
            catch (Exception ex)
            {
                SetStatusError($"寫檔失敗：{ex.Message}");
            }
        }
    }

    private void TxtSource_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isInitialized || _suppressSourceChanged)
            return;

        if (_loadedFolderPath != null)
        {
            _loadedFolderPath = null;
            _loadedFilePath = null;
            TxtSourcePath.Text = "（已切換為手動輸入內容）";
            BtnExport.Content = "另存...";
        }

        RunSingleConversion();
    }

    private void Option_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized)
            return;

        bool allowScaleInputs = ChkAutoScale.IsChecked == true;
        TxtOffset.IsEnabled = allowScaleInputs;
        TxtCanvas.IsEnabled = allowScaleInputs;

        if (_loadedFolderPath != null)
        {
            RefreshFolderPreview();
        }
        else
        {
            RunSingleConversion();
        }
    }

    private void LoadSingleFile(string filePath)
    {
        try
        {
            string content = File.ReadAllText(filePath, Encoding.UTF8);
            _loadedFilePath = filePath;
            _loadedFolderPath = null;
            TxtSourcePath.Text = filePath;
            BtnExport.Content = "另存...";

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

    private void LoadFolder(string folderPath)
    {
        try
        {
            string[] files = Directory.GetFiles(folderPath, "*.txt", SearchOption.TopDirectoryOnly);
            if (files.Length == 0)
            {
                SetStatusError($"資料夾內沒有 .txt 檔案：{folderPath}");
                return;
            }

            _loadedFolderPath = folderPath;
            _loadedFilePath = null;
            TxtSourcePath.Text = folderPath;
            BtnExport.Content = "批次轉換輸出...";

            var sb = new StringBuilder();
            sb.AppendLine($"[資料夾批次模式] 來源：{folderPath}");
            sb.AppendLine($"共掃描到 {files.Length} 個 .txt 檔案：");
            foreach (string f in files)
            {
                sb.AppendLine($"  - {Path.GetFileName(f)}  ->  {LegacyConverterService.GetSuggestedOutputFileName(Path.GetFileName(f))}");
            }

            _suppressSourceChanged = true;
            TxtSource.Text = sb.ToString();
            _suppressSourceChanged = false;

            RefreshFolderPreview();
        }
        catch (Exception ex)
        {
            SetStatusError($"掃描資料夾失敗：{ex.Message}");
        }
    }

    private void RefreshFolderPreview()
    {
        if (_loadedFolderPath == null) return;

        if (!TryBuildOptions(out LegacyConvertOptions? options, out string? error))
        {
            SetStatusError(error!);
            return;
        }

        string modeLabel = options!.NoOffset ? "保留原尺寸 (0,0)" : "依 90/79 自動擴邊 (可被上方欄位覆寫)";
        TxtDetectSummary.Text = $"批次模式：將套用「{modeLabel}」，TODO 註解：{(options.IncludeTodoComments ? "開啟" : "關閉")}。";
        TxtOutput.Text = "已就緒。請點擊右上角「批次轉換輸出...」選擇輸出資料夾，即可一次轉換所有 .txt 並檢視詳細報告。";

        (string batchRefsText, int totalUniqueRefs) = LegacyConverterService.InspectDirectoryDependencies(_loadedFolderPath, options);
        TxtReferences.Text = batchRefsText;
        BtnTabRefs.Content = $"引用資源清單 ({totalUniqueRefs})";

        SetStatusSuccess($"已載入資料夾並掃描出 {totalUniqueRefs} 項引用資源，確認參數後即可點擊「批次轉換輸出...」。");
    }

    private void RunBatchExport(LegacyConvertOptions options)
    {
        if (_loadedFolderPath == null) return;

        var dlg = new OpenFolderDialog
        {
            Title = "選擇新版檔案輸出資料夾",
            InitialDirectory = Path.GetDirectoryName(_loadedFolderPath) ?? _loadedFolderPath
        };

        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.FolderName))
            return;

        string targetDir = dlg.FolderName;
        if (string.Equals(
                Path.GetFullPath(targetDir).TrimEnd('\\', '/'),
                Path.GetFullPath(_loadedFolderPath).TrimEnd('\\', '/'),
                StringComparison.OrdinalIgnoreCase))
        {
            SetStatusError("輸出資料夾不可與來源資料夾相同，避免覆蓋原始舊檔。");
            return;
        }

        try
        {
            BatchConvertSummary summary = LegacyConverterService.ConvertDirectory(_loadedFolderPath, targetDir, options);

            var report = new StringBuilder();
            report.AppendLine($"批次轉換完成：{summary.SucceededFiles} / {summary.TotalFiles} 成功");
            report.AppendLine($"輸出資料夾：{targetDir}");
            report.AppendLine(new string('-', 60));

            var batchDeps = new List<(string FileName, LegacyDependencyReport Report)>();

            foreach (BatchConvertFileReport item in summary.Files)
            {
                string fileName = Path.GetFileName(item.InputFile);
                if (item.Success && item.Result is { } r)
                {
                    batchDeps.Add((fileName, r.Dependencies));
                    string kind = r.IsCharacter ? "角色" : "物件";
                    string canvas = r.OriginalCanvasW.HasValue && r.AppliedCanvasW.HasValue
                        ? $"{r.OriginalCanvasW}x{r.OriginalCanvasH}->{r.AppliedCanvasW}x{r.AppliedCanvasH}"
                        : "未變更";
                    report.AppendLine($"[OK] {fileName} ({kind}) | 畫布: {canvas} | offset: ({r.OffsetX},{r.OffsetY}) | center: ({r.DefaultCenterX},{r.DefaultCenterY}) | TODO: {r.TodoItems.Count}");
                }
                else
                {
                    report.AppendLine($"[ERR] {fileName} | 失敗：{item.ErrorMessage}");
                }
            }

            TxtOutput.Text = report.ToString();

            (string batchRefsText, int totalUniqueRefs) = LegacyConverterService.FormatBatchDependencyReport(batchDeps);
            TxtReferences.Text = batchRefsText;
            BtnTabRefs.Content = $"引用資源清單 ({totalUniqueRefs})";

            TxtDetectSummary.Text = $"批次結果：{summary.SucceededFiles}/{summary.TotalFiles} 成功寫入 {targetDir}";

            if (summary.SucceededFiles == summary.TotalFiles)
                SetStatusSuccess($"批次轉換完成，共輸出 {summary.SucceededFiles} 個檔案（彙整 {totalUniqueRefs} 項引用資源）。");
            else
                SetStatusError($"部分檔案轉換失敗（成功 {summary.SucceededFiles}/{summary.TotalFiles}），請查看右側報告。");
        }
        catch (Exception ex)
        {
            SetStatusError($"批次轉換失敗：{ex.Message}");
        }
    }

    private void RunSingleConversion()
    {
        string source = TxtSource.Text;
        if (string.IsNullOrWhiteSpace(source))
        {
            TxtOutput.Clear();
            TxtReferences.Clear();
            BtnTabRefs.Content = "引用資源清單 (0)";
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
            BtnTabRefs.Content = $"引用資源清單 ({result.Dependencies.TotalCount})";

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

            // <--- 就是加在這裡，替換掉原本的 TxtDetectSummary.Text = ...
            string multiSizeWarn = result.DistinctCanvasSizes.Count > 1
                ? $" ｜ ⚠ 多尺寸圖集 ({string.Join(" / ", result.DistinctCanvasSizes)})"
                : string.Empty;

            TxtDetectSummary.Text =
                $"偵測類型：{typeLabel} ｜ 影格數：{result.FrameCount} ｜ 畫布：{canvasLabel} ｜ 套用偏移：({result.OffsetX}, {result.OffsetY}) ｜ 預設中心：({result.DefaultCenterX}, {result.DefaultCenterY}) ｜ resized：{result.AppliedResized} ｜ TODO 提醒：{result.TodoItems.Count} 項{multiSizeWarn}";

            if (result.TodoItems.Count > 0)
            {
                SetStatusSuccess($"轉換完成（共 {result.FrameCount} 格，抓出 {result.Dependencies.TotalCount} 項引用資源）。右側仍有 {result.TodoItems.Count} 項 <<< TODO 待手動確認。");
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