using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Lf2ModKit.App.Common;
using Lf2ModKit.Core.FrameInspector;
using Path = System.IO.Path;

namespace Lf2ModKit.App.Modules.CharacterEditor;

public partial class SpritePickerWindow : Window
{
    private static readonly Brush GridCellBorderBrush = CreateFrozenBrush(0x22, 0x99, 0x44);
    private static readonly Brush EmptyCellBorderBrush = CreateFrozenBrush(0x2A, 0x45, 0x32);
    private static readonly Brush CurrentCellBorderBrush = CreateFrozenBrush(0xFF, 0xD7, 0x40);
    private static readonly Brush HoverCellBorderBrush = CreateFrozenBrush(0x66, 0xCC, 0xFF);
    private static readonly Brush DarkCellBgBrush = CreateFrozenBrush(0x0E, 0x0E, 0x11);
    private static readonly Brush NumberBadgeBgBrush = CreateFrozenAlphaBrush(0xA8, 0x00, 0x00, 0x00);
    private static readonly Brush NumberTextBrush = CreateFrozenBrush(0x45, 0xE6, 0x7A);
    private static readonly Brush CurrentNumberTextBrush = CreateFrozenBrush(0xFF, 0xD7, 0x40);
    private static readonly DrawingBrush CheckerBrush = CreateCheckerBrush();

    private readonly Lf2BmpHeader _header;
    private readonly string? _spriteRootDir;
    private readonly Lf2SpriteSheetService _spriteService;
    private readonly int _currentPic;
    private readonly Dictionary<int, SheetPreviewGroup> _sheetCache;
    private readonly Dictionary<int, BitmapImage?> _bitmapCache = new();
    private bool _isInitialized;

    public int? SelectedPicId { get; private set; }

