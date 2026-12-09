using System.Globalization;
using System.Windows;
using System.Windows.Input;
using Lf2ModKit.Core.BallEditor;

namespace Lf2ModKit.App.Modules.BallEditor;

public partial class NewBallActionWindow : Window
{
    public string ActionName { get; private set; } = "custom_move";
    public int StartId { get; private set; } = 50;
    public int FrameCount { get; private set; } = 4;
    public BallActionPreset SelectedPreset { get; private set; } = BallActionPreset.BurstDisappear;

    public NewBallActionWindow(int suggestedStartId)
    {
        InitializeComponent();
        TxtStartId.Text = suggestedStartId.ToString(CultureInfo.InvariantCulture);
        Loaded += (_, _) =>
        {
            TxtActionName.Focus();
            TxtActionName.SelectAll();
        };
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            TryConfirm();
            e.Handled = true;
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void BtnConfirm_Click(object sender, RoutedEventArgs e) => TryConfirm();

    private void TryConfirm()
    {
        if (!int.TryParse(TxtStartId.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int startId) || startId < 0)
        {
            MessageBox.Show("起始影格必須為大於或等於 0 的整數。", "輸入無效", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!int.TryParse(TxtFrameCount.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int count) || count < 1 || count > 32)
        {
            MessageBox.Show("影格數必須介於 1 到 32 之間。", "輸入無效", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        ActionName = string.IsNullOrWhiteSpace(TxtActionName.Text) ? "custom_move" : TxtActionName.Text.Trim();
        StartId = startId;
        FrameCount = count;
        SelectedPreset = RbFlying.IsChecked == true
            ? BallActionPreset.FlyingLoop
            : (RbStationary.IsChecked == true ? BallActionPreset.StationaryLoop : BallActionPreset.BurstDisappear);

        DialogResult = true;
        Close();
    }
}