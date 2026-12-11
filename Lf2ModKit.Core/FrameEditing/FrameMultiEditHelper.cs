using Lf2ModKit.Core.FrameInspector;

namespace Lf2ModKit.Core.FrameEditing;

public static class FrameMultiEditHelper
{
    public const string MultiValueMarker = "(多值)";

    public static string CommonOrMulti<T>(IReadOnlyList<T> items, Func<T, string> selector)
    {
        if (items.Count == 0) return string.Empty;
        string first = selector(items[0]);
        for (int i = 1; i < items.Count; i++)
        {
            if (!string.Equals(first, selector(items[i]), StringComparison.Ordinal))
                return MultiValueMarker;
        }
        return first;
    }

    public static bool AreBoxesGeomEqual(Lf2Box a, Lf2Box b) =>
        Math.Abs((a.ExactX ?? a.X) - (b.ExactX ?? b.X)) < 1e-9 &&
        Math.Abs((a.ExactY ?? a.Y) - (b.ExactY ?? b.Y)) < 1e-9 &&
        Math.Abs((a.ExactW ?? a.W) - (b.ExactW ?? b.W)) < 1e-9 &&
        Math.Abs((a.ExactH ?? a.H) - (b.ExactH ?? b.H)) < 1e-9;

    public static bool HasTargetDifferences(
        IReadOnlyList<Lf2Frame> frames,
        Lf2Frame primary,
        EditTargetRef target,
        out string title)
    {
        switch (target.Kind)
        {
            case EditTargetKind.Center:
                title = "中心點";
                return frames.Any(f => f.CenterX != primary.CenterX || f.CenterY != primary.CenterY);

            case EditTargetKind.Body:
                title = $"受擊框 #{target.Index + 1}";
                if (target.Index >= primary.Bodies.Count) return true;
                Lf2Box pBdy = primary.Bodies[target.Index];
                return frames.Any(f => target.Index >= f.Bodies.Count || !AreBoxesGeomEqual(f.Bodies[target.Index], pBdy));

            case EditTargetKind.Itr:
                title = $"攻擊框 #{target.Index + 1}";
                if (target.Index >= primary.Itrs.Count) return true;
                Lf2Box pItr = primary.Itrs[target.Index];
                return frames.Any(f => target.Index >= f.Itrs.Count || !AreBoxesGeomEqual(f.Itrs[target.Index], pItr));

            case EditTargetKind.Point:
                title = $"點位 #{target.Index + 1}";
                if (target.Index >= primary.Points.Count) return true;
                Lf2Point pPt = primary.Points[target.Index];
                return frames.Any(f => target.Index >= f.Points.Count ||
                    !string.Equals(f.Points[target.Index].Tag, pPt.Tag, StringComparison.OrdinalIgnoreCase) ||
                    Math.Abs(f.Points[target.Index].X - pPt.X) > 1e-9 ||
                    Math.Abs(f.Points[target.Index].Y - pPt.Y) > 1e-9);

            default:
                title = "影格";
                return false;
        }
    }

    public static Lf2Frame ApplyTargetClone(Lf2Frame dst, Lf2Frame src, EditTargetRef target)
    {
        switch (target.Kind)
        {
            case EditTargetKind.Center:
                return dst with { CenterX = src.CenterX, CenterY = src.CenterY };

            case EditTargetKind.Body when target.Index < src.Bodies.Count:
            {
                Lf2Box copy = src.Bodies[target.Index] with { ExtraAttrs = src.Bodies[target.Index].ExtraAttrs?.ToList() };
                var list = dst.Bodies.ToList();
                if (target.Index < list.Count) list[target.Index] = copy;
                else list.Add(copy);
                return dst with { Bodies = list };
            }

            case EditTargetKind.Itr when target.Index < src.Itrs.Count:
            {
                Lf2Box copy = src.Itrs[target.Index] with { ExtraAttrs = src.Itrs[target.Index].ExtraAttrs?.ToList() };
                var list = dst.Itrs.ToList();
                if (target.Index < list.Count) list[target.Index] = copy;
                else list.Add(copy);
                return dst with { Itrs = list };
            }

            case EditTargetKind.Point when target.Index < src.Points.Count:
            {
                Lf2Point copy = src.Points[target.Index] with { ExtraAttrs = src.Points[target.Index].ExtraAttrs?.ToList() };
                var list = dst.Points.ToList();
                if (target.Index < list.Count) list[target.Index] = copy;
                else list.Add(copy);
                return dst with { Points = list };
            }

            default:
                return dst;
        }
    }

    public static int ResolveActionStartIndex(FrameEditSession session, int curIdx)
    {
        if (session.Document == null) return curIdx;
        int idx = curIdx;
        var visited = new HashSet<int> { idx };

        for (int step = 0; step < 64; step++)
        {
            IReadOnlyList<IncomingFrameSource> sources = session.FindIncomingSourcesInDocument(idx);
            IncomingFrameSource? best = sources.FirstOrDefault(s =>
                !visited.Contains(s.FrameIndex) &&
                s.FrameIndex < idx &&
                (s.IsSequentialFallback || s.TriggerKey.Equals("next", StringComparison.OrdinalIgnoreCase)));
            if (best == null) break;
            visited.Add(best.FrameIndex);
            idx = best.FrameIndex;
        }
        return idx;
    }
}