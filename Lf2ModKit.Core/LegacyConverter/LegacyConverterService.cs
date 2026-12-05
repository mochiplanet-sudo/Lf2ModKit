using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Lf2ModKit.Core.LegacyConverter;

public sealed record LegacyConvertOptions
{
    public bool NoOffset { get; init; }
    public int? OffsetX { get; init; }
    public int? OffsetY { get; init; }
    public int? CanvasW { get; init; }
    public int? CanvasH { get; init; }
    public int? BaseCenterX { get; init; }
    public int? BaseCenterY { get; init; }
    public int? Resized { get; init; }
    public bool IncludeTodoComments { get; init; } = true;
    public string? InferredName { get; init; }
}

public sealed record ReferencedAsset(
    string Category,
    string OriginalPath,
    string ConvertedPath,
    string? Detail,
    bool IsCustomPath
);

public sealed record ReferencedObjectId(
    int Oid,
    IReadOnlyList<int> FrameIds
);

public sealed record LegacyDependencyReport(
    IReadOnlyList<ReferencedAsset> Images,
    IReadOnlyList<ReferencedAsset> Sounds,
    IReadOnlyList<ReferencedObjectId> ObjectIds
)
{
    public int TotalCount => Images.Count + Sounds.Count + ObjectIds.Count;
}

public sealed record LegacyConvertResult(
    string Content,
    bool IsCharacter,
    bool HasBmpSection,
    int FrameCount,
    int? OriginalCanvasW,
    int? OriginalCanvasH,
    int? AppliedCanvasW,
    int? AppliedCanvasH,
    int OffsetX,
    int OffsetY,
    int DefaultCenterX,
    int DefaultCenterY,
    int AppliedResized,
    IReadOnlyList<string> TodoItems,
    LegacyDependencyReport Dependencies,
    IReadOnlyList<string> DistinctCanvasSizes
);

public enum PackAssetStatus
{
    CopiedReady,
    CopiedRawTodo,
    DuplicateConflict,
    SkippedVanilla,
    Missing
}

public sealed record PackAssetEntry(
    string AssetType,
    string OriginalPath,
    string TargetPath,
    string? SourceFilePath,
    string? DestinationFilePath,
    PackAssetStatus Status,
    string? Note = null
);

public sealed record LegacyPackResult(
    string PackageFolder,
    string AppDir,
    string RawTodoDir,
    IReadOnlyList<string> SavedTxtFiles,
    IReadOnlyList<PackAssetEntry> Assets,
    IReadOnlyList<int> ReferencedOids
);

public static class LegacyConverterService
{
    private const double RemasterScale = 90.0 / 79.0;
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

