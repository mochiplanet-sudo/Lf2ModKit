using System;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Lf2ModKit.App.Common;
using Lf2ModKit.Core.Lf2r;
using Microsoft.Win32;

namespace Lf2ModKit.App.Modules.AtlasRenumber;

public partial class AtlasRenumberView : UserControl
{
    private readonly bool _isInitialized;
    private bool _isPopulating;
    private string? _loadedJsonPath;
    private string? _lastSavedJsonPath;
    private ParsedAtlasInfo? _parsed;

    public AtlasRenumberView()
    {
        InitializeComponent();
        _isInitialized = true;
    }

    private void BtnOpenJson_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "JSON 檔案 (*.json)|*.json|所有檔案 (*.*)|*.*"
        };

        if (dialog.ShowDialog() == true)
            LoadJsonFile(dialog.FileName);
    }

    private void UserControl_DragOver(object sender, DragEventArgs e) =>
        FileDropHelper.HandleDragOver(e, allowFiles: true, allowDirectories: false, ".json");

    private void UserControl_Drop(object sender, DragEventArgs e)
    {
        if (FileDropHelper.TryGetDroppedFile(e, out string filePath, ".json"))
        {
            e.Handled = true;
            LoadJsonFile(filePath);
        }
    }

    private void LoadJsonFile(string path)
    {
        if (!File.Exists(path)) return;

        try
        {
            _loadedJsonPath = path;
            TxtFilePath.Text = path;
            TxtSourceJson.Text = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            SetStatus(false, $"讀取檔案失敗：{ex.Message}");
        }
    }

    private void TxtSourceJson_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isInitialized) return;

        _parsed = AtlasRenumberService.Parse(TxtSourceJson.Text);
        if (!_parsed.IsValid)
        {
            NumKeepCount.Maximum = int.MaxValue;
            TxtOutputJson.Text = string.Empty;
            TxtOutputLine.Text = string.Empty;
            SetStatus(false, _parsed.Message);
            return;
        }

        _isPopulating = true;
        try
        {
            TxtDataPrefix.Text = _parsed.DataPrefix;
            TxtImageName.Text = _parsed.ImageFileName;
            TxtStartIndex.Text = _parsed.StartIndex.ToString();
            TxtCellW.Text = _parsed.CellWidth.ToString();
            TxtCellH.Text = _parsed.CellHeight.ToString();
            NumCols.Value = Math.Max(1, _parsed.Columns);
            NumRows.Value = Math.Max(1, _parsed.Rows);
            NumKeepCount.Maximum = Math.Max(1, _parsed.Frames.Count);
            NumKeepCount.Value = Math.Max(1, _parsed.Frames.Count);
        }
        finally
        {
            _isPopulating = false;
        }

        UpdateOutput();
    }

    private void Option_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _isPopulating) return;
        UpdateOutput();
    }

    private void NumericOption_ValueChanged(object sender, RoutedPropertyChangedEventArgs<int> e) =>
        Option_Changed(sender, e);

    private void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;

        bool regrid = RadRegrid.IsChecked == true;
        RegridPanel.Visibility = regrid ? Visibility.Visible : Visibility.Collapsed;
        PreservePanel.Visibility = regrid ? Visibility.Collapsed : Visibility.Visible;
        UpdateOutput();
    }

    private void UpdateOutput()
    {
        if (_parsed is null || !_parsed.IsValid)
        {
            TxtOutputJson.Text = string.Empty;
            TxtOutputLine.Text = string.Empty;
            return;
        }

        string prefix = string.IsNullOrWhiteSpace(TxtDataPrefix.Text) ? "char-r" : TxtDataPrefix.Text.Trim();
        string imgName = string.IsNullOrWhiteSpace(TxtImageName.Text) ? "sheet.png" : TxtImageName.Text.Trim();

        if (!int.TryParse(TxtStartIndex.Text, out int startIdx))
        {
            SetStatus(false, "請輸入有效的新起始編號。");
            return;
        }

        if (RadRegrid.IsChecked == true)
        {
            int cols = NumCols.Value;
            int rows = NumRows.Value;

            if (!int.TryParse(TxtCellW.Text, out int cw) || cw <= 0 ||
                !int.TryParse(TxtCellH.Text, out int ch) || ch <= 0 ||
                cols <= 0 || rows <= 0)
            {
                SetStatus(false, "單格寬高與行列數必須為大於 0 的整數。");
                return;
            }

            var opt = new AtlasBuildOptions(prefix, imgName, startIdx, cw, ch, cols, rows, SubtractOnePixel: true);
            TxtOutputJson.Text = Lf2rAtlasService.BuildJson(opt);
            TxtOutputLine.Text = Lf2rAtlasService.BuildTxtLine(opt);

            // 若同資料夾找得到對應圖檔，順手做一次出界檢查
            string? siblingPng = TryFindSiblingPng(imgName);
            if (siblingPng is not null)
            {
                var check = Lf2rAtlasService.ValidateAgainstPng(siblingPng, opt);
                SetStatus(check.IsValid, $"{_parsed.Message} | {check.Message}");
            }
            else
            {
                SetStatus(true, $"{_parsed.Message} → 將輸出 {cols * rows} 格（{startIdx}～{startIdx + cols * rows - 1}）。");
            }
        }
        else
        {
            int keepCount = NumKeepCount.Value;
            if (keepCount <= 0)
            {
                SetStatus(false, "保留格數必須大於 0。");
                return;
            }

            int actualCount = Math.Min(keepCount, _parsed.Frames.Count);
            TxtOutputJson.Text = AtlasRenumberService.BuildPreservedJson(_parsed, prefix, imgName, startIdx, actualCount);
            TxtOutputLine.Text = string.Empty;
            SetStatus(true, $"{_parsed.Message} → 已保留原座標並重編前 {actualCount} 格（{startIdx}～{startIdx + actualCount - 1}）。");
        }
    }

    private string? TryFindSiblingPng(string imageFileName)
    {
        if (string.IsNullOrWhiteSpace(_loadedJsonPath)) return null;
        string? dir = Path.GetDirectoryName(_loadedJsonPath);
        if (string.IsNullOrEmpty(dir)) return null;

        string candidate = Path.Combine(dir, imageFileName);
        return File.Exists(candidate) ? candidate : null;
    }

    private void BtnClearSource_Click(object sender, RoutedEventArgs e)
    {
        _loadedJsonPath = null;
        TxtFilePath.Text = "（未指定檔案，可直接將 .json 拖入視窗或貼到下方左側欄）";
        TxtSourceJson.Clear();
    }

    private void BtnCopyTxt_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(TxtOutputLine.Text)) return;

        if (!ClipboardHelper.CopyWithFeedback(TxtOutputLine.Text, BtnCopyTxt))
            SetStatus(false, "剪貼簿目前被其他程式佔用，請稍後再試。");
    }

    private void BtnCopyJson_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(TxtOutputJson.Text)) return;

        if (!ClipboardHelper.CopyWithFeedback(TxtOutputJson.Text, BtnCopyJson))
            SetStatus(false, "剪貼簿目前被其他程式佔用，請稍後再試。");
    }

    private void BtnOverwriteJson_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(TxtOutputJson.Text)) return;

        if (string.IsNullOrWhiteSpace(_loadedJsonPath) || !File.Exists(_loadedJsonPath))
        {
            BtnSaveJson_Click(sender, e);
            return;
        }

        try
        {
            File.WriteAllText(_loadedJsonPath, TxtOutputJson.Text, new UTF8Encoding(false));
            _lastSavedJsonPath = _loadedJsonPath;
            BtnOpenOutputFolder.IsEnabled = true;
            SaveFeedbackHelper.ShowSavedFeedback(BtnOverwriteJson);
            SetStatus(true, $"已覆寫儲存：{_loadedJsonPath}");
        }
        catch (Exception ex)
        {
            SetStatus(false, $"覆寫儲存失敗：{ex.Message}");
        }
    }

    private void BtnSaveJson_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(TxtOutputJson.Text)) return;

        string defaultDir = !string.IsNullOrWhiteSpace(_loadedJsonPath)
            ? (Path.GetDirectoryName(_loadedJsonPath) ?? "")
            : "";

        string defaultName = !string.IsNullOrWhiteSpace(TxtImageName.Text)
            ? Path.GetFileNameWithoutExtension(TxtImageName.Text.Trim()) + ".json"
            : "atlas.json";

        var dialog = new SaveFileDialog
        {
            InitialDirectory = defaultDir,
            FileName = defaultName,
            Filter = "JSON 檔案 (*.json)|*.json"
        };

        if (dialog.ShowDialog() == true)
        {
            try
            {
                File.WriteAllText(dialog.FileName, TxtOutputJson.Text, new UTF8Encoding(false));
                _loadedJsonPath = dialog.FileName;
                _lastSavedJsonPath = dialog.FileName;
                TxtFilePath.Text = dialog.FileName;
                BtnOpenOutputFolder.IsEnabled = true;
                SaveFeedbackHelper.ShowSavedFeedback(BtnSaveJson);
                SetStatus(true, $"已另存：{dialog.FileName}");
            }
            catch (Exception ex)
            {
                SetStatus(false, $"另存失敗：{ex.Message}");
            }
        }
    }

    private void BtnOpenOutputFolder_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastSavedJsonPath) ||
            !SaveFeedbackHelper.OpenOutputLocation(_lastSavedJsonPath, selectFile: true))
        {
            SetStatus(false, "找不到最近一次儲存的檔案位置。");
        }
    }

    private void SetStatus(bool isOk, string message) =>
        StatusBannerHelper.SetStatus(
            StatusBanner,
            TxtStatus,
            isOk ? StatusLevel.Success : StatusLevel.Error,
            message);
}