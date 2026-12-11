using System.Windows.Controls;
using Lf2ModKit.App.Abstractions;

namespace Lf2ModKit.App.Modules.IdRegistry;

public sealed class IdRegistryModule : IToolModule
{
    public string Id => "id-registry";
    public string Title => "ID 與 oid 檢查";
    public string Description => "掃描 _data.txt 與物件檔的 id / oid 撞號檢查並同步修改";

    public UserControl CreateView() => new IdRegistryView();
}