using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Lf2ModKit.App.Abstractions;
using Lf2ModKit.App.Modules.AtlasBuilder;
using Lf2ModKit.App.Modules.AtlasRenumber;
using Lf2ModKit.App.Modules.LegacyConverter;
using Lf2ModKit.App.Modules.LegacySheetConverter;
using Lf2ModKit.App.Modules.SpriteBgRemover;
using Lf2ModKit.App.Modules.FrameInspector;
using Lf2ModKit.App.Modules.BgEditor;
using Lf2ModKit.App.Controls;
using Lf2ModKit.App.Modules.StageEditor;
using Lf2ModKit.App.Modules.CharacterEditor;
using Lf2ModKit.App.Modules.BallEditor;
using Lf2ModKit.App.Modules.WeaponEditor;
using Lf2ModKit.App.Modules.IdRegistry;
using Lf2ModKit.App.Modules.ModAnalyzer;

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

        // 建構子內註冊模組放這
        _modules.Add(new LegacyConverterModule());
        _modules.Add(new LegacySheetConverterModule());
        _modules.Add(new AtlasBuilderModule());
        _modules.Add(new AtlasRenumberModule());
        _modules.Add(new FrameInspectorModule());
        _modules.Add(new CharacterEditorModule());
        _modules.Add(new BallEditorModule());
        _modules.Add(new WeaponEditorModule());
        _modules.Add(new IdRegistryModule());
        _modules.Add(new ModAnalyzerModule());
        _modules.Add(new BgEditorModule());
        _modules.Add(new StageEditorModule());
        _modules.Add(new SpriteBgRemoverModule());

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