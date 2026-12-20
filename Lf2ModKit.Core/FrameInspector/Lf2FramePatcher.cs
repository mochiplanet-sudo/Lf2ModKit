using System.Globalization;
using System.Text.RegularExpressions;

namespace Lf2ModKit.Core.FrameInspector;

public static class Lf2FramePatcher
{
    private static readonly HashSet<string> ClassicSubStarts = new(StringComparer.OrdinalIgnoreCase)
    {
        "bpoint:", "wpoint:", "bdy:", "itr:", "cpoint:", "opoint:"
    };

    private static readonly HashSet<string> StandardHeaderKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "pic", "state", "wait", "next", "dvx", "dvy", "dvz", "centerx", "centery", "mp"
    };

    private static readonly HashSet<string> OpointHandledKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "oid", "action", "facing"
    };

    private static readonly Regex RemasterStartLineRegex = new(
        @"^<f\s+(\d+)(?:\s+(.*))?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ClassicStartLineRegex = new(
        @"^<frame>\s+(\d+)(?:\s+(.*))?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex FileLineRegex = new(
        @"^file\((\d+)-(\d+)\):?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly string[] RemasteredHeaderOrder =
    [
        "pic", "state", "wait", "next", "dvx", "dvy", "dvz", "centerx", "centery"
    ];

    public static string PatchBmpHeader(string sourceText, Lf2ParsedDocument doc, Lf2BmpHeader updatedHeader)
    {
        string nl = sourceText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = sourceText
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .ToList();

        bool isRemastered = doc.Format == Lf2DataFormat.Remastered;
        string startTag = isRemastered ? "<bmp" : "<bmp_begin>";
        string endTag = isRemastered ? "bmp>" : "<bmp_end>";

        int startIdx = lines.FindIndex(l => l.Trim().Equals(startTag, StringComparison.OrdinalIgnoreCase));
        if (startIdx < 0)
        {
            throw new InvalidOperationException($"找不到 {startTag} 標頭區塊，無法局部更新。");
        }

        int endIdx = -1;
        for (int i = startIdx + 1; i < lines.Count; i++)
        {
            if (lines[i].Trim().Equals(endTag, StringComparison.OrdinalIgnoreCase))
            {
                endIdx = i;
                break;
            }
        }

        if (endIdx < 0)
        {
            throw new InvalidOperationException($"找不到 {endTag} 結束標籤，無法局部更新。");
        }

        var bodyLines = lines.GetRange(startIdx + 1, endIdx - startIdx - 1);
        string indent = DetectBmpLineIndent(bodyLines, isRemastered);

        UpsertBmpLine(bodyLines, "name", string.IsNullOrWhiteSpace(updatedHeader.Name) ? "Unknown" : updatedHeader.Name.Trim(), isRemastered, indent, keepIfMissing: true);
        UpsertBmpIntLine(bodyLines, "resized", Math.Max(1, updatedHeader.Resized), isRemastered, indent, removeIfNullOrZero: false, insertIfMissing: updatedHeader.Resized > 1);
        UpsertBmpIntLine(bodyLines, "default_centerx", updatedHeader.DefaultCenterX, isRemastered, indent, removeIfNullOrZero: false, insertIfMissing: updatedHeader.DefaultCenterX != 0);
        UpsertBmpIntLine(bodyLines, "default_centery", updatedHeader.DefaultCenterY, isRemastered, indent, removeIfNullOrZero: false, insertIfMissing: updatedHeader.DefaultCenterY != 0);

        UpsertBmpNullableIntLine(bodyLines, "weapon_hp", updatedHeader.WeaponHp, isRemastered, indent);
        UpsertBmpNullableIntLine(bodyLines, "weapon_drop_hurt", updatedHeader.WeaponDropHurt, isRemastered, indent);
        UpsertBmpOptionalStringLine(bodyLines, "weapon_hit_sound", updatedHeader.WeaponHitSound, isRemastered, indent);
        UpsertBmpOptionalStringLine(bodyLines, "weapon_drop_sound", updatedHeader.WeaponDropSound, isRemastered, indent);
        UpsertBmpOptionalStringLine(bodyLines, "weapon_broken_sound", updatedHeader.WeaponBrokenSound, isRemastered, indent);

        int removeCount = endIdx - startIdx - 1;
        lines.RemoveRange(startIdx + 1, removeCount);
        lines.InsertRange(startIdx + 1, bodyLines);

        return string.Join(nl, lines);
    }

    private static string DetectBmpLineIndent(List<string> bodyLines, bool isRemastered)
    {
        foreach (string raw in bodyLines)
        {
            string t = raw.Trim();
            if (string.IsNullOrEmpty(t) || t.StartsWith("//", StringComparison.Ordinal) || FileLineRegex.IsMatch(t))
                continue;
            int leading = raw.Length - raw.TrimStart().Length;
            return leading > 0 ? raw[..leading] : string.Empty;
        }
        return isRemastered ? string.Empty : "  ";
    }

    private static int FindBmpKeyLineIndex(List<string> bodyLines, string key, bool isRemastered)
    {
        for (int i = 0; i < bodyLines.Count; i++)
        {
            string t = bodyLines[i].Trim();
            if (string.IsNullOrEmpty(t) || t.StartsWith("//", StringComparison.Ordinal) || FileLineRegex.IsMatch(t))
                continue;

            if (isRemastered)
            {
                if (t.StartsWith(key + " ", StringComparison.OrdinalIgnoreCase) ||
                    t.Equals(key, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            else
            {
                if (t.StartsWith(key + ":", StringComparison.OrdinalIgnoreCase) ||
                    t.StartsWith(key + " ", StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
        }
        return -1;
    }

    private static string FormatBmpKeyValue(string indent, string key, string value, bool isRemastered) =>
        isRemastered ? $"{indent}{key} {value}" : $"{indent}{key}: {value}";

    private static void UpsertBmpLine(
        List<string> bodyLines,
        string key,
        string value,
        bool isRemastered,
        string defaultIndent,
        bool keepIfMissing)
    {
        int idx = FindBmpKeyLineIndex(bodyLines, key, isRemastered);
        if (idx >= 0)
        {
            int leading = bodyLines[idx].Length - bodyLines[idx].TrimStart().Length;
            string lineIndent = leading > 0 ? bodyLines[idx][..leading] : string.Empty;
            bodyLines[idx] = FormatBmpKeyValue(lineIndent, key, value, isRemastered);
            return;
        }

        if (keepIfMissing)
        {
            bodyLines.Add(FormatBmpKeyValue(defaultIndent, key, value, isRemastered));
        }
    }

    private static void UpsertBmpIntLine(
        List<string> bodyLines,
        string key,
        int value,
        bool isRemastered,
        string defaultIndent,
        bool removeIfNullOrZero,
        bool insertIfMissing)
    {
        int idx = FindBmpKeyLineIndex(bodyLines, key, isRemastered);
        string strVal = value.ToString(CultureInfo.InvariantCulture);

        if (idx >= 0)
        {
            if (removeIfNullOrZero && value == 0)
            {
                bodyLines.RemoveAt(idx);
                return;
            }

            int leading = bodyLines[idx].Length - bodyLines[idx].TrimStart().Length;
            string lineIndent = leading > 0 ? bodyLines[idx][..leading] : string.Empty;
            bodyLines[idx] = FormatBmpKeyValue(lineIndent, key, strVal, isRemastered);
            return;
        }

        if (insertIfMissing && (!removeIfNullOrZero || value != 0))
        {
            bodyLines.Add(FormatBmpKeyValue(defaultIndent, key, strVal, isRemastered));
        }
    }

    private static void UpsertBmpNullableIntLine(
        List<string> bodyLines,
        string key,
        int? value,
        bool isRemastered,
        string defaultIndent)
    {
        int idx = FindBmpKeyLineIndex(bodyLines, key, isRemastered);
        if (!value.HasValue)
        {
            if (idx >= 0) bodyLines.RemoveAt(idx);
            return;
        }

        string strVal = value.Value.ToString(CultureInfo.InvariantCulture);
        if (idx >= 0)
        {
            int leading = bodyLines[idx].Length - bodyLines[idx].TrimStart().Length;
            string lineIndent = leading > 0 ? bodyLines[idx][..leading] : string.Empty;
            bodyLines[idx] = FormatBmpKeyValue(lineIndent, key, strVal, isRemastered);
        }
        else
        {
            bodyLines.Add(FormatBmpKeyValue(defaultIndent, key, strVal, isRemastered));
        }
    }

    private static void UpsertBmpOptionalStringLine(
        List<string> bodyLines,
        string key,
        string? value,
        bool isRemastered,
        string defaultIndent)
    {
        int idx = FindBmpKeyLineIndex(bodyLines, key, isRemastered);
        if (string.IsNullOrWhiteSpace(value))
        {
            if (idx >= 0) bodyLines.RemoveAt(idx);
            return;
        }

        string trimmed = value.Trim();
        if (idx >= 0)
        {
            int leading = bodyLines[idx].Length - bodyLines[idx].TrimStart().Length;
            string lineIndent = leading > 0 ? bodyLines[idx][..leading] : string.Empty;
            bodyLines[idx] = FormatBmpKeyValue(lineIndent, key, trimmed, isRemastered);
        }
        else
        {
            bodyLines.Add(FormatBmpKeyValue(defaultIndent, key, trimmed, isRemastered));
        }
    }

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

        if (frame.ExtraHeaderAttrs != null)
        {
            var desiredKeys = new HashSet<string>(
                frame.ExtraHeaderAttrs.Select(x => x.Key),
                StringComparer.OrdinalIgnoreCase);

            for (int p = pairs.Count - 1; p >= 0; p--)
            {
                string k = pairs[p].Key;
                if (!StandardHeaderKeys.Contains(k) && !desiredKeys.Contains(k))
                {
                    pairs.RemoveAt(p);
                }
            }

            foreach (var attr in frame.ExtraHeaderAttrs)
            {
                if (string.IsNullOrWhiteSpace(attr.Key) || string.IsNullOrWhiteSpace(attr.Value))
                    continue;

                int existingIdx = pairs.FindIndex(p => p.Key.Equals(attr.Key, StringComparison.OrdinalIgnoreCase));
                if (existingIdx >= 0)
                {
                    pairs[existingIdx] = (attr.Key, attr.Value);
                }
                else
                {
                    int mpIdx = pairs.FindIndex(p => p.Key.Equals("mp", StringComparison.OrdinalIgnoreCase));
                    if (mpIdx >= 0)
                        pairs.Insert(mpIdx, (attr.Key, attr.Value));
                    else
                        pairs.Add((attr.Key, attr.Value));
                }
            }
        }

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

        bool isWpoint = string.Equals(pt.Tag, "w", StringComparison.OrdinalIgnoreCase);
        bool isOpoint = string.Equals(pt.Tag, "o", StringComparison.OrdinalIgnoreCase);

        if (isWpoint)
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
        else if (isOpoint)
        {
            if (pt.Action.HasValue)
            {
                parts.Add("action");
                parts.Add(pt.Action.Value.ToString(CultureInfo.InvariantCulture));
            }

            if (pt.SubValue.HasValue)
            {
                parts.Add("oid");
                parts.Add(pt.SubValue.Value.ToString(CultureInfo.InvariantCulture));
            }

            if (pt.Facing.HasValue)
            {
                parts.Add("facing");
                parts.Add(pt.Facing.Value.ToString(CultureInfo.InvariantCulture));
            }
        }

        if (pt.ExtraAttrs != null)
        {
            foreach (var attr in pt.ExtraAttrs)
            {
                if (isOpoint && OpointHandledKeys.Contains(attr.Key)) continue;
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
            if (!string.IsNullOrWhiteSpace(h))
            {
                result.Add(h);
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

        if (frame.ExtraHeaderAttrs != null)
        {
            var desiredKeys = new HashSet<string>(
                frame.ExtraHeaderAttrs.Select(x => x.Key),
                StringComparer.OrdinalIgnoreCase);

            var anyKeyRegex = new Regex(@"\b([A-Za-z0-9_]+):\s*\S+", RegexOptions.Compiled);
            for (int i = 0; i < headerRawLines.Count; i++)
            {
                headerRawLines[i] = anyKeyRegex.Replace(headerRawLines[i], m =>
                {
                    string k = m.Groups[1].Value;
                    if (StandardHeaderKeys.Contains(k) || desiredKeys.Contains(k))
                        return m.Value;
                    return string.Empty;
                });
                headerRawLines[i] = Regex.Replace(headerRawLines[i], @"[ ]{3,}", "  ").TrimEnd();
            }

            foreach (var attr in frame.ExtraHeaderAttrs)
            {
                if (string.IsNullOrWhiteSpace(attr.Key) || string.IsNullOrWhiteSpace(attr.Value))
                    continue;

                var keyRx = new Regex($@"\b{Regex.Escape(attr.Key)}:\s*\S+", RegexOptions.IgnoreCase);
                string repl = $"{attr.Key}: {attr.Value}";
                bool replaced = false;

                for (int i = 0; i < headerRawLines.Count; i++)
                {
                    if (keyRx.IsMatch(headerRawLines[i]))
                    {
                        headerRawLines[i] = keyRx.Replace(headerRawLines[i], repl, 1);
                        replaced = true;
                        break;
                    }
                }

                if (!replaced)
                {
                    int targetLine = Math.Max(0, headerRawLines.Count - 1);
                    headerRawLines[targetLine] = string.IsNullOrWhiteSpace(headerRawLines[targetLine])
                        ? $"   {repl}"
                        : $"{headerRawLines[targetLine]}  {repl}";
                }
            }
        }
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

        bool isWpoint = string.Equals(pt.Tag, "w", StringComparison.OrdinalIgnoreCase);
        bool isOpoint = string.Equals(pt.Tag, "o", StringComparison.OrdinalIgnoreCase);

        if (isWpoint)
        {
            int? weaponact = pt.Weaponact ?? pt.SubValue;
            if (weaponact.HasValue) parts.Add($"weaponact: {weaponact.Value}");
            if (pt.Cover.HasValue) parts.Add($"cover: {pt.Cover.Value}");
        }
        else if (isOpoint)
        {
            if (pt.Action.HasValue) parts.Add($"action: {pt.Action.Value}");
            if (pt.SubValue.HasValue) parts.Add($"oid: {pt.SubValue.Value}");
            if (pt.Facing.HasValue) parts.Add($"facing: {pt.Facing.Value}");
        }

        if (pt.ExtraAttrs != null)
        {
            foreach (var attr in pt.ExtraAttrs)
            {
                if (isOpoint && OpointHandledKeys.Contains(attr.Key)) continue;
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

        return v.ToString("0.######", CultureInfo.InvariantCulture);
    }
}