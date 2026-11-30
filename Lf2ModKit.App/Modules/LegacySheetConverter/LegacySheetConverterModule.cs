using System.Windows.Controls;
using Lf2ModKit.App.Abstractions;

namespace Lf2ModKit.App.Modules.LegacySheetConverter;

public sealed class LegacySheetConverterModule : IToolModule
{
    public string Id => "legacy-sheet-converter";
    public string Title => "舊版圖排版轉 LF2R";
    public string Description => "移除舊版右下分隔線並重新拼格輸出 PNG（支援可選四邊留白與重排欄數）";

    public UserControl CreateView() => new LegacySheetConverterView();
}