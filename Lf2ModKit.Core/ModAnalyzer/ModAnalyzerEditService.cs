using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Lf2ModKit.Core.FrameInspector;

namespace Lf2ModKit.Core.ModAnalyzer;

public static class ModAnalyzerEditService
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
    private static readonly Regex FileTagPathRegex = new(
        @"^(\s*(?:file|x9_stance)\([^)]*\):?\s+)(\S+)(.*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BmpNameLineRegex = new(
        @"^(\s*name(?::|\s)\s*)(.*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DataFileRefRegex = new(
        @"(\bfile:\s*)(\S+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex JsonFrameSuffixRegex = new(
        @"-(-?\d+)\.png$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static ModRenamePlan BuildRenamePlan(ModScanReport report, ModRenameRequest req)
    {
        var obj = report.Objects.FirstOrDefault(o => o.EntryIndex == req.ObjectEntryIndex);
        if (obj == null)
            return new ModRenamePlan(false, "找不到指定的物件。", Array.Empty<ModRenamePlannedOp>(), Array.Empty<string>());

        if (!obj.FileExists || string.IsNullOrWhiteSpace(obj.ResolvedTxtPath))
            return new ModRenamePlan(false, "該物件的 .txt 檔案不存在，無法執行修改。", Array.Empty<ModRenamePlannedOp>(), Array.Empty<string>());

        string newStem = req.NewDataFileStem.Trim();
        if (newStem.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            newStem = newStem[..^4];

        if (string.IsNullOrWhiteSpace(newStem) || newStem.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || newStem.Contains('/') || newStem.Contains('\\'))
            return new ModRenamePlan(false, "目標資料檔名含有不合法字元或為空。", Array.Empty<ModRenamePlannedOp>(), Array.Empty<string>());

        var ops = new List<ModRenamePlannedOp>();
        var warnings = new List<string>();
        bool canExecute = true;

        string oldTxtPath = obj.ResolvedTxtPath;
        string txtDir = Path.GetDirectoryName(oldTxtPath)!;
        string newTxtPath = Path.Combine(txtDir, newStem + ".txt");
        bool changingTxtName = !string.Equals(oldTxtPath, newTxtPath, StringComparison.Ordinal);

        if (changingTxtName && !string.Equals(oldTxtPath, newTxtPath, StringComparison.OrdinalIgnoreCase) && File.Exists(newTxtPath))
        {
            return new ModRenamePlan(
                false,
                $"目標設定檔已存在：{Path.GetFileName(newTxtPath)}，請換一個名稱。",
                Array.Empty<ModRenamePlannedOp>(),
                [$"檔案已存在：{newTxtPath}"]);
        }

        var assetByPath = report.AllAssets.ToDictionary(a => a.FullPath, StringComparer.OrdinalIgnoreCase);

        if (changingTxtName)
        {
            ops.Add(new ModRenamePlannedOp(
                "更名設定檔",
                newTxtPath,
                $"{Path.GetFileName(oldTxtPath)} → {Path.GetFileName(newTxtPath)}",
                false,
                null,
                oldTxtPath));

            string relNewFileRef = ModAnalyzerService.NormalizeRelPath(
                Path.Combine(Path.GetRelativePath(report.AppRootDir, txtDir), newStem));

            ops.Add(new ModRenamePlannedOp(
                "更新索引路徑",
                report.DataTxtPath,
                $"file: {obj.FileRef} → {relNewFileRef}",
                false,
                null,
                report.DataTxtPath));
        }
        else
        {
            var dataRefItem = obj.ConsistencyItems.FirstOrDefault(c => c.FieldKind == "data_file");
            if (dataRefItem is { IsMatch: false })
            {
                ops.Add(new ModRenamePlannedOp(
                    "修復索引路徑",
                    report.DataTxtPath,
                    $"file: {dataRefItem.CurrentValue} → {dataRefItem.ExpectedValue}",
                    false,
                    null,
                    report.DataTxtPath));
            }
        }

        string currentBmpName = obj.ConsistencyItems.FirstOrDefault(c => c.FieldKind == "bmp_name")?.CurrentValue ?? obj.ObjectName;
        string newBmpName = req.NewBmpName.Trim();
        if (!string.IsNullOrWhiteSpace(newBmpName) && !string.Equals(currentBmpName, newBmpName, StringComparison.Ordinal))
        {
            ops.Add(new ModRenamePlannedOp(
                "更新 <bmp> name",
                newTxtPath,
                $"name: {currentBmpName} → {newBmpName}",
                false,
                null,
                oldTxtPath));
        }

        for (int i = 0; i < obj.SheetRefs.Count; i++)
        {
            var sheet = obj.SheetRefs[i];
            if (!sheet.PngExists && !sheet.JsonExists)
                continue;

            var otherSharers = CollectOtherSharers(assetByPath, sheet.PngPath, sheet.JsonPath, oldTxtPath);
            bool hasSharingConflict = otherSharers.Count > 0;

            string currentSheetStem = Path.GetFileNameWithoutExtension(sheet.PngPath ?? sheet.JsonPath ?? sheet.RawRef);
            string targetSheetStem = currentSheetStem;

            if (req.RenameExclusiveSheets && changingTxtName)
            {
                string candidateStem = BuildDerivedSheetStem(obj.DataFileStem, newStem, currentSheetStem, i);
                if (!string.Equals(currentSheetStem, candidateStem, StringComparison.Ordinal))
                {
                    if (hasSharingConflict && !req.AlsoUpdateSharedReferences)
                    {
                        string sharerList = string.Join("、", otherSharers.Select(Path.GetFileName));
                        warnings.Add($"圖集 {currentSheetStem} 同時被 {sharerList} 引用，已略過更名實體圖檔以免影響其他物件。");
                        string fallbackKey = sheet.PngPath ?? sheet.JsonPath ?? sheet.RawRef;
                        ops.Add(new ModRenamePlannedOp(
                            "保留共用圖集",
                            fallbackKey,
                            $"因被 {sharerList} 共用，維持原名 {currentSheetStem}",
                            true,
                            $"同時被以下檔案引用：{sharerList}",
                            fallbackKey));
                    }
                    else
                    {
                        targetSheetStem = candidateStem;
                        string? pngDir = sheet.PngPath != null ? Path.GetDirectoryName(sheet.PngPath) : null;
                        string? jsonDir = sheet.JsonPath != null ? Path.GetDirectoryName(sheet.JsonPath) : null;

                        if (sheet.PngExists && pngDir != null)
                        {
                            string newPngPath = Path.Combine(pngDir, targetSheetStem + Path.GetExtension(sheet.PngPath!));
                            if (!string.Equals(sheet.PngPath, newPngPath, StringComparison.OrdinalIgnoreCase) && File.Exists(newPngPath))
                            {
                                canExecute = false;
                                warnings.Add($"目標圖檔已存在：{Path.GetFileName(newPngPath)}");
                            }

                            ops.Add(new ModRenamePlannedOp(
                                hasSharingConflict ? "更名共用圖檔" : "更名圖檔",
                                newPngPath,
                                $"{Path.GetFileName(sheet.PngPath)} → {Path.GetFileName(newPngPath)}",
                                hasSharingConflict,
                                hasSharingConflict ? $"連帶影響：{string.Join("、", otherSharers.Select(Path.GetFileName))}" : null,
                                sheet.PngPath));
                        }

                        if (sheet.JsonExists && jsonDir != null)
                        {
                            string newJsonPath = Path.Combine(jsonDir, targetSheetStem + ".json");
                            ops.Add(new ModRenamePlannedOp(
                                hasSharingConflict ? "更名共用 JSON" : "更名 JSON",
                                newJsonPath,
                                $"{Path.GetFileName(sheet.JsonPath)} → {Path.GetFileName(newJsonPath)}",
                                hasSharingConflict,
                                hasSharingConflict ? $"連帶影響：{string.Join("、", otherSharers.Select(Path.GetFileName))}" : null,
                                sheet.JsonPath));
                        }

                        string newSheetRel = BuildNewSheetRelRef(sheet.RawRef, targetSheetStem);
                        ops.Add(new ModRenamePlannedOp(
                            "更新圖集路徑",
                            newTxtPath,
                            $"{sheet.RawRef} → {newSheetRel}",
                            false,
                            null,
                            oldTxtPath));

                        if (hasSharingConflict && req.AlsoUpdateSharedReferences)
                        {
                            foreach (string otherTxt in otherSharers)
                            {
                                ops.Add(new ModRenamePlannedOp(
                                    "連動更新引用路徑",
                                    otherTxt,
                                    $"將 {sheet.RawRef} 同步改為 {newSheetRel}",
                                    true,
                                    "共用此圖集的其他設定檔",
                                    otherTxt));
                            }
                        }
                    }
                }
            }

            if (req.FixJsonMetaAndKeys && sheet.JsonExists && !sheet.IsStanceSheet)
            {
                bool jsonSharedConflict = otherSharers.Count > 0;
                bool willRenameSheet = !string.Equals(currentSheetStem, targetSheetStem, StringComparison.Ordinal);

                var jsonMetaItem = obj.ConsistencyItems.FirstOrDefault(c =>
                    c.FieldKind == "json_meta_image" &&
                    string.Equals(c.TargetFilePath, sheet.JsonPath, StringComparison.OrdinalIgnoreCase));
                var jsonKeyItem = obj.ConsistencyItems.FirstOrDefault(c =>
                    c.FieldKind == "json_frame_keys" &&
                    string.Equals(c.TargetFilePath, sheet.JsonPath, StringComparison.OrdinalIgnoreCase));

                bool needsJsonFix = willRenameSheet ||
                                    changingTxtName ||
                                    (jsonMetaItem != null && !jsonMetaItem.IsMatch) ||
                                    (jsonKeyItem != null && !jsonKeyItem.IsMatch);

                if (needsJsonFix)
                {
                    if (jsonSharedConflict && !req.AlsoUpdateSharedReferences)
                    {
                        string sharerList = string.Join("、", otherSharers.Select(Path.GetFileName));
                        warnings.Add($"{Path.GetFileName(sheet.JsonPath)} 被 {sharerList} 共用；直接重寫影格鍵名會導致那些物件對不上圖集，已略過重寫。");
                        ops.Add(new ModRenamePlannedOp(
                            "保留共用 JSON 鍵名",
                            sheet.JsonPath!,
                            $"因被 {sharerList} 共用，未改動鍵名（若要強制重寫請勾選「若有共用衝突連同更名」）",
                            true,
                            $"共用影響：{sharerList}",
                            sheet.JsonPath));
                    }
                    else
                    {
                        string expectedPng = targetSheetStem + (sheet.PngExists ? Path.GetExtension(sheet.PngPath!) : ".png");
                        ops.Add(new ModRenamePlannedOp(
                            "修復 meta.image 與鍵名",
                            sheet.JsonPath!,
                            $"meta.image → {expectedPng}；鍵名對齊 {newStem}-{targetSheetStem}-{{pic}}.png",
                            jsonSharedConflict,
                            jsonSharedConflict ? $"注意：共用此 JSON 的 {string.Join("、", otherSharers.Select(Path.GetFileName))} 鍵名規則可能受影響" : null,
                            sheet.JsonPath));
                    }
                }
            }
        }

        int fileCount = ops
            .Select(o => o.SourceGroupKey ?? o.TargetPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        string summary = ops.Count == 0
            ? "目前設定與目標完全一致，沒有需要執行的異動。"
            : $"預計會動到 {fileCount} 個檔案（點擊樹狀圖裡的檔案方塊可展開細項）" +
              (warnings.Count > 0 ? $"｜含 {warnings.Count} 項共用提示" : string.Empty);

        return new ModRenamePlan(canExecute && ops.Count > 0, summary, ops, warnings);
    }

    public static ModRenameResult ExecuteRename(ModScanReport report, ModRenameRequest req)
    {
        var plan = BuildRenamePlan(report, req);
        if (!plan.CanExecute)
            return new ModRenameResult(false, plan.Summary, 0, plan.ConflictWarnings);

        var obj = report.Objects.First(o => o.EntryIndex == req.ObjectEntryIndex);
        string oldTxtPath = obj.ResolvedTxtPath!;
        string txtDir = Path.GetDirectoryName(oldTxtPath)!;
        string newStem = req.NewDataFileStem.Trim();
        if (newStem.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            newStem = newStem[..^4];
        string newTxtPath = Path.Combine(txtDir, newStem + ".txt");

        var assetByPath = report.AllAssets.ToDictionary(a => a.FullPath, StringComparer.OrdinalIgnoreCase);
        var modifiedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>(plan.ConflictWarnings);

        // 1. 更名 .txt 與更新 _data.txt
        bool changingTxtName = !string.Equals(oldTxtPath, newTxtPath, StringComparison.Ordinal);
        if (changingTxtName)
        {
            SafeMoveFile(oldTxtPath, newTxtPath);
            modifiedFiles.Add(newTxtPath);
        }

        string relNewFileRef = ModAnalyzerService.NormalizeRelPath(
            Path.Combine(Path.GetRelativePath(report.AppRootDir, txtDir), newStem));
        if (PatchDataTxtObjectFileRef(report.DataTxtPath, obj.DataTxtLineIndex, obj.FileRef, relNewFileRef))
            modifiedFiles.Add(report.DataTxtPath);

        // 2. 更新 <bmp> name 與收集圖集替換表
        var sheetPathReplacements = new List<(string OldRel, string NewRel)>();
        var otherTxtUpdates = new Dictionary<string, List<(string OldRel, string NewRel)>>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < obj.SheetRefs.Count; i++)
        {
            var sheet = obj.SheetRefs[i];
            if (!sheet.PngExists && !sheet.JsonExists) continue;

            var otherSharers = CollectOtherSharers(assetByPath, sheet.PngPath, sheet.JsonPath, oldTxtPath);
            bool hasSharingConflict = otherSharers.Count > 0;
            string currentSheetStem = Path.GetFileNameWithoutExtension(sheet.PngPath ?? sheet.JsonPath ?? sheet.RawRef);
            string targetSheetStem = currentSheetStem;

            string? currentPngPath = sheet.PngPath;
            string? currentJsonPath = sheet.JsonPath;

            if (req.RenameExclusiveSheets && changingTxtName && (!hasSharingConflict || req.AlsoUpdateSharedReferences))
            {
                string candidateStem = BuildDerivedSheetStem(obj.DataFileStem, newStem, currentSheetStem, i);
                if (!string.Equals(currentSheetStem, candidateStem, StringComparison.Ordinal))
                {
                    targetSheetStem = candidateStem;
                    string newSheetRel = BuildNewSheetRelRef(sheet.RawRef, targetSheetStem);
                    sheetPathReplacements.Add((sheet.RawRef, newSheetRel));

                    if (sheet.PngExists && sheet.PngPath != null)
                    {
                        string newPngPath = Path.Combine(Path.GetDirectoryName(sheet.PngPath)!, targetSheetStem + Path.GetExtension(sheet.PngPath));
                        SafeMoveFile(sheet.PngPath, newPngPath);
                        currentPngPath = newPngPath;
                        modifiedFiles.Add(newPngPath);
                    }

                    if (sheet.JsonExists && sheet.JsonPath != null)
                    {
                        string newJsonPath = Path.Combine(Path.GetDirectoryName(sheet.JsonPath)!, targetSheetStem + ".json");
                        SafeMoveFile(sheet.JsonPath, newJsonPath);
                        currentJsonPath = newJsonPath;
                        modifiedFiles.Add(newJsonPath);
                    }

                    if (hasSharingConflict && req.AlsoUpdateSharedReferences)
                    {
                        foreach (string otherTxt in otherSharers)
                        {
                            if (!otherTxtUpdates.TryGetValue(otherTxt, out var list))
                            {
                                list = new List<(string OldRel, string NewRel)>();
                                otherTxtUpdates[otherTxt] = list;
                            }
                            list.Add((sheet.RawRef, newSheetRel));
                        }
                    }
                }
            }

            if (req.FixJsonMetaAndKeys && currentJsonPath != null && File.Exists(currentJsonPath) && !sheet.IsStanceSheet)
            {
                if (!hasSharingConflict || req.AlsoUpdateSharedReferences)
                {
                    string expectedPngName = currentPngPath != null
                        ? Path.GetFileName(currentPngPath)
                        : targetSheetStem + ".png";

                    if (RewriteAtlasJsonMetaAndKeys(currentJsonPath, expectedPngName, newStem, targetSheetStem, sheet.StartPic))
                        modifiedFiles.Add(currentJsonPath);
                }
            }
        }

        // 3. 更新本體 .txt (<bmp> name 與 file(...) 路徑)
        string targetBmpName = string.IsNullOrWhiteSpace(req.NewBmpName.Trim()) ? obj.ObjectName : req.NewBmpName.Trim();
        if (PatchObjectTxtHeader(newTxtPath, targetBmpName, sheetPathReplacements))
            modifiedFiles.Add(newTxtPath);

        // 4. 若使用者允許連帶更新其他共用此圖集的 .txt
        foreach (var (otherTxt, reps) in otherTxtUpdates)
        {
            if (File.Exists(otherTxt) && PatchObjectTxtHeader(otherTxt, null, reps))
                modifiedFiles.Add(otherTxt);
        }

        return new ModRenameResult(
            true,
            $"修復／更名完成，共更新 {modifiedFiles.Count} 個檔案。",
            modifiedFiles.Count,
            warnings);
    }

    public static ModBackupResult MoveOrphansToBackup(ModScanReport report, IReadOnlyList<ModAssetInventoryItem> selectedOrphans)
    {
        if (selectedOrphans.Count == 0)
            return new ModBackupResult(false, "請先勾選至少一個要移入備份夾的檔案。", string.Empty, 0, Array.Empty<string>());

        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        string backupRoot = Path.Combine(report.AppRootDir, "_unused_backup", stamp);

        int moved = 0;
        var failed = new List<string>();

        foreach (var item in selectedOrphans)
        {
            try
            {
                if (!File.Exists(item.FullPath))
                {
                    failed.Add($"檔案已不存在：{item.RelativePath}");
                    continue;
                }

                string dest = Path.Combine(backupRoot, item.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                string? destDir = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(destDir))
                    Directory.CreateDirectory(destDir);

                File.Move(item.FullPath, dest, overwrite: false);
                moved++;
            }
            catch (Exception ex)
            {
                failed.Add($"{item.RelativePath}：{ex.Message}");
            }
        }

        string msg = failed.Count == 0
            ? $"已將 {moved} 個未使用檔案安全搬移至 _unused_backup\\{stamp}。"
            : $"已搬移 {moved} 個檔案，另有 {failed.Count} 個失敗。";

        return new ModBackupResult(moved > 0, msg, backupRoot, moved, failed);
    }

    public static ModExportResult ExportCleanPackage(ModScanReport report, ModExportRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.TargetDir))
            return new ModExportResult(false, "請指定匯出目標資料夾。", string.Empty, 0, 0, 0, 0, Array.Empty<string>());

        bool hasBaseline = report.BaselineSummary?.HasBaseline == true;
        bool excludeVanilla = req.ExcludeUnchangedVanillaFiles && hasBaseline;
        var assetByPath = report.AllAssets.ToDictionary(a => a.FullPath, StringComparer.OrdinalIgnoreCase);

        var objByIndex = report.Objects.ToDictionary(o => o.EntryIndex);
        var objById = new Dictionary<int, ModObjectSummary>();
        foreach (var o in report.Objects)
            objById.TryAdd(o.Id, o);

        var exportObjects = new List<ModObjectSummary>();
        var filesToCopy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (req.ExportAllActive)
        {
            exportObjects.AddRange(report.Objects);
            foreach (var asset in report.AllAssets.Where(a => a.IsUsed))
                filesToCopy.Add(asset.FullPath);
        }
        else
        {
            var exportedIndices = new HashSet<int>();
            foreach (int idx in req.SelectedObjectEntryIndices)
            {
                if (!objByIndex.TryGetValue(idx, out var rootObj))
                    continue;

                if (exportedIndices.Add(rootObj.EntryIndex))
                {
                    exportObjects.Add(rootObj);
                    foreach (string p in rootObj.DirectAssetPaths)
                        filesToCopy.Add(p);
                }

                foreach (var node in rootObj.OutgoingOidNodes)
                {
                    if (!node.Exists || !objById.TryGetValue(node.TargetOid, out var depObj))
                        continue;

                    if (exportedIndices.Add(depObj.EntryIndex))
                    {
                        exportObjects.Add(depObj);
                        foreach (string p in depObj.DirectAssetPaths)
                            filesToCopy.Add(p);
                    }
                }
            }
        }

        if (exportObjects.Count == 0)
            return new ModExportResult(false, "沒有選取任何可匯出的物件。", req.TargetDir, 0, 0, 0, 0, Array.Empty<string>());

        if (excludeVanilla)
        {
            filesToCopy.RemoveWhere(p =>
                assetByPath.TryGetValue(p, out var aInfo) &&
                aInfo.VanillaStatus == ModVanillaStatus.VanillaUnchanged);

            if (filesToCopy.Count == 0)
            {
                return new ModExportResult(
                    false,
                    "相較於 Steam 原版基準，選取範圍內沒有任何新增或修改過的檔案可匯出。",
                    req.TargetDir,
                    0, 0, 0, 0,
                    Array.Empty<string>());
            }
        }

        Directory.CreateDirectory(req.TargetDir);

        int copiedCount = 0;
        foreach (string srcFull in filesToCopy)
        {
            if (!File.Exists(srcFull)) continue;
            string rel = Path.GetRelativePath(report.AppRootDir, srcFull);
            if (rel.StartsWith("..", StringComparison.Ordinal)) continue;

            if (!req.ExportAllActive &&
                req.GenerateAnnotatedDataTxt &&
                string.Equals(srcFull, report.DataTxtPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string dstFull = Path.Combine(req.TargetDir, rel);
            string? dstDir = Path.GetDirectoryName(dstFull);
            if (!string.IsNullOrEmpty(dstDir))
                Directory.CreateDirectory(dstDir);

            File.Copy(srcFull, dstFull, overwrite: true);
            copiedCount++;
        }

        if (!req.ExportAllActive && req.GenerateAnnotatedDataTxt)
        {
            string outDataRel = Path.GetRelativePath(report.AppRootDir, report.DataTxtPath);
            string outDataPath = Path.Combine(req.TargetDir, outDataRel);
            string? outDataDir = Path.GetDirectoryName(outDataPath);
            if (!string.IsNullOrEmpty(outDataDir))
                Directory.CreateDirectory(outDataDir);

            string annotatedDataTxt = BuildAnnotatedPartialDataTxt(
                report.DataTxtPath,
                exportObjects,
                req.SelectedObjectEntryIndices,
                excludeVanilla);
            File.WriteAllText(outDataPath, annotatedDataTxt, Utf8NoBom);
            copiedCount++;
        }

        int deletedCount = 0;
        var retainedNotes = new List<string>();

        if (!req.ExportAllActive && req.DeleteExclusiveSourceAfterExport)
        {
            var exportedTxtPaths = new HashSet<string>(
                exportObjects.Where(o => o.ResolvedTxtPath != null).Select(o => o.ResolvedTxtPath!),
                StringComparer.OrdinalIgnoreCase);

            var retainedObjectTxts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var expObj in exportObjects)
            {
                if (expObj.ResolvedTxtPath == null) continue;

                if (hasBaseline && expObj.VanillaStatus == ModVanillaStatus.VanillaUnchanged)
                {
                    retainedObjectTxts.Add(expObj.ResolvedTxtPath);
                    retainedNotes.Add($"{Path.GetFileName(expObj.ResolvedTxtPath)}（Steam 原版未改物件，已保護保留）");
                    continue;
                }

                var remainingCallers = expObj.IncomingRefs
                    .Where(r => !string.Equals(r.SourceKind, "物件", StringComparison.Ordinal) || !exportedTxtPaths.Contains(r.SourceFilePath))
                    .ToList();

                if (remainingCallers.Count > 0)
                {
                    retainedObjectTxts.Add(expObj.ResolvedTxtPath);
                    string callerNames = string.Join("、", remainingCallers.Select(c => c.SourceName).Distinct().Take(3));
                    retainedNotes.Add($"{Path.GetFileName(expObj.ResolvedTxtPath)}（仍被 {callerNames} 等引用，已保留）");
                }
            }

            var actualRemovedDataLineIndices = new HashSet<int>();
            foreach (var expObj in exportObjects)
            {
                if (expObj.ResolvedTxtPath != null && !retainedObjectTxts.Contains(expObj.ResolvedTxtPath))
                    actualRemovedDataLineIndices.Add(expObj.DataTxtLineIndex);
            }

            foreach (string srcFull in filesToCopy)
            {
                if (!File.Exists(srcFull)) continue;
                if (string.Equals(srcFull, report.DataTxtPath, StringComparison.OrdinalIgnoreCase)) continue;
                if (report.StageTxtPath != null && string.Equals(srcFull, report.StageTxtPath, StringComparison.OrdinalIgnoreCase)) continue;

                if (retainedObjectTxts.Contains(srcFull))
                    continue;

                if (assetByPath.TryGetValue(srcFull, out var assetInfo))
                {
                    if (hasBaseline && assetInfo.VanillaStatus == ModVanillaStatus.VanillaUnchanged)
                    {
                        retainedNotes.Add($"{assetInfo.RelativePath}（Steam 原版未改檔，已保護保留）");
                        continue;
                    }

                    if (assetInfo.IsWhitelisted || !string.IsNullOrEmpty(assetInfo.SystemNote))
                    {
                        retainedNotes.Add($"{assetInfo.RelativePath}（{assetInfo.SystemNote ?? "白名單保護"}，已保留）");
                        continue;
                    }

                    var remainingRefs = assetInfo.UsedByRefs.Where(r =>
                        !exportedTxtPaths.Contains(r.SourceFilePath) || retainedObjectTxts.Contains(r.SourceFilePath)).ToList();

                    if (exportedTxtPaths.Contains(srcFull))
                    {
                        remainingRefs = remainingRefs
                            .Where(r => !string.Equals(r.SourceFilePath, report.DataTxtPath, StringComparison.OrdinalIgnoreCase))
                            .ToList();
                    }

                    if (remainingRefs.Count > 0)
                    {
                        string refsPreview = string.Join("、", remainingRefs.Select(r => r.SourceName).Distinct().Take(3));
                        retainedNotes.Add($"{assetInfo.RelativePath}（仍被 {refsPreview} 使用，已保留）");
                        continue;
                    }
                }

                try
                {
                    File.Delete(srcFull);
                    deletedCount++;
                }
                catch (Exception ex)
                {
                    retainedNotes.Add($"{Path.GetFileName(srcFull)} 刪除失敗：{ex.Message}");
                }
            }

            if (actualRemovedDataLineIndices.Count > 0)
            {
                RemoveLinesFromDataTxt(report.DataTxtPath, actualRemovedDataLineIndices);
            }
        }

        int effectiveObjectCount = excludeVanilla
            ? exportObjects.Count(o => o.IsModChangedOrAdded)
            : exportObjects.Count;

        string modePrefix = excludeVanilla ? "Mod 差分匯出完成" : "乾淨匯出完成";
        string msg = req.DeleteExclusiveSourceAfterExport && !req.ExportAllActive
            ? $"已匯出 {effectiveObjectCount} 個物件（複製 {copiedCount} 檔），刪除來源專屬檔 {deletedCount} 個，保護保留共用／原版檔 {retainedNotes.Count} 個。"
            : $"{modePrefix}：共涵蓋 {effectiveObjectCount} 個物件、複製 {copiedCount} 個關聯實檔。";

        return new ModExportResult(
            true,
            msg,
            req.TargetDir,
            effectiveObjectCount,
            copiedCount,
            deletedCount,
            retainedNotes.Count,
            retainedNotes);
    }

    private static string BuildAnnotatedPartialDataTxt(
        string originalDataTxtPath,
        List<ModObjectSummary> exportedObjects,
        IReadOnlyList<int> primarySelectedIndices,
        bool excludeUnchangedVanilla)
    {
        string raw = File.ReadAllText(originalDataTxtPath, Encoding.UTF8);
        string[] lines = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var primarySet = new HashSet<int>(primarySelectedIndices);

        var primaryLines = new List<string>();
        var depChangedLines = new List<string>();
        var depVanillaLines = new List<string>();

        foreach (var obj in exportedObjects)
        {
            string lineText = obj.DataTxtLineIndex >= 0 && obj.DataTxtLineIndex < lines.Length
                ? lines[obj.DataTxtLineIndex].TrimEnd()
                : $"id: {obj.Id,-4} type: {obj.TypeCode}  file: {obj.FileRef}  #{obj.ObjectName}";

            if (primarySet.Contains(obj.EntryIndex))
            {
                primaryLines.Add(lineText);
            }
            else if (excludeUnchangedVanilla && obj.VanillaStatus == ModVanillaStatus.VanillaUnchanged)
            {
                depVanillaLines.Add(lineText);
            }
            else
            {
                depChangedLines.Add(lineText);
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine("# =====================================================================");
        sb.AppendLine($"# Lf2ModKit {(excludeUnchangedVanilla ? "Mod 差分" : "精簡")}匯出包 _data.txt（匯出時間：{DateTime.Now:yyyy-MM-dd HH:mm}）");
        sb.AppendLine($"# 主選物件 {primaryLines.Count} 筆 ＋ 需打包的連帶依賴 {depChangedLines.Count} 筆" +
                      (depVanillaLines.Count > 0 ? $"（另有 {depVanillaLines.Count} 筆為 Steam 原版未改依賴，未重複複製檔案）" : string.Empty));
        sb.AppendLine("#");
        sb.AppendLine("# 【加回遊戲本體方式】");
        sb.AppendLine("# 1. 將本資料夾的 _res_data / _res_pngs / mp3 合併複製進本體 app\\ 資料夾。");
        sb.AppendLine("# 2. 將下方 <object> ~ <object_end> 之間的 id: 行複製貼上到");
        sb.AppendLine("#    本體 _res_data\\_data.txt 的 <object> 與 <object_end> 之間。");
        sb.AppendLine("# 3. 貼回後建議用 Lf2ModKit 的「ID 註冊與撞號管理」確認沒有重複 ID。");
        sb.AppendLine("# =====================================================================");
        sb.AppendLine();
        sb.AppendLine("<object>");
        sb.AppendLine();

        if (primaryLines.Count > 0)
        {
            sb.AppendLine("# --- [主選匯出物件] 貼回本體 _data.txt 的 <object> 區塊內 ---");
            foreach (string l in primaryLines)
                sb.AppendLine(l);
            sb.AppendLine();
        }

        if (depChangedLines.Count > 0)
        {
            sb.AppendLine("# --- [連帶依賴物件（氣功/道具/子物件）] 若本體尚未包含再一併貼回 <object> 區塊內 ---");
            foreach (string l in depChangedLines)
                sb.AppendLine(l);
            sb.AppendLine();
        }

        sb.AppendLine("<object_end>");

        if (depVanillaLines.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("# --- [以下為相依的 Steam 原版未改物件（正版遊戲已內建，勿重複複製貼回）] ---");
            foreach (string l in depVanillaLines)
                sb.AppendLine($"# {l}");
        }

        return sb.ToString();
    }

    private static List<string> CollectOtherSharers(
        Dictionary<string, ModAssetInventoryItem> assetByPath,
        string? pngPath,
        string? jsonPath,
        string currentTxtPath)
    {
        var sharers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddFrom(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !assetByPath.TryGetValue(path, out var info))
                return;
            foreach (var r in info.UsedByRefs)
            {
                if (!string.Equals(r.SourceFilePath, currentTxtPath, StringComparison.OrdinalIgnoreCase) &&
                    r.SourceFilePath.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                {
                    sharers.Add(r.SourceFilePath);
                }
            }
        }

        AddFrom(pngPath);
        AddFrom(jsonPath);
        return sharers.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string BuildDerivedSheetStem(string oldDataStem, string newDataStem, string currentSheetStem, int sheetIndex)
    {
        if (currentSheetStem.StartsWith(oldDataStem, StringComparison.OrdinalIgnoreCase))
            return newDataStem + currentSheetStem[oldDataStem.Length..];

        string oldBase = oldDataStem.EndsWith("-r", StringComparison.OrdinalIgnoreCase) ? oldDataStem[..^2] : oldDataStem;
        if (currentSheetStem.StartsWith(oldBase, StringComparison.OrdinalIgnoreCase))
            return newDataStem + currentSheetStem[oldBase.Length..];

        return $"{newDataStem}_{sheetIndex}";
    }

    private static string BuildNewSheetRelRef(string oldRawRef, string newSheetStem)
    {
        string norm = oldRawRef.Trim().Replace('\\', '/');
        int slashIdx = norm.LastIndexOf('/');
        string dirPart = slashIdx >= 0 ? norm[..(slashIdx + 1)] : string.Empty;
        string ext = Path.GetExtension(norm);
        return dirPart + newSheetStem + ext;
    }

    private static bool PatchDataTxtObjectFileRef(string dataTxtPath, int lineIndex, string oldFileRef, string newFileRef)
    {
        if (lineIndex < 0 || !File.Exists(dataTxtPath)) return false;
        string raw = File.ReadAllText(dataTxtPath, Encoding.UTF8);
        string nl = raw.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string[] lines = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        if (lineIndex >= lines.Length) return false;

        string updated = DataFileRefRegex.Replace(lines[lineIndex], m => m.Groups[1].Value + newFileRef, 1);
        if (string.Equals(updated, lines[lineIndex], StringComparison.Ordinal))
            return false;

        lines[lineIndex] = updated;
        File.WriteAllText(dataTxtPath, string.Join(nl, lines), Utf8NoBom);
        return true;
    }

    private static void RemoveLinesFromDataTxt(string dataTxtPath, HashSet<int> lineIndicesToRemove)
    {
        if (!File.Exists(dataTxtPath) || lineIndicesToRemove.Count == 0) return;
        string raw = File.ReadAllText(dataTxtPath, Encoding.UTF8);
        string nl = raw.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string[] lines = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');

        var kept = new List<string>(lines.Length);
        for (int i = 0; i < lines.Length; i++)
        {
            if (!lineIndicesToRemove.Contains(i))
                kept.Add(lines[i]);
        }

        File.WriteAllText(dataTxtPath, string.Join(nl, kept), Utf8NoBom);
    }

    private static bool PatchObjectTxtHeader(
        string txtPath,
        string? newBmpName,
        List<(string OldRel, string NewRel)> sheetReplacements)
    {
        if (!File.Exists(txtPath)) return false;

        string raw = File.ReadAllText(txtPath, Encoding.UTF8);
        string nl = raw.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string[] lines = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');

        bool changed = false;
        bool inBmp = false;

        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].Trim();
            if (trimmed.Equals("<bmp>", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("<bmp_begin>", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("<bmp", StringComparison.OrdinalIgnoreCase))
            {
                inBmp = true;
                continue;
            }

            if (trimmed.Equals("bmp>", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("<bmp_end>", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (!inBmp) continue;

            if (!string.IsNullOrWhiteSpace(newBmpName))
            {
                Match nm = BmpNameLineRegex.Match(lines[i]);
                if (nm.Success)
                {
                    string replaced = nm.Groups[1].Value + newBmpName;
                    if (!string.Equals(replaced, lines[i], StringComparison.Ordinal))
                    {
                        lines[i] = replaced;
                        changed = true;
                    }
                    continue;
                }
            }

            if (sheetReplacements.Count > 0)
            {
                Match fm = FileTagPathRegex.Match(lines[i]);
                if (fm.Success)
                {
                    string curPath = fm.Groups[2].Value;
                    var matchRep = sheetReplacements.FirstOrDefault(r =>
                        string.Equals(r.OldRel.Replace('\\', '/'), curPath.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase));

                    if (!string.IsNullOrEmpty(matchRep.NewRel))
                    {
                        string replaced = fm.Groups[1].Value + matchRep.NewRel + fm.Groups[3].Value;
                        if (!string.Equals(replaced, lines[i], StringComparison.Ordinal))
                        {
                            lines[i] = replaced;
                            changed = true;
                        }
                    }
                }
            }
        }

        if (changed)
            File.WriteAllText(txtPath, string.Join(nl, lines), Utf8NoBom);

        return changed;
    }

    private static bool RewriteAtlasJsonMetaAndKeys(
        string jsonPath,
        string expectedPngFileName,
        string targetDataStem,
        string targetJsonStem,
        int fallbackStartPic)
    {
        try
        {
            string raw = File.ReadAllText(jsonPath, Encoding.UTF8);
            JsonNode? rootNode = JsonNode.Parse(raw);
            if (rootNode is not JsonObject rootObj)
                return false;

            if (rootObj["meta"] is JsonObject metaObj)
            {
                metaObj["image"] = expectedPngFileName;
            }

            if (rootObj["frames"] is JsonObject oldFrames)
            {
                var newFrames = new JsonObject();
                int seq = 0;

                foreach (var kvp in oldFrames)
                {
                    int picIndex = fallbackStartPic + seq;
                    Match m = JsonFrameSuffixRegex.Match(kvp.Key);
                    if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedPic))
                        picIndex = parsedPic;

                    string newKey = $"{targetDataStem}-{targetJsonStem}-{picIndex}.png";
                    JsonNode? clonedVal = kvp.Value?.DeepClone();
                    if (!newFrames.ContainsKey(newKey))
                        newFrames[newKey] = clonedVal;

                    seq++;
                }

                rootObj["frames"] = newFrames;
            }

            string output = rootObj.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(jsonPath, output, Utf8NoBom);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void SafeMoveFile(string src, string dst)
    {
        if (string.Equals(src, dst, StringComparison.Ordinal))
            return;

        string? dstDir = Path.GetDirectoryName(dst);
        if (!string.IsNullOrEmpty(dstDir))
            Directory.CreateDirectory(dstDir);

        if (string.Equals(src, dst, StringComparison.OrdinalIgnoreCase))
        {
            string temp = src + $".tmp_case_{Guid.NewGuid():N}";
            File.Move(src, temp);
            File.Move(temp, dst);
            return;
        }

        File.Move(src, dst, overwrite: false);
    }
}