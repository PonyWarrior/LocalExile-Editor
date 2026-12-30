using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using LocalExile.Editor.App.ViewModels;

namespace LocalExile.Editor.App.Views;

public sealed partial class ModPackagerView : UserControl
{
    public ModPackagerView()
    {
        InitializeComponent();
    }

    private async void OnCopyPackagerOutputClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ModPackagerViewModel vm || string.IsNullOrEmpty(vm.PackagerOutputPreview))
        {
            return;
        }

        TopLevel? top = TopLevel.GetTopLevel(this);
        if (top?.Clipboard is not null)
        {
            await top.Clipboard.SetTextAsync(vm.PackagerOutputPreview);
        }
    }
}
