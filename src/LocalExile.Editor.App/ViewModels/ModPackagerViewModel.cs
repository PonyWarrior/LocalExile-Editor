using System.Collections.ObjectModel;
using System.Text;
using System.Windows.Input;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Diff;
using LocalExile.Editor.Core.Services;

namespace LocalExile.Editor.App.ViewModels;

public sealed class ModConflictItemViewModel : ViewModelBase
{
    private string _resolutionStatus = "Pending";

    public ModConflictItemViewModel(
        ModConflictItem item,
        Action<ModConflictItemViewModel>? onKeepMine = null,
        Action<ModConflictItemViewModel>? onKeepTheirs = null)
    {
        Item = item;
        KeepMineCommand = new RelayCommand(() => onKeepMine?.Invoke(this), () => IsConflict || IsDrift);
        KeepTheirsCommand = new RelayCommand(() => onKeepTheirs?.Invoke(this), () => IsConflict || IsDrift);
    }

    public ModConflictItem Item { get; }
    public string VirtualPath => Item.VirtualPath;
    public string Severity => Item.Severity;
    public string Category => Item.Category;
    public string Detail => Item.Detail;
    public bool IsConflict => string.Equals(Severity, ModConflictSeverity.Conflict, StringComparison.OrdinalIgnoreCase);
    public bool IsDrift => string.Equals(Severity, ModConflictSeverity.Drift, StringComparison.OrdinalIgnoreCase);
    public bool IsClean => string.Equals(Severity, ModConflictSeverity.Clean, StringComparison.OrdinalIgnoreCase);
    public bool CanResolve => IsConflict || IsDrift;

    public string ResolutionStatus
    {
        get => _resolutionStatus;
        set
        {
            if (SetField(ref _resolutionStatus, value))
            {
                OnPropertyChanged(nameof(IsResolved));
            }
        }
    }

    public bool IsResolved => !string.Equals(_resolutionStatus, "Pending", StringComparison.OrdinalIgnoreCase);

    public ICommand KeepMineCommand { get; }
    public ICommand KeepTheirsCommand { get; }
}

public sealed class WorkspaceSearchHitViewModel : ViewModelBase
{
    public WorkspaceSearchHitViewModel(WorkspaceTextSearchHit hit, Action<WorkspaceTextSearchHit> onNavigate)
    {
        Hit = hit;
        NavigateCommand = new RelayCommand(() => onNavigate(hit));
    }

    public WorkspaceTextSearchHit Hit { get; }
    public string VirtualPath => Hit.VirtualPath;
    public string Source => Hit.Source;
    public int LineNumber => Hit.LineNumber;
    public int Column => Hit.Column;
    public string Location => $"L{Hit.LineNumber}:C{Hit.Column}";
    public string LineText => Hit.LineText;
    public string MatchText => Hit.MatchText;
    public ICommand NavigateCommand { get; }
}

public sealed class UsageHitItemViewModel : ViewModelBase
{
    public UsageHitItemViewModel(AssetUsageHit hit, Action<AssetUsageHit> onNavigate)
    {
        Hit = hit;
        NavigateCommand = new RelayCommand(() => onNavigate(hit));
    }

    public AssetUsageHit Hit { get; }
    public string VirtualPath => Hit.VirtualPath;
    public string Source => Hit.Source;
    public string Location => Hit.Location;
    public string Snippet => Hit.Snippet;
    public string NavigationKindLabel => Hit.NavigationKind.ToString();
    public ICommand NavigateCommand { get; }
}

/// <summary>
/// ViewModel for the Mod Tools workspace:
/// 1) One-Click <c>mod.json</c> Packager &amp; Smart <c>.datc64</c> Patch JSON Exporter,
/// 2) Mod Conflict &amp; Stock Drift Checker, and
/// 3) Bounded, cancellable Find All Usages cross-reference scanner.
/// </summary>
public sealed class ModPackagerViewModel : ViewModelBase, IDisposable
{
    private readonly IAssetService _assets;
    private readonly Action<AssetUsageHit> _onNavigateToUsage;
    private readonly string? _serverDbPath;

