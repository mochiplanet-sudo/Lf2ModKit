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
    IReadOnlyList<Lf2SpriteSheetDef> Sheets,
    string? WeaponHitSound = null,
    string? WeaponDropSound = null,
    string? WeaponBrokenSound = null,
    int? WeaponHp = null,
    int? WeaponDropHurt = null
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
    IReadOnlyList<KeyValuePair<string, string>>? ExtraAttrs = null,
    double? ExactX = null,
    double? ExactY = null,
    double? ExactW = null,
    double? ExactH = null
);

public sealed record Lf2Point(
    string Tag,
    double X,
    double Y,
    int? Kind = null,
    int? SubValue = null,
    string? Label = null,
    IReadOnlyList<KeyValuePair<string, string>>? ExtraAttrs = null,
    int? Weaponact = null,
    int? Cover = null,
    int? Action = null,
    int? Facing = null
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
    int EndLineIndex = -1,
    IReadOnlyList<KeyValuePair<string, int>>? TransitionRefs = null,
    IReadOnlyList<KeyValuePair<string, string>>? ExtraHeaderAttrs = null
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

    private static readonly HashSet<string> FrameCoreKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "pic", "state", "wait", "next", "dvx", "dvy", "dvz", "centerx", "centery", "mp"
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

    private static readonly HashSet<string> WpointCoreKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "kind", "x", "y", "weaponact", "cover"
    };

    private static readonly HashSet<string> OpointCoreKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "kind", "x", "y", "oid", "action", "facing"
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
        string? weaponHitSound = null;
        string? weaponDropSound = null;
        string? weaponBrokenSound = null;
        int? weaponHp = null;
        int? weaponDropHurt = null;
        var sheets = new List<Lf2SpriteSheetDef>();

        foreach (string raw in lines)
        {
            string t = raw.Trim();
            if (string.IsNullOrEmpty(t) || t.StartsWith("//", StringComparison.Ordinal)) continue;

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
                continue;
            }

            var lineKv = isRemastered ? ParseSpaceKeyValues(t) : ParseColonKeyValues(t);
            if (lineKv.TryGetValue("name", out var nameVals) && nameVals.Count > 0)
            {
                name = string.Join(' ', nameVals);
            }
            if (lineKv.ContainsKey("resized"))
            {
                resized = Math.Max(1, GetInt(lineKv, "resized", resized));
            }
            if (lineKv.ContainsKey("default_centerx"))
            {
                defaultCx = GetInt(lineKv, "default_centerx", defaultCx);
            }
            if (lineKv.ContainsKey("default_centery"))
            {
                defaultCy = GetInt(lineKv, "default_centery", defaultCy);
            }
            if (lineKv.TryGetValue("weapon_hit_sound", out var whs) && whs.Count > 0)
            {
                weaponHitSound = string.Join(' ', whs);
            }
            if (lineKv.TryGetValue("weapon_drop_sound", out var wds) && wds.Count > 0)
            {
                weaponDropSound = string.Join(' ', wds);
            }
            if (lineKv.TryGetValue("weapon_broken_sound", out var wbs) && wbs.Count > 0)
            {
                weaponBrokenSound = string.Join(' ', wbs);
            }
            if (lineKv.ContainsKey("weapon_hp"))
            {
                weaponHp = GetNullableInt(lineKv, "weapon_hp");
            }
            if (lineKv.ContainsKey("weapon_drop_hurt"))
            {
                weaponDropHurt = GetNullableInt(lineKv, "weapon_drop_hurt");
            }
        }

        return new Lf2BmpHeader(
            Name: name,
            Resized: resized,
            DefaultCenterX: defaultCx,
            DefaultCenterY: defaultCy,
            Sheets: sheets,
            WeaponHitSound: weaponHitSound,
            WeaponDropSound: weaponDropSound,
            WeaponBrokenSound: weaponBrokenSound,
            WeaponHp: weaponHp,
            WeaponDropHurt: weaponDropHurt);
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
        var transitions = CollectTransitionRefs(kv, itrs, points);
        var extraHeaderAttrs = CollectExtraAttrs(kv, FrameCoreKeys);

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
            EndLineIndex: endLine,
            TransitionRefs: transitions,
            ExtraHeaderAttrs: extraHeaderAttrs
        );
    }

    private static List<KeyValuePair<string, int>> CollectTransitionRefs(
        Dictionary<string, List<string>> kv,
        List<Lf2Box> itrs,
        List<Lf2Point> points)
    {
        var refs = new List<KeyValuePair<string, int>>();
        var seen = new HashSet<(string Key, int TargetId)>();

        void TryAdd(string key, int val)
        {
            if (val <= 0 || val == 999 || val == 1000) return;
            if (seen.Add((key, val)))
            {
                refs.Add(new KeyValuePair<string, int>(key, val));
            }
        }

        foreach (var pair in kv)
        {
            if (!pair.Key.StartsWith("hit_", StringComparison.OrdinalIgnoreCase))
                continue;

            if (pair.Value.Count > 0 &&
                int.TryParse(pair.Value[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int target))
            {
                TryAdd(pair.Key, target);
            }
        }

        void ScanExtraAttrs(IReadOnlyList<KeyValuePair<string, string>>? attrs)
        {
            if (attrs == null) return;
            foreach (var attr in attrs)
            {
                if (!DoubleArgKeys.Contains(attr.Key)) continue;
                string[] parts = attr.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                foreach (string part in parts)
                {
                    if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int target))
                    {
                        TryAdd(attr.Key, target);
                    }
                }
            }
        }

        foreach (Lf2Box itr in itrs) ScanExtraAttrs(itr.ExtraAttrs);
        foreach (Lf2Point pt in points) ScanExtraAttrs(pt.ExtraAttrs);

        return refs;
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
            {
                double? ex = GetNullableDouble(kv, "x");
                double? ey = GetNullableDouble(kv, "y");
                double? ew = GetNullableDouble(kv, "w");
                double? eh = GetNullableDouble(kv, "h");
                bodies.Add(new Lf2Box(
                    Kind: GetInt(kv, "kind", 0),
                    X: GetInt(kv, "x", 0),
                    Y: GetInt(kv, "y", 0),
                    W: GetInt(kv, "w", 0),
                    H: GetInt(kv, "h", 0),
                    ExtraAttrs: CollectExtraAttrs(kv, BdyCoreKeys),
                    ExactX: ex,
                    ExactY: ey,
                    ExactW: ew,
                    ExactH: eh
                ));
                break;
            }

            case "itr":
            {
                string? extra = null;
                if (kv.TryGetValue("catchingact", out var ca))
                    extra = $"catch:{string.Join('/', ca)}";
                double? ex = GetNullableDouble(kv, "x");
                double? ey = GetNullableDouble(kv, "y");
                double? ew = GetNullableDouble(kv, "w");
                double? eh = GetNullableDouble(kv, "h");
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
                    ExtraAttrs: CollectExtraAttrs(kv, ItrCoreKeys),
                    ExactX: ex,
                    ExactY: ey,
                    ExactW: ew,
                    ExactH: eh
                ));
                break;
            }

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
            {
                int? wact = GetNullableInt(kv, "weaponact");
                int? cover = GetNullableInt(kv, "cover");
                points.Add(new Lf2Point(
                    Tag: "w",
                    X: GetDouble(kv, "x", 0),
                    Y: GetDouble(kv, "y", 0),
                    Kind: GetInt(kv, "kind", 1),
                    SubValue: wact,
                    Label: wact.HasValue ? $"w:{wact}" : "w",
                    ExtraAttrs: CollectExtraAttrs(kv, WpointCoreKeys),
                    Weaponact: wact,
                    Cover: cover
                ));
                break;
            }

            case "cpoint":
            {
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
            }

            case "opoint":
            {
                int? oid = GetNullableInt(kv, "oid");
                int? action = GetNullableInt(kv, "action");
                int? facing = GetNullableInt(kv, "facing");
                points.Add(new Lf2Point(
                    Tag: "o",
                    X: GetDouble(kv, "x", 0),
                    Y: GetDouble(kv, "y", 0),
                    Kind: GetInt(kv, "kind", 1),
                    SubValue: oid,
                    Label: oid.HasValue ? $"o:{oid}" : "o",
                    ExtraAttrs: CollectExtraAttrs(kv, OpointCoreKeys),
                    Action: action,
                    Facing: facing
                ));
                break;
            }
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

    private static int GetInt(Dictionary<string, List<string>> kv, string key, int fallback)
    {
        if (!kv.TryGetValue(key, out var list) || list.Count == 0)
            return fallback;

        if (int.TryParse(list[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int intVal))
            return intVal;

        if (double.TryParse(list[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double dblVal))
            return (int)Math.Round(dblVal, MidpointRounding.AwayFromZero);

        return fallback;
    }

    private static int? GetNullableInt(Dictionary<string, List<string>> kv, string key)
    {
        if (!kv.TryGetValue(key, out var list) || list.Count == 0)
            return null;

        if (int.TryParse(list[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int intVal))
            return intVal;

        if (double.TryParse(list[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double dblVal))
            return (int)Math.Round(dblVal, MidpointRounding.AwayFromZero);

        return null;
    }

    private static double GetDouble(Dictionary<string, List<string>> kv, string key, double fallback) =>
        kv.TryGetValue(key, out var list) &&
        list.Count > 0 &&
        double.TryParse(list[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double val)
            ? val
            : fallback;

    private static double? GetNullableDouble(Dictionary<string, List<string>> kv, string key) =>
        kv.TryGetValue(key, out var list) &&
        list.Count > 0 &&
        double.TryParse(list[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double val)
            ? val
            : null;
}