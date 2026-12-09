using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Lf2ModKit.Core.CharacterEditor;
using Lf2ModKit.Core.FrameEditing;
using Lf2ModKit.Core.FrameInspector;

namespace Lf2ModKit.Core.BallEditor;

public enum BallActionPreset
{
    FlyingLoop,
    BurstDisappear,
    StationaryLoop
}

public sealed record Lf2ObjectCatalogEntry(
    int Id,
    int Type,
    string FileToken,
    string? ResolvedTxtPath
);

public sealed class BallCatalogService
{
    private static readonly Regex IdTokenRegex = new(@"\bid:?\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex TypeTokenRegex = new(@"\btype:?\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex FileTokenRegex = new(@"\bfile:?\s*(\S+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly Lf2SpriteSheetService _spriteService = new();

    public void ClearCache() => _spriteService.ClearCache();

    public static string? FindGameRootDirectory(string? txtPath, string? spriteRootDir)
    {
        if (!string.IsNullOrWhiteSpace(txtPath))
        {
            string? dir = Path.GetDirectoryName(txtPath);
            for (int i = 0; i < 4 && !string.IsNullOrEmpty(dir); i++)
            {
                string folderName = Path.GetFileName(dir);
                if (folderName.Equals("_res_data", StringComparison.OrdinalIgnoreCase) ||
                    folderName.Equals("data", StringComparison.OrdinalIgnoreCase))
                {
                    string? parent = Path.GetDirectoryName(dir);
                    if (!string.IsNullOrEmpty(parent)) return parent;
                }

                if (Directory.Exists(Path.Combine(dir, "_res_data")) ||
                    Directory.Exists(Path.Combine(dir, "_res_pngs")) ||
                    Directory.Exists(Path.Combine(dir, "mp3")) ||
                    File.Exists(Path.Combine(dir, "_data.txt")) ||
                    File.Exists(Path.Combine(dir, "data.txt")))
                {
                    return dir;
                }

                dir = Path.GetDirectoryName(dir);
            }

            return Path.GetDirectoryName(txtPath);
        }

        if (!string.IsNullOrWhiteSpace(spriteRootDir))
        {
            string folderName = Path.GetFileName(spriteRootDir);
            if (folderName.Equals("_res_pngs", StringComparison.OrdinalIgnoreCase) ||
                folderName.Equals("sprite", StringComparison.OrdinalIgnoreCase))
            {
                return Path.GetDirectoryName(spriteRootDir);
            }
            return spriteRootDir;
        }

        return null;
    }

    public static string? FindDataManifestFile(string? referencePath)
    {
        if (string.IsNullOrWhiteSpace(referencePath)) return null;

        string? startDir = File.Exists(referencePath)
            ? Path.GetDirectoryName(referencePath)
            : (Directory.Exists(referencePath) ? referencePath : null);

        string? cur = startDir;
        for (int depth = 0; depth < 3 && !string.IsNullOrEmpty(cur); depth++)
        {
            string resDataManifest = Path.Combine(cur, "_res_data", "_data.txt");
            if (File.Exists(resDataManifest)) return resDataManifest;

            string underscore = Path.Combine(cur, "_data.txt");
            if (File.Exists(underscore)) return underscore;

            string dataManifest = Path.Combine(cur, "data", "data.txt");
            if (File.Exists(dataManifest)) return dataManifest;

            string plain = Path.Combine(cur, "data.txt");
            if (File.Exists(plain)) return plain;

            cur = Path.GetDirectoryName(cur);
        }

        return null;
    }

    public static IReadOnlyList<Lf2ObjectCatalogEntry> LoadObjectCatalog(string manifestPath)
    {
        if (string.IsNullOrWhiteSpace(manifestPath) || !File.Exists(manifestPath))
            return Array.Empty<Lf2ObjectCatalogEntry>();

        string manifestDir = Path.GetDirectoryName(manifestPath) ?? string.Empty;
        string? gameRoot = FindGameRootDirectory(manifestPath, null);

        string text = File.ReadAllText(manifestPath, Encoding.UTF8);
        string[] lines = text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');

        var entries = new List<Lf2ObjectCatalogEntry>();
        int? curId = null;
        int? curType = null;
        string? curFile = null;

        void TryCommitCurrent()
        {
            if (curId.HasValue && curType.HasValue && !string.IsNullOrWhiteSpace(curFile))
            {
                string? resolved = ResolveManifestAssetPath(manifestDir, gameRoot, curFile);
                entries.Add(new Lf2ObjectCatalogEntry(curId.Value, curType.Value, curFile, resolved));
            }
            curId = null;
            curType = null;
            curFile = null;
        }

        foreach (string raw in lines)
        {
            string noComment = StripInlineComment(raw).Trim();
            if (string.IsNullOrEmpty(noComment)) continue;

            if (noComment.Equals("<object>", StringComparison.OrdinalIgnoreCase) ||
                noComment.Equals("<object", StringComparison.OrdinalIgnoreCase))
            {
                curId = null;
                curType = null;
                curFile = null;
                continue;
            }

            if (noComment.Equals("<object_end>", StringComparison.OrdinalIgnoreCase) ||
                noComment.Equals("object>", StringComparison.OrdinalIgnoreCase))
            {
                TryCommitCurrent();
                continue;
            }

            Match im = IdTokenRegex.Match(noComment);
            if (im.Success && int.TryParse(im.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idVal))
                curId = idVal;

            Match tm = TypeTokenRegex.Match(noComment);
            if (tm.Success && int.TryParse(tm.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int typeVal))
                curType = typeVal;

            Match fm = FileTokenRegex.Match(noComment);
            if (fm.Success)
                curFile = fm.Groups[1].Value.TrimEnd('>');

            if (im.Success && tm.Success && fm.Success)
            {
                TryCommitCurrent();
            }
        }

        return entries;
    }

    public static bool TryResolveObjectIdForTxt(
        IReadOnlyList<Lf2ObjectCatalogEntry> catalog,
        string? txtPath,
        out int oid)
    {
        oid = 0;
        if (string.IsNullOrWhiteSpace(txtPath) || catalog.Count == 0)
            return false;

        string fullTarget = Path.GetFullPath(txtPath);
        foreach (Lf2ObjectCatalogEntry entry in catalog)
        {
            if (string.IsNullOrEmpty(entry.ResolvedTxtPath)) continue;
            if (string.Equals(Path.GetFullPath(entry.ResolvedTxtPath), fullTarget, StringComparison.OrdinalIgnoreCase))
            {
                oid = entry.Id;
                return true;
            }
        }

        string stem = Path.GetFileNameWithoutExtension(txtPath);
        foreach (Lf2ObjectCatalogEntry entry in catalog)
        {
            string entryStem = Path.GetFileNameWithoutExtension(entry.FileToken);
            if (string.Equals(entryStem, stem, StringComparison.OrdinalIgnoreCase))
            {
                oid = entry.Id;
                return true;
            }
        }

        return false;
    }

    public static string? ResolveSoundInitialDirectory(string? loadedTxtPath, string? spriteRootDir, string? currentSoundValue)
    {
        string? gameRoot = FindGameRootDirectory(loadedTxtPath, spriteRootDir);
        string? txtDir = !string.IsNullOrWhiteSpace(loadedTxtPath) ? Path.GetDirectoryName(loadedTxtPath) : null;

        if (!string.IsNullOrWhiteSpace(currentSoundValue) && !string.IsNullOrWhiteSpace(gameRoot))
        {
            string rel = currentSoundValue.Trim().Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            string tryDir = Path.GetDirectoryName(Path.Combine(gameRoot, rel)) ?? gameRoot;
            if (Directory.Exists(tryDir)) return tryDir;
        }

        if (!string.IsNullOrWhiteSpace(gameRoot))
        {
            foreach (string sub in new[] { "mp3", "sound", "data", "_res_mp3" })
            {
                string candidate = Path.Combine(gameRoot, sub);
                if (Directory.Exists(candidate)) return candidate;
            }
            if (Directory.Exists(gameRoot)) return gameRoot;
        }

        return txtDir ?? spriteRootDir;
    }

    public static string FormatSoundPathForDocument(
        string selectedFile,
        string? loadedTxtPath,
        string? spriteRootDir,
        Lf2DataFormat format)
    {
        string? gameRoot = FindGameRootDirectory(loadedTxtPath, spriteRootDir);
        bool isRemastered = format == Lf2DataFormat.Remastered;

        if (!string.IsNullOrWhiteSpace(gameRoot))
        {
            string rel = Path.GetRelativePath(gameRoot, selectedFile);
            if (!rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel))
            {
                if (isRemastered)
                {
                    string unixRel = rel.Replace('\\', '/');
                    if (unixRel.StartsWith("mp3/", StringComparison.OrdinalIgnoreCase))
                    {
                        return (Path.ChangeExtension(unixRel, null) ?? unixRel).Replace('\\', '/');
                    }
                    return unixRel;
                }

                return rel.Replace('/', '\\');
            }
        }

        return Path.GetFileName(selectedFile);
    }

    public OverlaySpritePlacement? BuildReferencePlacement(
        Lf2Frame ballFrame,
        double ballDrawScale,
        ExternalOverlayAsset refAsset,
        Lf2Frame refFrame,
        int? preferredBallOid,
        double manualOffsetX,
        double manualOffsetY,
        out string? warningMessage)
    {
        warningMessage = null;
        CroppedSpriteResult? crop = _spriteService.CropFrame(
            refAsset.Document.Header,
            refFrame.Pic,
            refAsset.SpriteRootDir,
            out string? cropError);

        if (crop == null)
        {
            warningMessage = $"參考底圖 f{refFrame.Id} 無法裁圖：{cropError}";
            return null;
        }

        Lf2Point? matchingOp = null;
        if (preferredBallOid.HasValue)
        {
            matchingOp = refFrame.Points.FirstOrDefault(p =>
                string.Equals(p.Tag, "o", StringComparison.OrdinalIgnoreCase) &&
                p.SubValue == preferredBallOid.Value);
        }
        matchingOp ??= refFrame.Points.FirstOrDefault(p =>
            string.Equals(p.Tag, "o", StringComparison.OrdinalIgnoreCase));

        double anchorOnRefX = matchingOp?.X ?? refFrame.CenterX;
        double anchorOnRefY = matchingOp?.Y ?? refFrame.CenterY;

        double safeScale = Math.Max(0.1, ballDrawScale);
        double refSrcScale = Math.Max(0.1, crop.Scale);
        double logicalW = crop.PixelWidth / refSrcScale;
        double logicalH = crop.PixelHeight / refSrcScale;

        double stageLeft = (ballFrame.CenterX - anchorOnRefX + manualOffsetX) * safeScale;
        double stageTop = (ballFrame.CenterY - anchorOnRefY + manualOffsetY) * safeScale;

        return new OverlaySpritePlacement(
            TargetFrameId: refFrame.Id,
            PngBytes: crop.PngBytes,
            PixelWidth: crop.PixelWidth,
            PixelHeight: crop.PixelHeight,
            SourceScale: refSrcScale,
            SourcePivotX: anchorOnRefX,
            SourcePivotY: anchorOnRefY,
            AnchorX: ballFrame.CenterX,
            AnchorY: ballFrame.CenterY,
            ZOrder: -1,
            FlipHorizontal: false,
            StageLeft: stageLeft,
            StageTop: stageTop,
            StageWidth: logicalW * safeScale,
            StageHeight: logicalH * safeScale,
            Summary: $"{refAsset.DisplayName} f{refFrame.Id}"
        );
    }

    public static int FindNextAvailableBlockStartId(Lf2ParsedDocument doc, int minStartId = 50)
    {
        var used = new HashSet<int>(doc.Frames.Select(f => f.Id));
        int candidate = Math.Max(50, ((minStartId + 9) / 10) * 10);
        while (candidate < 950)
        {
            bool clear = true;
            for (int k = 0; k < 5; k++)
            {
                if (used.Contains(candidate + k))
                {
                    clear = false;
                    break;
                }
            }
            if (clear) return candidate;
            candidate += 10;
        }

        int fallback = doc.Frames.Count > 0 ? doc.Frames.Max(f => f.Id) + 1 : 50;
        while (used.Contains(fallback)) fallback++;
        return fallback;
    }

    public static IReadOnlyList<FrameClipboardItem> BuildNewActionClipboardItems(
        Lf2ParsedDocument doc,
        int startId,
        string rawActionName,
        int frameCount,
        BallActionPreset preset)
    {
        int count = Math.Clamp(frameCount, 1, 32);
        string safeName = string.IsNullOrWhiteSpace(rawActionName)
            ? "custom_move"
            : string.Join('_', rawActionName.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        int defaultPic = doc.Header.Sheets.Count > 0 ? doc.Header.Sheets[0].StartPic : 0;
        var usedIds = new HashSet<int>(doc.Frames.Select(f => f.Id));
        var items = new List<FrameClipboardItem>(count);

        int curId = startId;
        var assignedIds = new List<int>(count);
        for (int i = 0; i < count; i++)
        {
            while (usedIds.Contains(curId)) curId++;
            usedIds.Add(curId);
            assignedIds.Add(curId++);
        }

        for (int i = 0; i < count; i++)
        {
            int id = assignedIds[i];
            string frameName = i == 0 ? safeName : "-";
            bool isLast = i == count - 1;

            int nextId = preset switch
            {
                BallActionPreset.BurstDisappear => isLast ? 1000 : assignedIds[i + 1],
                _ => isLast ? assignedIds[0] : assignedIds[i + 1]
            };

            int state = preset switch
            {
                BallActionPreset.FlyingLoop => 3000,
                BallActionPreset.BurstDisappear => 18,
                _ => 15
            };

            int dvx = preset == BallActionPreset.FlyingLoop ? 10 : 0;
            int vrest = preset == BallActionPreset.BurstDisappear ? 300 : (preset == BallActionPreset.StationaryLoop ? 20 : 10);

            var lines = new List<string>();
            if (doc.Format == Lf2DataFormat.Remastered)
            {
                lines.Add($"<f {id} {frameName}");
                string dvxPart = dvx != 0 ? $" dvx {dvx}" : string.Empty;
                lines.Add($"   pic {defaultPic} state {state} wait 2 next {nextId}{dvxPart}");
                lines.Add($"   <i kind 0 x 10 y 10 w 40 h 40 dvx 7 fall 20 vrest {vrest} bdefend 16 injury 30 i>");
                if (preset == BallActionPreset.FlyingLoop)
                {
                    lines.Add("   <b kind 0 x 10 y 10 w 40 h 40 b>");
                }
                lines.Add("f>");
            }
            else
            {
                lines.Add($"<frame> {id} {frameName}");
                string dvxPart = dvx != 0 ? $"  dvx: {dvx}" : string.Empty;
                lines.Add($"   pic: {defaultPic}  state: {state}  wait: 2  next: {nextId}{dvxPart}  centerx: {doc.Header.DefaultCenterX}  centery: {doc.Header.DefaultCenterY}");
                lines.Add("   itr:");
                lines.Add($"      kind: 0  x: 10  y: 10  w: 40  h: 40  dvx: 7  fall: 20  vrest: {vrest}  bdefend: 16  injury: 30");
                lines.Add("   itr_end:");
                if (preset == BallActionPreset.FlyingLoop)
                {
                    lines.Add("   bdy:");
                    lines.Add("      kind: 0  x: 10  y: 10  w: 40  h: 40");
                    lines.Add("   bdy_end:");
                }
                lines.Add("<frame_end>");
            }

            items.Add(new FrameClipboardItem(id, frameName, nextId, lines));
        }

        return items;
    }

    public static string GetBallStateTag(int state) => state switch
    {
        3000 => "飛",
        3001 => "中",
        3002 => "傷",
        3003 => "彈",
        3004 => "消",
        3005 => "控",
        3006 => "穿",
        15 => "特",
        18 => "固",
        13 => "終",
        _ => string.Empty
    };

    public static string DescribeFrameState(int state) => state switch
    {
        3000 => "3000: 飛行攻擊",
        3001 => "3001: 命中敵人",
        3002 => "3002: 被擊／擋下",
        3003 => "3003: 反彈互動",
        3004 => "3004: 消散階段",
        3005 => "3005: 追蹤／生成控制",
        3006 => "3006: 穿透飛行",
        18 => "18: 固定／無視地形",
        15 => "15: 特殊多段判定",
        13 => "13: 過渡／即將銷毀",
        _ => $"state: {state}"
    };

    public static string DescribeItrKind(int kind) => kind switch
    {
        0 => "0: 一般攻擊",
        14 => "14: 冰柱／凍結",
        15 => "15: 龍捲風吸捲",
        16 => "16: 龍捲風爆發",
        _ => $"kind: {kind}"
    };

    private static string StripInlineComment(string line)
    {
        int hashIdx = line.IndexOf('#');
        int slashIdx = line.IndexOf("//", StringComparison.Ordinal);
        int cut = -1;
        if (hashIdx >= 0 && slashIdx >= 0) cut = Math.Min(hashIdx, slashIdx);
        else if (hashIdx >= 0) cut = hashIdx;
        else if (slashIdx >= 0) cut = slashIdx;
        return cut >= 0 ? line[..cut] : line;
    }

    private static string? ResolveManifestAssetPath(string manifestDir, string? gameRoot, string rawRelPath)
    {
        string rel = rawRelPath.Trim().Replace('\\', '/').TrimStart('/');
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(gameRoot)) roots.Add(gameRoot);
        if (!string.IsNullOrWhiteSpace(manifestDir) &&
            !roots.Contains(manifestDir, StringComparer.OrdinalIgnoreCase))
        {
            roots.Add(manifestDir);
        }

        var candidates = new List<string> { rel };
        if (rel.StartsWith("_res_data/", StringComparison.OrdinalIgnoreCase))
            candidates.Add(rel[10..]);
        else if (rel.StartsWith("data/", StringComparison.OrdinalIgnoreCase))
            candidates.Add(rel[5..]);

        foreach (string root in roots)
        {
            foreach (string c in candidates)
            {
                string full = Path.Combine(root, c.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(full)) return full;

                string dir = Path.GetDirectoryName(full) ?? root;
                string stem = Path.GetFileNameWithoutExtension(full);

                string txtCandidate = Path.Combine(dir, stem + ".txt");
                if (File.Exists(txtCandidate)) return txtCandidate;

                string remasterCandidate = Path.Combine(dir, stem + "-r.txt");
                if (File.Exists(remasterCandidate)) return remasterCandidate;
            }
        }

        return null;
    }
}