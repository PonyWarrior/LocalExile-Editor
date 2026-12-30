using Avalonia.Controls;

namespace LocalExile.Editor.App.Views;

public sealed partial class StructuredAssetInspectorView : UserControl
{
    public StructuredAssetInspectorView()
    {
        InitializeComponent();
    }

    public void FocusSearchBox()
    {
        FieldFilterBox.Focus();
        FieldFilterBox.SelectAll();
    }
}
