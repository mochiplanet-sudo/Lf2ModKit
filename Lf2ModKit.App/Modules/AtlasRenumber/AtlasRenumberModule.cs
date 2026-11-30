using System.Windows.Controls;
using Lf2ModKit.App.Abstractions;

namespace Lf2ModKit.App.Modules.AtlasRenumber;

public sealed class AtlasRenumberModule : IToolModule
{
    public string Id => "atlas-renumber";
    public string Title => "JSON 現有檔案修改";
    public string Description => "修改既有 .json 的起始編號、前綴、格數裁切與尺寸重排";

    public UserControl CreateView() => new AtlasRenumberView();
}