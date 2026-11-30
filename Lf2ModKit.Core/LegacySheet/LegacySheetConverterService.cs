using System;
using System.IO;
using SkiaSharp;

namespace Lf2ModKit.Core.LegacySheet;

public sealed record SheetRepackOptions(
    int SrcCellWidth,
    int SrcCellHeight,
    int SeparatorSize,
    int Columns,
    int Rows,
    int PadLeft,
    int PadTop,
    int PadRight,
    int PadBottom,
    int OutColumns
);

public sealed record SheetRepackResult(
    bool IsValid,
    string Message,
    int SrcImgWidth,
    int SrcImgHeight,
    int OutCellWidth,
    int OutCellHeight,
    int OutImgWidth,
    int OutImgHeight,
    int OutColumns,
    int OutRows,
    byte[]? PreviewPngBytes
);

public static class LegacySheetConverterService
{
    public static bool TryGetImageSize(string sourcePath, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (!File.Exists(sourcePath))
            return false;

        try
        {
            using var fs = File.OpenRead(sourcePath);
            var info = SKBitmap.DecodeBounds(fs);
            if (info.Width <= 0 || info.Height <= 0)
                return false;

            width = info.Width;
            height = info.Height;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static SheetRepackResult Repack(string sourcePath, SheetRepackOptions opt)
    {
        if (opt.SrcCellWidth <= 0 || opt.SrcCellHeight <= 0 ||
            opt.Columns <= 0 || opt.Rows <= 0 ||
            opt.SeparatorSize < 0 ||
            opt.PadLeft < 0 || opt.PadTop < 0 || opt.PadRight < 0 || opt.PadBottom < 0 ||
            opt.OutColumns < 0)
        {
            return Fail("參數錯誤：格寬高與欄列數必須為正整數，分隔線與留白不可小於 0。");
        }

        int dstCellW = opt.PadLeft + opt.SrcCellWidth + opt.PadRight;
        int dstCellH = opt.PadTop + opt.SrcCellHeight + opt.PadBottom;
        int totalCells = opt.Columns * opt.Rows;
        int outCols = opt.OutColumns > 0 ? opt.OutColumns : opt.Columns;
        int outRows = (totalCells + outCols - 1) / outCols;
        int outImgW = outCols * dstCellW;
        int outImgH = outRows * dstCellH;

        if (!File.Exists(sourcePath))
            return Fail("找不到指定的來源圖檔。");

        try
        {
            using var fs = File.OpenRead(sourcePath);
            using var srcBitmap = SKBitmap.Decode(fs);
            if (srcBitmap is null || srcBitmap.Width <= 0 || srcBitmap.Height <= 0)
                return Fail("無法解碼圖檔，請確認來源為有效的 .png 或 .bmp 檔案。");

            int srcW = srcBitmap.Width;
            int srcH = srcBitmap.Height;
            int pitchX = opt.SrcCellWidth + opt.SeparatorSize;
            int pitchY = opt.SrcCellHeight + opt.SeparatorSize;

            // 最後一欄/列即使缺少最外緣分隔線，只要有效圖格沒被截斷仍可正常擷取
            int minReqW = (opt.Columns - 1) * pitchX + opt.SrcCellWidth;
            int minReqH = (opt.Rows - 1) * pitchY + opt.SrcCellHeight;

            if (srcW < minReqW || srcH < minReqH)
            {
                return new SheetRepackResult(
                    false,
                    $"圖檔尺寸 ({srcW}×{srcH}) 小於切格所需最小範圍 ({minReqW}×{minReqH})，請檢查單格寬高、分隔線或欄列數。",
                    srcW, srcH, dstCellW, dstCellH, outImgW, outImgH, outCols, outRows, null);
            }

            using var srcPixmap = srcBitmap.PeekPixels();
            if (srcPixmap is null)
                return Fail("無法讀取來源像素緩衝區。", srcW, srcH, dstCellW, dstCellH, outImgW, outImgH, outCols, outRows);

            using var dstBitmap = new SKBitmap(outImgW, outImgH, SKColorType.Rgba8888, SKAlphaType.Premul);
            dstBitmap.Erase(SKColors.Transparent);

            using var dstPixmap = dstBitmap.PeekPixels();
            if (dstPixmap is null)
                return Fail("無法建立輸出像素緩衝區。", srcW, srcH, dstCellW, dstCellH, outImgW, outImgH, outCols, outRows);

            var cellDstInfo = new SKImageInfo(
                opt.SrcCellWidth,
                opt.SrcCellHeight,
                dstPixmap.ColorType,
                dstPixmap.AlphaType);

            IntPtr dstBasePtr = dstPixmap.GetPixels();
            int dstRowBytes = dstPixmap.RowBytes;
            int dstBpp = dstPixmap.BytesPerPixel;

            for (int i = 0; i < totalCells; i++)
            {
                int srcCol = i % opt.Columns;
                int srcRow = i / opt.Columns;
                int srcX = srcCol * pitchX;
                int srcY = srcRow * pitchY;

                int dstCol = i % outCols;
                int dstRow = i / outCols;
                int dstX = dstCol * dstCellW + opt.PadLeft;
                int dstY = dstRow * dstCellH + opt.PadTop;

                IntPtr dstPtr = IntPtr.Add(dstBasePtr, dstY * dstRowBytes + dstX * dstBpp);
                if (!srcPixmap.ReadPixels(cellDstInfo, dstPtr, dstRowBytes, srcX, srcY))
                {
                    return Fail($"擷取第 {i} 格（來源座標 {srcX},{srcY}）時失敗。",
                        srcW, srcH, dstCellW, dstCellH, outImgW, outImgH, outCols, outRows);
                }
            }

            using var outImage = SKImage.FromBitmap(dstBitmap);
            using var encoded = outImage.Encode(SKEncodedImageFormat.Png, 100);
            if (encoded is null)
                return Fail("編碼輸出 PNG 失敗。", srcW, srcH, dstCellW, dstCellH, outImgW, outImgH, outCols, outRows);

            int fullPitchW = opt.Columns * pitchX;
            int fullPitchH = opt.Rows * pitchY;
            bool hasExtraMargin = srcW > fullPitchW || srcH > fullPitchH;
            string extraNote = hasExtraMargin
                ? $"（注意：原圖尚有未涵蓋邊緣，已切範圍 {fullPitchW}×{fullPitchH}）"
                : string.Empty;

            string msg =
                $"排版完成：{srcW}×{srcH}（{opt.Columns}×{opt.Rows}，去線 {opt.SeparatorSize}px）→ " +
                $"{outImgW}×{outImgH}（{outCols}×{outRows}，輸出單格 {dstCellW}×{dstCellH} px）{extraNote}";

            return new SheetRepackResult(
                true,
                msg,
                srcW,
                srcH,
                dstCellW,
                dstCellH,
                outImgW,
                outImgH,
                outCols,
                outRows,
                encoded.ToArray());
        }
        catch (Exception ex)
        {
            return Fail($"處理圖片失敗：{ex.Message}");
        }
    }

    private static SheetRepackResult Fail(
        string message,
        int srcW = 0,
        int srcH = 0,
        int dstCellW = 0,
        int dstCellH = 0,
        int outW = 0,
        int outH = 0,
        int outCols = 0,
        int outRows = 0) =>
        new(false, message, srcW, srcH, dstCellW, dstCellH, outW, outH, outCols, outRows, null);
}