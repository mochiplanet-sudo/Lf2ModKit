using System;
using System.Collections.Generic;
using Lf2ModKit.Core.BgEditor;
using Lf2ModKit.Core.Common;
using SkiaSharp;

namespace Lf2ModKit.Core.StageEditor;

public sealed record MapBackgroundRenderResult(
    byte[] PngBytes,
    int CanvasWidth,
    int CanvasHeight,
    int MapWidth,
    int ZMin,
    int ZMax);

public sealed record SpawnVisualLayout(
    int SpawnIndex,
    double AnchorX,
    double AnchorY,
    double BoxX,
    double BoxY,
    double BoxWidth,
    double BoxHeight,
    bool IsLeftAmbush);

public sealed class Lf2rStageRenderer : IDisposable
{
    private readonly Lf2rBgRenderer _bgRenderer = new();
    private string? _cachedBgKey;
    private MapBackgroundRenderResult? _cachedBgResult;

    public void ClearCache()
    {
        _bgRenderer.ClearCache();
        _cachedBgResult = null;
        _cachedBgKey = null;
    }

    public MapBackgroundRenderResult RenderMapBackground(
        Lf2rBgDocument? bgDoc,
        string? bgFilePath,
        string? explicitAppRoot)
    {
        if (bgDoc == null)
        {
            const int fallbackW = 2400;
            const int fallbackH = Lf2rBgRenderer.ScreenLogicalHeight;
            using var surf = SKSurface.Create(new SKImageInfo(fallbackW, fallbackH, SKColorType.Bgra8888, SKAlphaType.Premul));
            surf.Canvas.Clear(new SKColor(24, 24, 28, 255));
            using var snap = surf.Snapshot();
            return new MapBackgroundRenderResult(
                SkiaImageHelper.EncodePng(snap),
                fallbackW,
                fallbackH,
                fallbackW,
                320,
                500);
        }

        string key = $"{bgFilePath ?? bgDoc.Name}|{bgDoc.Width}|{bgDoc.Layers.Count}|{bgDoc.Upscale}";
        if (_cachedBgKey == key && _cachedBgResult != null)
            return _cachedBgResult;

        var bgResult = _bgRenderer.RenderPreview(bgDoc, bgFilePath, explicitAppRoot, new BgRenderOptions(PanoramaMode: true));
        _cachedBgResult = new MapBackgroundRenderResult(
            bgResult.PngBytes,
            bgResult.CanvasWidth,
            bgResult.CanvasHeight,
            Math.Max(Lf2rBgRenderer.ScreenLogicalWidth, bgDoc.Width),
            bgDoc.ZBoundaryMin,
            bgDoc.ZBoundaryMax);
        _cachedBgKey = key;
        return _cachedBgResult;
    }

    public static IReadOnlyList<SpawnVisualLayout> ComputePhaseLayout(
        Lf2rPhaseDef? phase,
        int mapWidth,
        int zMin,
        int zMax,
        IReadOnlyDictionary<int, Lf2rObjectAsset> objectCatalog)
    {
        var list = new List<SpawnVisualLayout>();
        if (phase == null)
            return list;

        int boundX = phase.Bound;
        int defaultCount = 0;
        int leftAmbushCount = 0;
        double zSpan = Math.Max(20, zMax - zMin);

        for (int i = 0; i < phase.Spawns.Count; i++)
        {
            var sp = phase.Spawns[i];
            objectCatalog.TryGetValue(sp.Id, out var asset);

            bool isLeftAmbush = sp.X.HasValue && sp.X.Value < 0;
            double drawX;
            if (!sp.X.HasValue)
            {
                int offset = (defaultCount % 5 - 2) * 26;
                drawX = Math.Clamp(boundX - 40 + offset, 36, mapWidth - 36);
                defaultCount++;
            }
            else if (isLeftAmbush)
            {
                drawX = 44 + (leftAmbushCount % 4) * 32;
                leftAmbushCount++;
            }
            else
            {
                drawX = Math.Clamp(sp.X.Value, 24, mapWidth - 24);
            }

            double groundY = zMin + zSpan * (0.3 + 0.16 * (i % 4));
            double drawY = groundY + Math.Min(0, sp.Y ?? 0) * 0.25;

            Lf2rSpriteFrameAsset? variant = null;
            if (sp.Id == 300 && sp.Act.HasValue && asset?.VariantFramesByAct != null)
                asset.VariantFramesByAct.TryGetValue(sp.Act.Value, out variant);

            if (variant != null && variant.LogicalWidth > 0 && variant.LogicalHeight > 0)
            {
                double w = variant.LogicalWidth;
                double h = variant.LogicalHeight;
                double cx = variant.CenterX > 0 ? variant.CenterX : w * 0.5;
                double cy = variant.CenterY > 0 ? variant.CenterY : h * 0.9;

                list.Add(new SpawnVisualLayout(
                    i,
                    drawX,
                    drawY,
                    drawX - cx,
                    drawY - cy,
                    w,
                    h,
                    isLeftAmbush));
            }
            else if (asset != null && asset.StandingPngBytes != null && asset.StandingLogicalWidth > 0 && asset.StandingLogicalHeight > 0)
            {
                double w = asset.StandingLogicalWidth;
                double h = asset.StandingLogicalHeight;
                double cx = asset.CenterX > 0 ? asset.CenterX : w * 0.5;
                double cy = asset.CenterY > 0 ? asset.CenterY : h * 0.9;

                list.Add(new SpawnVisualLayout(
                    i,
                    drawX,
                    drawY,
                    drawX - cx,
                    drawY - cy,
                    w,
                    h,
                    isLeftAmbush));
            }
            else
            {
                const double boxW = 46;
                const double boxH = 68;
                list.Add(new SpawnVisualLayout(
                    i,
                    drawX,
                    drawY,
                    drawX - boxW * 0.5,
                    drawY - boxH,
                    boxW,
                    boxH,
                    isLeftAmbush));
            }
        }

        return list;
    }

    public void Dispose() => ClearCache();
}