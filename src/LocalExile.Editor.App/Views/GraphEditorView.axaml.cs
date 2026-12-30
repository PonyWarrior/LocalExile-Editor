using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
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
        else if (e.PropertyName == nameof(GraphViewModel.IsQuickAddOpen) && _subscribedVm.IsQuickAddOpen)
        {
            Dispatcher.UIThread.Post(() =>
            {
                QuickAddSearchBox.Focus();
                QuickAddSearchBox.SelectAll();
            });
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

    private void OnQuickAddKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is null)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Enter:
                Vm.CommitQuickAdd();
                GraphCanvas.Focus();
                e.Handled = true;
                break;

            case Key.Escape:
                Vm.CloseQuickAdd();
                GraphCanvas.Focus();
                e.Handled = true;
                break;

            case Key.Down when Vm.QuickAddItems.Count > 0:
            {
                int idx = Vm.SelectedQuickAddItem is null ? -1 : Vm.QuickAddItems.IndexOf(Vm.SelectedQuickAddItem);
                int next = (idx + 1) % Vm.QuickAddItems.Count;
                Vm.SelectedQuickAddItem = Vm.QuickAddItems[next];
                QuickAddListBox.ScrollIntoView(Vm.SelectedQuickAddItem);
                e.Handled = true;
                break;
            }

            case Key.Up when Vm.QuickAddItems.Count > 0:
            {
                int idx = Vm.SelectedQuickAddItem is null ? 0 : Vm.QuickAddItems.IndexOf(Vm.SelectedQuickAddItem);
                int prev = (idx - 1 + Vm.QuickAddItems.Count) % Vm.QuickAddItems.Count;
                Vm.SelectedQuickAddItem = Vm.QuickAddItems[prev];
                QuickAddListBox.ScrollIntoView(Vm.SelectedQuickAddItem);
                e.Handled = true;
                break;
            }
        }
    }

    private void OnQuickAddItemTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is not null && Vm.SelectedQuickAddItem is not null)
        {
            Vm.CommitQuickAdd(Vm.SelectedQuickAddItem);
            GraphCanvas.Focus();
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
