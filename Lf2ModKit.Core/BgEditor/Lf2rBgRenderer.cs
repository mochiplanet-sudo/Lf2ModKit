using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Lf2ModKit.Core.Common;
using SkiaSharp;

namespace Lf2ModKit.Core.BgEditor;

public sealed class Lf2rBgRenderer : IDisposable
{
    public const int ScreenLogicalWidth = 794;
    public const int ScreenLogicalHeight = 550;

    private readonly Dictionary<string, CachedImage> _imageCache = new(StringComparer.OrdinalIgnoreCase);

    private sealed record CachedImage(
        SKImage Image,
        byte[] AlphaMask,
        int MaskWidth,
        int MaskHeight,
        int OriginalWidth,
        int OriginalHeight,
        DateTime LastWriteUtc);

    public void ClearCache()
    {
        foreach (var entry in _imageCache.Values)
            entry.Image.Dispose();
        _imageCache.Clear();
    }

    public static bool TryGetLayerLogicalWidth(
        Lf2rBgLayer layer,
        string? bgFilePath,
        string? explicitAppRoot,
        int docScale,
        out int logicalWidth)
    {
        logicalWidth = 0;
        if (layer.RectColor565.HasValue)
            return false;

        string? resolved = !string.IsNullOrWhiteSpace(layer.PendingSourcePath) && File.Exists(layer.PendingSourcePath)
            ? layer.PendingSourcePath
            : Lf2rBgParser.ResolveAssetImagePath(layer.ImagePath, bgFilePath, explicitAppRoot);

        if (resolved == null || !SkiaImageHelper.TryGetDimensions(resolved, out int pxW, out _) || pxW <= 0)
            return false;

        logicalWidth = Math.Max(1, (int)Math.Round(pxW / (double)Math.Max(1, docScale)));
        return true;
    }

    public static string CreateNewMapFolder(string targetMapFolder, string mapName)
    {
        Directory.CreateDirectory(targetMapFolder);
        string safeName = string.IsNullOrWhiteSpace(mapName) ? new DirectoryInfo(targetMapFolder).Name : mapName.Trim();

        string shadowPath = Path.Combine(targetMapFolder, "s_x3.png");
        if (!File.Exists(shadowPath))
        {
            using var sSurf = SKSurface.Create(new SKImageInfo(111, 27, SKColorType.Bgra8888, SKAlphaType.Premul));
            var sc = sSurf.Canvas;
            sc.Clear(SKColors.Transparent);
            using var sPaint = new SKPaint
            {
                Color = new SKColor(125, 136, 138, 200),
                IsAntialias = true,
                MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 2.2f)
            };
            sc.DrawOval(new SKRect(4, 3, 107, 24), sPaint);
            using var sSnap = sSurf.Snapshot();
            File.WriteAllBytes(shadowPath, SkiaImageHelper.EncodePng(sSnap));
        }

        string baseLayerPath = Path.Combine(targetMapFolder, "0.png");
        if (!File.Exists(baseLayerPath))
        {
            using var bSurf = SKSurface.Create(new SKImageInfo(3200, 422, SKColorType.Bgra8888, SKAlphaType.Premul));
            var bc = bSurf.Canvas;
            bc.Clear(new SKColor(102, 102, 112, 255));
            using var skyPaint = new SKPaint { Color = new SKColor(72, 62, 132, 255) };
            bc.DrawRect(0, 0, 3200, 222, skyPaint);
            using var linePaint = new SKPaint { Color = new SKColor(160, 160, 175, 255), StrokeWidth = 2 };
            bc.DrawLine(0, 222, 3200, 222, linePaint);
            using var bSnap = bSurf.Snapshot();
            File.WriteAllBytes(baseLayerPath, SkiaImageHelper.EncodePng(bSnap));
        }

