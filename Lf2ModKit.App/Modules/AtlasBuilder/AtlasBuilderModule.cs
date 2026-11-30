using System.Windows.Controls;
using Lf2ModKit.App.Abstractions;

namespace Lf2ModKit.App.Modules.AtlasBuilder;

public sealed class AtlasBuilderModule : IToolModule
{
    public string Id => "atlas-builder";
    public string Title => "LF2R 圖集與宣告";
    public string Description => "即時格線預覽、尺寸防呆並輸出 .json 與 .txt 宣告行";

    public UserControl CreateView() => new AtlasBuilderView();
}