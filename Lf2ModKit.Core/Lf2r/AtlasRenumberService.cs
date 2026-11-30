using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Lf2ModKit.Core.Lf2r;

public sealed record AtlasBox(int X, int Y, int W, int H);
public sealed record AtlasSize(int W, int H);

public sealed record ParsedAtlasFrame(
    string OriginalKey,
    int? OriginalIndex,
    AtlasBox Frame,
    bool Rotated,
    bool Trimmed,
    AtlasBox SpriteSourceSize,
    AtlasSize SourceSize
);

public sealed record ParsedAtlasInfo(
    bool IsValid,
    string Message,
    string DataPrefix,
    string ImageFileName,
    int StartIndex,
    int CellWidth,
    int CellHeight,
    int Columns,
    int Rows,
    IReadOnlyList<ParsedAtlasFrame> Frames
);

public static class AtlasRenumberService
{
    public static ParsedAtlasInfo Parse(string jsonText)
    {
        if (string.IsNullOrWhiteSpace(jsonText))
            return Empty("請貼上或拖入 .json 內容。");

        try
        {
            using var doc = JsonDocument.Parse(jsonText);
            var root = doc.RootElement;

            if (!root.TryGetProperty("frames", out var framesEl) || framesEl.ValueKind != JsonValueKind.Object)
                return Empty("找不到 \"frames\" 物件。");

            string imageFileName = "sheet.png";
            if (root.TryGetProperty("meta", out var metaEl) &&
                metaEl.ValueKind == JsonValueKind.Object &&
                metaEl.TryGetProperty("image", out var imgEl) &&
                imgEl.ValueKind == JsonValueKind.String)
            {
                imageFileName = imgEl.GetString() ?? "sheet.png";
            }

            string imgBase = Path.GetFileNameWithoutExtension(imageFileName);
            var frames = new List<ParsedAtlasFrame>();

            foreach (var prop in framesEl.EnumerateObject())
            {
                var val = prop.Value;
                if (val.ValueKind != JsonValueKind.Object) continue;

                var frameBox = ReadBox(val, "frame", new AtlasBox(0, 0, 269, 269));
                var ssBox = ReadBox(val, "spriteSourceSize", new AtlasBox(0, 0, frameBox.W, frameBox.H));
                var srcSize = ReadSize(val, "sourceSize", new AtlasSize(frameBox.W, frameBox.H));
                bool rotated = val.TryGetProperty("rotated", out var rotEl) && rotEl.ValueKind == JsonValueKind.True;
                bool trimmed = val.TryGetProperty("trimmed", out var trmEl) && trmEl.ValueKind == JsonValueKind.True;
                int? parsedIdx = TryExtractIndex(prop.Name);

                frames.Add(new ParsedAtlasFrame(prop.Name, parsedIdx, frameBox, rotated, trimmed, ssBox, srcSize));
            }

            if (frames.Count == 0)
                return Empty("\"frames\" 裡面沒有任何影格資料。");

            string dataPrefix = InferDataPrefix(frames[0].OriginalKey, imgBase);
            int startIndex = frames[0].OriginalIndex ?? 0;

            var distinctX = frames.Select(f => f.Frame.X).Distinct().OrderBy(x => x).ToList();
            var distinctY = frames.Select(f => f.Frame.Y).Distinct().OrderBy(y => y).ToList();

            int cols = Math.Max(1, distinctX.Count);
            int rows = Math.Max(1, distinctY.Count);

            int cellW = distinctX.Count >= 2
                ? distinctX[1] - distinctX[0]
                : InferCellSpan(frames[0].Frame.W);

            int cellH = distinctY.Count >= 2
                ? distinctY[1] - distinctY[0]
                : InferCellSpan(frames[0].Frame.H);

            string summary = $"已解析 {frames.Count} 格（原編號 {startIndex}～{startIndex + frames.Count - 1}，推斷 {cols}×{rows}、單格約 {cellW}×{cellH} px）。";

            return new ParsedAtlasInfo(
                true,
                summary,
                dataPrefix,
                imageFileName,
                startIndex,
                cellW,
                cellH,
                cols,
                rows,
                frames
            );
        }
        catch (JsonException ex)
        {
            return Empty($"JSON 格式錯誤：{ex.Message}");
        }
    }

