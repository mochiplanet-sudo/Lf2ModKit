namespace Lf2ModKit.Core.ModAnalyzer;

public enum ModHealthSeverity
{
    Ok,
    Info,
    Warning,
    Error
}

public enum ModVanillaStatus
{
    NoBaseline,
    ModAdded,
    VanillaModified,
    VanillaUnchanged
}

public sealed record ModVanillaFileEntry(
    string RelativePath,
    long FileSizeBytes,
    string Sha256
);

public sealed record ModVanillaBaseline(
    DateTime CreatedAtUtc,
    string SourcePath,
    IReadOnlyList<ModVanillaFileEntry> Entries
);

public sealed record ModVanillaBaselineSummary(
    bool HasBaseline,
    DateTime? CreatedAtUtc,
    string SourcePath,
    int FileCount
);

public sealed record ModHealthIssue(
    ModHealthSeverity Severity,
    string Category,
    string Location,
    string Message,
    string? Detail = null
)
{
    public string SeverityBadge => Severity switch
    {
        ModHealthSeverity.Error => "錯誤",
        ModHealthSeverity.Warning => "警告",
        ModHealthSeverity.Info => "資訊",
        _ => "正常"
    };

    public string SeverityLabel => Severity switch
    {
        ModHealthSeverity.Error => "錯誤",
        ModHealthSeverity.Warning => "警告",
        ModHealthSeverity.Info => "資訊",
        _ => "正常"
    };
}

public sealed record ModFileUsageRef(
    string SourceKind,
    string SourceName,
    string SourceFilePath,
    string Detail
);

public sealed record ModAssetInventoryItem(
    string RelativePath,
    string FullPath,
    string Category,
    long FileSizeBytes,
    bool IsUsed,
    bool IsWhitelisted,
    string? SystemNote,
    IReadOnlyList<ModFileUsageRef> UsedByRefs,
    ModVanillaStatus VanillaStatus = ModVanillaStatus.NoBaseline
)
{
    public string FileName => Path.GetFileName(FullPath);

    public string SizeDisplay => FileSizeBytes switch
    {
        < 1024 => $"{FileSizeBytes} B",
        < 1024 * 1024 => $"{FileSizeBytes / 1024.0:0.0} KB",
        _ => $"{FileSizeBytes / (1024.0 * 1024.0):0.00} MB"
    };

    public string VanillaStatusLabel => VanillaStatus switch
    {
        ModVanillaStatus.ModAdded => "Mod新增",
        ModVanillaStatus.VanillaModified => "原版已改",
        ModVanillaStatus.VanillaUnchanged => "原版未改",
        _ => string.Empty
    };

    public string StatusBadge
    {
        get
        {
            if (IsUsed) return "使用中";
            if (IsWhitelisted) return "白名單";
            return !string.IsNullOrEmpty(SystemNote) ? "疑似系統" : "未使用";
        }
    }

    public string UsageSummary
    {
        get
        {
            if (UsedByRefs.Count == 0)
                return string.IsNullOrEmpty(SystemNote) ? "未被任何設定引用" : SystemNote;

            var first = UsedByRefs[0];
            return UsedByRefs.Count == 1
                ? $"{first.SourceName} ({first.Detail})"
                : $"{first.SourceName} 等 {UsedByRefs.Count} 處";
        }
    }

    public string UsageTooltip
    {
        get
        {
            string vanillaTag = string.IsNullOrEmpty(VanillaStatusLabel) ? string.Empty : $"[{VanillaStatusLabel}] ";
            if (UsedByRefs.Count == 0)
                return vanillaTag + (string.IsNullOrEmpty(SystemNote) ? FullPath : $"{SystemNote}\n{FullPath}");

            var lines = UsedByRefs
                .Take(15)
                .Select(r => $"[{r.SourceKind}] {r.SourceName} — {r.Detail}");
            string suffix = UsedByRefs.Count > 15 ? $"\n...另有 {UsedByRefs.Count - 15} 處" : string.Empty;
            return vanillaTag + string.Join("\n", lines) + suffix;
        }
    }
}

public sealed record ModOidDepNode(
    int TargetOid,
    string TargetName,
    string TargetTypeLabel,
    int? ActionFrameId,
    int Depth,
    int SourceFrameId,
    bool Exists,
    bool IsCycle,
    string? TargetTxtPath,
    byte[]? ThumbnailBytes,
    bool IsReboundSelfRef = false
)
{
    public string IndentPrefix => Depth <= 1 ? string.Empty : new string(' ', (Depth - 1) * 4) + "↳ ";

    public string DisplayTitle => Exists
        ? $"{IndentPrefix}[{TargetOid}] {TargetName}"
        : $"{IndentPrefix}[{TargetOid}] (不存在的 OID)";

    public string ActionSummary
    {
        get
        {
            string act = ActionFrameId.HasValue ? $"action {ActionFrameId.Value}" : "預設 f0";
            string cycle = IsCycle ? "｜循環" : string.Empty;
            return $"f{SourceFrameId} 呼叫 → {act}{cycle}";
        }
    }
}

public sealed record ModReverseRefItem(
    string SourceKind,
    int? SourceObjectId,
    string SourceName,
    string SourceFileName,
    string SourceFilePath,
    string Detail
)
{
    public string SourceBadge => SourceObjectId.HasValue
        ? $"[{SourceKind} {SourceObjectId.Value}] {SourceName}"
        : $"[{SourceKind}] {SourceName}";
}

