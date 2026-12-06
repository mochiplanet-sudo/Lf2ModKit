using System.Collections.Generic;

namespace Lf2ModKit.Core.BgEditor;

public sealed class Lf2rBgDocument
{
    public string Name { get; set; } = "New_Map";
    public int Width { get; set; } = 3200;
    public int ZBoundaryMin { get; set; } = 350;
    public int ZBoundaryMax { get; set; } = 540;
    public string ShadowPath { get; set; } = "_res_bg/New_Map/s_x3";
    public int ShadowWidth { get; set; } = 37;
    public int ShadowHeight { get; set; } = 9;
    public int Upscale { get; set; } = 3;
    public List<Lf2rBgLayer> Layers { get; } = new();
    public List<string> ExtraHeaderLines { get; } = new();
}

public sealed class Lf2rBgLayer
{
    public string ImagePath { get; set; } = string.Empty;
    public string? PendingSourcePath { get; set; }
    public bool IsVisible { get; set; } = true;
    public bool IsLocked { get; set; }
    public int? Transparency { get; set; } = 0;
    public int Width { get; set; } = 800;
    public int? Height { get; set; }
    public int X { get; set; }
    public int Y { get; set; } = 128;
    public int? Loop { get; set; }
    public int? RectColor565 { get; set; }
    public int? Cc { get; set; }
    public int? C1 { get; set; }
    public int? C2 { get; set; }

    public Lf2rBgLayer Clone() => new()
    {
        ImagePath = ImagePath,
        PendingSourcePath = PendingSourcePath,
        IsVisible = IsVisible,
        IsLocked = IsLocked,
        Transparency = Transparency,
        Width = Width,
        Height = Height,
        X = X,
        Y = Y,
        Loop = Loop,
        RectColor565 = RectColor565,
        Cc = Cc,
        C1 = C1,
        C2 = C2
    };
}

public sealed record Lf2rBgEntry(
    int Id,
    string FilePath,
    bool IsCommented)
{
    public string DisplayLabel => IsCommented
        ? $"[註解] id:{Id} - {FilePath}"
        : $"id:{Id} - {FilePath}";
}

public sealed record FolderImageAsset(
    string FileName,
    string FullPath,
    string RelativeAssetPath,
    int PixelWidth,
    int PixelHeight)
{
    public string SizeText => $"{PixelWidth}×{PixelHeight}";
}

public sealed record BgRenderOptions(
    int CameraX = 0,
    int AnimationTick = 0,
    bool PanoramaMode = false,
    bool ShowShadowSample = false,
    int? SelectedLayerIndex = null);

public sealed record RenderedLayerRect(
    int LayerIndex,
    double CanvasX,
    double CanvasY,
    double CanvasWidth,
    double CanvasHeight);

public sealed record BgRenderResult(
    byte[] PngBytes,
    int CanvasWidth,
    int CanvasHeight,
    int LogicalWidth,
    int LogicalHeight,
    int RenderScale,
    IReadOnlyList<string> MissingAssets,
    IReadOnlyList<RenderedLayerRect> LayerBounds);

public sealed record BgRawRenderResult(
    byte[] BgraBytes,
    int Stride,
    int CanvasWidth,
    int CanvasHeight,
    int LogicalWidth,
    int LogicalHeight,
    int RenderScale,
    IReadOnlyList<string> MissingAssets,
    IReadOnlyList<RenderedLayerRect> LayerBounds);