using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace Lf2ModKit.Core.SpriteBgRemover;

public sealed record PixelRect(int X, int Y, int Width, int Height);

public sealed record BgRemovalParams(
    bool RemovePureBlack = true,
    int OuterBgTolerance = 0,
    bool DecontaminateEdge = true,
    int DecontaminateStrength = 100,
    int ColorMatchTolerance = 45,
    int EdgePasses = 1,
    bool IncludeDiagonalEdges = true,
    int AlphaCutThreshold = 0
);

public sealed record LocalBgRule(
    string Name,
    bool IsProtected,
    BgRemovalParams Params,
    IReadOnlyList<PixelRect> Rects
);

public sealed record BgRemovalOptions(
    int CellWidth,
    int CellHeight,
    BgRemovalParams GlobalParams,
    IReadOnlyList<LocalBgRule>? LocalRules = null
);

public sealed record BgRemovalResult(
    bool IsValid,
    string Message,
    int ImgWidth,
    int ImgHeight,
    int UsedCellWidth,
    int UsedCellHeight,
    int Columns,
    int Rows,
    byte[]? PreviewPngBytes
);

public static class SpriteBgRemoverService
{
    public static BgRemovalResult Process(string sourcePath, BgRemovalOptions opt)
    {
        if (opt.CellWidth < 0 || opt.CellHeight < 0)
            return Fail("分格寬高不可小於 0（填 0 代表整張直接處理）。");

        if ((opt.CellWidth == 0) != (opt.CellHeight == 0))
            return Fail("若要分格獨立處理，請同時填入單格寬與高；否則兩者皆填 0。");

        if (opt.CellWidth > 0 && (opt.CellWidth < 4 || opt.CellHeight < 4))
            return Fail("分格寬高最小為 4 px（填 0 代表整張直接處理）。");

        if (!ValidateParams(opt.GlobalParams, out string? paramErr))
            return Fail(paramErr!);

        if (opt.LocalRules is not null)
        {
            foreach (var rule in opt.LocalRules)
            {
                if (!ValidateParams(rule.Params, out string? ruleErr))
                    return Fail($"局部規則「{rule.Name}」參數無效：{ruleErr}");
            }
        }

        if (!File.Exists(sourcePath))
            return Fail("找不到指定的來源圖檔。");

        try
        {
            using var fs = File.OpenRead(sourcePath);
            using var srcBitmap = SKBitmap.Decode(fs);
            if (srcBitmap is null || srcBitmap.Width <= 0 || srcBitmap.Height <= 0)
                return Fail("無法解碼圖檔，請確認來源為有效的 .png 或 .bmp 檔案。");

            int imgW = srcBitmap.Width;
            int imgH = srcBitmap.Height;
            bool isTiled = opt.CellWidth > 0 && opt.CellHeight > 0;
            int cellW = isTiled ? opt.CellWidth : imgW;
            int cellH = isTiled ? opt.CellHeight : imgH;

            if (imgW < cellW || imgH < cellH)
            {
                return Fail($"圖檔尺寸 ({imgW}×{imgH}) 小於設定的分格尺寸 ({cellW}×{cellH})。",
                    imgW, imgH, cellW, cellH, 0, 0);
            }

            int cols = imgW / cellW;
            int rows = imgH / cellH;

            using var srcPixmap = srcBitmap.PeekPixels();
            if (srcPixmap is null)
                return Fail("無法讀取來源像素緩衝區。", imgW, imgH, cellW, cellH, cols, rows);

            using var dstBitmap = new SKBitmap(imgW, imgH, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            using var dstPixmap = dstBitmap.PeekPixels();
            if (dstPixmap is null)
                return Fail("無法建立輸出像素緩衝區。", imgW, imgH, cellW, cellH, cols, rows);

            var fullInfo = new SKImageInfo(imgW, imgH, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            if (!srcPixmap.ReadPixels(fullInfo, dstPixmap.GetPixels(), dstPixmap.RowBytes, 0, 0))
                return Fail("讀取來源圖片像素失敗。", imgW, imgH, cellW, cellH, cols, rows);

            IntPtr dstBasePtr = dstPixmap.GetPixels();
            int dstRowBytes = dstPixmap.RowBytes;
            int dstBpp = dstPixmap.BytesPerPixel;

            int cellPixels = cellW * cellH;
            int cellRowBytes = cellW * 4;
            int cellBytes = cellPixels * 4;

            byte[] baseCellBuf = new byte[cellBytes];
            byte[] finalCellBuf = new byte[cellBytes];
            byte[] ruleCellBuf = new byte[cellBytes];
            byte[] snapshotBuf = new byte[cellBytes];
            bool[] interiorMask = new bool[cellPixels];
            bool[] processedMask = new bool[cellPixels];
            bool[] visitedMask = new bool[cellPixels];
            int[] bfsQueue = new int[cellPixels];

            var localRules = opt.LocalRules;

            for (int row = 0; row < rows; row++)
            {
                for (int col = 0; col < cols; col++)
                {
                    int cellX = col * cellW;
                    int cellY = row * cellH;

                    for (int y = 0; y < cellH; y++)
                    {
                        IntPtr rowPtr = IntPtr.Add(dstBasePtr, (cellY + y) * dstRowBytes + cellX * dstBpp);
                        Marshal.Copy(rowPtr, baseCellBuf, y * cellRowBytes, cellRowBytes);
                    }

                    Buffer.BlockCopy(baseCellBuf, 0, finalCellBuf, 0, cellBytes);
                    ProcessCellInPlace(
                        finalCellBuf, cellW, cellH, opt.GlobalParams,
                        snapshotBuf, interiorMask, processedMask, visitedMask, bfsQueue);

                    if (localRules is not null && localRules.Count > 0)
                    {
                        foreach (var rule in localRules)
                        {
                            if (rule.Rects.Count == 0 || !RuleIntersectsCell(rule.Rects, cellX, cellY, cellW, cellH))
                                continue;

                            Buffer.BlockCopy(baseCellBuf, 0, ruleCellBuf, 0, cellBytes);
                            ProcessCellInPlace(
                                ruleCellBuf, cellW, cellH, rule.Params,
                                snapshotBuf, interiorMask, processedMask, visitedMask, bfsQueue);

                            foreach (var rect in rule.Rects)
                            {
                                int rx1 = Math.Max(0, rect.X - cellX);
                                int ry1 = Math.Max(0, rect.Y - cellY);
                                int rx2 = Math.Min(cellW, rect.X + rect.Width - cellX);
                                int ry2 = Math.Min(cellH, rect.Y + rect.Height - cellY);
                                if (rx2 <= rx1 || ry2 <= ry1) continue;

                                int copyBytes = (rx2 - rx1) * 4;
                                for (int ly = ry1; ly < ry2; ly++)
                                {
                                    int offset = (ly * cellW + rx1) * 4;
                                    Buffer.BlockCopy(ruleCellBuf, offset, finalCellBuf, offset, copyBytes);
                                }
                            }
                        }
                    }

                    for (int y = 0; y < cellH; y++)
                    {
                        IntPtr rowPtr = IntPtr.Add(dstBasePtr, (cellY + y) * dstRowBytes + cellX * dstBpp);
                        Marshal.Copy(finalCellBuf, y * cellRowBytes, rowPtr, cellRowBytes);
                    }
                }
            }

            using var outImage = SKImage.FromBitmap(dstBitmap);
            using var encoded = outImage.Encode(SKEncodedImageFormat.Png, 100);
            if (encoded is null)
                return Fail("編碼輸出 PNG 失敗。", imgW, imgH, cellW, cellH, cols, rows);

            string tileNote = isTiled
                ? $"分格 {cellW}×{cellH}（{cols}×{rows} 格）"
                : "整張直接處理";

            string remainderNote = isTiled && (imgW % cellW != 0 || imgH % cellH != 0)
                ? $"（注意：圖片無法被 {cellW}×{cellH} 整除，未涵蓋邊緣已保留原像素）"
                : string.Empty;

            int ruleCount = localRules?.Count ?? 0;
            string ruleNote = ruleCount > 0 ? $"｜已套用 {ruleCount} 條局部規則" : string.Empty;

            string msg = $"處理完成：{imgW}×{imgH} px（{tileNote}）{ruleNote}{remainderNote}";

            return new BgRemovalResult(
                true, msg, imgW, imgH, cellW, cellH, cols, rows, encoded.ToArray());
        }
        catch (Exception ex)
        {
            return Fail($"處理圖片失敗：{ex.Message}");
        }
    }

    private static bool ValidateParams(BgRemovalParams p, out string? error)
    {
        if (p.OuterBgTolerance < 0 || p.OuterBgTolerance > 30)
        {
            error = "外圍底色容差範圍需為 0～30。";
            return false;
        }
        if (p.DecontaminateStrength < 0 || p.DecontaminateStrength > 100)
        {
            error = "去暈強度範圍需為 0～100%。";
            return false;
        }
        if (p.ColorMatchTolerance < 0 || p.ColorMatchTolerance > 120)
        {
            error = "色線容許度範圍需為 0～120。";
            return false;
        }
        if (p.EdgePasses < 1 || p.EdgePasses > 4)
        {
            error = "往內層數範圍需為 1～4 px。";
            return false;
        }
        if (p.AlphaCutThreshold < 0 || p.AlphaCutThreshold > 64)
        {
            error = "極淡殘影裁切門檻範圍需為 0～64。";
            return false;
        }
        error = null;
        return true;
    }

    private static bool RuleIntersectsCell(IReadOnlyList<PixelRect> rects, int cellX, int cellY, int cellW, int cellH)
    {
        int cellR = cellX + cellW;
        int cellB = cellY + cellH;
        for (int i = 0; i < rects.Count; i++)
        {
            var r = rects[i];
            if (r.Width <= 0 || r.Height <= 0) continue;
            if (r.X < cellR && r.X + r.Width > cellX &&
                r.Y < cellB && r.Y + r.Height > cellY)
            {
                return true;
            }
        }
        return false;
    }

    private static void ProcessCellInPlace(
        byte[] buf,
        int width,
        int height,
        BgRemovalParams p,
        byte[] snapshot,
        bool[] interiorMask,
        bool[] processedMask,
        bool[] visited,
        int[] queue)
    {
        int total = width * height;

        if (p.RemovePureBlack)
            RemovePureBlack(buf, total);

        if (p.OuterBgTolerance > 0)
            RemoveOuterNoiseFloodFill(buf, width, height, p.OuterBgTolerance, visited, queue);

        if (p.DecontaminateEdge && p.DecontaminateStrength > 0)
            ApplyEdgeDecontamination(buf, width, height, p, snapshot, interiorMask, processedMask);

        if (p.AlphaCutThreshold > 0)
            ApplyAlphaCut(buf, total, p.AlphaCutThreshold);
    }

    private static void ClearPixel(byte[] buf, int off)
    {
        buf[off] = 0;
        buf[off + 1] = 0;
        buf[off + 2] = 0;
        buf[off + 3] = 0;
    }

    private static void RemovePureBlack(byte[] buf, int totalPixels)
    {
        for (int i = 0; i < totalPixels; i++)
        {
            int off = i * 4;
            if (buf[off + 3] == 0 || (buf[off] == 0 && buf[off + 1] == 0 && buf[off + 2] == 0))
                ClearPixel(buf, off);
        }
    }

    private static void RemoveOuterNoiseFloodFill(
        byte[] buf,
        int width,
        int height,
        int tolerance,
        bool[] visited,
        int[] queue)
    {
        int total = width * height;
        Array.Clear(visited, 0, total);
        int head = 0;
        int tail = 0;

        bool IsOuterBg(int off) =>
            buf[off + 3] == 0 ||
            (buf[off] <= tolerance && buf[off + 1] <= tolerance && buf[off + 2] <= tolerance);

        void TryEnqueue(int x, int y)
        {
            int idx = y * width + x;
            if (visited[idx]) return;
            if (!IsOuterBg(idx * 4)) return;
            visited[idx] = true;
            queue[tail++] = idx;
        }

        for (int x = 0; x < width; x++)
        {
            TryEnqueue(x, 0);
            if (height > 1) TryEnqueue(x, height - 1);
        }

        for (int y = 1; y < height - 1; y++)
        {
            TryEnqueue(0, y);
            if (width > 1) TryEnqueue(width - 1, y);
        }

        while (head < tail)
        {
            int cur = queue[head++];
            ClearPixel(buf, cur * 4);

            int cx = cur % width;
            int cy = cur / width;
            if (cx > 0) TryEnqueue(cx - 1, cy);
            if (cx + 1 < width) TryEnqueue(cx + 1, cy);
            if (cy > 0) TryEnqueue(cx, cy - 1);
            if (cy + 1 < height) TryEnqueue(cx, cy + 1);
        }
    }

    private static bool HasNeighborAlphaBelow(
        byte[] buf, int width, int height, int x, int y, bool includeDiagonal, int threshold)
    {
        if (x > 0 && buf[(y * width + (x - 1)) * 4 + 3] < threshold) return true;
        if (x + 1 < width && buf[(y * width + (x + 1)) * 4 + 3] < threshold) return true;
        if (y > 0 && buf[((y - 1) * width + x) * 4 + 3] < threshold) return true;
        if (y + 1 < height && buf[((y + 1) * width + x) * 4 + 3] < threshold) return true;

        if (includeDiagonal)
        {
            if (x > 0 && y > 0 && buf[((y - 1) * width + (x - 1)) * 4 + 3] < threshold) return true;
            if (x + 1 < width && y > 0 && buf[((y - 1) * width + (x + 1)) * 4 + 3] < threshold) return true;
            if (x > 0 && y + 1 < height && buf[((y + 1) * width + (x - 1)) * 4 + 3] < threshold) return true;
            if (x + 1 < width && y + 1 < height && buf[((y + 1) * width + (x + 1)) * 4 + 3] < threshold) return true;
        }

        return false;
    }

    private static void ApplyEdgeDecontamination(
        byte[] buf,
        int width,
        int height,
        BgRemovalParams p,
        byte[] snapshot,
        bool[] interiorMask,
        bool[] processedMask)
    {
        int total = width * height;
        Array.Clear(processedMask, 0, total);

        double strength = p.DecontaminateStrength / 100.0;
        double maxDistSq = p.ColorMatchTolerance * (double)p.ColorMatchTolerance;
        int passes = Math.Clamp(p.EdgePasses, 1, 4);

        for (int pass = 0; pass < passes; pass++)
        {
            Buffer.BlockCopy(buf, 0, snapshot, 0, total * 4);

            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int idx = y * width + x;
                    byte a = snapshot[idx * 4 + 3];
                    interiorMask[idx] = a == 255 &&
                        !HasNeighborAlphaBelow(snapshot, width, height, x, y, p.IncludeDiagonalEdges, 255);
                }
            }

            bool anyChanged = false;

            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int idx = y * width + x;
                    if (processedMask[idx]) continue;

                    int off = idx * 4;
                    byte a = snapshot[off + 3];
                    if (a == 0) continue;

                    if (pass == 0)
                    {
                        if (!HasNeighborAlphaBelow(snapshot, width, height, x, y, p.IncludeDiagonalEdges, 1))
                            continue;
                    }
                    else
                    {
                        if (a < 255) continue;
                        if (!HasNeighborAlphaBelow(snapshot, width, height, x, y, p.IncludeDiagonalEdges, 255))
                            continue;
                    }

                    byte r = snapshot[off];
                    byte g = snapshot[off + 1];
                    byte b = snapshot[off + 2];

                    if (!TryFindBestSolidNeighbor(
                            snapshot, interiorMask, width, height, x, y, r, g, b, maxDistSq,
                            out byte fr, out byte fg, out byte fb, out double t))
                    {
                        continue;
                    }

                    int targetA = Math.Clamp((int)Math.Round(t * a), 0, 255);
                    int finalA = Math.Clamp((int)Math.Round(a + (targetA - a) * strength), 0, 255);

                    if (finalA <= 0)
                    {
                        ClearPixel(buf, off);
                        processedMask[idx] = true;
                        anyChanged = true;
                    }
                    else if (finalA < a)
                    {
                        buf[off] = (byte)Math.Clamp((int)Math.Round(r + (fr - r) * strength), 0, 255);
                        buf[off + 1] = (byte)Math.Clamp((int)Math.Round(g + (fg - g) * strength), 0, 255);
                        buf[off + 2] = (byte)Math.Clamp((int)Math.Round(b + (fb - b) * strength), 0, 255);
                        buf[off + 3] = (byte)finalA;
                        processedMask[idx] = true;
                        anyChanged = true;
                    }
                }
            }

