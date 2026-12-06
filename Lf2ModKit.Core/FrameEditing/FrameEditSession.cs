using System.Text;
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

public sealed class FrameEditSession
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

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
                Label: "o:0"),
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