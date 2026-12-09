using Lf2ModKit.Core.Common;
using SkiaSharp;

namespace Lf2ModKit.Core.FrameInspector;

public sealed record CroppedSpriteResult(
    byte[] PngBytes,
    int PixelWidth,
    int PixelHeight,
    int LogicalWidth,
    int LogicalHeight,
    double Scale,
    string ResolvedImagePath
);

public sealed record SheetTileEntry(
    int PicId,
    byte[] PngBytes,
    int PixelWidth,
    int PixelHeight,
    bool IsEmpty
);

public sealed record SheetPreviewGroup(
    Lf2SpriteSheetDef Sheet,
    string ResolvedImagePath,
    int Columns,
    int Rows,
    IReadOnlyList<SheetTileEntry> Tiles
);

public sealed class Lf2SpriteSheetService
{
    private static readonly string[] ImageExtensions = [".png", ".bmp", ".webp", ".jpg"];
    private readonly Dictionary<string, SKBitmap> _cache = new(StringComparer.OrdinalIgnoreCase);

    public void ClearCache()
    {
        foreach (SKBitmap bmp in _cache.Values)
        {
            bmp.Dispose();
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
            string resPngsDir = Path.Combine(dir, "_res_pngs");
            if (Directory.Exists(resPngsDir) && ResolveSheetFilePath(resPngsDir, firstSheet.Path) != null)
            {
                return resPngsDir;
            }

            if (ResolveSheetFilePath(dir, firstSheet.Path) != null)
            {
                return dir;
            }

            string spriteDir = Path.Combine(dir, "sprite");
            if (Directory.Exists(spriteDir) && ResolveSheetFilePath(spriteDir, firstSheet.Path) != null)
            {
                return spriteDir;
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
        out string? errorMessage)
    {
        errorMessage = null;

        Lf2SpriteSheetDef? sheet = FindSheetForPic(header, pic);
        if (sheet == null)
        {
            errorMessage = $"找不到 pic {pic} 對應的 file(start-end) 圖集定義";
            return null;
        }

        string? resolvedPath = ResolveSheetFilePath(spriteRootDir, sheet.Path);
        if (resolvedPath == null)
        {
            errorMessage = $"找不到圖檔：{sheet.Path}";
            return null;
        }

        SKBitmap sheetBmp = GetOrLoadSheet(resolvedPath);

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
            errorMessage = $"pic {pic} 超出圖集邊界 ({sheetBmp.Width}x{sheetBmp.Height})";
            return null;
        }

        int safeW = Math.Min(cropW, sheetBmp.Width - srcX);
        int safeH = Math.Min(cropH, sheetBmp.Height - srcY);

        using var subset = new SKBitmap();
        if (!sheetBmp.ExtractSubset(subset, new SKRectI(srcX, srcY, srcX + safeW, srcY + safeH)))
        {
            errorMessage = $"pic {pic} 裁切失敗 ({srcX},{srcY} {safeW}x{safeH})";
            return null;
        }

        byte[] pngBytes = SkiaImageHelper.EncodePng(subset);

        return new CroppedSpriteResult(
            PngBytes: pngBytes,
            PixelWidth: safeW,
            PixelHeight: safeH,
            LogicalWidth: sheet.CellW,
            LogicalHeight: sheet.CellH,
            Scale: detectedScale,
            ResolvedImagePath: resolvedPath
        );
    }

    public CroppedSpriteResult? CropFirstNonEmptyFrame(
        Lf2BmpHeader header,
        IEnumerable<int> candidatePics,
        string? spriteRootDir)
    {
        var tried = new HashSet<int>();
        foreach (int pic in candidatePics)
        {
            if (!tried.Add(pic)) continue;

            Lf2SpriteSheetDef? sheet = FindSheetForPic(header, pic);
            if (sheet == null) continue;

            string? resolvedPath = ResolveSheetFilePath(spriteRootDir, sheet.Path);
            if (resolvedPath == null) continue;

            SKBitmap sheetBmp = GetOrLoadSheet(resolvedPath);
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
                continue;

            int safeW = Math.Min(cropW, sheetBmp.Width - srcX);
            int safeH = Math.Min(cropH, sheetBmp.Height - srcY);

            using var subset = new SKBitmap();
            if (!sheetBmp.ExtractSubset(subset, new SKRectI(srcX, srcY, srcX + safeW, srcY + safeH)))
                continue;

            if (IsSubsetTransparent(subset, safeW, safeH, detectedScale))
                continue;

            return new CroppedSpriteResult(
                PngBytes: SkiaImageHelper.EncodePng(subset),
                PixelWidth: safeW,
                PixelHeight: safeH,
                LogicalWidth: sheet.CellW,
                LogicalHeight: sheet.CellH,
                Scale: detectedScale,
                ResolvedImagePath: resolvedPath
            );
        }

        return null;
    }

    public SheetPreviewGroup? BuildSingleSheetPreview(
        Lf2BmpHeader header,
        Lf2SpriteSheetDef sheet,
        string? spriteRootDir,
        out string? errorMessage,
        int maxTileEdge = 112)
    {
        errorMessage = null;
        string? resolvedPath = ResolveSheetFilePath(spriteRootDir, sheet.Path);
        if (resolvedPath == null)
        {
            errorMessage = $"找不到圖檔：{sheet.Path}";
            return null;
        }

        SKBitmap sheetBmp = GetOrLoadSheet(resolvedPath);
        double strideX = (double)sheetBmp.Width / sheet.Row;
        double strideY = (double)sheetBmp.Height / sheet.Col;

        int detectedScale = sheet.CellW > 0
            ? Math.Max(1, (int)Math.Round(strideX / sheet.CellW, MidpointRounding.AwayFromZero))
            : Math.Max(1, header.Resized);

        int cropW = Math.Clamp(sheet.CellW * detectedScale, 1, sheetBmp.Width);
        int cropH = Math.Clamp(sheet.CellH * detectedScale, 1, sheetBmp.Height);

        var tiles = new List<SheetTileEntry>(Math.Max(1, sheet.EndPic - sheet.StartPic + 1));

        for (int pic = sheet.StartPic; pic <= sheet.EndPic; pic++)
        {
            int localIdx = pic - sheet.StartPic;
            int xIdx = localIdx % sheet.Row;
            int yIdx = localIdx / sheet.Row;

            int srcX = (int)Math.Round(xIdx * strideX);
            int srcY = (int)Math.Round(yIdx * strideY);
            if (srcX < 0 || srcY < 0 || srcX >= sheetBmp.Width || srcY >= sheetBmp.Height)
                continue;

            int safeW = Math.Min(cropW, sheetBmp.Width - srcX);
            int safeH = Math.Min(cropH, sheetBmp.Height - srcY);

            using var subset = new SKBitmap();
            if (!sheetBmp.ExtractSubset(subset, new SKRectI(srcX, srcY, srcX + safeW, srcY + safeH)))
                continue;

            bool isEmpty = IsSubsetTransparent(subset, safeW, safeH, detectedScale);
            byte[] pngBytes = isEmpty
                ? Array.Empty<byte>()
                : EncodeScaledThumbnail(subset, safeW, safeH, maxTileEdge);

            tiles.Add(new SheetTileEntry(pic, pngBytes, safeW, safeH, isEmpty));
        }

        return new SheetPreviewGroup(sheet, resolvedPath, sheet.Row, sheet.Col, tiles);
    }

    public IReadOnlyList<SheetPreviewGroup> BuildSheetPreviewGroups(
        Lf2BmpHeader header,
        string? spriteRootDir,
        out string? errorMessage)
    {
        errorMessage = null;
        if (header.Sheets.Count == 0)
        {
            errorMessage = "設定檔中沒有任何圖集 (file) 定義。";
            return Array.Empty<SheetPreviewGroup>();
        }

        var groups = new List<SheetPreviewGroup>(header.Sheets.Count);
        var missingPaths = new List<string>();

        foreach (Lf2SpriteSheetDef sheet in header.Sheets)
        {
            SheetPreviewGroup? group = BuildSingleSheetPreview(header, sheet, spriteRootDir, out _);
            if (group == null)
            {
                missingPaths.Add(sheet.Path);
                continue;
            }
            groups.Add(group);
        }

        if (groups.Count == 0 && missingPaths.Count > 0)
        {
            errorMessage = $"找不到圖檔：{string.Join("、", missingPaths)}";
        }

        return groups;
    }

    private static Lf2SpriteSheetDef? FindSheetForPic(Lf2BmpHeader header, int pic)
    {
        foreach (Lf2SpriteSheetDef s in header.Sheets)
        {
            if (pic >= s.StartPic && pic <= s.EndPic)
                return s;
        }
        return null;
    }

    private static bool IsSubsetTransparent(SKBitmap subset, int width, int height, int step)
    {
        int s = Math.Max(1, step);
        for (int y = 0; y < height; y += s)
        {
            for (int x = 0; x < width; x += s)
            {
                if (subset.GetPixel(x, y).Alpha > 0)
                    return false;
            }
        }
        return true;
    }

    private static byte[] EncodeScaledThumbnail(SKBitmap subset, int width, int height, int maxEdge)
    {
        if (maxEdge <= 0 || (width <= maxEdge && height <= maxEdge))
        {
            return SkiaImageHelper.EncodePng(subset);
        }

        double ratio = Math.Min((double)maxEdge / width, (double)maxEdge / height);
        int tw = Math.Max(1, (int)Math.Round(width * ratio));
        int th = Math.Max(1, (int)Math.Round(height * ratio));

        using var scaled = new SKBitmap(tw, th, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        using (var canvas = new SKCanvas(scaled))
        using (var img = SKImage.FromBitmap(subset))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawImage(img, SKRect.Create(0, 0, tw, th), SKSamplingOptions.Default);
        }

        return SkiaImageHelper.EncodePng(scaled);
    }

    private SKBitmap GetOrLoadSheet(string filePath)
    {
        if (_cache.TryGetValue(filePath, out SKBitmap? existing))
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

        if (_cache.Count >= 24)
        {
            ClearCache();
        }

        _cache[filePath] = bgra;
        return bgra;
    }
}