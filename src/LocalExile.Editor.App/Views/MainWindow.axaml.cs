using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using LocalExile.Editor.App.ViewModels;

namespace LocalExile.Editor.App.Views;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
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

        if (ctrl && shift && e.Key == Key.S)
        {
            vm.SaveAndHotReloadActiveViewCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (ctrl && !shift && e.Key == Key.S)
        {
            vm.SaveActiveView();
            e.Handled = true;
            return;
        }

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

        if (ctrl && !shift && e.Key == Key.Z)
        {
            vm.UndoCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if ((ctrl && !shift && e.Key == Key.Y) || (ctrl && shift && e.Key == Key.Z))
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
            vm.GraphEditor.RemoveSelectedNodeCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if ((!ctrl && !shift && e.Key == Key.F) || (ctrl && !shift && (e.Key == Key.D0 || e.Key == Key.NumPad0)))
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
        }
    }
}
