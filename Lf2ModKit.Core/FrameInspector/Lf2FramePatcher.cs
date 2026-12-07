using System.Globalization;
using System.Text.RegularExpressions;

namespace Lf2ModKit.Core.FrameInspector;

public static class Lf2FramePatcher
{
    private static readonly HashSet<string> ClassicSubStarts = new(StringComparer.OrdinalIgnoreCase)
    {
        "bpoint:", "wpoint:", "bdy:", "itr:", "cpoint:", "opoint:"
    };

    private static readonly Regex RemasterStartLineRegex = new(
        @"^<f\s+(\d+)(?:\s+(.*))?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ClassicStartLineRegex = new(
        @"^<frame>\s+(\d+)(?:\s+(.*))?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly string[] RemasteredHeaderOrder =
    [
        "pic", "state", "wait", "next", "dvx", "dvy", "dvz", "centerx", "centery"
    ];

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

    private static string PatchFrameStartLine(string originalLine, Lf2Frame frame, bool isRemastered)
    {
        string targetName = string.IsNullOrWhiteSpace(frame.RawName) ? "-" : frame.RawName.Trim();
        string trimmed = originalLine.Trim();
        Match m = isRemastered
            ? RemasterStartLineRegex.Match(trimmed)
            : ClassicStartLineRegex.Match(trimmed);

        if (m.Success)
        {
            string existingName = m.Groups[2].Success ? m.Groups[2].Value.Trim() : "-";
            if (string.IsNullOrEmpty(existingName)) existingName = "-";
            if (string.Equals(existingName, targetName, StringComparison.Ordinal))
            {
                return originalLine;
            }
        }

        return isRemastered
            ? $"<f {frame.Id} {targetName}"
            : $"<frame> {frame.Id} {targetName}";
    }

    private static List<string> BuildRemasteredFrameBlock(
        List<string> allLines,
        Lf2BmpHeader header,
        Lf2Frame frame)
    {
        var result = new List<string> { PatchFrameStartLine(allLines[frame.StartLineIndex], frame, isRemastered: true) };

        var headerLines = new List<string>();
        var preservedLines = new List<string>();
        bool handledSound = false;

        for (int i = frame.StartLineIndex + 1; i < frame.EndLineIndex; i++)
        {
            string raw = allLines[i];
            string t = raw.Trim();
            if (string.IsNullOrEmpty(t)) continue;

            if (t.StartsWith("sound ", StringComparison.OrdinalIgnoreCase))
            {
                handledSound = true;
                string[] parts = t.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                string existingSound = parts.Length == 2 ? parts[1] : string.Empty;
                if (string.Equals(existingSound, frame.Sound ?? string.Empty, StringComparison.Ordinal))
                {
                    preservedLines.Add(raw);
                }
                else if (!string.IsNullOrWhiteSpace(frame.Sound))
                {
                    preservedLines.Add($"   sound {frame.Sound.Trim()}");
                }
                continue;
            }

            if (t.StartsWith("//", StringComparison.Ordinal))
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

        if (!handledSound && !string.IsNullOrWhiteSpace(frame.Sound))
        {
            preservedLines.Add($"   sound {frame.Sound.Trim()}");
        }

        string patchedHeader = PatchRemasteredHeaderLine(
            string.Join(' ', headerLines),
            frame,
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
        Lf2Frame frame,
        int defaultCx,
        int defaultCy)
    {
        string[] tokens = headerLine.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var pairs = new List<(string Key, string Value)>();

        int i = 0;
        while (i < tokens.Length)
        {
            string key = tokens[i++];
            if (i >= tokens.Length)
            {
                pairs.Add((key, string.Empty));
                break;
            }
            string val = tokens[i++];
            pairs.Add((key, val));
        }

        UpsertRemasteredInt(pairs, "pic", frame.Pic, keepZeroIfPresent: true, insertIfMissingAndZero: true);
        UpsertRemasteredInt(pairs, "state", frame.State, keepZeroIfPresent: true, insertIfMissingAndZero: false);
        UpsertRemasteredInt(pairs, "wait", frame.Wait, keepZeroIfPresent: true, insertIfMissingAndZero: false);
        UpsertRemasteredInt(pairs, "next", frame.Next, keepZeroIfPresent: true, insertIfMissingAndZero: false);
        UpsertRemasteredInt(pairs, "dvx", frame.Dvx, keepZeroIfPresent: true, insertIfMissingAndZero: false);
        UpsertRemasteredInt(pairs, "dvy", frame.Dvy, keepZeroIfPresent: true, insertIfMissingAndZero: false);
        UpsertRemasteredInt(pairs, "dvz", frame.Dvz, keepZeroIfPresent: true, insertIfMissingAndZero: false);

        PatchRemasteredCenter(pairs, "centerx", frame.CenterX, defaultCx);
        PatchRemasteredCenter(pairs, "centery", frame.CenterY, defaultCy);

        UpsertRemasteredInt(pairs, "mp", frame.Mp, keepZeroIfPresent: true, insertIfMissingAndZero: false, appendAtEnd: true);

        var outTokens = new List<string>(pairs.Count * 2);
        foreach (var (key, value) in pairs)
        {
            outTokens.Add(key);
            if (!string.IsNullOrEmpty(value))
            {
                outTokens.Add(value);
            }
        }
        return string.Join(' ', outTokens);
    }

    private static void UpsertRemasteredInt(
        List<(string Key, string Value)> pairs,
        string key,
        int value,
        bool keepZeroIfPresent,
        bool insertIfMissingAndZero,
        bool appendAtEnd = false)
    {
        string strVal = value.ToString(CultureInfo.InvariantCulture);
        int idx = pairs.FindIndex(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            if (value == 0 && !keepZeroIfPresent)
            {
                pairs.RemoveAt(idx);
            }
            else
            {
                pairs[idx] = (key, strVal);
            }
            return;
        }

        if (value == 0 && !insertIfMissingAndZero) return;

        int insertIdx = appendAtEnd ? pairs.Count : FindRemasteredInsertIndex(pairs, key);
        pairs.Insert(insertIdx, (key, strVal));
    }

    private static void PatchRemasteredCenter(
        List<(string Key, string Value)> pairs,
        string key,
        int value,
        int defaultValue)
    {
        int idx = pairs.FindIndex(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (value == defaultValue)
        {
            if (idx >= 0) pairs.RemoveAt(idx);
            return;
        }

        string strVal = value.ToString(CultureInfo.InvariantCulture);
        if (idx >= 0)
        {
            pairs[idx] = (key, strVal);
        }
        else
        {
            int insertIdx = FindRemasteredInsertIndex(pairs, key);
            pairs.Insert(insertIdx, (key, strVal));
        }
    }

    private static int FindRemasteredInsertIndex(List<(string Key, string Value)> pairs, string key)
    {
        int orderIdx = Array.FindIndex(RemasteredHeaderOrder, k => k.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (orderIdx >= 0)
        {
            for (int p = 0; p < pairs.Count; p++)
            {
                string existing = pairs[p].Key;
                if (existing.StartsWith("hit_", StringComparison.OrdinalIgnoreCase) ||
                    existing.Equals("mp", StringComparison.OrdinalIgnoreCase))
                {
                    return p;
                }

                int existingOrder = Array.FindIndex(RemasteredHeaderOrder, k => k.Equals(existing, StringComparison.OrdinalIgnoreCase));
                if (existingOrder > orderIdx)
                {
                    return p;
                }
            }
        }
        return pairs.Count;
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

        if (string.Equals(pt.Tag, "w", StringComparison.OrdinalIgnoreCase))
        {
            int? weaponact = pt.Weaponact ?? pt.SubValue;
            if (weaponact.HasValue)
            {
                parts.Add("weaponact");
                parts.Add(weaponact.Value.ToString(CultureInfo.InvariantCulture));
            }

            if (pt.Cover.HasValue)
            {
                parts.Add("cover");
                parts.Add(pt.Cover.Value.ToString(CultureInfo.InvariantCulture));
            }
        }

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
            "x", FormatCoord(bdy.ExactX ?? bdy.X),
            "y", FormatCoord(bdy.ExactY ?? bdy.Y),
            "w", FormatCoord(bdy.ExactW ?? bdy.W),
            "h", FormatCoord(bdy.ExactH ?? bdy.H)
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
            "x", FormatCoord(itr.ExactX ?? itr.X),
            "y", FormatCoord(itr.ExactY ?? itr.Y),
            "w", FormatCoord(itr.ExactW ?? itr.W),
            "h", FormatCoord(itr.ExactH ?? itr.H)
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
        var result = new List<string> { PatchFrameStartLine(allLines[frame.StartLineIndex], frame, isRemastered: false) };
        var headerRawLines = new List<string>();
        var preservedLines = new List<string>();
        bool handledSound = false;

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
                t.StartsWith("sound ", StringComparison.OrdinalIgnoreCase))
            {
                handledSound = true;
                string[] parts = t.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                string existingSound = parts.Length == 2 ? parts[1] : string.Empty;
                if (string.Equals(existingSound, frame.Sound ?? string.Empty, StringComparison.Ordinal))
                {
                    preservedLines.Add(raw);
                }
                else if (!string.IsNullOrWhiteSpace(frame.Sound))
                {
                    preservedLines.Add($"   sound: {frame.Sound.Trim()}");
                }
                i++;
                continue;
            }

            if (t.StartsWith("//", StringComparison.Ordinal))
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

        if (!handledSound && !string.IsNullOrWhiteSpace(frame.Sound))
        {
            preservedLines.Add($"   sound: {frame.Sound.Trim()}");
        }

        PatchClassicHeaderLines(headerRawLines, frame);
        foreach (string h in headerRawLines)
        {
            result.Add(h);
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
            var parts = new List<string>
            {
                $"kind: {bdy.Kind}",
                $"x: {FormatCoord(bdy.ExactX ?? bdy.X)}",
                $"y: {FormatCoord(bdy.ExactY ?? bdy.Y)}",
                $"w: {FormatCoord(bdy.ExactW ?? bdy.W)}",
                $"h: {FormatCoord(bdy.ExactH ?? bdy.H)}"
            };
            if (bdy.ExtraAttrs != null)
            {
                foreach (var attr in bdy.ExtraAttrs)
                {
                    parts.Add($"{attr.Key}: {attr.Value}");
                }
            }
            result.Add("      " + string.Join("  ", parts));
            result.Add("   bdy_end:");
        }

        result.Add(allLines[frame.EndLineIndex]);
        return result;
    }

    private static void PatchClassicHeaderLines(List<string> headerRawLines, Lf2Frame frame)
    {
        if (headerRawLines.Count == 0)
        {
            headerRawLines.Add($"   pic: {frame.Pic}  state: {frame.State}  wait: {frame.Wait}  next: {frame.Next}");
        }

        PatchClassicField(headerRawLines, "pic", frame.Pic, insertIfMissing: true);
        PatchClassicField(headerRawLines, "state", frame.State, insertIfMissing: frame.State != 0);
        PatchClassicField(headerRawLines, "wait", frame.Wait, insertIfMissing: frame.Wait != 0);
        PatchClassicField(headerRawLines, "next", frame.Next, insertIfMissing: frame.Next != 0);
        PatchClassicField(headerRawLines, "dvx", frame.Dvx, insertIfMissing: frame.Dvx != 0);
        PatchClassicField(headerRawLines, "dvy", frame.Dvy, insertIfMissing: frame.Dvy != 0);
        PatchClassicField(headerRawLines, "dvz", frame.Dvz, insertIfMissing: frame.Dvz != 0);
        PatchClassicField(headerRawLines, "centerx", frame.CenterX, insertIfMissing: true);
        PatchClassicField(headerRawLines, "centery", frame.CenterY, insertIfMissing: true);
        PatchClassicField(headerRawLines, "mp", frame.Mp, insertIfMissing: frame.Mp != 0);
    }

    private static void PatchClassicField(List<string> headerRawLines, string key, int value, bool insertIfMissing)
    {
        var regex = new Regex($@"\b{key}:\s*-?\d+", RegexOptions.IgnoreCase);
        string replacement = $"{key}: {value.ToString(CultureInfo.InvariantCulture)}";

        for (int i = 0; i < headerRawLines.Count; i++)
        {
            if (regex.IsMatch(headerRawLines[i]))
            {
                headerRawLines[i] = regex.Replace(headerRawLines[i], replacement, 1);
                return;
            }
        }

        if (insertIfMissing)
        {
            headerRawLines[0] = $"{headerRawLines[0]}  {replacement}";
        }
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

        if (string.Equals(pt.Tag, "w", StringComparison.OrdinalIgnoreCase))
        {
            int? weaponact = pt.Weaponact ?? pt.SubValue;
            if (weaponact.HasValue) parts.Add($"weaponact: {weaponact.Value}");
            if (pt.Cover.HasValue) parts.Add($"cover: {pt.Cover.Value}");
        }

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
            $"x: {FormatCoord(itr.ExactX ?? itr.X)}",
            $"y: {FormatCoord(itr.ExactY ?? itr.Y)}",
            $"w: {FormatCoord(itr.ExactW ?? itr.W)}",
            $"h: {FormatCoord(itr.ExactH ?? itr.H)}"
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