public sealed record ModNameConsistencyItem(
    string FieldKind,
    string TargetLabel,
    string CurrentValue,
    string ExpectedValue,
    bool IsMatch,
    bool IsAdvisoryOnly,
    string Detail,
    string? TargetFilePath,
    IReadOnlyList<string> SharedByFiles
)
{
    public string StatusBadge
    {
        get
        {
            if (IsMatch) return "一致";
            return IsAdvisoryOnly ? "參考" : "不符";
        }
    }

    public string SharedSummary => SharedByFiles.Count == 0
        ? "僅本物件使用"
        : $"共用：{string.Join("、", SharedByFiles.Take(2))}" + (SharedByFiles.Count > 2 ? $" 等 {SharedByFiles.Count} 檔" : string.Empty);

    public string SharedTooltip => SharedByFiles.Count == 0
        ? "僅目前物件引用此檔案"
        : "同時被以下檔案引用：\n" + string.Join("\n", SharedByFiles);
}

public sealed record ModObjectSheetRef(
    int StartPic,
    int EndPic,
    string RawRef,
    string? PngPath,
    string? JsonPath,
    bool PngExists,
    bool JsonExists,
    bool IsStanceSheet
);

public sealed record ModObjectSummary(
    int EntryIndex,
    int Id,
    int TypeCode,
    string TypeLabel,
    string FileRef,
    string? ResolvedTxtPath,
    bool FileExists,
    string ObjectName,
    string DataFileStem,
    string FormatLabel,
    int DataTxtLineIndex,
    int FrameCount,
    byte[]? ThumbnailBytes,
    IReadOnlyList<ModHealthIssue> HealthIssues,
    IReadOnlyList<ModNameConsistencyItem> ConsistencyItems,
    IReadOnlyList<ModObjectSheetRef> SheetRefs,
    IReadOnlyList<string> DirectAssetPaths,
    IReadOnlyList<ModOidDepNode> OutgoingOidNodes,
    IReadOnlyList<ModReverseRefItem> IncomingRefs,
    int ErrorCount,
    int WarningCount,
    int NameMismatchCount,
    ModVanillaStatus VanillaStatus = ModVanillaStatus.NoBaseline
)
{
    public bool HasIssues => ErrorCount > 0 || WarningCount > 0 || NameMismatchCount > 0;
    public bool IsModChangedOrAdded => VanillaStatus is ModVanillaStatus.ModAdded or ModVanillaStatus.VanillaModified;

    public string VanillaStatusLabel => VanillaStatus switch
    {
        ModVanillaStatus.ModAdded => "Mod新增",
        ModVanillaStatus.VanillaModified => "原版已改",
        ModVanillaStatus.VanillaUnchanged => "原版未改",
        _ => string.Empty
    };

    public string IssueSummaryBadge
    {
        get
        {
            if (ErrorCount == 0 && WarningCount == 0 && NameMismatchCount == 0)
                return "正常";

            var parts = new List<string>(3);
            if (ErrorCount > 0) parts.Add($"錯{ErrorCount}");
            if (WarningCount > 0) parts.Add($"警{WarningCount}");
            if (NameMismatchCount > 0) parts.Add($"名{NameMismatchCount}");
            return string.Join(" ", parts);
        }
    }

    public string Subtitle => $"ID {Id}｜{TypeLabel}｜{DataFileStem}";
}

public sealed record ModScanReport(
    bool IsValid,
    string Message,
    string AppRootDir,
    string DataTxtPath,
    string? StageTxtPath,
    IReadOnlyList<ModObjectSummary> Objects,
    IReadOnlyList<ModAssetInventoryItem> AllAssets,
    IReadOnlyList<ModAssetInventoryItem> OrphanAssets,
    IReadOnlyList<string> WhitelistRules,
    int TotalErrorCount,
    int TotalWarningCount,
    int TotalNameMismatchCount,
    int UsedAssetCount,
    int OrphanCount,
    ModVanillaBaselineSummary? BaselineSummary = null
);

public sealed record ModRenameRequest(
    int ObjectEntryIndex,
    string NewDataFileStem,
    string NewBmpName,
    bool RenameExclusiveSheets,
    bool FixJsonMetaAndKeys,
    bool AlsoUpdateSharedReferences
);

public sealed record ModRenamePlannedOp(
    string OperationKind,
    string TargetPath,
    string Description,
    bool HasConflict,
    string? ConflictDetail,
    string? SourceGroupKey = null
)
{
    public string ConflictBadge => HasConflict ? "衝突" : "變更";
}

public sealed record ModRenamePlan(
    bool CanExecute,
    string Summary,
    IReadOnlyList<ModRenamePlannedOp> Operations,
    IReadOnlyList<string> ConflictWarnings
);

public sealed record ModRenameResult(
    bool Success,
    string Message,
    int ModifiedFileCount,
    IReadOnlyList<string> Warnings
);

public sealed record ModBackupResult(
    bool Success,
    string Message,
    string BackupFolderPath,
    int MovedCount,
    IReadOnlyList<string> FailedMessages
);

public sealed record ModExportRequest(
    string TargetDir,
    bool ExportAllActive,
    IReadOnlyList<int> SelectedObjectEntryIndices,
    bool GenerateAnnotatedDataTxt,
    bool DeleteExclusiveSourceAfterExport,
    bool ExcludeUnchangedVanillaFiles = false
);

public sealed record ModExportResult(
    bool Success,
    string Message,
    string OutputDir,
    int ExportedObjectCount,
    int CopiedFileCount,
    int DeletedSourceFileCount,
    int RetainedSharedFileCount,
    IReadOnlyList<string> RetainedSharedNotes
);

public sealed record ModSpriteAnimFrame(
    int FrameId,
    int WaitTicks,
    int PixelWidth,
    int PixelHeight,
    byte[] BgraPremulPixels
);