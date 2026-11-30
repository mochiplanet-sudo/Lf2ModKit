using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using Lf2ModKit.App.Abstractions;
using Lf2ModKit.App.Modules.AtlasBuilder;

namespace Lf2ModKit.App;

public partial class MainWindow : Window
{
    private readonly Dictionary<string, UserControl> _viewCache = new();
    private readonly List<IToolModule> _modules = new();

    public MainWindow()
    {
        InitializeComponent();

        // 以後每寫好一個新模組，就在這裡註冊一行：
        _modules.Add(new AtlasBuilderModule());
        // _modules.Add(new SheetPaddingModule());

        ModuleList.ItemsSource = _modules;
        if (_modules.Count > 0)
            ModuleList.SelectedIndex = 0;
    }

    private void ModuleList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ModuleList.SelectedItem is not IToolModule module)
            return;

        if (!_viewCache.TryGetValue(module.Id, out var view))
        {
            view = module.CreateView();
            _viewCache[module.Id] = view;
        }

        WorkspaceHost.Content = view;
    }
}