using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using LocalExile.Editor.App.ViewModels;

namespace LocalExile.Editor.App.Views;

public sealed partial class LiveConsoleView : UserControl
{
    private LiveConsoleViewModel? _subscribedVm;

    public LiveConsoleView()
    {
        InitializeComponent();
        DataContextChanged += OnViewDataContextChanged;
    }

    public void FocusSearchBox()
    {
        ConsoleSearchBox?.Focus();
        ConsoleSearchBox?.SelectAll();
    }

    private void OnViewDataContextChanged(object? sender, EventArgs e)
    {
        if (_subscribedVm is not null)
        {
            _subscribedVm.EntryAppended -= OnEntryAppended;
            _subscribedVm = null;
        }

        if (DataContext is LiveConsoleViewModel vm)
        {
            _subscribedVm = vm;
            _subscribedVm.EntryAppended += OnEntryAppended;
        }
    }

    private void OnEntryAppended(object? sender, LiveLogEntry entry)
    {
        if (_subscribedVm is { IsAutoScrollEnabled: true } && ConsoleLogList is not null)
        {
            ConsoleLogList.ScrollIntoView(entry);
        }
    }

    private void OnGmCommandKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not LiveConsoleViewModel vm)
        {
            return;
        }

        if (e.Key == Key.Up)
        {
            vm.NavigateCommandHistoryUp();
            GmCommandBox.CaretIndex = GmCommandBox.Text?.Length ?? 0;
            e.Handled = true;
        }
        else if (e.Key == Key.Down)
        {
            vm.NavigateCommandHistoryDown();
            GmCommandBox.CaretIndex = GmCommandBox.Text?.Length ?? 0;
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            if (vm.SendGmCommand.CanExecute(null))
            {
                vm.SendGmCommand.Execute(null);
            }

            e.Handled = true;
        }
    }

    private async void OnCopyFilteredClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not LiveConsoleViewModel vm)
        {
            return;
        }

        string text = vm.BuildFilteredCopyText();
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        TopLevel? top = TopLevel.GetTopLevel(this);
        if (top?.Clipboard is not null)
        {
            await top.Clipboard.SetTextAsync(text);
        }
    }
}
