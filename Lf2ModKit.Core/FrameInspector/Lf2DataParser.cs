using System.Globalization;
using System.Text.RegularExpressions;

namespace Lf2ModKit.Core.FrameInspector;

public enum Lf2DataFormat
{
    Classic,
    Remastered
}

public sealed record Lf2SpriteSheetDef(
    int StartPic,
    int EndPic,
    string Path,
    int CellW,
    int CellH,
    int Row,
    int Col
);

public sealed record Lf2BmpHeader(
    string Name,
    int Resized,
    int DefaultCenterX,
    int DefaultCenterY,
    IReadOnlyList<Lf2SpriteSheetDef> Sheets
);

public sealed record Lf2Box(
    int Kind,
    int X,
    int Y,
    int W,
    int H,
    int? Dvx = null,
    int? Dvy = null,
    int? Fall = null,
    int? Injury = null,
    int? Bdefend = null,
    int? Arest = null,
    int? Vrest = null,
    int? Effect = null,
    int? Zwidth = null,
    string? Extra = null,
    IReadOnlyList<KeyValuePair<string, string>>? ExtraAttrs = null
);

public sealed record Lf2Point(
    string Tag,
    double X,
    double Y,
    int? Kind = null,
    int? SubValue = null,
    string? Label = null,
    IReadOnlyList<KeyValuePair<string, string>>? ExtraAttrs = null
);

public sealed record Lf2Frame(
    int Id,
    string RawName,
    string DisplayName,
    int Pic,
    int State,
    int Wait,
    int Next,
    int Dvx,
    int Dvy,
    int Dvz,
    int CenterX,
    int CenterY,
    int Mp,
    string? Sound,
    IReadOnlyList<Lf2Box> Bodies,
    IReadOnlyList<Lf2Box> Itrs,
    IReadOnlyList<Lf2Point> Points,
    int StartLineIndex = -1,
    int EndLineIndex = -1
);

public sealed record Lf2ParsedDocument(
    Lf2DataFormat Format,
    Lf2BmpHeader Header,
    IReadOnlyList<Lf2Frame> Frames
);

public static class Lf2DataParser
{
    private static readonly Regex FileLineRegex = new(
        @"^file\((\d+)-(\d+)\):?\s+(\S+)\s+(.*)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private static readonly Regex ClassicFrameStartRegex = new(
        @"^<frame>\s+(\d+)(?:\s+(.*))?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private static readonly Regex RemasterFrameStartRegex = new(
        @"^<f\s+(\d+)(?:\s+(.*))?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private static readonly HashSet<string> ClassicSubStarts = new(StringComparer.OrdinalIgnoreCase)
    {
        "bpoint:", "wpoint:", "bdy:", "itr:", "cpoint:", "opoint:"
    };

    private static readonly HashSet<string> DoubleArgKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "catchingact", "caughtact"
    };