    private static readonly Regex FileLineRegex = new(
        @"^(file\([^)]+\)):?\s+(\S+)\s+(.*)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private static readonly Regex FrameStartRegex = new(
        @"^<frame>\s+(\d+)(?:\s+(.*))?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private static readonly Regex RemasterFrameStartRegex = new(
        @"^<f\s+(\d+)(?:\s+(.*))?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private static readonly HashSet<string> SubBlockStarts = new(StringComparer.OrdinalIgnoreCase)
    {
        "bpoint:", "wpoint:", "bdy:", "itr:", "cpoint:", "opoint:"
    };

    private sealed record ResolvedConfig(
        bool IsCharacter,
        bool AutoScaleCanvas,
        int? OriginalW,
        int? OriginalH,
        int? CanvasW,
        int? CanvasH,
        int OffsetX,
        int OffsetY,
        int DefaultCenterX,
        int DefaultCenterY,
        int AppliedResized,
        bool IncludeTodoComments,
        string InferredName
    );

    private sealed class DependencyCollector
    {
        public List<ReferencedAsset> Images { get; } = new();
        public List<ReferencedAsset> BmpSounds { get; } = new();
        public Dictionary<string, (string OriginalPath, string ConvertedPath, int Count, bool IsCustom)> FrameSounds { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<int, SortedSet<int>> ObjectIds { get; } = new();

        public void AddFrameSound(string originalPath, string convertedPath)
        {
            string key = originalPath.Trim().Replace('\\', '/');
            if (FrameSounds.TryGetValue(key, out var existing))
            {
                FrameSounds[key] = (existing.OriginalPath, existing.ConvertedPath, existing.Count + 1, existing.IsCustom);
            }
            else
            {
                FrameSounds[key] = (originalPath.Trim(), convertedPath, 1, IsCustomSoundPath(originalPath));
            }
        }

        public void AddObjectId(int oid, int frameId)
        {
            if (!ObjectIds.TryGetValue(oid, out var frames))
            {
                frames = new SortedSet<int>();
                ObjectIds[oid] = frames;
            }
            frames.Add(frameId);
        }

        public LegacyDependencyReport Build()
        {
            var sounds = new List<ReferencedAsset>(BmpSounds);
            foreach (var entry in FrameSounds.Values.OrderBy(v => v.ConvertedPath, StringComparer.OrdinalIgnoreCase))
            {
                sounds.Add(new ReferencedAsset(
                    Category: "frame sound",
                    OriginalPath: entry.OriginalPath,
                    ConvertedPath: entry.ConvertedPath,
                    Detail: $"引用 {entry.Count} 格 | 需轉 .mp3",
                    IsCustomPath: entry.IsCustom
                ));
            }

            var oids = ObjectIds
                .OrderBy(kv => kv.Key)
                .Select(kv => new ReferencedObjectId(kv.Key, kv.Value.ToList()))
                .ToList();

            return new LegacyDependencyReport(Images, sounds, oids);
        }
    }

    public static LegacyConvertResult ConvertText(string sourceText, LegacyConvertOptions? options = null)
    {
        options ??= new LegacyConvertOptions();
        string[] lines = sourceText
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');

        ResolvedConfig config = ResolveConfig(lines, options);

        var sb = new StringBuilder();
        var todoItems = new List<string>();
        var deps = new DependencyCollector();
        bool hasBmpSection = false;
        int frameCount = 0;
        string? prevActionName = null;
        int i = 0;

        while (i < lines.Length)
        {
            string trimmed = lines[i].Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                i++;
                continue;
            }

            if (trimmed.Equals("<bmp_begin>", StringComparison.OrdinalIgnoreCase))
            {
                hasBmpSection = true;
                var bmpLines = new List<string>();
                i++;
                while (i < lines.Length && !lines[i].Trim().Equals("<bmp_end>", StringComparison.OrdinalIgnoreCase))
                {
                    bmpLines.Add(lines[i]);
                    i++;
                }
                i++;
                AppendBmpSection(sb, bmpLines, config, todoItems, deps);
                continue;
            }

            Match frameMatch = FrameStartRegex.Match(trimmed);
            if (frameMatch.Success)
            {
                frameCount++;
                string frameId = frameMatch.Groups[1].Value;
                string rawName = frameMatch.Groups[2].Success ? frameMatch.Groups[2].Value.Trim() : "-";
                if (string.IsNullOrEmpty(rawName)) rawName = "-";

                var frameLines = new List<string>();
                i++;
                while (i < lines.Length && !lines[i].Trim().Equals("<frame_end>", StringComparison.OrdinalIgnoreCase))
                {
                    frameLines.Add(lines[i]);
                    i++;
                }
                i++;

                string displayName = (prevActionName != null && rawName == prevActionName) ? "-" : rawName;
                prevActionName = rawName;

                AppendFrameSection(sb, frameId, displayName, frameLines, config, deps);
                continue;
            }

            sb.Append(trimmed).Append('\n');
            i++;
        }

        List<string> distinctSizes = DetectDistinctCanvasSizes(lines);
        if (distinctSizes.Count > 1)
        {
            todoItems.Add($"本檔混用多種圖格尺寸 ({string.Join(" / ", distinctSizes)})，目前僅依第一張計算偏移 ({config.OffsetX}, {config.OffsetY})，其餘大圖影格請留意實際擴邊量");
        }

        return new LegacyConvertResult(
            Content: sb.ToString(),
            IsCharacter: config.IsCharacter,
            HasBmpSection: hasBmpSection,
            FrameCount: frameCount,
            OriginalCanvasW: config.OriginalW,
            OriginalCanvasH: config.OriginalH,
            AppliedCanvasW: config.CanvasW,
            AppliedCanvasH: config.CanvasH,
            OffsetX: config.OffsetX,
            OffsetY: config.OffsetY,
            DefaultCenterX: config.DefaultCenterX,
            DefaultCenterY: config.DefaultCenterY,
            AppliedResized: config.AppliedResized,
            TodoItems: todoItems,
            Dependencies: deps.Build(),
            DistinctCanvasSizes: distinctSizes
        );
    }

    // === 打包功能：依確認後新版文本改名並分類輸出至 <角色名>/app 與 <角色名>/_raw_todo ===

    public static LegacyPackResult PackSingleToAppStructure(
        string oldSourceText,
        string confirmedNewText,
        string? loadedTxtFilePath,
        string sourceAssetRoot,
        string targetSelectedDir,
        bool skipVanillaSounds = false)
    {
        LegacyConvertResult oldAnalyzed = ConvertText(oldSourceText, new LegacyConvertOptions
        {
            InferredName = loadedTxtFilePath != null ? InferObjectNameFromFilePath(loadedTxtFilePath) : null
        });

        ParsedRemasteredRefs newRefs = ParseRemasteredRefs(confirmedNewText);
        string folderName = SanitizeFolderName(
            !string.IsNullOrWhiteSpace(newRefs.Name)
                ? newRefs.Name!
                : (loadedTxtFilePath != null ? InferObjectNameFromFilePath(loadedTxtFilePath) : "Character"));

        string txtFileName = loadedTxtFilePath != null
            ? GetRemasteredAppTxtFileName(Path.GetFileName(loadedTxtFilePath))
            : $"{folderName.ToLowerInvariant()}-r.txt";

        var pairList = BuildAssetPairs(oldSourceText, oldAnalyzed, newRefs);

        return ExecutePack(
            packageFolderName: folderName,
            sourceAssetRoot: sourceAssetRoot,
            targetSelectedDir: targetSelectedDir,
            txtOutputs: [(txtFileName, confirmedNewText)],
            assetPairs: pairList,
            oids: newRefs.Oids,
            skipVanillaSounds: skipVanillaSounds);
    }

    private sealed record AssetPairItem(string AssetType, string OriginalPath, string TargetPath);

    private sealed class ParsedRemasteredRefs
    {
        public string? Name { get; set; }
        public string? HeadTarget { get; set; }
        public string? SmallTarget { get; set; }
        public List<string> FileTargets { get; } = new();
        public List<string> ExtraLimbImages { get; } = new();
        public Dictionary<string, string> BmpSoundByKey { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(int FrameId, string Path)> FrameSounds { get; } = new();
        public List<int> Oids { get; } = new();
    }

    private static ParsedRemasteredRefs ParseRemasteredRefs(string newText)
    {
        var refs = new ParsedRemasteredRefs();
        var oidSet = new SortedSet<int>();
        string[] lines = newText.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');

        bool inBmp = false;
        int? curFrameId = null;

        foreach (string raw in lines)
        {
            string t = raw.Trim();
            if (string.IsNullOrEmpty(t) || t.StartsWith("//", StringComparison.Ordinal)) continue;

            if (t.Equals("<bmp", StringComparison.OrdinalIgnoreCase)) { inBmp = true; continue; }
            if (t.Equals("bmp>", StringComparison.OrdinalIgnoreCase)) { inBmp = false; continue; }

            if (inBmp)
            {
                string[] parts = t.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) continue;
                string key = parts[0];

                if (key.Equals("name", StringComparison.OrdinalIgnoreCase))
                {
                    refs.Name = t.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries)[1];
                }
                else if (key.Equals("head", StringComparison.OrdinalIgnoreCase))
                {
                    refs.HeadTarget = parts[1];
                }
                else if (key.Equals("small", StringComparison.OrdinalIgnoreCase))
                {
                    refs.SmallTarget = parts[1];
                }
                else if (key.StartsWith("file(", StringComparison.OrdinalIgnoreCase))
                {
                    refs.FileTargets.Add(parts[1]);
                }
                else if (key.StartsWith("limb_", StringComparison.OrdinalIgnoreCase) &&
                         !key.Equals("limb_head_blood_60", StringComparison.OrdinalIgnoreCase) &&
                         !key.Equals("limb_hand_weapon", StringComparison.OrdinalIgnoreCase))
                {
                    refs.ExtraLimbImages.Add(parts[1]);
                }
                else if (key.EndsWith("sound", StringComparison.OrdinalIgnoreCase))
                {
                    refs.BmpSoundByKey[key] = parts[1];
                }
                continue;
            }

            Match fm = RemasterFrameStartRegex.Match(t);
            if (fm.Success)
            {
                curFrameId = int.Parse(fm.Groups[1].Value, CultureInfo.InvariantCulture);
                continue;
            }
            if (t.Equals("f>", StringComparison.OrdinalIgnoreCase))
            {
                curFrameId = null;
                continue;
            }

            if (curFrameId.HasValue)
            {
                if (t.StartsWith("sound ", StringComparison.OrdinalIgnoreCase))
                {
                    string[] p = t.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                    if (p.Length == 2) refs.FrameSounds.Add((curFrameId.Value, p[1]));
                }
                else if (t.StartsWith("<o ", StringComparison.OrdinalIgnoreCase))
                {
                    Match om = Regex.Match(t, @"\boid\s+(\d+)", RegexOptions.IgnoreCase);
                    if (om.Success && int.TryParse(om.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int oid))
                    {
                        oidSet.Add(oid);
                    }
                }
            }
        }

        refs.Oids.AddRange(oidSet);
        return refs;
    }

