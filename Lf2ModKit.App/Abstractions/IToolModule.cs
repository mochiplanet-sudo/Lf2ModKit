using System.Windows.Controls;

namespace Lf2ModKit.App.Abstractions;

public interface IToolModule
{
    string Id { get; }
    string Title { get; }
    string Description { get; }
    UserControl CreateView();
}