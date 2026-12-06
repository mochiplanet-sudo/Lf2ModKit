using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Lf2ModKit.Core.FrameInspector;

namespace Lf2ModKit.Core.CharacterEditor;

public enum WeaponCategory
{
    Auto,
    Light,
    Heavy,
    Drink
}

public sealed record ExternalOverlayAsset(
    string TxtPath,
    string? SpriteRootDir,
    Lf2ParsedDocument Document,
    IReadOnlyDictionary<int, Lf2Frame> FramesById,
    WeaponCategory DetectedCategory = WeaponCategory.Light
)
{
    public string DisplayName => Document.Header.Name;
    public string FileName => Path.GetFileName(TxtPath);
    public string? FirstSheetPath => Document.Header.Sheets.Count > 0 ? Document.Header.Sheets[0].Path : null;

    public bool TryGetFrame(int frameId, out Lf2Frame? frame) =>
        FramesById.TryGetValue(frameId, out frame);
}

public sealed record WeaponCatalogItem(
    string Id,
    string Name,
    string TxtPath,
    string? SpriteRootDir,
    WeaponCategory Category,
    int? DataType,
    byte[]? ThumbnailPngBytes
);

public sealed record OverlaySpritePlacement(
    int TargetFrameId,
    byte[] PngBytes,
    int PixelWidth,
    int PixelHeight,
    double SourceScale,
    double SourcePivotX,
    double SourcePivotY,
    double AnchorX,
    double AnchorY,
    int ZOrder,
    bool FlipHorizontal,
    double StageLeft,
    double StageTop,
    double StageWidth,
    double StageHeight,
    string Summary
);

