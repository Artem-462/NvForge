using NvForge.UI.ViewModels;
using Wpf.Ui.Controls;

namespace NvForge.UI;

public partial class MainWindow : FluentWindow
{
    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