    private static readonly HashSet<string> BdyCoreKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "kind", "x", "y", "w", "h"
    };

    private static readonly HashSet<string> ItrCoreKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "kind", "x", "y", "w", "h", "dvx", "dvy", "fall", "injury", "bdefend", "arest", "vrest", "effect", "zwidth"
    };

    private static readonly HashSet<string> PointCoreKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "kind", "x", "y"
    };

    public static Lf2ParsedDocument Parse(string text)
    {
        string[] lines = text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');

        Lf2DataFormat format = DetectFormat(lines);
        return format == Lf2DataFormat.Remastered
            ? ParseRemastered(lines)
            : ParseClassic(lines);
    }

    private static Lf2DataFormat DetectFormat(string[] lines)
    {
        foreach (string raw in lines)
        {
            string t = raw.Trim();
            if (string.IsNullOrEmpty(t) || t.StartsWith("//", StringComparison.Ordinal)) continue;
            if (t.Equals("<bmp_begin>", StringComparison.OrdinalIgnoreCase) ||
                ClassicFrameStartRegex.IsMatch(t))
            {
                return Lf2DataFormat.Classic;
            }
            if (t.Equals("<bmp", StringComparison.OrdinalIgnoreCase) ||
                RemasterFrameStartRegex.IsMatch(t))
            {
                return Lf2DataFormat.Remastered;
            }
        }
        return Lf2DataFormat.Classic;
    }

    private static Lf2ParsedDocument ParseClassic(string[] lines)
    {
        var header = new Lf2BmpHeader("Unknown", 1, 0, 0, Array.Empty<Lf2SpriteSheetDef>());
        var frames = new List<Lf2Frame>();
        string lastAction = "-";

        int i = 0;
        while (i < lines.Length)
        {
            string t = lines[i].Trim();
            if (string.IsNullOrEmpty(t) || t.StartsWith("//", StringComparison.Ordinal))
            {
                i++;
                continue;
            }

            if (t.Equals("<bmp_begin>", StringComparison.OrdinalIgnoreCase))
            {
                var bmpLines = new List<string>();
                i++;
                while (i < lines.Length && !lines[i].Trim().Equals("<bmp_end>", StringComparison.OrdinalIgnoreCase))
                {
                    bmpLines.Add(lines[i]);
                    i++;
                }
                i++;
                header = ParseBmpLines(bmpLines, isRemastered: false);
                continue;
            }

            Match fm = ClassicFrameStartRegex.Match(t);
            if (fm.Success)
            {
                int startLine = i;
                int id = int.Parse(fm.Groups[1].Value, CultureInfo.InvariantCulture);
                string name = fm.Groups[2].Success ? fm.Groups[2].Value.Trim() : "-";
                if (string.IsNullOrEmpty(name)) name = "-";
                string displayName = name == "-" ? lastAction : name;
                lastAction = displayName;

                var frameLines = new List<string>();
                i++;
                while (i < lines.Length && !lines[i].Trim().Equals("<frame_end>", StringComparison.OrdinalIgnoreCase))
                {
                    frameLines.Add(lines[i]);
                    i++;
                }
                int endLine = i < lines.Length ? i : lines.Length - 1;
                i++;

                frames.Add(ParseClassicFrame(id, name, displayName, frameLines, startLine, endLine));
                continue;
            }

            i++;
        }

        return new Lf2ParsedDocument(Lf2DataFormat.Classic, header, frames);
    }

    private static Lf2ParsedDocument ParseRemastered(string[] lines)
    {
        var header = new Lf2BmpHeader("Unknown", 1, 0, 0, Array.Empty<Lf2SpriteSheetDef>());
        var frames = new List<Lf2Frame>();
        string lastAction = "-";

        int i = 0;
        while (i < lines.Length)
        {
            string t = lines[i].Trim();
            if (string.IsNullOrEmpty(t) || t.StartsWith("//", StringComparison.Ordinal))
            {
                i++;
                continue;
            }

            if (t.Equals("<bmp", StringComparison.OrdinalIgnoreCase))
            {
                var bmpLines = new List<string>();
                i++;
                while (i < lines.Length && !lines[i].Trim().Equals("bmp>", StringComparison.OrdinalIgnoreCase))
                {
                    bmpLines.Add(lines[i]);
                    i++;
                }
                i++;
                header = ParseBmpLines(bmpLines, isRemastered: true);
                continue;
            }

            Match fm = RemasterFrameStartRegex.Match(t);
            if (fm.Success)
            {
                int startLine = i;
                int id = int.Parse(fm.Groups[1].Value, CultureInfo.InvariantCulture);
                string rawName = fm.Groups[2].Success ? fm.Groups[2].Value.Trim() : "-";
                if (string.IsNullOrEmpty(rawName)) rawName = "-";
                string displayName = rawName == "-" ? lastAction : rawName;
                lastAction = displayName;

                var frameLines = new List<string>();
                i++;
                while (i < lines.Length && !lines[i].Trim().Equals("f>", StringComparison.OrdinalIgnoreCase))
                {
                    frameLines.Add(lines[i]);
                    i++;
                }
                int endLine = i < lines.Length ? i : lines.Length - 1;
                i++;

                frames.Add(ParseRemasteredFrame(id, rawName, displayName, frameLines, header, startLine, endLine));
                continue;
            }

            i++;
        }

        return new Lf2ParsedDocument(Lf2DataFormat.Remastered, header, frames);
    }

    private static Lf2BmpHeader ParseBmpLines(List<string> lines, bool isRemastered)
    {
        string name = "Unknown";
        int resized = 1;
        int defaultCx = 0;
        int defaultCy = 0;
        var sheets = new List<Lf2SpriteSheetDef>();

        foreach (string raw in lines)
        {
            string t = raw.Trim();
            if (string.IsNullOrEmpty(t) || t.StartsWith("//", StringComparison.Ordinal)) continue;

            if (t.StartsWith("name:", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("name ", StringComparison.OrdinalIgnoreCase))
            {
                string[] p = t.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                if (p.Length == 2) name = p[1];
                continue;
            }

            if (t.StartsWith("resized ", StringComparison.OrdinalIgnoreCase))
            {
                string[] p = t.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                if (p.Length == 2 && int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int r))
                    resized = Math.Max(1, r);
                continue;
            }

            if (t.StartsWith("default_centerx ", StringComparison.OrdinalIgnoreCase))
            {
                string[] p = t.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                if (p.Length == 2 && int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cx))
                    defaultCx = cx;
                continue;
            }

            if (t.StartsWith("default_centery ", StringComparison.OrdinalIgnoreCase))
            {
                string[] p = t.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                if (p.Length == 2 && int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cy))
                    defaultCy = cy;
                continue;
            }

            Match fm = FileLineRegex.Match(t);
            if (fm.Success)
            {
                int start = int.Parse(fm.Groups[1].Value, CultureInfo.InvariantCulture);
                int end = int.Parse(fm.Groups[2].Value, CultureInfo.InvariantCulture);
                string path = fm.Groups[3].Value;
                var kv = isRemastered
                    ? ParseSpaceKeyValues(fm.Groups[4].Value)
                    : ParseColonKeyValues(fm.Groups[4].Value);

                int w = GetInt(kv, "w", 79);
                int h = GetInt(kv, "h", 79);
                int row = Math.Max(1, GetInt(kv, "row", 1));
                int col = Math.Max(1, GetInt(kv, "col", 1));

                sheets.Add(new Lf2SpriteSheetDef(start, end, path, w, h, row, col));
            }
        }

        return new Lf2BmpHeader(name, resized, defaultCx, defaultCy, sheets);
    }

    private static Lf2Frame ParseClassicFrame(
        int id,
        string rawName,
        string displayName,
        List<string> lines,
        int startLine,
        int endLine)
    {
        var headerTokens = new List<string>();
        string? sound = null;
        var bodies = new List<Lf2Box>();
        var itrs = new List<Lf2Box>();
        var points = new List<Lf2Point>();

        int i = 0;
        while (i < lines.Count)
        {
            string t = lines[i].Trim();
            if (string.IsNullOrEmpty(t) || t.StartsWith("//", StringComparison.Ordinal)) { i++; continue; }

            if (t.StartsWith("sound:", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("sound ", StringComparison.OrdinalIgnoreCase))
            {
                string[] p = t.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                if (p.Length == 2) sound = p[1];
                i++;
                continue;
            }

            if (ClassicSubStarts.Contains(t))
            {
                string startTag = t.ToLowerInvariant();
                string endTag = startTag[..^1] + "_end:";
                var body = new List<string>();
                i++;
                while (i < lines.Count && !lines[i].Trim().Equals(endTag, StringComparison.OrdinalIgnoreCase))
                {
                    string inner = lines[i].Trim();
                    if (!string.IsNullOrEmpty(inner)) body.Add(inner);
                    i++;
                }
                i++;

                var kv = ParseColonKeyValues(string.Join(' ', body));
                AddParsedSubBlock(startTag.TrimEnd(':'), kv, bodies, itrs, points);
                continue;
            }

            headerTokens.Add(t);
            i++;
        }

        var hkv = ParseColonKeyValues(string.Join(' ', headerTokens));
        return BuildFrame(id, rawName, displayName, hkv, defaultCx: 0, defaultCy: 0, sound, bodies, itrs, points, startLine, endLine);
    }

    private static Lf2Frame ParseRemasteredFrame(
        int id,
        string rawName,
        string displayName,
        List<string> lines,
        Lf2BmpHeader header,
        int startLine,
        int endLine)
    {
        var headerLines = new List<string>();
        string? sound = null;
        var bodies = new List<Lf2Box>();
        var itrs = new List<Lf2Box>();
        var points = new List<Lf2Point>();

        foreach (string raw in lines)
        {
            string t = raw.Trim();
            if (string.IsNullOrEmpty(t) || t.StartsWith("//", StringComparison.Ordinal)) continue;

            if (t.StartsWith("sound ", StringComparison.OrdinalIgnoreCase))
            {
                string[] p = t.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                if (p.Length == 2) sound = p[1];
                continue;
            }

            if (t.StartsWith("<", StringComparison.Ordinal) && t.EndsWith(">", StringComparison.Ordinal))
            {
                int firstSpace = t.IndexOf(' ');
                if (firstSpace > 1)
                {
                    string shortTag = t[1..firstSpace].ToLowerInvariant();
                    string endToken = shortTag + ">";
                    string inner = t[(firstSpace + 1)..].TrimEnd();
                    if (inner.EndsWith(endToken, StringComparison.OrdinalIgnoreCase))
                    {
                        inner = inner[..^endToken.Length].Trim();
                    }

                    string mappedName = shortTag switch
                    {
                        "bp" => "bpoint",
                        "w" => "wpoint",
                        "b" => "bdy",
                        "i" => "itr",
                        "c" => "cpoint",
                        "o" => "opoint",
                        _ => shortTag
                    };

                    var kv = ParseSpaceKeyValues(inner);
                    AddParsedSubBlock(mappedName, kv, bodies, itrs, points);
                    continue;
                }
            }

            headerLines.Add(t);
        }

        var hkv = ParseSpaceKeyValues(string.Join(' ', headerLines));
        return BuildFrame(id, rawName, displayName, hkv, header.DefaultCenterX, header.DefaultCenterY, sound, bodies, itrs, points, startLine, endLine);
    }

    private static Lf2Frame BuildFrame(
        int id,
        string rawName,
        string displayName,
        Dictionary<string, List<string>> kv,
        int defaultCx,
        int defaultCy,
        string? sound,
        List<Lf2Box> bodies,
        List<Lf2Box> itrs,
        List<Lf2Point> points,
        int startLine,
        int endLine)
    {
        return new Lf2Frame(
            Id: id,
            RawName: rawName,
            DisplayName: displayName,
            Pic: GetInt(kv, "pic", 0),
            State: GetInt(kv, "state", 0),
            Wait: GetInt(kv, "wait", 0),
            Next: GetInt(kv, "next", 0),
            Dvx: GetInt(kv, "dvx", 0),
            Dvy: GetInt(kv, "dvy", 0),
            Dvz: GetInt(kv, "dvz", 0),
            CenterX: GetInt(kv, "centerx", defaultCx),
            CenterY: GetInt(kv, "centery", defaultCy),
            Mp: GetInt(kv, "mp", 0),
            Sound: sound,
            Bodies: bodies,
            Itrs: itrs,
            Points: points,
            StartLineIndex: startLine,
            EndLineIndex: endLine
        );
    }

    private static void AddParsedSubBlock(
        string blockType,
        Dictionary<string, List<string>> kv,
        List<Lf2Box> bodies,
        List<Lf2Box> itrs,
        List<Lf2Point> points)
    {
        switch (blockType)
        {
            case "bdy":
                bodies.Add(new Lf2Box(
                    Kind: GetInt(kv, "kind", 0),
                    X: GetInt(kv, "x", 0),
                    Y: GetInt(kv, "y", 0),
                    W: GetInt(kv, "w", 0),
                    H: GetInt(kv, "h", 0),
                    ExtraAttrs: CollectExtraAttrs(kv, BdyCoreKeys)
                ));
                break;

            case "itr":
                string? extra = null;
                if (kv.TryGetValue("catchingact", out var ca))
                    extra = $"catch:{string.Join('/', ca)}";
                itrs.Add(new Lf2Box(
                    Kind: GetInt(kv, "kind", 0),
                    X: GetInt(kv, "x", 0),
                    Y: GetInt(kv, "y", 0),
                    W: GetInt(kv, "w", 0),
                    H: GetInt(kv, "h", 0),
                    Dvx: GetNullableInt(kv, "dvx"),
                    Dvy: GetNullableInt(kv, "dvy"),
                    Fall: GetNullableInt(kv, "fall"),
                    Injury: GetNullableInt(kv, "injury"),
                    Bdefend: GetNullableInt(kv, "bdefend"),
                    Arest: GetNullableInt(kv, "arest"),
                    Vrest: GetNullableInt(kv, "vrest"),
                    Effect: GetNullableInt(kv, "effect"),
                    Zwidth: GetNullableInt(kv, "zwidth"),
                    Extra: extra,
                    ExtraAttrs: CollectExtraAttrs(kv, ItrCoreKeys)
                ));
                break;

            case "bpoint":
                points.Add(new Lf2Point(
                    Tag: "bp",
                    X: GetDouble(kv, "x", 0),
                    Y: GetDouble(kv, "y", 0),
                    Label: "bp",
                    ExtraAttrs: CollectExtraAttrs(kv, PointCoreKeys)
                ));
                break;

            case "wpoint":
                int? wact = GetNullableInt(kv, "weaponact");
                points.Add(new Lf2Point(
                    Tag: "w",
                    X: GetDouble(kv, "x", 0),
                    Y: GetDouble(kv, "y", 0),
                    Kind: GetInt(kv, "kind", 1),
                    SubValue: wact,
                    Label: wact.HasValue ? $"w:{wact}" : "w",
                    ExtraAttrs: CollectExtraAttrs(kv, PointCoreKeys)
                ));
                break;

            case "cpoint":
                int ckind = GetInt(kv, "kind", 1);
                points.Add(new Lf2Point(
                    Tag: "c",
                    X: GetDouble(kv, "x", 0),
                    Y: GetDouble(kv, "y", 0),
                    Kind: ckind,
                    Label: $"c:k{ckind}",
                    ExtraAttrs: CollectExtraAttrs(kv, PointCoreKeys)
                ));
                break;

            case "opoint":
                int? oid = GetNullableInt(kv, "oid");
                points.Add(new Lf2Point(
                    Tag: "o",
                    X: GetDouble(kv, "x", 0),
                    Y: GetDouble(kv, "y", 0),
                    Kind: GetInt(kv, "kind", 1),
                    SubValue: oid,
                    Label: oid.HasValue ? $"o:{oid}" : "o",
                    ExtraAttrs: CollectExtraAttrs(kv, PointCoreKeys)
                ));
                break;
        }
    }

    private static List<KeyValuePair<string, string>> CollectExtraAttrs(
        Dictionary<string, List<string>> kv,
        HashSet<string> excludedKeys)
    {
        var list = new List<KeyValuePair<string, string>>();
        foreach (var pair in kv)
        {
            if (excludedKeys.Contains(pair.Key)) continue;
            list.Add(new KeyValuePair<string, string>(pair.Key, string.Join(' ', pair.Value)));
        }
        return list;
    }

    private static Dictionary<string, List<string>> ParseColonKeyValues(string text)
    {
        var dict = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        string[] tokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        string? currentKey = null;
        List<string>? currentVals = null;

        foreach (string token in tokens)
        {
            if (token.EndsWith(':'))
            {
                if (currentKey != null && currentVals != null && currentVals.Count > 0)
                    dict[currentKey] = currentVals;
                currentKey = token[..^1];
                currentVals = new List<string>();
            }
            else if (currentVals != null)
            {
                currentVals.Add(token);
            }
        }

        if (currentKey != null && currentVals != null && currentVals.Count > 0)
            dict[currentKey] = currentVals;

        return dict;
    }

    private static Dictionary<string, List<string>> ParseSpaceKeyValues(string text)
    {
        var dict = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        string[] tokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        int idx = 0;
        while (idx < tokens.Length)
        {
            string key = tokens[idx++].TrimEnd(':');
            if (idx >= tokens.Length) break;

            int argCount = DoubleArgKeys.Contains(key) ? 2 : 1;
            var vals = new List<string>(argCount);
            for (int c = 0; c < argCount && idx < tokens.Length; c++)
            {
                vals.Add(tokens[idx++]);
            }
            dict[key] = vals;
        }

        return dict;
    }

    private static int GetInt(Dictionary<string, List<string>> kv, string key, int fallback) =>
        kv.TryGetValue(key, out var list) &&
        list.Count > 0 &&
        int.TryParse(list[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int val)
            ? val
            : fallback;

    private static int? GetNullableInt(Dictionary<string, List<string>> kv, string key) =>
        kv.TryGetValue(key, out var list) &&
        list.Count > 0 &&
        int.TryParse(list[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int val)
            ? val
            : null;

    private static double GetDouble(Dictionary<string, List<string>> kv, string key, double fallback) =>
        kv.TryGetValue(key, out var list) &&
        list.Count > 0 &&
        double.TryParse(list[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double val)
            ? val
            : fallback;
}