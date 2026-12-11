using System.Windows.Controls;
using Lf2ModKit.App.Abstractions;

namespace Lf2ModKit.App.Modules.WeaponEditor;

public sealed class WeaponEditorModule : IToolModule
{
    public string Id => "weapon-editor";
    public string Title => "道具編輯器";
    public string Description => "編輯 LF2 / LF2R 武器、重物、投擲道具與飲品 (type: 1 / 2 / 4 / 6)，支援 <wsl> 揮砍強度表、耐久與音效、多選直接改寫，以及匯入角色持武揮砍對位預覽。";

    public UserControl CreateView() => new WeaponEditorView();
}