    private int _activeSubTabIndex; // 0 = Package Mod, 1 = Conflict & Drift, 2 = Find Usages

    // Packager fields
    private string _modId = "my-localexile-mod";
    private string _modName = "My LocalExile Mod";
    private string _modVersion = "1.0.0";
    private string _modAuthor = "Modder";
    private string _modDescription = string.Empty;
    private string _minClientVersion = "0.5.0";
    private string _outputDirectory;
    private bool _createZip = true;
    private bool _convertDatToPatchJson = true;
    private string _packagerOutputPreview = "Click 'Export .datc64 Patch JSON' to preview minimal LECE patches, or 'Package Mod' to build mod.json + overlay/zip.";
    private string _packagerStatus = "Ready to package workspace overrides.";
    private bool _isBlockedByPreflight;

    // Conflict & Drift fields
    private string _compareModFolder = string.Empty;
    private string _conflictSummary = "Run 'Check Conflicts & Drift' to audit workspace overrides against stock or another mod folder.";
    private int _conflictCount;
    private int _driftCount;
    private int _cleanCount;
    private ModConflictItemViewModel? _selectedConflictItem;

    // Find Usages fields
    private string _usageQuery = string.Empty;
    private bool _includeStockInUsages = true;
    private bool _isSearchingUsages;
    private string _usageStatus = "Enter a stat ID, passive skill ID, base item ID, or asset path to scan references.";
    private CancellationTokenSource? _usageCts;

    // Workspace Text / Regex Search fields
    private string _workspaceSearchQuery = string.Empty;
    private bool _workspaceSearchUseRegex;
    private bool _workspaceSearchCaseSensitive;
    private bool _workspaceSearchIncludeStock;
    private bool _isSearchingWorkspaceText;
    private string _workspaceSearchStatus = "Enter text or regex to search across workspace files (UTF-8 / UTF-16LE).";
    private CancellationTokenSource? _workspaceSearchCts;

    public ModPackagerViewModel(
        IAssetService assets,
        Action<AssetUsageHit> onNavigateToUsage,
        string? serverDbPath = null)
    {
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
        _onNavigateToUsage = onNavigateToUsage ?? throw new ArgumentNullException(nameof(onNavigateToUsage));
        _serverDbPath = serverDbPath;
        _outputDirectory = Path.Combine(Path.GetTempPath(), "LocalExile-ModPackages");

        SelectSubTabCommand = new RelayCommand(p =>
        {
            if (p is string s && int.TryParse(s, out int idx))
            {
                ActiveSubTabIndex = idx;
            }
            else if (p is int i)
            {
                ActiveSubTabIndex = i;
            }
        });

        ExportDatPatchCommand = new RelayCommand(() => _ = ExportDatPatchJson());
        PackageModCommand = new RelayCommand(() => _ = PackageMod());
        RunConflictCheckCommand = new RelayCommand(() => _ = RunConflictCheck());
        FindUsagesCommand = new AsyncRelayCommand(RunFindUsagesAsync, () => !IsSearchingUsages, ex => UsageStatus = $"Search error: {ex.Message}");
        CancelFindUsagesCommand = new RelayCommand(CancelFindUsages, () => IsSearchingUsages);
        RunWorkspaceSearchCommand = new AsyncRelayCommand(RunWorkspaceSearchAsync, () => !IsSearchingWorkspaceText, ex => WorkspaceSearchStatus = $"Search error: {ex.Message}");
        CancelWorkspaceSearchCommand = new RelayCommand(CancelWorkspaceSearch, () => IsSearchingWorkspaceText);
    }

    public ObservableCollection<PreflightIssue> PreflightErrors { get; } = [];
    public ObservableCollection<ModConflictItemViewModel> ConflictItems { get; } = [];
    public ObservableCollection<DiffLineItem> SelectedConflictDiffLines { get; } = [];
    public ObservableCollection<UsageHitItemViewModel> UsageHits { get; } = [];
    public ObservableCollection<WorkspaceSearchHitViewModel> WorkspaceSearchHits { get; } = [];

