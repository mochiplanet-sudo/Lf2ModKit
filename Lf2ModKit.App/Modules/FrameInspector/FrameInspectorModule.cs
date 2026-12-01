using System.Windows.Controls;
using Lf2ModKit.App.Abstractions;

namespace Lf2ModKit.App.Modules.FrameInspector;

public sealed class FrameInspectorModule : IToolModule
{
    public string Id => "frame-inspector";
    public string Title => "影格與判定框預覽";
    public string Description => "支援經典版與 LF2R 新版設定檔，載入圖集預覽影格去黑底效果與 center/bdy/itr/bp/w/c/o 座標。";

    public UserControl CreateView() => new FrameInspectorView();
}