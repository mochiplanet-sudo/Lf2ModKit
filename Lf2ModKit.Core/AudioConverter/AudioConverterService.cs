using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lf2ModKit.Core.AudioConverter;

public enum AudioVolumeMode
{
    CeilingProtection,
    PeakNormalize,
    UniformGain,
    KeepOriginal
}

public enum AudioFileStatus
{
    Pending,
    ReadyExists,
    UnsupportedPcm,
    Error
}

public sealed record WavInspectionResult(
    string SourcePath,
    string FileName,
    string DefaultOutputPath,
    bool OutputAlreadyExists,
    bool IsValidWav,
    bool IsPcmAnalyzed,
    int SampleRate,
    int Channels,
    int BitsPerSample,
    double DurationSeconds,
    double MaxPeakDb,
    int LeadingSilenceMs,
    string FormatNote,
    AudioFileStatus Status
);

public sealed record AudioConvertOptions
{
    public int TargetSampleRate { get; init; } = 44100;
    public int BitrateKbps { get; init; } = 192;
    public AudioVolumeMode VolumeMode { get; init; } = AudioVolumeMode.KeepOriginal;
    public double TargetPeakDb { get; init; } = -1.0;
    public double UniformGainDb { get; init; } = 0.0;
    public bool TrimLeadingSilence { get; init; } = false;
    public bool MoveOriginalToDone { get; init; } = false;
    public string? OverrideOutputDirectory { get; init; }
}

public sealed record AudioConverterSettings
{
    public string? CustomFfmpegPath { get; init; }
    public int TargetSampleRate { get; init; } = 44100;
    public int BitrateKbps { get; init; } = 192;
    public AudioVolumeMode VolumeMode { get; init; } = AudioVolumeMode.KeepOriginal;
    public double TargetPeakDb { get; init; } = -1.0;
    public double UniformGainDb { get; init; } = 0.0;
    public bool TrimLeadingSilence { get; init; } = false;
    public bool MoveOriginalToDone { get; init; } = false;
}

public sealed record AudioConvertFileResult(
    string SourcePath,
    string OutputPath,
    bool Success,
    string Message,
    string? ArchivedOriginalPath = null
);

public static class AudioConverterService
{
    private const double SilenceThresholdLinear = 0.001; // -60 dB
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string GetAppDataDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lf2ModKit");

    public static string GetSettingsFilePath() =>
        Path.Combine(GetAppDataDirectory(), "audio_converter.json");

    public static string GetDefaultToolsDirectory() =>
        Path.Combine(GetAppDataDirectory(), "tools");

    public static AudioConverterSettings LoadSettings()
    {
        string path = GetSettingsFilePath();
        if (!File.Exists(path))
            return new AudioConverterSettings();

        try
        {
            string json = File.ReadAllText(path, Utf8NoBom);
            return JsonSerializer.Deserialize<AudioConverterSettings>(json, JsonOptions)
                ?? new AudioConverterSettings();
        }
        catch
        {
            return new AudioConverterSettings();
        }
    }

    public static void SaveSettings(AudioConverterSettings settings)
    {
        string path = GetSettingsFilePath();
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string json = JsonSerializer.Serialize(settings, JsonOptions);
        File.WriteAllText(path, json, Utf8NoBom);
    }

    public static string? ResolveFfmpegPath(string? customPath = null)
    {
        if (!string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath))
            return Path.GetFullPath(customPath);

        string[] candidates =
        [
            Path.Combine(GetDefaultToolsDirectory(), "ffmpeg.exe"),
            Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe"),
            Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg.exe")
        ];