public sealed class ExternalOverlayAssetService
{
    private static readonly Regex IdTokenRegex = new(@"\bid:?\s*(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex TypeTokenRegex = new(@"\btype:?\s*(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex FileTokenRegex = new(@"\bfile:?\s*(\S+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex TrailingDigitsRegex = new(
        @"^(.*?)(\d+)$",
        RegexOptions.Compiled);

    private readonly Lf2SpriteSheetService _spriteService = new();

    public void ClearCache() => _spriteService.ClearCache();

    public static string GetCategoryDisplayName(WeaponCategory category) => category switch
    {
        WeaponCategory.Light => "輕型",
        WeaponCategory.Heavy => "重物",
        WeaponCategory.Drink => "飲品",
        _ => "自動"
    };

    public ExternalOverlayAsset? LoadAsset(
        string txtPath,
        string? preferredSpriteRoot,
        out string? errorMessage,
        int? dataTypeHint = null)
    {
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(txtPath) || !File.Exists(txtPath))
        {
            errorMessage = "找不到指定的外部 .txt 檔案。";
            return null;
        }

        try
        {
            string rawText = File.ReadAllText(txtPath, Encoding.UTF8);
            Lf2ParsedDocument doc = Lf2DataParser.Parse(rawText);

            if (doc.Frames.Count == 0)
            {
                errorMessage = $"外部檔案未解析到任何影格：{Path.GetFileName(txtPath)}";
                return null;
            }

            bool keepPreferredRoot = !string.IsNullOrWhiteSpace(preferredSpriteRoot)
                && doc.Header.Sheets.Count > 0
                && Lf2SpriteSheetService.ResolveSheetFilePath(preferredSpriteRoot, doc.Header.Sheets[0].Path) != null;

            string? resolvedRoot = keepPreferredRoot
                ? preferredSpriteRoot
                : _spriteService.TryAutoDetectRootDirectory(txtPath, doc.Header);

            var byId = new Dictionary<int, Lf2Frame>(doc.Frames.Count);
            foreach (Lf2Frame frame in doc.Frames)
            {
                byId.TryAdd(frame.Id, frame);
            }

            WeaponCategory category = ClassifyWeapon(txtPath, doc, dataTypeHint);
            return new ExternalOverlayAsset(txtPath, resolvedRoot, doc, byId, category);
        }
        catch (Exception ex)
        {
            errorMessage = $"讀取外部 .txt 失敗：{ex.Message}";
            return null;
        }
    }

    public string? TryFindNearbyWeaponFolder(string characterTxtPath)
    {
        if (string.IsNullOrWhiteSpace(characterTxtPath)) return null;

        string? dir = Path.GetDirectoryName(characterTxtPath);
        for (int depth = 0; depth < 3 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (File.Exists(Path.Combine(dir, "_data.txt")) ||
                File.Exists(Path.Combine(dir, "data.txt")) ||
                Directory.EnumerateFiles(dir, "weapon*.txt", SearchOption.TopDirectoryOnly).Any())
            {
                return dir;
            }
            dir = Path.GetDirectoryName(dir);
        }

        return null;
    }

    public IReadOnlyList<WeaponCatalogItem> ScanWeaponCatalog(
        string folderOrDataTxtPath,
        string? preferredSpriteRoot)
    {
        if (string.IsNullOrWhiteSpace(folderOrDataTxtPath))
            return Array.Empty<WeaponCatalogItem>();

        string? baseDir = File.Exists(folderOrDataTxtPath)
            ? Path.GetDirectoryName(folderOrDataTxtPath)
            : (Directory.Exists(folderOrDataTxtPath) ? folderOrDataTxtPath : null);

        if (string.IsNullOrEmpty(baseDir) || !Directory.Exists(baseDir))
            return Array.Empty<WeaponCatalogItem>();

        var discovered = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);
        var orderedPaths = new List<string>();

        string? dataFile = File.Exists(folderOrDataTxtPath)
            ? folderOrDataTxtPath
            : FindDataManifestFile(baseDir);

        if (dataFile != null && File.Exists(dataFile))
        {
            string dataDir = Path.GetDirectoryName(dataFile) ?? baseDir;
            foreach (var (typeId, resolvedPath) in ParseWeaponEntriesFromManifest(dataFile, dataDir, baseDir))
            {
                if (discovered.TryAdd(resolvedPath, typeId))
                {
                    orderedPaths.Add(resolvedPath);
                }
            }
        }

        foreach (string file in Directory.EnumerateFiles(baseDir, "weapon*.txt", SearchOption.TopDirectoryOnly)
                     .OrderBy(GetNaturalSortKey, StringComparer.OrdinalIgnoreCase))
        {
            if (discovered.TryAdd(file, null))
            {
                orderedPaths.Add(file);
            }
        }

        if (orderedPaths.Count == 0)
        {
            foreach (string file in Directory.EnumerateFiles(baseDir, "*.txt", SearchOption.TopDirectoryOnly)
                         .OrderBy(GetNaturalSortKey, StringComparer.OrdinalIgnoreCase))
            {
                string name = Path.GetFileName(file);
                if (name.Equals("data.txt", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("_data.txt", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("stage", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("bg", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (discovered.TryAdd(file, null))
                {
                    orderedPaths.Add(file);
                }
            }
        }

        var catalog = new List<WeaponCatalogItem>(orderedPaths.Count);
        foreach (string path in orderedPaths)
        {
            int? typeHint = discovered[path];
            ExternalOverlayAsset? asset = LoadAsset(path, preferredSpriteRoot, out _, typeHint);
            if (asset == null) continue;

            if (!typeHint.HasValue &&
                !Path.GetFileName(path).StartsWith("weapon", StringComparison.OrdinalIgnoreCase) &&
                !asset.Document.Frames.Any(f => f.State is (>= 1000 and <= 2999)))
            {
                continue;
            }

            byte[]? thumb = ExtractThumbnailBytes(asset);
            string idStem = Path.GetFileNameWithoutExtension(path);
            string displayName = string.IsNullOrWhiteSpace(asset.DisplayName) || asset.DisplayName == "Unknown"
                ? idStem
                : asset.DisplayName;

            catalog.Add(new WeaponCatalogItem(
                Id: idStem,
                Name: displayName,
                TxtPath: path,
                SpriteRootDir: asset.SpriteRootDir,
                Category: asset.DetectedCategory,
                DataType: typeHint,
                ThumbnailPngBytes: thumb
            ));
        }

        return catalog;
    }

    public byte[]? ExtractThumbnailBytes(ExternalOverlayAsset asset)
    {
        if (asset.Document.Frames.Count == 0) return null;

        IEnumerable<int> BuildCandidatePics()
        {
            int[] priorityFrameIds = [60, 20, 30, 31, 10, 0, 1];
            foreach (int fid in priorityFrameIds)
            {
                if (asset.FramesById.TryGetValue(fid, out Lf2Frame? pf))
                    yield return pf.Pic;
            }

            foreach (Lf2Frame f in asset.Document.Frames)
            {
                yield return f.Pic;
            }

            foreach (Lf2SpriteSheetDef sheet in asset.Document.Header.Sheets)
            {
                for (int p = sheet.StartPic; p <= Math.Min(sheet.EndPic, sheet.StartPic + 12); p++)
                    yield return p;
            }
        }

        return _spriteService.CropFirstNonEmptyFrame(
            asset.Document.Header,
            BuildCandidatePics(),
            asset.SpriteRootDir)?.PngBytes;
    }

    public static bool IsWeaponCompatibleWithFrame(
        WeaponCategory category,
        Lf2Frame charFrame,
        out string? skipReason)
    {
        skipReason = null;
        if (category == WeaponCategory.Auto) return true;

        string actionName = charFrame.DisplayName ?? string.Empty;

        bool isHeavyAction =
            actionName.Contains("heavy_", StringComparison.OrdinalIgnoreCase) ||
            charFrame.Id is (>= 12 and <= 19) or 50 or 51;

        if (isHeavyAction)
        {
            if (category == WeaponCategory.Heavy) return true;
            skipReason = $"目前為抬重物動作 ({actionName})，已自動隱藏非重物道具";
            return false;
        }

        bool isDrinkAction =
            actionName.Contains("drink", StringComparison.OrdinalIgnoreCase) ||
            charFrame.State == 17 ||
            charFrame.Id is >= 53 and <= 58;

        if (isDrinkAction)
        {
            if (category == WeaponCategory.Drink) return true;
            skipReason = $"目前為喝東西動作 ({actionName})，僅顯示飲品類道具";
            return false;
        }

        if (category == WeaponCategory.Heavy)
        {
            skipReason = $"目前為一般持武動作 ({actionName})，已自動隱藏重物道具";
            return false;
        }

        bool isWeaponSwingAttack =
            actionName.Contains("weapon_atck", StringComparison.OrdinalIgnoreCase) ||
            charFrame.Id is >= 20 and <= 43;

        if (isWeaponSwingAttack && category == WeaponCategory.Drink)
        {
            skipReason = $"目前為武器揮砍動作 ({actionName})，已自動隱藏飲品道具";
            return false;
        }

        return true;
    }

    private static string GetNaturalSortKey(string filePath)
    {
        string stem = Path.GetFileNameWithoutExtension(filePath);
        Match m = TrailingDigitsRegex.Match(stem);
        if (m.Success && int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int num))
        {
            return $"{m.Groups[1].Value}{num:D6}";
        }
        return stem;
    }

    private static string? FindDataManifestFile(string dir)
    {
        string? cur = dir;
        for (int depth = 0; depth < 2 && !string.IsNullOrEmpty(cur); depth++)
        {
            string underscore = Path.Combine(cur, "_data.txt");
            if (File.Exists(underscore)) return underscore;

            string plain = Path.Combine(cur, "data.txt");
            if (File.Exists(plain)) return plain;

            cur = Path.GetDirectoryName(cur);
        }
        return null;
    }

    private static IEnumerable<(int TypeId, string ResolvedPath)> ParseWeaponEntriesFromManifest(
        string manifestPath,
        string manifestDir,
        string fallbackDir)
    {
        string text = File.ReadAllText(manifestPath, Encoding.UTF8);
        string[] lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');

        int? curType = null;
        string? curFile = null;

        foreach (string raw in lines)
        {
            string t = raw.Trim();
            if (string.IsNullOrEmpty(t) || t.StartsWith("//", StringComparison.Ordinal))
                continue;

            if (t.StartsWith("<object_end>", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("object>", StringComparison.OrdinalIgnoreCase))
            {
                if (curType is (1 or 2 or 4 or 6) && !string.IsNullOrEmpty(curFile))
                {
                    string? resolved = ResolveManifestAssetPath(manifestDir, fallbackDir, curFile);
                    if (resolved != null) yield return (curType.Value, resolved);
                }
                curType = null;
                curFile = null;
                continue;
            }

            if (t.Equals("<object>", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("<object", StringComparison.OrdinalIgnoreCase))
            {
                curType = null;
                curFile = null;
                continue;
            }

            // 支援單行同時出現 id / type / file 或跨行拆寫
            Match tm = TypeTokenRegex.Match(t);
            if (tm.Success && int.TryParse(tm.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedType))
            {
                curType = parsedType;
            }

            Match fm = FileTokenRegex.Match(t);
            if (fm.Success)
            {
                curFile = fm.Groups[1].Value.TrimEnd('>');
            }

            if (IdTokenRegex.IsMatch(t) && tm.Success && fm.Success && curType is (1 or 2 or 4 or 6) && !string.IsNullOrEmpty(curFile))
            {
                string? resolved = ResolveManifestAssetPath(manifestDir, fallbackDir, curFile);
                if (resolved != null) yield return (curType.Value, resolved);
                curType = null;
                curFile = null;
            }
        }
    }

    private static string? ResolveManifestAssetPath(string manifestDir, string fallbackDir, string rawRelPath)
    {
        string rel = rawRelPath.Trim().Replace('\\', '/').TrimStart('/');
        var candidates = new List<string> { rel };
        if (rel.StartsWith("data/", StringComparison.OrdinalIgnoreCase))
        {
            candidates.Add(rel[5..]);
        }

        string[] roots = string.Equals(manifestDir, fallbackDir, StringComparison.OrdinalIgnoreCase)
            ? [manifestDir]
            : [manifestDir, fallbackDir];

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

    private static WeaponCategory ClassifyWeapon(string txtPath, Lf2ParsedDocument doc, int? dataTypeHint)
    {
        if (dataTypeHint.HasValue)
        {
            return dataTypeHint.Value switch
            {
                2 => WeaponCategory.Heavy,
                6 => WeaponCategory.Drink,
                _ => WeaponCategory.Light
            };
        }

        bool hasHeavyState = doc.Frames.Any(f => f.State == 2004 || f.State == 2000 || f.State == 2001);
        if (hasHeavyState)
            return WeaponCategory.Heavy;

        string stem = Path.GetFileNameWithoutExtension(txtPath);
        string headerName = doc.Header.Name ?? string.Empty;

        if (IsDrinkName(stem) || IsDrinkName(headerName))
            return WeaponCategory.Drink;

        if (IsHeavyName(stem) || IsHeavyName(headerName))
            return WeaponCategory.Heavy;

        return WeaponCategory.Light;
    }

    private static bool IsDrinkName(string s) =>
        s.Contains("milk", StringComparison.OrdinalIgnoreCase) ||
        s.Contains("beer", StringComparison.OrdinalIgnoreCase) ||
        s.Contains("drink", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("weapon6", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("weapon6-r", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("weapon8", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("weapon8-r", StringComparison.OrdinalIgnoreCase);

    private static bool IsHeavyName(string s) =>
        s.Equals("weapon1", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("weapon1-r", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("weapon3", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("weapon3-r", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("weapon10", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("weapon10-r", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("weapon11", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("weapon11-r", StringComparison.OrdinalIgnoreCase);

    public OverlaySpritePlacement? ResolveWeaponPlacement(
        ExternalOverlayAsset asset,
        Lf2Point wpoint,
        double hostDrawScale,
        out string? warningMessage)
    {
        int? weaponAct = wpoint.Weaponact ?? wpoint.SubValue;
        if (!weaponAct.HasValue)
        {
            warningMessage = "目前影格的 wpoint 未設定 weaponact 編號";
            return null;
        }

        if (!asset.TryGetFrame(weaponAct.Value, out Lf2Frame? targetFrame) || targetFrame == null)
        {
            warningMessage = $"{asset.FileName} 找不到對應影格 f{weaponAct.Value}";
            return null;
        }

        Lf2Point? weaponHoldPoint =
            targetFrame.Points.FirstOrDefault(p => string.Equals(p.Tag, "w", StringComparison.OrdinalIgnoreCase) && p.Kind == 2)
            ?? targetFrame.Points.FirstOrDefault(p => string.Equals(p.Tag, "w", StringComparison.OrdinalIgnoreCase));

        int cover = wpoint.Cover ?? 0;
        int zOrder = cover != 0 ? -1 : 1;

        return ResolveFramePlacement(
            asset: asset,
            targetFrameId: weaponAct.Value,
            anchorX: wpoint.X,
            anchorY: wpoint.Y,
            zOrder: zOrder,
            flipHorizontal: false,
            hostDrawScale: hostDrawScale,
            warningMessage: out warningMessage,
            sourceOffsetX: weaponHoldPoint?.X,
            sourceOffsetY: weaponHoldPoint?.Y
        );
    }

    public OverlaySpritePlacement? ResolveFramePlacement(
        ExternalOverlayAsset asset,
        int targetFrameId,
        double anchorX,
        double anchorY,
        int zOrder,
        bool flipHorizontal,
        double hostDrawScale,
        out string? warningMessage,
        double? sourceOffsetX = null,
        double? sourceOffsetY = null)
    {
        warningMessage = null;

        if (!asset.TryGetFrame(targetFrameId, out Lf2Frame? targetFrame) || targetFrame == null)
        {
            warningMessage = $"{asset.FileName} 找不到對應影格 f{targetFrameId}";
            return null;
        }

        CroppedSpriteResult? crop = _spriteService.CropFrame(
            asset.Document.Header,
            targetFrame.Pic,
            asset.SpriteRootDir,
            out string? cropError);

        if (crop == null)
        {
            warningMessage = $"{asset.FileName} f{targetFrameId} 無法裁圖：{cropError}";
            return null;
        }

        double safeHostScale = Math.Max(0.1, hostDrawScale);
        double srcScale = Math.Max(0.1, crop.Scale);
        double logicalW = crop.PixelWidth / srcScale;
        double logicalH = crop.PixelHeight / srcScale;

        double pivotX = sourceOffsetX ?? targetFrame.CenterX;
        double pivotY = sourceOffsetY ?? targetFrame.CenterY;
        double effectivePivotX = flipHorizontal ? (logicalW - pivotX) : pivotX;

        double stageW = logicalW * safeHostScale;
        double stageH = logicalH * safeHostScale;
        double stageLeft = (anchorX - effectivePivotX) * safeHostScale;
        double stageTop = (anchorY - pivotY) * safeHostScale;

        string pivotTag = (sourceOffsetX.HasValue || sourceOffsetY.HasValue) ? "wp" : "c";
        string summary = $"{asset.DisplayName} f{targetFrame.Id} (pic:{targetFrame.Pic}, {pivotTag}:{pivotX:0.#},{pivotY:0.#}, s:{srcScale:0.##}x)";

        return new OverlaySpritePlacement(
            TargetFrameId: targetFrame.Id,
            PngBytes: crop.PngBytes,
            PixelWidth: crop.PixelWidth,
            PixelHeight: crop.PixelHeight,
            SourceScale: srcScale,
            SourcePivotX: pivotX,
            SourcePivotY: pivotY,
            AnchorX: anchorX,
            AnchorY: anchorY,
            ZOrder: zOrder,
            FlipHorizontal: flipHorizontal,
            StageLeft: stageLeft,
            StageTop: stageTop,
            StageWidth: stageW,
            StageHeight: stageH,
            Summary: summary
        );
    }
}