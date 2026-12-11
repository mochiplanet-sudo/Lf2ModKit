using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Lf2ModKit.Core.FrameInspector;

namespace Lf2ModKit.Core.IdRegistry;

public sealed record OidReferenceInfo(
    string SourceFilePath,
    string SourceFileName,
    string SourceObjectName,
    int FrameId,
    int TargetOid
);

public sealed record IdObjectEntry(
    int EntryIndex,
    int OriginalId,
    int TypeCode,
    string TypeLabel,
    string FileRef,
    string? ResolvedTxtPath,
    bool FileExists,
    string ObjectName,
    int DataTxtLineIndex,
    IReadOnlyList<OidReferenceInfo> IncomingReferences
);

public sealed record IdScanResult(
    bool IsValid,
    string Message,
    string AppRootDir,
    string DataTxtPath,
    IReadOnlyList<IdObjectEntry> Entries,
    IReadOnlyList<OidReferenceInfo> DanglingOidReferences
);

public sealed record IdChangeRequest(
    int EntryIndex,
    int OriginalId,
    int NewId
);

public sealed record IdSaveReport(
    bool Success,
    string Message,
    int UpdatedDataEntryCount,
    int UpdatedOidFileCount,
    int UpdatedOidRefCount,
    IReadOnlyList<string> AmbiguousWarnings
);