        foreach (string c in candidates)
        {
            if (File.Exists(c))
                return Path.GetFullPath(c);
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string dir = rawDir.Trim().Trim('"');
                if (string.IsNullOrEmpty(dir))
                    continue;

                string exePath = Path.Combine(dir, "ffmpeg.exe");
                if (File.Exists(exePath))
                    return exePath;

                string unixPath = Path.Combine(dir, "ffmpeg");
                if (File.Exists(unixPath))
                    return unixPath;
            }
        }

        return null;
    }

    public static string ResolveOutputPath(string sourceWavPath, string? overrideOutputDirectory = null)
    {
        string fullSource = Path.GetFullPath(sourceWavPath);
        string mp3Name = Path.GetFileNameWithoutExtension(fullSource) + ".mp3";

        if (!string.IsNullOrWhiteSpace(overrideOutputDirectory))
        {
            return Path.Combine(Path.GetFullPath(overrideOutputDirectory), mp3Name);
        }

        string? rawTodoDir = FindAncestorDirectory(fullSource, "_raw_todo");
        if (rawTodoDir != null)
        {
            string packageDir = Directory.GetParent(rawTodoDir)?.FullName ?? rawTodoDir;
            string rel = Path.GetRelativePath(rawTodoDir, fullSource);

            if (rel.StartsWith("mp3" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                rel.StartsWith("mp3/", StringComparison.OrdinalIgnoreCase))
            {
                return Path.Combine(packageDir, "app", Path.ChangeExtension(rel, ".mp3"));
            }

            return Path.Combine(packageDir, "app", "mp3", mp3Name);
        }

        return Path.ChangeExtension(fullSource, ".mp3");
    }

    public static WavInspectionResult InspectWavFile(string sourcePath, string? overrideOutputDirectory = null)
    {
        string fullPath = Path.GetFullPath(sourcePath);
        string fileName = Path.GetFileName(fullPath);
        string outputPath = ResolveOutputPath(fullPath, overrideOutputDirectory);
        bool outputExists = File.Exists(outputPath);

        if (!File.Exists(fullPath))
        {
            return new WavInspectionResult(
                fullPath, fileName, outputPath, outputExists,
                IsValidWav: false, IsPcmAnalyzed: false,
                0, 0, 0, 0, -120, 0,
                "檔案不存在", AudioFileStatus.Error);
        }

        try
        {
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var br = new BinaryReader(fs, Encoding.ASCII, leaveOpen: true);

            if (fs.Length < 44)
            {
                return InvalidWav(fullPath, fileName, outputPath, outputExists, "檔案過小，非有效 WAV");
            }

            string riff = new(br.ReadChars(4));
            _ = br.ReadUInt32();
            string wave = new(br.ReadChars(4));

            if (!string.Equals(riff, "RIFF", StringComparison.Ordinal) ||
                !string.Equals(wave, "WAVE", StringComparison.Ordinal))
            {
                return InvalidWav(fullPath, fileName, outputPath, outputExists, "檔頭非 RIFF/WAVE");
            }

            bool hasFmt = false;
            ushort audioFormat = 0;
            ushort effectiveFormat = 0;
            ushort channels = 0;
            int sampleRate = 0;
            uint byteRate = 0;
            ushort blockAlign = 0;
            ushort bitsPerSample = 0;

            long dataOffset = -1;
            uint dataSize = 0;

            while (fs.Position + 8 <= fs.Length)
            {
                string chunkId = new(br.ReadChars(4));
                uint chunkSize = br.ReadUInt32();
                long chunkDataStart = fs.Position;
                long remaining = fs.Length - chunkDataStart;

                if (chunkSize > remaining)
                    chunkSize = (uint)remaining;

                if (string.Equals(chunkId, "fmt ", StringComparison.Ordinal) && chunkSize >= 16)
                {
                    hasFmt = true;
                    audioFormat = br.ReadUInt16();
                    channels = br.ReadUInt16();
                    sampleRate = br.ReadInt32();
                    byteRate = br.ReadUInt32();
                    blockAlign = br.ReadUInt16();
                    bitsPerSample = br.ReadUInt16();
                    effectiveFormat = audioFormat;

                    if (audioFormat == 0xFFFE && chunkSize >= 40)
                    {
                        _ = br.ReadUInt16(); // cbSize
                        _ = br.ReadUInt16(); // validBitsPerSample
                        _ = br.ReadUInt32(); // channelMask
                        byte[] subFormatGuid = br.ReadBytes(16);
                        if (subFormatGuid.Length == 16)
                        {
                            effectiveFormat = BinaryPrimitives.ReadUInt16LittleEndian(subFormatGuid);
                        }
                    }
                }
                else if (string.Equals(chunkId, "data", StringComparison.Ordinal))
                {
                    dataOffset = chunkDataStart;
                    dataSize = chunkSize;
                }

                long nextPos = chunkDataStart + chunkSize + (chunkSize & 1);
                if (nextPos <= chunkDataStart || nextPos > fs.Length)
                    break;

                fs.Position = nextPos;
            }

            if (!hasFmt || dataOffset < 0 || sampleRate <= 0 || channels <= 0 || blockAlign <= 0)
            {
                return InvalidWav(fullPath, fileName, outputPath, outputExists, "缺少有效的 fmt 或 data 區塊");
            }

            bool isPcm = effectiveFormat == 1 && (bitsPerSample is 8 or 16 or 24 or 32);
            bool isFloat = effectiveFormat == 3 && (bitsPerSample is 32 or 64);

            if (!isPcm && !isFloat)
            {
                double estDuration = byteRate > 0 ? dataSize / (double)byteRate : 0.0;
                return new WavInspectionResult(
                    fullPath, fileName, outputPath, outputExists,
                    IsValidWav: true, IsPcmAnalyzed: false,
                    sampleRate, channels, bitsPerSample, estDuration,
                    MaxPeakDb: -120.0, LeadingSilenceMs: 0,
                    FormatNote: $"壓縮格式 (Tag {effectiveFormat})，略過體檢可直接轉檔",
                    Status: AudioFileStatus.UnsupportedPcm);
            }

            fs.Position = dataOffset;
            AnalyzePcmStream(
                fs,
                dataSize,
                channels,
                bitsPerSample,
                blockAlign,
                isFloat,
                out long totalFrames,
                out double maxAbs,
                out long leadingSilentFrames);

            double duration = totalFrames > 0
                ? totalFrames / (double)sampleRate
                : (byteRate > 0 ? dataSize / (double)byteRate : 0.0);

            double maxPeakDb = maxAbs > 0.0
                ? Math.Round(20.0 * Math.Log10(maxAbs), 2)
                : -120.0;

            int leadingSilenceMs = (int)Math.Round(leadingSilentFrames * 1000.0 / sampleRate);
            string formatLabel = isFloat ? $"Float {bitsPerSample}-bit" : $"PCM {bitsPerSample}-bit";

            return new WavInspectionResult(
                fullPath,
                fileName,
                outputPath,
                outputExists,
                IsValidWav: true,
                IsPcmAnalyzed: true,
                sampleRate,
                channels,
                bitsPerSample,
                duration,
                maxPeakDb,
                leadingSilenceMs,
                formatLabel,
                outputExists ? AudioFileStatus.ReadyExists : AudioFileStatus.Pending);
        }
        catch (Exception ex)
        {
            return new WavInspectionResult(
                fullPath, fileName, outputPath, outputExists,
                IsValidWav: false, IsPcmAnalyzed: false,
                0, 0, 0, 0, -120, 0,
                $"解析失敗：{ex.Message}",
                AudioFileStatus.Error);
        }
    }

    public static async Task<AudioConvertFileResult> ConvertFileAsync(
        WavInspectionResult item,
        AudioConvertOptions options,
        string ffmpegPath,
        CancellationToken cancellationToken = default)
    {
        string outputPath = ResolveOutputPath(item.SourcePath, options.OverrideOutputDirectory);

        if (!File.Exists(item.SourcePath))
            return new AudioConvertFileResult(item.SourcePath, outputPath, false, "找不到來源 .wav 檔");

        if (!File.Exists(ffmpegPath))
            return new AudioConvertFileResult(item.SourcePath, outputPath, false, "找不到 ffmpeg.exe");

        string? outDir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);

        string tempPath = Path.Combine(
            outDir ?? Path.GetTempPath(),
            $".tmp_{Guid.NewGuid():N}_{Path.GetFileName(outputPath)}");

        try
        {
            var filters = BuildAudioFilters(item, options);

            var psi = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                StandardErrorEncoding = Encoding.UTF8,
                StandardOutputEncoding = Encoding.UTF8
            };

            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(item.SourcePath);

            if (filters.Count > 0)
            {
                psi.ArgumentList.Add("-af");
                psi.ArgumentList.Add(string.Join(",", filters));
            }

            psi.ArgumentList.Add("-ar");
            psi.ArgumentList.Add(options.TargetSampleRate.ToString(CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("-c:a");
            psi.ArgumentList.Add("libmp3lame");
            psi.ArgumentList.Add("-b:a");
            psi.ArgumentList.Add($"{options.BitrateKbps}k");
            psi.ArgumentList.Add("-map_metadata");
            psi.ArgumentList.Add("-1");
            psi.ArgumentList.Add(tempPath);

            using var proc = Process.Start(psi);
            if (proc == null)
                return new AudioConvertFileResult(item.SourcePath, outputPath, false, "無法啟動 ffmpeg 進程");

            Task<string> stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
            Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);

            try
            {
                await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    if (!proc.HasExited)
                        proc.Kill(entireProcessTree: true);
                }
                catch
                {
                }
                throw;
            }

            string stderr = (await stderrTask.ConfigureAwait(false)).Trim();
            _ = await stdoutTask.ConfigureAwait(false);

            if (proc.ExitCode != 0 || !File.Exists(tempPath) || new FileInfo(tempPath).Length == 0)
            {
                TryDeleteFile(tempPath);
                string errDetail = string.IsNullOrWhiteSpace(stderr)
                    ? $"ffmpeg 結束碼 {proc.ExitCode}"
                    : stderr;
                return new AudioConvertFileResult(item.SourcePath, outputPath, false, errDetail);
            }

            File.Move(tempPath, outputPath, overwrite: true);

            string? archivedPath = null;
            if (options.MoveOriginalToDone)
            {
                archivedPath = ArchiveOriginalWav(item.SourcePath);
            }

            return new AudioConvertFileResult(item.SourcePath, outputPath, true, "轉檔成功", archivedPath);
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(tempPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteFile(tempPath);
            return new AudioConvertFileResult(item.SourcePath, outputPath, false, ex.Message);
        }
    }

    private static List<string> BuildAudioFilters(WavInspectionResult item, AudioConvertOptions options)
    {
        var filters = new List<string>();

        if (options.TrimLeadingSilence && (!item.IsPcmAnalyzed || item.MaxPeakDb > -60.0))
        {
            filters.Add("silenceremove=start_periods=1:start_duration=0:start_threshold=-60dB:detection=peak:window=0");
        }

        switch (options.VolumeMode)
        {
            case AudioVolumeMode.CeilingProtection:
                if (item.IsPcmAnalyzed && item.MaxPeakDb > options.TargetPeakDb)
                {
                    double gainDb = options.TargetPeakDb - item.MaxPeakDb;
                    filters.Add($"volume={gainDb.ToString("F2", CultureInfo.InvariantCulture)}dB");
                }
                break;

            case AudioVolumeMode.PeakNormalize:
                if (item.IsPcmAnalyzed && item.MaxPeakDb > -90.0)
                {
                    double gainDb = Math.Clamp(options.TargetPeakDb - item.MaxPeakDb, -40.0, 30.0);
                    if (Math.Abs(gainDb) >= 0.05)
                    {
                        filters.Add($"volume={gainDb.ToString("F2", CultureInfo.InvariantCulture)}dB");
                    }
                }
                break;

            case AudioVolumeMode.UniformGain:
                if (Math.Abs(options.UniformGainDb) >= 0.05)
                {
                    filters.Add($"volume={options.UniformGainDb.ToString("F2", CultureInfo.InvariantCulture)}dB");
                }
                break;

            case AudioVolumeMode.KeepOriginal:
            default:
                break;
        }

        return filters;
    }

    private static string ArchiveOriginalWav(string sourceWavPath)
    {
        string fullSource = Path.GetFullPath(sourceWavPath);
        string? rawTodoDir = FindAncestorDirectory(fullSource, "_raw_todo");

        string targetArchive;
        if (rawTodoDir != null)
        {
            string rel = Path.GetRelativePath(rawTodoDir, fullSource);
            targetArchive = Path.Combine(rawTodoDir, "_done", rel);
        }
        else
        {
            string dir = Path.GetDirectoryName(fullSource) ?? string.Empty;
            targetArchive = Path.Combine(dir, "_done", Path.GetFileName(fullSource));
        }

        string? archiveDir = Path.GetDirectoryName(targetArchive);
        if (!string.IsNullOrEmpty(archiveDir))
            Directory.CreateDirectory(archiveDir);

        string uniqueTarget = EnsureUniqueFilePath(targetArchive);
        File.Move(fullSource, uniqueTarget);
        return uniqueTarget;
    }

    private static string EnsureUniqueFilePath(string preferredPath)
    {
        if (!File.Exists(preferredPath))
            return preferredPath;

        string dir = Path.GetDirectoryName(preferredPath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(preferredPath);
        string ext = Path.GetExtension(preferredPath);

        int suffix = 2;
        while (true)
        {
            string candidate = Path.Combine(dir, $"{stem}__{suffix}{ext}");
            if (!File.Exists(candidate))
                return candidate;
            suffix++;
        }
    }

    private static string? FindAncestorDirectory(string filePath, string targetFolderName)
    {
        string? cur = Path.GetDirectoryName(filePath);
        while (!string.IsNullOrEmpty(cur))
        {
            string name = Path.GetFileName(cur.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.Equals(name, targetFolderName, StringComparison.OrdinalIgnoreCase))
                return cur;

            cur = Path.GetDirectoryName(cur);
        }
        return null;
    }

    private static WavInspectionResult InvalidWav(
        string fullPath,
        string fileName,
        string outputPath,
        bool outputExists,
        string reason) =>
        new(fullPath, fileName, outputPath, outputExists,
            IsValidWav: false, IsPcmAnalyzed: false,
            0, 0, 0, 0, -120, 0,
            reason, AudioFileStatus.Error);

    private static void AnalyzePcmStream(
        FileStream fs,
        uint dataSize,
        int channels,
        int bitsPerSample,
        int blockAlign,
        bool isFloat,
        out long totalFrames,
        out double maxAbs,
        out long leadingSilentFrames)
    {
        int bytesPerSample = bitsPerSample / 8;
        int minFrameBytes = channels * bytesPerSample;
        totalFrames = 0;
        maxAbs = 0.0;
        leadingSilentFrames = 0;

        if (blockAlign < minFrameBytes || bytesPerSample <= 0)
            return;

        int framesPerChunk = Math.Max(1, 65536 / blockAlign);
        int bufferCapacity = framesPerChunk * blockAlign;
        byte[] buffer = new byte[bufferCapacity];

        long remainingBytes = dataSize;
        bool foundNonSilent = false;

        while (remainingBytes >= blockAlign)
        {
            int toRead = (int)Math.Min(bufferCapacity, remainingBytes - (remainingBytes % blockAlign));
            if (toRead < blockAlign)
                break;

            int bytesRead = ReadExactUpTo(fs, buffer, toRead);
            int validBytes = bytesRead - (bytesRead % blockAlign);
            if (validBytes < blockAlign)
                break;

            remainingBytes -= bytesRead;
            int framesInChunk = validBytes / blockAlign;
            totalFrames += framesInChunk;

            for (int f = 0; f < framesInChunk; f++)
            {
                int frameOffset = f * blockAlign;
                double frameMax = 0.0;

                for (int c = 0; c < channels; c++)
                {
                    int sampleOffset = frameOffset + c * bytesPerSample;
                    double sample = ReadNormalizedSample(buffer, sampleOffset, bitsPerSample, isFloat);
                    double abs = Math.Abs(sample);
                    if (abs > frameMax)
                        frameMax = abs;
                }

                if (frameMax > maxAbs)
                    maxAbs = frameMax;

                if (!foundNonSilent)
                {
                    if (frameMax >= SilenceThresholdLinear)
                        foundNonSilent = true;
                    else
                        leadingSilentFrames++;
                }
            }
        }
    }

    private static int ReadExactUpTo(Stream stream, byte[] buffer, int count)
    {
        int totalRead = 0;
        while (totalRead < count)
        {
            int read = stream.Read(buffer, totalRead, count - totalRead);
            if (read == 0)
                break;
            totalRead += read;
        }
        return totalRead;
    }

    private static double ReadNormalizedSample(byte[] buf, int offset, int bitsPerSample, bool isFloat)
    {
        if (isFloat)
        {
            return bitsPerSample switch
            {
                32 => BitConverter.ToSingle(buf, offset),
                64 => BitConverter.ToDouble(buf, offset),
                _ => 0.0
            };
        }

        return bitsPerSample switch
        {
            8 => (buf[offset] - 128) / 128.0,
            16 => BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(offset, 2)) / 32768.0,
            24 => (buf[offset] | (buf[offset + 1] << 8) | ((sbyte)buf[offset + 2] << 16)) / 8388608.0,
            32 => BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(offset, 4)) / 2147483648.0,
            _ => 0.0
        };
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }
}