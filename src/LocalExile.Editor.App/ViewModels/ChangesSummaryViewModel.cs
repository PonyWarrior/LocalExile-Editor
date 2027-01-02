using System.Collections.ObjectModel;
using System.Windows.Input;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;

namespace LocalExile.Editor.App.ViewModels;

public sealed class ChangedFileItemViewModel : ViewModelBase
{
    public ChangedFileItemViewModel(
        WorkspaceFileChangeSummary summary,
        Action<string> onRevert,
        Action<string> onOpen,
        Action<string>? onExportDatPatch = null)
    {
        Summary = summary;
        RevertCommand = new RelayCommand(() => onRevert(summary.VirtualPath), () => summary.CanRevertToStock);
        OpenCommand = new RelayCommand(() => onOpen(summary.VirtualPath));
        IsDatFile = summary.VirtualPath.EndsWith(".datc64", StringComparison.OrdinalIgnoreCase);
        ExportDatPatchCommand = new RelayCommand(() => onExportDatPatch?.Invoke(summary.VirtualPath), () => IsDatFile && onExportDatPatch is not null);
    }

    public WorkspaceFileChangeSummary Summary { get; }
    public bool IsDatFile { get; }
    public ICommand ExportDatPatchCommand { get; }
    public string VirtualPath => Summary.VirtualPath;
    public string FileName => Summary.FileName;
    public string ChangeKind => Summary.ChangeKind;
    public string SummaryLine => Summary.SummaryLine;
    public IReadOnlyList<string> Bullets => Summary.Bullets;
    public bool CanRevertToStock => Summary.CanRevertToStock;
    public ReloadImpactClassification ReloadImpact => Summary.ReloadImpact;
    public string ReloadBadgeText => ReloadImpact.BadgeText;
    public string ReloadBadgeTooltip => ReloadImpact.Reason;
    public bool IsHotReloadable => ReloadImpact.IsHotReloadable;
    public bool RequiresClientRestart => ReloadImpact.RequiresClientRestart;
    public bool RequiresServerRestart => ReloadImpact.RequiresServerRestart;
    public ICommand RevertCommand { get; }
    public ICommand OpenCommand { get; }
}

public sealed class SnapshotItemViewModel : ViewModelBase
{
    public SnapshotItemViewModel(
        WorkspaceSnapshotInfo info,
        Action<string> onRestore,
        Action<string> onDelete)
    {
        Info = info;
        RestoreCommand = new RelayCommand(() => onRestore(info.Id));
        DeleteCommand = new RelayCommand(() => onDelete(info.Id));
    }

    public WorkspaceSnapshotInfo Info { get; }
    public string Id => Info.Id;
    public string Name => Info.Name;
    public string DisplayText => Info.DisplayText;
    public ICommand RestoreCommand { get; }
    public ICommand DeleteCommand { get; }
}

/// <summary>
/// ViewModel for the "What Changed?" human-readable diff and Named Workspace Snapshots panel.
/// </summary>
public sealed class ChangesSummaryViewModel : ViewModelBase
{
    private readonly IAssetService _assets;
    private readonly Action _onWorkspaceChanged;
    private readonly Action<string> _onOpenFile;
    private readonly Action<string?>? _onExportDatPatch;
    private readonly ServerPassiveSyncService? _serverPassiveSync;
    private readonly RelayCommand _restoreRevisionCommand;

    private string _newSnapshotName = string.Empty;
    private string _statusMessage = "Review modified workspace files or save/restore named snapshots.";
    private bool _isConfirmingResetAll;
    private ChangedFileItemViewModel? _selectedChangedFile;
    private RevisionEntry? _selectedRevision;

    public ChangesSummaryViewModel(
        IAssetService assets,
        Action onWorkspaceChanged,
        Action<string> onOpenFile,
        ServerPassiveSyncService? serverPassiveSync = null,
        Action<string?>? onExportDatPatch = null)
    {
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
        _onWorkspaceChanged = onWorkspaceChanged ?? throw new ArgumentNullException(nameof(onWorkspaceChanged));
        _onOpenFile = onOpenFile ?? throw new ArgumentNullException(nameof(onOpenFile));
        _serverPassiveSync = serverPassiveSync;
        _onExportDatPatch = onExportDatPatch;

        RefreshCommand = new RelayCommand(Refresh);
        CreateSnapshotCommand = new RelayCommand(CreateSnapshot);
        ExportDatPatchCommand = new RelayCommand(() => _onExportDatPatch?.Invoke(null));
        RequestResetAllCommand = new RelayCommand(() => IsConfirmingResetAll = true);
        CancelResetAllCommand = new RelayCommand(() => IsConfirmingResetAll = false);
        ConfirmResetAllCommand = new RelayCommand(ExecuteResetAllToStock);
        RefreshRevisionsCommand = new RelayCommand(RefreshRevisions);
        _restoreRevisionCommand = new RelayCommand(RestoreSelectedRevision, () => CanRestoreRevision);
        RestoreRevisionCommand = _restoreRevisionCommand;
    }

