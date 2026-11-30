using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Lf2ModKit.Core.LegacySheet;
using Microsoft.Win32;

namespace Lf2ModKit.App.Modules.LegacySheetConverter;

public partial class LegacySheetConverterView : UserControl
{
    private readonly bool _isInitialized;
    private int _srcImgWidth;
    private int _srcImgHeight;
    private SheetRepackOptions? _lastOptions;
    private SheetRepackResult? _lastResult;
    private byte[]? _lastOutputPngBytes;

    public LegacySheetConverterView()
    {
        InitializeComponent();
        _isInitialized = true;
        UpdatePreview();
    }

    private void BtnColsMinus_Click(object sender, RoutedEventArgs e) => StepIntTextBox(TxtCols, -1, 1);
    private void BtnColsPlus_Click(object sender, RoutedEventArgs e) => StepIntTextBox(TxtCols, 1, 1);
    private void BtnRowsMinus_Click(object sender, RoutedEventArgs e) => StepIntTextBox(TxtRows, -1, 1);
    private void BtnRowsPlus_Click(object sender, RoutedEventArgs e) => StepIntTextBox(TxtRows, 1, 1);

    private static void StepIntTextBox(TextBox box, int delta, int min)
    {
        int current = int.TryParse(box.Text, out int val) ? val : min;
        box.Text = Math.Max(min, current + delta).ToString();
    }

