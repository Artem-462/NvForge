using System.Windows;
using System.Windows.Controls;
using NvForge.UI.ViewModels;

namespace NvForge.UI.Views;

public partial class ExperimentalLabView : UserControl
{
    public ExperimentalLabView()
    {
        InitializeComponent();
    }

    private void OnSparklineCanvasSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is FrameworkElement element && element.DataContext is ExperimentalLabViewModel vm)
        {
            vm.UpdateSparklineCanvasSize(e.NewSize.Width, e.NewSize.Height);
        }
    }

    private void OnBenchmarkChartCanvasSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is FrameworkElement element && element.DataContext is BenchmarkVerifierViewModel vm)
        {
            vm.UpdateChartCanvasSize(e.NewSize.Width, e.NewSize.Height);
        }
    }
}
