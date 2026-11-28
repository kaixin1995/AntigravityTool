using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AntigravityManager.App.ViewModels;

namespace AntigravityManager.App.Views;

public partial class ConnectionsView : UserControl
{
    public ConnectionsView()
    {
        InitializeComponent();
    }

    private void OnHeaderSplitterDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is ConnectionsViewModel vm)
            vm.ResetColumnWidthsCommand.Execute(null);
    }
}
