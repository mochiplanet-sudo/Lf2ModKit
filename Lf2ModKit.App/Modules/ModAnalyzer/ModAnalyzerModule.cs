using System.Windows.Controls;
using Lf2ModKit.App.Abstractions;

namespace Lf2ModKit.App.Modules.ModAnalyzer;

public sealed class ModAnalyzerModule : IToolModule
{
    public string Id => "mod-analyzer";
    public string Title => "資源關聯與健檢";
    public string Description => "雙向依賴追蹤、名稱一致性連動修復、進遊戲前健檢、孤兒清理、檔案反查與乾淨匯出";

    public UserControl CreateView() => new ModAnalyzerView();
}