    public static string BuildPreservedJson(
        ParsedAtlasInfo parsed,
        string dataPrefix,
        string imageFileName,
        int newStartIndex,
        int keepCount)
    {
        string imgBase = Path.GetFileNameWithoutExtension(imageFileName);
        int count = Math.Clamp(keepCount, 1, parsed.Frames.Count);

        var sb = new StringBuilder();
        sb.AppendLine("{\"frames\": {");

        for (int i = 0; i < count; i++)
        {
            var f = parsed.Frames[i];
            int index = newStartIndex + i;
            bool isLast = (i == count - 1);

            sb.AppendLine($"\"{dataPrefix}-{imgBase}-{index}.png\":");
            sb.AppendLine("{");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"  \"frame\": {{\"x\":{f.Frame.X},\"y\":{f.Frame.Y},\"w\":{f.Frame.W},\"h\":{f.Frame.H}}},"));
            sb.AppendLine($"  \"rotated\": {(f.Rotated ? "true" : "false")},");
            sb.AppendLine($"  \"trimmed\": {(f.Trimmed ? "true" : "false")},");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"  \"spriteSourceSize\": {{\"x\":{f.SpriteSourceSize.X},\"y\":{f.SpriteSourceSize.Y},\"w\":{f.SpriteSourceSize.W},\"h\":{f.SpriteSourceSize.H}}},"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"  \"sourceSize\": {{\"w\":{f.SourceSize.W},\"h\":{f.SourceSize.H}}}"));
            sb.AppendLine(isLast ? "}}," : "},");
        }

        sb.AppendLine("\"meta\": {");
        sb.AppendLine("  \"app\": \"LF2 remaster\",");
        sb.AppendLine("  \"version\": \".1\",");
        sb.AppendLine($"  \"image\": \"{imageFileName}\",");
        sb.AppendLine("  \"format\": \"RGBA8888\",");
        sb.AppendLine("  \"size\": {\"w\":1,\"h\":1},");
        sb.AppendLine("  \"scale\": \"1\"");
        sb.AppendLine("}");
        sb.Append('}');
        return sb.ToString();
    }

    private static ParsedAtlasInfo Empty(string msg) =>
        new(false, msg, "char-r", "sheet.png", 0, 270, 270, 1, 1, Array.Empty<ParsedAtlasFrame>());

    private static int InferCellSpan(int rawSize) => (rawSize + 1) % 3 == 0 ? rawSize + 1 : rawSize;

    private static int? TryExtractIndex(string key)
    {
        string noExt = key.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? key[..^4] : key;
        int lastDash = noExt.LastIndexOf('-');
        if (lastDash < 0 || lastDash == noExt.Length - 1) return null;
        return int.TryParse(noExt[(lastDash + 1)..], out int num) ? num : null;
    }

    private static string InferDataPrefix(string firstKey, string imgBase)
    {
        string noExt = firstKey.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? firstKey[..^4] : firstKey;
        int lastDash = noExt.LastIndexOf('-');
        string withoutIndex = lastDash > 0 ? noExt[..lastDash] : noExt;

        string suffix = "-" + imgBase;
        if (withoutIndex.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && withoutIndex.Length > suffix.Length)
            return withoutIndex[..^suffix.Length];

        int prevDash = withoutIndex.LastIndexOf('-');
        return prevDash > 0 ? withoutIndex[..prevDash] : withoutIndex;
    }

    private static AtlasBox ReadBox(JsonElement parent, string name, AtlasBox fallback)
    {
        if (!parent.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Object)
            return fallback;

        int x = el.TryGetProperty("x", out var xe) && xe.TryGetInt32(out int xv) ? xv : fallback.X;
        int y = el.TryGetProperty("y", out var ye) && ye.TryGetInt32(out int yv) ? yv : fallback.Y;
        int w = el.TryGetProperty("w", out var we) && we.TryGetInt32(out int wv) ? wv : fallback.W;
        int h = el.TryGetProperty("h", out var he) && he.TryGetInt32(out int hv) ? hv : fallback.H;
        return new AtlasBox(x, y, w, h);
    }

    private static AtlasSize ReadSize(JsonElement parent, string name, AtlasSize fallback)
    {
        if (!parent.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Object)
            return fallback;

        int w = el.TryGetProperty("w", out var we) && we.TryGetInt32(out int wv) ? wv : fallback.W;
        int h = el.TryGetProperty("h", out var he) && he.TryGetInt32(out int hv) ? hv : fallback.H;
        return new AtlasSize(w, h);
    }
}