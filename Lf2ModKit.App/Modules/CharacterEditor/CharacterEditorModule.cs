using System.Windows.Controls;
using Lf2ModKit.App.Abstractions;

namespace Lf2ModKit.App.Modules.CharacterEditor;

public sealed class CharacterEditorModule : IToolModule
{
    public string Id => "character-editor";

    public string Title => "角色影格編輯器";

    public string Description => "編輯單一角色／物件影格的中心、bdy/itr 判定框與點位，並支援範例武器 wpoint 疊加對位與局部回寫 .txt。";

    public UserControl CreateView() => new CharacterEditorView();
}