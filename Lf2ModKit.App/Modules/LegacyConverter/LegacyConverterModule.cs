using System.Windows.Controls;
using Lf2ModKit.App.Abstractions;

namespace Lf2ModKit.App.Modules.LegacyConverter;

public sealed class LegacyConverterModule : IToolModule
{
    public string Id => "legacy-converter";
    public string Title => "舊版資料轉 LF2R";
    public string Description => "將經典版 LF2 角色、氣功與武器設定檔 (.txt) 轉換為 LF2 Remastered 格式。";

    public UserControl CreateView() => new LegacyConverterView();
}