            if (!anyChanged)
                break;
        }
    }

    private static bool TryFindBestSolidNeighbor(
        byte[] snapshot,
        bool[] interiorMask,
        int width,
        int height,
        int x,
        int y,
        byte r,
        byte g,
        byte b,
        double maxDistSq,
        out byte bestR,
        out byte bestG,
        out byte bestB,
        out double bestT)
    {
        bestR = r;
        bestG = g;
        bestB = b;
        bestT = 1.0;

        for (int radius = 1; radius <= 2; radius++)
        {
            bool foundAny = false;
            double minDistSq = double.MaxValue;
            double matchedT = 1.0;
            byte mr = r, mg = g, mb = b;

            int minY = Math.Max(0, y - radius);
            int maxY = Math.Min(height - 1, y + radius);
            int minX = Math.Max(0, x - radius);
            int maxX = Math.Min(width - 1, x + radius);

            for (int ny = minY; ny <= maxY; ny++)
            {
                for (int nx = minX; nx <= maxX; nx++)
                {
                    int nIdx = ny * width + nx;
                    if (!interiorMask[nIdx]) continue;

                    int nOff = nIdx * 4;
                    byte fr = snapshot[nOff];
                    byte fg = snapshot[nOff + 1];
                    byte fb = snapshot[nOff + 2];

                    int dotFF = fr * fr + fg * fg + fb * fb;
                    if (dotFF == 0) continue;

                    foundAny = true;

                    double rawT = (r * fr + g * fg + b * fb) / (double)dotFF;
                    double clampedT = Math.Clamp(rawT, 0.0, 1.0);

                    double dr = r - clampedT * fr;
                    double dg = g - clampedT * fg;
                    double db = b - clampedT * fb;
                    double distSq = dr * dr + dg * dg + db * db;

                    if (distSq < minDistSq)
                    {
                        minDistSq = distSq;
                        matchedT = clampedT;
                        mr = fr;
                        mg = fg;
                        mb = fb;
                    }
                }
            }

            if (foundAny)
            {
                if (minDistSq > maxDistSq || matchedT >= 0.995)
                    return false;

                bestR = mr;
                bestG = mg;
                bestB = mb;
                bestT = matchedT;
                return true;
            }
        }

        return false;
    }

    private static void ApplyAlphaCut(byte[] buf, int totalPixels, int threshold)
    {
        for (int i = 0; i < totalPixels; i++)
        {
            int off = i * 4;
            if (buf[off + 3] > 0 && buf[off + 3] < threshold)
                ClearPixel(buf, off);
        }
    }

    private static BgRemovalResult Fail(
        string message,
        int imgW = 0,
        int imgH = 0,
        int cellW = 0,
        int cellH = 0,
        int cols = 0,
        int rows = 0) =>
        new(false, message, imgW, imgH, cellW, cellH, cols, rows, null);
}