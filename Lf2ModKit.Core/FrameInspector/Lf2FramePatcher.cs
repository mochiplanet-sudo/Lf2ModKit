using System.Globalization;
using System.Text.RegularExpressions;

namespace Lf2ModKit.Core.FrameInspector;

public static class Lf2FramePatcher
{
    private static readonly HashSet<string> ClassicSubStarts = new(StringComparer.OrdinalIgnoreCase)
    {
        "bpoint:", "wpoint:", "bdy:", "itr:", "cpoint:", "opoint:"
    };

    private static readonly Regex ClassicCenterXRegex = new(@"\bcenterx:\s*-?\d+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ClassicCenterYRegex = new(@"\bcentery:\s*-?\d+", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string PatchFrame(string sourceText, Lf2ParsedDocument doc, Lf2Frame updatedFrame)
    {
        if (updatedFrame.StartLineIndex < 0 || updatedFrame.EndLineIndex < updatedFrame.StartLineIndex)
        {
            throw new InvalidOperationException($"Frame {updatedFrame.Id} 缺少原始行號範圍，無法局部套用。");
        }

        string nl = sourceText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = sourceText
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .ToList();

        if (updatedFrame.EndLineIndex >= lines.Count)
        {
            throw new InvalidOperationException($"Frame {updatedFrame.Id} 行號範圍超出檔案總行數。");
        }

        List<string> replacement = doc.Format == Lf2DataFormat.Remastered
            ? BuildRemasteredFrameBlock(lines, doc.Header, updatedFrame)
            : BuildClassicFrameBlock(lines, updatedFrame);

        int removeCount = updatedFrame.EndLineIndex - updatedFrame.StartLineIndex + 1;
        lines.RemoveRange(updatedFrame.StartLineIndex, removeCount);
        lines.InsertRange(updatedFrame.StartLineIndex, replacement);

        return string.Join(nl, lines);
    }

    private static List<string> BuildRemasteredFrameBlock(
        List<string> allLines,
        Lf2BmpHeader header,
        Lf2Frame frame)
    {
        var result = new List<string> { allLines[frame.StartLineIndex] };

        var headerLines = new List<string>();
        var preservedLines = new List<string>();

        for (int i = frame.StartLineIndex + 1; i < frame.EndLineIndex; i++)
        {
            string raw = allLines[i];
            string t = raw.Trim();
            if (string.IsNullOrEmpty(t)) continue;

            if (t.StartsWith("sound ", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("//", StringComparison.Ordinal))
            {
                preservedLines.Add(raw);
                continue;
            }

            if (t.StartsWith("<", StringComparison.Ordinal) && t.EndsWith(">", StringComparison.Ordinal))
            {
                continue;
            }

            headerLines.Add(t);
        }

        string patchedHeader = PatchRemasteredHeaderLine(
            string.Join(' ', headerLines),
            frame.CenterX,
            frame.CenterY,
            header.DefaultCenterX,
            header.DefaultCenterY);

        if (!string.IsNullOrEmpty(patchedHeader))
        {
            result.Add("   " + patchedHeader);
        }

        foreach (string p in preservedLines)
        {
            result.Add(p);
        }

        foreach (Lf2Point pt in frame.Points)
        {
            result.Add("   " + FormatRemasteredPoint(pt));
        }

        foreach (Lf2Box itr in frame.Itrs)
        {
            result.Add("   " + FormatRemasteredItr(itr));
        }

        foreach (Lf2Box bdy in frame.Bodies)
        {
            result.Add("   " + FormatRemasteredBdy(bdy));
        }

        result.Add(allLines[frame.EndLineIndex]);
        return result;
    }

    private static string PatchRemasteredHeaderLine(
        string headerLine,
        int centerX,
        int centerY,
        int defaultCx,
        int defaultCy)
    {
        string[] tokens = headerLine.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var outTokens = new List<string>();
        bool insertedCx = false;
        bool insertedCy = false;

        int i = 0;
        while (i < tokens.Length)
        {
            string key = tokens[i++];
            if (i >= tokens.Length)
            {
                outTokens.Add(key);
                break;
            }
            string val = tokens[i++];

            if (key.Equals("centerx", StringComparison.OrdinalIgnoreCase))
            {
                if (centerX != defaultCx)
                {
                    outTokens.Add("centerx");
                    outTokens.Add(centerX.ToString(CultureInfo.InvariantCulture));
                }
                insertedCx = true;
                continue;
            }

            if (key.Equals("centery", StringComparison.OrdinalIgnoreCase))
            {
                if (centerY != defaultCy)
                {
                    outTokens.Add("centery");
                    outTokens.Add(centerY.ToString(CultureInfo.InvariantCulture));
                }
                insertedCy = true;
                continue;
            }

            if (key.StartsWith("hit_", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("mp", StringComparison.OrdinalIgnoreCase))
            {
                if (!insertedCx && centerX != defaultCx)
                {
                    outTokens.Add("centerx");
                    outTokens.Add(centerX.ToString(CultureInfo.InvariantCulture));
                    insertedCx = true;
                }
                if (!insertedCy && centerY != defaultCy)
                {
                    outTokens.Add("centery");
                    outTokens.Add(centerY.ToString(CultureInfo.InvariantCulture));
                    insertedCy = true;
                }
            }

            outTokens.Add(key);
            outTokens.Add(val);
        }

        if (!insertedCx && centerX != defaultCx)
        {
            outTokens.Add("centerx");
            outTokens.Add(centerX.ToString(CultureInfo.InvariantCulture));
        }
        if (!insertedCy && centerY != defaultCy)
        {
            outTokens.Add("centery");
            outTokens.Add(centerY.ToString(CultureInfo.InvariantCulture));
        }

        return string.Join(' ', outTokens);
    }

    private static string FormatRemasteredPoint(Lf2Point pt)
    {
        var parts = new List<string> { $"<{pt.Tag}" };
        if (pt.Kind.HasValue)
        {
            parts.Add("kind");
            parts.Add(pt.Kind.Value.ToString(CultureInfo.InvariantCulture));
        }

        parts.Add("x");
        parts.Add(FormatCoord(pt.X));
        parts.Add("y");
        parts.Add(FormatCoord(pt.Y));

        if (pt.ExtraAttrs != null)
        {
            foreach (var attr in pt.ExtraAttrs)
            {
                parts.Add(attr.Key);
                parts.Add(attr.Value);
            }
        }

        parts.Add($"{pt.Tag}>");
        return string.Join(' ', parts);
    }

    private static string FormatRemasteredBdy(Lf2Box bdy)
    {
        var parts = new List<string>
        {
            "<b",
            "kind", bdy.Kind.ToString(CultureInfo.InvariantCulture),
            "x", bdy.X.ToString(CultureInfo.InvariantCulture),
            "y", bdy.Y.ToString(CultureInfo.InvariantCulture),
            "w", bdy.W.ToString(CultureInfo.InvariantCulture),
            "h", bdy.H.ToString(CultureInfo.InvariantCulture)
        };

        if (bdy.ExtraAttrs != null)
        {
            foreach (var attr in bdy.ExtraAttrs)
            {
                parts.Add(attr.Key);
                parts.Add(attr.Value);
            }
        }

        parts.Add("b>");
        return string.Join(' ', parts);
    }

    private static string FormatRemasteredItr(Lf2Box itr)
    {
        var parts = new List<string>
        {
            "<i",
            "kind", itr.Kind.ToString(CultureInfo.InvariantCulture),
            "x", itr.X.ToString(CultureInfo.InvariantCulture),
            "y", itr.Y.ToString(CultureInfo.InvariantCulture),
            "w", itr.W.ToString(CultureInfo.InvariantCulture),
            "h", itr.H.ToString(CultureInfo.InvariantCulture)
        };

        AppendOptionalInt(parts, "dvx", itr.Dvx);
        AppendOptionalInt(parts, "dvy", itr.Dvy);
        AppendOptionalInt(parts, "fall", itr.Fall);
        AppendOptionalInt(parts, "arest", itr.Arest);
        AppendOptionalInt(parts, "vrest", itr.Vrest);
        AppendOptionalInt(parts, "bdefend", itr.Bdefend);
        AppendOptionalInt(parts, "injury", itr.Injury);
        AppendOptionalInt(parts, "effect", itr.Effect);
        AppendOptionalInt(parts, "zwidth", itr.Zwidth);

        if (itr.ExtraAttrs != null)
        {
            foreach (var attr in itr.ExtraAttrs)
            {
                parts.Add(attr.Key);
                parts.Add(attr.Value);
            }
        }

        parts.Add("i>");
        return string.Join(' ', parts);
    }

    private static List<string> BuildClassicFrameBlock(List<string> allLines, Lf2Frame frame)
    {
        var result = new List<string> { allLines[frame.StartLineIndex] };
        var headerRawLines = new List<string>();
        var preservedLines = new List<string>();

        int i = frame.StartLineIndex + 1;
        while (i < frame.EndLineIndex)
        {
            string raw = allLines[i];
            string t = raw.Trim();
            if (string.IsNullOrEmpty(t))
            {
                i++;
                continue;
            }

            if (t.StartsWith("sound:", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("sound ", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("//", StringComparison.Ordinal))
            {
                preservedLines.Add(raw);
                i++;
                continue;
            }

            if (ClassicSubStarts.Contains(t))
            {
                string endTag = t.ToLowerInvariant()[..^1] + "_end:";
                i++;
                while (i < frame.EndLineIndex && !allLines[i].Trim().Equals(endTag, StringComparison.OrdinalIgnoreCase))
                {
                    i++;
                }
                i++;
                continue;
            }

            headerRawLines.Add(raw);
            i++;
        }

        if (headerRawLines.Count > 0)
        {
            string firstHeader = headerRawLines[0];
            firstHeader = ClassicCenterXRegex.IsMatch(firstHeader)
                ? ClassicCenterXRegex.Replace(firstHeader, $"centerx: {frame.CenterX}")
                : $"{firstHeader}  centerx: {frame.CenterX}";

            firstHeader = ClassicCenterYRegex.IsMatch(firstHeader)
                ? ClassicCenterYRegex.Replace(firstHeader, $"centery: {frame.CenterY}")
                : $"{firstHeader}  centery: {frame.CenterY}";

            result.Add(firstHeader);
            for (int h = 1; h < headerRawLines.Count; h++)
            {
                result.Add(headerRawLines[h]);
            }
        }

        foreach (string p in preservedLines)
        {
            result.Add(p);
        }

        foreach (Lf2Point pt in frame.Points)
        {
            AppendClassicPoint(result, pt);
        }

        foreach (Lf2Box itr in frame.Itrs)
        {
            AppendClassicItr(result, itr);
        }

        foreach (Lf2Box bdy in frame.Bodies)
        {
            result.Add("   bdy:");
            result.Add($"      kind: {bdy.Kind}  x: {bdy.X}  y: {bdy.Y}  w: {bdy.W}  h: {bdy.H}");
            result.Add("   bdy_end:");
        }

        result.Add(allLines[frame.EndLineIndex]);
        return result;
    }

    private static void AppendClassicPoint(List<string> outLines, Lf2Point pt)
    {
        string blockName = pt.Tag switch
        {
            "bp" => "bpoint",
            "w" => "wpoint",
            "c" => "cpoint",
            "o" => "opoint",
            _ => pt.Tag
        };

        outLines.Add($"   {blockName}:");
        var parts = new List<string>();
        if (pt.Kind.HasValue) parts.Add($"kind: {pt.Kind.Value}");
        parts.Add($"x: {FormatCoord(pt.X)}");
        parts.Add($"y: {FormatCoord(pt.Y)}");

        if (pt.ExtraAttrs != null)
        {
            foreach (var attr in pt.ExtraAttrs)
            {
                parts.Add($"{attr.Key}: {attr.Value}");
            }
        }

        outLines.Add("      " + string.Join("  ", parts));
        outLines.Add($"   {blockName}_end:");
    }

    private static void AppendClassicItr(List<string> outLines, Lf2Box itr)
    {
        outLines.Add("   itr:");
        var parts = new List<string>
        {
            $"kind: {itr.Kind}",
            $"x: {itr.X}",
            $"y: {itr.Y}",
            $"w: {itr.W}",
            $"h: {itr.H}"
        };

        if (itr.Dvx.HasValue && itr.Dvx.Value != 0) parts.Add($"dvx: {itr.Dvx.Value}");
        if (itr.Dvy.HasValue && itr.Dvy.Value != 0) parts.Add($"dvy: {itr.Dvy.Value}");
        if (itr.Fall.HasValue && itr.Fall.Value != 0) parts.Add($"fall: {itr.Fall.Value}");
        if (itr.Arest.HasValue && itr.Arest.Value != 0) parts.Add($"arest: {itr.Arest.Value}");
        if (itr.Vrest.HasValue && itr.Vrest.Value != 0) parts.Add($"vrest: {itr.Vrest.Value}");
        if (itr.Bdefend.HasValue && itr.Bdefend.Value != 0) parts.Add($"bdefend: {itr.Bdefend.Value}");
        if (itr.Injury.HasValue && itr.Injury.Value != 0) parts.Add($"injury: {itr.Injury.Value}");
        if (itr.Effect.HasValue && itr.Effect.Value != 0) parts.Add($"effect: {itr.Effect.Value}");
        if (itr.Zwidth.HasValue && itr.Zwidth.Value != 0) parts.Add($"zwidth: {itr.Zwidth.Value}");

        if (itr.ExtraAttrs != null)
        {
            foreach (var attr in itr.ExtraAttrs)
            {
                parts.Add($"{attr.Key}: {attr.Value}");
            }
        }

        outLines.Add("      " + string.Join("  ", parts));
        outLines.Add("   itr_end:");
    }

    private static void AppendOptionalInt(List<string> parts, string key, int? value)
    {
        if (value.HasValue && value.Value != 0)
        {
            parts.Add(key);
            parts.Add(value.Value.ToString(CultureInfo.InvariantCulture));
        }
    }

    private static string FormatCoord(double v)
    {
        double rounded = Math.Round(v);
        if (Math.Abs(v - rounded) < 1e-9)
            return ((int)rounded).ToString(CultureInfo.InvariantCulture);

        return v.ToString("G17", CultureInfo.InvariantCulture);
    }
}