using System.Globalization;
using System.Text.RegularExpressions;
using Lf2ModKit.Core.FrameInspector;

namespace Lf2ModKit.Core.WeaponEditor;

public sealed record WeaponWslEntry(
    int EntryId,
    string Label,
    int? Dvx = null,
    int? Dvy = null,
    int? Fall = null,
    int? Arest = null,
    int? Vrest = null,
    int? Bdefend = null,
    int? Injury = null,
    int? Effect = null,
    IReadOnlyList<KeyValuePair<string, string>>? ExtraAttrs = null
);

public sealed record WeaponWslDocument(
    bool HasWsl,
    IReadOnlyList<WeaponWslEntry> Entries
);

public static class WeaponWslService
{
    private static readonly Regex RemasteredEntryRegex = new(
        @"^entry\s+(\d+)\s+(\S+)(?:\s+(.*))?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ClassicEntryHeaderRegex = new(
        @"^entry:\s*(\d+)\s+(\S+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly HashSet<string> WslKnownKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "dvx", "dvy", "fall", "arest", "vrest", "bdefend", "injury", "effect"
    };

    public static WeaponWslDocument ParseWsl(string rawText, Lf2DataFormat format)
    {
        string[] lines = rawText
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');

        return format == Lf2DataFormat.Remastered
            ? ParseRemasteredWsl(lines)
            : ParseClassicWsl(lines);
    }

    private static WeaponWslDocument ParseRemasteredWsl(string[] lines)
    {
        int start = Array.FindIndex(lines, l => l.Trim().Equals("<wsl", StringComparison.OrdinalIgnoreCase));
        if (start < 0) return new WeaponWslDocument(false, Array.Empty<WeaponWslEntry>());

        var entries = new List<WeaponWslEntry>();
        for (int i = start + 1; i < lines.Length; i++)
        {
            string t = lines[i].Trim();
            if (t.Equals("wsl>", StringComparison.OrdinalIgnoreCase)) break;
            if (string.IsNullOrEmpty(t) || t.StartsWith("//", StringComparison.Ordinal)) continue;

            Match m = RemasteredEntryRegex.Match(t);
            if (!m.Success) continue;

            int id = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            string label = m.Groups[2].Value;
            string rest = m.Groups[3].Success ? m.Groups[3].Value : string.Empty;
            entries.Add(BuildWslEntry(id, label, ParseSpaceKeyValues(rest)));
        }

        return new WeaponWslDocument(true, entries);
    }

    private static WeaponWslDocument ParseClassicWsl(string[] lines)
    {
        int start = Array.FindIndex(lines, l => l.Trim().Equals("<weapon_strength_list>", StringComparison.OrdinalIgnoreCase));
        if (start < 0) return new WeaponWslDocument(false, Array.Empty<WeaponWslEntry>());

        var entries = new List<WeaponWslEntry>();
        int? curId = null;
        string? curLabel = null;
        var attrTokens = new List<string>();

        void FlushCurrent()
        {
            if (curId.HasValue && !string.IsNullOrEmpty(curLabel))
            {
                entries.Add(BuildWslEntry(curId.Value, curLabel, ParseColonKeyValues(string.Join(' ', attrTokens))));
            }
            curId = null;
            curLabel = null;
            attrTokens.Clear();
        }

        for (int i = start + 1; i < lines.Length; i++)
        {
            string t = lines[i].Trim();
            if (t.Equals("<weapon_strength_list_end>", StringComparison.OrdinalIgnoreCase))
            {
                FlushCurrent();
                break;
            }
            if (string.IsNullOrEmpty(t) || t.StartsWith("//", StringComparison.Ordinal)) continue;

            Match hm = ClassicEntryHeaderRegex.Match(t);
            if (hm.Success)
            {
                FlushCurrent();
                curId = int.Parse(hm.Groups[1].Value, CultureInfo.InvariantCulture);
                curLabel = hm.Groups[2].Value;
                string remainder = t[hm.Length..].Trim();
                if (!string.IsNullOrEmpty(remainder)) attrTokens.Add(remainder);
            }
            else if (curId.HasValue)
            {
                attrTokens.Add(t);
            }
        }

        return new WeaponWslDocument(true, entries);
    }

