using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NvForge.UI.ViewModels;

namespace NvForge.UI.Views;

public partial class ExperimentalLabView : UserControl
{
    private FanCurvePointViewModel? _draggingPoint;
    private Canvas? _activeCurveCanvas;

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

    private void OnFanCurveCanvasSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is FrameworkElement element && element.DataContext is PowerFanTuningViewModel vm)
        {
            vm.UpdateGraphCanvasSize(e.NewSize.Width, e.NewSize.Height);
        }
    }

    private void OnCurvePointMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement element &&
            element.DataContext is FanCurvePointViewModel point &&
            FindParentCanvas(element) is Canvas canvas)
        {
            _draggingPoint = point;
            _activeCurveCanvas = canvas;
            element.CaptureMouse();
            e.Handled = true;
        }
    }

    private void OnCurvePointMouseMove(object sender, MouseEventArgs e)
    {
        if (_draggingPoint is null || _activeCurveCanvas is null)
        {
            return;
        }

        if (_activeCurveCanvas.DataContext is PowerFanTuningViewModel vm)
        {
            Point pos = e.GetPosition(_activeCurveCanvas);
            vm.DragCurvePoint(_draggingPoint, pos.X, pos.Y);
            e.Handled = true;
        }
    }

    private void OnCurvePointMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement element && element.IsMouseCaptured)
        {
            element.ReleaseMouseCapture();
        }

        _draggingPoint = null;
        _activeCurveCanvas = null;
        e.Handled = true;
    }

    private void OnCurvePointLostMouseCapture(object sender, MouseEventArgs e)
    {
        _draggingPoint = null;
        _activeCurveCanvas = null;
    }

    private static Canvas? FindParentCanvas(DependencyObject child)
    {
        DependencyObject? current = child;
        while (current is not null)
        {
            if (current is Canvas canvas && string.Equals(canvas.Name, "FanCurveCanvas", StringComparison.Ordinal))
            {
                return canvas;
            }

            current = System.Windows.Media.VisualTreeHelper.GetParent(current);
        }

        return null;
    }
}
