using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lf2ModKit.Core.BgEditor;
using Lf2ModKit.Core.Common;
using Lf2ModKit.Core.FrameInspector;
using Lf2ModKit.Core.IdRegistry;
using Lf2ModKit.Core.StageEditor;
using SkiaSharp;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Lf2ModKit.Core.ModAnalyzer;

public static class ModAnalyzerService
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
    private static readonly int[] ReservedJumpIds = [0, 999, 1000, 1200];
    private static readonly string[] ImageExtensions = [".png", ".bmp", ".webp", ".jpg", ".jpeg"];
    private static readonly string[] AudioExtensions = [".mp3", ".wav", ".ogg"];
    private static readonly string[] ScanRootFolders = ["_res_data", "_res_pngs", "_res_bg", "mp3"];

    private static readonly Regex IdTokenRegex = new(@"\b(id:\s*)(-?\d+)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TypeTokenRegex = new(@"\btype:\s*(-?\d+)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex FileTokenRegex = new(@"\bfile:\s*(\S+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex StanceLineRegex = new(@"^x9_stance\([^)]*\):?\s+(\S+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SystemMp3NumberRegex = new(@"^0*(\d+)$", RegexOptions.Compiled);

    public static string WhitelistFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lf2ModKit",
        "mod_analyzer_whitelist.json");
    
    public static string VanillaBaselineFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lf2ModKit",
        "mod_analyzer_vanilla_baseline.json");

    public static ModVanillaBaselineSummary GetBaselineSummary()
    {
        var baseline = LoadBaseline();
        return baseline == null
            ? new ModVanillaBaselineSummary(false, null, string.Empty, 0)
            : new ModVanillaBaselineSummary(true, baseline.CreatedAtUtc, baseline.SourcePath, baseline.Entries.Count);
    }

    public static ModVanillaBaseline? LoadBaseline()
    {
        try
        {
            if (!File.Exists(VanillaBaselineFilePath))
                return null;

            string json = File.ReadAllText(VanillaBaselineFilePath, Encoding.UTF8);
            var baseline = JsonSerializer.Deserialize<ModVanillaBaseline>(json);
            if (baseline == null || baseline.Entries == null || baseline.Entries.Count == 0)
                return null;
            return baseline;
        }
        catch
        {
            return null;
        }
    }

    public static bool ClearBaseline()
    {
        try
        {
            if (!File.Exists(VanillaBaselineFilePath))
                return false;
            File.Delete(VanillaBaselineFilePath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static ModVanillaBaselineSummary BuildAndSaveVanillaBaseline(string selectedPath, IProgress<string>? progress = null)
    {
        if (string.IsNullOrWhiteSpace(selectedPath) || !Directory.Exists(selectedPath))
            throw new DirectoryNotFoundException("找不到指定的乾淨資料夾。");

        string appRootDir;
        if (IdRegistryService.TryResolveDataTxt(selectedPath, out _, out string resolvedRoot))
        {
            appRootDir = resolvedRoot;
        }
        else
        {
            string? dir = selectedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string dirName = Path.GetFileName(dir);
            if (dirName.Equals("_res_data", StringComparison.OrdinalIgnoreCase) ||
                dirName.Equals("data", StringComparison.OrdinalIgnoreCase))
            {
                dir = Directory.GetParent(dir)?.FullName ?? dir;
            }
            appRootDir = dir;
        }

        if (!ScanRootFolders.Any(f => Directory.Exists(Path.Combine(appRootDir, f))))
            throw new InvalidOperationException("資料夾內找不到 _res_data / _res_pngs / _res_bg / mp3，請確認選擇的是 LF2R 的 app 資料夾。");

        progress?.Report("正在盤點乾淨本體資源檔案...");
        var diskFiles = ScanDiskInventory(appRootDir);
        var entries = new List<ModVanillaFileEntry>(diskFiles.Count);

        int idx = 0;
        int total = diskFiles.Count;
        foreach (var disk in diskFiles.Values.OrderBy(d => d.NormRel, StringComparer.OrdinalIgnoreCase))
        {
            idx++;
            if (idx == 1 || idx % 40 == 0 || idx == total)
                progress?.Report($"正在計算原版指紋 ({idx} / {total})：{disk.NormRel}");

            string sha = ComputeSha256Hex(disk.FullPath);
            entries.Add(new ModVanillaFileEntry(disk.NormRel, disk.SizeBytes, sha));
        }

        var baseline = new ModVanillaBaseline(DateTime.UtcNow, appRootDir, entries);
        string? outDir = Path.GetDirectoryName(VanillaBaselineFilePath);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);

        string json = JsonSerializer.Serialize(baseline, new JsonSerializerOptions { WriteIndented = false });
        File.WriteAllText(VanillaBaselineFilePath, json, Utf8NoBom);

        return new ModVanillaBaselineSummary(true, baseline.CreatedAtUtc, baseline.SourcePath, entries.Count);
    }

    private static string ComputeSha256Hex(string filePath)
    {
        using FileStream fs = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static ModVanillaStatus ComputeObjectVanillaStatus(
        bool fileExists,
        string? resolvedTxtPath,
        IReadOnlyList<string> directAssetPaths,
        Dictionary<string, ModVanillaStatus> assetVanillaByFullPath,
        bool hasBaseline)
    {
        if (!hasBaseline)
            return ModVanillaStatus.NoBaseline;

        if (!fileExists || string.IsNullOrWhiteSpace(resolvedTxtPath))
            return ModVanillaStatus.ModAdded;

        var txtStatus = assetVanillaByFullPath.GetValueOrDefault(resolvedTxtPath, ModVanillaStatus.ModAdded);
        if (txtStatus == ModVanillaStatus.ModAdded)
            return ModVanillaStatus.ModAdded;

        if (txtStatus == ModVanillaStatus.VanillaModified)
            return ModVanillaStatus.VanillaModified;

        foreach (string assetPath in directAssetPaths)
        {
            var st = assetVanillaByFullPath.GetValueOrDefault(assetPath, ModVanillaStatus.NoBaseline);
            if (st is ModVanillaStatus.ModAdded or ModVanillaStatus.VanillaModified)
                return ModVanillaStatus.VanillaModified;
        }

        return ModVanillaStatus.VanillaUnchanged;
    }

    public static List<string> LoadWhitelist()
    {
        try
        {
            if (!File.Exists(WhitelistFilePath))
                return new List<string>();

            string json = File.ReadAllText(WhitelistFilePath, Encoding.UTF8);
            var list = JsonSerializer.Deserialize<List<string>>(json);
            return list?
                .Select(NormalizeRelPath)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList() ?? new List<string>();
        }
        catch
        {
            return new List<string>();
        }
    }

    public static void SaveWhitelist(IEnumerable<string> rules)
    {
        string? dir = Path.GetDirectoryName(WhitelistFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var cleaned = rules
            .Select(NormalizeRelPath)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();

        string json = JsonSerializer.Serialize(cleaned, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(WhitelistFilePath, json, Utf8NoBom);
    }

    public static bool AddWhitelistRule(string rule)
    {
        string norm = NormalizeRelPath(rule);
        if (string.IsNullOrWhiteSpace(norm)) return false;

        var list = LoadWhitelist();
        if (list.Contains(norm, StringComparer.OrdinalIgnoreCase))
            return false;

        list.Add(norm);
        SaveWhitelist(list);
        return true;
    }

    public static bool RemoveWhitelistRule(string rule)
    {
        string norm = NormalizeRelPath(rule);
        var list = LoadWhitelist();
        int removed = list.RemoveAll(r => string.Equals(r, norm, StringComparison.OrdinalIgnoreCase));
        if (removed == 0) return false;
        SaveWhitelist(list);
        return true;
    }

    public static ModScanReport AnalyzeFolder(string selectedPath, IProgress<string>? progress = null)
    {
        if (!IdRegistryService.TryResolveDataTxt(selectedPath, out string dataTxtPath, out string appRootDir))
        {
            return new ModScanReport(
                IsValid: false,
                Message: "找不到 _data.txt（或 data.txt），請選擇 LF2R 的 app 或 _res_data 資料夾。",
                AppRootDir: string.Empty,
                DataTxtPath: string.Empty,
                StageTxtPath: null,
                Objects: Array.Empty<ModObjectSummary>(),
                AllAssets: Array.Empty<ModAssetInventoryItem>(),
                OrphanAssets: Array.Empty<ModAssetInventoryItem>(),
                WhitelistRules: LoadWhitelist(),
                TotalErrorCount: 0,
                TotalWarningCount: 0,
                TotalNameMismatchCount: 0,
                UsedAssetCount: 0,
                OrphanCount: 0,
                BaselineSummary: GetBaselineSummary());
        }

        progress?.Report("正在盤點資源目錄實檔...");
        var diskFilesByNormRel = ScanDiskInventory(appRootDir);
        var baseline = LoadBaseline();
        var baselineSummary = baseline == null
            ? new ModVanillaBaselineSummary(false, null, string.Empty, 0)
            : new ModVanillaBaselineSummary(true, baseline.CreatedAtUtc, baseline.SourcePath, baseline.Entries.Count);

        var assetVanillaByFullPath = new Dictionary<string, ModVanillaStatus>(StringComparer.OrdinalIgnoreCase);
        if (baseline != null)
        {
            progress?.Report("正在比對 Steam 原版基準指紋...");
            var baselineMap = new Dictionary<string, ModVanillaFileEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in baseline.Entries)
                baselineMap.TryAdd(entry.RelativePath, entry);

            foreach (var disk in diskFilesByNormRel.Values)
            {
                if (!baselineMap.TryGetValue(disk.NormRel, out var baseEntry))
                {
                    assetVanillaByFullPath[disk.FullPath] = ModVanillaStatus.ModAdded;
                }
                else if (disk.SizeBytes != baseEntry.FileSizeBytes)
                {
                    assetVanillaByFullPath[disk.FullPath] = ModVanillaStatus.VanillaModified;
                }
                else
                {
                    string curHash = ComputeSha256Hex(disk.FullPath);
                    assetVanillaByFullPath[disk.FullPath] = string.Equals(curHash, baseEntry.Sha256, StringComparison.OrdinalIgnoreCase)
                        ? ModVanillaStatus.VanillaUnchanged
                        : ModVanillaStatus.VanillaModified;
                }
            }
        }
        var usageMap = new Dictionary<string, List<ModFileUsageRef>>(StringComparer.OrdinalIgnoreCase);

        void MarkUsed(string? fullPath, string sourceKind, string sourceName, string sourceFilePath, string detail)
        {
            if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
                return;

            string rel = NormalizeRelPath(Path.GetRelativePath(appRootDir, fullPath));
            if (!diskFilesByNormRel.TryGetValue(rel, out var diskEntry))
            {
                // 若該檔案剛好在四個掃描目錄之外，不納入孤兒盤點，但記錄實際磁碟路徑
                return;
            }

            if (!usageMap.TryGetValue(diskEntry.NormRel, out var list))
            {
                list = new List<ModFileUsageRef>();
                usageMap[diskEntry.NormRel] = list;
            }

            bool dup = list.Any(r =>
                string.Equals(r.SourceFilePath, sourceFilePath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.Detail, detail, StringComparison.OrdinalIgnoreCase));
            if (!dup)
            {
                list.Add(new ModFileUsageRef(sourceKind, sourceName, sourceFilePath, detail));
            }
        }

        // _data.txt 本身永遠視為使用中
        MarkUsed(dataTxtPath, "系統核心", "_data.txt", dataTxtPath, "主設定索引");

        string dataRaw = File.ReadAllText(dataTxtPath, Encoding.UTF8);
        string[] dataLines = SplitLines(dataRaw);
        var rawObjects = ParseDataTxtObjects(dataLines);

        // <file_editing> 內宣告檔（如 nothing.txt）視為系統使用中
        foreach (string feRel in ParseFileEditingEntries(dataLines))
        {
            string? resolved = ResolveTxtFileWithRealCase(appRootDir, Path.GetDirectoryName(dataTxtPath)!, feRel, diskFilesByNormRel);
            MarkUsed(resolved, "系統設定", "_data.txt <file_editing>", dataTxtPath, feRel);
        }

        var activeBgDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. 解析 <background> 及其所有背景圖層
        progress?.Report("正在掃描 <background> 與地圖圖層...");
        var bgEntries = Lf2rBgParser.ParseDataBackgrounds(dataTxtPath, includeCommented: false);
        foreach (var bg in bgEntries)
        {
            string? bgTxtPath = ResolveBgTxtWithRealCase(bg.FilePath, appRootDir, diskFilesByNormRel);
            if (bgTxtPath == null) continue;
            string? bgDir = Path.GetDirectoryName(bgTxtPath);
            if (!string.IsNullOrEmpty(bgDir)) activeBgDirs.Add(bgDir);

            MarkUsed(bgTxtPath, "背景設定", $"BG {bg.Id}", dataTxtPath, bg.FilePath);
            try
            {
                Lf2rBgDocument bgDoc = Lf2rBgParser.ParseFile(bgTxtPath);
                string bgName = string.IsNullOrWhiteSpace(bgDoc.Name) ? Path.GetFileNameWithoutExtension(bgTxtPath) : bgDoc.Name;

                if (!string.IsNullOrWhiteSpace(bgDoc.ShadowPath))
                {
                    string? shadowFull = Lf2rBgParser.ResolveAssetImagePath(bgDoc.ShadowPath, bgTxtPath, appRootDir);
                    MarkUsed(shadowFull, "背景圖層", $"BG {bg.Id} ({bgName})", bgTxtPath, $"shadow: {bgDoc.ShadowPath}");
                }

                for (int li = 0; li < bgDoc.Layers.Count; li++)
                {
                    var layer = bgDoc.Layers[li];
                    if (layer.RectColor565.HasValue || string.IsNullOrWhiteSpace(layer.ImagePath))
                        continue;

                    string? imgFull = Lf2rBgParser.ResolveAssetImagePath(layer.ImagePath, bgTxtPath, appRootDir);
                    MarkUsed(imgFull, "背景圖層", $"BG {bg.Id} ({bgName})", bgTxtPath, $"layer #{li + 1}: {layer.ImagePath}");
                }
            }
            catch
            {
                // 背景解析錯誤不中斷全資料夾掃描
            }
        }

        // 2. 解析 _stage.txt（若存在）
        string? stageTxtPath = ResolveStageTxtPath(appRootDir, Path.GetDirectoryName(dataTxtPath)!, diskFilesByNormRel);
        var stageRefsByObjectId = new Dictionary<int, List<ModReverseRefItem>>();
        if (stageTxtPath != null && File.Exists(stageTxtPath))
        {
            progress?.Report("正在掃描 _stage.txt 關卡引用與 BGM...");
            MarkUsed(stageTxtPath, "關卡設定", Path.GetFileName(stageTxtPath), stageTxtPath, "關卡配置主檔");
            try
            {
                Lf2rStageDocument stageDoc = Lf2rStageParser.ParseStageFile(stageTxtPath);
                foreach (var stage in stageDoc.Stages)
                {
                    for (int pi = 0; pi < stage.Phases.Count; pi++)
                    {
                        var phase = stage.Phases[pi];
                        if (!string.IsNullOrWhiteSpace(phase.Music))
                        {
                            string? musicFull = ResolveAudioWithRealCase(appRootDir, phase.Music, diskFilesByNormRel);
                            MarkUsed(musicFull, "關卡音樂", $"Stage {stage.Id} Phase {pi + 1}", stageTxtPath, $"music: {phase.Music}");
                        }

                        foreach (var sp in phase.Spawns)
                        {
                            if (sp.Id is 1000 or 3000) continue; // LF2R 內建隨機主角/隨機雜兵
                            if (!stageRefsByObjectId.TryGetValue(sp.Id, out var sList))
                            {
                                sList = new List<ModReverseRefItem>();
                                stageRefsByObjectId[sp.Id] = sList;
                            }
                            bool exists = sList.Any(x => x.Detail.Contains($"Stage {stage.Id} Phase {pi + 1}", StringComparison.Ordinal));
                            if (!exists)
                            {
                                sList.Add(new ModReverseRefItem(
                                    SourceKind: "關卡",
                                    SourceObjectId: null,
                                    SourceName: string.IsNullOrWhiteSpace(stage.Comment) ? $"Stage {stage.Id}" : $"Stage {stage.Id} ({stage.Comment})",
                                    SourceFileName: Path.GetFileName(stageTxtPath),
                                    SourceFilePath: stageTxtPath,
                                    Detail: $"Stage {stage.Id} Phase {pi + 1} 出怪 (id {sp.Id})"));
                            }
                        }
                    }
                }
            }
            catch
            {
                // 關卡解析異常不中斷總覽
            }
        }

        // 2.5 掃描 app 頂層遊戲腳本 (.js / .html) 引用的系統音檔與圖資
        progress?.Report("正在掃描遊戲主程式腳本引用...");
        ScanEngineScriptReferences(appRootDir, diskFilesByNormRel, MarkUsed);

        // 3. 解析每個 <object>
        var parsedObjects = new List<WorkingObjectData>(rawObjects.Count);
        var assetSharingMap = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < rawObjects.Count; i++)
        {
            RawDataObject rawObj = rawObjects[i];
            progress?.Report($"分析物件與圖資 ({i + 1} / {rawObjects.Count})：{Path.GetFileName(rawObj.FileRef)}");

            string? resolvedTxtPath = ResolveTxtFileWithRealCase(appRootDir, Path.GetDirectoryName(dataTxtPath)!, rawObj.FileRef, diskFilesByNormRel);
            bool fileExists = resolvedTxtPath != null && File.Exists(resolvedTxtPath);
            string stem = Path.GetFileNameWithoutExtension(resolvedTxtPath ?? rawObj.FileRef);

            if (!fileExists)
            {
                var missingIssues = new List<ModHealthIssue>
                {
                    new(ModHealthSeverity.Error, "實檔遺失", "_data.txt", $"找不到物件設定檔：{rawObj.FileRef}")
                };
                var missingConsistency = new List<ModNameConsistencyItem>
                {
                    new("data_file", "_data.txt file:", rawObj.FileRef, rawObj.FileRef, false, false, "對應的 .txt 檔案不存在", dataTxtPath, Array.Empty<string>())
                };

                parsedObjects.Add(new WorkingObjectData(
                    Raw: rawObj,
                    ResolvedTxtPath: resolvedTxtPath,
                    FileExists: false,
                    ObjectName: !string.IsNullOrWhiteSpace(rawObj.Comment) ? rawObj.Comment : stem,
                    DataFileStem: stem,
                    FormatLabel: "未知",
                    ParsedDoc: null,
                    SpriteRootDir: null,
                    BmpExtras: new BmpExtraAssets(null, null, Array.Empty<StanceAssetDef>(), Array.Empty<string>()),
                    SheetRefs: Array.Empty<ModObjectSheetRef>(),
                    DirectAssetPaths: Array.Empty<string>(),
                    DirectOidRefs: Array.Empty<(int FrameId, int Oid, int? Action, bool IsReboundSelf)>(),
                    Issues: missingIssues,
                    ConsistencyItems: missingConsistency,
                    ThumbnailBytes: null));
                continue;
            }

            MarkUsed(resolvedTxtPath, "物件設定", $"[{rawObj.Id}] {stem}", dataTxtPath, $"_data.txt id: {rawObj.Id}");

            string rawText = File.ReadAllText(resolvedTxtPath!, Encoding.UTF8);
            Lf2ParsedDocument? parsedDoc = null;
            var issues = new List<ModHealthIssue>();
            var consistency = new List<ModNameConsistencyItem>();
            var sheetRefs = new List<ModObjectSheetRef>();
            var directAssets = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { resolvedTxtPath! };
            var directOidRefs = new List<(int FrameId, int Oid, int? Action, bool IsReboundSelf)>();
            string? spriteRoot = null;
            var bmpExtras = ParseBmpExtraAssets(rawText);

            try
            {
                parsedDoc = Lf2DataParser.Parse(rawText);
            }
            catch (Exception ex)
            {
                issues.Add(new ModHealthIssue(ModHealthSeverity.Error, "解析錯誤", Path.GetFileName(resolvedTxtPath!), $"解析 .txt 失敗：{ex.Message}"));
            }

            string objectName = parsedDoc != null &&
                                !string.IsNullOrWhiteSpace(parsedDoc.Header.Name) &&
                                !parsedDoc.Header.Name.Equals("Unknown", StringComparison.OrdinalIgnoreCase)
                ? parsedDoc.Header.Name
                : (!string.IsNullOrWhiteSpace(rawObj.Comment) ? rawObj.Comment : stem);

            if (parsedDoc != null)
            {
                spriteRoot = ResolveSpriteRoot(appRootDir, resolvedTxtPath!, parsedDoc.Header);

                // 檢查 _data.txt file: 路徑與實際檔名是否一致（含大小寫）
                string expectedRelNoExt = NormalizeRelPath(Path.Combine(
                    Path.GetRelativePath(appRootDir, Path.GetDirectoryName(resolvedTxtPath!)!),
                    Path.GetFileNameWithoutExtension(resolvedTxtPath!)));
                string declaredDataRel = NormalizeRelPath(rawObj.FileRef);
                string declaredNoExt = declaredDataRel.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                    ? declaredDataRel[..^4]
                    : declaredDataRel;
                bool dataRefExact = string.Equals(declaredNoExt, expectedRelNoExt, StringComparison.Ordinal);
                consistency.Add(new ModNameConsistencyItem(
                    FieldKind: "data_file",
                    TargetLabel: "_data.txt file:",
                    CurrentValue: rawObj.FileRef,
                    ExpectedValue: expectedRelNoExt,
                    IsMatch: dataRefExact,
                    IsAdvisoryOnly: false,
                    Detail: dataRefExact ? "路徑與實際 .txt 檔名完全一致" : "路徑或大小寫與實際 .txt 檔名不一致",
                    TargetFilePath: resolvedTxtPath,
                    SharedByFiles: Array.Empty<string>()));

                // <bmp> name（建議性比對：僅供識別與連動改名，不視為錯誤）
                bool bmpNameLooksRelated = !string.IsNullOrWhiteSpace(parsedDoc.Header.Name) &&
                                           !parsedDoc.Header.Name.Equals("Unknown", StringComparison.OrdinalIgnoreCase);
                string stemBase = stem.EndsWith("-r", StringComparison.OrdinalIgnoreCase) ? stem[..^2] : stem;
                bool bmpNameAdvisoryMatch = bmpNameLooksRelated &&
                    (string.Equals(parsedDoc.Header.Name, stemBase, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(parsedDoc.Header.Name, stem, StringComparison.OrdinalIgnoreCase));
                consistency.Add(new ModNameConsistencyItem(
                    FieldKind: "bmp_name",
                    TargetLabel: "<bmp> name",
                    CurrentValue: parsedDoc.Header.Name,
                    ExpectedValue: stemBase,
                    IsMatch: bmpNameAdvisoryMatch,
                    IsAdvisoryOnly: true,
                    Detail: bmpNameLooksRelated ? "設定檔顯示名稱（原版常不含 -r，可依需要修改）" : "未設定物件名稱 (Unknown)",
                    TargetFilePath: resolvedTxtPath,
                    SharedByFiles: Array.Empty<string>()));

                // 收集 <bmp> sheets（含 x9_stance）
                var allSheetDefs = new List<(Lf2SpriteSheetDef Def, bool IsStance)>();
                foreach (var s in parsedDoc.Header.Sheets)
                    allSheetDefs.Add((s, false));
                foreach (var st in bmpExtras.Stances)
                    allSheetDefs.Add((new Lf2SpriteSheetDef(st.StartPic, st.EndPic, st.RawPath, 90, 90, 4, 1), true));

                bool isRemastered = parsedDoc.Format == Lf2DataFormat.Remastered;
                foreach (var (sheet, isStance) in allSheetDefs)
                {
                    string? pngPath = ResolveSpriteImageWithRealCase(spriteRoot, appRootDir, sheet.Path, diskFilesByNormRel);
                    string? jsonPath = ResolveSpriteJsonWithRealCase(spriteRoot, appRootDir, sheet.Path, diskFilesByNormRel);
                    bool pngExists = pngPath != null && File.Exists(pngPath);
                    bool jsonExists = jsonPath != null && File.Exists(jsonPath);

                    sheetRefs.Add(new ModObjectSheetRef(sheet.StartPic, sheet.EndPic, sheet.Path, pngPath, jsonPath, pngExists, jsonExists, isStance));

                    if (pngExists)
                    {
                        directAssets.Add(pngPath!);
                        MarkUsed(pngPath, "物件圖集", $"[{rawObj.Id}] {objectName}", resolvedTxtPath!, $"{(isStance ? "x9_stance" : $"file({sheet.StartPic}-{sheet.EndPic})")}: {sheet.Path}");
                        TrackSharing(assetSharingMap, pngPath!, resolvedTxtPath!);
                    }
                    else
                    {
                        issues.Add(new ModHealthIssue(ModHealthSeverity.Error, "實檔遺失", $"<bmp> {sheet.Path}", $"找不到圖檔：{sheet.Path}"));
                    }

                    if (jsonExists)
                    {
                        directAssets.Add(jsonPath!);
                        MarkUsed(jsonPath, "圖集 JSON", $"[{rawObj.Id}] {objectName}", resolvedTxtPath!, $"{sheet.Path}.json");
                        TrackSharing(assetSharingMap, jsonPath!, resolvedTxtPath!);
                    }
                    else if (isRemastered && !isStance)
                    {
                        issues.Add(new ModHealthIssue(ModHealthSeverity.Warning, "實檔遺失", $"<bmp> {sheet.Path}", $"缺少 LF2R 圖集設定檔：{Path.GetFileNameWithoutExtension(sheet.Path)}.json"));
                    }

                    // 檢查 <bmp> 圖集路徑檔名 vs 實際檔名大小寫
                    if (pngExists)
                    {
                        string declaredStem = Path.GetFileNameWithoutExtension(sheet.Path);
                        string actualPngStem = Path.GetFileNameWithoutExtension(pngPath!);
                        bool pathCaseOk = string.Equals(declaredStem, actualPngStem, StringComparison.Ordinal);
                        consistency.Add(new ModNameConsistencyItem(
                            FieldKind: "sheet_path",
                            TargetLabel: isStance ? "x9_stance 圖檔" : $"file({sheet.StartPic}-{sheet.EndPic})",
                            CurrentValue: sheet.Path,
                            ExpectedValue: NormalizeRelPath(Path.Combine(Path.GetDirectoryName(sheet.Path) ?? "sys", actualPngStem)),
                            IsMatch: pathCaseOk,
                            IsAdvisoryOnly: false,
                            Detail: pathCaseOk ? "圖檔路徑與實際 .png 檔名一致" : "圖檔路徑與實際 .png 檔名大小寫不一致",
                            TargetFilePath: pngPath,
                            SharedByFiles: Array.Empty<string>()));
                    }

                    // 若圖集有 JSON，檢查 meta.image、鍵名規則、以及切框是否超出 PNG 寬高
                    if (jsonExists && !isStance)
                    {
                        ValidateAtlasJson(
                            jsonPath!,
                            pngPath,
                            stem,
                            sheet,
                            issues,
                            consistency);
                    }

                    // 檢查圖集自身 start-end 與 row*col 是否矛盾
                    if (!isStance && sheet.EndPic >= sheet.StartPic)
                    {
                        int declaredSlots = sheet.EndPic - sheet.StartPic + 1;
                        int gridSlots = sheet.Row * sheet.Col;
                        if (declaredSlots > gridSlots)
                        {
                            issues.Add(new ModHealthIssue(
                                ModHealthSeverity.Warning,
                                "pic 越界",
                                $"file({sheet.StartPic}-{sheet.EndPic})",
                                $"宣告格數 ({declaredSlots}) 超過 row({sheet.Row})×col({sheet.Col}) = {gridSlots} 格"));
                        }
                    }
                }

                // head / small / limb_* 圖片引用標記
                void MarkOptionalImageRef(string label, string? relImgPath, bool warnIfMissing)
                {
                    if (string.IsNullOrWhiteSpace(relImgPath)) return;
                    string? imgFull = ResolveSpriteImageWithRealCase(spriteRoot, appRootDir, relImgPath, diskFilesByNormRel);
                    string? jsonFull = ResolveSpriteJsonWithRealCase(spriteRoot, appRootDir, relImgPath, diskFilesByNormRel);
                    if (imgFull != null)
                    {
                        directAssets.Add(imgFull);
                        MarkUsed(imgFull, "物件圖資", $"[{rawObj.Id}] {objectName}", resolvedTxtPath!, $"{label}: {relImgPath}");
                        TrackSharing(assetSharingMap, imgFull, resolvedTxtPath!);
                    }
                    else if (warnIfMissing)
                    {
                        issues.Add(new ModHealthIssue(ModHealthSeverity.Warning, "實檔遺失", $"<bmp> {label}", $"找不到圖檔：{relImgPath}"));
                    }

                    if (jsonFull != null)
                    {
                        directAssets.Add(jsonFull);
                        MarkUsed(jsonFull, "物件圖資 JSON", $"[{rawObj.Id}] {objectName}", resolvedTxtPath!, $"{label} JSON: {relImgPath}");
                        TrackSharing(assetSharingMap, jsonFull, resolvedTxtPath!);
                    }
                }

                MarkOptionalImageRef("head", bmpExtras.HeadPath, warnIfMissing: rawObj.TypeCode == 0);
                MarkOptionalImageRef("small", bmpExtras.SmallPath, warnIfMissing: rawObj.TypeCode == 0);
                foreach (string limbPath in bmpExtras.LimbPaths)
                    MarkOptionalImageRef("limb", limbPath, warnIfMissing: false);

                // weapon_*_sound & frame sound 檢查
                void CheckSoundRef(string loc, string? soundRef)
                {
                    if (string.IsNullOrWhiteSpace(soundRef)) return;
                    string? soundFull = ResolveAudioWithRealCase(appRootDir, soundRef, diskFilesByNormRel);
                    if (soundFull != null)
                    {
                        directAssets.Add(soundFull);
                        MarkUsed(soundFull, "物件音效", $"[{rawObj.Id}] {objectName}", resolvedTxtPath!, $"{loc}: {soundRef}");
                        TrackSharing(assetSharingMap, soundFull, resolvedTxtPath!);
                    }
                    else
                    {
                        issues.Add(new ModHealthIssue(ModHealthSeverity.Error, "實檔遺失", loc, $"找不到音效檔：{soundRef}"));
                    }
                }

                CheckSoundRef("<bmp> weapon_hit_sound", parsedDoc.Header.WeaponHitSound);
                CheckSoundRef("<bmp> weapon_drop_sound", parsedDoc.Header.WeaponDropSound);
                CheckSoundRef("<bmp> weapon_broken_sound", parsedDoc.Header.WeaponBrokenSound);

                var validFrameIds = new HashSet<int>(parsedDoc.Frames.Select(f => f.Id));
                foreach (var frame in parsedDoc.Frames)
                {
                    if (!string.IsNullOrWhiteSpace(frame.Sound))
                        CheckSoundRef($"f{frame.Id} sound", frame.Sound);

                    // pic 越界檢查（嚴格沿用 Lf2DataParser 解析出的 Header.Sheets 與 Frame.Pic）
                    if (parsedDoc.Header.Sheets.Count > 0)
                    {
                        Lf2SpriteSheetDef? matchedSheet = parsedDoc.Header.Sheets
                            .FirstOrDefault(s => frame.Pic >= s.StartPic && frame.Pic <= s.EndPic);
                        if (matchedSheet == null)
                        {
                            issues.Add(new ModHealthIssue(
                                ModHealthSeverity.Warning,
                                "pic 越界",
                                $"f{frame.Id}",
                                $"pic {frame.Pic} 不在任何 file(start-end) 範圍內（遊戲中將顯示空白）"));
                        }
                        else
                        {
                            int localIdx = frame.Pic - matchedSheet.StartPic;
                            int maxSlots = matchedSheet.Row * matchedSheet.Col;
                            if (localIdx < 0 || localIdx >= maxSlots)
                            {
                                issues.Add(new ModHealthIssue(
                                    ModHealthSeverity.Warning,
                                    "pic 越界",
                                    $"f{frame.Id}",
                                    $"pic {frame.Pic} 超出 {matchedSheet.Path} 的 row×col ({maxSlots} 格) 上限"));
                            }
                        }
                    }

                    // 影格跳轉斷鏈檢查
                    CheckFrameJumpTarget(validFrameIds, frame.Id, "next", Math.Abs(frame.Next), isOpponentFrame: false, issues);

                    if (frame.TransitionRefs != null)
                    {
                        bool isProjectile = rawObj.TypeCode == 3;
                        bool hasActiveHitTimer = frame.ExtraHeaderAttrs != null &&
                            frame.ExtraHeaderAttrs.Any(a =>
                                a.Key.Equals("hit_a", StringComparison.OrdinalIgnoreCase) &&
                                int.TryParse(a.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ha) &&
                                ha > 0);

                        foreach (var tr in frame.TransitionRefs)
                        {
                            if (isProjectile && tr.Key.StartsWith("hit_", StringComparison.OrdinalIgnoreCase))
                            {
                                // LF2 氣功中只有 hit_a > 0 時的 hit_d 才是計時跳轉影格；hit_a/hit_j/hit_Fa 等皆為數值參數
                                if (!tr.Key.Equals("hit_d", StringComparison.OrdinalIgnoreCase) || !hasActiveHitTimer)
                                    continue;
                            }

                            bool isOpponent = tr.Key.Equals("caughtact", StringComparison.OrdinalIgnoreCase);
                            CheckFrameJumpTarget(validFrameIds, frame.Id, tr.Key, tr.Value, isOpponent, issues);
                        }
                    }

                    foreach (var pt in frame.Points)
                    {
                        if (string.Equals(pt.Tag, "o", StringComparison.OrdinalIgnoreCase) && pt.SubValue.HasValue)
                        {
                            bool isReboundSelf =
                                rawObj.TypeCode == 3 &&
                                pt.SubValue.Value == rawObj.Id &&
                                frame.State == 3003 &&
                                (!pt.Action.HasValue || pt.Action.Value == 0) &&
                                (frame.DisplayName.Equals("rebounding", StringComparison.OrdinalIgnoreCase) || frame.Id is >= 30 and <= 39);

                            directOidRefs.Add((frame.Id, pt.SubValue.Value, pt.Action, isReboundSelf));
                        }
                        if (string.Equals(pt.Tag, "c", StringComparison.OrdinalIgnoreCase) && pt.ExtraAttrs != null)
                        {
                            foreach (var attr in pt.ExtraAttrs)
                            {
                                if (!attr.Key.Equals("vaction", StringComparison.OrdinalIgnoreCase) &&
                                    !attr.Key.Equals("aaction", StringComparison.OrdinalIgnoreCase) &&
                                    !attr.Key.Equals("taction", StringComparison.OrdinalIgnoreCase))
                                {
                                    continue;
                                }

                                if (int.TryParse(attr.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int rawTarget))
                                {
                                    int absTarget = Math.Abs(rawTarget);
                                    bool isOpponent = attr.Key.Equals("vaction", StringComparison.OrdinalIgnoreCase);
                                    CheckFrameJumpTarget(validFrameIds, frame.Id, $"cpoint {attr.Key}", absTarget, isOpponent, issues);
                                }
                            }
                        }
                    }
                }
            }

            parsedObjects.Add(new WorkingObjectData(
                Raw: rawObj,
                ResolvedTxtPath: resolvedTxtPath,
                FileExists: true,
                ObjectName: objectName,
                DataFileStem: stem,
                FormatLabel: parsedDoc == null ? "未知" : (parsedDoc.Format == Lf2DataFormat.Remastered ? "LF2R" : "Classic"),
                ParsedDoc: parsedDoc,
                SpriteRootDir: spriteRoot,
                BmpExtras: bmpExtras,
                SheetRefs: sheetRefs,
                DirectAssetPaths: directAssets.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList(),
                DirectOidRefs: directOidRefs,
                Issues: issues,
                ConsistencyItems: consistency,
                ThumbnailBytes: null));
        }

        // 4. 填入共用檔案標示（若圖集/音效被多個 .txt 共用）
        var fileNameByPath = parsedObjects
            .Where(o => o.FileExists && o.ResolvedTxtPath != null)
            .GroupBy(o => o.ResolvedTxtPath!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => Path.GetFileName(g.Key), StringComparer.OrdinalIgnoreCase);

        foreach (var obj in parsedObjects)
        {
            if (obj.ResolvedTxtPath == null) continue;
            for (int ci = 0; ci < obj.ConsistencyItems.Count; ci++)
            {
                var item = obj.ConsistencyItems[ci];
                if (string.IsNullOrWhiteSpace(item.TargetFilePath)) continue;
                if (!assetSharingMap.TryGetValue(item.TargetFilePath, out var sharers)) continue;

                var otherNames = sharers
                    .Where(p => !string.Equals(p, obj.ResolvedTxtPath, StringComparison.OrdinalIgnoreCase))
                    .Select(p => fileNameByPath.TryGetValue(p, out var fn) ? fn : Path.GetFileName(p))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (otherNames.Count > 0)
                    obj.ConsistencyItems[ci] = item with { SharedByFiles = otherNames };
            }
        }

        // 5. 縮圖生成快取 & 雙向依賴展開（BFS）
        progress?.Report("正在建立物件縮圖與雙向依賴圖譜...");
        var objectsById = new Dictionary<int, WorkingObjectData>();
        foreach (var obj in parsedObjects)
            objectsById.TryAdd(obj.Raw.Id, obj);

        var thumbCache = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
        var localSheetCache = new Dictionary<string, (SKBitmap Bmp, Dictionary<int, SKRectI> JsonRects)>(StringComparer.OrdinalIgnoreCase);
        var sheetService = new Lf2SpriteSheetService();

        try
        {
            // 先產生每個物件的列表小縮圖
            foreach (var obj in parsedObjects)
            {
                obj.ThumbnailBytes = BuildObjectPrimaryThumbnail(obj, appRootDir, diskFilesByNormRel, localSheetCache, thumbCache);
            }

            // 建立反向依賴字典（物件 opoint 呼叫）
            var reverseByOid = new Dictionary<int, List<ModReverseRefItem>>();
            foreach (var obj in parsedObjects)
            {
                if (!obj.FileExists || obj.ResolvedTxtPath == null) continue;

                var seenPerSource = new Dictionary<int, HashSet<int>>();
                foreach (var (frameId, targetOid, _, _) in obj.DirectOidRefs)
                {
                    if (!seenPerSource.TryGetValue(targetOid, out var fSet))
                    {
                        fSet = new HashSet<int>();
                        seenPerSource[targetOid] = fSet;
                    }
                    fSet.Add(frameId);
                }

                foreach (var (targetOid, frameIds) in seenPerSource)
                {
                    if (!reverseByOid.TryGetValue(targetOid, out var rList))
                    {
                        rList = new List<ModReverseRefItem>();
                        reverseByOid[targetOid] = rList;
                    }

                    string frameListText = string.Join(", ", frameIds.OrderBy(x => x).Take(5).Select(f => $"f{f}"));
                    if (frameIds.Count > 5) frameListText += $" 等 {frameIds.Count} 幀";

                    rList.Add(new ModReverseRefItem(
                        SourceKind: "物件",
                        SourceObjectId: obj.Raw.Id,
                        SourceName: obj.ObjectName,
                        SourceFileName: Path.GetFileName(obj.ResolvedTxtPath),
                        SourceFilePath: obj.ResolvedTxtPath,
                        Detail: $"opoint ({frameListText})"));
                }
            }

            // 對每個物件組裝最終 ModObjectSummary（含 BFS 正向依賴 + action 對應縮圖 + 反向依賴）
            var finalObjects = new List<ModObjectSummary>(parsedObjects.Count);
            foreach (var obj in parsedObjects)
            {
                var outgoingNodes = ExpandOutgoingOidBfs(obj, objectsById, localSheetCache, thumbCache);

                // 檢查直接呼叫不存在的 OID，補進健康檢查
                foreach (var node in outgoingNodes.Where(n => n.Depth == 1 && !n.Exists))
                {
                    obj.Issues.Add(new ModHealthIssue(
                        ModHealthSeverity.Error,
                        "懸空 OID",
                        $"f{node.SourceFrameId}",
                        $"opoint 指向不存在的 oid {node.TargetOid}"));
                }

                var incoming = new List<ModReverseRefItem>();
                if (reverseByOid.TryGetValue(obj.Raw.Id, out var objRefs))
                    incoming.AddRange(objRefs);
                if (stageRefsByObjectId.TryGetValue(obj.Raw.Id, out var stRefs))
                    incoming.AddRange(stRefs);

                int errCount = obj.Issues.Count(i => i.Severity == ModHealthSeverity.Error);
                int warnCount = obj.Issues.Count(i => i.Severity == ModHealthSeverity.Warning);
                int mismatchCount = obj.ConsistencyItems.Count(c => !c.IsAdvisoryOnly && !c.IsMatch);

                var objVanillaStatus = ComputeObjectVanillaStatus(
                    obj.FileExists,
                    obj.ResolvedTxtPath,
                    obj.DirectAssetPaths,
                    assetVanillaByFullPath,
                    baseline != null);

                finalObjects.Add(new ModObjectSummary(
                    EntryIndex: obj.Raw.EntryIndex,
                    Id: obj.Raw.Id,
                    TypeCode: obj.Raw.TypeCode,
                    TypeLabel: IdRegistryService.GetTypeLabel(obj.Raw.TypeCode),
                    FileRef: obj.Raw.FileRef,
                    ResolvedTxtPath: obj.ResolvedTxtPath,
                    FileExists: obj.FileExists,
                    ObjectName: obj.ObjectName,
                    DataFileStem: obj.DataFileStem,
                    FormatLabel: obj.FormatLabel,
                    DataTxtLineIndex: obj.Raw.LineIndex,
                    FrameCount: obj.ParsedDoc?.Frames.Count ?? 0,
                    ThumbnailBytes: obj.ThumbnailBytes,
                    HealthIssues: obj.Issues,
                    ConsistencyItems: obj.ConsistencyItems,
                    SheetRefs: obj.SheetRefs,
                    DirectAssetPaths: obj.DirectAssetPaths,
                    OutgoingOidNodes: outgoingNodes,
                    IncomingRefs: incoming,
                    ErrorCount: errCount,
                    WarningCount: warnCount,
                    NameMismatchCount: mismatchCount,
                    VanillaStatus: objVanillaStatus));
            }

            // 6. 建立全實檔盤點清單與孤兒清單
            var whitelistRules = LoadWhitelist();
            var allAssets = new List<ModAssetInventoryItem>(diskFilesByNormRel.Count);

            foreach (var disk in diskFilesByNormRel.Values.OrderBy(d => d.NormRel, StringComparer.OrdinalIgnoreCase))
            {
                usageMap.TryGetValue(disk.NormRel, out var refs);
                bool isUsed = refs != null && refs.Count > 0;
                bool isWhitelisted = IsMatchWhitelist(disk.NormRel, whitelistRules);
                string? systemNote = DetectSystemNote(disk.NormRel, disk.FullPath, activeBgDirs);

                allAssets.Add(new ModAssetInventoryItem(
                    RelativePath: disk.NormRel,
                    FullPath: disk.FullPath,
                    Category: disk.Category,
                    FileSizeBytes: disk.SizeBytes,
                    IsUsed: isUsed,
                    IsWhitelisted: isWhitelisted,
                    SystemNote: systemNote,
                    UsedByRefs: refs ?? (IReadOnlyList<ModFileUsageRef>)Array.Empty<ModFileUsageRef>(),
                    VanillaStatus: assetVanillaByFullPath.GetValueOrDefault(disk.FullPath, ModVanillaStatus.NoBaseline)));
            }

            var orphans = allAssets
                .Where(a => !a.IsUsed && !a.IsWhitelisted)
                .ToList();

            int totalErr = finalObjects.Sum(o => o.ErrorCount);
            int totalWarn = finalObjects.Sum(o => o.WarningCount);
            int totalMismatch = finalObjects.Sum(o => o.NameMismatchCount);
            int usedCount = allAssets.Count(a => a.IsUsed);

            string summary = $"共 {finalObjects.Count} 筆物件｜健檢 ❌{totalErr} ⚠️{totalWarn}｜名稱不一致 {totalMismatch}｜實檔 {allAssets.Count}（使用中 {usedCount} / 疑似孤兒 {orphans.Count}）";

            return new ModScanReport(
                IsValid: true,
                Message: summary,
                AppRootDir: appRootDir,
                DataTxtPath: dataTxtPath,
                StageTxtPath: stageTxtPath,
                Objects: finalObjects,
                AllAssets: allAssets,
                OrphanAssets: orphans,
                WhitelistRules: whitelistRules,
                TotalErrorCount: totalErr,
                TotalWarningCount: totalWarn,
                TotalNameMismatchCount: totalMismatch,
                UsedAssetCount: usedCount,
                OrphanCount: orphans.Count,
                BaselineSummary: baselineSummary);
        }
        finally
        {
            foreach (var entry in localSheetCache.Values)
                entry.Bmp.Dispose();
            localSheetCache.Clear();
            sheetService.ClearCache();
        }
    }

    private static List<ModOidDepNode> ExpandOutgoingOidBfs(
        WorkingObjectData rootObj,
        Dictionary<int, WorkingObjectData> objectsById,
        Dictionary<string, (SKBitmap Bmp, Dictionary<int, SKRectI> JsonRects)> localSheetCache,
        Dictionary<string, byte[]?> thumbCache)
    {
        var result = new List<ModOidDepNode>();
        var expandedOids = new HashSet<int> { rootObj.Raw.Id };
        var dedupNodeKeys = new HashSet<(int Depth, int Oid, int? ActionId)>();
        var queue = new Queue<(WorkingObjectData Source, int Depth, HashSet<int> PathAncestors)>();
        queue.Enqueue((rootObj, 1, new HashSet<int> { rootObj.Raw.Id }));

        while (queue.Count > 0)
        {
            var (current, depth, ancestors) = queue.Dequeue();
            if (depth > 8) continue;

            foreach (var (sourceFrameId, targetOid, actionId, isReboundSelf) in current.DirectOidRefs)
            {
                if (!dedupNodeKeys.Add((depth, targetOid, actionId)))
                    continue;

                bool exists = objectsById.TryGetValue(targetOid, out var targetObj);
                bool isCycle = ancestors.Contains(targetOid);
                bool alreadyExpanded = expandedOids.Contains(targetOid);

                byte[]? nodeThumb = null;
                if (exists && targetObj != null)
                {
                    nodeThumb = GetThumbnailForObjectAction(targetObj, actionId, localSheetCache, thumbCache);
                }

                result.Add(new ModOidDepNode(
                    TargetOid: targetOid,
                    TargetName: exists && targetObj != null ? targetObj.ObjectName : "未註冊物件",
                    TargetTypeLabel: exists && targetObj != null ? IdRegistryService.GetTypeLabel(targetObj.Raw.TypeCode) : "未知",
                    ActionFrameId: actionId,
                    Depth: depth,
                    SourceFrameId: sourceFrameId,
                    Exists: exists,
                    IsCycle: isCycle,
                    TargetTxtPath: targetObj?.ResolvedTxtPath,
                    ThumbnailBytes: nodeThumb,
                    IsReboundSelfRef: isReboundSelf));

                if (exists && targetObj != null && !isCycle && !alreadyExpanded)
                {
                    expandedOids.Add(targetOid);
                    var nextAncestors = new HashSet<int>(ancestors) { targetOid };
                    queue.Enqueue((targetObj, depth + 1, nextAncestors));
                }
            }
        }

        return result;
    }

    public static IReadOnlyList<ModSpriteAnimFrame> LoadHoverAnimationFrames(
        string txtPath,
        int? actionFrameId,
        int maxFrames = 18,
        int targetEdge = 64)
    {
        if (string.IsNullOrWhiteSpace(txtPath) || !File.Exists(txtPath))
            return Array.Empty<ModSpriteAnimFrame>();

        try
        {
            string rawText = File.ReadAllText(txtPath, Encoding.UTF8);
            Lf2ParsedDocument doc = Lf2DataParser.Parse(rawText);
            if (doc.Frames.Count == 0 || doc.Header.Sheets.Count == 0)
                return Array.Empty<ModSpriteAnimFrame>();

            string appRoot = ResolveAppRootFromTxt(txtPath);
            string? spriteRoot = ResolveSpriteRoot(appRoot, txtPath, doc.Header);
            if (string.IsNullOrWhiteSpace(spriteRoot))
                return Array.Empty<ModSpriteAnimFrame>();

            var frameById = new Dictionary<int, Lf2Frame>();
            foreach (var f in doc.Frames)
                frameById.TryAdd(f.Id, f);

            int startId = actionFrameId ?? (frameById.ContainsKey(0) ? 0 : doc.Frames[0].Id);
            if (!frameById.TryGetValue(startId, out var cur))
                return Array.Empty<ModSpriteAnimFrame>();

            var sequence = new List<Lf2Frame>();
            var visited = new HashSet<int>();
            while (cur != null && sequence.Count < maxFrames && visited.Add(cur.Id))
            {
                sequence.Add(cur);
                if (cur.Next <= 0 || cur.Next == 999 || cur.Next == 1000 || cur.Next == 1200)
                    break;
                frameById.TryGetValue(cur.Next, out cur);
            }

            if (sequence.Count == 0)
                return Array.Empty<ModSpriteAnimFrame>();

            var localSheets = new Dictionary<string, (SKBitmap Bmp, SKImage Img, Dictionary<int, SKRectI> JsonRects)>(StringComparer.OrdinalIgnoreCase);
            var rawSlices = new List<(Lf2Frame Frame, SKBitmap SheetBmp, SKImage SheetImg, SKRectI CellRect, SKRectI LocalTrimRect)>();

            try
            {
                foreach (var frame in sequence)
                {
                    Lf2SpriteSheetDef? sheet = doc.Header.Sheets.FirstOrDefault(s => frame.Pic >= s.StartPic && frame.Pic <= s.EndPic);
                    if (sheet == null) continue;

                    string? resolvedImg = Lf2SpriteSheetService.ResolveSheetFilePath(spriteRoot, sheet.Path);
                    if (resolvedImg == null) continue;

                    if (!localSheets.TryGetValue(resolvedImg, out var sheetEntry))
                    {
                        var bgra = DecodeAsStandardBgra(resolvedImg);
                        if (bgra == null) continue;

                        var skImg = SKImage.FromBitmap(bgra);
                        var jsonRects = LoadJsonFrameRectsIfExists(resolvedImg);
                        sheetEntry = (bgra, skImg, jsonRects);
                        localSheets[resolvedImg] = sheetEntry;
                    }

                    if (!TryGetCellRect(sheetEntry.Bmp, sheetEntry.JsonRects, doc.Header, sheet, frame.Pic, out SKRectI cellRect))
                        continue;

                    if (TryFindOpaqueBounds(sheetEntry.Bmp, cellRect, out SKRectI localTrimRect, out _))
                    {
                        rawSlices.Add((frame, sheetEntry.Bmp, sheetEntry.Img, cellRect, localTrimRect));
                    }
                }

                if (rawSlices.Count <= 1)
                    return Array.Empty<ModSpriteAnimFrame>();

                bool sameCellSize = rawSlices.All(s =>
                    s.CellRect.Width == rawSlices[0].CellRect.Width &&
                    s.CellRect.Height == rawSlices[0].CellRect.Height);

                SKRectI unionRect = rawSlices[0].LocalTrimRect;
                if (sameCellSize)
                {
                    int minX = rawSlices.Min(s => s.LocalTrimRect.Left);
                    int minY = rawSlices.Min(s => s.LocalTrimRect.Top);
                    int maxX = rawSlices.Max(s => s.LocalTrimRect.Right);
                    int maxY = rawSlices.Max(s => s.LocalTrimRect.Bottom);
                    unionRect = new SKRectI(minX, minY, maxX, maxY);
                }

                var result = new List<ModSpriteAnimFrame>(rawSlices.Count);
                foreach (var slice in rawSlices)
                {
                    SKRectI localCrop = sameCellSize ? unionRect : slice.LocalTrimRect;
                    var absSrcRect = new SKRect(
                        slice.CellRect.Left + localCrop.Left,
                        slice.CellRect.Top + localCrop.Top,
                        Math.Min(slice.CellRect.Right, slice.CellRect.Left + localCrop.Right),
                        Math.Min(slice.CellRect.Bottom, slice.CellRect.Top + localCrop.Bottom));

                    if (TryRenderPremulBgra(slice.SheetImg, absSrcRect, targetEdge, out int pw, out int ph, out byte[] pixels))
                    {
                        result.Add(new ModSpriteAnimFrame(slice.Frame.Id, Math.Max(1, slice.Frame.Wait), pw, ph, pixels));
                    }
                }

                return result;
            }
            finally
            {
                foreach (var entry in localSheets.Values)
                {
                    entry.Img.Dispose();
                    entry.Bmp.Dispose();
                }
            }
        }
        catch
        {
            return Array.Empty<ModSpriteAnimFrame>();
        }
    }

    private static string ResolveAppRootFromTxt(string txtPath)
    {
        string? dir = Path.GetDirectoryName(txtPath);
        while (!string.IsNullOrEmpty(dir))
        {
            if (Directory.Exists(Path.Combine(dir, "_res_pngs")) ||
                Directory.Exists(Path.Combine(dir, "_res_data")))
            {
                return dir;
            }
            dir = Path.GetDirectoryName(dir);
        }
        return Path.GetDirectoryName(txtPath) ?? string.Empty;
    }

    private static byte[]? BuildObjectPrimaryThumbnail(
        WorkingObjectData obj,
        string appRootDir,
        Dictionary<string, DiskAssetInfo> diskFiles,
        Dictionary<string, (SKBitmap Bmp, Dictionary<int, SKRectI> JsonRects)> localSheetCache,
        Dictionary<string, byte[]?> thumbCache)
    {
        if (!obj.FileExists || obj.ParsedDoc == null)
            return null;

        if (obj.Raw.TypeCode == 0)
        {
            string? portraitRel = !string.IsNullOrWhiteSpace(obj.BmpExtras.SmallPath)
                ? obj.BmpExtras.SmallPath
                : obj.BmpExtras.HeadPath;

            if (!string.IsNullOrWhiteSpace(portraitRel))
            {
                string? imgFull = ResolveSpriteImageWithRealCase(obj.SpriteRootDir, appRootDir, portraitRel, diskFiles);
                if (imgFull != null)
                {
                    string cacheKey = $"img::{imgFull}";
                    if (!thumbCache.TryGetValue(cacheKey, out byte[]? cached))
                    {
                        cached = LoadAndScaleImageFile(imgFull, 56);
                        thumbCache[cacheKey] = cached;
                    }
                    if (cached != null) return cached;
                }
            }
        }

        return GetThumbnailForObjectAction(obj, null, localSheetCache, thumbCache);
    }

    private static byte[]? GetThumbnailForObjectAction(
        WorkingObjectData obj,
        int? actionFrameId,
        Dictionary<string, (SKBitmap Bmp, Dictionary<int, SKRectI> JsonRects)> localSheetCache,
        Dictionary<string, byte[]?> thumbCache)
    {
        if (!obj.FileExists || obj.ParsedDoc == null || obj.ResolvedTxtPath == null || obj.SpriteRootDir == null)
            return null;

        var doc = obj.ParsedDoc;
        if (doc.Frames.Count == 0 || doc.Header.Sheets.Count == 0)
            return null;

        int startFrameId = actionFrameId ?? (doc.Frames.Any(f => f.Id == 0) ? 0 : doc.Frames[0].Id);
        string cacheKey = $"act::{obj.ResolvedTxtPath}::{startFrameId}";
        if (thumbCache.TryGetValue(cacheKey, out byte[]? cached))
            return cached;

        var frameById = new Dictionary<int, Lf2Frame>();
        foreach (var f in doc.Frames)
            frameById.TryAdd(f.Id, f);

        var candidatePics = new List<int>();
        if (frameById.TryGetValue(startFrameId, out var curFrame))
        {
            var visitedFrames = new HashSet<int>();
            int steps = 0;
            while (curFrame != null && steps < 8 && visitedFrames.Add(curFrame.Id))
            {
                candidatePics.Add(curFrame.Pic);
                if (curFrame.Next <= 0 || curFrame.Next == 999 || curFrame.Next == 1000 || curFrame.Next == 1200)
                    break;
                frameById.TryGetValue(curFrame.Next, out curFrame);
                steps++;
            }
        }

        bool pickLargest = obj.Raw.TypeCode != 0 || actionFrameId.HasValue;
        byte[]? chosenThumb = BuildTrimmedBestThumbnail(doc.Header, candidatePics, obj.SpriteRootDir, localSheetCache, pickLargest, 56);

        if (chosenThumb != null)
        {
            thumbCache[cacheKey] = chosenThumb;
            return chosenThumb;
        }

        string fallbackKey = $"first::{obj.ResolvedTxtPath}";
        if (thumbCache.TryGetValue(fallbackKey, out byte[]? fallbackCached))
        {
            thumbCache[cacheKey] = fallbackCached;
            return fallbackCached;
        }

        var fallbackPics = doc.Frames.Take(16).Select(f => f.Pic);
        byte[]? firstThumb = BuildTrimmedBestThumbnail(doc.Header, fallbackPics, obj.SpriteRootDir, localSheetCache, pickLargest, 56);
        thumbCache[fallbackKey] = firstThumb;
        thumbCache[cacheKey] = firstThumb;
        return firstThumb;
    }

    private static byte[]? BuildTrimmedBestThumbnail(
        Lf2BmpHeader header,
        IEnumerable<int> candidatePics,
        string spriteRootDir,
        Dictionary<string, (SKBitmap Bmp, Dictionary<int, SKRectI> JsonRects)> localSheetCache,
        bool pickLargestArea,
        int maxEdge)
    {
        byte[]? bestBytes = null;
        int bestArea = -1;
        var tried = new HashSet<int>();

        foreach (int pic in candidatePics)
        {
            if (!tried.Add(pic)) continue;

            Lf2SpriteSheetDef? sheet = header.Sheets.FirstOrDefault(s => pic >= s.StartPic && pic <= s.EndPic);
            if (sheet == null) continue;

            string? resolvedImg = Lf2SpriteSheetService.ResolveSheetFilePath(spriteRootDir, sheet.Path);
            if (resolvedImg == null) continue;

            if (!localSheetCache.TryGetValue(resolvedImg, out var sheetEntry))
            {
                var bgra = DecodeAsStandardBgra(resolvedImg);
                if (bgra == null) continue;

                if (localSheetCache.Count >= 24)
                {
                    foreach (var old in localSheetCache.Values)
                        old.Bmp.Dispose();
                    localSheetCache.Clear();
                }

                sheetEntry = (bgra, LoadJsonFrameRectsIfExists(resolvedImg));
                localSheetCache[resolvedImg] = sheetEntry;
            }

            if (!TryGetCellRect(sheetEntry.Bmp, sheetEntry.JsonRects, header, sheet, pic, out SKRectI cellRect))
                continue;

            if (!TryFindOpaqueBounds(sheetEntry.Bmp, cellRect, out SKRectI localTrimRect, out int opaqueScore))
                continue;

            var absCrop = new SKRectI(
                cellRect.Left + localTrimRect.Left,
                cellRect.Top + localTrimRect.Top,
                Math.Min(cellRect.Right, cellRect.Left + localTrimRect.Right),
                Math.Min(cellRect.Bottom, cellRect.Top + localTrimRect.Bottom));

            if (!pickLargestArea)
                return ScaleCroppedRegionToPng(sheetEntry.Bmp, absCrop, maxEdge);

            if (opaqueScore > bestArea)
            {
                bestArea = opaqueScore;
                bestBytes = ScaleCroppedRegionToPng(sheetEntry.Bmp, absCrop, maxEdge);
            }
        }

        return bestBytes;
    }

    private static SKBitmap? DecodeAsStandardBgra(string imagePath)
    {
        byte[] imgBytes = File.ReadAllBytes(imagePath);
        using var decoded = SKBitmap.Decode(imgBytes);
        if (decoded == null || decoded.Width <= 0 || decoded.Height <= 0)
            return null;

        var bgra = new SKBitmap(decoded.Width, decoded.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        using (var canvas = new SKCanvas(bgra))
        using (var tmpImg = SKImage.FromBitmap(decoded))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawImage(tmpImg, 0, 0, SKSamplingOptions.Default);
        }
        return bgra;
    }

    private static Dictionary<int, SKRectI> LoadJsonFrameRectsIfExists(string imageFullPath)
    {
        var map = new Dictionary<int, SKRectI>();
        try
        {
            string jsonPath = Path.ChangeExtension(imageFullPath, ".json");
            if (!File.Exists(jsonPath))
                return map;

            string raw = File.ReadAllText(jsonPath, Encoding.UTF8);
            using var jdoc = JsonDocument.Parse(raw);
            if (!jdoc.RootElement.TryGetProperty("frames", out var framesEl) || framesEl.ValueKind != JsonValueKind.Object)
                return map;

            foreach (var prop in framesEl.EnumerateObject())
            {
                Match m = Regex.Match(prop.Name, @"-(-?\d+)\.png$", RegexOptions.IgnoreCase);
                if (!m.Success || !int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pic))
                    continue;

                if (prop.Value.TryGetProperty("frame", out var fEl))
                {
                    int x = fEl.TryGetProperty("x", out var xe) && xe.TryGetInt32(out int xv) ? xv : 0;
                    int y = fEl.TryGetProperty("y", out var ye) && ye.TryGetInt32(out int yv) ? yv : 0;
                    int w = fEl.TryGetProperty("w", out var we) && we.TryGetInt32(out int wv) ? wv : 0;
                    int h = fEl.TryGetProperty("h", out var he) && he.TryGetInt32(out int hv) ? hv : 0;
                    if (w > 0 && h > 0)
                        map[pic] = new SKRectI(x, y, x + w, y + h);
                }
            }
        }
        catch
        {
            // JSON 失敗時自動退回網格推算
        }
        return map;
    }

    private static bool TryGetCellRect(
        SKBitmap sheetBmp,
        Dictionary<int, SKRectI> jsonRects,
        Lf2BmpHeader header,
        Lf2SpriteSheetDef sheet,
        int pic,
        out SKRectI cellRect)
    {
        if (jsonRects.TryGetValue(pic, out SKRectI jRect))
        {
            int left = Math.Clamp(jRect.Left, 0, sheetBmp.Width);
            int top = Math.Clamp(jRect.Top, 0, sheetBmp.Height);
            int right = Math.Clamp(jRect.Right, 0, sheetBmp.Width);
            int bottom = Math.Clamp(jRect.Bottom, 0, sheetBmp.Height);
            if (right > left && bottom > top)
            {
                cellRect = new SKRectI(left, top, right, bottom);
                return true;
            }
        }

        int scale = header.Resized > 0 ? header.Resized : 1;
        if (sheet.CellW > 0 && sheet.Row > 0)
        {
            int byWidth = (int)Math.Round((double)sheetBmp.Width / (sheet.Row * sheet.CellW), MidpointRounding.AwayFromZero);
            if (byWidth >= 1) scale = byWidth;
        }

        double strideX = sheet.CellW > 0 ? sheet.CellW * scale : (double)sheetBmp.Width / sheet.Row;
        double strideY = sheet.CellH > 0 ? sheet.CellH * scale : (double)sheetBmp.Height / sheet.Col;

        if (strideX * sheet.Row > sheetBmp.Width + scale)
            strideX = (double)sheetBmp.Width / sheet.Row;
        if (strideY * sheet.Col > sheetBmp.Height + scale)
            strideY = (double)sheetBmp.Height / sheet.Col;

        int cropW = Math.Clamp((int)Math.Round(strideX), 1, sheetBmp.Width);
        int cropH = Math.Clamp((int)Math.Round(strideY), 1, sheetBmp.Height);

        int localIdx = pic - sheet.StartPic;
        int xIdx = localIdx % sheet.Row;
        int yIdx = localIdx / sheet.Row;

        int srcX = (int)Math.Round(xIdx * strideX);
        int srcY = (int)Math.Round(yIdx * strideY);
        if (srcX < 0 || srcY < 0 || srcX >= sheetBmp.Width || srcY >= sheetBmp.Height)
        {
            cellRect = default;
            return false;
        }

        int safeW = Math.Min(cropW, sheetBmp.Width - srcX);
        int safeH = Math.Min(cropH, sheetBmp.Height - srcY);
        cellRect = new SKRectI(srcX, srcY, srcX + safeW, srcY + safeH);
        return safeW > 0 && safeH > 0;
    }

    private static bool TryGetCellRect(SKBitmap sheetBmp, Lf2BmpHeader header, Lf2SpriteSheetDef sheet, int pic, out SKRectI cellRect)
    {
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
            cellRect = default;
            return false;
        }

        int safeW = Math.Min(cropW, sheetBmp.Width - srcX);
        int safeH = Math.Min(cropH, sheetBmp.Height - srcY);
        cellRect = new SKRectI(srcX, srcY, srcX + safeW, srcY + safeH);
        return safeW > 0 && safeH > 0;
    }

    private static bool TryFindOpaqueBounds(SKBitmap bmp, out SKRectI bounds, out int opaqueScore) =>
        TryFindOpaqueBounds(bmp, new SKRectI(0, 0, bmp.Width, bmp.Height), out bounds, out opaqueScore);

    private static bool TryFindOpaqueBounds(SKBitmap bmp, SKRectI region, out SKRectI localBounds, out int opaqueScore)
    {
        int w = region.Width;
        int h = region.Height;
        int step = Math.Max(1, Math.Min(w, h) / 64);

        int minX = w;
        int minY = h;
        int maxX = -1;
        int maxY = -1;
        int hits = 0;

        for (int y = 0; y < h; y += step)
        {
            for (int x = 0; x < w; x += step)
            {
                if (bmp.GetPixel(region.Left + x, region.Top + y).Alpha > 8)
                {
                    hits++;
                    if (x < minX) minX = x;
                    if (y < minY) minY = y;
                    if (x > maxX) maxX = x;
                    if (y > maxY) maxY = y;
                }
            }
        }

        if (hits == 0 || maxX < minX || maxY < minY)
        {
            localBounds = default;
            opaqueScore = 0;
            return false;
        }

        int pad = Math.Max(step + 2, Math.Max(w, h) / 36);
        int left = Math.Max(0, minX - pad);
        int top = Math.Max(0, minY - pad);
        int right = Math.Min(w, maxX + 1 + pad);
        int bottom = Math.Min(h, maxY + 1 + pad);

        localBounds = new SKRectI(left, top, right, bottom);
        opaqueScore = hits * step * step;
        return true;
    }

    private static byte[]? ScaleCroppedRegionToPng(SKBitmap src, SKRectI cropRect, int maxEdge)
    {
        int cw = Math.Max(1, cropRect.Width);
        int ch = Math.Max(1, cropRect.Height);
        double ratio = (cw <= maxEdge && ch <= maxEdge)
            ? 1.0
            : Math.Min((double)maxEdge / cw, (double)maxEdge / ch);

        int tw = Math.Max(1, (int)Math.Round(cw * ratio));
        int th = Math.Max(1, (int)Math.Round(ch * ratio));

        using var scaled = new SKBitmap(tw, th, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        using (var canvas = new SKCanvas(scaled))
        using (var img = SKImage.FromBitmap(src))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawImage(
                img,
                new SKRect(cropRect.Left, cropRect.Top, cropRect.Right, cropRect.Bottom),
                SKRect.Create(0, 0, tw, th),
                SKSamplingOptions.Default);
        }

        return SkiaImageHelper.EncodePng(scaled);
    }

    private static bool TryRenderPremulBgra(
        SKImage srcSheetImg,
        SKRect absSrcRect,
        int maxEdge,
        out int outWidth,
        out int outHeight,
        out byte[] bgraPixels)
    {
        float cw = Math.Max(1f, absSrcRect.Width);
        float ch = Math.Max(1f, absSrcRect.Height);
        double ratio = Math.Min((double)maxEdge / cw, (double)maxEdge / ch);
        if (ratio > 1.5) ratio = 1.5;

        outWidth = Math.Max(1, (int)Math.Round(cw * ratio));
        outHeight = Math.Max(1, (int)Math.Round(ch * ratio));

        using var scaled = new SKBitmap(outWidth, outHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(scaled))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawImage(
                srcSheetImg,
                absSrcRect,
                SKRect.Create(0, 0, outWidth, outHeight),
                SKSamplingOptions.Default);
        }

        int tightStride = outWidth * 4;
        bgraPixels = new byte[tightStride * outHeight];
        IntPtr srcPtr = scaled.GetPixels();
        if (scaled.RowBytes == tightStride)
        {
            Marshal.Copy(srcPtr, bgraPixels, 0, bgraPixels.Length);
        }
        else
        {
            for (int row = 0; row < outHeight; row++)
                Marshal.Copy(IntPtr.Add(srcPtr, row * scaled.RowBytes), bgraPixels, row * tightStride, tightStride);
        }

        return true;
    }

    private static byte[]? LoadAndScaleImageFile(string fullPath, int maxEdge)
    {
        try
        {
            byte[] raw = File.ReadAllBytes(fullPath);
            return ScalePngBytes(raw, maxEdge);
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? ScalePngBytes(byte[] rawBytes, int maxEdge)
    {
        try
        {
            using var decoded = SKBitmap.Decode(rawBytes);
            if (decoded == null || decoded.Width <= 0 || decoded.Height <= 0)
                return null;

            if (decoded.Width <= maxEdge && decoded.Height <= maxEdge)
                return SkiaImageHelper.EncodePng(decoded);

            double ratio = Math.Min((double)maxEdge / decoded.Width, (double)maxEdge / decoded.Height);
            int tw = Math.Max(1, (int)Math.Round(decoded.Width * ratio));
            int th = Math.Max(1, (int)Math.Round(decoded.Height * ratio));

            using var scaled = new SKBitmap(tw, th, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            using (var canvas = new SKCanvas(scaled))
            using (var img = SKImage.FromBitmap(decoded))
            {
                canvas.Clear(SKColors.Transparent);
                canvas.DrawImage(img, SKRect.Create(0, 0, tw, th), SKSamplingOptions.Default);
            }

            return SkiaImageHelper.EncodePng(scaled);
        }
        catch
        {
            return null;
        }
    }

    private static void ValidateAtlasJson(
        string jsonPath,
        string? pngPath,
        string dataFileStem,
        Lf2SpriteSheetDef sheet,
        List<ModHealthIssue> issues,
        List<ModNameConsistencyItem> consistency)
    {
        string jsonFileName = Path.GetFileName(jsonPath);
        string jsonStem = Path.GetFileNameWithoutExtension(jsonPath);

        try
        {
            string jsonRaw = File.ReadAllText(jsonPath, Encoding.UTF8);
            using var jdoc = JsonDocument.Parse(jsonRaw);
            var root = jdoc.RootElement;

            // 1. 檢查 meta.image
            string actualMetaImage = string.Empty;
            if (root.TryGetProperty("meta", out var metaEl) &&
                metaEl.TryGetProperty("image", out var imgEl) &&
                imgEl.ValueKind == JsonValueKind.String)
            {
                actualMetaImage = imgEl.GetString() ?? string.Empty;
            }

            string expectedPngName = pngPath != null
                ? Path.GetFileName(pngPath)
                : $"{jsonStem}.png";

            bool metaMatch = string.Equals(actualMetaImage, expectedPngName, StringComparison.Ordinal);
            consistency.Add(new ModNameConsistencyItem(
                FieldKind: "json_meta_image",
                TargetLabel: $"{jsonFileName} meta.image",
                CurrentValue: string.IsNullOrEmpty(actualMetaImage) ? "(未填寫)" : actualMetaImage,
                ExpectedValue: expectedPngName,
                IsMatch: metaMatch,
                IsAdvisoryOnly: false,
                Detail: metaMatch ? "meta.image 與實際 .png 檔名一致" : "meta.image 與實際 .png 檔名不一致",
                TargetFilePath: jsonPath,
                SharedByFiles: Array.Empty<string>()));

            // 2. 檢查 frames 鍵名規則 & 切框是否超出 PNG 實際尺寸
            if (!root.TryGetProperty("frames", out var framesEl) || framesEl.ValueKind != JsonValueKind.Object)
            {
                issues.Add(new ModHealthIssue(ModHealthSeverity.Error, "JSON 結構異常", jsonFileName, "找不到 frames 物件節點"));
                return;
            }

            int pngW = 0;
            int pngH = 0;
            bool hasPngDim = pngPath != null && SkiaImageHelper.TryGetDimensions(pngPath, out pngW, out pngH);

            var jsonKeys = new HashSet<string>(StringComparer.Ordinal);
            var outOfBoundsSamples = new List<string>();
            int outOfBoundsCount = 0;

            foreach (var prop in framesEl.EnumerateObject())
            {
                jsonKeys.Add(prop.Name);

                if (hasPngDim && prop.Value.TryGetProperty("frame", out var rectEl))
                {
                    int x = rectEl.TryGetProperty("x", out var xe) && xe.TryGetInt32(out int xv) ? xv : 0;
                    int y = rectEl.TryGetProperty("y", out var ye) && ye.TryGetInt32(out int yv) ? yv : 0;
                    int w = rectEl.TryGetProperty("w", out var we) && we.TryGetInt32(out int wv) ? wv : 0;
                    int h = rectEl.TryGetProperty("h", out var he) && he.TryGetInt32(out int hv) ? hv : 0;

                    if (x < 0 || y < 0 || w <= 0 || h <= 0 || x + w > pngW || y + h > pngH)
                    {
                        outOfBoundsCount++;
                        if (outOfBoundsSamples.Count < 4)
                            outOfBoundsSamples.Add($"{prop.Name} ({x},{y} {w}x{h})");
                    }
                }
            }

            if (outOfBoundsCount > 0)
            {
                issues.Add(new ModHealthIssue(
                    ModHealthSeverity.Error,
                    "JSON 切框越界",
                    jsonFileName,
                    $"有 {outOfBoundsCount} 格切框超出圖片實際尺寸 {pngW}×{pngH}",
                    string.Join("；", outOfBoundsSamples)));
            }

            int expectedTotal = Math.Max(0, sheet.EndPic - sheet.StartPic + 1);
            int matchedKeys = 0;
            string? firstMismatchSample = null;
            string expectedSampleKey = $"{dataFileStem}-{jsonStem}-{sheet.StartPic}.png";

            for (int pic = sheet.StartPic; pic <= sheet.EndPic; pic++)
            {
                string expectedKey = $"{dataFileStem}-{jsonStem}-{pic}.png";
                if (jsonKeys.Contains(expectedKey))
                {
                    matchedKeys++;
                }
                else if (firstMismatchSample == null)
                {
                    firstMismatchSample = expectedKey;
                }
            }

            bool allKeysMatch = expectedTotal > 0 && matchedKeys == expectedTotal;
            string firstActualKey = jsonKeys.FirstOrDefault() ?? "(空)";
            consistency.Add(new ModNameConsistencyItem(
                FieldKind: "json_frame_keys",
                TargetLabel: $"{jsonFileName} 影格鍵名",
                CurrentValue: allKeysMatch ? $"{matchedKeys}/{expectedTotal} 全部符合" : $"{matchedKeys}/{expectedTotal} 符合（如：{firstActualKey}）",
                ExpectedValue: expectedSampleKey,
                IsMatch: allKeysMatch,
                IsAdvisoryOnly: false,
                Detail: allKeysMatch
                    ? $"所有鍵名符合 {{{dataFileStem}}}-{{{jsonStem}}}-{{pic}}.png"
                    : $"鍵名不符合規則（缺少 {firstMismatchSample ?? expectedSampleKey}），進遊戲可能會缺圖",
                TargetFilePath: jsonPath,
                SharedByFiles: Array.Empty<string>()));
        }
        catch (Exception ex)
        {
            issues.Add(new ModHealthIssue(ModHealthSeverity.Error, "JSON 解析失敗", jsonFileName, $"無法解析 JSON：{ex.Message}"));
        }
    }

        private static void CheckFrameJumpTarget(
            HashSet<int> validFrameIds,
            int sourceFrameId,
            string refLabel,
            int targetFrameId,
            bool isOpponentFrame,
            List<ModHealthIssue> issues)
        {
            if (targetFrameId <= 0 || targetFrameId == 999 || targetFrameId == 1000 || targetFrameId is >= 1200 and <= 1299)
            return;

            if (!validFrameIds.Contains(targetFrameId))
            {
                if (isOpponentFrame)
                {
                    issues.Add(new ModHealthIssue(
                        ModHealthSeverity.Warning,
                        "影格斷鏈",
                    $"f{sourceFrameId}",
                    $"{refLabel} 指向對方動作影格 {targetFrameId}（本檔未定義，請確認目標角色是否有 f{targetFrameId}）"));
            }
            else
            {
                issues.Add(new ModHealthIssue(
                    ModHealthSeverity.Error,
                    "影格斷鏈",
                    $"f{sourceFrameId}",
                    $"{refLabel} 指向不存在的影格 {targetFrameId}"));
            }
        }
    }

    internal static BmpExtraAssets ParseBmpExtraAssets(string rawText)
    {
        string? head = null;
        string? small = null;
        var stances = new List<StanceAssetDef>();
        var limbs = new List<string>();

        string[] lines = SplitLines(rawText);
        bool inBmp = false;

        foreach (string raw in lines)
        {
            string t = raw.Trim();
            if (string.IsNullOrEmpty(t) || t.StartsWith("//", StringComparison.Ordinal))
                continue;

            if (t.Equals("<bmp>", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("<bmp_begin>", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("<bmp", StringComparison.OrdinalIgnoreCase))
            {
                inBmp = true;
                continue;
            }

            if (t.Equals("bmp>", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("<bmp_end>", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (!inBmp) continue;

            if (t.StartsWith("head:", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("head ", StringComparison.OrdinalIgnoreCase))
            {
                string[] p = t.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                if (p.Length == 2) head = p[1].Trim();
                continue;
            }

            if (t.StartsWith("small:", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("small ", StringComparison.OrdinalIgnoreCase))
            {
                string[] p = t.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                if (p.Length == 2) small = p[1].Trim();
                continue;
            }

            Match sm = StanceLineRegex.Match(t);
            if (sm.Success)
            {
                var rangeMatch = Regex.Match(t, @"x9_stance\((\d+)-(\d+)\)", RegexOptions.IgnoreCase);
                int start = rangeMatch.Success ? int.Parse(rangeMatch.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
                int end = rangeMatch.Success ? int.Parse(rangeMatch.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
                stances.Add(new StanceAssetDef(start, end, sm.Groups[1].Value));
                continue;
            }

            if (t.StartsWith("limb_", StringComparison.OrdinalIgnoreCase))
            {
                string[] tokens = t.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length >= 2)
                {
                    string key = tokens[0].TrimEnd(':');
                    string second = tokens[1];
                    // 排除純座標數據行（如 limb_head_blood 563 865 ...）
                    if (!key.Equals("limb_head_blood", StringComparison.OrdinalIgnoreCase) &&
                        !key.Equals("limb_hand_weapon", StringComparison.OrdinalIgnoreCase) &&
                        !double.TryParse(second, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                    {
                        limbs.Add(second);
                    }
                }
            }
        }

        return new BmpExtraAssets(head, small, stances, limbs);
    }

    private static Dictionary<string, DiskAssetInfo> ScanDiskInventory(string appRootDir)
    {
        var map = new Dictionary<string, DiskAssetInfo>(StringComparer.OrdinalIgnoreCase);

        foreach (string folder in ScanRootFolders)
        {
            string fullDir = Path.Combine(appRootDir, folder);
            if (!Directory.Exists(fullDir)) continue;

            foreach (string file in Directory.EnumerateFiles(fullDir, "*.*", SearchOption.AllDirectories))
            {
                if (file.Contains("_unused_backup", StringComparison.OrdinalIgnoreCase))
                    continue;

                string rel = NormalizeRelPath(Path.GetRelativePath(appRootDir, file));
                long size = 0;
                try { size = new FileInfo(file).Length; } catch { }

                map[rel] = new DiskAssetInfo(rel, file, folder, size);
            }
        }

        return map;
    }

    private static string? ResolveTxtFileWithRealCase(
        string appRootDir,
        string dataTxtDir,
        string fileRef,
        Dictionary<string, DiskAssetInfo> diskFiles)
    {
        string norm = NormalizeRelPath(fileRef);
        var candidates = new List<string> { norm };
        if (!norm.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            candidates.Add(norm + ".txt");

        foreach (string c in candidates)
        {
            if (diskFiles.TryGetValue(c, out var info))
                return info.FullPath;

            string full1 = Path.Combine(appRootDir, c.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(full1)) return full1;

            string full2 = Path.Combine(dataTxtDir, c.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(full2)) return full2;
        }

        return null;
    }

    private static string? ResolveStageTxtPath(
        string appRootDir,
        string dataTxtDir,
        Dictionary<string, DiskAssetInfo> diskFiles)
    {
        string[] candidates = ["_res_data/_stage.txt", "data/stage.txt", "_stage.txt", "stage.txt"];
        foreach (string c in candidates)
        {
            if (diskFiles.TryGetValue(c, out var info))
                return info.FullPath;
        }

        string fallback = Path.Combine(dataTxtDir, "_stage.txt");
        if (File.Exists(fallback)) return fallback;

        string fallback2 = Path.Combine(appRootDir, "_res_data", "_stage.txt");
        return File.Exists(fallback2) ? fallback2 : null;
    }

    private static string? ResolveBgTxtWithRealCase(
        string bgRelPath,
        string appRootDir,
        Dictionary<string, DiskAssetInfo> diskFiles)
    {
        string norm = NormalizeRelPath(bgRelPath);
        if (diskFiles.TryGetValue(norm, out var info)) return info.FullPath;
        if (!norm.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) &&
            diskFiles.TryGetValue(norm + ".txt", out var infoTxt))
            return infoTxt.FullPath;

        return Lf2rStageParser.ResolveBgTxtPath(bgRelPath, appRootDir);
    }

    private static string? ResolveSpriteRoot(string appRootDir, string txtPath, Lf2BmpHeader header)
    {
        string resPngs = Path.Combine(appRootDir, "_res_pngs");
        if (Directory.Exists(resPngs))
            return resPngs;

        var sheetService = new Lf2SpriteSheetService();
        return sheetService.TryAutoDetectRootDirectory(txtPath, header) ?? appRootDir;
    }

    private static string? ResolveSpriteImageWithRealCase(
        string? spriteRoot,
        string appRootDir,
        string rawAssetPath,
        Dictionary<string, DiskAssetInfo> diskFiles)
    {
        string rel = NormalizeRelPath(rawAssetPath);
        var relCandidates = BuildAssetRelCandidates(spriteRoot, appRootDir, rel);

        foreach (string candidate in relCandidates)
        {
            if (diskFiles.TryGetValue(candidate, out var exact))
                return exact.FullPath;

            string stem = candidate.Contains('.')
                ? candidate[..candidate.LastIndexOf('.')]
                : candidate;

            foreach (string ext in ImageExtensions)
            {
                if (diskFiles.TryGetValue(stem + ext, out var withExt))
                    return withExt.FullPath;
            }
        }

        return Lf2SpriteSheetService.ResolveSheetFilePath(spriteRoot, rawAssetPath);
    }

    private static string? ResolveSpriteJsonWithRealCase(
        string? spriteRoot,
        string appRootDir,
        string rawAssetPath,
        Dictionary<string, DiskAssetInfo> diskFiles)
    {
        string rel = NormalizeRelPath(rawAssetPath);
        var relCandidates = BuildAssetRelCandidates(spriteRoot, appRootDir, rel);

        foreach (string candidate in relCandidates)
        {
            string stem = candidate.Contains('.')
                ? candidate[..candidate.LastIndexOf('.')]
                : candidate;

            if (diskFiles.TryGetValue(stem + ".json", out var info))
                return info.FullPath;

            string direct = Path.Combine(appRootDir, (stem + ".json").Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(direct))
                return direct;
        }

        return null;
    }

    private static string? ResolveAudioWithRealCase(
        string appRootDir,
        string rawAudioPath,
        Dictionary<string, DiskAssetInfo> diskFiles)
    {
        string norm = NormalizeRelPath(rawAudioPath);
        var candidates = new List<string> { norm };
        if (!norm.StartsWith("mp3/", StringComparison.OrdinalIgnoreCase))
            candidates.Add("mp3/" + norm);

        foreach (string c in candidates)
        {
            if (diskFiles.TryGetValue(c, out var exact))
                return exact.FullPath;

            string stem = c.Contains('.') ? c[..c.LastIndexOf('.')] : c;
            foreach (string ext in AudioExtensions)
            {
                if (diskFiles.TryGetValue(stem + ext, out var withExt))
                    return withExt.FullPath;
            }
        }

        string direct = Path.Combine(appRootDir, norm.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(direct)) return direct;
        foreach (string ext in AudioExtensions)
        {
            if (File.Exists(direct + ext)) return direct + ext;
        }

        return null;
    }

    private static List<string> BuildAssetRelCandidates(string? spriteRoot, string appRootDir, string rawRel)
    {
        var list = new List<string>();
        string rootPrefix = string.Empty;

        if (!string.IsNullOrWhiteSpace(spriteRoot))
        {
            string relRoot = NormalizeRelPath(Path.GetRelativePath(appRootDir, spriteRoot));
            if (!relRoot.StartsWith("..", StringComparison.Ordinal) && !string.Equals(relRoot, ".", StringComparison.Ordinal))
                rootPrefix = relRoot.TrimEnd('/') + "/";
        }

        if (!string.IsNullOrEmpty(rootPrefix))
        {
            list.Add(rootPrefix + rawRel);
            if (rawRel.StartsWith("sprite/", StringComparison.OrdinalIgnoreCase))
                list.Add(rootPrefix + rawRel[7..]);
        }

        list.Add("_res_pngs/" + rawRel);
        list.Add(rawRel);
        if (rawRel.StartsWith("sprite/", StringComparison.OrdinalIgnoreCase))
            list.Add("_res_pngs/" + rawRel[7..]);

        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void TrackSharing(Dictionary<string, HashSet<string>> sharingMap, string assetFullPath, string txtFullPath)
    {
        if (!sharingMap.TryGetValue(assetFullPath, out var set))
        {
            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            sharingMap[assetFullPath] = set;
        }
        set.Add(txtFullPath);
    }

    private static bool IsMatchWhitelist(string normRelPath, List<string> rules)
    {
        foreach (string rule in rules)
        {
            if (rule.EndsWith('*'))
            {
                string prefix = rule[..^1];
                if (normRelPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            else if (string.Equals(normRelPath, rule, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static string? DetectSystemNote(string normRelPath, string fullPath, HashSet<string> activeBgDirs)
    {
        string ext = Path.GetExtension(normRelPath);
        if (ext.Equals(".ico", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".icns", StringComparison.OrdinalIgnoreCase))
        {
            return "系統應用程式圖示 (Icon)";
        }

        if (normRelPath.StartsWith("mp3/", StringComparison.OrdinalIgnoreCase))
        {
            string stem = Path.GetFileNameWithoutExtension(normRelPath);
            Match m = SystemMp3NumberRegex.Match(stem);
            if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int num) && num is >= 1 and <= 99)
                return "系統共用音效 (001~099)";
        }

        if (normRelPath.StartsWith("_res_pngs/global/", StringComparison.OrdinalIgnoreCase))
            return "系統全域 UI / 背景圖資 (global)";

        if (normRelPath.StartsWith("_res_pngs/sys/", StringComparison.OrdinalIgnoreCase))
        {
            string file = Path.GetFileNameWithoutExtension(normRelPath);
            if (file.StartsWith("ui", StringComparison.OrdinalIgnoreCase) ||
                file.StartsWith("title", StringComparison.OrdinalIgnoreCase) ||
                file.StartsWith("menu", StringComparison.OrdinalIgnoreCase) ||
                file.StartsWith("font", StringComparison.OrdinalIgnoreCase))
            {
                return "疑似系統介面圖資";
            }
        }

        if (normRelPath.StartsWith("_res_bg/", StringComparison.OrdinalIgnoreCase))
        {
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir) && activeBgDirs.Contains(dir))
            {
                string fn = Path.GetFileName(normRelPath);
                if (fn.Equals("bg.txt", StringComparison.OrdinalIgnoreCase) ||
                    fn.Contains("_x1.", StringComparison.OrdinalIgnoreCase) ||
                    fn.Contains("_x2.", StringComparison.OrdinalIgnoreCase))
                {
                    return "同背景目錄低畫質／備用圖資";
                }
            }
        }

        return null;
    }

    private static readonly HashSet<string> EngineScriptExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".js", ".mjs", ".cjs", ".html", ".htm"
    };

    private static void ScanEngineScriptReferences(
        string appRootDir,
        Dictionary<string, DiskAssetInfo> diskFilesByNormRel,
        Action<string?, string, string, string, string> markUsed)
    {
        var scriptFiles = EnumerateRootEngineScripts(appRootDir);
        if (scriptFiles.Count == 0)
            return;

        foreach (string scriptPath in scriptFiles)
        {
            string scriptName = Path.GetFileName(scriptPath);
            HashSet<string> tokens;
            try
            {
                string content = File.ReadAllText(scriptPath, Encoding.UTF8);
                tokens = ExtractQuotedScriptTokens(content);
            }
            catch
            {
                continue;
            }

            if (tokens.Count == 0) continue;

            var normalizedTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string t in tokens)
            {
                string norm = t.Replace('\\', '/').Trim();
                while (norm.StartsWith("./", StringComparison.Ordinal))
                    norm = norm[2..];
                norm = norm.TrimStart('/');
                if (norm.Length >= 3)
                    normalizedTokens.Add(norm);
            }

            foreach (var disk in diskFilesByNormRel.Values)
            {
                string rel = disk.NormRel;
                string relNoExt = StripExtension(rel);
                int firstSlash = rel.IndexOf('/');
                string subRel = firstSlash >= 0 ? rel[(firstSlash + 1)..] : rel;
                string subRelNoExt = StripExtension(subRel);
                string fileName = Path.GetFileName(rel);

                string? matchedHit = null;
                if (normalizedTokens.Contains(rel)) matchedHit = rel;
                else if (relNoExt.Contains('/') && normalizedTokens.Contains(relNoExt)) matchedHit = relNoExt;
                else if (subRel.Contains('/') && normalizedTokens.Contains(subRel)) matchedHit = subRel;
                else if (subRelNoExt.Contains('/') && normalizedTokens.Contains(subRelNoExt)) matchedHit = subRelNoExt;
                else if (normalizedTokens.Contains(fileName)) matchedHit = fileName;

                if (matchedHit != null)
                {
                    markUsed(disk.FullPath, "遊戲引擎", scriptName, scriptPath, $"腳本引用：\"{matchedHit}\"");
                }
            }
        }
    }

    private static List<string> EnumerateRootEngineScripts(string appRootDir)
    {
        var results = new List<string>();
        try
        {
            foreach (string file in Directory.EnumerateFiles(appRootDir, "*.*", SearchOption.TopDirectoryOnly))
            {
                string ext = Path.GetExtension(file);
                if (!EngineScriptExtensions.Contains(ext))
                    continue;

                string fn = Path.GetFileName(file);
                if (fn.Equals("mod_converter.js", StringComparison.OrdinalIgnoreCase) ||
                    fn.Contains("備份", StringComparison.OrdinalIgnoreCase) ||
                    fn.Contains("backup", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var info = new FileInfo(file);
                if (info.Length <= 32 * 1024 * 1024)
                    results.Add(file);
            }
        }
        catch
        {
            // 略過讀取失敗
        }

        return results;
    }

    private static HashSet<string> ExtractQuotedScriptTokens(string text)
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int len = text.Length;

        for (int i = 0; i < len; i++)
        {
            char quote = text[i];
            if (quote is not ('"' or '\'' or '`'))
                continue;

            int start = i + 1;
            int j = start;
            int limit = Math.Min(len, start + 180);
            bool closed = false;

            while (j < limit)
            {
                char ch = text[j];
                if (ch == '\\')
                {
                    j += 2;
                    continue;
                }
                if (ch == quote)
                {
                    closed = true;
                    break;
                }
                if (ch is '\r' or '\n' or ';' or '{' or '}' or '<' or '>' or '=' or '[' or ']' or '?' or '*')
                    break;
                j++;
            }

            if (closed && j > start)
            {
                string raw = text.Substring(start, j - start).Trim();
                if (raw.Length >= 3)
                    tokens.Add(raw);
                i = j;
            }
        }

        return tokens;
    }

    private static string StripExtension(string path)
    {
        int slash = path.LastIndexOf('/');
        int dot = path.LastIndexOf('.');
        return dot > slash ? path[..dot] : path;
    }

    private static List<string> ParseFileEditingEntries(string[] lines)
    {
        var result = new List<string>();
        bool inSection = false;
        foreach (string raw in lines)
        {
            string t = raw.Trim();
            if (t.Equals("<file_editing>", StringComparison.OrdinalIgnoreCase))
            {
                inSection = true;
                continue;
            }
            if (t.Equals("<file_editing_end>", StringComparison.OrdinalIgnoreCase))
            {
                inSection = false;
                continue;
            }
            if (!inSection || string.IsNullOrWhiteSpace(t) || t.StartsWith('#') || t.StartsWith("//", StringComparison.Ordinal))
                continue;
            result.Add(t);
        }
        return result;
    }

    private static List<RawDataObject> ParseDataTxtObjects(string[] lines)
    {
        var result = new List<RawDataObject>();
        bool inObject = false;
        int idx = 0;

        int? pendingId = null;
        int pendingType = 0;
        string? pendingFile = null;
        string pendingComment = string.Empty;
        int pendingLine = -1;

        for (int i = 0; i < lines.Length; i++)
        {
            string raw = lines[i];
            string t = raw.Trim();
            if (string.IsNullOrEmpty(t) || t.StartsWith("//", StringComparison.Ordinal) || t.StartsWith('#'))
                continue;

            if (t.Equals("<object>", StringComparison.OrdinalIgnoreCase))
            {
                inObject = true;
                pendingId = null;
                pendingType = 0;
                pendingFile = null;
                pendingComment = string.Empty;
                pendingLine = -1;
                continue;
            }

            if (t.Equals("<object_end>", StringComparison.OrdinalIgnoreCase))
            {
                if (inObject && pendingId.HasValue && !string.IsNullOrEmpty(pendingFile))
                    result.Add(new RawDataObject(idx++, pendingId.Value, pendingType, pendingFile, pendingComment, pendingLine));

                inObject = false;
                pendingId = null;
                pendingFile = null;
                continue;
            }

            if (!inObject) continue;

            int hashIdx = t.IndexOf('#');
            string left = hashIdx >= 0 ? t[..hashIdx].Trim() : t;
            string comment = hashIdx >= 0 ? t[(hashIdx + 1)..].Trim() : string.Empty;

            Match idMatch = IdTokenRegex.Match(left);
            Match typeMatch = TypeTokenRegex.Match(left);
            Match fileMatch = FileTokenRegex.Match(left);

            if (idMatch.Success && fileMatch.Success)
            {
                int id = int.Parse(idMatch.Groups[2].Value, CultureInfo.InvariantCulture);
                int type = typeMatch.Success ? int.Parse(typeMatch.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
                string file = fileMatch.Groups[1].Value;
                result.Add(new RawDataObject(idx++, id, type, file, comment, i));

                pendingId = null;
                pendingFile = null;
                pendingComment = string.Empty;
                continue;
            }

            if (idMatch.Success)
            {
                pendingId = int.Parse(idMatch.Groups[2].Value, CultureInfo.InvariantCulture);
                pendingLine = i;
            }
            if (typeMatch.Success)
            {
                pendingType = int.Parse(typeMatch.Groups[1].Value, CultureInfo.InvariantCulture);
            }
            if (fileMatch.Success)
            {
                pendingFile = fileMatch.Groups[1].Value;
                if (!string.IsNullOrEmpty(comment))
                    pendingComment = comment;
            }
        }

        return result;
    }

    internal static string NormalizeRelPath(string path) =>
        path.Trim().Replace('\\', '/').TrimStart('/');

    private static string[] SplitLines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');

    internal sealed record RawDataObject(int EntryIndex, int Id, int TypeCode, string FileRef, string Comment, int LineIndex);

    internal sealed record StanceAssetDef(int StartPic, int EndPic, string RawPath);

    internal sealed record BmpExtraAssets(
        string? HeadPath,
        string? SmallPath,
        IReadOnlyList<StanceAssetDef> Stances,
        IReadOnlyList<string> LimbPaths);

    private sealed record DiskAssetInfo(string NormRel, string FullPath, string Category, long SizeBytes);

    private sealed class WorkingObjectData
    {
        public RawDataObject Raw { get; }
        public string? ResolvedTxtPath { get; }
        public bool FileExists { get; }
        public string ObjectName { get; }
        public string DataFileStem { get; }
        public string FormatLabel { get; }
        public Lf2ParsedDocument? ParsedDoc { get; }
        public string? SpriteRootDir { get; }
        public BmpExtraAssets BmpExtras { get; }
        public IReadOnlyList<ModObjectSheetRef> SheetRefs { get; }
        public IReadOnlyList<string> DirectAssetPaths { get; }
        public IReadOnlyList<(int FrameId, int Oid, int? Action, bool IsReboundSelf)> DirectOidRefs { get; }
        public List<ModHealthIssue> Issues { get; }
        public List<ModNameConsistencyItem> ConsistencyItems { get; }
        public byte[]? ThumbnailBytes { get; set; }

        public WorkingObjectData(
            RawDataObject Raw,
            string? ResolvedTxtPath,
            bool FileExists,
            string ObjectName,
            string DataFileStem,
            string FormatLabel,
            Lf2ParsedDocument? ParsedDoc,
            string? SpriteRootDir,
            BmpExtraAssets BmpExtras,
            IReadOnlyList<ModObjectSheetRef> SheetRefs,
            IReadOnlyList<string> DirectAssetPaths,
            IReadOnlyList<(int FrameId, int Oid, int? Action, bool IsReboundSelf)> DirectOidRefs,
            List<ModHealthIssue> Issues,
            List<ModNameConsistencyItem> ConsistencyItems,
            byte[]? ThumbnailBytes)
        {
            this.Raw = Raw;
            this.ResolvedTxtPath = ResolvedTxtPath;
            this.FileExists = FileExists;
            this.ObjectName = ObjectName;
            this.DataFileStem = DataFileStem;
            this.FormatLabel = FormatLabel;
            this.ParsedDoc = ParsedDoc;
            this.SpriteRootDir = SpriteRootDir;
            this.BmpExtras = BmpExtras;
            this.SheetRefs = SheetRefs;
            this.DirectAssetPaths = DirectAssetPaths;
            this.DirectOidRefs = DirectOidRefs;
            this.Issues = Issues;
            this.ConsistencyItems = ConsistencyItems;
            this.ThumbnailBytes = ThumbnailBytes;
        }
    }
}