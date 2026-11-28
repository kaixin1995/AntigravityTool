using System.Windows;
using System.Windows.Controls;

namespace AntigravityManager.App.Views;

public partial class SettingsView : UserControl
{
    public SettingsView() => InitializeComponent();

    private void OnManageQuickLaunchClick(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow main)
            main.OpenQuickLaunchManagerDialog();
    }
}
