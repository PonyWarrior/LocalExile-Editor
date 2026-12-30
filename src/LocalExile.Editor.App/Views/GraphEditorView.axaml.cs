using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using LocalExile.Editor.App.ViewModels;

namespace LocalExile.Editor.App.Views;

public sealed partial class GraphEditorView : UserControl
{
    private bool _isPanning;
    private Point _lastPanPoint;

    private GraphNodeViewModel? _draggingNode;
    private Point _dragStartPointer;
    private double _dragStartNodeX;
    private double _dragStartNodeY;
    private bool _nodeMoved;
    private GraphViewModel? _subscribedVm;
    private bool _needsInitialFit = true;

    public GraphEditorView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private GraphViewModel? Vm => DataContext as GraphViewModel;

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_subscribedVm is not null)
        {
            _subscribedVm.GraphLoaded -= OnGraphLoaded;
            _subscribedVm = null;
        }

        if (Vm is not null)
        {
            _subscribedVm = Vm;
            _subscribedVm.GraphLoaded += OnGraphLoaded;
            _needsInitialFit = true;
            TryFitToViewport();
        }
    }

    private void OnGraphLoaded(object? sender, EventArgs e)
    {
        if (!TryFitToViewport())
        {
            _needsInitialFit = true;
        }
    }

    private void OnViewportSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_needsInitialFit && e.NewSize.Width > 32 && e.NewSize.Height > 32)
        {
            if (TryFitToViewport())
            {
                _needsInitialFit = false;
            }
        }
    }

    private void OnFitViewClicked(object? sender, RoutedEventArgs e)
    {
        TryFitToViewport();
    }

    private bool TryFitToViewport()
    {
        if (Vm is null || CanvasViewport.Bounds.Width <= 32 || CanvasViewport.Bounds.Height <= 32)
        {
            return false;
        }

        Vm.FitToView(CanvasViewport.Bounds.Width, CanvasViewport.Bounds.Height);
        _needsInitialFit = false;
        return true;
    }

    private void OnViewportPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (Vm is null || _draggingNode is not null)
        {
            return;
        }

        _isPanning = true;
        _lastPanPoint = e.GetPosition(CanvasViewport);
        e.Pointer.Capture(CanvasViewport);
    }

    private void OnViewportPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isPanning || Vm is null)
        {
            return;
        }

        Point current = e.GetPosition(CanvasViewport);
        Vm.PanBy(current.X - _lastPanPoint.X, current.Y - _lastPanPoint.Y);
        _lastPanPoint = current;
    }

    private void OnViewportPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_isPanning)
        {
            _isPanning = false;
            e.Pointer.Capture(null);
        }
    }

    private void OnViewportPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _isPanning = false;
    }

    private void OnViewportPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (Vm is null)
        {
            return;
        }

        double factor = e.Delta.Y > 0 ? 1.12 : 1.0 / 1.12;
        Vm.Zoom *= factor;
        e.Handled = true;
    }

    private void OnNodePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (Vm is null || sender is not Control control || control.DataContext is not GraphNodeViewModel node)
        {
            return;
        }

        Vm.SelectedNode = node;
        _draggingNode = node;
        _dragStartPointer = e.GetPosition(CanvasViewport);
        _dragStartNodeX = node.X;
        _dragStartNodeY = node.Y;
        _nodeMoved = false;
        e.Pointer.Capture(control);
        e.Handled = true;
    }

    private void OnNodePointerMoved(object? sender, PointerEventArgs e)
    {
        if (Vm is null || _draggingNode is null)
        {
            return;
        }

        Point current = e.GetPosition(CanvasViewport);
        double dx = (current.X - _dragStartPointer.X) / Math.Max(0.1, Vm.Zoom);
        double dy = (current.Y - _dragStartPointer.Y) / Math.Max(0.1, Vm.Zoom);
        if (Math.Abs(dx) > 0.5 || Math.Abs(dy) > 0.5)
        {
            _nodeMoved = true;
            Vm.DragNodeTo(_draggingNode, _dragStartNodeX + dx, _dragStartNodeY + dy);
        }

        e.Handled = true;
    }

    private void OnNodePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_draggingNode is null)
        {
            return;
        }

        GraphNodeViewModel node = _draggingNode;
        _draggingNode = null;
        e.Pointer.Capture(null);

        if (_nodeMoved && Vm is not null)
        {
            Vm.CommitNodeMove(node);
        }

        _nodeMoved = false;
        e.Handled = true;
    }

    private void OnNodePointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_draggingNode is not null)
        {
            if (_nodeMoved && Vm is not null)
            {
                Vm.DragNodeTo(_draggingNode, _dragStartNodeX, _dragStartNodeY);
            }

            _draggingNode = null;
            _nodeMoved = false;
        }
    }
}
