using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Lf2ModKit.Core.FrameInspector;

namespace Lf2ModKit.Core.FrameEditing;

public enum EditTargetKind
{
    Frame,
    Center,
    Body,
    Itr,
    Point
}

public sealed record EditTargetRef(EditTargetKind Kind, int Index = 0);

public sealed record IncomingFrameSource(
    int FrameIndex,
    int FrameId,
    string ActionName,
    string TriggerKey,
    bool IsSequentialFallback
);

public enum BatchApplyScope
{
    SamePic,
    ContiguousAction,
    AllFrames
}

public sealed record BatchApplyOptions(
    bool ApplyCenter,
    bool ApplyBodies,
    bool ApplyBloodPoints,
    bool ApplyWeaponPoints,
    bool FilterWeaponPointsByCategory,
    bool ApplyWait,
    bool ApplyItrs = false,
    bool ApplyItrStatsOnly = false
);

public sealed record FrameClipboardItem(
    int OriginalId,
    string RawName,
    int OriginalNext,
    IReadOnlyList<string> RawLines
);

public sealed class FrameEditSession
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
    private static readonly Regex RemasteredNextRegex = new(@"\bnext\s+\d+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ClassicNextRegex = new(@"\bnext:\s*\d+", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly Stack<string> _undoStack = new();
    private readonly Stack<string> _redoStack = new();
    private readonly Dictionary<int, int> _frameIndexById = new();

    private string? _savedBaselineText;

    public string? LoadedTxtPath { get; private set; }
    public string? CurrentRawText { get; private set; }
    public string? SpriteRootDir { get; set; }
    public Lf2ParsedDocument? Document { get; private set; }
    public IReadOnlyDictionary<int, int> FrameIndexById => _frameIndexById;

    public bool IsDirty => CurrentRawText != null &&
        !string.Equals(CurrentRawText, _savedBaselineText, StringComparison.Ordinal);

    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;

    public bool LoadFromFile(
        string filePath,
        Lf2SpriteSheetService spriteService,
        out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            errorMessage = $"找不到檔案：{filePath}";
            return false;
        }

        try
        {
            string rawText = File.ReadAllText(filePath, Encoding.UTF8);
            Lf2ParsedDocument doc = Lf2DataParser.Parse(rawText);

            if (doc.Frames.Count == 0)
            {
                errorMessage = $"未解析到任何 <frame> 或 <f> 影格：{Path.GetFileName(filePath)}";
                return false;
            }

            LoadedTxtPath = filePath;
            CurrentRawText = rawText;
            _savedBaselineText = rawText;
            Document = doc;

            _undoStack.Clear();
            _redoStack.Clear();

            bool keepExistingRoot = !string.IsNullOrWhiteSpace(SpriteRootDir)
                && doc.Header.Sheets.Count > 0
                && Lf2SpriteSheetService.ResolveSheetFilePath(SpriteRootDir, doc.Header.Sheets[0].Path) != null;

            if (!keepExistingRoot)
            {
                SpriteRootDir = spriteService.TryAutoDetectRootDirectory(filePath, doc.Header);
            }

            RebuildFrameIndex();
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"讀取設定檔失敗：{ex.Message}";
            return false;
        }
    }

    public bool ReloadFromDisk(Lf2SpriteSheetService spriteService, out string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(LoadedTxtPath) || !File.Exists(LoadedTxtPath))
        {
            errorMessage = "尚未載入可重載的 .txt 檔案。";
            return false;
        }

        return LoadFromFile(LoadedTxtPath, spriteService, out errorMessage);
    }

    public bool Save(out string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(LoadedTxtPath))
        {
            errorMessage = "尚未指定儲存路徑。";
            return false;
        }

        return SaveAs(LoadedTxtPath, out errorMessage);
    }

    public bool SaveAs(string filePath, out string? errorMessage)
    {
        errorMessage = null;
        if (CurrentRawText == null)
        {
            errorMessage = "尚未載入任何設定檔。";
            return false;
        }

        try
        {
            File.WriteAllText(filePath, CurrentRawText, Utf8NoBom);
            LoadedTxtPath = filePath;
            _savedBaselineText = CurrentRawText;
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"儲存失敗：{ex.Message}";
            return false;
        }
    }

    public Lf2Frame? GetFrame(int index)
    {
        if (Document == null || index < 0 || index >= Document.Frames.Count)
            return null;

        return Document.Frames[index];
    }

    public int FindIndexById(int frameId) =>
        _frameIndexById.TryGetValue(frameId, out int idx) ? idx : -1;

    public IReadOnlyList<IncomingFrameSource> FindIncomingSourcesInDocument(int currentIndex)
    {
        if (Document == null || currentIndex < 0 || currentIndex >= Document.Frames.Count)
            return Array.Empty<IncomingFrameSource>();

        Lf2Frame cur = Document.Frames[currentIndex];
        var explicitSources = new List<IncomingFrameSource>();

        if (cur.Id > 0)
        {
            for (int i = 0; i < Document.Frames.Count; i++)
            {
                if (i == currentIndex) continue;
                Lf2Frame f = Document.Frames[i];

                if (f.Next == cur.Id)
                {
                    explicitSources.Add(new IncomingFrameSource(i, f.Id, f.DisplayName, "next", IsSequentialFallback: false));
                }

                if (f.TransitionRefs != null)
                {
                    foreach (var tr in f.TransitionRefs)
                    {
                        if (tr.Value == cur.Id)
                        {
                            explicitSources.Add(new IncomingFrameSource(i, f.Id, f.DisplayName, tr.Key, IsSequentialFallback: false));
                        }
                    }
                }
            }

            if (explicitSources.Count > 0)
            {
                return explicitSources
                    .OrderByDescending(s => s.TriggerKey.Equals("next", StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(s => string.Equals(s.ActionName, cur.DisplayName, StringComparison.Ordinal))
                    .ThenByDescending(s => s.FrameIndex < currentIndex)
                    .ThenBy(s => Math.Abs(s.FrameIndex - currentIndex))
                    .ThenBy(s => s.FrameId)
                    .ToList();
            }
        }

        if (currentIndex > 0)
        {
            Lf2Frame prev = Document.Frames[currentIndex - 1];
            if (string.Equals(prev.DisplayName, cur.DisplayName, StringComparison.Ordinal) &&
                (prev.Next == 0 || prev.Next == 999))
            {
                return
                [
                    new IncomingFrameSource(currentIndex - 1, prev.Id, prev.DisplayName, "順延", IsSequentialFallback: true)
                ];
            }
        }

        return Array.Empty<IncomingFrameSource>();
    }

    // === 批次套用 ===

    public IReadOnlyList<int> GetBatchCandidateIndices(int sourceIndex, BatchApplyScope scope)
    {
        if (Document == null || sourceIndex < 0 || sourceIndex >= Document.Frames.Count)
            return Array.Empty<int>();

        Lf2Frame src = Document.Frames[sourceIndex];
        var result = new List<int>();

        switch (scope)
        {
            case BatchApplyScope.SamePic:
                for (int i = 0; i < Document.Frames.Count; i++)
                {
                    if (i != sourceIndex && Document.Frames[i].Pic == src.Pic)
                    {
                        result.Add(i);
                    }
                }
                break;

            case BatchApplyScope.ContiguousAction:
                int start = sourceIndex;
                while (start > 0 &&
                       string.Equals(Document.Frames[start - 1].DisplayName, src.DisplayName, StringComparison.Ordinal))
                {
                    start--;
                }

                int end = sourceIndex;
                while (end + 1 < Document.Frames.Count &&
                       string.Equals(Document.Frames[end + 1].DisplayName, src.DisplayName, StringComparison.Ordinal))
                {
                    end++;
                }

                for (int i = start; i <= end; i++)
                {
                    if (i != sourceIndex) result.Add(i);
                }
                break;

            case BatchApplyScope.AllFrames:
                for (int i = 0; i < Document.Frames.Count; i++)
                {
                    if (i != sourceIndex) result.Add(i);
                }
                break;
        }

        return result;
    }

    public static string ClassifyFrameWeaponHoldGroup(Lf2Frame frame)
    {
        string actionName = frame.DisplayName ?? string.Empty;

        if (actionName.Contains("heavy_", StringComparison.OrdinalIgnoreCase) ||
            frame.Id is (>= 12 and <= 19) or 50 or 51)
        {
            return "Heavy";
        }

        if (actionName.Contains("drink", StringComparison.OrdinalIgnoreCase) ||
            frame.State == 17 ||
            frame.Id is >= 53 and <= 58)
        {
            return "Drink";
        }

        if (actionName.Contains("weapon_atck", StringComparison.OrdinalIgnoreCase) ||
            frame.Id is (>= 20 and <= 43))
        {
            return "LightAttack";
        }

        return "Normal";
    }

    public bool ApplyBatchFromFrame(
        int sourceIndex,
        IReadOnlyList<int> targetIndices,
        BatchApplyOptions options,
        out int updatedCount,
        out int skippedWpointCount,
        out string? errorMessage)
    {
        updatedCount = 0;
        skippedWpointCount = 0;
        errorMessage = null;

        if (Document == null || CurrentRawText == null)
        {
            errorMessage = "尚未載入檔案。";
            return false;
        }

        if (sourceIndex < 0 || sourceIndex >= Document.Frames.Count)
        {
            errorMessage = "來源影格無效。";
            return false;
        }

        if (targetIndices.Count == 0)
        {
            errorMessage = "沒有選取任何目標影格。";
            return false;
        }

        Lf2Frame src = Document.Frames[sourceIndex];
        string srcHoldGroup = ClassifyFrameWeaponHoldGroup(src);
        var updatedFrames = new List<Lf2Frame>();

        foreach (int idx in targetIndices.Distinct())
        {
            if (idx == sourceIndex || idx < 0 || idx >= Document.Frames.Count)
                continue;

            Lf2Frame dst = Document.Frames[idx];
            Lf2Frame next = dst;
            bool changed = false;

            if (options.ApplyCenter && (dst.CenterX != src.CenterX || dst.CenterY != src.CenterY))
            {
                next = next with { CenterX = src.CenterX, CenterY = src.CenterY };
                changed = true;
            }

            if (options.ApplyWait && dst.Wait != src.Wait)
            {
                next = next with { Wait = src.Wait };
                changed = true;
            }

            if (options.ApplyBodies)
            {
                var clonedBodies = src.Bodies
                    .Select(b => b with { ExtraAttrs = b.ExtraAttrs?.ToList() })
                    .ToList();
                next = next with { Bodies = clonedBodies };
                changed = true;
            }

            if (options.ApplyItrs)
            {
                var clonedItrs = src.Itrs
                    .Select(it => it with { ExtraAttrs = it.ExtraAttrs?.ToList() })
                    .ToList();
                next = next with { Itrs = clonedItrs };
                changed = true;
            }
            else if (options.ApplyItrStatsOnly && src.Itrs.Count > 0 && next.Itrs.Count > 0)
            {
                var patchedItrs = next.Itrs.ToList();
                bool itrStatsChanged = false;
                for (int k = 0; k < patchedItrs.Count; k++)
                {
                    Lf2Box dstBox = patchedItrs[k];
                    Lf2Box tpl = src.Itrs[Math.Min(k, src.Itrs.Count - 1)];
                    Lf2Box updatedBox = dstBox with
                    {
                        Kind = tpl.Kind,
                        Dvx = tpl.Dvx,
                        Dvy = tpl.Dvy,
                        Fall = tpl.Fall,
                        Injury = tpl.Injury,
                        Bdefend = tpl.Bdefend,
                        Arest = tpl.Arest,
                        Vrest = tpl.Vrest,
                        Effect = tpl.Effect,
                        Zwidth = tpl.Zwidth
                    };
                    if (!Equals(dstBox, updatedBox))
                    {
                        patchedItrs[k] = updatedBox;
                        itrStatsChanged = true;
                    }
                }
                if (itrStatsChanged)
                {
                    next = next with { Itrs = patchedItrs };
                    changed = true;
                }
            }

            if (options.ApplyBloodPoints || options.ApplyWeaponPoints)
            {
                var pts = next.Points.ToList();
                bool ptsChanged = false;

                if (options.ApplyBloodPoints)
                {
                    pts.RemoveAll(p => string.Equals(p.Tag, "bp", StringComparison.OrdinalIgnoreCase));
                    foreach (Lf2Point bp in src.Points.Where(p => string.Equals(p.Tag, "bp", StringComparison.OrdinalIgnoreCase)))
                    {
                        pts.Add(bp with { ExtraAttrs = bp.ExtraAttrs?.ToList() });
                    }
                    ptsChanged = true;
                }

                if (options.ApplyWeaponPoints)
                {
                    bool compatible = !options.FilterWeaponPointsByCategory ||
                                      string.Equals(ClassifyFrameWeaponHoldGroup(dst), srcHoldGroup, StringComparison.Ordinal);

                    if (!compatible)
                    {
                        skippedWpointCount++;
                    }
                    else
                    {
                        pts.RemoveAll(p => string.Equals(p.Tag, "w", StringComparison.OrdinalIgnoreCase));
                        foreach (Lf2Point wp in src.Points.Where(p => string.Equals(p.Tag, "w", StringComparison.OrdinalIgnoreCase)))
                        {
                            pts.Add(wp with { ExtraAttrs = wp.ExtraAttrs?.ToList() });
                        }
                        ptsChanged = true;
                    }
                }

                if (ptsChanged)
                {
                    next = next with { Points = pts };
                    changed = true;
                }
            }

            if (changed)
            {
                updatedFrames.Add(next);
            }
        }

        if (updatedFrames.Count == 0)
        {
            errorMessage = "選取的目標影格沒有需要變更的欄位。";
            return false;
        }

        try
        {
            PushUndoSnapshot();
            string workingText = CurrentRawText;

            foreach (Lf2Frame f in updatedFrames.OrderByDescending(x => x.StartLineIndex))
            {
                workingText = Lf2FramePatcher.PatchFrame(workingText, Document, f);
            }

            CurrentRawText = workingText;
            Document = Lf2DataParser.Parse(workingText);
            RebuildFrameIndex();
            updatedCount = updatedFrames.Count;
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"批次套用失敗：{ex.Message}";
            return false;
        }
    }

    // === 影格複製、剪下、貼上與多選刪除 ===

    public IReadOnlyList<FrameClipboardItem> ExtractClipboardItems(IReadOnlyList<int> selectedIndices)
    {
        if (Document == null || CurrentRawText == null || selectedIndices.Count == 0)
            return Array.Empty<FrameClipboardItem>();

        var lines = SplitLines(CurrentRawText);
        var items = new List<FrameClipboardItem>();

        foreach (int idx in selectedIndices.Distinct().OrderBy(i => i))
        {
            if (idx < 0 || idx >= Document.Frames.Count) continue;
            Lf2Frame f = Document.Frames[idx];
            if (f.StartLineIndex < 0 || f.EndLineIndex < f.StartLineIndex || f.EndLineIndex >= lines.Count)
                continue;

            int count = f.EndLineIndex - f.StartLineIndex + 1;
            items.Add(new FrameClipboardItem(
                OriginalId: f.Id,
                RawName: string.IsNullOrWhiteSpace(f.RawName) ? "-" : f.RawName,
                OriginalNext: f.Next,
                RawLines: lines.GetRange(f.StartLineIndex, count)));
        }

        return items;
    }

    public bool PasteFramesAfter(
        int anchorIndex,
        IReadOnlyList<FrameClipboardItem> clipboardItems,
        out IReadOnlyList<int> pastedIndices,
        out IReadOnlyList<int> pastedIds,
        out string? errorMessage)
    {
        pastedIndices = Array.Empty<int>();
        pastedIds = Array.Empty<int>();
        errorMessage = null;

        if (Document == null || CurrentRawText == null)
        {
            errorMessage = "尚未載入檔案。";
            return false;
        }

        if (clipboardItems.Count == 0)
        {
            errorMessage = "剪貼簿中沒有可貼上的影格。";
            return false;
        }

        try
        {
            var lines = SplitLines(CurrentRawText);
            string nl = CurrentRawText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

            int clampedAnchor = Math.Clamp(anchorIndex, 0, Document.Frames.Count - 1);
            Lf2Frame anchorFrame = Document.Frames[clampedAnchor];
            int insertLine = anchorFrame.EndLineIndex >= 0
                ? Math.Min(lines.Count, anchorFrame.EndLineIndex + 1)
                : lines.Count;

            var usedIds = new HashSet<int>(_frameIndexById.Keys);
            var idMap = new Dictionary<int, int>();
            var assignedIds = new List<int>(clipboardItems.Count);

            int nextSearchStart = Math.Max(0, anchorFrame.Id + 1);
            foreach (FrameClipboardItem item in clipboardItems)
            {
                int newId;
                if (!usedIds.Contains(item.OriginalId))
                {
                    newId = item.OriginalId;
                }
                else
                {
                    int candidate = nextSearchStart;
                    while (usedIds.Contains(candidate))
                    {
                        candidate++;
                    }
                    newId = candidate;
                    nextSearchStart = candidate + 1;
                }

                usedIds.Add(newId);
                idMap[item.OriginalId] = newId;
                assignedIds.Add(newId);
            }

            var blockToInsert = new List<string>();
            if (insertLine > 0 && insertLine <= lines.Count && !string.IsNullOrWhiteSpace(lines[insertLine - 1]))
            {
                blockToInsert.Add(string.Empty);
            }

            for (int k = 0; k < clipboardItems.Count; k++)
            {
                FrameClipboardItem item = clipboardItems[k];
                int newId = assignedIds[k];
                var blockLines = item.RawLines.ToList();
                if (blockLines.Count == 0) continue;

                blockLines[0] = Document.Format == Lf2DataFormat.Remastered
                    ? $"<f {newId} {item.RawName}"
                    : $"<frame> {newId} {item.RawName}";

                if (item.OriginalNext > 0 &&
                    item.OriginalNext != 999 &&
                    item.OriginalNext != 1000 &&
                    idMap.TryGetValue(item.OriginalNext, out int remappedNext) &&
                    remappedNext != item.OriginalNext)
                {
                    RemapNextInBlockLines(blockLines, Document.Format, remappedNext);
                }

                blockToInsert.AddRange(blockLines);
                if (k + 1 < clipboardItems.Count)
                {
                    blockToInsert.Add(string.Empty);
                }
            }

            if (insertLine < lines.Count && !string.IsNullOrWhiteSpace(lines[insertLine]))
            {
                blockToInsert.Add(string.Empty);
            }

            PushUndoSnapshot();
            lines.InsertRange(insertLine, blockToInsert);

            CurrentRawText = string.Join(nl, lines);
            Document = Lf2DataParser.Parse(CurrentRawText);
            RebuildFrameIndex();

            var newIndices = new List<int>(assignedIds.Count);
            foreach (int pid in assignedIds)
            {
                int found = FindIndexById(pid);
                if (found >= 0) newIndices.Add(found);
            }

            pastedIndices = newIndices;
            pastedIds = assignedIds;
            return newIndices.Count > 0;
        }
        catch (Exception ex)
        {
            errorMessage = $"貼上影格失敗：{ex.Message}";
            return false;
        }
    }

    public bool DeleteFrames(
        IReadOnlyList<int> targetIndices,
        out int nextSelectedIndex,
        out int deletedCount,
        out string? errorMessage)
    {
        nextSelectedIndex = 0;
        deletedCount = 0;
        errorMessage = null;

        if (Document == null || CurrentRawText == null)
        {
            errorMessage = "尚未載入檔案。";
            return false;
        }

        var distinctDesc = targetIndices
            .Distinct()
            .Where(i => i >= 0 && i < Document.Frames.Count)
            .OrderByDescending(i => i)
            .ToList();

        if (distinctDesc.Count == 0)
        {
            errorMessage = "沒有選取可刪除的影格。";
            return false;
        }

        if (distinctDesc.Count >= Document.Frames.Count)
        {
            errorMessage = "不能刪除全部影格，檔案中至少必須保留 1 個影格。";
            return false;
        }

        try
        {
            string nl = CurrentRawText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            var lines = SplitLines(CurrentRawText);

            foreach (int idx in distinctDesc)
            {
                Lf2Frame f = Document.Frames[idx];
                if (f.StartLineIndex < 0 || f.EndLineIndex < f.StartLineIndex || f.EndLineIndex >= lines.Count)
                {
                    errorMessage = $"影格 f{f.Id} 缺少有效行號範圍，無法刪除。";
                    return false;
                }
            }

            int lowestRemovedIdx = distinctDesc[^1];
            PushUndoSnapshot();

            foreach (int idx in distinctDesc)
            {
                Lf2Frame target = Document.Frames[idx];
                int removeStart = target.StartLineIndex;
                int removeCount = target.EndLineIndex - target.StartLineIndex + 1;

                if (removeStart + removeCount < lines.Count &&
                    string.IsNullOrWhiteSpace(lines[removeStart + removeCount]))
                {
                    removeCount++;
                }

                lines.RemoveRange(removeStart, removeCount);
            }

            CurrentRawText = string.Join(nl, lines);
            Document = Lf2DataParser.Parse(CurrentRawText);
            RebuildFrameIndex();

            deletedCount = distinctDesc.Count;
            nextSelectedIndex = Document.Frames.Count > 0
                ? Math.Clamp(lowestRemovedIdx, 0, Document.Frames.Count - 1)
                : -1;
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"刪除影格失敗：{ex.Message}";
            return false;
        }
    }

    private static List<string> SplitLines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .ToList();

    private static void RemapNextInBlockLines(List<string> blockLines, Lf2DataFormat format, int newNext)
    {
        Regex rx = format == Lf2DataFormat.Remastered ? RemasteredNextRegex : ClassicNextRegex;
        string replacement = format == Lf2DataFormat.Remastered
            ? $"next {newNext.ToString(CultureInfo.InvariantCulture)}"
            : $"next: {newNext.ToString(CultureInfo.InvariantCulture)}";

        for (int i = 1; i < blockLines.Count - 1; i++)
        {
            string t = blockLines[i].Trim();
            if (t.StartsWith("<", StringComparison.Ordinal) ||
                t.StartsWith("bdy:", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("itr:", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("wpoint:", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("bpoint:", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (rx.IsMatch(blockLines[i]))
            {
                blockLines[i] = rx.Replace(blockLines[i], replacement, 1);
                return;
            }
        }
    }

    public void PushUndoSnapshot()
    {
        if (CurrentRawText == null) return;
        _undoStack.Push(CurrentRawText);
        _redoStack.Clear();
    }

    public void SetPreviewFrame(int frameIndex, Lf2Frame previewFrame)
    {
        if (Document == null || frameIndex < 0 || frameIndex >= Document.Frames.Count)
            return;

        var frames = Document.Frames.ToList();
        frames[frameIndex] = previewFrame;
        Document = Document with { Frames = frames };
    }

    public bool CommitHeaderMutation(
        Lf2BmpHeader updatedHeader,
        bool pushUndo,
        out string? errorMessage)
    {
        errorMessage = null;
        if (Document == null || CurrentRawText == null)
        {
            errorMessage = "尚未載入檔案。";
            return false;
        }

        try
        {
            if (pushUndo)
            {
                PushUndoSnapshot();
            }

            string patchedText = Lf2FramePatcher.PatchBmpHeader(CurrentRawText, Document, updatedHeader);
            CurrentRawText = patchedText;
            Document = Lf2DataParser.Parse(patchedText);
            RebuildFrameIndex();
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"頭檔局部更新失敗：{ex.Message}";
            return false;
        }
    }

    public bool CommitFrameMutation(
        Lf2Frame updatedFrame,
        bool pushUndo,
        out string? errorMessage)
    {
        errorMessage = null;
        if (Document == null || CurrentRawText == null)
        {
            errorMessage = "尚未載入檔案。";
            return false;
        }

        try
        {
            if (pushUndo)
            {
                PushUndoSnapshot();
            }

            string patchedText = Lf2FramePatcher.PatchFrame(CurrentRawText, Document, updatedFrame);
            CurrentRawText = patchedText;
            Document = Lf2DataParser.Parse(patchedText);
            RebuildFrameIndex();
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"局部更新失敗：{ex.Message}";
            return false;
        }
    }

    public string? PeekUndoSnapshot() => _undoStack.Count > 0 ? _undoStack.Peek() : null;

    public void RollbackLastUndoSnapshot()
    {
        if (_undoStack.Count == 0) return;
        CurrentRawText = _undoStack.Pop();
        Document = Lf2DataParser.Parse(CurrentRawText);
        RebuildFrameIndex();
    }

    public bool CommitMultiFrameMutation(
        IReadOnlyList<Lf2Frame> updatedFrames,
        bool pushUndo,
        out string? errorMessage)
    {
        errorMessage = null;
        if (Document == null || CurrentRawText == null)
        {
            errorMessage = "尚未載入檔案。";
            return false;
        }

        if (updatedFrames.Count == 0)
        {
            return true;
        }

        try
        {
            if (pushUndo)
            {
                PushUndoSnapshot();
            }

            string workingText = CurrentRawText;
            foreach (Lf2Frame f in updatedFrames.OrderByDescending(x => x.StartLineIndex))
            {
                workingText = Lf2FramePatcher.PatchFrame(workingText, Document, f);
            }

            CurrentRawText = workingText;
            Document = Lf2DataParser.Parse(workingText);
            RebuildFrameIndex();
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"多格局部更新失敗：{ex.Message}";
            return false;
        }
    }

    public bool CommitRawTextMutation(
        string updatedRawText,
        bool pushUndo,
        out string? errorMessage)
    {
        errorMessage = null;
        if (Document == null || CurrentRawText == null)
        {
            errorMessage = "尚未載入檔案。";
            return false;
        }

        try
        {
            Lf2ParsedDocument parsed = Lf2DataParser.Parse(updatedRawText);
            if (parsed.Frames.Count == 0)
            {
                errorMessage = "更新後未解析到任何影格，已取消套用。";
                return false;
            }

            if (pushUndo)
            {
                PushUndoSnapshot();
            }

            CurrentRawText = updatedRawText;
            Document = parsed;
            RebuildFrameIndex();
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"文字局部更新失敗：{ex.Message}";
            return false;
        }
    }

    public bool Undo(out string? errorMessage)
    {
        errorMessage = null;
        if (_undoStack.Count == 0 || CurrentRawText == null)
        {
            errorMessage = "沒有可復原的操作。";
            return false;
        }

        try
        {
            _redoStack.Push(CurrentRawText);
            CurrentRawText = _undoStack.Pop();
            Document = Lf2DataParser.Parse(CurrentRawText);
            RebuildFrameIndex();
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"復原失敗：{ex.Message}";
            return false;
        }
    }

    public bool Redo(out string? errorMessage)
    {
        errorMessage = null;
        if (_redoStack.Count == 0 || CurrentRawText == null)
        {
            errorMessage = "沒有可重做的操作。";
            return false;
        }

        try
        {
            _undoStack.Push(CurrentRawText);
            CurrentRawText = _redoStack.Pop();
            Document = Lf2DataParser.Parse(CurrentRawText);
            RebuildFrameIndex();
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"重做失敗：{ex.Message}";
            return false;
        }
    }

    private void RebuildFrameIndex()
    {
        _frameIndexById.Clear();
        if (Document == null) return;

        for (int i = 0; i < Document.Frames.Count; i++)
        {
            _frameIndexById.TryAdd(Document.Frames[i].Id, i);
        }
    }

    // === 影格元素純函式變更 ===

    public static (Lf2Frame Frame, EditTargetRef Target) CreateAddBody(Lf2Frame f)
    {
        var bdys = f.Bodies.ToList();
        bdys.Add(new Lf2Box(
            Kind: 0,
            X: Math.Max(0, f.CenterX - 18),
            Y: Math.Max(0, f.CenterY - 60),
            W: 36,
            H: 60));
        return (f with { Bodies = bdys }, new EditTargetRef(EditTargetKind.Body, bdys.Count - 1));
    }

    public static (Lf2Frame Frame, EditTargetRef Target) CreateAddItr(Lf2Frame f)
    {
        var itrs = f.Itrs.ToList();
        itrs.Add(new Lf2Box(
            Kind: 0,
            X: f.CenterX,
            Y: Math.Max(0, f.CenterY - 50),
            W: 40,
            H: 30,
            Dvx: 5,
            Fall: 20,
            Bdefend: 16,
            Injury: 20));
        return (f with { Itrs = itrs }, new EditTargetRef(EditTargetKind.Itr, itrs.Count - 1));
    }

    public static (Lf2Frame Frame, EditTargetRef Target) CreateAddPoint(Lf2Frame f, string tag)
    {
        var pts = f.Points.ToList();
        double px = f.CenterX;
        double py = Math.Max(0, f.CenterY - 30);

        Lf2Point newPt = tag.ToLowerInvariant() switch
        {
            "w" => new Lf2Point(
                Tag: "w",
                X: px,
                Y: py,
                Kind: 1,
                SubValue: 0,
                Label: "w:0",
                Weaponact: 0,
                Cover: 0),
            "bp" => new Lf2Point(
                Tag: "bp",
                X: px,
                Y: Math.Max(0, f.CenterY - 45),
                Label: "bp"),
            "c" => new Lf2Point(
                Tag: "c",
                X: px,
                Y: py,
                Kind: 1,
                Label: "c:k1"),
            "o" => new Lf2Point(
                Tag: "o",
                X: px,
                Y: py,
                Kind: 1,
                SubValue: 0,
                Label: "o:0",
                Action: 0,
                Facing: 1),
            _ => new Lf2Point(Tag: tag, X: px, Y: py, Label: tag)
        };

        pts.Add(newPt);
        return (f with { Points = pts }, new EditTargetRef(EditTargetKind.Point, pts.Count - 1));
    }

    public static (Lf2Frame Frame, EditTargetRef Target)? CreateDuplicateBox(
        Lf2Frame f,
        EditTargetRef target,
        bool mirror)
    {
        if (target.Kind == EditTargetKind.Body && target.Index >= 0 && target.Index < f.Bodies.Count)
        {
            Lf2Box src = f.Bodies[target.Index];
            double srcX = src.ExactX ?? src.X;
            double srcW = src.ExactW ?? src.W;
            double newExX = mirror ? (2.0 * f.CenterX - (srcX + srcW)) : srcX;

            Lf2Box copy = src with
            {
                X = (int)Math.Round(newExX, MidpointRounding.AwayFromZero),
                ExactX = newExX,
                ExtraAttrs = src.ExtraAttrs?.ToList()
            };
            var bdys = f.Bodies.ToList();
            int insertIdx = target.Index + 1;
            bdys.Insert(insertIdx, copy);
            return (f with { Bodies = bdys }, new EditTargetRef(EditTargetKind.Body, insertIdx));
        }

        if (target.Kind == EditTargetKind.Itr && target.Index >= 0 && target.Index < f.Itrs.Count)
        {
            Lf2Box src = f.Itrs[target.Index];
            double srcX = src.ExactX ?? src.X;
            double srcW = src.ExactW ?? src.W;
            double newExX = mirror ? (2.0 * f.CenterX - (srcX + srcW)) : srcX;
            int? newDvx = (mirror && src.Dvx.HasValue) ? -src.Dvx.Value : src.Dvx;

            Lf2Box copy = src with
            {
                X = (int)Math.Round(newExX, MidpointRounding.AwayFromZero),
                ExactX = newExX,
                Dvx = newDvx,
                ExtraAttrs = src.ExtraAttrs?.ToList()
            };
            var itrs = f.Itrs.ToList();
            int insertIdx = target.Index + 1;
            itrs.Insert(insertIdx, copy);
            return (f with { Itrs = itrs }, new EditTargetRef(EditTargetKind.Itr, insertIdx));
        }

        return null;
    }

    public static (Lf2Frame Frame, EditTargetRef NextSelection)? CreateDeleteTarget(
        Lf2Frame f,
        EditTargetRef target)
    {
        switch (target.Kind)
        {
            case EditTargetKind.Body when target.Index >= 0 && target.Index < f.Bodies.Count:
                var bdys = f.Bodies.ToList();
                bdys.RemoveAt(target.Index);
                EditTargetRef nextBody = bdys.Count > 0
                    ? new EditTargetRef(EditTargetKind.Body, Math.Min(target.Index, bdys.Count - 1))
                    : new EditTargetRef(EditTargetKind.Frame, 0);
                return (f with { Bodies = bdys }, nextBody);

            case EditTargetKind.Itr when target.Index >= 0 && target.Index < f.Itrs.Count:
                var itrs = f.Itrs.ToList();
                itrs.RemoveAt(target.Index);
                EditTargetRef nextItr = itrs.Count > 0
                    ? new EditTargetRef(EditTargetKind.Itr, Math.Min(target.Index, itrs.Count - 1))
                    : new EditTargetRef(EditTargetKind.Frame, 0);
                return (f with { Itrs = itrs }, nextItr);

            case EditTargetKind.Point when target.Index >= 0 && target.Index < f.Points.Count:
                var pts = f.Points.ToList();
                pts.RemoveAt(target.Index);
                EditTargetRef nextPt = pts.Count > 0
                    ? new EditTargetRef(EditTargetKind.Point, Math.Min(target.Index, pts.Count - 1))
                    : new EditTargetRef(EditTargetKind.Frame, 0);
                return (f with { Points = pts }, nextPt);

            default:
                return null;
        }
    }

    public static Lf2Frame? CreateNudgeTarget(Lf2Frame f, EditTargetRef target, int dx, int dy)
    {
        if (dx == 0 && dy == 0) return null;

        switch (target.Kind)
        {
            case EditTargetKind.Center:
                return f with { CenterX = f.CenterX + dx, CenterY = f.CenterY + dy };

            case EditTargetKind.Body when target.Index >= 0 && target.Index < f.Bodies.Count:
            {
                var bdys = f.Bodies.ToList();
                Lf2Box b = bdys[target.Index];
                double nx = (b.ExactX ?? b.X) + dx;
                double ny = (b.ExactY ?? b.Y) + dy;
                bdys[target.Index] = b with
                {
                    X = (int)Math.Round(nx, MidpointRounding.AwayFromZero),
                    Y = (int)Math.Round(ny, MidpointRounding.AwayFromZero),
                    ExactX = nx,
                    ExactY = ny
                };
                return f with { Bodies = bdys };
            }

            case EditTargetKind.Itr when target.Index >= 0 && target.Index < f.Itrs.Count:
            {
                var itrs = f.Itrs.ToList();
                Lf2Box itr = itrs[target.Index];
                double nx = (itr.ExactX ?? itr.X) + dx;
                double ny = (itr.ExactY ?? itr.Y) + dy;
                itrs[target.Index] = itr with
                {
                    X = (int)Math.Round(nx, MidpointRounding.AwayFromZero),
                    Y = (int)Math.Round(ny, MidpointRounding.AwayFromZero),
                    ExactX = nx,
                    ExactY = ny
                };
                return f with { Itrs = itrs };
            }

            case EditTargetKind.Point when target.Index >= 0 && target.Index < f.Points.Count:
            {
                var pts = f.Points.ToList();
                Lf2Point p = pts[target.Index];
                pts[target.Index] = p with { X = p.X + dx, Y = p.Y + dy };
                return f with { Points = pts };
            }

            default:
                return null;
        }
    }
}