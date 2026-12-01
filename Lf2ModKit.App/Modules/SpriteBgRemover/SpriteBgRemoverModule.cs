using System.Windows.Controls;
using Lf2ModKit.App.Abstractions;

namespace Lf2ModKit.App.Modules.SpriteBgRemover;

public sealed class SpriteBgRemoverModule : IToolModule
{
    public string Id => "sprite-bg-remover";
    public string Title => "黑底去背與去黑暈";
    public string Description => "純黑去背、鄰近色反推 Alpha 去黑暈、數值調參與放大框選局部覆寫";

    public UserControl CreateView() => new SpriteBgRemoverView();
}