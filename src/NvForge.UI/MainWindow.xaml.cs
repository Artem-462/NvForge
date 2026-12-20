using NvForge.UI.ViewModels;
using Wpf.Ui.Controls;

namespace NvForge.UI;

public partial class MainWindow : FluentWindow
{
    private readonly MainViewModel _viewModel;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        Closing += (_, _) => _viewModel.EnsureSafeHardwareShutdown();
    }
}