    public ICommand SelectSubTabCommand { get; }
    public ICommand ExportDatPatchCommand { get; }
    public ICommand PackageModCommand { get; }
    public ICommand RunConflictCheckCommand { get; }
    public ICommand FindUsagesCommand { get; }
    public ICommand CancelFindUsagesCommand { get; }
    public ICommand RunWorkspaceSearchCommand { get; }
    public ICommand CancelWorkspaceSearchCommand { get; }

    public int ActiveSubTabIndex
    {
        get => _activeSubTabIndex;
        set
        {
            if (SetField(ref _activeSubTabIndex, value))
            {
                OnPropertyChanged(nameof(IsPackagerTabSelected));
                OnPropertyChanged(nameof(IsConflictTabSelected));
                OnPropertyChanged(nameof(IsUsagesTabSelected));
                OnPropertyChanged(nameof(IsTextSearchTabSelected));
            }
        }
    }

    public bool IsPackagerTabSelected => ActiveSubTabIndex == 0;
    public bool IsConflictTabSelected => ActiveSubTabIndex == 1;
    public bool IsUsagesTabSelected => ActiveSubTabIndex == 2;
    public bool IsTextSearchTabSelected => ActiveSubTabIndex == 3;

    public string ModId { get => _modId; set => SetField(ref _modId, value); }
    public string ModName { get => _modName; set => SetField(ref _modName, value); }
    public string ModVersion { get => _modVersion; set => SetField(ref _modVersion, value); }
    public string ModAuthor { get => _modAuthor; set => SetField(ref _modAuthor, value); }
    public string ModDescription { get => _modDescription; set => SetField(ref _modDescription, value); }
    public string MinClientVersion { get => _minClientVersion; set => SetField(ref _minClientVersion, value); }
    public string OutputDirectory { get => _outputDirectory; set => SetField(ref _outputDirectory, value); }
    public bool CreateZip { get => _createZip; set => SetField(ref _createZip, value); }
    public bool ConvertDatToPatchJson { get => _convertDatToPatchJson; set => SetField(ref _convertDatToPatchJson, value); }

    public string PackagerOutputPreview
    {
        get => _packagerOutputPreview;
        private set => SetField(ref _packagerOutputPreview, value);
    }

    public string PackagerStatus
    {
        get => _packagerStatus;
        private set => SetField(ref _packagerStatus, value);
    }

    public bool IsBlockedByPreflight
    {
        get => _isBlockedByPreflight;
        private set => SetField(ref _isBlockedByPreflight, value);
    }

    public string CompareModFolder { get => _compareModFolder; set => SetField(ref _compareModFolder, value); }

    public string ConflictSummary
    {
        get => _conflictSummary;
        private set => SetField(ref _conflictSummary, value);
    }

    public int ConflictCount { get => _conflictCount; private set => SetField(ref _conflictCount, value); }
    public int DriftCount { get => _driftCount; private set => SetField(ref _driftCount, value); }
    public int CleanCount { get => _cleanCount; private set => SetField(ref _cleanCount, value); }
    public bool HasNoConflictItems => ConflictItems.Count == 0;

    public ModConflictItemViewModel? SelectedConflictItem
    {
        get => _selectedConflictItem;
        set
        {
            if (SetField(ref _selectedConflictItem, value))
            {
                RefreshSelectedConflictDiff();
            }
        }
    }

    public string WorkspaceSearchQuery { get => _workspaceSearchQuery; set => SetField(ref _workspaceSearchQuery, value); }
    public bool WorkspaceSearchUseRegex { get => _workspaceSearchUseRegex; set => SetField(ref _workspaceSearchUseRegex, value); }
    public bool WorkspaceSearchCaseSensitive { get => _workspaceSearchCaseSensitive; set => SetField(ref _workspaceSearchCaseSensitive, value); }
    public bool WorkspaceSearchIncludeStock { get => _workspaceSearchIncludeStock; set => SetField(ref _workspaceSearchIncludeStock, value); }
    public string WorkspaceSearchStatus { get => _workspaceSearchStatus; private set => SetField(ref _workspaceSearchStatus, value); }
    public bool HasNoWorkspaceSearchHits => WorkspaceSearchHits.Count == 0;

