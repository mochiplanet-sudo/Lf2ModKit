using System.Globalization;
using System.IO;
using System.Text;
using SkiaSharp;

namespace Lf2ModKit.Core.Lf2r;

public sealed record AtlasBuildOptions(
    string DataPrefix,      // 例如 "mahoro-r" 或 "mahoro_ball3-r"
    string ImageFileName,   // 例如 "mahoro-r_ball6.png"
    int StartIndex,
    int CellWidth,          // HD 單格寬 (例如 540, 810)
    int CellHeight,         // HD 單格高 (例如 540)
    int Columns,            // 橫向幾格 (對應 .txt 的 row)
    int Rows,               // 直向幾排 (對應 .txt 的 col)
    bool SubtractOnePixel = true
);

public sealed record AtlasValidationResult(bool IsValid, string Message, int ImageWidth, int ImageHeight);

public static class Lf2rAtlasService
{
    public static AtlasValidationResult ValidateAgainstPng(string pngPath, AtlasBuildOptions opt)
    {
        if (!File.Exists(pngPath))
            return new(false, "找不到指定的圖檔。", 0, 0);

        if (opt.CellWidth <= 0 || opt.CellHeight <= 0 || opt.Columns <= 0 || opt.Rows <= 0)
            return new(false, "單格尺寸與行列數必須大於 0。", 0, 0);

        using var stream = File.OpenRead(pngPath);
        using var codec = SKCodec.Create(stream);
        if (codec is null)
            return new(false, "無法解析這張圖片的格式。", 0, 0);

        int imgWidth = codec.Info.Width;
        int imgHeight = codec.Info.Height;

        int requiredW = opt.Columns * opt.CellWidth;
        int requiredH = opt.Rows * opt.CellHeight;

        // 檢查最後一格切框是否超出圖片實際邊界
        int frameW = opt.SubtractOnePixel ? opt.CellWidth - 1 : opt.CellWidth;
        int frameH = opt.SubtractOnePixel ? opt.CellHeight - 1 : opt.CellHeight;
        int maxX = (opt.Columns - 1) * opt.CellWidth + frameW;
        int maxY = (opt.Rows - 1) * opt.CellHeight + frameH;

        if (maxX > imgWidth || maxY > imgHeight)
        {
            return new(
                false,
                $"切圖超出邊界！設定需要 {requiredW}×{requiredH}（最後一格到 {maxX}×{maxY}），但圖片實際只有 {imgWidth}×{imgHeight}，進遊戲會卡載入。",
                imgWidth,
                imgHeight
            );
        }

        if (opt.CellWidth % 3 != 0 || opt.CellHeight % 3 != 0)
        {
            return new(
                true,
                $"圖片尺寸通過（{imgWidth}×{imgHeight}），但單格寬高不是 3 的倍數，.txt 換算會有誤差。",
                imgWidth,
                imgHeight
            );
        }

        return new(true, $"檢查通過（實際圖片 {imgWidth}×{imgHeight}）。", imgWidth, imgHeight);
    }

    public static string BuildJson(AtlasBuildOptions opt)
    {
        string imgBase = Path.GetFileNameWithoutExtension(opt.ImageFileName);
        int w = opt.SubtractOnePixel ? opt.CellWidth - 1 : opt.CellWidth;
        int h = opt.SubtractOnePixel ? opt.CellHeight - 1 : opt.CellHeight;
        int total = opt.Columns * opt.Rows;

        var sb = new StringBuilder();
        sb.AppendLine("{\"frames\": {");

        int i = 0;
        for (int r = 0; r < opt.Rows; r++)
        {
            for (int c = 0; c < opt.Columns; c++)
            {
                int index = opt.StartIndex + i;
                int x = c * opt.CellWidth;
                int y = r * opt.CellHeight;
                bool isLast = (i == total - 1);

                sb.AppendLine($"\"{opt.DataPrefix}-{imgBase}-{index}.png\":");
                sb.AppendLine("{");
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"  \"frame\": {{\"x\":{x},\"y\":{y},\"w\":{w},\"h\":{h}}},"));
                sb.AppendLine("  \"rotated\": false,");
                sb.AppendLine("  \"trimmed\": false,");
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"  \"spriteSourceSize\": {{\"x\":0,\"y\":0,\"w\":{w},\"h\":{h}}},"));
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"  \"sourceSize\": {{\"w\":{w},\"h\":{h}}}"));
                sb.AppendLine(isLast ? "}}," : "},");

                i++;
            }
        }

        sb.AppendLine("\"meta\": {");
        sb.AppendLine("  \"app\": \"LF2 remaster\",");
        sb.AppendLine("  \"version\": \".1\",");
        sb.AppendLine($"  \"image\": \"{opt.ImageFileName}\",");
        sb.AppendLine("  \"format\": \"RGBA8888\",");
        sb.AppendLine("  \"size\": {\"w\":1,\"h\":1},");
        sb.AppendLine("  \"scale\": \"1\"");
        sb.AppendLine("}");
        sb.Append('}');
        return sb.ToString();
    }

    public static string BuildTxtLine(AtlasBuildOptions opt)
    {
        string imgBase = Path.GetFileNameWithoutExtension(opt.ImageFileName);
        int endIndex = opt.StartIndex + (opt.Columns * opt.Rows) - 1;
        int txtW = opt.CellWidth / 3;
        int txtH = opt.CellHeight / 3;
        return $"file({opt.StartIndex}-{endIndex}) sys/{imgBase} w {txtW} h {txtH} row {opt.Columns} col {opt.Rows}";
    }
}