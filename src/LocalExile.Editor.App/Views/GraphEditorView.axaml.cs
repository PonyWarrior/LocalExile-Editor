using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using LocalExile.Editor.App.ViewModels;

namespace LocalExile.Editor.App.Views;

public sealed partial class GraphEditorView : UserControl
{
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
        if (Vm is not null && e.NewSize.Width > 32 && e.NewSize.Height > 32)
        {
            Vm.UpdateViewportSize(e.NewSize.Width, e.NewSize.Height);
            if (_needsInitialFit)
            {
                if (TryFitToViewport())
                {
                    _needsInitialFit = false;
                }
            }
        }
    }

    private void OnFitViewClicked(object? sender, RoutedEventArgs e)
    {
        TryFitToViewport();
    }

    public void FitView()
    {
        if (!TryFitToViewport())
        {
            Vm?.FitToCurrentViewport();
        }
    }

    public void FocusSearchBox()
    {
        NodeSearchBox.Focus();
        NodeSearchBox.SelectAll();
    }

    private void OnNodeSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Vm is not null)
        {
            Vm.SearchNodes();
            e.Handled = true;
        }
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
}
