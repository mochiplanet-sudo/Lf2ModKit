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

public sealed record BatchConvertFileReport(
    string InputFile,
    string OutputFile,
    bool Success,
    LegacyConvertResult? Result,
    string? ErrorMessage
);

public sealed record BatchConvertSummary(
    int TotalFiles,
    int SucceededFiles,
    IReadOnlyList<BatchConvertFileReport> Files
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
                i++; // skip <bmp_end>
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
                i++; // skip <frame_end>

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

    public static LegacyConvertResult ConvertFile(string inputFile, string outputFile, LegacyConvertOptions? options = null)
    {
        string sourceText = File.ReadAllText(inputFile, Encoding.UTF8);
        var effectiveOptions = (options ?? new LegacyConvertOptions()) with
        {
            InferredName = options?.InferredName ?? InferObjectNameFromFilePath(inputFile)
        };

        LegacyConvertResult result = ConvertText(sourceText, effectiveOptions);

        string? outDir = Path.GetDirectoryName(outputFile);
        if (!string.IsNullOrEmpty(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        File.WriteAllText(outputFile, result.Content, Utf8NoBom);
        return result;
    }

    public static BatchConvertSummary ConvertDirectory(string inputDir, string outputDir, LegacyConvertOptions? options = null)
    {
        if (!Directory.Exists(inputDir))
        {
            throw new DirectoryNotFoundException($"找不到來源資料夾：{inputDir}");
        }

        Directory.CreateDirectory(outputDir);
        string[] files = Directory.GetFiles(inputDir, "*.txt", SearchOption.TopDirectoryOnly);
        var reports = new List<BatchConvertFileReport>(files.Length);
        int succeeded = 0;

        foreach (string file in files)
        {
            string outFile = Path.Combine(outputDir, GetSuggestedOutputFileName(Path.GetFileName(file)));
            try
            {
                LegacyConvertResult res = ConvertFile(file, outFile, options);
                reports.Add(new BatchConvertFileReport(file, outFile, true, res, null));
                succeeded++;
            }
            catch (Exception ex)
            {
                reports.Add(new BatchConvertFileReport(file, outFile, false, null, ex.Message));
            }
        }

        return new BatchConvertSummary(files.Length, succeeded, reports);
    }

    public static (string ReportText, int TotalUniqueRefs) InspectDirectoryDependencies(string inputDir, LegacyConvertOptions? options = null)
    {
        if (!Directory.Exists(inputDir))
        {
            throw new DirectoryNotFoundException($"找不到來源資料夾：{inputDir}");
        }

        string[] files = Directory.GetFiles(inputDir, "*.txt", SearchOption.TopDirectoryOnly);
        var perFile = new List<(string FileName, LegacyDependencyReport Report)>(files.Length);

        foreach (string file in files)
        {
            try
            {
                string content = File.ReadAllText(file, Encoding.UTF8);
                var effectiveOptions = (options ?? new LegacyConvertOptions()) with
                {
                    InferredName = InferObjectNameFromFilePath(file)
                };
                LegacyConvertResult res = ConvertText(content, effectiveOptions);
                perFile.Add((Path.GetFileName(file), res.Dependencies));
            }
            catch
            {
                // 略過無法解析的非目標文字檔
            }
        }

        return FormatBatchDependencyReport(perFile);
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
                string customFlag = snd.IsCustomPath ? " [自訂路徑!]" : string.Empty;
                string detail = string.IsNullOrEmpty(snd.Detail) ? string.Empty : $"  ({snd.Detail})";
                sb.Append($"[{snd.Category}]{customFlag} {snd.OriginalPath}  ->  {snd.ConvertedPath}{detail}\n");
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

    public static (string ReportText, int TotalUniqueRefs) FormatBatchDependencyReport(
        IReadOnlyList<(string FileName, LegacyDependencyReport Report)> files)
    {
        var imgMap = new Dictionary<string, (string Category, string Original, string Converted, bool IsCustom, HashSet<string> Sources)>(StringComparer.OrdinalIgnoreCase);
        var sndMap = new Dictionary<string, (string Original, string Converted, bool IsCustom, HashSet<string> Sources)>(StringComparer.OrdinalIgnoreCase);
        var oidMap = new Dictionary<int, HashSet<string>>();

        foreach (var (fileName, report) in files)
        {
            foreach (ReferencedAsset img in report.Images)
            {
                string key = $"{img.Category}|{img.OriginalPath}";
                if (!imgMap.TryGetValue(key, out var entry))
                {
                    entry = (img.Category, img.OriginalPath, img.ConvertedPath, img.IsCustomPath, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                    imgMap[key] = entry;
                }
                entry.Sources.Add(fileName);
            }

            foreach (ReferencedAsset snd in report.Sounds)
            {
                string key = snd.OriginalPath;
                if (!sndMap.TryGetValue(key, out var entry))
                {
                    entry = (snd.OriginalPath, snd.ConvertedPath, snd.IsCustomPath, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                    sndMap[key] = entry;
                }
                entry.Sources.Add(fileName);
            }

            foreach (ReferencedObjectId obj in report.ObjectIds)
            {
                if (!oidMap.TryGetValue(obj.Oid, out var srcSet))
                {
                    srcSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    oidMap[obj.Oid] = srcSet;
                }
                srcSet.Add(fileName);
            }
        }

        var sb = new StringBuilder();
        AppendDependencyHeader(sb, $"批次彙整 ({files.Count} 個檔案)");

        sb.Append($"=== 圖檔引用 ({imgMap.Count} 項) ===\n");
        if (imgMap.Count == 0) sb.Append("（無）\n");
        foreach (var item in imgMap.Values)
        {
            string customFlag = item.IsCustom ? " [自訂路徑!]" : string.Empty;
            sb.Append($"[{item.Category}]{customFlag} {item.Original}  ->  {item.Converted}  (來源: {string.Join(", ", item.Sources.OrderBy(s => s))})\n");
        }

        sb.Append('\n');
        sb.Append($"=== 音效引用 ({sndMap.Count} 項，舊版 .wav 需轉為 .mp3) ===\n");
        if (sndMap.Count == 0) sb.Append("（無）\n");
        foreach (var item in sndMap.Values.OrderBy(v => v.Converted, StringComparer.OrdinalIgnoreCase))
        {
            string customFlag = item.IsCustom ? " [自訂路徑!]" : string.Empty;
            sb.Append($"[sound]{customFlag} {item.Original}  ->  {item.Converted}  (來源: {string.Join(", ", item.Sources.OrderBy(s => s))} | 需轉 .mp3)\n");
        }

        sb.Append('\n');
        sb.Append($"=== 關聯物件 ID / opoint ({oidMap.Count} 項) ===\n");
        if (oidMap.Count == 0) sb.Append("（無）\n");
        foreach (var kv in oidMap.OrderBy(k => k.Key))
        {
            sb.Append($"oid {kv.Key}  (引用者: {string.Join(", ", kv.Value.OrderBy(s => s))})\n");
        }

        return (sb.ToString(), imgMap.Count + sndMap.Count + oidMap.Count);
    }

    private static void AppendDependencyHeader(StringBuilder sb, string? sourceLabel)
    {
        if (!string.IsNullOrWhiteSpace(sourceLabel))
        {
            sb.Append($"來源：{sourceLabel}\n\n");
        }

        sb.Append("[路徑與補檔提醒]\n");
        sb.Append("- 新版 (LF2R) 預設將圖檔集中放進 sys/、音檔集中放進 mp3/（以下皆已自動收斂至 sys/ 與 mp3/）。\n");
        sb.Append("- 舊版音檔皆為 .wav，移植時請記得實際轉檔為 .mp3 放入 mp3/ 資料夾（設定檔內不寫副檔名）。\n");
        sb.Append("- 原版角與新版檔名或路徑有時不同；標記 [自訂路徑!] 代表原本不在 sprite\\sys\\ 或 data\\ 下，請留意搬移及檔名是否撞名。\n\n");
    }

    public static string GetSuggestedOutputFileName(string inputFileName)
    {
        if (inputFileName.StartsWith("old_", StringComparison.OrdinalIgnoreCase))
        {
            return "new_" + inputFileName[4..];
        }

        string ext = Path.GetExtension(inputFileName);
        string stem = Path.GetFileNameWithoutExtension(inputFileName);
        if (stem.EndsWith(".dat", StringComparison.OrdinalIgnoreCase))
        {
            string baseName = stem[..^4];
            return $"{baseName}_new.dat{ext}";
        }

        return $"{stem}_new{ext}";
    }

    public static string InferObjectNameFromFilePath(string filePath)
    {
        string stem = Path.GetFileNameWithoutExtension(filePath);
        if (stem.EndsWith(".dat", StringComparison.OrdinalIgnoreCase)) stem = stem[..^4];
        if (stem.StartsWith("old_", StringComparison.OrdinalIgnoreCase)) stem = stem[4..];
        if (stem.EndsWith("-r", StringComparison.OrdinalIgnoreCase)) stem = stem[..^2];
        return string.IsNullOrWhiteSpace(stem) ? "object" : stem;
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
                string converted = ConvertAssetPath(val, AssetKind.Head);
                deps.Images.Add(new ReferencedAsset("head", val, converted, null, IsCustomImagePath(val)));
                sb.Append("head ").Append(converted).Append('\n');
                continue;
            }

            if (line.StartsWith("small:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("small ", StringComparison.OrdinalIgnoreCase))
            {
                AppendAssetTodoOnce(sb, ref todoAssetNoteAdded, config, todoItems);
                string val = line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries)[1];
                string converted = ConvertAssetPath(val, AssetKind.Small);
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
                string filePath = ConvertAssetPath(rawFilePath, AssetKind.Sheet);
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
        string msg = $"確認新版重繪圖檔路徑 (-r / _x3)、圖集範圍 (file/row/col)，目前套用偏移 ({config.OffsetX}, {config.OffsetY})";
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
                i++; // skip *_end:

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

    private enum AssetKind { Head, Small, Sheet }

    private static string ConvertAssetPath(string raw, AssetKind kind)
    {
        string path = raw.Trim().Replace('\\', '/');
        if (path.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^4];
        }

        int slashIdx = path.LastIndexOf('/');
        string file = slashIdx >= 0 ? path[(slashIdx + 1)..] : path;

        string renamed = kind switch
        {
            AssetKind.Head => file + "-r",
            AssetKind.Small => file + "_x3",
            AssetKind.Sheet => InsertRBeforeLastUnderscore(file),
            _ => file
        };

        return "sys/" + renamed;
    }

    private static string InsertRBeforeLastUnderscore(string file)
    {
        int underscoreIdx = file.LastIndexOf('_');
        return underscoreIdx > 0
            ? $"{file[..underscoreIdx]}-r{file[underscoreIdx..]}"
            : $"{file}-r";
    }

    private static string RepeatPair(string pair, int count) =>
        string.Join(' ', Enumerable.Repeat(pair, count));
}