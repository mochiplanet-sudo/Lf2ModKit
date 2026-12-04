using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Lf2ModKit.Core.Common;

namespace Lf2ModKit.Core.BgEditor;

public static class Lf2rBgParser
{
    private static readonly string[] ImageExtensions = [".png", ".bmp", ".jpg", ".jpeg", ".webp"];

    public static Lf2rBgDocument ParseFile(string filePath)
    {
        string text = File.ReadAllText(filePath, Encoding.UTF8);
        return ParseText(text);
    }

    public static Lf2rBgDocument ParseText(string text)
    {
        var doc = new Lf2rBgDocument();
        var lines = text.Replace("\r\n", "\n").Split('\n');

        bool hasExplicitUpscale = false;
        bool inLayer = false;
        var currentLayerLines = new List<string>();

        foreach (string rawLine in lines)
        {
            string line = StripComment(rawLine).Trim();
            if (string.IsNullOrEmpty(line))
                continue;

            if (!inLayer)
            {
                if (line.StartsWith("layer:", StringComparison.OrdinalIgnoreCase))
                {
                    inLayer = true;
                    currentLayerLines.Clear();
                    string afterTag = line["layer:".Length..].Trim();
                    if (!string.IsNullOrEmpty(afterTag))
                        currentLayerLines.Add(afterTag);
                    continue;
                }

                ParseHeaderLine(doc, line, ref hasExplicitUpscale);
            }
            else
            {
                if (line.Equals("layer_end", StringComparison.OrdinalIgnoreCase))
                {
                    doc.Layers.Add(ParseLayerLines(currentLayerLines));
                    inLayer = false;
                    currentLayerLines.Clear();
                    continue;
                }

                int endIdx = line.IndexOf("layer_end", StringComparison.OrdinalIgnoreCase);
                if (endIdx >= 0)
                {
                    string beforeEnd = line[..endIdx].Trim();
                    if (!string.IsNullOrEmpty(beforeEnd))
                        currentLayerLines.Add(beforeEnd);
                    doc.Layers.Add(ParseLayerLines(currentLayerLines));
                    inLayer = false;
                    currentLayerLines.Clear();
                    continue;
                }

                currentLayerLines.Add(line);
            }
        }

        if (inLayer && currentLayerLines.Count > 0)
            doc.Layers.Add(ParseLayerLines(currentLayerLines));

        if (!hasExplicitUpscale)
            doc.Upscale = 1;

        return doc;
    }

    public static string Serialize(Lf2rBgDocument doc)
    {
        var sb = new StringBuilder();
        sb.Append("name: ").AppendLine(string.IsNullOrWhiteSpace(doc.Name) ? "New_Map" : doc.Name.Trim());
        sb.Append("width: ").Append(doc.Width)
          .Append("   zboundary: ").Append(doc.ZBoundaryMin).Append(' ').Append(doc.ZBoundaryMax)
          .AppendLine();

        if (!string.IsNullOrWhiteSpace(doc.ShadowPath))
        {
            sb.Append("shadow: ").Append(doc.ShadowPath.Trim())
              .Append("  shadowsize: ").Append(doc.ShadowWidth).Append(' ').Append(doc.ShadowHeight)
              .AppendLine();
        }

        if (doc.Upscale > 1)
            sb.Append("upscale: ").Append(doc.Upscale).AppendLine();

        foreach (string extra in doc.ExtraHeaderLines)
        {
            if (!string.IsNullOrWhiteSpace(extra))
                sb.AppendLine(extra.TrimEnd());
        }

        foreach (var layer in doc.Layers)
        {
            sb.AppendLine("layer:");
            sb.Append("  ").AppendLine(string.IsNullOrWhiteSpace(layer.ImagePath) ? "_res_bg/placeholder" : layer.ImagePath.Trim());
            sb.Append("  ");

            var props = new List<string>();
            if (layer.RectColor565.HasValue)
            {
                props.Add($"rect: {layer.RectColor565.Value}");
                props.Add($"x: {layer.X}");
                props.Add($"y: {layer.Y}");
                props.Add($"width: {layer.Width}");
                if (layer.Height.HasValue)
                    props.Add($"height: {layer.Height.Value}");
            }
            else
            {
                props.Add($"transparency: {layer.Transparency ?? 0}");
                props.Add($"width: {layer.Width}");
                props.Add($"x: {layer.X}");
                props.Add($"y: {layer.Y}");
                if (layer.Height.HasValue && layer.Height.Value > 0)
                    props.Add($"height: {layer.Height.Value}");
                if (layer.Loop.HasValue && layer.Loop.Value > 0)
                    props.Add($"loop: {layer.Loop.Value}");
                if (layer.Cc.HasValue && layer.Cc.Value > 0)
                {
                    props.Add($"cc: {layer.Cc.Value}");
                    props.Add($"c1: {layer.C1 ?? 0}");
                    props.Add($"c2: {layer.C2 ?? 0}");
                }
            }

            sb.AppendLine(string.Join("  ", props));
            sb.AppendLine("layer_end");
        }

        return sb.ToString();
    }

