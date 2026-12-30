using System.Windows.Input;

namespace LocalExile.Editor.App.ViewModels;

public enum WorkspaceTabKind
{
    AssetsVfs,
    AssetDocument,
    DataTable,
    Graph,
    StructuredInspector,
    ItemCardEditor,
    ChangesSnapshots,
    SandboxRecipes,
    ModTools,
    LiveBridge,
    UndoDiff,
    McpStatus,
}

public sealed class WorkspaceTabItem : ViewModelBase
{
    private string _title;
    private bool _isDirty;
    private bool _isActive;

    public string Id { get; }
    public string? VirtualPath { get; }
    public WorkspaceTabKind Kind { get; }
    public bool CanClose { get; }
    public ICommand? CloseCommand { get; }

    public WorkspaceTabItem(
        string id,
        string title,
        WorkspaceTabKind kind,
        string? virtualPath = null,
        bool canClose = true,
        ICommand? closeCommand = null)
    {
        Id = id;
        _title = title;
        Kind = kind;
        VirtualPath = virtualPath;
        CanClose = canClose;
        CloseCommand = closeCommand;
    }

    public string Title
    {
        get => _title;
        set
        {
            if (SetField(ref _title, value))
            {
                OnPropertyChanged(nameof(DisplayTitle));
            }
        }
    }

    public bool IsDirty
    {
        get => _isDirty;
        set
        {
            if (SetField(ref _isDirty, value))
            {
                OnPropertyChanged(nameof(DisplayTitle));
            }
        }
    }

    public bool IsActive
    {
        get => _isActive;
        set => SetField(ref _isActive, value);
    }

    public string DisplayTitle => IsDirty ? $"{Title} *" : Title;
}
