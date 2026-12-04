using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Lf2ModKit.App.Common;

public enum StatusLevel
{
    Success,
    Warning,
    Error
}

public static class StatusBannerHelper
{
    private static readonly SolidColorBrush SuccessBackground = CreateFrozenBrush(0x1B, 0x3A, 0x24);
    private static readonly SolidColorBrush SuccessForeground = CreateFrozenBrush(0x81, 0xC7, 0x84);

    private static readonly SolidColorBrush WarningBackground = CreateFrozenBrush(0x3A, 0x30, 0x16);
    private static readonly SolidColorBrush WarningForeground = CreateFrozenBrush(0xFF, 0xD5, 0x4F);

    private static readonly SolidColorBrush ErrorBackground = CreateFrozenBrush(0x3E, 0x1A, 0x1E);
    private static readonly SolidColorBrush ErrorForeground = CreateFrozenBrush(0xFF, 0x8A, 0x80);

    public static void SetStatus(Border banner, TextBlock textBlock, StatusLevel level, string message)
    {
        ArgumentNullException.ThrowIfNull(banner);
        ArgumentNullException.ThrowIfNull(textBlock);

        (Brush bg, Brush fg) = level switch
        {
            StatusLevel.Success => (SuccessBackground, SuccessForeground),
            StatusLevel.Warning => (WarningBackground, WarningForeground),
            StatusLevel.Error => (ErrorBackground, ErrorForeground),
            _ => throw new ArgumentOutOfRangeException(nameof(level), level, null)
        };

        banner.Background = bg;
        banner.Visibility = Visibility.Visible;
        textBlock.Foreground = fg;
        textBlock.Text = message;
    }

    public static void SetSuccess(Border banner, TextBlock textBlock, string message) =>
        SetStatus(banner, textBlock, StatusLevel.Success, message);

    public static void SetWarning(Border banner, TextBlock textBlock, string message) =>
        SetStatus(banner, textBlock, StatusLevel.Warning, message);

    public static void SetError(Border banner, TextBlock textBlock, string message) =>
        SetStatus(banner, textBlock, StatusLevel.Error, message);

    public static void Clear(Border banner, TextBlock textBlock)
    {
        ArgumentNullException.ThrowIfNull(banner);
        ArgumentNullException.ThrowIfNull(textBlock);

        textBlock.Text = string.Empty;
        banner.Visibility = Visibility.Collapsed;
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}