    public static string? FindBgFileInFolder(string folderPath)
    {
        if (!Directory.Exists(folderPath))
            return null;

        string bgX3 = Path.Combine(folderPath, "bg_x3.txt");
        if (File.Exists(bgX3)) return bgX3;

        string bg = Path.Combine(folderPath, "bg.txt");
        if (File.Exists(bg)) return bg;

        return Directory.EnumerateFiles(folderPath, "*.txt", SearchOption.TopDirectoryOnly)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    public static IReadOnlyList<FolderImageAsset> ScanFolderImages(string folderPath, string? bgFilePath)
    {
        var result = new List<FolderImageAsset>();
        if (!Directory.Exists(folderPath))
            return result;

        foreach (string file in Directory.EnumerateFiles(folderPath, "*.*", SearchOption.TopDirectoryOnly)
                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            string ext = Path.GetExtension(file);
            if (!ImageExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
                continue;

            SkiaImageHelper.TryGetDimensions(file, out int w, out int h);
            string rel = ToRelativeAssetPath(file, bgFilePath ?? Path.Combine(folderPath, "bg_x3.txt"));
            result.Add(new FolderImageAsset(Path.GetFileName(file), file, rel, w, h));
        }

        return result;
    }

    public static IReadOnlyList<Lf2rBgEntry> ParseDataBackgrounds(string dataTxtPath, bool includeCommented = false)
    {
        var result = new List<Lf2rBgEntry>();
        if (!File.Exists(dataTxtPath))
            return result;

        var lines = File.ReadAllLines(dataTxtPath, Encoding.UTF8);
        bool inBgBlock = false;

        foreach (string raw in lines)
        {
            string trimmed = raw.Trim();
            if (trimmed.Equals("<background>", StringComparison.OrdinalIgnoreCase))
            {
                inBgBlock = true;
                continue;
            }

            if (trimmed.Equals("<background_end>", StringComparison.OrdinalIgnoreCase))
            {
                inBgBlock = false;
                continue;
            }

            if (!inBgBlock || string.IsNullOrWhiteSpace(trimmed))
                continue;

            bool isCommented = trimmed.StartsWith('#');
            if (isCommented && !includeCommented)
                continue;

            string content = isCommented ? trimmed.TrimStart('#').Trim() : trimmed;
            var idMatch = Regex.Match(content, @"\bid:\s*(-?\d+)", RegexOptions.IgnoreCase);
            var fileMatch = Regex.Match(content, @"\bfile:\s*(\S+)", RegexOptions.IgnoreCase);
            if (idMatch.Success && fileMatch.Success &&
                int.TryParse(idMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
            {
                result.Add(new Lf2rBgEntry(id, fileMatch.Groups[1].Value, isCommented));
            }
        }

        return result;
    }

    public static string? ResolveAppRoot(string? bgFilePath, string? explicitAppRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitAppRoot) && Directory.Exists(explicitAppRoot))
            return explicitAppRoot;

        if (string.IsNullOrWhiteSpace(bgFilePath))
            return null;

        string? dir = File.Exists(bgFilePath) ? Path.GetDirectoryName(bgFilePath) : bgFilePath;
        while (!string.IsNullOrEmpty(dir))
        {
            if (Directory.Exists(Path.Combine(dir, "_res_bg")) ||
                File.Exists(Path.Combine(dir, "_data.txt")))
            {
                return dir;
            }

            dir = Directory.GetParent(dir)?.FullName;
        }

        return File.Exists(bgFilePath) ? Path.GetDirectoryName(bgFilePath) : null;
    }

    public static string? ResolveAssetImagePath(string assetPath, string? bgFilePath, string? explicitAppRoot = null)
    {
        if (string.IsNullOrWhiteSpace(assetPath))
            return null;

        string normalized = assetPath.Trim()
            .Replace('/', Path.DirectorySeparatorChar)
            .Replace('\\', Path.DirectorySeparatorChar);

        var roots = new List<string>();
        string? detectedRoot = ResolveAppRoot(bgFilePath, explicitAppRoot);
        if (!string.IsNullOrWhiteSpace(detectedRoot))
            roots.Add(detectedRoot);

        if (!string.IsNullOrWhiteSpace(bgFilePath))
        {
            string? bgDir = Path.GetDirectoryName(bgFilePath);
            if (!string.IsNullOrWhiteSpace(bgDir))
            {
                if (!roots.Contains(bgDir, StringComparer.OrdinalIgnoreCase))
                    roots.Add(bgDir);

                string fileNameOnly = Path.GetFileName(normalized);
                string? sameFolderMatch = FindWithExtensions(Path.Combine(bgDir, fileNameOnly));
                if (sameFolderMatch != null)
                    return sameFolderMatch;
            }
        }

        if (Path.IsPathRooted(normalized))
        {
            string? found = FindWithExtensions(normalized);
            if (found != null) return found;
        }

        foreach (string root in roots)
        {
            string combined = Path.Combine(root, normalized);
            string? found = FindWithExtensions(combined);
            if (found != null) return found;
        }

        return null;
    }

    public static string ToRelativeAssetPath(string fullImagePath, string? bgFilePath, string? explicitAppRoot = null)
    {
        string? root = ResolveAppRoot(bgFilePath, explicitAppRoot);
        string resultPath = fullImagePath;

        if (!string.IsNullOrWhiteSpace(root))
        {
            string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string fullTarget = Path.GetFullPath(fullImagePath);
            if (fullTarget.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                resultPath = fullTarget[fullRoot.Length..];
        }
        else if (!string.IsNullOrWhiteSpace(bgFilePath))
        {
            string? mapDir = Path.GetDirectoryName(bgFilePath);
            if (!string.IsNullOrEmpty(mapDir))
            {
                string folderName = new DirectoryInfo(mapDir).Name;
                resultPath = $"_res_bg/{folderName}/{Path.GetFileName(fullImagePath)}";
            }
        }

        string ext = Path.GetExtension(resultPath);
        if (!string.IsNullOrEmpty(ext))
            resultPath = resultPath[..^ext.Length];

        return resultPath.Replace('\\', '/');
    }

    public static (byte R, byte G, byte B) DecodeRgb565(int value)
    {
        int clamped = Math.Clamp(value, 0, 65535);
        int r5 = (clamped >> 11) & 0x1F;
        int g6 = (clamped >> 5) & 0x3F;
        int b5 = clamped & 0x1F;

        byte r = (byte)Math.Round(r5 * 255.0 / 31.0);
        byte g = (byte)Math.Round(g6 * 255.0 / 63.0);
        byte b = (byte)Math.Round(b5 * 255.0 / 31.0);
        return (r, g, b);
    }

    public static int EncodeRgb565(byte r, byte g, byte b)
    {
        int r5 = (int)Math.Round(r * 31.0 / 255.0) & 0x1F;
        int g6 = (int)Math.Round(g * 63.0 / 255.0) & 0x3F;
        int b5 = (int)Math.Round(b * 31.0 / 255.0) & 0x1F;
        return (r5 << 11) | (g6 << 5) | b5;
    }

    public static bool TryParseHexRgb(string hex, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        if (string.IsNullOrWhiteSpace(hex))
            return false;

        string clean = hex.Trim().TrimStart('#');
        if (clean.Length != 6)
            return false;

        return byte.TryParse(clean[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r)
            && byte.TryParse(clean[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g)
            && byte.TryParse(clean[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b);
    }

    private static string? FindWithExtensions(string basePath)
    {
        if (Path.HasExtension(basePath) && File.Exists(basePath))
            return basePath;

        foreach (string ext in ImageExtensions)
        {
            string p = basePath + ext;
            if (File.Exists(p))
                return p;
        }

        return File.Exists(basePath) ? basePath : null;
    }

    private static void ParseHeaderLine(Lf2rBgDocument doc, string line, ref bool hasExplicitUpscale)
    {
        var tokens = Tokenize(line);
        bool matchedAny = false;

        for (int i = 0; i < tokens.Count; i++)
        {
            string key = tokens[i].ToLowerInvariant();
            switch (key)
            {
                case "name:":
                    if (i + 1 < tokens.Count) { doc.Name = tokens[++i]; matchedAny = true; }
                    break;
                case "width:":
                    if (i + 1 < tokens.Count && TryParseInt(tokens[i + 1], out int w)) { doc.Width = w; i++; matchedAny = true; }
                    break;
                case "zboundary:":
                    if (i + 2 < tokens.Count && TryParseInt(tokens[i + 1], out int z1) && TryParseInt(tokens[i + 2], out int z2))
                    {
                        doc.ZBoundaryMin = z1;
                        doc.ZBoundaryMax = z2;
                        i += 2;
                        matchedAny = true;
                    }
                    break;
                case "shadow:":
                    if (i + 1 < tokens.Count) { doc.ShadowPath = tokens[++i]; matchedAny = true; }
                    break;
                case "shadowsize:":
                    if (i + 2 < tokens.Count && TryParseInt(tokens[i + 1], out int sw) && TryParseInt(tokens[i + 2], out int sh))
                    {
                        doc.ShadowWidth = sw;
                        doc.ShadowHeight = sh;
                        i += 2;
                        matchedAny = true;
                    }
                    break;
                case "upscale:":
                    if (i + 1 < tokens.Count && TryParseInt(tokens[i + 1], out int up) && up > 0)
                    {
                        doc.Upscale = up;
                        hasExplicitUpscale = true;
                        i++;
                        matchedAny = true;
                    }
                    break;
            }
        }

        if (!matchedAny)
            doc.ExtraHeaderLines.Add(line);
    }

    private static Lf2rBgLayer ParseLayerLines(List<string> lines)
    {
        var layer = new Lf2rBgLayer { IsLocked = true };
        var tokens = new List<string>();
        foreach (string line in lines)
            tokens.AddRange(Tokenize(line));

        int startIdx = 0;
        if (tokens.Count > 0 && !tokens[0].EndsWith(':'))
        {
            layer.ImagePath = tokens[0];
            startIdx = 1;
        }

        layer.Transparency = null;

        for (int i = startIdx; i < tokens.Count; i++)
        {
            string key = tokens[i].ToLowerInvariant();
            switch (key)
            {
                case "transparency:":
                    if (i + 1 < tokens.Count && TryParseInt(tokens[i + 1], out int tr)) { layer.Transparency = tr; i++; }
                    break;
                case "width:":
                    if (i + 1 < tokens.Count && TryParseInt(tokens[i + 1], out int w)) { layer.Width = w; i++; }
                    break;
                case "height:":
                    if (i + 1 < tokens.Count && TryParseInt(tokens[i + 1], out int h)) { layer.Height = h; i++; }
                    break;
                case "x:":
                    if (i + 1 < tokens.Count && TryParseInt(tokens[i + 1], out int x)) { layer.X = x; i++; }
                    break;
                case "y:":
                    if (i + 1 < tokens.Count && TryParseInt(tokens[i + 1], out int y)) { layer.Y = y; i++; }
                    break;
                case "loop:":
                    if (i + 1 < tokens.Count && TryParseInt(tokens[i + 1], out int loop)) { layer.Loop = loop; i++; }
                    break;
                case "rect:":
                    if (i + 1 < tokens.Count && TryParseInt(tokens[i + 1], out int rect)) { layer.RectColor565 = rect; i++; }
                    break;
                case "cc:":
                    if (i + 1 < tokens.Count && TryParseInt(tokens[i + 1], out int cc)) { layer.Cc = cc; i++; }
                    break;
                case "c1:":
                    if (i + 1 < tokens.Count && TryParseInt(tokens[i + 1], out int c1)) { layer.C1 = c1; i++; }
                    break;
                case "c2:":
                    if (i + 1 < tokens.Count && TryParseInt(tokens[i + 1], out int c2)) { layer.C2 = c2; i++; }
                    break;
            }
        }

        if (!layer.RectColor565.HasValue && !layer.Transparency.HasValue)
            layer.Transparency = 0;

        return layer;
    }

    private static List<string> Tokenize(string line)
    {
        var list = new List<string>();
        foreach (string part in line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
            list.Add(part);
        return list;
    }

    private static string StripComment(string line)
    {
        int idx = line.IndexOf('#');
        return idx >= 0 ? line[..idx] : line;
    }

    private static bool TryParseInt(string s, out int val)
        => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out val);
}