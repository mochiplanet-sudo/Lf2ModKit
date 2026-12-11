using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Lf2ModKit.App.Common;
using Lf2ModKit.Core.IdRegistry;
using Microsoft.Win32;

namespace Lf2ModKit.App.Modules.IdRegistry;

public partial class IdRegistryView : UserControl
{
    private readonly bool _isInitialized;
    private readonly List<IdRowViewModel> _allRows = new();
    private IdScanResult? _scanResult;
    private string? _lastSelectedPath;
    private bool _isBusy;

    public IdRegistryView()
    {
        InitializeComponent();
        _isInitialized = true;
    }

    private async void BtnBrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;

        var dialog = new OpenFolderDialog
        {
            Title = "選擇 LF2R 的 app 或 _res_data 資料夾"
        };

        if (dialog.ShowDialog() == true)
            await ScanPathAsync(dialog.FolderName);
    }

    private async void BtnRescan_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || string.IsNullOrWhiteSpace(_lastSelectedPath)) return;
        await ScanPathAsync(_lastSelectedPath);
    }

    private void UserControl_DragOver(object sender, DragEventArgs e)
    {
        if (_isBusy)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        FileDropHelper.HandleDragOver(e, allowFiles: true, allowDirectories: true, ".txt");
    }

    private async void UserControl_Drop(object sender, DragEventArgs e)
    {
        if (_isBusy) return;

        if (FileDropHelper.TryGetDroppedPath(e, out string path, out _, allowFiles: true, allowDirectories: true, ".txt"))
            await ScanPathAsync(path);
    }

    private async Task ScanPathAsync(string path)
    {
        _isBusy = true;
        _lastSelectedPath = path;
        TxtRootPath.Text = path;
        LoadingOverlay.Visibility = Visibility.Visible;
        TxtLoadingDetail.Text = "正在解析 _data.txt...";

        var progress = new Progress<string>(msg => TxtLoadingDetail.Text = msg);

        try
        {
            IdScanResult result = await Task.Run(() => IdRegistryService.ScanFolder(path, progress));
            _scanResult = result;

            foreach (var row in _allRows)
                row.NewIdEdited -= Row_NewIdEdited;
            _allRows.Clear();

            if (!result.IsValid)
            {
                GridEntries.ItemsSource = null;
                DanglingPanel.Visibility = Visibility.Collapsed;
                BtnOpenFolder.IsEnabled = false;
                StatusBannerHelper.SetError(StatusBanner, TxtStatus, result.Message);
                return;
            }

            foreach (var entry in result.Entries)
            {
                var vm = new IdRowViewModel(entry);
                vm.NewIdEdited += Row_NewIdEdited;
                _allRows.Add(vm);
            }

            BtnOpenFolder.IsEnabled = true;
            UpdateDanglingPanel(result.DanglingOidReferences);
            RecomputeAllRowStatuses();
            ApplyFilters();
        }
        catch (Exception ex)
        {
            StatusBannerHelper.SetError(StatusBanner, TxtStatus, $"掃描失敗：{ex.Message}");
        }
        finally
        {
            LoadingOverlay.Visibility = Visibility.Collapsed;
            _isBusy = false;
        }
    }

    private void Row_NewIdEdited(object? sender, EventArgs e)
    {
        RecomputeAllRowStatuses();
    }

    private void Filter_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        ApplyFilters();
    }

    private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isInitialized) return;
        ApplyFilters();
    }

    private void RecomputeAllRowStatuses()
    {
        var origCounts = _allRows
            .GroupBy(r => r.OriginalId)
            .ToDictionary(g => g.Key, g => g.Count());

        var newCounts = _allRows
            .Where(r => r.ParsedNewId.HasValue)
            .GroupBy(r => r.ParsedNewId!.Value)
            .ToDictionary(g => g.Key, g => g.Count());

        int issueCount = 0;
        int dirtyCount = 0;

        foreach (var row in _allRows)
        {
            bool hasNewNum = row.ParsedNewId.HasValue;
            int? newVal = row.ParsedNewId;
            bool isChanged = hasNewNum && newVal!.Value != row.OriginalId;
            if (isChanged) dirtyCount++;

            bool origDup = origCounts.TryGetValue(row.OriginalId, out int oc) && oc > 1;
            bool newDup = hasNewNum && newCounts.TryGetValue(newVal!.Value, out int nc) && nc > 1;

            if (!hasNewNum)
            {
                row.SetIssue("新 ID 格式無效（請填整數）", isError: true, isWarning: false);
                issueCount++;
            }
            else if (newDup)
            {
                row.SetIssue($"⚠ 新 ID {newVal} 撞號!", isError: true, isWarning: false);
                issueCount++;
            }
            else if (!row.Entry.FileExists)
            {
                row.SetIssue("找不到對應 .txt 檔", isError: false, isWarning: true);
                issueCount++;
            }
            else if (origDup && !isChanged)
            {
                row.SetIssue("原 ID 撞號（尚未修改）", isError: true, isWarning: false);
                issueCount++;
            }
            else if (isChanged)
            {
                int refCount = row.Entry.IncomingReferences.Count;
                string refHint = refCount > 0 ? $"（將連動 {refCount} 處 oid）" : "";
                row.SetIssue($"待儲存：{row.OriginalId} → {newVal}{refHint}", isError: false, isWarning: true);
            }
            else
            {
                row.SetIssue("正常", isError: false, isWarning: false);
            }
        }

        if (_scanResult is null || !_scanResult.IsValid)
            return;

        UpdateFreeIdHint();

        int danglingCount = _scanResult.DanglingOidReferences.Count;
        string summary = $"共 {_allRows.Count} 筆｜待儲存變更：{dirtyCount} 筆｜異常／撞號：{issueCount} 筆｜懸空 oid：{danglingCount} 處";

        if (issueCount > 0 || danglingCount > 0)
            StatusBannerHelper.SetWarning(StatusBanner, TxtStatus, summary);
        else
            StatusBannerHelper.SetSuccess(StatusBanner, TxtStatus, summary);
    }

    private void UpdateFreeIdHint()
    {
        var usedIds = _allRows
            .Where(r => r.ParsedNewId.HasValue)
            .Select(r => r.ParsedNewId!.Value)
            .ToHashSet();

        string charFree = FormatFreeRanges(usedIds, 0, 99, maxGroups: 4);
        string itemFree = FormatFreeRanges(usedIds, 100, 199, maxGroups: 4);
        string ballFree = FormatFreeRanges(usedIds, 200, 299, maxGroups: 4);

        int next500 = 500;
        while (usedIds.Contains(next500)) next500++;
        string customFree = FormatFreeRanges(usedIds, 500, 599, maxGroups: 3);

        TxtFreeIds.Text =
            $"空號參考｜0-99(角色): {charFree}｜100-199(道具): {itemFree}｜200-299(氣功): {ballFree}｜500+(自訂安全區): {customFree} (建議下個起跳 {next500})";
        TxtFreeIds.ToolTip =
            $"0-99 角色空號：{FormatFreeRanges(usedIds, 0, 99, int.MaxValue)}\n" +
            $"100-199 道具空號：{FormatFreeRanges(usedIds, 100, 199, int.MaxValue)}\n" +
            $"200-299 氣功空號：{FormatFreeRanges(usedIds, 200, 299, int.MaxValue)}\n" +
            $"500-599 自訂區空號：{FormatFreeRanges(usedIds, 500, 599, int.MaxValue)}（LF2R 已放寬上限，建議自訂角色/氣功統一放 500+ 防撞官方號）";
    }

    private static string FormatFreeRanges(HashSet<int> usedIds, int min, int max, int maxGroups)
    {
        var groups = new List<string>();
        int? start = null;

        for (int i = min; i <= max; i++)
        {
            if (!usedIds.Contains(i))
            {
                start ??= i;
            }
            else if (start.HasValue)
            {
                groups.Add(start.Value == i - 1 ? $"{start.Value}" : $"{start.Value}-{i - 1}");
                start = null;
            }
        }

        if (start.HasValue)
            groups.Add(start.Value == max ? $"{start.Value}" : $"{start.Value}-{max}");

        if (groups.Count == 0)
            return "無";

        return groups.Count > maxGroups
            ? string.Join(", ", groups.Take(maxGroups)) + "..."
            : string.Join(", ", groups);
    }

    private void ApplyFilters()
    {
        if (_allRows.Count == 0)
        {
            GridEntries.ItemsSource = null;
            return;
        }

        IEnumerable<IdRowViewModel> query = _allRows;

        if (RadFilterChar.IsChecked == true)
            query = query.Where(r => r.Entry.TypeCode == 0);
        else if (RadFilterBall.IsChecked == true)
            query = query.Where(r => r.Entry.TypeCode == 3);
        else if (RadFilterIssue.IsChecked == true)
            query = query.Where(r => r.HasIssue);

        string kw = TxtSearch.Text.Trim();
        if (!string.IsNullOrEmpty(kw))
        {
            query = query.Where(r =>
                r.OriginalId.ToString().Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                r.NewIdText.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                r.ObjectName.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                r.FileRef.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                r.ReferencesText.Contains(kw, StringComparison.OrdinalIgnoreCase));
        }

        GridEntries.ItemsSource = query.ToList();
    }

    private void UpdateDanglingPanel(IReadOnlyList<OidReferenceInfo> dangling)
    {
        if (dangling.Count == 0)
        {
            DanglingPanel.Visibility = Visibility.Collapsed;
            TxtDanglingList.Text = string.Empty;
            return;
        }

        DanglingPanel.Visibility = Visibility.Visible;
        TxtDanglingList.Text = string.Join(Environment.NewLine,
            dangling.Select(d => $"{d.SourceFileName} (f{d.FrameId}) 呼叫了不存在的 oid {d.TargetOid}"));
    }

    private void BtnReset_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _allRows.Count == 0) return;

        foreach (var row in _allRows)
            row.ResetNewId();

        RecomputeAllRowStatuses();
        ApplyFilters();
    }

    private async void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _scanResult is null || !_scanResult.IsValid) return;

        if (_allRows.Any(r => !r.ParsedNewId.HasValue))
        {
            StatusBannerHelper.SetError(StatusBanner, TxtStatus, "有欄位的新 ID 不是有效整數，請先修正再儲存。");
            return;
        }

        var requests = _allRows
            .Where(r => r.ParsedNewId!.Value != r.OriginalId)
            .Select(r => new IdChangeRequest(r.Entry.EntryIndex, r.OriginalId, r.ParsedNewId!.Value))
            .ToList();

        if (requests.Count == 0)
        {
            StatusBannerHelper.SetWarning(StatusBanner, TxtStatus, "目前沒有任何 ID 異動。");
            return;
        }

        bool hasNewDuplicates = _allRows
            .GroupBy(r => r.ParsedNewId!.Value)
            .Any(g => g.Count() > 1);

        if (hasNewDuplicates)
        {
            var dupResult = MessageBox.Show(
                "修改後的新 ID 仍有重複撞號，確定仍要強制寫入嗎？",
                "新 ID 仍有撞號",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (dupResult != MessageBoxResult.Yes) return;
        }

        string previewLines = string.Join(Environment.NewLine,
            requests.Take(12).Select(r =>
            {
                var entry = _allRows.First(x => x.Entry.EntryIndex == r.EntryIndex);
                int refCount = entry.Entry.IncomingReferences.Count;
                return refCount > 0
                    ? $"• {entry.ObjectName}：{r.OriginalId} → {r.NewId}（同步改 {refCount} 處 oid）"
                    : $"• {entry.ObjectName}：{r.OriginalId} → {r.NewId}";
            }));

        if (requests.Count > 12)
            previewLines += $"{Environment.NewLine}...共 {requests.Count} 筆變更";

        var confirm = MessageBox.Show(
            $"確定要套用以下變更並寫回檔案嗎？{Environment.NewLine}{Environment.NewLine}{previewLines}",
            "確認儲存 ID 與 oid 變更",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            IdSaveReport report = IdRegistryService.ApplyIdChanges(_scanResult, requests);
            if (!report.Success)
            {
                StatusBannerHelper.SetError(StatusBanner, TxtStatus, report.Message);
                return;
            }

            SaveFeedbackHelper.ShowSavedFeedback(BtnSave);

            if (report.AmbiguousWarnings.Count > 0)
            {
                MessageBox.Show(
                    string.Join(Environment.NewLine, report.AmbiguousWarnings),
                    "部分舊撞號 oid 需手動確認",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }

            await ScanPathAsync(_lastSelectedPath ?? _scanResult.DataTxtPath);
            StatusBannerHelper.SetSuccess(StatusBanner, TxtStatus, report.Message);
        }
        catch (Exception ex)
        {
            StatusBannerHelper.SetError(StatusBanner, TxtStatus, $"儲存失敗：{ex.Message}");
        }
    }

    private void BtnOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_scanResult is { IsValid: true })
            SaveFeedbackHelper.OpenOutputLocation(_scanResult.DataTxtPath, selectFile: true);
    }

    private sealed class IdRowViewModel : INotifyPropertyChanged
    {
        private static readonly SolidColorBrush OkBrush = CreateFrozenBrush(0x81, 0xC7, 0x84);
        private static readonly SolidColorBrush WarnBrush = CreateFrozenBrush(0xFF, 0xD5, 0x4F);
        private static readonly SolidColorBrush ErrBrush = CreateFrozenBrush(0xFF, 0x8A, 0x80);

        private string _newIdText;
        private string _statusText = "正常";
        private SolidColorBrush _statusBrush = OkBrush;

        public IdRowViewModel(IdObjectEntry entry)
        {
            Entry = entry;
            _newIdText = entry.OriginalId.ToString();

            var groupedRefs = entry.IncomingReferences
                .GroupBy(r => r.SourceFileName)
                .Select(g =>
                {
                    string name = System.IO.Path.GetFileNameWithoutExtension(g.Key);
                    var frames = g.Select(x => $"f{x.FrameId}").Distinct().ToList();
                    return (Summary: $"{name} (×{frames.Count})", Detail: $"{name}：{string.Join(", ", frames)}");
                })
                .ToList();

            ReferencesText = groupedRefs.Count > 0
                ? string.Join(", ", groupedRefs.Select(x => x.Summary))
                : "—";
            ReferencesTooltip = groupedRefs.Count > 0
                ? string.Join(Environment.NewLine, groupedRefs.Select(x => x.Detail))
                : "無其他檔案呼叫此 oid";
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        public event EventHandler? NewIdEdited;

        public IdObjectEntry Entry { get; }
        public int OriginalId => Entry.OriginalId;
        public string TypeLabel => Entry.TypeLabel;
        public string ObjectName => Entry.ObjectName;
        public string FileRef => Entry.FileRef;
        public string ReferencesText { get; }
        public string ReferencesTooltip { get; }
        public bool HasIssue { get; private set; }

        public int NewIdSortValue => ParsedNewId ?? int.MaxValue;

        public int? ParsedNewId =>
            int.TryParse(_newIdText.Trim(), out int val) && val >= 0 ? val : null;

        public string NewIdText
        {
            get => _newIdText;
            set
            {
                if (_newIdText == value) return;
                _newIdText = value;
                OnPropertyChanged();
                NewIdEdited?.Invoke(this, EventArgs.Empty);
            }
        }

        public string StatusText
        {
            get => _statusText;
            private set
            {
                if (_statusText == value) return;
                _statusText = value;
                OnPropertyChanged();
            }
        }

        public SolidColorBrush StatusBrush
        {
            get => _statusBrush;
            private set
            {
                if (ReferenceEquals(_statusBrush, value)) return;
                _statusBrush = value;
                OnPropertyChanged();
            }
        }

        public void SetIssue(string text, bool isError, bool isWarning)
        {
            HasIssue = isError || isWarning;
            StatusText = text;
            StatusBrush = isError ? ErrBrush : (isWarning ? WarnBrush : OkBrush);
        }

        public void ResetNewId()
        {
            _newIdText = OriginalId.ToString();
            OnPropertyChanged(nameof(NewIdText));
        }

        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }
    }
}