        var doc = new Lf2rBgDocument
        {
            Name = safeName,
            Width = 3200,
            ZBoundaryMin = 350,
            ZBoundaryMax = 540,
            ShadowPath = $"_res_bg/{safeName}/s_x3",
            ShadowWidth = 37,
            ShadowHeight = 9,
            Upscale = 3
        };
        doc.Layers.Add(new Lf2rBgLayer
        {
            ImagePath = $"_res_bg/{safeName}/0",
            IsVisible = true,
            IsLocked = true,
            Transparency = 0,
            Width = 3200,
            X = 0,
            Y = 128
        });

        string bgTxtPath = Path.Combine(targetMapFolder, "bg_x3.txt");
        File.WriteAllText(bgTxtPath, Lf2rBgParser.Serialize(doc), new UTF8Encoding(false));
        return bgTxtPath;
    }

    public int? HitTestUnlockedLayer(
        Lf2rBgDocument doc,
        string? bgFilePath,
        string? explicitAppRoot,
        BgRenderOptions options,
        double logicalX,
        double logicalY)
    {
        int docScale = Math.Max(1, doc.Upscale);
        int logicalW = options.PanoramaMode ? Math.Max(ScreenLogicalWidth, doc.Width) : ScreenLogicalWidth;
        int maxCamX = Math.Max(0, doc.Width - ScreenLogicalWidth);
        int camX = Math.Clamp(options.CameraX, 0, maxCamX);

        for (int i = doc.Layers.Count - 1; i >= 0; i--)
        {
            var layer = doc.Layers[i];
            if (!layer.IsVisible || layer.IsLocked)
                continue;

            if (layer.Cc.HasValue && layer.Cc.Value > 0)
            {
                int cc = layer.Cc.Value;
                int tick = ((options.AnimationTick % cc) + cc) % cc;
                int c1 = layer.C1 ?? 0;
                int c2 = layer.C2 ?? c1;
                if (tick < c1 || tick > c2)
                    continue;
            }

            double scrollX = ComputeLayerScrollX(doc.Width, layer.Width, camX);
            double drawLogicalX = options.PanoramaMode
                ? layer.X + camX - scrollX
                : layer.X - scrollX;
            double drawLogicalY = layer.Y;

            if (layer.RectColor565.HasValue)
            {
                double rectLogicalX = drawLogicalX;
                double rectLogicalW = layer.Width > 0 ? layer.Width : ScreenLogicalWidth;
                if (options.PanoramaMode && layer.X == 0 && Math.Abs(rectLogicalW - ScreenLogicalWidth) < 0.5)
                {
                    rectLogicalX = 0;
                    rectLogicalW = logicalW;
                }

                double rectLogicalH = layer.Height ?? Math.Max(1, ScreenLogicalHeight - layer.Y);
                if (logicalX >= rectLogicalX && logicalX <= rectLogicalX + rectLogicalW &&
                    logicalY >= drawLogicalY && logicalY <= drawLogicalY + rectLogicalH)
                {
                    return i;
                }
                continue;
            }

            string? resolved = !string.IsNullOrWhiteSpace(layer.PendingSourcePath) && File.Exists(layer.PendingSourcePath)
                ? layer.PendingSourcePath
                : Lf2rBgParser.ResolveAssetImagePath(layer.ImagePath, bgFilePath, explicitAppRoot);

            if (resolved == null)
                continue;

            bool keyBlackIfOpaqueBmp = layer.Transparency == 1 &&
                                       Path.GetExtension(resolved).Equals(".bmp", StringComparison.OrdinalIgnoreCase);

            var cached = GetOrLoadScaledImage(resolved, keyBlackIfOpaqueBmp, docScale);
            if (cached == null)
                continue;

            double imgLogicalW = cached.OriginalWidth / (double)docScale;
            double imgLogicalH = cached.OriginalHeight / (double)docScale;
            if (imgLogicalW <= 0 || imgLogicalH <= 0)
                continue;

            if (logicalY < drawLogicalY || logicalY >= drawLogicalY + imgLogicalH)
                continue;

            double v = (logicalY - drawLogicalY) / imgLogicalH;
            int py = Math.Clamp((int)(v * cached.MaskHeight), 0, cached.MaskHeight - 1);

            int loopStep = layer.Loop ?? 0;
            if (loopStep >= 1)
            {
                int safety = 0;
                for (double lx = drawLogicalX; lx < logicalW && safety < 2000; lx += loopStep, safety++)
                {
                    if (lx + imgLogicalW < 0)
                        continue;

                    if (logicalX >= lx && logicalX < lx + imgLogicalW)
                    {
                        double u = (logicalX - lx) / imgLogicalW;
                        int px = Math.Clamp((int)(u * cached.MaskWidth), 0, cached.MaskWidth - 1);
                        if (cached.AlphaMask[py * cached.MaskWidth + px] > 10)
                            return i;
                    }
                }
            }
            else if (logicalX >= drawLogicalX && logicalX < drawLogicalX + imgLogicalW)
            {
                double u = (logicalX - drawLogicalX) / imgLogicalW;
                int px = Math.Clamp((int)(u * cached.MaskWidth), 0, cached.MaskWidth - 1);
                if (cached.AlphaMask[py * cached.MaskWidth + px] > 10)
                    return i;
            }
        }

        return null;
    }

    public BgRenderResult RenderPreview(
        Lf2rBgDocument doc,
        string? bgFilePath,
        string? explicitAppRoot,
        BgRenderOptions options)
    {
        using var surface = RenderToSurface(
            doc, bgFilePath, explicitAppRoot, options,
            out int canvasW, out int canvasH, out int logicalW, out int logicalH,
            out int renderScale, out var missingAssets, out var layerBounds);

        using var snapshot = surface.Snapshot();
        byte[] pngBytes = SkiaImageHelper.EncodePng(snapshot);

        return new BgRenderResult(
            pngBytes,
            canvasW,
            canvasH,
            logicalW,
            logicalH,
            renderScale,
            missingAssets,
            layerBounds);
    }

    public BgRawRenderResult RenderPreviewRaw(
        Lf2rBgDocument doc,
        string? bgFilePath,
        string? explicitAppRoot,
        BgRenderOptions options)
    {
        using var surface = RenderToSurface(
            doc, bgFilePath, explicitAppRoot, options,
            out int canvasW, out int canvasH, out int logicalW, out int logicalH,
            out int renderScale, out var missingAssets, out var layerBounds);

        int stride = canvasW * 4;
        byte[] bgraBytes = new byte[stride * canvasH];

        using var pixmap = surface.PeekPixels();
        if (pixmap != null && pixmap.RowBytes == stride)
        {
            Marshal.Copy(pixmap.GetPixels(), bgraBytes, 0, bgraBytes.Length);
        }
        else
        {
            var handle = GCHandle.Alloc(bgraBytes, GCHandleType.Pinned);
            try
            {
                var info = new SKImageInfo(canvasW, canvasH, SKColorType.Bgra8888, SKAlphaType.Premul);
                surface.ReadPixels(info, handle.AddrOfPinnedObject(), stride, 0, 0);
            }
            finally
            {
                handle.Free();
            }
        }

        return new BgRawRenderResult(
            bgraBytes,
            stride,
            canvasW,
            canvasH,
            logicalW,
            logicalH,
            renderScale,
            missingAssets,
            layerBounds);
    }

    private SKSurface RenderToSurface(
        Lf2rBgDocument doc,
        string? bgFilePath,
        string? explicitAppRoot,
        BgRenderOptions options,
        out int canvasW,
        out int canvasH,
        out int logicalW,
        out int logicalH,
        out int renderScale,
        out List<string> missingAssets,
        out List<RenderedLayerRect> layerBounds)
    {
        int docScale = Math.Max(1, doc.Upscale);
        logicalW = options.PanoramaMode ? Math.Max(ScreenLogicalWidth, doc.Width) : ScreenLogicalWidth;
        logicalH = ScreenLogicalHeight;

        renderScale = 1;
        canvasW = logicalW;
        canvasH = logicalH;

        int maxCamX = Math.Max(0, doc.Width - ScreenLogicalWidth);
        int camX = Math.Clamp(options.CameraX, 0, maxCamX);

        missingAssets = new List<string>();
        layerBounds = new List<RenderedLayerRect>();

        var surface = SKSurface.Create(new SKImageInfo(canvasW, canvasH, SKColorType.Bgra8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        using var paint = new SKPaint { IsAntialias = false };
        var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None);

        for (int i = 0; i < doc.Layers.Count; i++)
        {
            var layer = doc.Layers[i];
            if (!layer.IsVisible)
                continue;

            if (layer.Cc.HasValue && layer.Cc.Value > 0)
            {
                int cc = layer.Cc.Value;
                int tick = ((options.AnimationTick % cc) + cc) % cc;
                int c1 = layer.C1 ?? 0;
                int c2 = layer.C2 ?? c1;
                if (tick < c1 || tick > c2)
                    continue;
            }

            double scrollX = ComputeLayerScrollX(doc.Width, layer.Width, camX);
            double drawLogicalX = options.PanoramaMode
                ? layer.X + camX - scrollX
                : layer.X - scrollX;
            double drawLogicalY = layer.Y;

            if (layer.RectColor565.HasValue)
            {
                var (r, g, b) = Lf2rBgParser.DecodeRgb565(layer.RectColor565.Value);
                using var rectPaint = new SKPaint
                {
                    Color = new SKColor(r, g, b, 255),
                    Style = SKPaintStyle.Fill
                };

                double rectLogicalX = drawLogicalX;
                double rectLogicalW = layer.Width > 0 ? layer.Width : ScreenLogicalWidth;
                if (options.PanoramaMode && layer.X == 0 && Math.Abs(rectLogicalW - ScreenLogicalWidth) < 0.5)
                {
                    rectLogicalX = 0;
                    rectLogicalW = logicalW;
                }

                double rectLogicalH = layer.Height ?? Math.Max(1, ScreenLogicalHeight - layer.Y);
                var dest = SKRect.Create((float)rectLogicalX, (float)drawLogicalY, (float)rectLogicalW, (float)rectLogicalH);
                canvas.DrawRect(dest, rectPaint);

                layerBounds.Add(new RenderedLayerRect(i, dest.Left, dest.Top, dest.Width, dest.Height));
                continue;
            }

            string? resolved = !string.IsNullOrWhiteSpace(layer.PendingSourcePath) && File.Exists(layer.PendingSourcePath)
                ? layer.PendingSourcePath
                : Lf2rBgParser.ResolveAssetImagePath(layer.ImagePath, bgFilePath, explicitAppRoot);

            if (resolved == null)
            {
                if (!string.IsNullOrWhiteSpace(layer.ImagePath) && !missingAssets.Contains(layer.ImagePath))
                    missingAssets.Add(layer.ImagePath);
                continue;
            }

            bool keyBlackIfOpaqueBmp = layer.Transparency == 1 &&
                                       Path.GetExtension(resolved).Equals(".bmp", StringComparison.OrdinalIgnoreCase);

            var cached = GetOrLoadScaledImage(resolved, keyBlackIfOpaqueBmp, docScale);
            if (cached == null)
            {
                if (!missingAssets.Contains(layer.ImagePath))
                    missingAssets.Add(layer.ImagePath);
                continue;
            }

            double imgLogicalW = cached.OriginalWidth / (double)docScale;
            double imgLogicalH = cached.OriginalHeight / (double)docScale;

            int loopStep = layer.Loop ?? 0;
            bool firstTileRecorded = false;

            if (loopStep >= 1)
            {
                int safety = 0;
                for (double lx = drawLogicalX; lx < logicalW && safety < 2000; lx += loopStep, safety++)
                {
                    if (lx + imgLogicalW < 0)
                        continue;

                    var dest = SKRect.Create((float)lx, (float)drawLogicalY, (float)imgLogicalW, (float)imgLogicalH);
                    canvas.DrawImage(cached.Image, dest, sampling, paint);

                    if (!firstTileRecorded)
                    {
                        layerBounds.Add(new RenderedLayerRect(i, dest.Left, dest.Top, dest.Width, dest.Height));
                        firstTileRecorded = true;
                    }
                }
            }
            else
            {
                var dest = SKRect.Create((float)drawLogicalX, (float)drawLogicalY, (float)imgLogicalW, (float)imgLogicalH);
                canvas.DrawImage(cached.Image, dest, sampling, paint);
                layerBounds.Add(new RenderedLayerRect(i, dest.Left, dest.Top, dest.Width, dest.Height));
            }
        }

        return surface;
    }

    public static double ComputeLayerScrollX(int bgWidth, int layerWidth, int cameraX)
    {
        double bgScrollable = bgWidth - ScreenLogicalWidth;
        if (bgScrollable <= 0)
            return 0;

        return cameraX * ((layerWidth - ScreenLogicalWidth) / bgScrollable);
    }

    private CachedImage? GetOrLoadScaledImage(string path, bool keyBlackIfOpaque, int docScale)
    {
        if (!File.Exists(path))
            return null;

        DateTime mtime = File.GetLastWriteTimeUtc(path);
        string cacheKey = $"{path}|{(keyBlackIfOpaque ? "k" : "n")}|{docScale}";

        if (_imageCache.TryGetValue(cacheKey, out var cached) && cached.LastWriteUtc == mtime)
            return cached;

        cached?.Image.Dispose();
        _imageCache.Remove(cacheKey);

        try
        {
            using var stream = File.OpenRead(path);
            using var decoded = SKBitmap.Decode(stream);
            if (decoded == null)
                return null;

            int origW = decoded.Width;
            int origH = decoded.Height;

            SKImage fullImg;
            if (keyBlackIfOpaque && decoded.AlphaType == SKAlphaType.Opaque)
            {
                using var keyed = new SKBitmap(origW, origH, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                for (int y = 0; y < origH; y++)
                {
                    for (int x = 0; x < origW; x++)
                    {
                        var c = decoded.GetPixel(x, y);
                        keyed.SetPixel(x, y, c.Red <= 4 && c.Green <= 4 && c.Blue <= 4 ? SKColors.Transparent : c);
                    }
                }
                keyed.SetImmutable();
                fullImg = SKImage.FromBitmap(keyed);
            }
            else
            {
                decoded.SetImmutable();
                fullImg = SKImage.FromBitmap(decoded);
            }

            SKImage finalImg;
            if (docScale > 1 && origW >= docScale && origH >= docScale)
            {
                int targetW = Math.Max(1, origW / docScale);
                int targetH = Math.Max(1, origH / docScale);
                using var downSurface = SKSurface.Create(new SKImageInfo(targetW, targetH, SKColorType.Bgra8888, SKAlphaType.Premul));
                downSurface.Canvas.DrawImage(fullImg, SKRect.Create(0, 0, targetW, targetH),
                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
                finalImg = downSurface.Snapshot();
                fullImg.Dispose();
            }
            else
            {
                finalImg = fullImg;
            }

            using var maskBmp = SKBitmap.FromImage(finalImg);
            int mw = maskBmp.Width;
            int mh = maskBmp.Height;
            var alphaMask = new byte[mw * mh];

            if (maskBmp.ColorType == SKColorType.Bgra8888)
            {
                var span = maskBmp.GetPixelSpan();
                for (int i = 0; i < alphaMask.Length; i++)
                    alphaMask[i] = span[i * 4 + 3];
            }
            else
            {
                for (int y = 0; y < mh; y++)
                {
                    for (int x = 0; x < mw; x++)
                        alphaMask[y * mw + x] = maskBmp.GetPixel(x, y).Alpha;
                }
            }

            var entry = new CachedImage(finalImg, alphaMask, mw, mh, origW, origH, mtime);
            _imageCache[cacheKey] = entry;
            return entry;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose() => ClearCache();
}