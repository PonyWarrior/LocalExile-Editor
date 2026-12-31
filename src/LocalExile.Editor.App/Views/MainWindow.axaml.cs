using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using LocalExile.Editor.App.ViewModels;

namespace LocalExile.Editor.App.Views;

public sealed partial class MainWindow : Window
{
    private MainWindowViewModel? _subscribedVm;
    private double _lastExpandedNavWidth = 244.0;

    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += OnMainDataContextChanged;
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
    }

    private void OnMainDataContextChanged(object? sender, EventArgs e)
    {
        if (_subscribedVm is not null)
        {
            _subscribedVm.PropertyChanged -= OnVmPropertyChanged;
            _subscribedVm.CommandPalette.PropertyChanged -= OnCommandPalettePropertyChanged;
            _subscribedVm = null;
        }

        if (DataContext is MainWindowViewModel vm)
        {
            _subscribedVm = vm;
            _subscribedVm.PropertyChanged += OnVmPropertyChanged;
            _subscribedVm.CommandPalette.PropertyChanged += OnCommandPalettePropertyChanged;
            ApplyNavRailColumnWidth(vm.IsNavRailCollapsed);
        }
    }

    private void OnCommandPalettePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CommandPaletteViewModel.IsOpen)
            && _subscribedVm is { CommandPalette.IsOpen: true })
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                CommandPaletteSearchBox?.Focus();
                CommandPaletteSearchBox?.SelectAll();
            });
        }
    }

    private void OnCommandPaletteBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ReferenceEquals(e.Source, sender) && DataContext is MainWindowViewModel vm)
        {
            vm.CommandPalette.Close();
        }
    }

    private void OnCommandPaletteItemDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm && vm.CommandPalette.IsOpen)
        {
            vm.CommandPalette.ExecuteSelected();
        }
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.IsNavRailCollapsed) && _subscribedVm is not null)
        {
            ApplyNavRailColumnWidth(_subscribedVm.IsNavRailCollapsed);
        }
    }

    private void ApplyNavRailColumnWidth(bool collapsed)
    {
        if (ShellSplitGrid.ColumnDefinitions.Count < 2)
        {
            return;
        }

        ColumnDefinition navCol = ShellSplitGrid.ColumnDefinitions[0];
        ColumnDefinition splitterCol = ShellSplitGrid.ColumnDefinitions[1];

        if (collapsed)
        {
            if (navCol.Width.IsAbsolute && navCol.Width.Value >= 120)
            {
                _lastExpandedNavWidth = navCol.Width.Value;
            }

            navCol.MinWidth = 0;
            navCol.Width = new GridLength(0);
            splitterCol.Width = new GridLength(0);
        }
        else
        {
            navCol.MinWidth = 170;
            navCol.Width = new GridLength(Math.Clamp(_lastExpandedNavWidth, 170, 360));
            splitterCol.Width = new GridLength(6);
        }
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        bool alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        if (alt)
        {
            return;
        }

        // Ctrl+K toggles the Command Palette from anywhere.
        if (ctrl && !shift && e.Key == Key.K)
        {
            if (vm.CommandPalette.IsOpen)
            {
                vm.CommandPalette.Close();
            }
            else
            {
                vm.CommandPalette.Open();
            }

            e.Handled = true;
            return;
        }

        // Keyboard navigation while Command Palette is open.
        if (vm.CommandPalette.IsOpen)
        {
            if (e.Key == Key.Escape)
            {
                vm.CommandPalette.Close();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Down)
            {
                vm.CommandPalette.MoveSelectionDown();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Up)
            {
                vm.CommandPalette.MoveSelectionUp();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Enter)
            {
                vm.CommandPalette.ExecuteSelected();
                e.Handled = true;
                return;
            }

            return;
        }

        // Ctrl+F focuses the active view's search input.
        if (ctrl && !shift && e.Key == Key.F)
        {
            FocusActiveSearchBox(vm);
            e.Handled = true;
            return;
        }

        bool inEditableText = IsEditableTextInputFocused(e.Source);
        if (inEditableText)
        {
            return;
        }

        // Ctrl+Shift+Z alternate Redo binding alongside XAML KeyBindings (Ctrl+S, Ctrl+Shift+S, Ctrl+Z, Ctrl+Y, Ctrl+W).
        if (ctrl && shift && e.Key == Key.Z)
        {
            vm.RedoCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (!vm.IsGraphsLayoutsSelected)
        {
            return;
        }

        if (!ctrl && !shift && e.Key == Key.Delete)
        {
            if (vm.GraphEditor.DeleteSelection())
            {
                e.Handled = true;
            }

            return;
        }

        if (ctrl && !shift && e.Key == Key.C)
        {
            if (vm.GraphEditor.CopySelection())
            {
                e.Handled = true;
            }

            return;
        }

        if (ctrl && !shift && e.Key == Key.V)
        {
            if (vm.GraphEditor.PasteSelection())
            {
                e.Handled = true;
            }

            return;
        }

        if (ctrl && !shift && e.Key == Key.D)
        {
            if (vm.GraphEditor.DuplicateSelection())
            {
                e.Handled = true;
            }

            return;
        }

        if ((!ctrl && shift && e.Key == Key.F) || (ctrl && !shift && (e.Key == Key.D0 || e.Key == Key.NumPad0)))
        {
            GraphEditorViewControl.FitView();
            e.Handled = true;
            return;
        }

        if (ctrl && (e.Key == Key.OemPlus || e.Key == Key.Add))
        {
            vm.GraphEditor.ZoomInCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (ctrl && (e.Key == Key.OemMinus || e.Key == Key.Subtract))
        {
            vm.GraphEditor.ZoomOutCommand.Execute(null);
            e.Handled = true;
        }
    }

    private bool IsEditableTextInputFocused(object? source)
    {
        if (source is TextBox sourceTb && !sourceTb.IsReadOnly)
        {
            return true;
        }

        if (FocusManager?.GetFocusedElement() is TextBox focusedTb && !focusedTb.IsReadOnly)
        {
            return true;
        }

        return false;
    }

    private void FocusActiveSearchBox(MainWindowViewModel vm)
    {
        switch (vm.ActiveSection)
        {
            case EditorWorkspaceSection.GraphsLayouts:
                GraphEditorViewControl.FocusSearchBox();
                break;

            case EditorWorkspaceSection.AssetsVfs:
                VfsSearchBox.Focus();
                VfsSearchBox.SelectAll();
                break;

            case EditorWorkspaceSection.DataSqlite:
                DataTableViewControl.FocusSearchBox();
                break;

            case EditorWorkspaceSection.ObjectsGeal:
                StructuredInspectorViewControl.FocusSearchBox();
                break;

            case EditorWorkspaceSection.LiveConsole:
                LiveConsoleViewControl.FocusSearchBox();
                break;
        }
    }

    private async void OnCopyPreviewTextClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm || string.IsNullOrEmpty(vm.AssetPreviewText))
        {
            return;
        }

        if (Clipboard is not null)
        {
            await Clipboard.SetTextAsync(vm.AssetPreviewText);
        }
    }

    private async void OnCopyDocumentTextClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm || string.IsNullOrEmpty(vm.DocumentText))
        {
            return;
        }

        if (Clipboard is not null)
        {
            await Clipboard.SetTextAsync(vm.DocumentText);
        }
    }
}
