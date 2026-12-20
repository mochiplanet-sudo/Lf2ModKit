using System.Windows.Controls;
using Lf2ModKit.App.Abstractions;

namespace Lf2ModKit.App.Modules.FrameEditor;

public sealed class FrameEditorModule : IToolModule
{
    public string Id => "frame-editor";
    public string Title => "影格與原始碼編輯";
    public string Description => "整合角色／氣功／道具預覽、框線拖拉、底部全寬原始碼與外部存檔熱重載";

    public UserControl CreateView() => new FrameEditorView();
}