    public SpritePickerWindow(
        Lf2BmpHeader header,
        string? spriteRootDir,
        Lf2SpriteSheetService spriteService,
        int currentPic,
        Dictionary<int, SheetPreviewGroup> sheetCache)
    {
        InitializeComponent();
        _header = header;
        _spriteRootDir = spriteRootDir;
        _spriteService = spriteService;
        _currentPic = currentPic;
        _sheetCache = sheetCache;

        var sheetItems = new List<string>(header.Sheets.Count);
        int initialIdx = 0;
        for (int i = 0; i < header.Sheets.Count; i++)
        {
            Lf2SpriteSheetDef s = header.Sheets[i];
            sheetItems.Add($"{Path.GetFileName(s.Path)}  ({s.StartPic} ~ {s.EndPic})");
            if (currentPic >= s.StartPic && currentPic <= s.EndPic)
            {
                initialIdx = i;
            }
        }

        CmbSheets.ItemsSource = sheetItems;
        _isInitialized = true;

        if (header.Sheets.Count > 0)
        {
            CmbSheets.SelectedIndex = initialIdx;
            RenderSelectedGroup();
        }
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

    private static DrawingBrush CreateCheckerBrush()
    {
        var dark = new GeometryDrawing(
            CreateFrozenBrush(0xC8, 0xC8, 0xCC),
            null,
            new RectangleGeometry(new Rect(0, 0, 16, 16)));

        var lightGroup = new GeometryGroup();
        lightGroup.Children.Add(new RectangleGeometry(new Rect(0, 0, 8, 8)));
        lightGroup.Children.Add(new RectangleGeometry(new Rect(8, 8, 8, 8)));
        var light = new GeometryDrawing(CreateFrozenBrush(0xE8, 0xE8, 0xEC), null, lightGroup);

        var drawing = new DrawingGroup();
        drawing.Children.Add(dark);
        drawing.Children.Add(light);

        var brush = new DrawingBrush(drawing)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 16, 16),
            ViewportUnits = BrushMappingMode.Absolute
        };
        brush.Freeze();
        return brush;
    }

    private void CmbSheets_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized) return;
        RenderSelectedGroup();
    }

    private void Filter_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        RenderSelectedGroup();
    }

    private void RenderSelectedGroup()
    {
        TileGrid.Children.Clear();
        int idx = CmbSheets.SelectedIndex;
        if (idx < 0 || idx >= _header.Sheets.Count) return;

        if (!_sheetCache.TryGetValue(idx, out SheetPreviewGroup? group))
        {
            group = _spriteService.BuildSingleSheetPreview(
                _header,
                _header.Sheets[idx],
                _spriteRootDir,
                out string? err,
                maxTileEdge: 112);

            if (group == null)
            {
                TxtSheetInfo.Text = err ?? $"找不到圖檔：{_header.Sheets[idx].Path}";
                return;
            }

            _sheetCache[idx] = group;
        }

        bool hideEmpty = ChkHideEmpty.IsChecked == true;
        bool useChecker = ChkCheckerBg.IsChecked == true;

        List<SheetTileEntry> tiles = hideEmpty
            ? group.Tiles.Where(t => !t.IsEmpty).ToList()
            : group.Tiles.ToList();

        TileGrid.Columns = Math.Max(1, group.Columns);

        double ratio = (double)Math.Max(1, group.Sheet.CellH) / Math.Max(1, group.Sheet.CellW);
        double cellW = Math.Clamp(Math.Floor(880.0 / Math.Max(1, group.Columns)), 72, 124);
        double cellH = Math.Clamp(Math.Round(cellW * ratio), 64, 150);

        TxtSheetInfo.Text = $"{group.Sheet.Path} | 單格 {group.Sheet.CellW}x{group.Sheet.CellH} | 排版 {group.Columns}x{group.Rows} | 共 {tiles.Count} 格";

        FrameworkElement? bringTarget = null;

        foreach (SheetTileEntry tile in tiles)
        {
            BitmapImage? bmp = null;
            if (!tile.IsEmpty && tile.PngBytes.Length > 0)
            {
                if (!_bitmapCache.TryGetValue(tile.PicId, out bmp))
                {
                    bmp = ImageLoadHelper.LoadFromBytes(tile.PngBytes);
                    _bitmapCache[tile.PicId] = bmp;
                }
            }

            bool isCurrent = tile.PicId == _currentPic;
            Brush normalBorder = isCurrent
                ? CurrentCellBorderBrush
                : (tile.IsEmpty ? EmptyCellBorderBrush : GridCellBorderBrush);

            var cellBorder = new Border
            {
                Width = cellW,
                Height = cellH,
                Background = useChecker ? CheckerBrush : DarkCellBgBrush,
                BorderBrush = normalBorder,
                BorderThickness = new Thickness(isCurrent ? 2.5 : 1),
                Margin = new Thickness(1),
                Cursor = Cursors.Hand,
                Opacity = tile.IsEmpty ? 0.55 : 1.0
            };

            var cellGrid = new Grid();

            if (bmp != null)
            {
                var img = new Image
                {
                    Source = bmp,
                    Stretch = Stretch.Uniform,
                    Margin = new Thickness(2),
                    IsHitTestVisible = false
                };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.NearestNeighbor);
                cellGrid.Children.Add(img);
            }

            var badge = new Border
            {
                Background = NumberBadgeBgBrush,
                CornerRadius = new CornerRadius(2),
                Padding = new Thickness(3, 0, 3, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(2),
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = tile.PicId.ToString(),
                    Foreground = isCurrent ? CurrentNumberTextBrush : NumberTextBrush,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 11.5,
                    FontWeight = FontWeights.Bold
                }
            };
            cellGrid.Children.Add(badge);

            cellBorder.Child = cellGrid;

            cellBorder.MouseEnter += (_, _) =>
            {
                cellBorder.BorderBrush = HoverCellBorderBrush;
                cellBorder.BorderThickness = new Thickness(2);
                TxtHoverInfo.Text = $"圖片編號 pic: {tile.PicId} | 圖格解析度: {tile.PixelWidth}x{tile.PixelHeight}px{(tile.IsEmpty ? "（空白格）" : "")}";
            };

            cellBorder.MouseLeave += (_, _) =>
            {
                cellBorder.BorderBrush = normalBorder;
                cellBorder.BorderThickness = new Thickness(isCurrent ? 2.5 : 1);
            };

            cellBorder.MouseLeftButtonDown += (_, e) =>
            {
                SelectedPicId = tile.PicId;
                DialogResult = true;
                e.Handled = true;
                Close();
            };

            TileGrid.Children.Add(cellBorder);

            if (isCurrent)
            {
                bringTarget = cellBorder;
            }
        }

        if (bringTarget != null)
        {
            Dispatcher.BeginInvoke(new Action(() => bringTarget.BringIntoView()));
        }
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
            e.Handled = true;
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}