    public bool IsSearchingWorkspaceText
    {
        get => _isSearchingWorkspaceText;
        private set
        {
            if (SetField(ref _isSearchingWorkspaceText, value))
            {
                if (RunWorkspaceSearchCommand is AsyncRelayCommand runCmd)
                {
                    runCmd.RaiseCanExecuteChanged();
                }

                if (CancelWorkspaceSearchCommand is RelayCommand cancelCmd)
                {
                    cancelCmd.RaiseCanExecuteChanged();
                }
            }
        }
    }

    public string UsageQuery { get => _usageQuery; set => SetField(ref _usageQuery, value); }
    public bool IncludeStockInUsages { get => _includeStockInUsages; set => SetField(ref _includeStockInUsages, value); }

    public bool IsSearchingUsages
    {
        get => _isSearchingUsages;
        private set
        {
            if (SetField(ref _isSearchingUsages, value))
            {
                if (FindUsagesCommand is AsyncRelayCommand findCmd)
                {
                    findCmd.RaiseCanExecuteChanged();
                }

                if (CancelFindUsagesCommand is RelayCommand cancelCmd)
                {
                    cancelCmd.RaiseCanExecuteChanged();
                }
            }
        }
    }

    public string UsageStatus
    {
        get => _usageStatus;
        private set => SetField(ref _usageStatus, value);
    }

    public bool HasNoUsageHits => UsageHits.Count == 0;

    public DatPatchBundleExportResult ExportDatPatchJson()
    {
        DatPatchBundleExportResult bundle = _assets.DatPatchExport.ExportAllModifiedTables(ModId);
        PackagerOutputPreview = bundle.Json;
        if (bundle.TableCount == 0)
        {
            PackagerStatus = "No modified .datc64 tables with stock counterparts found to export.";
        }
        else
        {
            PackagerStatus = $"Exported minimal LECE .datpatch.json for {bundle.TableCount} table(s): {bundle.TotalModifiedRows} modified row(s), {bundle.TotalAppendedRows} appended row(s), {bundle.TotalChangedFields} changed field(s).";
        }

        return bundle;
    }

    public DatPatchTableExportResult ExportSingleDatPatchJson(string virtualPath)
    {
        ActiveSubTabIndex = 0;
        DatPatchTableExportResult res = _assets.DatPatchExport.ExportTablePatch(virtualPath, ModId);
        if (res.Json is not null)
        {
            PackagerOutputPreview = res.Json;
            PackagerStatus = $"Exported '{res.TableName}' .datpatch.json ({res.ModifiedRowCount} modified, {res.AppendedRowCount} appended, {res.ChangedFieldCount} field(s)).";
        }
        else
        {
            PackagerOutputPreview = res.Warning ?? "No changes to export.";
            PackagerStatus = res.Warning ?? "No changes to export.";
        }

        return res;
    }

    public ModPackageResult PackageMod()
    {
        PreflightErrors.Clear();
        IsBlockedByPreflight = false;

        var req = new ModPackageRequest(
            Id: ModId,
            Name: ModName,
            Version: ModVersion,
            Author: ModAuthor,
            Description: ModDescription,
            MinClientVersion: MinClientVersion,
            OutputDirectory: OutputDirectory,
            CreateZip: CreateZip,
            ConvertDatToPatchJson: ConvertDatToPatchJson,
            ServerDbPath: _serverDbPath);

        ModPackageResult result = _assets.ModPackager.PackageMod(req);
        PackagerStatus = result.Summary;

        if (result.BlockedByPreflight)
        {
            IsBlockedByPreflight = true;
            foreach (PreflightIssue err in result.PreflightErrors)
            {
                PreflightErrors.Add(err);
            }

            var sb = new StringBuilder();
            sb.AppendLine("Packaging blocked by preflight errors:");
            foreach (PreflightIssue err in result.PreflightErrors)
            {
                sb.AppendLine($"  • [{err.VirtualPath}] {err.Message}");
            }

            PackagerOutputPreview = sb.ToString();
        }
        else if (result.ModJson is not null)
        {
            PackagerOutputPreview = result.ModJson;
        }

        return result;
    }

