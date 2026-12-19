using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Lf2ModKit.App.Common;
using Lf2ModKit.Core.AudioConverter;
using Microsoft.Win32;

namespace Lf2ModKit.App.Modules.AudioConverter;

public partial class AudioConverterView : UserControl
{
    private static readonly Brush DefaultTextBrush = CreateFrozenBrush(0xE0, 0xE0, 0xE0);
    private static readonly Brush MutedTextBrush = CreateFrozenBrush(0x9E, 0x9E, 0xA6);
    private static readonly Brush SuccessBrush = CreateFrozenBrush(0x81, 0xC7, 0x84);
    private static readonly Brush WarningBrush = CreateFrozenBrush(0xFF, 0xD5, 0x4F);
    private static readonly Brush DangerBrush = CreateFrozenBrush(0xEF, 0x9A, 0x9A);

    private readonly ObservableCollection<AudioRowItem> _items = new();
    private readonly MediaPlayer _player = new();

    private bool _isInitialized;
    private bool _isBusy;
    private string? _customFfmpegPath;
    private string? _resolvedFfmpegPath;
    private string? _lastOpenDirectory;
    private string? _lastOutputDirectory;
    private string? _lastOutputTargetPath;
    private bool _lastOutputIsFile;

    private double _targetPeakDb = -1.0;
    private double _uniformGainDb = 0.0;
    private string? _playingPath;
    private CancellationTokenSource? _busyCts;

    public AudioConverterView()
    {
        InitializeComponent();

        GridFiles.ItemsSource = _items;
        _player.MediaEnded += Player_MediaEnded;
        _player.MediaFailed += Player_MediaFailed;

        LoadSavedSettings();
        _isInitialized = true;

        UpdateVolumeModeUi();
        RefreshFfmpegStatus();
        UpdateSelectionSummary();
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private void LoadSavedSettings()
    {
        AudioConverterSettings settings = AudioConverterService.LoadSettings();
        _customFfmpegPath = settings.CustomFfmpegPath;
        _targetPeakDb = settings.TargetPeakDb;
        _uniformGainDb = settings.UniformGainDb;

        SelectComboByTag(CmbSampleRate, settings.TargetSampleRate.ToString(CultureInfo.InvariantCulture));
        SelectComboByTag(CmbBitrate, settings.BitrateKbps.ToString(CultureInfo.InvariantCulture));
        SelectComboByTag(CmbVolumeMode, settings.VolumeMode.ToString());

        ChkTrimSilence.IsChecked = settings.TrimLeadingSilence;
        ChkMoveToDone.IsChecked = settings.MoveOriginalToDone;
    }

    private void SaveCurrentSettings()
    {
        if (!_isInitialized)
            return;

        SyncVolumeDbFromTextBox();

        var settings = new AudioConverterSettings
        {
            CustomFfmpegPath = _customFfmpegPath,
            TargetSampleRate = GetSelectedIntTag(CmbSampleRate, 44100),
            BitrateKbps = GetSelectedIntTag(CmbBitrate, 192),
            VolumeMode = GetSelectedVolumeMode(),
            TargetPeakDb = _targetPeakDb,
            UniformGainDb = _uniformGainDb,
            TrimLeadingSilence = ChkTrimSilence.IsChecked == true,
            MoveOriginalToDone = ChkMoveToDone.IsChecked == true
        };

        try
        {
            AudioConverterService.SaveSettings(settings);
        }
        catch
        {
        }
    }

    private void RefreshFfmpegStatus()
    {
        if (_customFfmpegPath != null && !File.Exists(_customFfmpegPath))
        {
            _customFfmpegPath = null;
            SaveCurrentSettings();
        }

        _resolvedFfmpegPath = AudioConverterService.ResolveFfmpegPath(_customFfmpegPath);

        if (_resolvedFfmpegPath != null)
        {
            TxtFfmpegPath.Text = _resolvedFfmpegPath;
            TxtFfmpegPath.Foreground = DefaultTextBrush;
            if (_items.Count == 0)
            {
                SetStatusSuccess("就緒：已偵測到 ffmpeg，請加入 .wav 檔或直接拖入視窗。");
            }
        }
        else
        {
            TxtFfmpegPath.Text = "未找到 ffmpeg.exe（請點擊「指定 ffmpeg.exe...」或安裝至系統 PATH）";
            TxtFfmpegPath.Foreground = WarningBrush;
            SetStatusWarning("未偵測到 ffmpeg.exe：仍可先體檢與試聽 .wav，但轉檔前需指定 ffmpeg.exe。");
        }
    }

    private void UserControl_Unloaded(object sender, RoutedEventArgs e)
    {
        StopAudioPlayback();
    }

    private void UserControl_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (_isBusy)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        FileDropHelper.HandleDragOver(e, allowFiles: true, allowDirectories: true, ".wav");
    }

