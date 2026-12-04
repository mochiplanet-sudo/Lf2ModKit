using System.Windows.Controls;
using Lf2ModKit.App.Abstractions;

namespace Lf2ModKit.App.Modules.BgEditor;

public sealed class BgEditorModule : IToolModule
{
    public string Id => "bg-editor";
    public string Title => "LF2R 地圖編輯器";
    public string Description => "預覽 bg_x3.txt 視差、Loop、動畫幀與 Z 軸範圍並編輯圖層設定";

    public UserControl CreateView() => new BgEditorView();
}