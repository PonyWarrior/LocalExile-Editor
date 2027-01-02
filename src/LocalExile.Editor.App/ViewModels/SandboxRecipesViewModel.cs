using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using LocalExile.Editor.Core.Services;

namespace LocalExile.Editor.App.ViewModels;

/// <summary>
/// ViewModel for the one-click Sandbox Recipes panel (Create Custom Keystone, Buff a Passive Skill, Swap a Loading Screen).
/// </summary>
public sealed class SandboxRecipesViewModel : ViewModelBase
{
    private readonly IAssetService _assets;
    private readonly Action _onWorkspaceChanged;
    private readonly Action<uint>? _onJumpToPassiveNode;
    private readonly ServerPassiveSyncService? _serverPassiveSync;

    private string _keystoneName = "Astral Bulwark";
    private string _keystoneStatSearch = "maximum life";
    private StatSearchResult? _selectedKeystoneStat;
    private string _keystoneStatValue = "100";
    private string _keystoneConnectNodeId = string.Empty;

    private string _buffPassiveGraphId = string.Empty;
    private string _buffMultiplier = "2.0";
    private string _buffFlatBonus = "0";

    private string _loadingScreenTargetPath = "art/textures/interface/loadingscreens/loadingscreen.dds";
    private string _loadingScreenModName = "Custom Loading Screen";
    private string _loadingScreenImagePath = string.Empty;
    private byte[]? _loadingScreenImageBytes;

    private string _statusMessage = "Pick a starter recipe below to safely generate validated mod edits.";

    public SandboxRecipesViewModel(
        IAssetService assets,
        Action onWorkspaceChanged,
        Action<uint>? onJumpToPassiveNode = null,
        ServerPassiveSyncService? serverPassiveSync = null)
    {
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
        _onWorkspaceChanged = onWorkspaceChanged ?? throw new ArgumentNullException(nameof(onWorkspaceChanged));
        _onJumpToPassiveNode = onJumpToPassiveNode;
        _serverPassiveSync = serverPassiveSync;

        CreateKeystoneCommand = new RelayCommand(ExecuteCreateKeystone);
        BuffPassiveCommand = new RelayCommand(ExecuteBuffPassive);
        SwapLoadingScreenCommand = new RelayCommand(ExecuteSwapLoadingScreen);
    }

    public ObservableCollection<StatSearchResult> FilteredKeystoneStats { get; } = [];
    public PoeTooltipViewModel KeystonePreview { get; } = new();

    public ICommand CreateKeystoneCommand { get; }
    public ICommand BuffPassiveCommand { get; }
    public ICommand SwapLoadingScreenCommand { get; }

    public string KeystoneName
    {
        get => _keystoneName;
        set
        {
            if (SetField(ref _keystoneName, value))
            {
                RefreshKeystonePreview();
            }
        }
    }

    public string KeystoneStatSearch
    {
        get => _keystoneStatSearch;
        set
        {
            if (SetField(ref _keystoneStatSearch, value))
            {
                RefreshKeystoneStats();
            }
        }
    }

    public StatSearchResult? SelectedKeystoneStat
    {
        get => _selectedKeystoneStat;
        set
        {
            if (SetField(ref _selectedKeystoneStat, value))
            {
                RefreshKeystonePreview();
            }
        }
    }

    public string KeystoneStatValue
    {
        get => _keystoneStatValue;
        set
        {
            if (SetField(ref _keystoneStatValue, value))
            {
                RefreshKeystonePreview();
            }
        }
    }

    public string KeystoneConnectNodeId
    {
        get => _keystoneConnectNodeId;
        set => SetField(ref _keystoneConnectNodeId, value);
    }

    public string BuffPassiveGraphId
    {
        get => _buffPassiveGraphId;
        set => SetField(ref _buffPassiveGraphId, value);
    }

    public string BuffMultiplier
    {
        get => _buffMultiplier;
        set => SetField(ref _buffMultiplier, value);
    }

    public string BuffFlatBonus
    {
        get => _buffFlatBonus;
        set => SetField(ref _buffFlatBonus, value);
    }

    public string LoadingScreenTargetPath
    {
        get => _loadingScreenTargetPath;
        set => SetField(ref _loadingScreenTargetPath, value);
    }

    public string LoadingScreenModName
    {
        get => _loadingScreenModName;
        set => SetField(ref _loadingScreenModName, value);
    }

    public string LoadingScreenImagePath
    {
        get => _loadingScreenImagePath;
        set => SetField(ref _loadingScreenImagePath, value);
    }

