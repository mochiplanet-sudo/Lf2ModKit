using SkiaSharp;

namespace Lf2ModKit.Core.Common;

public static class SkiaImageHelper
{
    public static bool TryGetDimensions(string path, out int width, out int height)
    {
        width = 0;
        height = 0;

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return false;

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var codec = SKCodec.Create(stream);
            if (codec is null)
                return false;

            var info = codec.Info;
            if (info.Width <= 0 || info.Height <= 0)
                return false;

            width = info.Width;
            height = info.Height;
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static byte[] EncodePng(SKBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);

        using var image = SKImage.FromBitmap(bitmap)
            ?? throw new InvalidOperationException("無法從 SKBitmap 建立 SKImage。");
        return EncodePng(image);
    }

    public static byte[] EncodePng(SKImage image)
    {
        ArgumentNullException.ThrowIfNull(image);

        using var data = image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("PNG 編碼失敗。");
        return data.ToArray();
    }
}