    public static string PatchWsl(string sourceText, Lf2ParsedDocument doc, IReadOnlyList<WeaponWslEntry> entries)
    {
        string nl = sourceText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = sourceText
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .ToList();

        bool isRemastered = doc.Format == Lf2DataFormat.Remastered;
        string startTag = isRemastered ? "<wsl" : "<weapon_strength_list>";
        string endTag = isRemastered ? "wsl>" : "<weapon_strength_list_end>";

        var formattedBlock = BuildFormattedWslBlock(entries, isRemastered);

        int startIdx = lines.FindIndex(l => l.Trim().Equals(startTag, StringComparison.OrdinalIgnoreCase));
        if (startIdx < 0)
            throw new InvalidOperationException($"找不到 {startTag} 強度表區塊。");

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
            throw new InvalidOperationException($"找不到 {endTag} 結束標籤。");

        lines.RemoveRange(startIdx, endIdx - startIdx + 1);
        lines.InsertRange(startIdx, formattedBlock);
        return string.Join(nl, lines);
    }

    private static List<string> BuildFormattedWslBlock(IReadOnlyList<WeaponWslEntry> entries, bool isRemastered)
    {
        var block = new List<string>();
        if (isRemastered)
        {
            block.Add("<wsl");
            foreach (WeaponWslEntry e in entries)
            {
                var parts = new List<string>
                {
                    "      entry",
                    e.EntryId.ToString(CultureInfo.InvariantCulture),
                    string.IsNullOrWhiteSpace(e.Label) ? $"act{e.EntryId}" : e.Label.Trim()
                };
                AppendInt(parts, "dvx", e.Dvx, isRemastered: true);
                AppendInt(parts, "dvy", e.Dvy, isRemastered: true);
                AppendInt(parts, "fall", e.Fall, isRemastered: true);
                AppendInt(parts, "arest", e.Arest, isRemastered: true);
                AppendInt(parts, "vrest", e.Vrest, isRemastered: true);
                AppendInt(parts, "bdefend", e.Bdefend, isRemastered: true);
                AppendInt(parts, "injury", e.Injury, isRemastered: true);
                AppendInt(parts, "effect", e.Effect, isRemastered: true);
                if (e.ExtraAttrs != null)
                {
                    foreach (var kv in e.ExtraAttrs)
                    {
                        parts.Add(kv.Key);
                        parts.Add(kv.Value);
                    }
                }
                block.Add(string.Join(' ', parts));
            }
            block.Add("wsl>");
        }
        else
        {
            block.Add("<weapon_strength_list>");
            foreach (WeaponWslEntry e in entries)
            {
                string label = string.IsNullOrWhiteSpace(e.Label) ? $"act{e.EntryId}" : e.Label.Trim();
                block.Add($"   entry: {e.EntryId}  {label}");
                var parts = new List<string>();
                AppendInt(parts, "dvx", e.Dvx, isRemastered: false);
                AppendInt(parts, "dvy", e.Dvy, isRemastered: false);
                AppendInt(parts, "fall", e.Fall, isRemastered: false);
                AppendInt(parts, "arest", e.Arest, isRemastered: false);
                AppendInt(parts, "vrest", e.Vrest, isRemastered: false);
                AppendInt(parts, "bdefend", e.Bdefend, isRemastered: false);
                AppendInt(parts, "injury", e.Injury, isRemastered: false);
                AppendInt(parts, "effect", e.Effect, isRemastered: false);
                if (e.ExtraAttrs != null)
                {
                    foreach (var kv in e.ExtraAttrs)
                        parts.Add($"{kv.Key}: {kv.Value}");
                }
                if (parts.Count > 0) block.Add("      " + string.Join("  ", parts));
            }
            block.Add("<weapon_strength_list_end>");
        }
        return block;
    }