    public byte[]? LoadingScreenImageBytes
    {
        get => _loadingScreenImageBytes;
        set => SetField(ref _loadingScreenImageBytes, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetField(ref _statusMessage, value);
    }

    public void EnsureInitialized()
    {
        if (FilteredKeystoneStats.Count == 0)
        {
            RefreshKeystoneStats();
        }

        RefreshKeystonePreview();
    }

    public void RefreshKeystoneStats()
    {
        FilteredKeystoneStats.Clear();
        IReadOnlyList<StatCatalogEntry> catalog = _assets.Data.ListStatsCatalog();
        IReadOnlyList<StatSearchResult> matches = _assets.StatDescriptions.SearchStats(KeystoneStatSearch, catalog, limit: 40);
        foreach (StatSearchResult m in matches)
        {
            FilteredKeystoneStats.Add(m);
        }

        SelectedKeystoneStat = FilteredKeystoneStats.FirstOrDefault();
        RefreshKeystonePreview();
    }

    public void ExecuteCreateKeystone()
    {
        string statId = SelectedKeystoneStat?.StatId ?? (KeystoneStatSearch ?? string.Empty).Trim();
        if (!int.TryParse((KeystoneStatValue ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int statVal))
        {
            StatusMessage = $"Invalid stat value '{KeystoneStatValue}'. Enter an integer.";
            return;
        }

        uint? connectTo = null;
        if (!string.IsNullOrWhiteSpace(KeystoneConnectNodeId))
        {
            if (!uint.TryParse(KeystoneConnectNodeId.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out uint parsedNode))
            {
                StatusMessage = $"Invalid Connect Node ID '{KeystoneConnectNodeId}'.";
                return;
            }

            connectTo = parsedNode;
        }

        SandboxRecipeResult res = _assets.Recipes.CreateCustomKeystone(
            new CustomKeystoneRequest(KeystoneName, statId, statVal, ConnectToNodeId: connectTo),
            _serverPassiveSync);

        StatusMessage = res.Summary;
        if (res.Ok)
        {
            _onWorkspaceChanged();
            if (res.AllocatedPassiveSkillGraphId.HasValue)
            {
                _onJumpToPassiveNode?.Invoke(res.AllocatedPassiveSkillGraphId.Value);
            }
        }
    }

    public void ExecuteBuffPassive()
    {
        if (!uint.TryParse((BuffPassiveGraphId ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out uint gid))
        {
            StatusMessage = $"Enter a valid PassiveSkillGraphId (e.g. 100), got '{BuffPassiveGraphId}'.";
            return;
        }

        if (!double.TryParse((BuffMultiplier ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double mult) || !double.IsFinite(mult))
        {
            StatusMessage = $"Enter a valid multiplier (e.g. 2.0), got '{BuffMultiplier}'.";
            return;
        }

        if (!int.TryParse((BuffFlatBonus ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int flat))
        {
            StatusMessage = $"Enter a valid flat bonus integer, got '{BuffFlatBonus}'.";
            return;
        }

        SandboxRecipeResult res = _assets.Recipes.BuffPassiveSkill(
            new BuffPassiveSkillRequest(gid, mult, flat),
            _serverPassiveSync);

        StatusMessage = res.Summary;
        if (res.Ok)
        {
            _onWorkspaceChanged();
        }
    }

    public void ExecuteSwapLoadingScreen()
    {
        byte[]? imageBytes = LoadingScreenImageBytes is { Length: > 0 } ? LoadingScreenImageBytes : null;
        if (imageBytes is null && !string.IsNullOrWhiteSpace(LoadingScreenImagePath))
        {
            string trimmedPath = LoadingScreenImagePath.Trim();
            if (!File.Exists(trimmedPath))
            {
                StatusMessage = $"Loading screen image file not found: '{trimmedPath}'.";
                return;
            }

            try
            {
                imageBytes = File.ReadAllBytes(trimmedPath);
            }
            catch (Exception ex)
            {
                StatusMessage = $"Failed to read loading screen image '{trimmedPath}': {ex.Message}";
                return;
            }
        }

        SandboxRecipeResult res = _assets.Recipes.SwapLoadingScreen(
            new SwapLoadingScreenRequest(LoadingScreenTargetPath, ImageBytes: imageBytes, ModName: LoadingScreenModName));
        StatusMessage = res.Summary;
        if (res.Ok)
        {
            _onWorkspaceChanged();
        }
    }

    private void RefreshKeystonePreview()
    {
        string statId = SelectedKeystoneStat?.StatId ?? string.Empty;
        int val = int.TryParse((KeystoneStatValue ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ? parsed : 0;
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(statId))
        {
            lines.Add(_assets.StatDescriptions.FormatStat(statId, val));
        }

        KeystonePreview.Update(
            string.IsNullOrWhiteSpace(KeystoneName) ? "Custom Keystone" : KeystoneName,
            "Keystone Passive",
            "Keystone",
            lines,
            "Forged in LocalExile Sandbox Recipes");
    }
}
