using System.IO;
using System.Windows.Media.Imaging;

namespace Lf2ModKit.App.Common;

public static class ImageLoadHelper
{
    public static BitmapImage? LoadFromFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;

        byte[] bytes = File.ReadAllBytes(path);
        return LoadFromBytes(bytes);
    }

    public static bool TryLoadFromFile(string path, out BitmapImage? image)
    {
        image = null;
        try
        {
            image = LoadFromFile(path);
            return image is not null;
        }
        catch (Exception)
        {
            image = null;
            return false;
        }
    }

    public static BitmapImage? LoadFromBytes(byte[] bytes)
    {
        if (bytes is null || bytes.Length == 0)
            return null;

        using var ms = new MemoryStream(bytes);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = ms;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }
}