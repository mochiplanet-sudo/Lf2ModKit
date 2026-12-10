using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Lf2ModKit.Core.BgEditor;
using Lf2ModKit.Core.Common;
using Lf2ModKit.Core.FrameInspector;
using SkiaSharp;

namespace Lf2ModKit.Core.StageEditor;

public static class Lf2rStageParser
{
    private static readonly Regex StageStartRegex = new(
        @"^<stage>\s*(.*)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PhaseStartRegex = new(
        @"^<phase>\s*(.*)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ObjectLineRegex = new(
        @"^id:\s*(-?\d+)\s+type:\s*(-?\d+)\s+file:\s*(\S+)(?:\s+(.*))?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly HashSet<string> SpawnKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "id:", "hp:", "times:", "ratio:", "x:", "y:", "act:", "reserve:", "join:", "join_reserve:",
        "<boss>", "<soldier>"
    };

    public static string ResolveAppRootFromPath(string path)
    {
        string? dir = File.Exists(path) ? Path.GetDirectoryName(path) : path;
        string? cursor = dir;

        while (!string.IsNullOrEmpty(cursor))
        {
            if (Directory.Exists(Path.Combine(cursor, "_res_bg")) ||
                Directory.Exists(Path.Combine(cursor, "_res_pngs")) ||
                Directory.Exists(Path.Combine(cursor, "_res_data")))
            {
                return cursor;
            }

            cursor = Directory.GetParent(cursor)?.FullName;
        }

        return dir ?? string.Empty;
    }

    public static Lf2rStageDocument ParseStageFile(string filePath)
    {
        string text = File.ReadAllText(filePath, Encoding.UTF8);
        return ParseStageText(text);
    }

    public static Lf2rStageDocument ParseStageText(string text)
    {
        var doc = new Lf2rStageDocument();
        var lines = text.Replace("\r\n", "\n").Split('\n');

        Lf2rStageDef? currentStage = null;
        Lf2rPhaseDef? currentPhase = null;

        foreach (string rawLine in lines)
        {
            string trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed))
                continue;

            if (trimmed.Equals("<end>", StringComparison.OrdinalIgnoreCase))
            {
                if (currentStage != null)
                {
                    if (currentPhase != null)
                    {
                        currentStage.Phases.Add(currentPhase);
                        currentPhase = null;
                    }
                    currentStage.HasEndTagAfter = true;
                    doc.Stages.Add(currentStage);
                    currentStage = null;
                }
                else if (doc.Stages.Count > 0)
                {
                    doc.Stages[^1].HasEndTagAfter = true;
                }
                continue;
            }

            if (currentStage == null)
            {
                var sm = StageStartRegex.Match(trimmed);
                if (sm.Success)
                    currentStage = ParseStageHeader(sm.Groups[1].Value);
                else
                    doc.TrailingLines.Add(trimmed);
                continue;
            }

            if (trimmed.Equals("<stage_end>", StringComparison.OrdinalIgnoreCase))
            {
                if (currentPhase != null)
                {
                    currentStage.Phases.Add(currentPhase);
                    currentPhase = null;
                }
                doc.Stages.Add(currentStage);
                currentStage = null;
                continue;
            }

            if (currentPhase == null)
            {
                var pm = PhaseStartRegex.Match(trimmed);
                if (pm.Success)
                    currentPhase = ParsePhaseHeader(pm.Groups[1].Value);
                continue;
            }

            if (trimmed.Equals("<phase_end>", StringComparison.OrdinalIgnoreCase))
            {
                currentStage.Phases.Add(currentPhase);
                currentPhase = null;
                continue;
            }

            if (trimmed.StartsWith('#'))
            {
                currentPhase.CommentedLines.Add(trimmed);
                continue;
            }

            if (trimmed.StartsWith("music:", StringComparison.OrdinalIgnoreCase))
            {
                string val = trimmed["music:".Length..];
                int hashIdx = val.IndexOf('#');
                if (hashIdx >= 0) val = val[..hashIdx];
                currentPhase.Music = val.Trim();
                continue;
            }