    public ObservableCollection<ChangedFileItemViewModel> ChangedFiles { get; } = [];
    public ObservableCollection<SnapshotItemViewModel> Snapshots { get; } = [];
    public ObservableCollection<RevisionEntry> Revisions { get; } = [];

    public ICommand RefreshCommand { get; }
    public ICommand CreateSnapshotCommand { get; }
    public ICommand ExportDatPatchCommand { get; }
    public ICommand RequestResetAllCommand { get; }
    public ICommand CancelResetAllCommand { get; }
    public ICommand ConfirmResetAllCommand { get; }
    public ICommand RefreshRevisionsCommand { get; }
    public ICommand RestoreRevisionCommand { get; }

    public ChangedFileItemViewModel? SelectedChangedFile
    {
        get => _selectedChangedFile;
        set
        {
            if (SetField(ref _selectedChangedFile, value))
            {
                RefreshRevisions();
            }
        }
    }

    public RevisionEntry? SelectedRevision
    {
        get => _selectedRevision;
        set
        {
            if (SetField(ref _selectedRevision, value))
            {
                OnPropertyChanged(nameof(CanRestoreRevision));
                _restoreRevisionCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasRevisions => Revisions.Count > 0;
    public bool CanRestoreRevision => _assets.Workspace.AllowWrites && SelectedChangedFile is not null && SelectedRevision is not null;

    public string NewSnapshotName
    {
        get => _newSnapshotName;
        set => SetField(ref _newSnapshotName, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetField(ref _statusMessage, value);
    }

    public bool IsConfirmingResetAll
    {
        get => _isConfirmingResetAll;
        set => SetField(ref _isConfirmingResetAll, value);
    }

    public bool HasNoChangedFiles => ChangedFiles.Count == 0;
    public bool HasNoSnapshots => Snapshots.Count == 0;
    public string ChangesHeader => $"What Changed? ({ChangedFiles.Count} file(s))";
    public string SnapshotsHeader => $"Named Snapshots ({Snapshots.Count})";

    public void Refresh()
    {
        ChangedFiles.Clear();
        WorkspaceChangesReport report = _assets.Snapshots.BuildChangesSummary();
        foreach (WorkspaceFileChangeSummary file in report.Files)
        {
            ChangedFiles.Add(new ChangedFileItemViewModel(file, RevertSingleFile, _onOpenFile, path => _onExportDatPatch?.Invoke(path)));
        }

        Snapshots.Clear();
        foreach (WorkspaceSnapshotInfo snap in _assets.Snapshots.ListSnapshots())
        {
            Snapshots.Add(new SnapshotItemViewModel(snap, RestoreSnapshot, DeleteSnapshot));
        }

        OnPropertyChanged(nameof(HasNoChangedFiles));
        OnPropertyChanged(nameof(HasNoSnapshots));
        OnPropertyChanged(nameof(ChangesHeader));
        OnPropertyChanged(nameof(SnapshotsHeader));
        RefreshRevisions();
    }

    public void RefreshRevisions()
    {
        Revisions.Clear();
        if (SelectedChangedFile is not null)
        {
            try
            {
                foreach (RevisionEntry entry in _assets.Revisions.ListRevisions(SelectedChangedFile.VirtualPath))
                {
                    Revisions.Add(entry);
                }
            }
            catch
            {
                // Non-fatal
            }
        }

        SelectedRevision = Revisions.Count > 0 ? Revisions[0] : null;
        OnPropertyChanged(nameof(HasRevisions));
        OnPropertyChanged(nameof(CanRestoreRevision));
        _restoreRevisionCommand.RaiseCanExecuteChanged();
    }

    public void RestoreSelectedRevision()
    {
        if (SelectedChangedFile is null || SelectedRevision is null)
        {
            StatusMessage = "Select a changed file and revision to restore.";
            return;
        }

        if (!_assets.Workspace.AllowWrites)
        {
            StatusMessage = $"Write blocked ({EditorErrorCodes.ReadOnlyMode}): launch with --allow-writes to restore revisions.";
            return;
        }

        try
        {
            RestoreRevisionResult res = _assets.Revisions.RestoreRevision(SelectedChangedFile.VirtualPath, SelectedRevision.Id);
            Refresh();
            _onWorkspaceChanged();
            StatusMessage = res.Message;
        }
        catch (Exception ex)
        {
            StatusMessage = $"Restore revision failed: {ex.Message}";
        }
    }

    public void CreateSnapshot()
    {
        if (!_assets.Workspace.AllowWrites)
        {
            StatusMessage = $"Write blocked ({EditorErrorCodes.ReadOnlyMode}): launch with --allow-writes to create snapshots.";
            return;
        }

        string name = string.IsNullOrWhiteSpace(NewSnapshotName)
            ? $"Snapshot {DateTime.Now:yyyy-MM-dd HH:mm}"
            : NewSnapshotName.Trim();

        try
        {
            WorkspaceSnapshotInfo created = _assets.Snapshots.CreateSnapshot(name);
            NewSnapshotName = string.Empty;
            Refresh();
            StatusMessage = $"Saved snapshot '{created.Name}' ({created.FileCount} file(s)).";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Create snapshot failed: {ex.Message}";
        }
    }

    public void RestoreSnapshot(string snapshotId)
    {
        if (!_assets.Workspace.AllowWrites)
        {
            StatusMessage = $"Write blocked ({EditorErrorCodes.ReadOnlyMode}): launch with --allow-writes to restore snapshots.";
            return;
        }

        try
        {
            SnapshotRestoreResult res = _assets.Snapshots.RestoreSnapshot(snapshotId);
            _assets.Graph.InvalidatePassiveSkillMetadataCache();
            _assets.Data.InvalidateStatsCatalogCache();
            Refresh();
            _onWorkspaceChanged();
            StatusMessage = res.Message;
        }
        catch (Exception ex)
        {
            StatusMessage = $"Restore snapshot failed: {ex.Message}";
        }
    }

    public void DeleteSnapshot(string snapshotId)
    {
        if (!_assets.Workspace.AllowWrites)
        {
            StatusMessage = $"Write blocked ({EditorErrorCodes.ReadOnlyMode}): launch with --allow-writes to delete snapshots.";
            return;
        }

        try
        {
            bool deleted = _assets.Snapshots.DeleteSnapshot(snapshotId);
            Refresh();
            StatusMessage = deleted ? "Deleted snapshot." : "Snapshot not found.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Delete snapshot failed: {ex.Message}";
        }
    }

    public void RevertSingleFile(string virtualPath)
    {
        if (!_assets.Workspace.AllowWrites)
        {
            StatusMessage = $"Write blocked ({EditorErrorCodes.ReadOnlyMode}): launch with --allow-writes to revert files.";
            return;
        }

        try
        {
            ResetToStockResult res = _assets.Revisions.ResetToStockDefault(virtualPath);
            if (string.Equals(virtualPath, DataTableService.PassiveSkillsDatPath, StringComparison.OrdinalIgnoreCase))
            {
                _assets.Graph.InvalidatePassiveSkillMetadataCache();
                if (_serverPassiveSync is { IsConfigured: true, HasPassiveRowBackups: true })
                {
                    _serverPassiveSync.RestoreStockRows();
                }
            }
            else if (virtualPath.EndsWith(".psg", StringComparison.OrdinalIgnoreCase))
            {
                if (_serverPassiveSync is { IsConfigured: true } && _serverPassiveSync.HasGraphBackup(virtualPath))
                {
                    _serverPassiveSync.RestoreStockGraph(virtualPath);
                }
            }

            Refresh();
            _onWorkspaceChanged();
            StatusMessage = res.Message;
        }
        catch (Exception ex)
        {
            StatusMessage = $"Revert failed: {ex.Message}";
        }
    }

    public void ExecuteResetAllToStock()
    {
        IsConfirmingResetAll = false;
        if (!_assets.Workspace.AllowWrites)
        {
            StatusMessage = $"Write blocked ({EditorErrorCodes.ReadOnlyMode}): launch with --allow-writes to reset workspace.";
            return;
        }

        try
        {
            ResetAllToStockResult res = _assets.Snapshots.ResetAllToStock(_serverPassiveSync);
            _assets.Graph.InvalidatePassiveSkillMetadataCache();
            _assets.Data.InvalidateStatsCatalogCache();
            Refresh();
            _onWorkspaceChanged();
            StatusMessage = res.Message;
        }
        catch (Exception ex)
        {
            StatusMessage = $"Reset All to Stock failed: {ex.Message}";
        }
    }
}