    private void Input_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        UpdatePreview();
    }

    private void ChkShowDstGrid_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        RefreshDstOverlay();
    }

    private void BtnPresetTight_Click(object sender, RoutedEventArgs e) => ApplyPaddingPreset(0, 0, 0, 0);
    private void BtnPresetKeepPitch_Click(object sender, RoutedEventArgs e) => ApplyPaddingPreset(0, 0, 1, 1);
    private void BtnPresetLf2rBuffer_Click(object sender, RoutedEventArgs e) => ApplyPaddingPreset(5, 5, 6, 6);

    private void ApplyPaddingPreset(int left, int top, int right, int bottom)
    {
        TxtPadLeft.Text = left.ToString();
        TxtPadTop.Text = top.ToString();
        TxtPadRight.Text = right.ToString();
        TxtPadBottom.Text = bottom.ToString();
    }

    private void BtnBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "圖片檔案 (*.bmp;*.png)|*.bmp;*.png|所有檔案 (*.*)|*.*"
        };

        if (dialog.ShowDialog() == true)
            LoadImageFile(dialog.FileName);
    }

    private void BtnReload_Click(object sender, RoutedEventArgs e)
    {
        string path = TxtImagePath.Text.Trim();
        if (!string.IsNullOrWhiteSpace(path))
            LoadImageFile(path);
    }

    private void BtnAutoDetect_Click(object sender, RoutedEventArgs e)
    {
        string path = TxtImagePath.Text.Trim();
        if (!LegacySheetConverterService.TryGetImageSize(path, out int imgW, out int imgH))
        {
            SetStatus(false, "請先載入有效的來源圖檔再推算欄列數。");
            return;
        }

        if (!int.TryParse(TxtSrcCellW.Text, out int cw) || cw <= 0 ||
            !int.TryParse(TxtSrcCellH.Text, out int ch) || ch <= 0 ||
            !int.TryParse(TxtSeparator.Text, out int sep) || sep < 0)
        {
            SetStatus(false, "請先輸入有效的原有效寬高與分隔線寬度。");
            return;
        }

        int pitchX = cw + sep;
        int pitchY = ch + sep;
        int cols = Math.Max(1, (imgW + sep) / pitchX);
        int rows = Math.Max(1, (imgH + sep) / pitchY);

        TxtCols.Text = cols.ToString();
        TxtRows.Text = rows.ToString();
    }

    private void UserControl_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void UserControl_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            LoadImageFile(files[0]);
    }

    private void LoadImageFile(string path)
    {
        if (!File.Exists(path))
        {
            SetStatus(false, $"找不到檔案：{path}");
            return;
        }

        try
        {
            var bmp = new BitmapImage();
            using (var fs = File.OpenRead(path))
            {
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = fs;
                bmp.EndInit();
            }
            bmp.Freeze();

            SrcPreviewImage.Source = bmp;
            _srcImgWidth = bmp.PixelWidth;
            _srcImgHeight = bmp.PixelHeight;
            SrcPreviewStage.Width = _srcImgWidth;
            SrcPreviewStage.Height = _srcImgHeight;
            SrcGridOverlay.Width = _srcImgWidth;
            SrcGridOverlay.Height = _srcImgHeight;
            TxtSrcDropHint.Visibility = Visibility.Collapsed;
            TxtSrcInfo.Text = $"{_srcImgWidth}×{_srcImgHeight} px";

            if (!string.Equals(TxtImagePath.Text.Trim(), path, StringComparison.OrdinalIgnoreCase))
                TxtImagePath.Text = path;

            UpdatePreview();
        }
        catch (Exception ex)
        {
            ClearSourcePreview();
            ClearOutputPreview();
            SetStatus(false, $"讀取圖片失敗：{ex.Message}");
        }
    }

    private void UpdatePreview()
    {
        if (!TryReadOptions(out var opt))
        {
            _lastOptions = null;
            _lastResult = null;
            _lastOutputPngBytes = null;
            BtnExportPng.IsEnabled = false;
            SrcGridOverlay.Children.Clear();
            ClearOutputPreview();
            SetStatus(false, "請輸入有效的整數參數（單格寬高、欄列數需大於 0，分隔線與留白不可小於 0）。");
            return;
        }

        _lastOptions = opt;
        string path = TxtImagePath.Text.Trim();

        if (!File.Exists(path))
        {
            _lastResult = null;
            _lastOutputPngBytes = null;
            BtnExportPng.IsEnabled = false;
            ClearSourcePreview();
            ClearOutputPreview();
            SetStatus(true, "請選擇或拖入舊版 LF2 圖檔（支援 .bmp / .png）。");
            return;
        }

        if (SrcPreviewImage.Source is null ||
            !string.Equals(SrcPreviewImage.Tag as string, path, StringComparison.OrdinalIgnoreCase))
        {
            LoadSourceOnly(path);
        }

        var result = LegacySheetConverterService.Repack(path, opt);
        _lastResult = result;
        SetStatus(result.IsValid, result.Message);
        DrawSourceOverlay(opt, result.IsValid);

        if (result.IsValid && result.PreviewPngBytes is not null)
        {
            _lastOutputPngBytes = result.PreviewPngBytes;
            BtnExportPng.IsEnabled = true;
            ShowOutputPreview(result);
        }
        else
        {
            _lastOutputPngBytes = null;
            BtnExportPng.IsEnabled = false;
            ClearOutputPreview();
        }
    }

    private void LoadSourceOnly(string path)
    {
        try
        {
            var bmp = new BitmapImage();
            using (var fs = File.OpenRead(path))
            {
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = fs;
                bmp.EndInit();
            }
            bmp.Freeze();

            SrcPreviewImage.Source = bmp;
            SrcPreviewImage.Tag = path;
            _srcImgWidth = bmp.PixelWidth;
            _srcImgHeight = bmp.PixelHeight;
            SrcPreviewStage.Width = _srcImgWidth;
            SrcPreviewStage.Height = _srcImgHeight;
            SrcGridOverlay.Width = _srcImgWidth;
            SrcGridOverlay.Height = _srcImgHeight;
            TxtSrcDropHint.Visibility = Visibility.Collapsed;
            TxtSrcInfo.Text = $"{_srcImgWidth}×{_srcImgHeight} px";
        }
        catch
        {
            ClearSourcePreview();
        }
    }

    private void ShowOutputPreview(SheetRepackResult result)
    {
        var bmp = new BitmapImage();
        using (var ms = new MemoryStream(result.PreviewPngBytes!))
        {
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
        }
        bmp.Freeze();

        DstPreviewImage.Source = bmp;
        DstPreviewStage.Width = result.OutImgWidth;
        DstPreviewStage.Height = result.OutImgHeight;
        DstGridOverlay.Width = result.OutImgWidth;
        DstGridOverlay.Height = result.OutImgHeight;
        TxtDstEmptyHint.Visibility = Visibility.Collapsed;
        TxtDstInfo.Text = $"{result.OutImgWidth}×{result.OutImgHeight} px（單格 {result.OutCellWidth}×{result.OutCellHeight}）";

        RefreshDstOverlay();
    }

    private void RefreshDstOverlay()
    {
        DstGridOverlay.Children.Clear();
        if (ChkShowDstGrid.IsChecked != true || _lastResult is not { IsValid: true } res || _lastOptions is not { } opt)
            return;

        double stroke = Math.Max(1.0, Math.Max(res.OutImgWidth, res.OutImgHeight) / 700.0);
        var cellBrush = new SolidColorBrush(Color.FromArgb(200, 0, 230, 118));
        var innerBrush = new SolidColorBrush(Color.FromArgb(160, 79, 195, 247));
        bool hasPadding = opt.PadLeft > 0 || opt.PadTop > 0 || opt.PadRight > 0 || opt.PadBottom > 0;

        int totalCells = opt.Columns * opt.Rows;
        for (int i = 0; i < totalCells; i++)
        {
            int c = i % res.OutColumns;
            int r = i / res.OutColumns;
            double left = c * res.OutCellWidth;
            double top = r * res.OutCellHeight;

            var outerBox = new Border
            {
                Width = res.OutCellWidth,
                Height = res.OutCellHeight,
                BorderBrush = cellBrush,
                BorderThickness = new Thickness(stroke)
            };
            Canvas.SetLeft(outerBox, left);
            Canvas.SetTop(outerBox, top);
            DstGridOverlay.Children.Add(outerBox);

            if (hasPadding)
            {
                var innerBox = new Border
                {
                    Width = opt.SrcCellWidth,
                    Height = opt.SrcCellHeight,
                    BorderBrush = innerBrush,
                    BorderThickness = new Thickness(stroke)
                };
                Canvas.SetLeft(innerBox, left + opt.PadLeft);
                Canvas.SetTop(innerBox, top + opt.PadTop);
                DstGridOverlay.Children.Add(innerBox);
            }
        }
    }

    private void DrawSourceOverlay(SheetRepackOptions opt, bool isValid)
    {
        SrcGridOverlay.Children.Clear();
        if (_srcImgWidth <= 0 || _srcImgHeight <= 0) return;

        double stroke = Math.Max(1.0, Math.Max(_srcImgWidth, _srcImgHeight) / 700.0);
        var lineBrush = isValid
            ? new SolidColorBrush(Color.FromArgb(215, 0, 230, 118))
            : new SolidColorBrush(Color.FromArgb(225, 255, 82, 82));

        int pitchX = opt.SrcCellWidth + opt.SeparatorSize;
        int pitchY = opt.SrcCellHeight + opt.SeparatorSize;

        for (int r = 0; r < opt.Rows; r++)
        {
            for (int c = 0; c < opt.Columns; c++)
            {
                var box = new Border
                {
                    Width = opt.SrcCellWidth,
                    Height = opt.SrcCellHeight,
                    BorderBrush = lineBrush,
                    BorderThickness = new Thickness(stroke)
                };
                Canvas.SetLeft(box, c * pitchX);
                Canvas.SetTop(box, r * pitchY);
                SrcGridOverlay.Children.Add(box);
            }
        }
    }

    private bool TryReadOptions(out SheetRepackOptions opt)
    {
        opt = null!;
        if (!int.TryParse(TxtSrcCellW.Text, out int cw) || cw <= 0 ||
            !int.TryParse(TxtSrcCellH.Text, out int ch) || ch <= 0 ||
            !int.TryParse(TxtSeparator.Text, out int sep) || sep < 0 ||
            !int.TryParse(TxtCols.Text, out int cols) || cols <= 0 ||
            !int.TryParse(TxtRows.Text, out int rows) || rows <= 0 ||
            !int.TryParse(TxtPadLeft.Text, out int padL) || padL < 0 ||
            !int.TryParse(TxtPadTop.Text, out int padT) || padT < 0 ||
            !int.TryParse(TxtPadRight.Text, out int padR) || padR < 0 ||
            !int.TryParse(TxtPadBottom.Text, out int padB) || padB < 0 ||
            !int.TryParse(TxtOutCols.Text, out int outCols) || outCols < 0)
        {
            return false;
        }

        opt = new SheetRepackOptions(cw, ch, sep, cols, rows, padL, padT, padR, padB, outCols);
        return true;
    }

    private void ClearSourcePreview()
    {
        SrcPreviewImage.Source = null;
        SrcPreviewImage.Tag = null;
        _srcImgWidth = 0;
        _srcImgHeight = 0;
        SrcPreviewStage.Width = double.NaN;
        SrcPreviewStage.Height = double.NaN;
        SrcGridOverlay.Children.Clear();
        TxtSrcDropHint.Visibility = Visibility.Visible;
        TxtSrcInfo.Text = string.Empty;
    }

    private void ClearOutputPreview()
    {
        DstPreviewImage.Source = null;
        DstPreviewStage.Width = double.NaN;
        DstPreviewStage.Height = double.NaN;
        DstGridOverlay.Children.Clear();
        TxtDstEmptyHint.Visibility = Visibility.Visible;
        TxtDstInfo.Text = string.Empty;
    }

    private void SetStatus(bool isOk, string message)
    {
        StatusBanner.Background = isOk
            ? new SolidColorBrush(Color.FromRgb(27, 58, 36))
            : new SolidColorBrush(Color.FromRgb(62, 26, 30));

        TxtStatus.Foreground = isOk
            ? new SolidColorBrush(Color.FromRgb(129, 199, 132))
            : new SolidColorBrush(Color.FromRgb(255, 138, 128));

        TxtStatus.Text = message;
    }

    private void BtnExportPng_Click(object sender, RoutedEventArgs e)
    {
        if (_lastOutputPngBytes is null || _lastOutputPngBytes.Length == 0)
            return;

        string srcPath = TxtImagePath.Text.Trim();
        string defaultDir = File.Exists(srcPath) ? (Path.GetDirectoryName(srcPath) ?? "") : "";
        string defaultName = File.Exists(srcPath)
            ? Path.GetFileNameWithoutExtension(srcPath) + "_repacked.png"
            : "repacked.png";

        var dialog = new SaveFileDialog
        {
            InitialDirectory = defaultDir,
            FileName = defaultName,
            Filter = "PNG 圖片 (*.png)|*.png"
        };

        if (dialog.ShowDialog() == true)
        {
            File.WriteAllBytes(dialog.FileName, _lastOutputPngBytes);
            SetStatus(true, $"已匯出新版排版 PNG：{dialog.FileName}");
        }
    }
}