public static class IdRegistryService
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

    private static readonly Regex IdTokenRegex = new(@"\b(id:\s*)(\d+)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TypeTokenRegex = new(@"\btype:\s*(-?\d+)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex FileTokenRegex = new(@"\bfile:\s*(\S+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RemasterOidRegex = new(@"\b(oid\s+)(\d+)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ClassicOidRegex = new(@"\b(oid:\s*)(\d+)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string GetTypeLabel(int typeCode) => typeCode switch
    {
        0 => "0 角色",
        1 => "1 輕武器",
        2 => "2 重物/裝甲",
        3 => "3 氣功/特效",
        4 => "4 投擲物",
        5 => "5 破片/系統",
        6 => "6 飲品補品",
        _ => $"{typeCode} 其他"
    };

    public static bool TryResolveDataTxt(string selectedPath, out string dataTxtPath, out string appRootDir)
    {
        dataTxtPath = string.Empty;
        appRootDir = string.Empty;

        if (string.IsNullOrWhiteSpace(selectedPath))
            return false;

        if (File.Exists(selectedPath))
        {
            string? dir = Path.GetDirectoryName(selectedPath);
            if (string.IsNullOrEmpty(dir)) return false;

            dataTxtPath = selectedPath;
            appRootDir = ResolveAppRootFromDataDir(dir);
            return true;
        }

        if (!Directory.Exists(selectedPath))
            return false;

        string[] candidates =
        [
            Path.Combine(selectedPath, "_res_data", "_data.txt"),
            Path.Combine(selectedPath, "_data.txt"),
            Path.Combine(selectedPath, "data", "data.txt"),
            Path.Combine(selectedPath, "data.txt")
        ];

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                dataTxtPath = candidate;
                string dataDir = Path.GetDirectoryName(candidate)!;
                appRootDir = ResolveAppRootFromDataDir(dataDir);
                return true;
            }
        }

        return false;
    }

    public static IdScanResult ScanFolder(string selectedPath, IProgress<string>? progress = null)
    {
        if (!TryResolveDataTxt(selectedPath, out string dataTxtPath, out string appRootDir))
        {
            return new IdScanResult(
                false,
                "找不到 _data.txt（或 data.txt），請選擇 LF2R 的 app 或 _res_data 資料夾。",
                string.Empty,
                string.Empty,
                Array.Empty<IdObjectEntry>(),
                Array.Empty<OidReferenceInfo>());
        }

        progress?.Report("正在讀取 _data.txt 物件列表...");
        string dataRaw = File.ReadAllText(dataTxtPath, Encoding.UTF8);
        string[] dataLines = SplitLines(dataRaw);

        var rawObjects = ParseDataTxtObjects(dataLines);
        if (rawObjects.Count == 0)
        {
            return new IdScanResult(
                false,
                $"在 {Path.GetFileName(dataTxtPath)} 裡沒有解析到任何 <object> 資料。",
                appRootDir,
                dataTxtPath,
                Array.Empty<IdObjectEntry>(),
                Array.Empty<OidReferenceInfo>());
        }

        var parsedDetails = new List<(RawDataObject Obj, string? ResolvedPath, string Name, List<OidReferenceInfo> OutRefs)>(rawObjects.Count);
        var incomingByOid = new Dictionary<int, List<OidReferenceInfo>>();

        for (int i = 0; i < rawObjects.Count; i++)
        {
            RawDataObject obj = rawObjects[i];
            string? resolvedPath = ResolveObjectTxtPath(appRootDir, Path.GetDirectoryName(dataTxtPath)!, obj.FileRef);
            progress?.Report($"掃描物件引用中 ({i + 1} / {rawObjects.Count})：{Path.GetFileName(obj.FileRef)}");

            string objName = Path.GetFileNameWithoutExtension(obj.FileRef);
            var outRefs = new List<OidReferenceInfo>();

            if (resolvedPath is not null && File.Exists(resolvedPath))
            {
                try
                {
                    string txtRaw = File.ReadAllText(resolvedPath, Encoding.UTF8);
                    Lf2ParsedDocument doc = Lf2DataParser.Parse(txtRaw);
                    if (!string.IsNullOrWhiteSpace(doc.Header.Name) &&
                        !string.Equals(doc.Header.Name, "Unknown", StringComparison.OrdinalIgnoreCase))
                    {
                        objName = doc.Header.Name;
                    }

                    string srcFileName = Path.GetFileName(resolvedPath);
                    foreach (Lf2Frame frame in doc.Frames)
                    {
                        foreach (Lf2Point pt in frame.Points)
                        {
                            if (!string.Equals(pt.Tag, "o", StringComparison.OrdinalIgnoreCase) || !pt.SubValue.HasValue)
                                continue;

                            int oid = pt.SubValue.Value;
                            var info = new OidReferenceInfo(resolvedPath, srcFileName, objName, frame.Id, oid);
                            outRefs.Add(info);

                            if (!incomingByOid.TryGetValue(oid, out var list))
                            {
                                list = new List<OidReferenceInfo>();
                                incomingByOid[oid] = list;
                            }
                            list.Add(info);
                        }
                    }
                }
                catch
                {
                    objName = $"{objName} (解析失敗)";
                }
            }

            parsedDetails.Add((obj, resolvedPath, objName, outRefs));
        }

        var registeredIds = new HashSet<int>(rawObjects.Select(o => o.Id));
        var entries = new List<IdObjectEntry>(parsedDetails.Count);
        var danglingRefs = new List<OidReferenceInfo>();

        for (int i = 0; i < parsedDetails.Count; i++)
        {
            var (obj, resolvedPath, objName, outRefs) = parsedDetails[i];
            IReadOnlyList<OidReferenceInfo> incoming = incomingByOid.TryGetValue(obj.Id, out var list)
                ? list
                : Array.Empty<OidReferenceInfo>();

            entries.Add(new IdObjectEntry(
                EntryIndex: i,
                OriginalId: obj.Id,
                TypeCode: obj.TypeCode,
                TypeLabel: GetTypeLabel(obj.TypeCode),
                FileRef: obj.FileRef,
                ResolvedTxtPath: resolvedPath,
                FileExists: resolvedPath is not null && File.Exists(resolvedPath),
                ObjectName: objName,
                DataTxtLineIndex: obj.LineIndex,
                IncomingReferences: incoming));

            foreach (var r in outRefs)
            {
                if (!registeredIds.Contains(r.TargetOid))
                    danglingRefs.Add(r);
            }
        }

        int dupCount = entries.GroupBy(e => e.OriginalId).Where(g => g.Count() > 1).Sum(g => g.Count());
        int missingFileCount = entries.Count(e => !e.FileExists);

        string summary = $"共掃描 {entries.Count} 筆物件｜原 ID 撞號：{dupCount} 筆｜缺檔：{missingFileCount} 筆｜懸空 oid：{danglingRefs.Count} 處";
        return new IdScanResult(true, summary, appRootDir, dataTxtPath, entries, danglingRefs);
    }

    public static IdSaveReport ApplyIdChanges(IdScanResult scan, IReadOnlyList<IdChangeRequest> requests)
    {
        var changed = requests.Where(r => r.NewId != r.OriginalId).ToList();
        if (changed.Count == 0)
            return new IdSaveReport(false, "沒有任何 ID 變更需要儲存。", 0, 0, 0, Array.Empty<string>());

        var entryByIndex = scan.Entries.ToDictionary(e => e.EntryIndex);
        var oldIdCounts = scan.Entries.GroupBy(e => e.OriginalId).ToDictionary(g => g.Key, g => g.Count());

        var uniqueOidMap = new Dictionary<int, int>();
        var ambiguousWarnings = new List<string>();

        foreach (var group in changed.GroupBy(c => c.OriginalId))
        {
            int oldId = group.Key;
            if (oldIdCounts.TryGetValue(oldId, out int totalCount) && totalCount > 1)
            {
                var firstMatch = scan.Entries.FirstOrDefault(e => e.OriginalId == oldId);
                int refCount = firstMatch?.IncomingReferences.Count ?? 0;
                if (refCount > 0)
                {
                    string files = string.Join("、", firstMatch!.IncomingReferences
                        .Select(r => r.SourceFileName)
                        .Distinct());
                    ambiguousWarnings.Add($"舊 ID {oldId} 原本就有撞號，無法自動判定 {files} 內的 oid {oldId} 要改給誰，已保留未改動該 oid。");
                }
                continue;
            }

            uniqueOidMap[oldId] = group.First().NewId;
        }

        // 1. 修改 _data.txt 對應行號的 id:
        string dataRaw = File.ReadAllText(scan.DataTxtPath, Encoding.UTF8);
        string dataNl = DetectNewLine(dataRaw);
        string[] dataLines = SplitLines(dataRaw);

        int updatedDataCount = 0;
        foreach (var req in changed)
        {
            if (!entryByIndex.TryGetValue(req.EntryIndex, out var entry)) continue;
            if (entry.DataTxtLineIndex < 0 || entry.DataTxtLineIndex >= dataLines.Length) continue;

            string line = dataLines[entry.DataTxtLineIndex];
            string replaced = IdTokenRegex.Replace(
                line,
                m => m.Groups[1].Value + req.NewId.ToString(CultureInfo.InvariantCulture),
                1);

            if (!string.Equals(line, replaced, StringComparison.Ordinal))
            {
                dataLines[entry.DataTxtLineIndex] = replaced;
                updatedDataCount++;
            }
        }

        File.WriteAllText(scan.DataTxtPath, string.Join(dataNl, dataLines), Utf8NoBom);

        // 2. 單次掃描同步修改所有物件 .txt 裡的 opoint oid（防止連鎖與對調互蓋）
        int updatedFileCount = 0;
        int updatedOidRefCount = 0;

        if (uniqueOidMap.Count > 0)
        {
            var uniquePaths = scan.Entries
                .Where(e => e.FileExists && !string.IsNullOrEmpty(e.ResolvedTxtPath))
                .Select(e => e.ResolvedTxtPath!)
                .Distinct(StringComparer.OrdinalIgnoreCase);

            foreach (string txtPath in uniquePaths)
            {
                string raw = File.ReadAllText(txtPath, Encoding.UTF8);
                string nl = DetectNewLine(raw);
                string[] lines = SplitLines(raw);

                int fileHits = PatchOidInLines(lines, uniqueOidMap);
                if (fileHits > 0)
                {
                    File.WriteAllText(txtPath, string.Join(nl, lines), Utf8NoBom);
                    updatedFileCount++;
                    updatedOidRefCount += fileHits;
                }
            }
        }

        string msg = $"已儲存：更新 _data.txt {updatedDataCount} 筆 ID，連動更新 {updatedFileCount} 份物件檔（共 {updatedOidRefCount} 處 oid）。";
        return new IdSaveReport(true, msg, updatedDataCount, updatedFileCount, updatedOidRefCount, ambiguousWarnings);
    }

    private static int PatchOidInLines(string[] lines, Dictionary<int, int> oidMap)
    {
        int totalReplaced = 0;
        bool inClassicOpoint = false;
        bool inRemasterOpoint = false;

        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith("//", StringComparison.Ordinal))
                continue;

            if (trimmed.Equals("opoint:", StringComparison.OrdinalIgnoreCase))
            {
                inClassicOpoint = true;
                continue;
            }

            if (trimmed.Equals("opoint_end:", StringComparison.OrdinalIgnoreCase))
            {
                inClassicOpoint = false;
                continue;
            }

            if (inClassicOpoint)
            {
                lines[i] = ClassicOidRegex.Replace(lines[i], m =>
                {
                    if (int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int oldId) &&
                        oidMap.TryGetValue(oldId, out int newId))
                    {
                        totalReplaced++;
                        return m.Groups[1].Value + newId.ToString(CultureInfo.InvariantCulture);
                    }
                    return m.Value;
                });
                continue;
            }

            bool startsRemasterO = trimmed.StartsWith("<o ", StringComparison.OrdinalIgnoreCase) ||
                                   trimmed.Equals("<o", StringComparison.OrdinalIgnoreCase);
            if (startsRemasterO)
                inRemasterOpoint = true;

            if (inRemasterOpoint)
            {
                lines[i] = RemasterOidRegex.Replace(lines[i], m =>
                {
                    if (int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int oldId) &&
                        oidMap.TryGetValue(oldId, out int newId))
                    {
                        totalReplaced++;
                        return m.Groups[1].Value + newId.ToString(CultureInfo.InvariantCulture);
                    }
                    return m.Value;
                });

                if (trimmed.EndsWith("o>", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.EndsWith(">", StringComparison.Ordinal))
                {
                    inRemasterOpoint = false;
                }
            }
        }

        return totalReplaced;
    }

    private sealed record RawDataObject(int Id, int TypeCode, string FileRef, int LineIndex);

    private static List<RawDataObject> ParseDataTxtObjects(string[] lines)
    {
        var result = new List<RawDataObject>();
        bool inObjectSection = false;

        int? pendingId = null;
        int pendingType = 0;
        string? pendingFile = null;
        int pendingLine = -1;

        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].Trim();
            if (string.IsNullOrEmpty(trimmed) ||
                trimmed.StartsWith("//", StringComparison.Ordinal) ||
                trimmed.StartsWith("#", StringComparison.Ordinal))
            {
                continue;
            }

            if (trimmed.Equals("<object>", StringComparison.OrdinalIgnoreCase))
            {
                inObjectSection = true;
                pendingId = null;
                pendingType = 0;
                pendingFile = null;
                pendingLine = -1;
                continue;
            }

            if (trimmed.Equals("<object_end>", StringComparison.OrdinalIgnoreCase))
            {
                if (inObjectSection && pendingId.HasValue && !string.IsNullOrEmpty(pendingFile))
                    result.Add(new RawDataObject(pendingId.Value, pendingType, pendingFile, pendingLine));

                inObjectSection = false;
                pendingId = null;
                pendingFile = null;
                continue;
            }

            if (!inObjectSection)
                continue;

            Match idMatch = IdTokenRegex.Match(trimmed);
            Match typeMatch = TypeTokenRegex.Match(trimmed);
            Match fileMatch = FileTokenRegex.Match(trimmed);

            if (idMatch.Success && fileMatch.Success)
            {
                int id = int.Parse(idMatch.Groups[2].Value, CultureInfo.InvariantCulture);
                int type = typeMatch.Success ? int.Parse(typeMatch.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
                string file = fileMatch.Groups[1].Value;
                result.Add(new RawDataObject(id, type, file, i));

                pendingId = null;
                pendingFile = null;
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
            }
        }

        return result;
    }

    private static string ResolveAppRootFromDataDir(string dataDir)
    {
        string name = Path.GetFileName(dataDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (name.Equals("_res_data", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("data", StringComparison.OrdinalIgnoreCase))
        {
            return Directory.GetParent(dataDir)?.FullName ?? dataDir;
        }
        return dataDir;
    }

    private static string? ResolveObjectTxtPath(string appRootDir, string dataTxtDir, string fileRef)
    {
        string normalized = fileRef.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        string[] bases = [appRootDir, dataTxtDir];

        foreach (string root in bases)
        {
            string direct = Path.Combine(root, normalized);
            if (File.Exists(direct)) return direct;
            if (!direct.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            {
                string withTxt = direct + ".txt";
                if (File.Exists(withTxt)) return withTxt;
            }
        }

        return null;
    }

    private static string DetectNewLine(string text) =>
        text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

    private static string[] SplitLines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');
}