using System;
using System.Collections.Generic;

namespace Lf2ModKit.Core.StageEditor;

public enum Lf2rSpawnRole
{
    Normal = 0,
    Boss = 1,
    Soldier = 2
}

public sealed class Lf2rStageDocument
{
    public List<Lf2rStageDef> Stages { get; } = new();
    public List<string> TrailingLines { get; } = new();
}

public sealed class Lf2rStageDef
{
    public int Id { get; set; }
    public string Comment { get; set; } = string.Empty;
    public List<Lf2rPhaseDef> Phases { get; } = new();
    public bool HasEndTagAfter { get; set; }

    public string DisplayTitle => string.IsNullOrWhiteSpace(Comment)
        ? $"Stage (id:{Id})"
        : $"{Comment.TrimStart('#').Trim()} (id:{Id})";

    public Lf2rStageDef Clone()
    {
        var copy = new Lf2rStageDef
        {
            Id = Id,
            Comment = Comment,
            HasEndTagAfter = HasEndTagAfter
        };
        foreach (var p in Phases)
            copy.Phases.Add(p.Clone());
        return copy;
    }
}

public sealed class Lf2rPhaseDef
{
    public int Bound { get; set; } = 1500;
    public string? Music { get; set; }
    public int? WhenClearGotoPhase { get; set; }
    public string Comment { get; set; } = string.Empty;
    public List<Lf2rStageSpawn> Spawns { get; } = new();
    public List<string> CommentedLines { get; } = new();

    public Lf2rPhaseDef Clone()
    {
        var copy = new Lf2rPhaseDef
        {
            Bound = Bound,
            Music = Music,
            WhenClearGotoPhase = WhenClearGotoPhase,
            Comment = Comment
        };
        foreach (var s in Spawns)
            copy.Spawns.Add(s.Clone());
        copy.CommentedLines.AddRange(CommentedLines);
        return copy;
    }
}

public sealed class Lf2rStageSpawn
{
    public int Id { get; set; } = 30;
    public int? Hp { get; set; }
    public int? Times { get; set; }
    public double? Ratio { get; set; }
    public int? X { get; set; }
    public int? Y { get; set; }
    public int? Act { get; set; }
    public int? Reserve { get; set; }
    public int? Join { get; set; }
    public int? JoinReserve { get; set; }
    public Lf2rSpawnRole Role { get; set; } = Lf2rSpawnRole.Normal;
    public string Comment { get; set; } = string.Empty;

    public Lf2rStageSpawn Clone() => new()
    {
        Id = Id,
        Hp = Hp,
        Times = Times,
        Ratio = Ratio,
        X = X,
        Y = Y,
        Act = Act,
        Reserve = Reserve,
        Join = Join,
        JoinReserve = JoinReserve,
        Role = Role,
        Comment = Comment
    };
}

public sealed record Lf2rSpriteFrameAsset(
    byte[] PngBytes,
    int LogicalWidth,
    int LogicalHeight,
    int CenterX,
    int CenterY);

public sealed class Lf2rObjectAsset
{
    public int Id { get; init; }
    public int Type { get; init; }
    public string Name { get; init; } = string.Empty;
    public string DataFilePath { get; init; } = string.Empty;
    public bool IsSpecialBuiltIn { get; init; }
    public byte[]? PortraitPngBytes { get; init; }
    public byte[]? StandingPngBytes { get; init; }
    public int StandingLogicalWidth { get; init; }
    public int StandingLogicalHeight { get; init; }
    public int CenterX { get; init; }
    public int CenterY { get; init; }
    public IReadOnlyDictionary<int, Lf2rSpriteFrameAsset>? VariantFramesByAct { get; init; }

    public string DisplayLabel => $"{Id} - {Name}";
}

public sealed record StagePreviewOptions(
    int SimulatedPlayerCount = 1,
    int? SelectedSpawnIndex = null);

public sealed record RenderedSpawnMarker(
    int SpawnIndex,
    double CanvasX,
    double CanvasY,
    double CanvasWidth,
    double CanvasHeight,
    bool IsLeftAmbush);

public sealed record StagePreviewResult(
    byte[] PngBytes,
    int CanvasWidth,
    int CanvasHeight,
    int MapWidth,
    int BoundX,
    IReadOnlyList<RenderedSpawnMarker> SpawnMarkers,
    IReadOnlyList<string> Warnings);