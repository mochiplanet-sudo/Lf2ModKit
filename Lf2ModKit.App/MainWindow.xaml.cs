using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Lf2ModKit.App.Abstractions;
using Lf2ModKit.App.Modules.AtlasBuilder;
using Lf2ModKit.App.Modules.AtlasRenumber;

namespace Lf2ModKit.App;

public partial class MainWindow : Window
{
    private readonly Dictionary<string, UserControl> _viewCache = new();
    private readonly List<IToolModule> _modules = new();

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public MainWindow()
    {
        InitializeComponent();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int useDark = 1;
            DwmSetWindowAttribute(hwnd, 20, ref useDark, sizeof(int));
        };

        _modules.Add(new AtlasBuilderModule());
        _modules.Add(new AtlasRenumberModule());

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