    public ModConflictReport RunConflictCheck()
    {
        ConflictItems.Clear();
        SelectedConflictDiffLines.Clear();
        string? otherFolder = string.IsNullOrWhiteSpace(CompareModFolder) ? null : CompareModFolder.Trim();
        ModConflictReport report;
        try
        {
            report = _assets.ModConflicts.Analyze(otherFolder);
        }
        catch (EditorException ex)
        {
            ConflictCount = 0;
            DriftCount = 0;
            CleanCount = 0;
            ConflictSummary = $"Error ({ex.ErrorCode}): {ex.Message}";
            OnPropertyChanged(nameof(HasNoConflictItems));
            SelectedConflictItem = null;
            return new ModConflictReport(otherFolder, 0, 0, 0, ConflictSummary, []);
        }

        foreach (ModConflictItem item in report.Items)
        {
            ConflictItems.Add(new ModConflictItemViewModel(item, ResolveConflictKeepMine, ResolveConflictKeepTheirs));
        }

        ConflictCount = report.ConflictCount;
        DriftCount = report.DriftCount;
        CleanCount = report.CleanCount;
        ConflictSummary = report.Summary;
        OnPropertyChanged(nameof(HasNoConflictItems));
        SelectedConflictItem = ConflictItems.FirstOrDefault();
        return report;
    }

    public void ResolveConflictKeepMine(ModConflictItemViewModel item)
    {
        ArgumentNullException.ThrowIfNull(item);
        item.ResolutionStatus = "Kept Mine";
        ConflictSummary = $"Resolved '{item.VirtualPath}': kept workspace version.";
    }

    public void ResolveConflictKeepTheirs(ModConflictItemViewModel item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!_assets.Workspace.AllowWrites)
        {
            ConflictSummary = $"Cannot apply 'Keep Theirs' for '{item.VirtualPath}': workspace is read-only.";
            return;
        }

        string canonical = _assets.Workspace.NormalizeVirtualPath(item.VirtualPath);
        byte[]? theirBytes = TryReadOtherModBytes(canonical);
        if (theirBytes is null && _assets.Workspace.TryReadStockBytes(canonical, out byte[] stockBytes))
        {
            theirBytes = stockBytes;
        }

        if (theirBytes is null)
        {
            ConflictSummary = $"Cannot apply 'Keep Theirs' for '{canonical}': no counterpart file found in compared mod or stock.";
            return;
        }

        if (_assets.Workspace.WorkspaceFileExists(canonical))
        {
            byte[] current = File.ReadAllBytes(_assets.Workspace.ResolveWorkspaceFullPath(canonical));
            _assets.Revisions.RecordSnapshot(canonical, current, "Before conflict resolution (Keep Theirs)");
        }