    private async void UserControl_PreviewDrop(object sender, DragEventArgs e)
    {
        if (_isBusy)
            return;

        IReadOnlyList<string> droppedFiles = FileDropHelper.GetDroppedFiles(e, ".wav");
        if (droppedFiles.Count > 0)
        {
            e.Handled = true;
            await AddWavFilesAsync(droppedFiles);
            return;
        }

        if (FileDropHelper.TryGetDroppedDirectory(e, out string droppedDir))
        {
            e.Handled = true;
            await AddFolderAsync(droppedDir);
        }
    }

    private void BtnBrowseFfmpeg_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "選擇 ffmpeg.exe",
            Filter = "ffmpeg 執行檔 (ffmpeg.exe)|ffmpeg.exe|所有執行檔 (*.exe)|*.exe",
            InitialDirectory = Directory.Exists(AudioConverterService.GetDefaultToolsDirectory())
                ? AudioConverterService.GetDefaultToolsDirectory()
                : AppContext.BaseDirectory
        };

        if (dlg.ShowDialog() == true && File.Exists(dlg.FileName))
        {
            _customFfmpegPath = dlg.FileName;
            SaveCurrentSettings();
            RefreshFfmpegStatus();
            SetStatusSuccess($"已設定 ffmpeg 路徑：{dlg.FileName}");
        }
    }

    private async void BtnAddFiles_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
            return;

        var dlg = new OpenFileDialog
        {
            Title = "選擇要轉檔的 .wav 音效",
            Filter = "WAV 音效檔 (*.wav)|*.wav|所有檔案 (*.*)|*.*",
            Multiselect = true,
            InitialDirectory = _lastOpenDirectory
        };

        if (dlg.ShowDialog() == true && dlg.FileNames.Length > 0)
        {
            _lastOpenDirectory = Path.GetDirectoryName(dlg.FileNames[0]);
            await AddWavFilesAsync(dlg.FileNames);
        }
    }

    private async void BtnAddFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
            return;

        var dlg = new OpenFolderDialog
        {
            Title = "選擇包含 .wav 音效的資料夾（會自動略過 _done）",
            InitialDirectory = _lastOpenDirectory
        };

        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            _lastOpenDirectory = dlg.FolderName;
            await AddFolderAsync(dlg.FolderName);
        }
    }

    private void BtnClearList_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
            return;

        StopAudioPlayback();
        _items.Clear();
        UpdateSelectionSummary();
        SetStatusSuccess("已清空清單。");
    }

    private void Option_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        SaveCurrentSettings();
    }

    private void Option_CheckedChanged(object sender, RoutedEventArgs e)
    {
        SaveCurrentSettings();
    }

    private void VolumeMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized)
            return;

        UpdateVolumeModeUi();
        SaveCurrentSettings();
    }

    private void TxtVolumeDb_LostFocus(object sender, RoutedEventArgs e)
    {
        SyncVolumeDbFromTextBox();
        SaveCurrentSettings();
    }

    private void UpdateVolumeModeUi()
    {
        AudioVolumeMode mode = GetSelectedVolumeMode();
        switch (mode)
        {
            case AudioVolumeMode.CeilingProtection:
                LblVolumeDb.Text = "上限 dB：";
                TxtVolumeDb.IsEnabled = true;
                TxtVolumeDb.Text = _targetPeakDb.ToString("0.0", CultureInfo.InvariantCulture);
                break;

            case AudioVolumeMode.PeakNormalize:
                LblVolumeDb.Text = "目標 dB：";
                TxtVolumeDb.IsEnabled = true;
                TxtVolumeDb.Text = _targetPeakDb.ToString("0.0", CultureInfo.InvariantCulture);
                break;

            case AudioVolumeMode.UniformGain:
                LblVolumeDb.Text = "增益 dB：";
                TxtVolumeDb.IsEnabled = true;
                TxtVolumeDb.Text = _uniformGainDb.ToString("0.0", CultureInfo.InvariantCulture);
                break;

            case AudioVolumeMode.KeepOriginal:
            default:
                LblVolumeDb.Text = "數值 dB：";
                TxtVolumeDb.IsEnabled = false;
                break;
        }
    }

    private void SyncVolumeDbFromTextBox()
    {
        AudioVolumeMode mode = GetSelectedVolumeMode();
        if (mode == AudioVolumeMode.KeepOriginal)
            return;

        if (!double.TryParse(TxtVolumeDb.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
        {
            TxtVolumeDb.Text = (mode == AudioVolumeMode.UniformGain ? _uniformGainDb : _targetPeakDb)
                .ToString("0.0", CultureInfo.InvariantCulture);
            return;
        }

        if (mode == AudioVolumeMode.UniformGain)
        {
            _uniformGainDb = Math.Clamp(parsed, -40.0, 30.0);
            TxtVolumeDb.Text = _uniformGainDb.ToString("0.0", CultureInfo.InvariantCulture);
        }
        else
        {
            _targetPeakDb = Math.Clamp(parsed, -30.0, 0.0);
            TxtVolumeDb.Text = _targetPeakDb.ToString("0.0", CultureInfo.InvariantCulture);
        }
    }

    private void BtnSelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (AudioRowItem item in _items)
        {
            if (item.CanConvert)
                item.IsSelected = true;
        }
        UpdateSelectionSummary();
    }

    private void BtnUnselectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (AudioRowItem item in _items)
        {
            item.IsSelected = false;
        }
        UpdateSelectionSummary();
    }

    private void BtnRemoveSelectedRows_Click(object sender, RoutedEventArgs e)
    {
        var selectedRows = GridFiles.SelectedItems.OfType<AudioRowItem>().ToList();
        if (selectedRows.Count == 0)
        {
            SetStatusWarning("請先在表格中點選要移除的資料列。");
            return;
        }

        foreach (AudioRowItem row in selectedRows)
        {
            if (_playingPath != null &&
                (string.Equals(_playingPath, row.PlayableWavPath, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(_playingPath, row.OutputPath, StringComparison.OrdinalIgnoreCase)))
            {
                StopAudioPlayback();
            }

            _items.Remove(row);
        }

        UpdateSelectionSummary();
    }

    private void ChkRowSelect_Click(object sender, RoutedEventArgs e)
    {
        UpdateSelectionSummary();
    }

    private void BtnPlayWav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AudioRowItem row })
        {
            PlayAudioFile(row.PlayableWavPath, $"WAV 原檔：{row.FileName}");
        }
    }

    private void BtnPlayMp3_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AudioRowItem row })
        {
            PlayAudioFile(row.OutputPath, $"MP3 成品：{Path.GetFileName(row.OutputPath)}");
        }
    }

    private void BtnStopAudio_Click(object sender, RoutedEventArgs e)
    {
        StopAudioPlayback();
    }

    private void PlayAudioFile(string filePath, string label)
    {
        if (!File.Exists(filePath))
        {
            SetStatusError($"找不到要試聽的檔案：{filePath}");
            return;
        }

        try
        {
            StopAudioPlayback();
            _playingPath = filePath;
            _player.Open(new Uri(Path.GetFullPath(filePath), UriKind.Absolute));
            _player.Play();

            TxtNowPlaying.Text = $"試聽：{label}";
            TxtNowPlaying.Foreground = SuccessBrush;
            BtnStopAudio.IsEnabled = true;
        }
        catch (Exception ex)
        {
            StopAudioPlayback();
            SetStatusError($"播放失敗：{ex.Message}");
        }
    }

    private void StopAudioPlayback()
    {
        _playingPath = null;
        try
        {
            _player.Stop();
            _player.Close();
        }
        catch
        {
        }

        TxtNowPlaying.Text = "試聽：未播放";
        TxtNowPlaying.Foreground = MutedTextBrush;
        BtnStopAudio.IsEnabled = false;
    }

    private void Player_MediaEnded(object? sender, EventArgs e)
    {
        if (ChkLoopPreview.IsChecked == true && _playingPath != null)
        {
            _player.Position = TimeSpan.Zero;
            _player.Play();
        }
        else
        {
            StopAudioPlayback();
        }
    }

    private void Player_MediaFailed(object? sender, ExceptionEventArgs e)
    {
        StopAudioPlayback();
        SetStatusError($"試聽解碼失敗：{e.ErrorException.Message}");
    }

    private async Task AddFolderAsync(string folderPath)
    {
        if (!Directory.Exists(folderPath))
        {
            SetStatusError($"找不到資料夾：{folderPath}");
            return;
        }

        List<string> wavFiles = await Task.Run(() =>
            Directory.EnumerateFiles(folderPath, "*.wav", SearchOption.AllDirectories)
                .Where(p => !IsInsideDoneFolder(p))
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList());

        if (wavFiles.Count == 0)
        {
            SetStatusWarning($"在「{folderPath}」中沒有找到任何 .wav 檔。");
            return;
        }

        await AddWavFilesAsync(wavFiles);
    }

    private static bool IsInsideDoneFolder(string filePath)
    {
        string[] segments = Path.GetFullPath(filePath)
            .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return segments.Any(s => string.Equals(s, "_done", StringComparison.OrdinalIgnoreCase));
    }

    private async Task AddWavFilesAsync(IEnumerable<string> paths)
    {
        var existingPaths = _items
            .Select(i => Path.GetFullPath(i.SourcePath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var newPaths = paths
            .Select(Path.GetFullPath)
            .Where(p => string.Equals(Path.GetExtension(p), ".wav", StringComparison.OrdinalIgnoreCase))
            .Where(p => !existingPaths.Contains(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (newPaths.Count == 0)
        {
            SetStatusWarning("沒有新增新的 .wav 檔案（可能已在清單中或非 .wav 格式）。");
            return;
        }

        _busyCts = new CancellationTokenSource();
        CancellationToken ct = _busyCts.Token;
        SetBusy(true, "體檢 .wav 音效中...", newPaths.Count);

        try
        {
            var results = new List<WavInspectionResult>(newPaths.Count);

            for (int i = 0; i < newPaths.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                string file = newPaths[i];
                TxtBusyDetail.Text = $"({i + 1}/{newPaths.Count}) {Path.GetFileName(file)}";
                ProgressBusy.Value = i + 1;

                WavInspectionResult inspected = await Task.Run(
                    () => AudioConverterService.InspectWavFile(file),
                    ct);
                results.Add(inspected);
            }

            foreach (WavInspectionResult res in results)
            {
                _items.Add(new AudioRowItem(res));
            }

            UpdateSelectionSummary();

            int clippingWarn = results.Count(r => r.IsPcmAnalyzed && r.MaxPeakDb >= -1.0);
            int silenceWarn = results.Count(r => r.IsPcmAnalyzed && r.LeadingSilenceMs >= 15);
            SetStatusSuccess(
                $"已載入並體檢 {results.Count} 支 .wav（貼頂 >= -1dB：{clippingWarn} 支、開頭空白 >= 15ms：{silenceWarn} 支）。");
        }
        catch (OperationCanceledException)
        {
            SetStatusWarning("已中止掃描。");
        }
        finally
        {
            _busyCts.Dispose();
            _busyCts = null;
            SetBusy(false, string.Empty, 1);
        }
    }

    private async void BtnConvertSelected_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
            return;

        RefreshFfmpegStatus();
        if (_resolvedFfmpegPath == null || !File.Exists(_resolvedFfmpegPath))
        {
            SetStatusError("尚未設定可用的 ffmpeg.exe，無法執行轉檔。");
            return;
        }

        List<AudioRowItem> targets = _items
            .Where(i => i.IsSelected && i.CanConvert)
            .ToList();

        if (targets.Count == 0)
        {
            SetStatusWarning("請先勾選要轉檔的項目。");
            return;
        }

        var dlg = new OpenFolderDialog
        {
            Title = "選擇 .mp3 輸出資料夾",
            InitialDirectory = ResolveInitialOutputDirectory(targets[0])
        };

        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.FolderName))
            return;

        string chosenOutputDir = dlg.FolderName;
        _lastOutputDirectory = chosenOutputDir;

        StopAudioPlayback();
        SyncVolumeDbFromTextBox();
        SaveCurrentSettings();

        var options = new AudioConvertOptions
        {
            TargetSampleRate = GetSelectedIntTag(CmbSampleRate, 44100),
            BitrateKbps = GetSelectedIntTag(CmbBitrate, 192),
            VolumeMode = GetSelectedVolumeMode(),
            TargetPeakDb = _targetPeakDb,
            UniformGainDb = _uniformGainDb,
            TrimLeadingSilence = ChkTrimSilence.IsChecked == true,
            MoveOriginalToDone = ChkMoveToDone.IsChecked == true,
            OverrideOutputDirectory = chosenOutputDir
        };

        _busyCts = new CancellationTokenSource();
        CancellationToken ct = _busyCts.Token;
        SetBusy(true, "批次轉檔中...", targets.Count);

        int successCount = 0;
        int failCount = 0;
        string? firstSuccessOutput = null;

        try
        {
            for (int i = 0; i < targets.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                AudioRowItem row = targets[i];

                TxtBusyDetail.Text = $"({i + 1}/{targets.Count}) {row.FileName}";
                ProgressBusy.Value = i + 1;

                AudioConvertFileResult result = await AudioConverterService.ConvertFileAsync(
                    row.Inspection,
                    options,
                    _resolvedFfmpegPath,
                    ct);

                if (result.Success)
                {
                    successCount++;
                    firstSuccessOutput ??= result.OutputPath;
                    row.MarkConverted(result.OutputPath, result.ArchivedOriginalPath);
                }
                else
                {
                    failCount++;
                    row.MarkFailed(result.Message);
                }
            }

            UpdateSelectionSummary();

            if (firstSuccessOutput != null)
            {
                if (successCount == 1)
                {
                    _lastOutputTargetPath = firstSuccessOutput;
                    _lastOutputIsFile = true;
                }
                else
                {
                    _lastOutputTargetPath = chosenOutputDir;
                    _lastOutputIsFile = false;
                }
                BtnOpenOutputFolder.IsEnabled = true;
            }

            if (failCount == 0)
            {
                SaveFeedbackHelper.ShowTemporaryFeedback(BtnConvertSelected, "轉檔完成!", 2000, disableButton: false);
                SetStatusSuccess($"批次轉檔完成：成功 {successCount} 支（已輸出至 {chosenOutputDir}），可直接在清單點「▶ MP3」試聽對比。");
            }
            else
            {
                SetStatusError($"轉檔結束：成功 {successCount} 支、失敗 {failCount} 支（滑鼠移至失敗狀態可查看原因）。");
            }
        }
        catch (OperationCanceledException)
        {
            UpdateSelectionSummary();
            SetStatusWarning($"已中止批次轉檔（已先完成 {successCount} 支）。");
        }
        finally
        {
            _busyCts.Dispose();
            _busyCts = null;
            SetBusy(false, string.Empty, 1);
            UpdateSelectionSummary();
        }
    }

    private string? ResolveInitialOutputDirectory(AudioRowItem firstTarget)
    {
        if (!string.IsNullOrWhiteSpace(_lastOutputDirectory) && Directory.Exists(_lastOutputDirectory))
            return _lastOutputDirectory;

        string? cur = Path.GetDirectoryName(firstTarget.Inspection.DefaultOutputPath);
        while (!string.IsNullOrEmpty(cur))
        {
            if (Directory.Exists(cur))
                return cur;
            cur = Path.GetDirectoryName(cur);
        }

        return Path.GetDirectoryName(firstTarget.SourcePath);
    }

    private void BtnCancelBusy_Click(object sender, RoutedEventArgs e)
    {
        _busyCts?.Cancel();
    }

    private void BtnOpenOutputFolder_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastOutputTargetPath))
        {
            SetStatusWarning("尚未轉出任何檔案。");
            return;
        }

        if (!SaveFeedbackHelper.OpenOutputLocation(_lastOutputTargetPath, selectFile: _lastOutputIsFile))
        {
            SetStatusError($"找不到輸出位置：{_lastOutputTargetPath}");
        }
    }

    private void UpdateSelectionSummary()
    {
        int count = _items.Count(i => i.IsSelected && i.CanConvert);
        BtnConvertSelected.Content = $"批次轉檔 ({count})";
        BtnConvertSelected.IsEnabled = !_isBusy && count > 0;
    }

    private void SetBusy(bool busy, string title, int max)
    {
        _isBusy = busy;
        BusyOverlay.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        TxtBusyTitle.Text = title;
        ProgressBusy.Maximum = Math.Max(1, max);
        ProgressBusy.Value = 0;
        BtnConvertSelected.IsEnabled = !busy && _items.Any(i => i.IsSelected && i.CanConvert);
    }

    private AudioVolumeMode GetSelectedVolumeMode()
    {
        if (CmbVolumeMode.SelectedItem is ComboBoxItem { Tag: string tag } &&
            Enum.TryParse(tag, out AudioVolumeMode mode))
        {
            return mode;
        }
        return AudioVolumeMode.KeepOriginal;
    }

    private static int GetSelectedIntTag(ComboBox combo, int fallback)
    {
        if (combo.SelectedItem is ComboBoxItem { Tag: string tag } &&
            int.TryParse(tag, NumberStyles.Integer, CultureInfo.InvariantCulture, out int val))
        {
            return val;
        }
        return fallback;
    }

    private static void SelectComboByTag(ComboBox combo, string targetTag)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem { Tag: string tag } &&
                string.Equals(tag, targetTag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
    }

    private void SetStatusSuccess(string message) =>
        StatusBannerHelper.SetSuccess(StatusBanner, TxtStatus, message);

    private void SetStatusWarning(string message) =>
        StatusBannerHelper.SetWarning(StatusBanner, TxtStatus, message);

    private void SetStatusError(string message) =>
        StatusBannerHelper.SetError(StatusBanner, TxtStatus, message);

    private sealed class AudioRowItem : INotifyPropertyChanged
    {
        private bool _isSelected;
        private bool _canConvert;
        private bool _outputExists;
        private string _outputPath;
        private string _playableWavPath;
        private string _statusText;
        private string _statusToolTip;
        private Brush _statusBrush;

        public AudioRowItem(WavInspectionResult inspection)
        {
            Inspection = inspection;
            _outputPath = inspection.DefaultOutputPath;
            _outputExists = inspection.OutputAlreadyExists;
            _playableWavPath = inspection.SourcePath;
            _canConvert = inspection.IsValidWav;
            _isSelected = inspection.IsValidWav && !inspection.OutputAlreadyExists;

            if (inspection.IsValidWav)
            {
                string chText = inspection.Channels switch
                {
                    1 => "單聲",
                    2 => "雙聲",
                    _ => $"{inspection.Channels}ch"
                };
                FormatSummary = $"{inspection.SampleRate}Hz / {chText} / {inspection.BitsPerSample}b";
                DurationText = inspection.DurationSeconds < 10.0
                    ? $"{inspection.DurationSeconds:0.00}s"
                    : $"{inspection.DurationSeconds:0.0}s";
            }
            else
            {
                FormatSummary = "無法識別";
                DurationText = "—";
            }

            if (inspection.IsPcmAnalyzed)
            {
                MaxPeakText = inspection.MaxPeakDb <= -119.0
                    ? "-∞ dB"
                    : $"{inspection.MaxPeakDb:0.0} dB";

                if (inspection.MaxPeakDb >= -1.0)
                {
                    PeakBrush = DangerBrush;
                    PeakToolTip = "峰值貼近 0 dB，轉 MP3 建議保留防破音上限避免過衝削波";
                }
                else if (inspection.MaxPeakDb <= -18.0)
                {
                    PeakBrush = WarningBrush;
                    PeakToolTip = "原始音量偏小，可試聽確認是否需單獨補音量";
                }
                else
                {
                    PeakBrush = DefaultTextBrush;
                    PeakToolTip = "峰值在安全動態範圍內";
                }

                SilenceText = $"{inspection.LeadingSilenceMs} ms";
                SilenceBrush = inspection.LeadingSilenceMs >= 15 ? WarningBrush : DefaultTextBrush;
            }
            else
            {
                MaxPeakText = "—";
                PeakBrush = MutedTextBrush;
                PeakToolTip = inspection.FormatNote;
                SilenceText = "—";
                SilenceBrush = MutedTextBrush;
            }

            (_statusText, _statusBrush, _statusToolTip) = inspection.Status switch
            {
                AudioFileStatus.Pending => ("待轉檔", WarningBrush, "尚未在預設位置找到對應 .mp3"),
                AudioFileStatus.ReadyExists => ("已存在", SuccessBrush, "預設位置已有同名 .mp3（勾選可覆蓋重轉）"),
                AudioFileStatus.UnsupportedPcm => ("非標準WAV", WarningBrush, inspection.FormatNote),
                _ => ("錯誤", DangerBrush, inspection.FormatNote)
            };
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public WavInspectionResult Inspection { get; }
        public string SourcePath => Inspection.SourcePath;
        public string FileName => Inspection.FileName;
        public string FormatNote => Inspection.FormatNote;
        public string FormatSummary { get; }
        public double DurationSeconds => Inspection.DurationSeconds;
        public string DurationText { get; }
        public double MaxPeakDb => Inspection.MaxPeakDb;
        public string MaxPeakText { get; }
        public Brush PeakBrush { get; }
        public string PeakToolTip { get; }
        public int LeadingSilenceMs => Inspection.LeadingSilenceMs;
        public string SilenceText { get; }
        public Brush SilenceBrush { get; }

        public string PlayableWavPath => _playableWavPath;
        public string OutputPath => _outputPath;

        public bool CanConvert
        {
            get => _canConvert;
            private set { _canConvert = value; OnPropertyChanged(); }
        }

        public bool IsSelected
        {
            get => _isSelected;
            set { _isSelected = value; OnPropertyChanged(); }
        }

        public bool OutputExists
        {
            get => _outputExists;
            private set { _outputExists = value; OnPropertyChanged(); }
        }

        public string StatusText
        {
            get => _statusText;
            private set { _statusText = value; OnPropertyChanged(); }
        }

        public Brush StatusBrush
        {
            get => _statusBrush;
            private set { _statusBrush = value; OnPropertyChanged(); }
        }

        public string StatusToolTip
        {
            get => _statusToolTip;
            private set { _statusToolTip = value; OnPropertyChanged(); }
        }

        public void MarkConverted(string newOutputPath, string? archivedOriginalPath)
        {
            _outputPath = newOutputPath;
            OutputExists = File.Exists(newOutputPath);
            IsSelected = false;

            if (!string.IsNullOrEmpty(archivedOriginalPath))
            {
                _playableWavPath = archivedOriginalPath;
                CanConvert = false;
                StatusText = "完成(已歸檔)";
                StatusToolTip = $"原 .wav 已移至：{archivedOriginalPath}";
            }
            else
            {
                StatusText = "已完成";
                StatusToolTip = $"已輸出：{newOutputPath}";
            }

            StatusBrush = SuccessBrush;
            OnPropertyChanged(nameof(OutputPath));
        }

        public void MarkFailed(string errorMessage)
        {
            StatusText = "轉檔失敗";
            StatusBrush = DangerBrush;
            StatusToolTip = errorMessage;
        }

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}