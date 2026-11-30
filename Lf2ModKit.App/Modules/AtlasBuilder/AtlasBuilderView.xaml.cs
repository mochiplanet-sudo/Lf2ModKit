using System;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Lf2ModKit.Core.Lf2r;
using Microsoft.Win32;

namespace Lf2ModKit.App.Modules.AtlasBuilder;

public partial class AtlasBuilderView : UserControl
{
    private readonly bool _isInitialized;
    private int _loadedImgWidth;
    private int _loadedImgHeight;

    public AtlasBuilderView()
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

    private void BtnBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "圖片檔案 (*.png;*.bmp)|*.png;*.bmp|所有檔案 (*.*)|*.*"
        };

        if (dialog.ShowDialog() == true)
            LoadImageFile(dialog.FileName);
    }

    private void BtnReload_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(TxtImagePath.Text))
            LoadImageFile(TxtImagePath.Text.Trim());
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
        if (!File.Exists(path)) return;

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

            PreviewImage.Source = bmp;
            _loadedImgWidth = bmp.PixelWidth;
            _loadedImgHeight = bmp.PixelHeight;
            PreviewStage.Width = _loadedImgWidth;
            PreviewStage.Height = _loadedImgHeight;
            GridOverlay.Width = _loadedImgWidth;
            GridOverlay.Height = _loadedImgHeight;
            TxtDropHint.Visibility = Visibility.Collapsed;

            TxtImagePath.Text = path;
            UpdatePreview();
        }
        catch (Exception ex)
        {
            SetStatus(false, $"讀取圖片失敗：{ex.Message}");
        }
    }

    private void UpdatePreview()
    {
        if (!TryReadOptions(out var opt))
        {
            SetStatus(false, "請輸入有效的正整數參數。");
            TxtOutputJson.Text = string.Empty;
            TxtOutputLine.Text = string.Empty;
            GridOverlay.Children.Clear();
            return;
        }

        TxtOutputJson.Text = Lf2rAtlasService.BuildJson(opt);
        TxtOutputLine.Text = Lf2rAtlasService.BuildTxtLine(opt);

        string path = TxtImagePath.Text.Trim();
        if (File.Exists(path))
        {
            var check = Lf2rAtlasService.ValidateAgainstPng(path, opt);
            SetStatus(check.IsValid, check.Message);
            DrawGridOverlay(opt, check.IsValid);
        }
        else
        {
            SetStatus(true, "未指定本機圖檔，僅預覽 JSON 與 .txt 輸出。");
            GridOverlay.Children.Clear();
        }
    }

    private bool TryReadOptions(out AtlasBuildOptions opt)
    {
        opt = null!;
        if (!int.TryParse(TxtStartIndex.Text, out int start) ||
            !int.TryParse(TxtCellW.Text, out int cw) || cw <= 0 ||
            !int.TryParse(TxtCellH.Text, out int ch) || ch <= 0 ||
            !int.TryParse(TxtCols.Text, out int cols) || cols <= 0 ||
            !int.TryParse(TxtRows.Text, out int rows) || rows <= 0)
        {
            return false;
        }

        string prefix = string.IsNullOrWhiteSpace(TxtDataPrefix.Text) ? "char-r" : TxtDataPrefix.Text.Trim();
        string path = TxtImagePath.Text.Trim();
        string imgName = string.IsNullOrWhiteSpace(path) ? "sheet.png" : System.IO.Path.GetFileName(path);

        opt = new AtlasBuildOptions(
            prefix,
            imgName,
            start,
            cw,
            ch,
            cols,
            rows,
            SubtractOnePixel: true
        );
        return true;
    }

    private void DrawGridOverlay(AtlasBuildOptions opt, bool isValid)
    {
        GridOverlay.Children.Clear();
        if (_loadedImgWidth <= 0 || _loadedImgHeight <= 0) return;

        double stroke = Math.Max(1.0, Math.Max(_loadedImgWidth, _loadedImgHeight) / 600.0);
        double fontSize = Math.Max(14.0, Math.Min(opt.CellWidth, opt.CellHeight) * 0.14);

        var lineBrush = isValid
            ? new SolidColorBrush(Color.FromArgb(220, 0, 230, 118))
            : new SolidColorBrush(Color.FromArgb(230, 255, 82, 82));

        int idx = opt.StartIndex;
        for (int r = 0; r < opt.Rows; r++)
        {
            for (int c = 0; c < opt.Columns; c++)
            {
                var cellBox = new Border
                {
                    Width = opt.CellWidth,
                    Height = opt.CellHeight,
                    BorderBrush = lineBrush,
                    BorderThickness = new Thickness(stroke),
                    Child = new TextBlock
                    {
                        Text = idx.ToString(),
                        FontSize = fontSize,
                        FontWeight = FontWeights.Bold,
                        Foreground = lineBrush,
                        Background = new SolidColorBrush(Color.FromArgb(140, 0, 0, 0)),
                        Padding = new Thickness(4, 1, 4, 1),
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Top
                    }
                };
                Canvas.SetLeft(cellBox, c * opt.CellWidth);
                Canvas.SetTop(cellBox, r * opt.CellHeight);
                GridOverlay.Children.Add(cellBox);

                idx++;
            }
        }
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

    private void BtnCopyTxt_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(TxtOutputLine.Text))
            Clipboard.SetText(TxtOutputLine.Text);
    }

    private void BtnCopyJson_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(TxtOutputJson.Text))
            Clipboard.SetText(TxtOutputJson.Text);
    }

    private void BtnSaveJson_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(TxtOutputJson.Text)) return;

        string srcPath = TxtImagePath.Text.Trim();
        string defaultDir = File.Exists(srcPath) ? (System.IO.Path.GetDirectoryName(srcPath) ?? "") : "";
        string defaultName = File.Exists(srcPath)
            ? System.IO.Path.GetFileNameWithoutExtension(srcPath) + ".json"
            : "atlas.json";

        var dialog = new SaveFileDialog
        {
            InitialDirectory = defaultDir,
            FileName = defaultName,
            Filter = "JSON 檔案 (*.json)|*.json"
        };

        if (dialog.ShowDialog() == true)
        {
            File.WriteAllText(dialog.FileName, TxtOutputJson.Text, new UTF8Encoding(false));
            SetStatus(true, $"已儲存：{dialog.FileName}");
        }
    }
}