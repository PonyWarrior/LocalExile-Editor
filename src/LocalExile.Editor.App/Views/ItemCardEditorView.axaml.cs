using Avalonia.Controls;

namespace LocalExile.Editor.App.Views;

public sealed partial class ItemCardEditorView : UserControl
{
    public ItemCardEditorView()
    {
        InitializeComponent();
    }

    public void FocusSearchBox()
    {
        CardSearchBox.Focus();
        CardSearchBox.SelectAll();
    }
}
