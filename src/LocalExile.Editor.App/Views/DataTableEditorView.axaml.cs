using Avalonia.Controls;

namespace LocalExile.Editor.App.Views;

public sealed partial class DataTableEditorView : UserControl
{
    public DataTableEditorView()
    {
        InitializeComponent();
    }

    public void FocusSearchBox()
    {
        RowFilterBox.Focus();
        RowFilterBox.SelectAll();
    }
}