    public static string GetWeaponStateTag(int state) => state switch
    {
        1000 => "空",
        1001 => "手",
        1002 => "擲",
        1003 => "落",
        1004 => "地",
        2000 => "重飛",
        2001 => "重舉",
        2004 => "重地",
        _ => string.Empty
    };

    public static string DescribeWeaponState(int state) => state switch
    {
        1000 => "1000: 空中掉落 (in_the_sky)",
        1001 => "1001: 持於手中 (on_hand)",
        1002 => "1002: 投擲飛行 (throwing)",
        1003 => "1003: 落地彈跳 (on_ground)",
        1004 => "1004: 靜止於地 (可撿起)",
        2000 => "2000: 重物空中／投擲",
        2001 => "2001: 重物舉起 (on_hand)",
        2004 => "2004: 重物靜止於地",
        _ => $"state: {state}"
    };

    public static string DescribeWeaponItrKind(int kind) => kind switch
    {
        5 => "5: 持武揮砍範圍（傷害看 <wsl>）",
        14 => "14: 地面障礙物碰撞框",
        0 => "0: 一般投擲／砸地攻擊",
        _ => $"kind: {kind}"
    };

    private static WeaponWslEntry BuildWslEntry(int id, string label, Dictionary<string, List<string>> kv)
    {
        var extras = new List<KeyValuePair<string, string>>();
        foreach (var pair in kv)
        {
            if (!WslKnownKeys.Contains(pair.Key))
                extras.Add(new KeyValuePair<string, string>(pair.Key, string.Join(' ', pair.Value)));
        }

        return new WeaponWslEntry(
            EntryId: id,
            Label: label,
            Dvx: GetNullableInt(kv, "dvx"),
            Dvy: GetNullableInt(kv, "dvy"),
            Fall: GetNullableInt(kv, "fall"),
            Arest: GetNullableInt(kv, "arest"),
            Vrest: GetNullableInt(kv, "vrest"),
            Bdefend: GetNullableInt(kv, "bdefend"),
            Injury: GetNullableInt(kv, "injury"),
            Effect: GetNullableInt(kv, "effect"),
            ExtraAttrs: extras.Count > 0 ? extras : null
        );
    }

    private static void AppendInt(List<string> parts, string key, int? value, bool isRemastered)
    {
        if (!value.HasValue || value.Value == 0) return;
        if (isRemastered) { parts.Add(key); parts.Add(value.Value.ToString(CultureInfo.InvariantCulture)); }
        else parts.Add($"{key}: {value.Value.ToString(CultureInfo.InvariantCulture)}");
    }

    private static Dictionary<string, List<string>> ParseSpaceKeyValues(string text)
    {
        var dict = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        string[] tokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i + 1 < tokens.Length; i += 2)
            dict[tokens[i].TrimEnd(':')] = [tokens[i + 1]];
        return dict;
    }

    private static Dictionary<string, List<string>> ParseColonKeyValues(string text)
    {
        var dict = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        string[] tokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        string? curKey = null;
        List<string>? curVals = null;

        foreach (string token in tokens)
        {
            if (token.EndsWith(':'))
            {
                if (curKey != null && curVals != null && curVals.Count > 0) dict[curKey] = curVals;
                curKey = token[..^1];
                curVals = new List<string>();
            }
            else if (curVals != null) curVals.Add(token);
        }
        if (curKey != null && curVals != null && curVals.Count > 0) dict[curKey] = curVals;
        return dict;
    }

    private static int? GetNullableInt(Dictionary<string, List<string>> kv, string key) =>
        kv.TryGetValue(key, out var list) && list.Count > 0 &&
        int.TryParse(list[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int v)
            ? v
            : null;
}