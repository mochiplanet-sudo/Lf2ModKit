using System.Windows.Controls;
using Lf2ModKit.App.Abstractions;

namespace Lf2ModKit.App.Modules.BallEditor;

public sealed class BallEditorModule : IToolModule
{
    public string Id => "ball-editor";
    public string Title => "氣功編輯器";
    public string Description => "編輯 LF2 / LF2R 氣功與飛行道具檔 (type: 3)，支援音效、階段流轉、模擬位移、角色發招動作連動播放與對位設定。";

    public UserControl CreateView() => new BallEditorView();
}