            if (trimmed.StartsWith("when_clear_goto_phase:", StringComparison.OrdinalIgnoreCase))
            {
                string val = trimmed["when_clear_goto_phase:".Length..];
                int hashIdx = val.IndexOf('#');
                if (hashIdx >= 0) val = val[..hashIdx];
                if (int.TryParse(val.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int targetPhase))
                    currentPhase.WhenClearGotoPhase = targetPhase;
                continue;
            }

            var spawn = ParseSpawnLine(trimmed);
            if (spawn != null)
                currentPhase.Spawns.Add(spawn);
        }

        if (currentStage != null)
        {
            if (currentPhase != null)
                currentStage.Phases.Add(currentPhase);
            doc.Stages.Add(currentStage);
        }

        return doc;
    }

    public static string SerializeStage(Lf2rStageDocument doc)
    {
        var sb = new StringBuilder();

        for (int sIdx = 0; sIdx < doc.Stages.Count; sIdx++)
        {
            var stage = doc.Stages[sIdx];
            sb.Append("<stage> id: ").Append(stage.Id);
            if (!string.IsNullOrWhiteSpace(stage.Comment))
                sb.Append("  #").Append(stage.Comment.TrimStart('#').Trim());
            sb.AppendLine();

            foreach (var phase in stage.Phases)
            {
                sb.Append("        <phase> bound: ").Append(phase.Bound);
                if (!string.IsNullOrWhiteSpace(phase.Comment))
                    sb.Append("  #").Append(phase.Comment.TrimStart('#').Trim());
                sb.AppendLine();

                if (!string.IsNullOrWhiteSpace(phase.Music))
                    sb.Append("                music: ").AppendLine(phase.Music.Trim());

                foreach (string cLine in phase.CommentedLines)
                    sb.Append("                ").AppendLine(cLine);

                foreach (var sp in phase.Spawns)
                    sb.Append("                ").AppendLine(SerializeSpawnLine(sp));

                if (phase.WhenClearGotoPhase.HasValue)
                    sb.Append("                when_clear_goto_phase: ").AppendLine(phase.WhenClearGotoPhase.Value.ToString(CultureInfo.InvariantCulture));

                sb.AppendLine("        <phase_end>");
                sb.AppendLine();
            }

            sb.AppendLine("<stage_end>");
            if (stage.HasEndTagAfter)
                sb.AppendLine("<end>");

            if (sIdx < doc.Stages.Count - 1)
                sb.AppendLine();
        }

        if (doc.Stages.Count > 0 && !doc.Stages[^1].HasEndTagAfter)
            sb.AppendLine("<end>");

        return sb.ToString();
    }

    public static int GetDefaultBackgroundIndexForStage(int stageId, int bgCount)
    {
        if (bgCount <= 0) return -1;

        int preferred = stageId switch
        {
            >= 0 and < 10 => 1,
            >= 10 and < 20 => 2,
            >= 20 and < 30 => 3,
            >= 30 and < 40 => 4,
            >= 40 and < 50 => 5,
            >= 50 => 6,
            _ => 1
        };

        if (preferred < bgCount)
            return preferred;

        return Math.Clamp(bgCount - 1, 0, bgCount - 1);
    }

    public static string GetStageWorldGroupLabel(int stageId) => stageId switch
    {
        >= 0 and < 10 => "第 1 大關 (1-1～1-5)",
        >= 10 and < 20 => "第 2 大關 (2-1～2-5)",
        >= 20 and < 30 => "第 3 大關 (3-1～3-5)",
        >= 30 and < 40 => "第 4 大關 (4-1～4-5)",
        >= 40 and < 50 => "第 5 大關 (5-1～5-5)",
        >= 50 => "生存關",
        _ => "此關卡"
    };

    public static void SaveDataBackgroundOrder(string dataTxtPath, IReadOnlyList<Lf2rBgEntry> activeEntries)
    {
        if (!File.Exists(dataTxtPath))
            return;

        string rawText = File.ReadAllText(dataTxtPath, Encoding.UTF8);
        string newline = rawText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = rawText.Replace("\r\n", "\n").Split('\n');

        var output = new List<string>(lines.Length);
        bool inBg = false;
        var commentedBgLines = new List<string>();

        foreach (string line in lines)
        {
            string trimmed = line.Trim();

            if (!inBg && trimmed.Equals("<background>", StringComparison.OrdinalIgnoreCase))
            {
                inBg = true;
                commentedBgLines.Clear();
                output.Add(line);
                continue;
            }

            if (inBg)
            {
                if (trimmed.Equals("<background_end>", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var entry in activeEntries)
                        output.Add($"id: {entry.Id,-4} file: {entry.FilePath}");

                    foreach (string cLine in commentedBgLines)
                        output.Add(cLine);

                    output.Add(line);
                    inBg = false;
                }
                else if (trimmed.StartsWith('#'))
                {
                    commentedBgLines.Add(line);
                }
                continue;
            }

            output.Add(line);
        }

        File.WriteAllText(dataTxtPath, string.Join(newline, output), new UTF8Encoding(false));
    }

    public static string? ResolveBgTxtPath(string relativeOrFullPath, string? appRoot)
    {
        if (string.IsNullOrWhiteSpace(relativeOrFullPath))
            return null;

        string normalized = relativeOrFullPath.Trim()
            .Replace('/', Path.DirectorySeparatorChar)
            .Replace('\\', Path.DirectorySeparatorChar);

        var candidates = new List<string>();
        if (Path.IsPathRooted(normalized))
        {
            candidates.Add(normalized);
            if (!Path.HasExtension(normalized))
                candidates.Add(normalized + ".txt");
        }
        else if (!string.IsNullOrWhiteSpace(appRoot))
        {
            string combined = Path.Combine(appRoot, normalized);
            candidates.Add(combined);
            if (!Path.HasExtension(combined))
                candidates.Add(combined + ".txt");
        }

        foreach (string c in candidates)
        {
            if (File.Exists(c))
                return c;
        }

        return null;
    }

    public static IReadOnlyList<Lf2rObjectAsset> LoadObjectCatalog(string dataTxtPath)
    {
        var result = new List<Lf2rObjectAsset>();
        if (!File.Exists(dataTxtPath))
            return result;

        string appRoot = ResolveAppRootFromPath(dataTxtPath);
        var lines = File.ReadAllLines(dataTxtPath, Encoding.UTF8);
        bool inObject = false;
        var seenIds = new HashSet<int>();
        var rawEntries = new List<(int Id, int Type, string FilePath, string Comment)>();

        foreach (string raw in lines)
        {
            string t = raw.Trim();
            if (t.Equals("<object>", StringComparison.OrdinalIgnoreCase))
            {
                inObject = true;
                continue;
            }
            if (t.Equals("<object_end>", StringComparison.OrdinalIgnoreCase))
            {
                inObject = false;
                continue;
            }
            if (!inObject || string.IsNullOrWhiteSpace(t) || t.StartsWith('#'))
                continue;

            var m = ObjectLineRegex.Match(t);
            if (!m.Success)
                continue;

            if (!int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) ||
                !int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int type))
                continue;

            string fileRel = m.Groups[3].Value.Trim();
            string comment = m.Groups[4].Success ? m.Groups[4].Value.Trim().TrimStart('#').Trim() : string.Empty;

            if (seenIds.Add(id))
                rawEntries.Add((id, type, fileRel, comment));
        }

        result.Add(new Lf2rObjectAsset
        {
            Id = 1000,
            Type = 0,
            Name = "隨機主角 (id 0~29)",
            IsSpecialBuiltIn = true
        });
        result.Add(new Lf2rObjectAsset
        {
            Id = 3000,
            Type = 0,
            Name = "隨機雜兵 (Bandit / Hunter)",
            IsSpecialBuiltIn = true
        });

        var sheetService = new Lf2SpriteSheetService();
        try
        {
            foreach (var entry in rawEntries)
            {
                result.Add(LoadSingleObjectAsset(appRoot, entry.Id, entry.Type, entry.FilePath, entry.Comment, sheetService));
            }
        }
        finally
        {
            sheetService.ClearCache();
        }

        if (!seenIds.Contains(300))
        {
            result.Add(new Lf2rObjectAsset
            {
                Id = 300,
                Type = 5,
                Name = "人質 (依 act 決定)",
                IsSpecialBuiltIn = true
            });
        }

        return result;
    }

    private static Lf2rObjectAsset LoadSingleObjectAsset(
        string appRoot,
        int id,
        int type,
        string relDataFile,
        string fallbackComment,
        Lf2SpriteSheetService sheetService)
    {
        string fallbackName = !string.IsNullOrWhiteSpace(fallbackComment)
            ? fallbackComment
            : Path.GetFileName(relDataFile);

        string? fullDataPath = ResolveDataTxtPath(appRoot, relDataFile);
        if (fullDataPath == null)
        {
            return new Lf2rObjectAsset
            {
                Id = id,
                Type = type,
                Name = fallbackName,
                DataFilePath = relDataFile
            };
        }

        try
        {
            string text = File.ReadAllText(fullDataPath, Encoding.UTF8);
            var parsed = Lf2DataParser.Parse(text);

            string displayName = !string.IsNullOrWhiteSpace(parsed.Header.Name) &&
                                 !parsed.Header.Name.Equals("Unknown", StringComparison.OrdinalIgnoreCase)
                ? parsed.Header.Name
                : fallbackName;

            if (!string.IsNullOrWhiteSpace(fallbackComment) &&
                !displayName.Contains(fallbackComment, StringComparison.OrdinalIgnoreCase))
            {
                displayName = $"{displayName} ({fallbackComment})";
            }

            string? spriteRoot = ResolveSpriteRoot(appRoot, fullDataPath, parsed.Header, sheetService);

            byte[]? standingBytes = null;
            int standW = 0;
            int standH = 0;
            int cx = parsed.Header.DefaultCenterX;
            int cy = parsed.Header.DefaultCenterY;

            var frame0 = parsed.Frames.FirstOrDefault(f => f.Id == 0) ?? parsed.Frames.FirstOrDefault();
            if (frame0 != null && spriteRoot != null)
            {
                cx = frame0.CenterX;
                cy = frame0.CenterY;
                var crop = sheetService.CropFrame(parsed.Header, frame0.Pic, spriteRoot, out _);
                if (crop != null)
                {
                    standingBytes = crop.PngBytes;
                    standW = crop.LogicalWidth > 0 ? crop.LogicalWidth : (int)Math.Round(crop.PixelWidth / Math.Max(1.0, crop.Scale));
                    standH = crop.LogicalHeight > 0 ? crop.LogicalHeight : (int)Math.Round(crop.PixelHeight / Math.Max(1.0, crop.Scale));
                }
            }

            Dictionary<int, Lf2rSpriteFrameAsset>? variantFrames = null;
            if (id == 300 && spriteRoot != null)
            {
                int[] hostageActs = [0, 10, 20, 30, 40, 50, 60];
                variantFrames = new Dictionary<int, Lf2rSpriteFrameAsset>();
                foreach (int act in hostageActs)
                {
                    var hf = parsed.Frames.FirstOrDefault(f => f.Id == act);
                    if (hf == null) continue;
                    var hCrop = sheetService.CropFrame(parsed.Header, hf.Pic, spriteRoot, out _);
                    if (hCrop == null) continue;

                    int hw = hCrop.LogicalWidth > 0 ? hCrop.LogicalWidth : (int)Math.Round(hCrop.PixelWidth / Math.Max(1.0, hCrop.Scale));
                    int hh = hCrop.LogicalHeight > 0 ? hCrop.LogicalHeight : (int)Math.Round(hCrop.PixelHeight / Math.Max(1.0, hCrop.Scale));
                    variantFrames[act] = new Lf2rSpriteFrameAsset(hCrop.PngBytes, hw, hh, hf.CenterX, hf.CenterY);
                }
            }

            byte[]? portraitBytes = LoadPortraitBytes(text, spriteRoot) ?? standingBytes;

            return new Lf2rObjectAsset
            {
                Id = id,
                Type = type,
                Name = displayName,
                DataFilePath = relDataFile,
                PortraitPngBytes = portraitBytes,
                StandingPngBytes = standingBytes,
                StandingLogicalWidth = standW,
                StandingLogicalHeight = standH,
                CenterX = cx,
                CenterY = cy,
                VariantFramesByAct = variantFrames
            };
        }
        catch
        {
            return new Lf2rObjectAsset
            {
                Id = id,
                Type = type,
                Name = fallbackName,
                DataFilePath = relDataFile
            };
        }
    }

    private static byte[]? LoadPortraitBytes(string dataText, string? spriteRoot)
    {
        if (string.IsNullOrWhiteSpace(spriteRoot))
            return null;

        string? smallPath = ExtractBmpHeaderField(dataText, "small");
        string? headPath = ExtractBmpHeaderField(dataText, "head");
        string? chosen = !string.IsNullOrWhiteSpace(smallPath) ? smallPath : headPath;
        if (string.IsNullOrWhiteSpace(chosen))
            return null;

        string? resolved = Lf2SpriteSheetService.ResolveSheetFilePath(spriteRoot, chosen);
        if (resolved == null || !File.Exists(resolved))
            return null;

        try
        {
            if (Path.GetExtension(resolved).Equals(".png", StringComparison.OrdinalIgnoreCase))
                return File.ReadAllBytes(resolved);

            using var stream = File.OpenRead(resolved);
            using var bmp = SKBitmap.Decode(stream);
            return bmp != null ? SkiaImageHelper.EncodePng(bmp) : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? ExtractBmpHeaderField(string dataText, string fieldName)
    {
        using var reader = new StringReader(dataText);
        bool inBmp = false;
        while (reader.ReadLine() is string raw)
        {
            string t = raw.Trim();
            if (t.Equals("<bmp>", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("<bmp_begin>", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("<bmp", StringComparison.OrdinalIgnoreCase))
            {
                inBmp = true;
                continue;
            }

            if (t.Equals("bmp>", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("<bmp_end>", StringComparison.OrdinalIgnoreCase))
                break;

            if (!inBmp) continue;

            if (t.StartsWith(fieldName + ":", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith(fieldName + " ", StringComparison.OrdinalIgnoreCase))
            {
                string[] parts = t.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2)
                    return parts[1].Trim();
            }
        }

        return null;
    }

    private static string? ResolveSpriteRoot(
        string appRoot,
        string fullDataPath,
        Lf2BmpHeader header,
        Lf2SpriteSheetService sheetService)
    {
        if (header.Sheets.Count > 0)
        {
            string firstPath = header.Sheets[0].Path;
            string[] candidates =
            [
                Path.Combine(appRoot, "_res_pngs"),
                appRoot,
                Path.Combine(appRoot, "sprite"),
                Path.Combine(appRoot, "_res_sprite")
            ];

            foreach (string dir in candidates)
            {
                if (Lf2SpriteSheetService.ResolveSheetFilePath(dir, firstPath) != null)
                    return dir;
            }
        }

        string? detected = sheetService.TryAutoDetectRootDirectory(fullDataPath, header);
        if (detected != null)
            return detected;

        string resPngs = Path.Combine(appRoot, "_res_pngs");
        return Directory.Exists(resPngs) ? resPngs : appRoot;
    }

    private static string? ResolveDataTxtPath(string appRoot, string relPath)
    {
        string normalized = relPath.Trim()
            .Replace('/', Path.DirectorySeparatorChar)
            .Replace('\\', Path.DirectorySeparatorChar);

        string combined = Path.IsPathRooted(normalized) ? normalized : Path.Combine(appRoot, normalized);
        if (File.Exists(combined)) return combined;
        if (File.Exists(combined + ".txt")) return combined + ".txt";
        if (File.Exists(combined + ".dat")) return combined + ".dat";
        return null;
    }

    private static Lf2rStageDef ParseStageHeader(string rest)
    {
        var stage = new Lf2rStageDef();
        int hashIdx = rest.IndexOf('#');
        string left = hashIdx >= 0 ? rest[..hashIdx] : rest;
        if (hashIdx >= 0)
            stage.Comment = rest[(hashIdx + 1)..].Trim();

        var m = Regex.Match(left, @"\bid:\s*(-?\d+)", RegexOptions.IgnoreCase);
        if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
            stage.Id = id;

        return stage;
    }

    private static Lf2rPhaseDef ParsePhaseHeader(string rest)
    {
        var phase = new Lf2rPhaseDef();
        int hashIdx = rest.IndexOf('#');
        string left = hashIdx >= 0 ? rest[..hashIdx] : rest;
        if (hashIdx >= 0)
            phase.Comment = rest[(hashIdx + 1)..].Trim();

        var m = Regex.Match(left, @"\bbound:\s*(-?\d+)", RegexOptions.IgnoreCase);
        if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int bound))
            phase.Bound = bound;

        return phase;
    }

    private static Lf2rStageSpawn? ParseSpawnLine(string line)
    {
        var tokens = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
            return null;

        var sp = new Lf2rStageSpawn();
        var comments = new List<string>();
        bool hasId = false;

        int i = 0;
        while (i < tokens.Length)
        {
            string tok = tokens[i];

            if (tok.StartsWith('#'))
            {
                string tag = tok.TrimStart('#');
                if (!string.IsNullOrWhiteSpace(tag))
                    comments.Add(tag);
                i++;
                continue;
            }

            if (tok.Equals("<boss>", StringComparison.OrdinalIgnoreCase))
            {
                sp.Role = Lf2rSpawnRole.Boss;
                i++;
                continue;
            }

            if (tok.Equals("<soldier>", StringComparison.OrdinalIgnoreCase))
            {
                sp.Role = Lf2rSpawnRole.Soldier;
                i++;
                continue;
            }

            string lower = tok.ToLowerInvariant();
            if (SpawnKeywords.Contains(lower) && i + 1 < tokens.Length)
            {
                string val = tokens[i + 1];
                switch (lower)
                {
                    case "id:":
                        if (TryParseInt(val, out int id)) { sp.Id = id; hasId = true; }
                        break;
                    case "hp:":
                        if (TryParseInt(val, out int hp)) sp.Hp = hp;
                        break;
                    case "times:":
                        if (TryParseInt(val, out int times)) sp.Times = times;
                        break;
                    case "ratio:":
                        if (TryParseDouble(val, out double ratio)) sp.Ratio = ratio;
                        break;
                    case "x:":
                        if (TryParseInt(val, out int x)) sp.X = x;
                        break;
                    case "y:":
                        if (TryParseInt(val, out int y)) sp.Y = y;
                        break;
                    case "act:":
                        if (TryParseInt(val, out int act)) sp.Act = act;
                        break;
                    case "reserve:":
                        if (TryParseInt(val, out int res)) sp.Reserve = res;
                        break;
                    case "join:":
                        if (TryParseInt(val, out int join)) sp.Join = join;
                        break;
                    case "join_reserve:":
                        if (TryParseInt(val, out int jr)) sp.JoinReserve = jr;
                        break;
                }
                i += 2;
                continue;
            }

            if (comments.Count > 0)
                comments.Add(tok);
            i++;
        }

        if (!hasId)
            return null;

        sp.Comment = string.Join(" ", comments);
        return sp;
    }

    private static string SerializeSpawnLine(Lf2rStageSpawn sp)
    {
        var parts = new List<string> { $"id: {sp.Id}" };

        if (sp.Hp.HasValue) parts.Add($"hp: {sp.Hp.Value}");
        if (sp.Act.HasValue) parts.Add($"act: {sp.Act.Value}");
        if (sp.X.HasValue) parts.Add($"x: {sp.X.Value}");
        if (sp.Y.HasValue) parts.Add($"y: {sp.Y.Value}");
        if (sp.Reserve.HasValue) parts.Add($"reserve: {sp.Reserve.Value}");
        if (sp.Times.HasValue) parts.Add($"times: {sp.Times.Value}");
        if (sp.Ratio.HasValue) parts.Add($"ratio: {sp.Ratio.Value.ToString("0.###", CultureInfo.InvariantCulture)}");
        if (sp.Join.HasValue) parts.Add($"join: {sp.Join.Value}");
        if (sp.JoinReserve.HasValue) parts.Add($"join_reserve: {sp.JoinReserve.Value}");

        if (sp.Role == Lf2rSpawnRole.Boss) parts.Add("<boss>");
        else if (sp.Role == Lf2rSpawnRole.Soldier) parts.Add("<soldier>");

        if (!string.IsNullOrWhiteSpace(sp.Comment))
            parts.Add($"#{sp.Comment.TrimStart('#').Trim()}");

        return string.Join("  ", parts);
    }

    private static bool TryParseInt(string s, out int val)
        => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out val);

    private static bool TryParseDouble(string s, out double val)
        => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out val);
}