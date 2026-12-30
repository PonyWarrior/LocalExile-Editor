using System.Collections.ObjectModel;
using System.Text;
using System.Windows.Input;
using LocalExile.Editor.Core.Services;

namespace LocalExile.Editor.App.ViewModels;

public sealed class ModConflictItemViewModel : ViewModelBase
{
    public ModConflictItemViewModel(ModConflictItem item)
    {
        Item = item;
    }

    public ModConflictItem Item { get; }
    public string VirtualPath => Item.VirtualPath;
    public string Severity => Item.Severity;
    public string Category => Item.Category;
    public string Detail => Item.Detail;
    public bool IsConflict => string.Equals(Severity, ModConflictSeverity.Conflict, StringComparison.OrdinalIgnoreCase);
    public bool IsDrift => string.Equals(Severity, ModConflictSeverity.Drift, StringComparison.OrdinalIgnoreCase);
    public bool IsClean => string.Equals(Severity, ModConflictSeverity.Clean, StringComparison.OrdinalIgnoreCase);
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

    // Find Usages fields
    private string _usageQuery = string.Empty;
    private bool _includeStockInUsages = true;
    private bool _isSearchingUsages;
    private string _usageStatus = "Enter a stat ID, passive skill ID, base item ID, or asset path to scan references.";
    private CancellationTokenSource? _usageCts;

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
    }

    public ObservableCollection<PreflightIssue> PreflightErrors { get; } = [];
    public ObservableCollection<ModConflictItemViewModel> ConflictItems { get; } = [];
    public ObservableCollection<UsageHitItemViewModel> UsageHits { get; } = [];

    public ICommand SelectSubTabCommand { get; }
    public ICommand ExportDatPatchCommand { get; }
    public ICommand PackageModCommand { get; }
    public ICommand RunConflictCheckCommand { get; }
    public ICommand FindUsagesCommand { get; }
    public ICommand CancelFindUsagesCommand { get; }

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
            }
        }
    }

    public bool IsPackagerTabSelected => ActiveSubTabIndex == 0;
    public bool IsConflictTabSelected => ActiveSubTabIndex == 1;
    public bool IsUsagesTabSelected => ActiveSubTabIndex == 2;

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
        string? otherFolder = string.IsNullOrWhiteSpace(CompareModFolder) ? null : CompareModFolder.Trim();
        ModConflictReport report = _assets.ModConflicts.Analyze(otherFolder);

        foreach (ModConflictItem item in report.Items)
        {
            ConflictItems.Add(new ModConflictItemViewModel(item));
        }

        ConflictCount = report.ConflictCount;
        DriftCount = report.DriftCount;
        CleanCount = report.CleanCount;
        ConflictSummary = report.Summary;
        OnPropertyChanged(nameof(HasNoConflictItems));
        return report;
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
    }
}
