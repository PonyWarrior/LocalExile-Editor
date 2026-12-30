using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using LocalExile.Editor.App.ViewModels;

namespace LocalExile.Editor.App.Views;

public sealed partial class GraphEditorView : UserControl
{
    private GraphViewModel? _subscribedVm;
    private bool _needsInitialFit = true;
    private double _lastAssetListWidth = 240.0;
    private double _lastInspectorWidth = 310.0;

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
            _subscribedVm.PropertyChanged -= OnVmPropertyChanged;
            _subscribedVm = null;
        }

        if (Vm is not null)
        {
            _subscribedVm = Vm;
            _subscribedVm.GraphLoaded += OnGraphLoaded;
            _subscribedVm.PropertyChanged += OnVmPropertyChanged;
            ApplyPaneColumnWidths(_subscribedVm.IsAssetListCollapsed, _subscribedVm.IsInspectorCollapsed);
            _needsInitialFit = true;
            TryFitToViewport();
        }
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_subscribedVm is null)
        {
            return;
        }

        if (e.PropertyName is nameof(GraphViewModel.IsAssetListCollapsed) or nameof(GraphViewModel.IsInspectorCollapsed))
        {
            ApplyPaneColumnWidths(_subscribedVm.IsAssetListCollapsed, _subscribedVm.IsInspectorCollapsed);
        }
    }

    private void ApplyPaneColumnWidths(bool assetListCollapsed, bool inspectorCollapsed)
    {
        if (GraphSplitGrid.ColumnDefinitions.Count < 5)
        {
            return;
        }

        ColumnDefinition leftCol = GraphSplitGrid.ColumnDefinitions[0];
        ColumnDefinition leftSplitter = GraphSplitGrid.ColumnDefinitions[1];
        ColumnDefinition rightSplitter = GraphSplitGrid.ColumnDefinitions[3];
        ColumnDefinition rightCol = GraphSplitGrid.ColumnDefinitions[4];

        if (assetListCollapsed)
        {
            if (leftCol.Width.IsAbsolute && leftCol.Width.Value >= 140)
            {
                _lastAssetListWidth = leftCol.Width.Value;
            }

            leftCol.MinWidth = 0;
            leftCol.Width = new GridLength(0);
            leftSplitter.Width = new GridLength(0);
        }
        else
        {
            leftCol.MinWidth = 170;
            leftCol.Width = new GridLength(Math.Clamp(_lastAssetListWidth, 170, 380));
            leftSplitter.Width = new GridLength(6);
        }

        if (inspectorCollapsed)
        {
            if (rightCol.Width.IsAbsolute && rightCol.Width.Value >= 180)
            {
                _lastInspectorWidth = rightCol.Width.Value;
            }

            rightCol.MinWidth = 0;
            rightCol.Width = new GridLength(0);
            rightSplitter.Width = new GridLength(0);
        }
        else
        {
            rightCol.MinWidth = 240;
            rightCol.Width = new GridLength(Math.Clamp(_lastInspectorWidth, 240, 460));
            rightSplitter.Width = new GridLength(6);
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
