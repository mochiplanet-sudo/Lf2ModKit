using System.Windows.Controls;
using Lf2ModKit.App.Abstractions;

namespace Lf2ModKit.App.Modules.StageEditor;

public sealed class StageEditorModule : IToolModule
{
    public string Id => "stage-editor";
    public string Title => "LF2R 闖關編輯器";
    public string Description => "依 _data.txt 對應地圖與角色 standing 站立圖，視覺化編輯 _stage.txt 波次與兵力配置";

    public UserControl CreateView() => new StageEditorView();
}