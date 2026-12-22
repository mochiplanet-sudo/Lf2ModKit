using System;
using System.IO;
using System.Text;

namespace Lf2ModKit.Core.Common;

public sealed record Lf2DatReadResult(string Content, bool WasEncrypted);

public static class Lf2DatReader
{
    private const int HeaderSkipBytes = 123;
    private const string ClassicKey = "odBearBecauseHeIsVeryGoodSiuHungIsAGo";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Encoding Big5Encoding;

    static Lf2DatReader()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Big5Encoding = Encoding.GetEncoding(950);
    }

    public static Lf2DatReadResult ReadDataFile(string filePath)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException($"找不到檔案：{filePath}", filePath);

        byte[] raw = File.ReadAllBytes(filePath);
        if (raw.Length == 0)
            return new Lf2DatReadResult(string.Empty, WasEncrypted: false);

        // 1. 先試著以明文解碼（涵蓋 .txt 以及未加密直接改副檔名的 .dat）
        string plainCandidate = DecodeTextWithFallback(raw);
        if (LooksLikeLf2DataText(plainCandidate))
        {
            return new Lf2DatReadResult(plainCandidate, WasEncrypted: false);
        }

        // 2. 若未含明文標籤，嘗試經典 LF2 .dat 解密（跳過前 123 bytes + 減去 37 字元金鑰）
        if (raw.Length <= HeaderSkipBytes)
        {
            throw new InvalidDataException("檔案長度不足 123 bytes，且未包含有效的 LF2 明文標籤。");
        }

        byte[] decrypted = new byte[raw.Length - HeaderSkipBytes];
        for (int i = 0; i < decrypted.Length; i++)
        {
            int keyByte = ClassicKey[i % ClassicKey.Length];
            decrypted[i] = (byte)((raw[i + HeaderSkipBytes] - keyByte) & 0xFF);
        }

        string decryptedText = DecodeTextWithFallback(decrypted);
        if (!LooksLikeLf2DataText(decryptedText))
        {
            throw new InvalidDataException(
                "解密後仍找不到有效的 LF2 標籤（<bmp_begin> / <frame>），此 .dat 可能使用了改檔作者自訂金鑰，無法直接解密。");
        }

        return new Lf2DatReadResult(decryptedText, WasEncrypted: true);
    }

    private static string DecodeTextWithFallback(byte[] bytes)
    {
        int offset = 0;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            offset = 3;
        }

        try
        {
            return StrictUtf8.GetString(bytes, offset, bytes.Length - offset);
        }
        catch (DecoderFallbackException)
        {
            return Big5Encoding.GetString(bytes, offset, bytes.Length - offset);
        }
    }

    private static bool LooksLikeLf2DataText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        return text.Contains("<bmp_begin>", StringComparison.OrdinalIgnoreCase)
            || text.Contains("<frame>", StringComparison.OrdinalIgnoreCase)
            || text.Contains("<bmp", StringComparison.OrdinalIgnoreCase)
            || text.Contains("<f ", StringComparison.OrdinalIgnoreCase)
            || text.Contains("<object>", StringComparison.OrdinalIgnoreCase)
            || text.Contains("<background>", StringComparison.OrdinalIgnoreCase)
            || text.Contains("<stage>", StringComparison.OrdinalIgnoreCase)
            || text.Contains("file(", StringComparison.OrdinalIgnoreCase);
    }
}