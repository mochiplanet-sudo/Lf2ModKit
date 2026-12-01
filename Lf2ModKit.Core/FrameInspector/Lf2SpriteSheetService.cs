using SkiaSharp;

namespace Lf2ModKit.Core.FrameInspector;

public sealed record CroppedSpriteResult(
    byte[] PngBytes,
    int PixelWidth,
    int PixelHeight,
    int LogicalWidth,
    int LogicalHeight,
    double Scale,
    string ResolvedImagePath,
    bool BlackKeyApplied
);

public sealed class Lf2SpriteSheetService
{
    private static readonly string[] ImageExtensions = [".png", ".bmp", ".webp", ".jpg"];

    private sealed record CachedSheet(SKBitmap Bitmap, bool HasAnyTransparency);
    private readonly Dictionary<string, CachedSheet> _cache = new(StringComparer.OrdinalIgnoreCase);

    public void ClearCache()
    {
        foreach (var item in _cache.Values)
        {
            item.Bitmap.Dispose();
        }
        _cache.Clear();
    }

    public string? TryAutoDetectRootDirectory(string txtFilePath, Lf2BmpHeader header)
    {
        if (string.IsNullOrWhiteSpace(txtFilePath) || header.Sheets.Count == 0)
            return null;

        string? dir = Path.GetDirectoryName(txtFilePath);
        Lf2SpriteSheetDef firstSheet = header.Sheets[0];

        for (int depth = 0; depth < 5 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (ResolveSheetFilePath(dir, firstSheet.Path) != null)
            {
                return dir;
            }
            dir = Path.GetDirectoryName(dir);
        }

        return null;
    }

    public static string? ResolveSheetFilePath(string? rootDir, string rawAssetPath)
    {
        if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir) || string.IsNullOrWhiteSpace(rawAssetPath))
            return null;

        string rel = rawAssetPath.Trim().Replace('\\', '/').TrimStart('/');
        var relCandidates = new List<string> { rel };

        if (rel.StartsWith("sprite/", StringComparison.OrdinalIgnoreCase))
            relCandidates.Add(rel[7..]);
        else
            relCandidates.Add("sprite/" + rel);

        foreach (string candidate in relCandidates)
        {
            string fullNoNorm = Path.Combine(rootDir, candidate.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(fullNoNorm))
                return fullNoNorm;

            string dir = Path.GetDirectoryName(fullNoNorm) ?? rootDir;
            string stem = Path.GetFileNameWithoutExtension(fullNoNorm);
            if (!Directory.Exists(dir)) continue;

            foreach (string ext in ImageExtensions)
            {
                string tryPath = Path.Combine(dir, stem + ext);
                if (File.Exists(tryPath))
                    return tryPath;
            }
        }

        return null;
    }

    public CroppedSpriteResult? CropFrame(
        Lf2BmpHeader header,
        int pic,
        string? spriteRootDir,
        bool removeBlackBackground,
        out string? errorMessage)
    {
        errorMessage = null;

        Lf2SpriteSheetDef? sheet = null;
        foreach (Lf2SpriteSheetDef s in header.Sheets)
        {
            if (pic >= s.StartPic && pic <= s.EndPic)
            {
                sheet = s;
                break;
            }
        }

        if (sheet == null)
        {
            errorMessage = $"找不到 pic {pic} 對應的 file(start-end) 圖集定義。";
            return null;
        }

        string? resolvedPath = ResolveSheetFilePath(spriteRootDir, sheet.Path);
        if (resolvedPath == null)
        {
            errorMessage = $"找不到圖檔：{sheet.Path}（請確認圖檔根目錄）";
            return null;
        }

        CachedSheet cached = GetOrLoadSheet(resolvedPath);
        SKBitmap sheetBmp = cached.Bitmap;

        double strideX = (double)sheetBmp.Width / sheet.Row;
        double strideY = (double)sheetBmp.Height / sheet.Col;

        int detectedScale = sheet.CellW > 0
            ? Math.Max(1, (int)Math.Round(strideX / sheet.CellW, MidpointRounding.AwayFromZero))
            : Math.Max(1, header.Resized);

        int cropW = Math.Clamp(sheet.CellW * detectedScale, 1, sheetBmp.Width);
        int cropH = Math.Clamp(sheet.CellH * detectedScale, 1, sheetBmp.Height);

        int localIdx = pic - sheet.StartPic;
        int xIdx = localIdx % sheet.Row;
        int yIdx = localIdx / sheet.Row;

        int srcX = (int)Math.Round(xIdx * strideX);
        int srcY = (int)Math.Round(yIdx * strideY);

        if (srcX < 0 || srcY < 0 || srcX >= sheetBmp.Width || srcY >= sheetBmp.Height)
        {
            errorMessage = $"pic {pic} 超出圖集邊界 ({sheetBmp.Width}x{sheetBmp.Height})。";
            return null;
        }

        int safeW = Math.Min(cropW, sheetBmp.Width - srcX);
        int safeH = Math.Min(cropH, sheetBmp.Height - srcY);

        using var cropped = new SKBitmap(safeW, safeH, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        bool applyBlackKey = removeBlackBackground && !cached.HasAnyTransparency;

        for (int y = 0; y < safeH; y++)
        {
            for (int x = 0; x < safeW; x++)
            {
                SKColor c = sheetBmp.GetPixel(srcX + x, srcY + y);
                if (applyBlackKey && c.Red == 0 && c.Green == 0 && c.Blue == 0)
                {
                    cropped.SetPixel(x, y, SKColors.Transparent);
                }
                else
                {
                    cropped.SetPixel(x, y, c);
                }
            }
        }

        using var image = SKImage.FromBitmap(cropped);
        using SKData data = image.Encode(SKEncodedImageFormat.Png, 100);

        return new CroppedSpriteResult(
            PngBytes: data.ToArray(),
            PixelWidth: safeW,
            PixelHeight: safeH,
            LogicalWidth: sheet.CellW,
            LogicalHeight: sheet.CellH,
            Scale: detectedScale,
            ResolvedImagePath: resolvedPath,
            BlackKeyApplied: applyBlackKey
        );
    }

    private CachedSheet GetOrLoadSheet(string filePath)
    {
        if (_cache.TryGetValue(filePath, out CachedSheet? existing))
        {
            return existing;
        }

        byte[] fileBytes = File.ReadAllBytes(filePath);
        using var decoded = SKBitmap.Decode(fileBytes)
            ?? throw new InvalidOperationException($"無法解碼圖片：{filePath}");

        var bgra = new SKBitmap(decoded.Width, decoded.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        using (var canvas = new SKCanvas(bgra))
        using (var img = SKImage.FromBitmap(decoded))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawImage(img, 0, 0, SKSamplingOptions.Default);
        }

        bool hasTransparency = false;
        for (int y = 0; y < bgra.Height && !hasTransparency; y++)
        {
            for (int x = 0; x < bgra.Width; x++)
            {
                if (bgra.GetPixel(x, y).Alpha < 255)
                {
                    hasTransparency = true;
                    break;
                }
            }
        }

        if (_cache.Count >= 24)
        {
            ClearCache();
        }

        var item = new CachedSheet(bgra, hasTransparency);
        _cache[filePath] = item;
        return item;
    }
}