        _assets.Workspace.WriteAtomic(canonical, theirBytes);
        item.ResolutionStatus = "Kept Theirs";
        ConflictSummary = $"Resolved '{canonical}': applied incoming ('Keep Theirs') version.";
        RefreshSelectedConflictDiff();
    }

    private void RefreshSelectedConflictDiff()
    {
        SelectedConflictDiffLines.Clear();
        if (SelectedConflictItem is null)
        {
            return;
        }

        string canonical = _assets.Workspace.NormalizeVirtualPath(SelectedConflictItem.VirtualPath);
        byte[]? mineBytes = _assets.Workspace.TryReadBytes(canonical, out byte[] ws, out _) ? ws : null;
        byte[]? theirBytes = TryReadOtherModBytes(canonical)
            ?? (_assets.Workspace.TryReadStockBytes(canonical, out byte[] stock) ? stock : null);

        if (mineBytes is null && theirBytes is null)
        {
            return;
        }

        string ext = Path.GetExtension(canonical).ToLowerInvariant();
        if (ext is ".datc64" or ".datcl64" or ".psg" or ".dds" or ".png" or ".ogg" or ".bank" or ".bnk" or ".wem")
        {
            SelectedConflictDiffLines.Add(new DiffLineItem(null, null, "header", $"--- theirs/{canonical} ({theirBytes?.Length ?? 0} bytes)"));
            SelectedConflictDiffLines.Add(new DiffLineItem(null, null, "header", $"+++ mine/{canonical} ({mineBytes?.Length ?? 0} bytes)"));
            SelectedConflictDiffLines.Add(new DiffLineItem(null, null, "hunk", "@@ binary file @@"));
            return;
        }

        string beforeText = theirBytes is not null ? AssetTextEncoding.NormalizeToLf(AssetTextEncoding.DecodeForPath(theirBytes, canonical)) : string.Empty;
        string afterText = mineBytes is not null ? AssetTextEncoding.NormalizeToLf(AssetTextEncoding.DecodeForPath(mineBytes, canonical)) : string.Empty;
        string unified = BuildSimpleUnifiedDiff(canonical, beforeText, afterText);
        foreach (DiffLineItem line in SemanticDiffEngine.ParseUnifiedDiffLines(unified))
        {
            SelectedConflictDiffLines.Add(line);
        }
    }

    private byte[]? TryReadOtherModBytes(string canonical)
    {
        if (string.IsNullOrWhiteSpace(CompareModFolder) || !Directory.Exists(CompareModFolder))
        {
            return null;
        }

        string root = Path.GetFullPath(CompareModFolder.Trim());
        string rel = canonical.Replace('/', Path.DirectorySeparatorChar);
        string[] candidates =
        [
            Path.Combine(root, "client", rel),
            Path.Combine(root, "client", "overlay", rel),
            Path.Combine(root, "overlay", rel),
            Path.Combine(root, rel),
        ];

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return File.ReadAllBytes(candidate);
            }
        }

        return null;
    }

    private static string BuildSimpleUnifiedDiff(string path, string beforeText, string afterText)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"--- theirs/{path}");
        sb.AppendLine($"+++ mine/{path}");
        string[] beforeLines = beforeText.Split('\n');
        string[] afterLines = afterText.Split('\n');
        int max = Math.Max(beforeLines.Length, afterLines.Length);
        sb.AppendLine($"@@ -1,{beforeLines.Length} +1,{afterLines.Length} @@");
        for (int i = 0; i < max; i++)
        {
            string? b = i < beforeLines.Length ? beforeLines[i] : null;
            string? a = i < afterLines.Length ? afterLines[i] : null;
            if (string.Equals(b, a, StringComparison.Ordinal))
            {
                sb.AppendLine(" " + b);
            }
            else
            {
                if (b is not null) sb.AppendLine("-" + b);
                if (a is not null) sb.AppendLine("+" + a);
            }
        }

        return sb.ToString().TrimEnd();
    }

    public async Task<WorkspaceSearchReport> RunWorkspaceSearchAsync()
    {
        CancelWorkspaceSearch();
        string query = (WorkspaceSearchQuery ?? string.Empty).Trim();
        if (query.Length == 0)
        {
            WorkspaceSearchHits.Clear();
            OnPropertyChanged(nameof(HasNoWorkspaceSearchHits));
            WorkspaceSearchStatus = "Enter text or regex to search across workspace files.";
            return new WorkspaceSearchReport(string.Empty, WorkspaceSearchUseRegex, WorkspaceSearchCaseSensitive, 0, false, false, []);
        }

        _workspaceSearchCts = new CancellationTokenSource();
        CancellationToken token = _workspaceSearchCts.Token;
        IsSearchingWorkspaceText = true;
        WorkspaceSearchStatus = $"Searching workspace for '{query}'…";

        try
        {
            bool useRegex = WorkspaceSearchUseRegex;
            bool caseSensitive = WorkspaceSearchCaseSensitive;
            bool includeStock = WorkspaceSearchIncludeStock;
            WorkspaceSearchReport report = await Task.Run(
                () => _assets.Search.Search(query, useRegex, caseSensitive, includeStock, cancellationToken: token),
                token);

            WorkspaceSearchHits.Clear();
            foreach (WorkspaceTextSearchHit hit in report.Hits)
            {
                WorkspaceSearchHits.Add(new WorkspaceSearchHitViewModel(
                    hit,
                    h => _onNavigateToUsage(new AssetUsageHit(h.VirtualPath, h.Source, $"Line {h.LineNumber}", h.LineText, UsageNavigationKind.AssetDocument, h.VirtualPath))));
            }

            OnPropertyChanged(nameof(HasNoWorkspaceSearchHits));
            string truncSuffix = report.Truncated ? " (truncated)" : string.Empty;
            WorkspaceSearchStatus = report.Cancelled
                ? $"Search cancelled after scanning {report.FilesScanned} file(s)."
                : $"Found {report.Hits.Count} match(es) across {report.FilesScanned} file(s){truncSuffix}.";
            return report;
        }
        catch (OperationCanceledException)
        {
            WorkspaceSearchStatus = $"Search cancelled for '{query}'.";
            return new WorkspaceSearchReport(query, WorkspaceSearchUseRegex, WorkspaceSearchCaseSensitive, 0, false, true, []);
        }
        finally
        {
            IsSearchingWorkspaceText = false;
        }
    }

    public void CancelWorkspaceSearch()
    {
        try
        {
            _workspaceSearchCts?.Cancel();
            _workspaceSearchCts?.Dispose();
        }
        catch
        {
            // Ignore disposal races
        }
        finally
        {
            _workspaceSearchCts = null;
        }
    }

    public void OpenFindUsages(string query)
    {
        ActiveSubTabIndex = 2;
        UsageQuery = query ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(UsageQuery))
        {
            _ = RunFindUsagesAsync();
        }
    }

    public async Task<AssetUsageReport> RunFindUsagesAsync()
    {
        CancelFindUsages();
        string query = (UsageQuery ?? string.Empty).Trim();
        if (query.Length == 0)
        {
            UsageHits.Clear();
            OnPropertyChanged(nameof(HasNoUsageHits));
            UsageStatus = "Enter a stat ID, passive skill ID, base item ID, or asset path first.";
            return new AssetUsageReport(string.Empty, 0, false, false, []);
        }

        _usageCts = new CancellationTokenSource();
        CancellationToken token = _usageCts.Token;
        IsSearchingUsages = true;
        UsageStatus = $"Scanning references for '{query}'…";

        try
        {
            bool includeStock = IncludeStockInUsages;
            AssetUsageReport report = await Task.Run(
                () => _assets.ReferenceIndex.FindUsages(query, includeStock: includeStock, cancellationToken: token),
                token);

            UsageHits.Clear();
            foreach (AssetUsageHit hit in report.Hits)
            {
                UsageHits.Add(new UsageHitItemViewModel(hit, _onNavigateToUsage));
            }

            OnPropertyChanged(nameof(HasNoUsageHits));
            string truncSuffix = report.Truncated ? " (truncated at limit)" : string.Empty;
            UsageStatus = report.Cancelled
                ? $"Search cancelled after scanning {report.FilesScanned} file(s)."
                : $"Found {report.Hits.Count} usage(s) for '{report.Query}' across {report.FilesScanned} file(s){truncSuffix}.";
            return report;
        }
        catch (OperationCanceledException)
        {
            UsageStatus = $"Search cancelled for '{query}'.";
            return new AssetUsageReport(query, 0, false, true, []);
        }
        finally
        {
            IsSearchingUsages = false;
        }
    }

    public void CancelFindUsages()
    {
        try
        {
            _usageCts?.Cancel();
            _usageCts?.Dispose();
        }
        catch
        {
            // Ignore disposal races
        }
        finally
        {
            _usageCts = null;
        }
    }

    public void Dispose()
    {
        CancelFindUsages();
        CancelWorkspaceSearch();
    }
}