    private static List<AssetPairItem> BuildAssetPairs(
        string oldText,
        LegacyConvertResult oldAnalyzed,
        ParsedRemasteredRefs newRefs)
    {
        var pairs = new List<AssetPairItem>();
        int fileIdx = 0;

        foreach (ReferencedAsset img in oldAnalyzed.Dependencies.Images)
        {
            string target;
            if (img.Category.Equals("head", StringComparison.OrdinalIgnoreCase))
            {
                target = newRefs.HeadTarget ?? img.ConvertedPath;
            }
            else if (img.Category.Equals("small", StringComparison.OrdinalIgnoreCase))
            {
                target = newRefs.SmallTarget ?? img.ConvertedPath;
            }
            else
            {
                // 依出現順序一對一配對，避免多行都寫 file(0-69) 時互蓋
                target = fileIdx < newRefs.FileTargets.Count
                    ? newRefs.FileTargets[fileIdx]
                    : img.ConvertedPath;
                fileIdx++;
            }

            pairs.Add(new AssetPairItem("Image", img.OriginalPath, target));
        }

        foreach (string limbPath in newRefs.ExtraLimbImages)
        {
            pairs.Add(new AssetPairItem("Image", limbPath, limbPath));
        }

        var oldFrameSounds = ExtractOldFrameSounds(oldText);
        foreach (ReferencedAsset snd in oldAnalyzed.Dependencies.Sounds)
        {
            if (!snd.Category.Equals("frame sound", StringComparison.OrdinalIgnoreCase))
            {
                string target = newRefs.BmpSoundByKey.TryGetValue(snd.Category, out string? customSnd)
                    ? customSnd
                    : snd.ConvertedPath;
                pairs.Add(new AssetPairItem("Sound", snd.OriginalPath, target));
            }
        }

        var newFrameMap = new Dictionary<int, string>();
        foreach (var (fid, npath) in newRefs.FrameSounds)
        {
            newFrameMap[fid] = npath;
        }

        foreach (var (fid, oldPath) in oldFrameSounds)
        {
            string target = newFrameMap.TryGetValue(fid, out string? editedPath)
                ? editedPath
                : ConvertSoundPath(oldPath);
            pairs.Add(new AssetPairItem("Sound", oldPath, target));
        }

        var oldFrameIds = oldFrameSounds.Select(x => x.FrameId).ToHashSet();
        foreach (var (fid, npath) in newRefs.FrameSounds)
        {
            if (!oldFrameIds.Contains(fid))
            {
                pairs.Add(new AssetPairItem("Sound", npath, npath));
            }
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unique = new List<AssetPairItem>();
        foreach (AssetPairItem p in pairs)
        {
            string key = $"{p.AssetType}|{p.OriginalPath}|{p.TargetPath}";
            if (seen.Add(key)) unique.Add(p);
        }
        return unique;
    }

    private static List<(int FrameId, string Path)> ExtractOldFrameSounds(string oldText)
    {
        var list = new List<(int FrameId, string Path)>();
        string[] lines = oldText.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        int? curFrameId = null;

        foreach (string raw in lines)
        {
            string t = raw.Trim();
            Match fm = FrameStartRegex.Match(t);
            if (fm.Success)
            {
                curFrameId = int.Parse(fm.Groups[1].Value, CultureInfo.InvariantCulture);
                continue;
            }
            if (t.Equals("<frame_end>", StringComparison.OrdinalIgnoreCase))
            {
                curFrameId = null;
                continue;
            }

            if (curFrameId.HasValue &&
                (t.StartsWith("sound:", StringComparison.OrdinalIgnoreCase) ||
                 t.StartsWith("sound ", StringComparison.OrdinalIgnoreCase)))
            {
                string[] p = t.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                if (p.Length == 2) list.Add((curFrameId.Value, p[1]));
            }
        }
        return list;
    }

    private static string ResolvePackageDirectory(string targetSelectedDir, string packageFolderName)
    {
        string trimmed = targetSelectedDir.TrimEnd('\\', '/');
        if (Path.GetFileName(trimmed).Equals("app", StringComparison.OrdinalIgnoreCase) &&
            Directory.Exists(Path.Combine(trimmed, "_res_data")))
        {
            return Directory.GetParent(trimmed)?.FullName ?? trimmed;
        }

        if (Directory.Exists(Path.Combine(trimmed, "app")))
        {
            return trimmed;
        }

        return Path.Combine(trimmed, packageFolderName);
    }

    private static LegacyPackResult ExecutePack(
        string packageFolderName,
        string sourceAssetRoot,
        string targetSelectedDir,
        List<(string FileName, string Content)> txtOutputs,
        List<AssetPairItem> assetPairs,
        IReadOnlyList<int> oids,
        bool skipVanillaSounds)
    {
        if (!Directory.Exists(sourceAssetRoot))
            throw new DirectoryNotFoundException($"找不到來源資源根目錄：{sourceAssetRoot}");

        string packageDir = ResolvePackageDirectory(targetSelectedDir, packageFolderName);
        string appDir = Path.Combine(packageDir, "app");
        string resDataDir = Path.Combine(appDir, "_res_data");
        string resPngsDir = Path.Combine(appDir, "_res_pngs");
        string resPngsSysDir = Path.Combine(resPngsDir, "sys");
        string appMp3Dir = Path.Combine(appDir, "mp3");
        string rawTodoDir = Path.Combine(packageDir, "_raw_todo");

        Directory.CreateDirectory(resDataDir);
        Directory.CreateDirectory(resPngsSysDir);
        Directory.CreateDirectory(appMp3Dir);
        Directory.CreateDirectory(rawTodoDir);

        var savedTxts = new List<string>();
        foreach (var (fileName, content) in txtOutputs)
        {
            string outTxt = Path.Combine(resDataDir, fileName);
            File.WriteAllText(outTxt, content, Utf8NoBom);
            savedTxts.Add(outTxt);
        }

        Dictionary<string, List<string>>? fileIndex = null;
        Dictionary<string, List<string>> GetFileIndex()
        {
            if (fileIndex != null) return fileIndex;
            fileIndex = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (string f in Directory.EnumerateFiles(sourceAssetRoot, "*.*", SearchOption.AllDirectories))
            {
                string name = Path.GetFileName(f);
                if (!fileIndex.TryGetValue(name, out var list))
                {
                    list = new List<string>();
                    fileIndex[name] = list;
                }
                list.Add(f);
            }
            return fileIndex;
        }

        var entries = new List<PackAssetEntry>();
        var usedDestinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (AssetPairItem item in assetPairs)
        {
            if (item.AssetType == "Image")
            {
                PackImageItem(sourceAssetRoot, item, resPngsDir, rawTodoDir, GetFileIndex, usedDestinations, entries);
            }
            else
            {
                if (skipVanillaSounds && IsVanillaLf2SoundPath(item.OriginalPath))
                {
                    entries.Add(new PackAssetEntry(
                        "音效",
                        item.OriginalPath,
                        item.TargetPath,
                        null,
                        null,
                        PackAssetStatus.SkippedVanilla,
                        "原版共用音效 (001~099)"));
                    continue;
                }

                PackSoundItem(sourceAssetRoot, item, appDir, rawTodoDir, GetFileIndex, usedDestinations, entries);
            }
        }

        return new LegacyPackResult(packageDir, appDir, rawTodoDir, savedTxts, entries, oids);
    }

    private static void PackImageItem(
        string sourceRoot,
        AssetPairItem item,
        string resPngsDir,
        string rawTodoDir,
        Func<Dictionary<string, List<string>>> getIndex,
        HashSet<string> usedDestinations,
        List<PackAssetEntry> entries)
    {
        string targetRel = item.TargetPath.Trim().Replace('\\', '/').TrimStart('/');

        string? directReadyPng = FindDirectImageFile(sourceRoot, targetRel, [".png"]);
        if (directReadyPng != null)
        {
            string dst = EnsureUniqueDestinationPath(
                Path.Combine(resPngsDir, (targetRel + ".png").Replace('/', Path.DirectorySeparatorChar)),
                usedDestinations);
            CopyFileSafe(directReadyPng, dst);
            entries.Add(new PackAssetEntry("圖檔", item.OriginalPath, targetRel, directReadyPng, dst, PackAssetStatus.CopiedReady));
            return;
        }

        string? directOldImg = FindDirectImageFile(sourceRoot, item.OriginalPath, [".png", ".bmp", ".webp", ".jpg"]);
        if (directOldImg != null)
        {
            string ext = Path.GetExtension(directOldImg);
            bool isReadyPng = ext.Equals(".png", StringComparison.OrdinalIgnoreCase);
            string baseDir = isReadyPng ? resPngsDir : rawTodoDir;
            string dst = EnsureUniqueDestinationPath(
                Path.Combine(baseDir, (targetRel + ext).Replace('/', Path.DirectorySeparatorChar)),
                usedDestinations);
            CopyFileSafe(directOldImg, dst);
            entries.Add(new PackAssetEntry(
                "圖檔",
                item.OriginalPath,
                targetRel,
                directOldImg,
                dst,
                isReadyPng ? PackAssetStatus.CopiedReady : PackAssetStatus.CopiedRawTodo));
            return;
        }

        List<string> fallbackMatches = FindAllByFilenameInIndex(
            getIndex(),
            [targetRel, item.OriginalPath],
            [".png", ".bmp", ".webp", ".jpg"]);

        if (fallbackMatches.Count == 0)
        {
            entries.Add(new PackAssetEntry("圖檔", item.OriginalPath, targetRel, null, null, PackAssetStatus.Missing));
        }
        else if (fallbackMatches.Count == 1)
        {
            string src = fallbackMatches[0];
            string ext = Path.GetExtension(src);
            bool isReadyPng = ext.Equals(".png", StringComparison.OrdinalIgnoreCase);
            string baseDir = isReadyPng ? resPngsDir : rawTodoDir;
            string dst = EnsureUniqueDestinationPath(
                Path.Combine(baseDir, (targetRel + ext).Replace('/', Path.DirectorySeparatorChar)),
                usedDestinations);
            CopyFileSafe(src, dst);
            entries.Add(new PackAssetEntry(
                "圖檔",
                item.OriginalPath,
                targetRel,
                src,
                dst,
                isReadyPng ? PackAssetStatus.CopiedReady : PackAssetStatus.CopiedRawTodo));
        }
        else
        {
            CopyAllDuplicatesToRawTodo("圖檔", item.OriginalPath, targetRel, fallbackMatches, rawTodoDir, usedDestinations, entries);
        }
    }

    private static void PackSoundItem(
        string sourceRoot,
        AssetPairItem item,
        string appDir,
        string rawTodoDir,
        Func<Dictionary<string, List<string>>> getIndex,
        HashSet<string> usedDestinations,
        List<PackAssetEntry> entries)
    {
        string targetRel = item.TargetPath.Trim().Replace('\\', '/').TrimStart('/');

        string? directReadyMp3 = FindDirectSoundFile(sourceRoot, targetRel, [".mp3"]);
        if (directReadyMp3 != null)
        {
            string dst = EnsureUniqueDestinationPath(
                Path.Combine(appDir, (targetRel + ".mp3").Replace('/', Path.DirectorySeparatorChar)),
                usedDestinations);
            CopyFileSafe(directReadyMp3, dst);
            entries.Add(new PackAssetEntry("音效", item.OriginalPath, targetRel, directReadyMp3, dst, PackAssetStatus.CopiedReady));
            return;
        }

        string? directOldWav = FindDirectSoundFile(sourceRoot, item.OriginalPath, [".wav", ".mp3"]);
        if (directOldWav != null)
        {
            string ext = Path.GetExtension(directOldWav);
            bool isReadyMp3 = ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase);
            string baseDir = isReadyMp3 ? appDir : rawTodoDir;
            string dst = EnsureUniqueDestinationPath(
                Path.Combine(baseDir, (targetRel + ext).Replace('/', Path.DirectorySeparatorChar)),
                usedDestinations);
            CopyFileSafe(directOldWav, dst);
            entries.Add(new PackAssetEntry(
                "音效",
                item.OriginalPath,
                targetRel,
                directOldWav,
                dst,
                isReadyMp3 ? PackAssetStatus.CopiedReady : PackAssetStatus.CopiedRawTodo));
            return;
        }

        List<string> fallbackMatches = FindAllByFilenameInIndex(
            getIndex(),
            [targetRel, item.OriginalPath],
            [".mp3", ".wav"]);

        if (fallbackMatches.Count == 0)
        {
            entries.Add(new PackAssetEntry("音效", item.OriginalPath, targetRel, null, null, PackAssetStatus.Missing));
        }
        else if (fallbackMatches.Count == 1)
        {
            string src = fallbackMatches[0];
            string ext = Path.GetExtension(src);
            bool isReadyMp3 = ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase);
            string baseDir = isReadyMp3 ? appDir : rawTodoDir;
            string dst = EnsureUniqueDestinationPath(
                Path.Combine(baseDir, (targetRel + ext).Replace('/', Path.DirectorySeparatorChar)),
                usedDestinations);
            CopyFileSafe(src, dst);
            entries.Add(new PackAssetEntry(
                "音效",
                item.OriginalPath,
                targetRel,
                src,
                dst,
                isReadyMp3 ? PackAssetStatus.CopiedReady : PackAssetStatus.CopiedRawTodo));
        }
        else
        {
            CopyAllDuplicatesToRawTodo("音效", item.OriginalPath, targetRel, fallbackMatches, rawTodoDir, usedDestinations, entries);
        }
    }

    private static string EnsureUniqueDestinationPath(string preferredPath, HashSet<string> usedDestinations)
    {
        string full = Path.GetFullPath(preferredPath);
        if (usedDestinations.Add(full)) return full;

        string dir = Path.GetDirectoryName(full) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(full);
        string ext = Path.GetExtension(full);

        int suffix = 2;
        while (true)
        {
            string candidate = Path.Combine(dir, $"{stem}__{suffix}{ext}");
            if (usedDestinations.Add(candidate)) return candidate;
            suffix++;
        }
    }

    private static void CopyAllDuplicatesToRawTodo(
        string assetType,
        string originalPath,
        string targetRel,
        List<string> matches,
        string rawTodoDir,
        HashSet<string> usedDestinations,
        List<PackAssetEntry> entries)
    {
        for (int i = 0; i < matches.Count; i++)
        {
            string src = matches[i];
            string ext = Path.GetExtension(src);
            string parentDir = Path.GetFileName(Path.GetDirectoryName(src)?.TrimEnd('\\', '/') ?? string.Empty);
            string safeParent = string.IsNullOrWhiteSpace(parentDir) ? "root" : SanitizeFolderName(parentDir);

            string dupTargetRel = $"{targetRel}__dup{i + 1}_{safeParent}";
            string dst = EnsureUniqueDestinationPath(
                Path.Combine(rawTodoDir, (dupTargetRel + ext).Replace('/', Path.DirectorySeparatorChar)),
                usedDestinations);
            CopyFileSafe(src, dst);

            entries.Add(new PackAssetEntry(
                assetType,
                originalPath,
                targetRel,
                src,
                dst,
                PackAssetStatus.DuplicateConflict,
                $"搜到 {matches.Count} 個同名檔 (#{i + 1})"));
        }
    }

    private static List<string> FindAllByFilenameInIndex(
        Dictionary<string, List<string>> index,
        IEnumerable<string> relPaths,
        string[] extensions)
    {
        var results = new List<string>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string rawRel in relPaths)
        {
            string rel = rawRel.Trim().Replace('\\', '/');
            string stem = Path.GetFileNameWithoutExtension(rel.Replace('/', Path.DirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(stem)) continue;

            foreach (string ext in extensions)
            {
                if (index.TryGetValue(stem + ext, out var matches))
                {
                    foreach (string m in matches)
                    {
                        if (seenPaths.Add(Path.GetFullPath(m)))
                        {
                            results.Add(m);
                        }
                    }
                }
            }
        }

        return results;
    }

    private static string? FindDirectImageFile(string root, string rawRelPath, string[] extensions)
    {
        string rel = rawRelPath.Trim().Replace('\\', '/').TrimStart('/');
        var relCandidates = new List<string> { rel };
        if (rel.StartsWith("sprite/", StringComparison.OrdinalIgnoreCase))
            relCandidates.Add(rel[7..]);
        else
            relCandidates.Add("sprite/" + rel);

        if (!rel.StartsWith("_res_pngs/", StringComparison.OrdinalIgnoreCase))
            relCandidates.Add("_res_pngs/" + rel);

        foreach (string c in relCandidates)
        {
            string full = Path.Combine(root, c.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(full) && extensions.Contains(Path.GetExtension(full), StringComparer.OrdinalIgnoreCase))
                return full;

            string dir = Path.GetDirectoryName(full) ?? root;
            string stem = Path.GetFileNameWithoutExtension(full);
            if (Directory.Exists(dir))
            {
                foreach (string ext in extensions)
                {
                    string tryPath = Path.Combine(dir, stem + ext);
                    if (File.Exists(tryPath)) return tryPath;
                }
            }
        }

        return null;
    }

    private static string? FindDirectSoundFile(string root, string rawRelPath, string[] extensions)
    {
        string rel = rawRelPath.Trim().Replace('\\', '/').TrimStart('/');
        var relCandidates = new List<string> { rel };
        if (!rel.StartsWith("data/", StringComparison.OrdinalIgnoreCase))
            relCandidates.Add("data/" + rel);
        if (!rel.StartsWith("mp3/", StringComparison.OrdinalIgnoreCase))
            relCandidates.Add("mp3/" + rel);

        foreach (string c in relCandidates)
        {
            string full = Path.Combine(root, c.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(full) && extensions.Contains(Path.GetExtension(full), StringComparer.OrdinalIgnoreCase))
                return full;

            string dir = Path.GetDirectoryName(full) ?? root;
            string stem = Path.GetFileNameWithoutExtension(full);
            if (Directory.Exists(dir))
            {
                foreach (string ext in extensions)
                {
                    string tryPath = Path.Combine(dir, stem + ext);
                    if (File.Exists(tryPath)) return tryPath;
                }
            }
        }

        return null;
    }

    private static void CopyFileSafe(string src, string dst)
    {
        string? dir = Path.GetDirectoryName(dst);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (string.Equals(Path.GetFullPath(src), Path.GetFullPath(dst), StringComparison.OrdinalIgnoreCase))
            return;
        File.Copy(src, dst, overwrite: true);
    }

    public static string FormatPackReport(LegacyPackResult pack)
    {
        var sb = new StringBuilder();
        int readyCount = pack.Assets.Count(a => a.Status == PackAssetStatus.CopiedReady);
        int todoCount = pack.Assets.Count(a => a.Status == PackAssetStatus.CopiedRawTodo);
        int dupCount = pack.Assets.Count(a => a.Status == PackAssetStatus.DuplicateConflict);
        int skippedCount = pack.Assets.Count(a => a.Status == PackAssetStatus.SkippedVanilla);
        int missingCount = pack.Assets.Count(a => a.Status == PackAssetStatus.Missing);

        sb.Append($"=== 打包完成摘要 ===\n");
        sb.Append($"輸出角色包目錄：{pack.PackageFolder}\n");
        sb.Append($"已寫入 .txt ({pack.SavedTxtFiles.Count} 個)：\n");
        foreach (string txt in pack.SavedTxtFiles)
        {
            sb.Append($"  - {txt}\n");
        }
        sb.Append($"資源統計：已就緒 {readyCount} ｜ 待轉檔 _raw_todo {todoCount} ｜ 同名衝突 {dupCount} ｜ 略過原版音效 {skippedCount} ｜ 缺檔 {missingCount}\n\n");

        if (missingCount > 0)
        {
            sb.Append($"=== [缺檔清單] 以下 {missingCount} 項在來源目錄找不到 ===\n");
            foreach (PackAssetEntry m in pack.Assets.Where(a => a.Status == PackAssetStatus.Missing))
            {
                sb.Append($"[缺{m.AssetType}!] 目標: {m.TargetPath}  (舊路徑: {m.OriginalPath})\n");
            }
            sb.Append('\n');
        }

        if (dupCount > 0)
        {
            sb.Append($"=== [同名多檔衝突 -> 已全抓進 _raw_todo，請手動挑出正確檔案改名放進 app] ===\n");
            foreach (PackAssetEntry d in pack.Assets.Where(a => a.Status == PackAssetStatus.DuplicateConflict))
            {
                string relOut = Path.GetRelativePath(pack.PackageFolder, d.DestinationFilePath!);
                sb.Append($"[衝突 {d.AssetType}] {d.SourceFilePath}  ->  {relOut}\n");
            }
            sb.Append('\n');
        }

        if (todoCount > 0)
        {
            sb.Append($"=== [已抓出待轉檔 -> _raw_todo] 已依改後名字重新命名 ({todoCount} 項) ===\n");
            foreach (PackAssetEntry t in pack.Assets.Where(a => a.Status == PackAssetStatus.CopiedRawTodo))
            {
                string relOut = Path.GetRelativePath(pack.PackageFolder, t.DestinationFilePath!);
                sb.Append($"[{t.AssetType}] {t.OriginalPath}  ->  {relOut}\n");
            }
            sb.Append('\n');
        }

        if (readyCount > 0)
        {
            sb.Append($"=== [已就緒 -> app] ({readyCount} 項) ===\n");
            foreach (PackAssetEntry r in pack.Assets.Where(a => a.Status == PackAssetStatus.CopiedReady))
            {
                string relOut = Path.GetRelativePath(pack.PackageFolder, r.DestinationFilePath!);
                sb.Append($"[OK {r.AssetType}] {r.TargetPath}  ->  {relOut}\n");
            }
            sb.Append('\n');
        }

        if (skippedCount > 0)
        {
            sb.Append($"=== [已略過原版共用音效] ({skippedCount} 項) ===\n");
            foreach (PackAssetEntry s in pack.Assets.Where(a => a.Status == PackAssetStatus.SkippedVanilla))
            {
                sb.Append($"[略過] {s.OriginalPath} -> {s.TargetPath}\n");
            }
            sb.Append('\n');
        }

        if (pack.ReferencedOids.Count > 0)
        {
            sb.Append($"=== 關聯物件 ID (記得一併轉換對應氣功／特效檔放入 _res_data) ===\n");
            sb.Append($"oid: {string.Join(", ", pack.ReferencedOids)}\n");
        }

        return sb.ToString();
    }

    public static bool IsVanillaLf2SoundPath(string raw)
    {
        string norm = raw.Trim().Replace('\\', '/');
        if (!norm.StartsWith("data/", StringComparison.OrdinalIgnoreCase) ||
            !norm.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string stem = Path.GetFileNameWithoutExtension(norm);
        return int.TryParse(stem, NumberStyles.Integer, CultureInfo.InvariantCulture, out int num)
            && num >= 1 && num <= 99;
    }

    public static string GetRemasteredAppTxtFileName(string inputFileName)
    {
        string stem = Path.GetFileNameWithoutExtension(inputFileName);
        if (stem.EndsWith(".dat", StringComparison.OrdinalIgnoreCase)) stem = stem[..^4];
        if (stem.StartsWith("old_", StringComparison.OrdinalIgnoreCase)) stem = stem[4..];
        if (stem.EndsWith("-r", StringComparison.OrdinalIgnoreCase)) stem = stem[..^2];
        return $"{stem}-r.txt";
    }

    private static string SanitizeFolderName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Trim().Where(c => !invalid.Contains(c)).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "Character" : cleaned;
    }

    public static string FormatDependencyReport(LegacyDependencyReport report, string? sourceLabel = null)
    {
        var sb = new StringBuilder();
        AppendDependencyHeader(sb, sourceLabel);

        sb.Append($"=== 圖檔引用 ({report.Images.Count} 項) ===\n");
        if (report.Images.Count == 0)
        {
            sb.Append("（無）\n");
        }
        else
        {
            foreach (ReferencedAsset img in report.Images)
            {
                string customFlag = img.IsCustomPath ? " [自訂路徑!]" : string.Empty;
                string detail = string.IsNullOrEmpty(img.Detail) ? string.Empty : $"  ({img.Detail})";
                sb.Append($"[{img.Category}]{customFlag} {img.OriginalPath}  ->  {img.ConvertedPath}{detail}\n");
            }
        }

        sb.Append('\n');
        sb.Append($"=== 音效引用 ({report.Sounds.Count} 項，舊版 .wav 需轉為 .mp3) ===\n");
        if (report.Sounds.Count == 0)
        {
            sb.Append("（無）\n");
        }
        else
        {
            foreach (ReferencedAsset snd in report.Sounds)
            {
                string vanillaTag = IsVanillaLf2SoundPath(snd.OriginalPath) ? " [原版共用]" : string.Empty;
                string customFlag = snd.IsCustomPath ? " [自訂路徑!]" : string.Empty;
                string detail = string.IsNullOrEmpty(snd.Detail) ? string.Empty : $"  ({snd.Detail})";
                sb.Append($"[{snd.Category}]{vanillaTag}{customFlag} {snd.OriginalPath}  ->  {snd.ConvertedPath}{detail}\n");
            }
        }

        sb.Append('\n');
        sb.Append($"=== 關聯物件 ID / opoint ({report.ObjectIds.Count} 項) ===\n");
        if (report.ObjectIds.Count == 0)
        {
            sb.Append("（無）\n");
        }
        else
        {
            foreach (ReferencedObjectId obj in report.ObjectIds)
            {
                sb.Append($"oid {obj.Oid}  (出現於 frame: {string.Join(", ", obj.FrameIds)})\n");
            }
        }

        return sb.ToString();
    }

    private static void AppendDependencyHeader(StringBuilder sb, string? sourceLabel)
    {
        if (!string.IsNullOrWhiteSpace(sourceLabel))
        {
            sb.Append($"來源：{sourceLabel}\n\n");
        }

        sb.Append("[路徑與補檔提醒]\n");
        sb.Append("- 新版 (LF2R) 預設將圖檔集中放進 sys/、音檔集中放進 mp3/（圖檔名已先標為 TODO_原名，請手動改為新版正式檔名）。\n");
        sb.Append("- 舊版音檔皆為 .wav，移植時請記得實際轉檔為 .mp3 放入 mp3/ 資料夾（設定檔內不寫副檔名）。\n");
        sb.Append("- 標記 [自訂路徑!] 代表原本不在 sprite\\sys\\ 或 data\\ 下，請留意搬移及檔名是否撞名。\n\n");
    }

    public static string InferObjectNameFromFilePath(string filePath)
    {
        string stem = Path.GetFileNameWithoutExtension(filePath);
        if (stem.EndsWith(".dat", StringComparison.OrdinalIgnoreCase)) stem = stem[..^4];
        if (stem.StartsWith("old_", StringComparison.OrdinalIgnoreCase)) stem = stem[4..];
        if (stem.EndsWith("-r", StringComparison.OrdinalIgnoreCase)) stem = stem[..^2];
        return string.IsNullOrWhiteSpace(stem) ? "object" : stem;
    }

    private static List<string> DetectDistinctCanvasSizes(string[] lines)
    {
        var sizes = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool inBmp = false;

        foreach (string raw in lines)
        {
            string t = raw.Trim();
            if (t.Equals("<bmp_begin>", StringComparison.OrdinalIgnoreCase)) { inBmp = true; continue; }
            if (t.Equals("<bmp_end>", StringComparison.OrdinalIgnoreCase)) break;
            if (!inBmp) continue;

            Match m = FileLineRegex.Match(t);
            if (!m.Success) continue;

            string? w = null, h = null;
            foreach (var (key, values) in ParseColonKeyValues(m.Groups[3].Value))
            {
                if (key.Equals("w", StringComparison.OrdinalIgnoreCase)) w = values[0];
                else if (key.Equals("h", StringComparison.OrdinalIgnoreCase)) h = values[0];
            }

            if (w != null && h != null)
            {
                string tag = $"{w}x{h}";
                if (seen.Add(tag)) sizes.Add(tag);
            }
        }

        return sizes;
    }

    private static ResolvedConfig ResolveConfig(string[] lines, LegacyConvertOptions opt)
    {
        bool isCharacter = DetectIsCharacter(lines);
        (int modeCx, int modeCy) = DetectBaseCenter(lines);
        (int? oldW, int? oldH, string? firstAssetPath) = DetectFirstCanvasAndAsset(lines);

        bool autoScaleCanvas = !opt.NoOffset && !opt.CanvasW.HasValue && !opt.CanvasH.HasValue;

        int? targetW = opt.NoOffset
            ? oldW
            : (opt.CanvasW ?? (oldW.HasValue ? ScaleCanvas(oldW.Value) : (isCharacter ? 90 : null)));

        int? targetH = opt.NoOffset
            ? oldH
            : (opt.CanvasH ?? (oldH.HasValue ? ScaleCanvas(oldH.Value) : (isCharacter ? 90 : null)));

        int offsetX = opt.OffsetX ?? (opt.NoOffset
            ? 0
            : ((targetW.HasValue && oldW.HasValue) ? (targetW.Value - oldW.Value) / 2 : (isCharacter ? 5 : 0)));

        int offsetY = opt.OffsetY ?? (opt.NoOffset
            ? 0
            : ((targetH.HasValue && oldH.HasValue) ? (targetH.Value - oldH.Value) / 2 : (isCharacter ? 5 : 0)));

        int baseCx = opt.BaseCenterX ?? modeCx;
        int baseCy = opt.BaseCenterY ?? modeCy;
        int resized = opt.Resized ?? (opt.NoOffset ? 1 : 3);

        string inferredName = !string.IsNullOrWhiteSpace(opt.InferredName)
            ? opt.InferredName!
            : InferNameFromAssetPath(firstAssetPath);

        return new ResolvedConfig(
            IsCharacter: isCharacter,
            AutoScaleCanvas: autoScaleCanvas,
            OriginalW: oldW,
            OriginalH: oldH,
            CanvasW: targetW,
            CanvasH: targetH,
            OffsetX: offsetX,
            OffsetY: offsetY,
            DefaultCenterX: baseCx + offsetX,
            DefaultCenterY: baseCy + offsetY,
            AppliedResized: resized,
            IncludeTodoComments: opt.IncludeTodoComments,
            InferredName: inferredName
        );
    }

    private static string InferNameFromAssetPath(string? rawAssetPath)
    {
        if (string.IsNullOrWhiteSpace(rawAssetPath)) return "object";
        string normalized = rawAssetPath.Trim().Replace('\\', '/');
        string file = Path.GetFileNameWithoutExtension(normalized);
        return string.IsNullOrWhiteSpace(file) ? "object" : file;
    }

    private static int ScaleCanvas(int oldSize) =>
        (int)Math.Round(oldSize * RemasterScale, MidpointRounding.AwayFromZero);

    private static (int? W, int? H, string? AssetPath) DetectFirstCanvasAndAsset(string[] lines)
    {
        bool inBmp = false;
        foreach (string raw in lines)
        {
            string t = raw.Trim();
            if (t.Equals("<bmp_begin>", StringComparison.OrdinalIgnoreCase)) { inBmp = true; continue; }
            if (t.Equals("<bmp_end>", StringComparison.OrdinalIgnoreCase)) break;
            if (!inBmp) continue;

            Match m = FileLineRegex.Match(t);
            if (!m.Success) continue;

            string assetPath = m.Groups[2].Value;
            int? w = null;
            int? h = null;

            foreach (var (key, values) in ParseColonKeyValues(m.Groups[3].Value))
            {
                if (key.Equals("w", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(values[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedW))
                {
                    w = parsedW;
                }
                else if (key.Equals("h", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(values[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedH))
                {
                    h = parsedH;
                }
            }

            return (w, h, assetPath);
        }

        return (null, null, null);
    }

    private static bool DetectIsCharacter(string[] lines)
    {
        bool inBmp = false;
        foreach (string raw in lines)
        {
            string t = raw.Trim();
            if (t.Equals("<bmp_begin>", StringComparison.OrdinalIgnoreCase)) { inBmp = true; continue; }
            if (t.Equals("<bmp_end>", StringComparison.OrdinalIgnoreCase)) break;
            if (!inBmp) continue;

            if (t.StartsWith("head:", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("head ", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("small:", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("small ", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("walking_speed", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("walking_frame_rate", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static (int Cx, int Cy) DetectBaseCenter(string[] lines)
    {
        var cxFreq = new Dictionary<int, int>();
        var cyFreq = new Dictionary<int, int>();
        bool inFrame = false;
        string? inSubEnd = null;

        foreach (string raw in lines)
        {
            string t = raw.Trim();
            if (string.IsNullOrEmpty(t)) continue;

            if (FrameStartRegex.IsMatch(t)) { inFrame = true; inSubEnd = null; continue; }
            if (t.Equals("<frame_end>", StringComparison.OrdinalIgnoreCase)) { inFrame = false; inSubEnd = null; continue; }
            if (!inFrame) continue;

            if (inSubEnd != null)
            {
                if (t.Equals(inSubEnd, StringComparison.OrdinalIgnoreCase)) inSubEnd = null;
                continue;
            }

            if (SubBlockStarts.Contains(t))
            {
                inSubEnd = t[..^1] + "_end:";
                continue;
            }

            if (t.StartsWith("sound:", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("sound ", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var (key, values) in ParseColonKeyValues(t))
            {
                if (key.Equals("centerx", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(values[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cx))
                {
                    cxFreq[cx] = cxFreq.GetValueOrDefault(cx) + 1;
                }
                else if (key.Equals("centery", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(values[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cy))
                {
                    cyFreq[cy] = cyFreq.GetValueOrDefault(cy) + 1;
                }
            }
        }

        int bestCx = cxFreq.Count > 0 ? cxFreq.OrderByDescending(kv => kv.Value).First().Key : 39;
        int bestCy = cyFreq.Count > 0 ? cyFreq.OrderByDescending(kv => kv.Value).First().Key : 79;
        return (bestCx, bestCy);
    }

    private static void AppendBmpSection(
        StringBuilder sb,
        List<string> bmpLines,
        ResolvedConfig config,
        List<string> todoItems,
        DependencyCollector deps)
    {
        sb.Append("<bmp\n");
        bool hasName = false;
        bool todoAssetNoteAdded = false;

        foreach (string rawLine in bmpLines)
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            if (line.StartsWith("name:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("name ", StringComparison.OrdinalIgnoreCase))
            {
                hasName = true;
                string val = line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries)[1];
                sb.Append("name ").Append(val).Append('\n');
                continue;
            }

            if (line.StartsWith("head:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("head ", StringComparison.OrdinalIgnoreCase))
            {
                AppendAssetTodoOnce(sb, ref todoAssetNoteAdded, config, todoItems);
                string val = line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries)[1];
                string converted = ConvertAssetPath(val);
                deps.Images.Add(new ReferencedAsset("head", val, converted, null, IsCustomImagePath(val)));
                sb.Append("head ").Append(converted).Append('\n');
                continue;
            }

            if (line.StartsWith("small:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("small ", StringComparison.OrdinalIgnoreCase))
            {
                AppendAssetTodoOnce(sb, ref todoAssetNoteAdded, config, todoItems);
                string val = line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries)[1];
                string converted = ConvertAssetPath(val);
                deps.Images.Add(new ReferencedAsset("small", val, converted, null, IsCustomImagePath(val)));
                sb.Append("small ").Append(converted).Append('\n');
                continue;
            }

            Match fileMatch = FileLineRegex.Match(line);
            if (fileMatch.Success)
            {
                AppendAssetTodoOnce(sb, ref todoAssetNoteAdded, config, todoItems);
                string fileKey = fileMatch.Groups[1].Value;
                string rawFilePath = fileMatch.Groups[2].Value;
                string filePath = ConvertAssetPath(rawFilePath);
                var kvPairs = ParseColonKeyValues(fileMatch.Groups[3].Value);

                string? origW = null, origH = null, newW = null, newH = null, row = null, col = null;
                var outParts = new List<string> { fileKey, filePath };

                foreach (var (key, values) in kvPairs)
                {
                    string v = values[0];
                    if (key.Equals("w", StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int rawW))
                    {
                        origW = v;
                        if (config.AutoScaleCanvas)
                            v = ScaleCanvas(rawW).ToString(CultureInfo.InvariantCulture);
                        else if (config.CanvasW.HasValue)
                            v = config.CanvasW.Value.ToString(CultureInfo.InvariantCulture);
                        newW = v;
                    }
                    else if (key.Equals("h", StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int rawH))
                    {
                        origH = v;
                        if (config.AutoScaleCanvas)
                            v = ScaleCanvas(rawH).ToString(CultureInfo.InvariantCulture);
                        else if (config.CanvasH.HasValue)
                            v = config.CanvasH.Value.ToString(CultureInfo.InvariantCulture);
                        newH = v;
                    }
                    else if (key.Equals("row", StringComparison.OrdinalIgnoreCase))
                    {
                        row = v;
                    }
                    else if (key.Equals("col", StringComparison.OrdinalIgnoreCase))
                    {
                        col = v;
                    }

                    outParts.Add(key);
                    outParts.Add(v);
                }

                string sizeInfo = (origW != null && origH != null)
                    ? (origW == newW && origH == newH ? $"{origW}x{origH}" : $"{origW}x{origH} -> {newW}x{newH}")
                    : string.Empty;
                string gridInfo = (row != null && col != null) ? $" | {row}x{col}" : string.Empty;
                deps.Images.Add(new ReferencedAsset(fileKey, rawFilePath, filePath, $"{sizeInfo}{gridInfo}".Trim(' ', '|'), IsCustomImagePath(rawFilePath)));

                if (config.IncludeTodoComments &&
                    config.OriginalW.HasValue && config.OriginalH.HasValue &&
                    origW != null && origH != null &&
                    (origW != config.OriginalW.Value.ToString(CultureInfo.InvariantCulture) ||
                     origH != config.OriginalH.Value.ToString(CultureInfo.InvariantCulture)))
                {
                    sb.Append($"// <<< TODO: 此圖集尺寸 ({origW}x{origH}) 與第一張不同，請核對對應區間影格的擴邊偏移 >>>\n");
                }

                sb.Append(string.Join(' ', outParts)).Append('\n');
                continue;
            }

            string[] tokens = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length >= 2)
            {
                string key = tokens[0].TrimEnd(':');
                if (key.EndsWith("sound", StringComparison.OrdinalIgnoreCase))
                {
                    string rawSound = tokens[1];
                    string convertedSound = ConvertSoundPath(rawSound);
                    deps.BmpSounds.Add(new ReferencedAsset(key, rawSound, convertedSound, "需轉 .mp3", IsCustomSoundPath(rawSound)));
                    sb.Append(key).Append(' ').Append(convertedSound).Append('\n');
                    continue;
                }
            }

            for (int t = 0; t < tokens.Length; t++)
            {
                if (tokens[t].EndsWith(':')) tokens[t] = tokens[t][..^1];
            }
            sb.Append(string.Join(' ', tokens)).Append('\n');
        }

        if (!hasName)
        {
            const string nameMsg = "確認物件名稱 (name)";
            todoItems.Add(nameMsg);
            if (config.IncludeTodoComments)
            {
                sb.Append($"// <<< TODO: {nameMsg} >>>\n");
            }
            sb.Append("name ").Append(config.InferredName).Append('\n');
        }

        if (config.IsCharacter)
        {
            const string limbMsg = "填入新版 16 行 limb_* 斷肢圖集定義 (格式: limb_xxx path w h row col start count)";
            const string bloodMsg = "填入 limb_head_blood_60 (60 組 x y 座標，空槽填 -1 -1)";
            const string weaponMsg = "填入 limb_hand_weapon (60 組 x y 座標，空槽填 -1 -1)";
            const string costMsg = "確認 resized 與 cost 數值";

            todoItems.Add(limbMsg);
            todoItems.Add(bloodMsg);
            todoItems.Add(weaponMsg);
            todoItems.Add(costMsg);

            if (config.IncludeTodoComments)
            {
                sb.Append($"// <<< TODO: {limbMsg} >>>\n");
                sb.Append("// limb_head sys/limb_xxx_head 1000 1000 5 7 0 35\n");
                sb.Append($"// <<< TODO: {bloodMsg} >>>\n");
                sb.Append("// limb_head_blood_60 ").Append(RepeatPair("-1 -1", 60)).Append('\n');
                sb.Append($"// <<< TODO: {weaponMsg} >>>\n");
                sb.Append("// limb_hand_weapon ").Append(RepeatPair("-1 -1", 60)).Append('\n');
                sb.Append($"// <<< TODO: {costMsg} >>>\n");
            }

            sb.Append("resized ").Append(config.AppliedResized).Append('\n');
            sb.Append("default_centerx ").Append(config.DefaultCenterX).Append('\n');
            sb.Append("default_centery ").Append(config.DefaultCenterY).Append('\n');
            sb.Append("cost 0\n");
        }
        else
        {
            const string resizedMsg = "確認 resized 數值 (無重繪原圖用 1，3 倍圖用 3)";
            todoItems.Add(resizedMsg);

            if (config.IncludeTodoComments)
            {
                sb.Append($"// <<< TODO: {resizedMsg} >>>\n");
            }

            sb.Append("resized ").Append(config.AppliedResized).Append('\n');
            sb.Append("default_centerx ").Append(config.DefaultCenterX).Append('\n');
            sb.Append("default_centery ").Append(config.DefaultCenterY).Append('\n');
        }

        sb.Append("bmp>\n");
    }

    private static void AppendAssetTodoOnce(
        StringBuilder sb,
        ref bool added,
        ResolvedConfig config,
        List<string> todoItems)
    {
        if (added) return;
        string msg = $"請將下方 sys/TODO_原名 改為新版實際檔名 (如 -r / _x3)，並核對圖集範圍 (file/row/col)，目前偏移 ({config.OffsetX}, {config.OffsetY})";
        todoItems.Add(msg);
        if (config.IncludeTodoComments)
        {
            sb.Append($"// <<< TODO: {msg} >>>\n");
        }
        added = true;
    }

    private static void AppendFrameSection(
        StringBuilder sb,
        string frameId,
        string displayName,
        List<string> frameLines,
        ResolvedConfig config,
        DependencyCollector deps)
    {
        sb.Append("<f ").Append(frameId).Append(' ').Append(displayName).Append('\n');
        int? parsedFrameId = int.TryParse(frameId, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fid) ? fid : null;

        var headerRawLines = new List<string>();
        string? soundPath = null;
        var subBlocks = new List<string>();

        int i = 0;
        while (i < frameLines.Count)
        {
            string trimmed = frameLines[i].Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                i++;
                continue;
            }

            if (trimmed.StartsWith("sound:", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("sound ", StringComparison.OrdinalIgnoreCase))
            {
                string rawSound = trimmed.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries)[1];
                soundPath = ConvertSoundPath(rawSound);
                deps.AddFrameSound(rawSound, soundPath);
                i++;
                continue;
            }

            if (SubBlockStarts.Contains(trimmed))
            {
                string startTag = trimmed.ToLowerInvariant();
                string endTag = startTag[..^1] + "_end:";
                var blockContent = new List<string>();

                i++;
                while (i < frameLines.Count && !frameLines[i].Trim().Equals(endTag, StringComparison.OrdinalIgnoreCase))
                {
                    string inner = frameLines[i].Trim();
                    if (!string.IsNullOrEmpty(inner)) blockContent.Add(inner);
                    i++;
                }
                i++;

                string convertedSub = ConvertSubBlock(startTag, string.Join(' ', blockContent), config, parsedFrameId, deps);
                if (!string.IsNullOrEmpty(convertedSub)) subBlocks.Add(convertedSub);
                continue;
            }

            headerRawLines.Add(trimmed);
            i++;
        }

        if (headerRawLines.Count > 0)
        {
            string headerLine = ConvertFrameHeader(string.Join(' ', headerRawLines), config);
            if (!string.IsNullOrEmpty(headerLine))
            {
                sb.Append("   ").Append(headerLine).Append('\n');
            }
        }

        if (!string.IsNullOrEmpty(soundPath))
        {
            sb.Append("   sound ").Append(soundPath).Append('\n');
        }

        foreach (string sub in subBlocks)
        {
            sb.Append("   ").Append(sub).Append('\n');
        }

        sb.Append("f>\n\n");
    }

    private static string ConvertFrameHeader(string rawHeader, ResolvedConfig config)
    {
        var kvPairs = ParseColonKeyValues(rawHeader);
        var outParts = new List<string>();

        foreach (var (key, values) in kvPairs)
        {
            string rawVal = values[0];

            if (key.Equals("pic", StringComparison.OrdinalIgnoreCase))
            {
                outParts.Add("pic");
                outParts.Add(rawVal);
                continue;
            }

            if (key.Equals("centerx", StringComparison.OrdinalIgnoreCase))
            {
                int newCx = int.Parse(rawVal, CultureInfo.InvariantCulture) + config.OffsetX;
                if (newCx != config.DefaultCenterX)
                {
                    outParts.Add("centerx");
                    outParts.Add(newCx.ToString(CultureInfo.InvariantCulture));
                }
                continue;
            }

            if (key.Equals("centery", StringComparison.OrdinalIgnoreCase))
            {
                int newCy = int.Parse(rawVal, CultureInfo.InvariantCulture) + config.OffsetY;
                if (newCy != config.DefaultCenterY)
                {
                    outParts.Add("centery");
                    outParts.Add(newCy.ToString(CultureInfo.InvariantCulture));
                }
                continue;
            }

            if (IsZero(rawVal)) continue;

            outParts.Add(key);
            outParts.Add(string.Join(' ', values));
        }

        return string.Join(' ', outParts);
    }

    private static string ConvertSubBlock(
        string startTag,
        string rawBody,
        ResolvedConfig config,
        int? frameId,
        DependencyCollector deps)
    {
        var kvPairs = ParseColonKeyValues(rawBody);
        var outParts = new List<string>();

        string shortTag = startTag switch
        {
            "bpoint:" => "bp",
            "wpoint:" => "w",
            "bdy:" => "b",
            "itr:" => "i",
            "cpoint:" => "c",
            "opoint:" => "o",
            _ => throw new InvalidOperationException($"未支援的子區塊: {startTag}")
        };

        outParts.Add($"<{shortTag}");

        foreach (var (key, values) in kvPairs)
        {
            if (shortTag == "c" && values.Count == 1 && values[0] == "-842150451")
            {
                continue;
            }

            if (shortTag == "o" &&
                key.Equals("oid", StringComparison.OrdinalIgnoreCase) &&
                frameId.HasValue &&
                int.TryParse(values[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int oid))
            {
                deps.AddObjectId(oid, frameId.Value);
            }

            if (key.Equals("x", StringComparison.OrdinalIgnoreCase))
            {
                outParts.Add("x");
                outParts.Add(AddOffset(values[0], config.OffsetX));
                continue;
            }

            if (key.Equals("y", StringComparison.OrdinalIgnoreCase))
            {
                outParts.Add("y");
                outParts.Add(AddOffset(values[0], config.OffsetY));
                continue;
            }

            bool alwaysKeep = key.Equals("kind", StringComparison.OrdinalIgnoreCase)
                           || key.Equals("w", StringComparison.OrdinalIgnoreCase)
                           || key.Equals("h", StringComparison.OrdinalIgnoreCase)
                           || key.Equals("oid", StringComparison.OrdinalIgnoreCase)
                           || key.Equals("weaponact", StringComparison.OrdinalIgnoreCase)
                           || values.Count > 1;

            if (!alwaysKeep && IsZero(values[0]))
            {
                continue;
            }

            outParts.Add(key);
            outParts.AddRange(values);
        }

        outParts.Add($"{shortTag}>");
        return string.Join(' ', outParts);
    }

    private static List<(string Key, List<string> Values)> ParseColonKeyValues(string text)
    {
        var result = new List<(string Key, List<string> Values)>();
        string[] tokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        string? currentKey = null;
        List<string>? currentValues = null;

        foreach (string token in tokens)
        {
            if (token.EndsWith(':'))
            {
                if (currentKey != null && currentValues != null && currentValues.Count > 0)
                {
                    result.Add((currentKey, currentValues));
                }
                currentKey = token[..^1];
                currentValues = new List<string>();
            }
            else if (currentValues != null)
            {
                currentValues.Add(token);
            }
        }

        if (currentKey != null && currentValues != null && currentValues.Count > 0)
        {
            result.Add((currentKey, currentValues));
        }

        return result;
    }

    private static string AddOffset(string rawNumber, int offset)
    {
        if (int.TryParse(rawNumber, NumberStyles.Integer, CultureInfo.InvariantCulture, out int intVal))
        {
            return (intVal + offset).ToString(CultureInfo.InvariantCulture);
        }

        if (double.TryParse(rawNumber, NumberStyles.Float, CultureInfo.InvariantCulture, out double dblVal))
        {
            return (dblVal + offset).ToString("G17", CultureInfo.InvariantCulture);
        }

        return rawNumber;
    }

    private static bool IsZero(string val) =>
        val == "0" || (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && d == 0.0);

    private static bool IsCustomImagePath(string raw)
    {
        string norm = raw.Trim().Replace('\\', '/');
        return !norm.StartsWith("sprite/sys/", StringComparison.OrdinalIgnoreCase)
            || !norm.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCustomSoundPath(string raw)
    {
        string norm = raw.Trim().Replace('\\', '/');
        if (!norm.StartsWith("data/", StringComparison.OrdinalIgnoreCase) ||
            !norm.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string inner = norm[5..^4];
        return inner.Contains('/');
    }

    private static string ConvertSoundPath(string raw)
    {
        string path = raw.Trim().Replace('\\', '/');
        if (path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^4];
        }
        else if (path.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^4];
        }

        int slashIdx = path.LastIndexOf('/');
        string fileName = slashIdx >= 0 ? path[(slashIdx + 1)..] : path;
        return "mp3/" + fileName;
    }

    private static string ConvertAssetPath(string raw)
    {
        string path = raw.Trim().Replace('\\', '/');
        if (path.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^4];
        }

        int slashIdx = path.LastIndexOf('/');
        string file = slashIdx >= 0 ? path[(slashIdx + 1)..] : path;
        return "sys/TODO_" + file;
    }

    private static string RepeatPair(string pair, int count) =>
        string.Join(' ', Enumerable.Repeat(pair, count));
}