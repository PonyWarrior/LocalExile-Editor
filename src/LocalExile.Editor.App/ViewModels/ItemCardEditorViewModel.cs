using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;

namespace LocalExile.Editor.App.ViewModels;

public sealed record CardEntityListItem(
    int RowIndex,
    string TableName,
    string VirtualPath,
    string DisplayName,
    string Id,
    string Subtitle,
    uint PassiveSkillGraphId = 0);

public sealed class EditableCardStatItem : ViewModelBase
{
    private double _numericValue;
    private string _valueText;
    private readonly Action _onChanged;

    public EditableCardStatItem(
        string statId,
        string descriptionPreview,
        int value,
        Action onChanged,
        Action<EditableCardStatItem> onRemove)
    {
        StatId = statId;
        DescriptionPreview = descriptionPreview;
        _numericValue = value;
        _valueText = value.ToString(CultureInfo.InvariantCulture);
        _onChanged = onChanged;
        RemoveCommand = new RelayCommand(() => onRemove(this));
    }

    public string StatId { get; }
    public string DescriptionPreview { get; }
    public ICommand RemoveCommand { get; }

    public string DisplayLabel => string.IsNullOrWhiteSpace(DescriptionPreview)
        ? StatId
        : $"{DescriptionPreview} ({StatId})";

    public double NumericValue
    {
        get => _numericValue;
        set
        {
            if (!double.IsFinite(value))
            {
                return;
            }

            double clamped = Math.Clamp(Math.Round(value), int.MinValue, int.MaxValue);
            if (SetField(ref _numericValue, clamped))
            {
                string nextText = ((int)clamped).ToString(CultureInfo.InvariantCulture);
                if (!string.Equals(_valueText, nextText, StringComparison.Ordinal))
                {
                    _valueText = nextText;
                    OnPropertyChanged(nameof(ValueText));
                }

                _onChanged();
            }
        }
    }

    public string ValueText
    {
        get => _valueText;
        set
        {
            if (SetField(ref _valueText, value))
            {
                if (int.TryParse((value ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                {
                    if (Math.Abs(_numericValue - parsed) > 0.5)
                    {
                        _numericValue = parsed;
                        OnPropertyChanged(nameof(NumericValue));
                    }
                }

                _onChanged();
            }
        }
    }

    public int ParsedIntValue => int.TryParse((ValueText ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v)
        ? v
        : double.IsFinite(NumericValue)
            ? (int)Math.Clamp(Math.Round(NumericValue), int.MinValue, int.MaxValue)
            : 0;
}

/// <summary>
/// Visual Card Editor ("Items &amp; Uniques") browsing &amp; editing <c>PassiveSkills.datc64</c>,
/// <c>BaseItemTypes.datc64</c>, <c>Mods.datc64</c>, and <c>Words.datc64</c> with Plain-English Stat Picker,
/// live <see cref="PoeTooltipViewModel"/> preview, and M1-validated persistence through <see cref="DataTableService"/>.
/// </summary>
public sealed class ItemCardEditorViewModel : ViewModelBase
{
    private const int MaxBrowseRows = 250;

    private readonly IAssetService _assets;
    private readonly Action _onTransactionChanged;
    private readonly ServerPassiveSyncService? _serverPassiveSync;

    private string _activeCategory = "PassiveSkills";
    private string _searchQuery = string.Empty;
    private CardEntityListItem? _selectedEntity;
    private string _editableName = string.Empty;
    private string _editableSecondaryField = string.Empty;
    private string _secondaryFieldLabel = string.Empty;
    private string _secondaryColumnName = string.Empty;
    private string _editableFlavorText = string.Empty;
    private string _statSearchQuery = string.Empty;
    private StatSearchResult? _selectedStatSearchResult;
    private string _newStatValueInput = "10";
    private string _statusMessage = "Select a category and entry to edit with live PoE tooltip preview.";
    private bool _hasLoadedInitial;

    public ItemCardEditorViewModel(
        IAssetService assets,
        Action onTransactionChanged,
        ServerPassiveSyncService? serverPassiveSync = null)
    {
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
        _onTransactionChanged = onTransactionChanged ?? throw new ArgumentNullException(nameof(onTransactionChanged));
        _serverPassiveSync = serverPassiveSync;

        SelectCategoryCommand = new RelayCommand(p =>
        {
            if (p is string cat && !string.IsNullOrWhiteSpace(cat))
            {
                ActiveCategory = cat;
            }
        });
        RefreshCommand = new RelayCommand(RefreshEntities);
        AddStatCommand = new RelayCommand(AddSelectedStat);
        SaveCommand = new RelayCommand(SaveSelectedEntity);
    }

    public PoeTooltipViewModel LiveTooltip { get; } = new();
    public ObservableCollection<CardEntityListItem> Entities { get; } = [];
    public ObservableCollection<EditableCardStatItem> EditableStats { get; } = [];
    public ObservableCollection<StatSearchResult> FilteredStats { get; } = [];

    public ICommand SelectCategoryCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand AddStatCommand { get; }
    public ICommand SaveCommand { get; }

    public string ActiveCategory
    {
        get => _activeCategory;
        set
        {
            if (SetField(ref _activeCategory, value))
            {
                OnPropertyChanged(nameof(IsPassiveSkillsCategory));
                OnPropertyChanged(nameof(IsBaseItemTypesCategory));
                OnPropertyChanged(nameof(IsModsCategory));
                OnPropertyChanged(nameof(IsWordsCategory));
                OnPropertyChanged(nameof(SupportsStatListEditing));
                RefreshEntities();
            }
        }
    }

    public bool IsPassiveSkillsCategory => string.Equals(ActiveCategory, "PassiveSkills", StringComparison.OrdinalIgnoreCase);
    public bool IsBaseItemTypesCategory => string.Equals(ActiveCategory, "BaseItemTypes", StringComparison.OrdinalIgnoreCase);
    public bool IsModsCategory => string.Equals(ActiveCategory, "Mods", StringComparison.OrdinalIgnoreCase);
    public bool IsWordsCategory => string.Equals(ActiveCategory, "Words", StringComparison.OrdinalIgnoreCase);
    public bool SupportsStatListEditing => IsPassiveSkillsCategory;

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetField(ref _searchQuery, value))
            {
                RefreshEntities();
            }
        }
    }

    public CardEntityListItem? SelectedEntity
    {
        get => _selectedEntity;
        set
        {
            if (SetField(ref _selectedEntity, value))
            {
                OnPropertyChanged(nameof(HasSelectedEntity));
                OnPropertyChanged(nameof(HasNoSelectedEntity));
                LoadSelectedEntity();
            }
        }
    }

    public bool HasSelectedEntity => SelectedEntity is not null;
    public bool HasNoSelectedEntity => SelectedEntity is null;

    public string EditableName
    {
        get => _editableName;
        set
        {
            if (SetField(ref _editableName, value))
            {
                RefreshLiveTooltip();
            }
        }
    }

    public string SecondaryFieldLabel
    {
        get => _secondaryFieldLabel;
        private set
        {
            if (SetField(ref _secondaryFieldLabel, value))
            {
                OnPropertyChanged(nameof(HasSecondaryField));
            }
        }
    }

    public bool HasSecondaryField => !string.IsNullOrWhiteSpace(SecondaryFieldLabel);

    public string EditableSecondaryField
    {
        get => _editableSecondaryField;
        set
        {
            if (SetField(ref _editableSecondaryField, value))
            {
                RefreshLiveTooltip();
            }
        }
    }

    public string EditableFlavorText
    {
        get => _editableFlavorText;
        set
        {
            if (SetField(ref _editableFlavorText, value))
            {
                RefreshLiveTooltip();
            }
        }
    }

    public string StatSearchQuery
    {
        get => _statSearchQuery;
        set
        {
            if (SetField(ref _statSearchQuery, value))
            {
                RefreshFilteredStats();
            }
        }
    }

    public StatSearchResult? SelectedStatSearchResult
    {
        get => _selectedStatSearchResult;
        set => SetField(ref _selectedStatSearchResult, value);
    }

    public string NewStatValueInput
    {
        get => _newStatValueInput;
        set => SetField(ref _newStatValueInput, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetField(ref _statusMessage, value);
    }

    public void EnsureLoaded()
    {
        if (!_hasLoadedInitial)
        {
            _hasLoadedInitial = true;
            RefreshEntities();
            RefreshFilteredStats();
        }
    }

    public void FocusCategoryAndQuery(string category, string query)
    {
        _hasLoadedInitial = true;
        _activeCategory = category;
        _searchQuery = query;
        OnPropertyChanged(nameof(ActiveCategory));
        OnPropertyChanged(nameof(IsPassiveSkillsCategory));
        OnPropertyChanged(nameof(IsBaseItemTypesCategory));
        OnPropertyChanged(nameof(IsModsCategory));
        OnPropertyChanged(nameof(IsWordsCategory));
        OnPropertyChanged(nameof(SupportsStatListEditing));
        OnPropertyChanged(nameof(SearchQuery));
        RefreshEntities();
        RefreshFilteredStats();
        if (Entities.Count > 0)
        {
            SelectedEntity = Entities[0];
        }
    }

    public void RefreshEntities()
    {
        Entities.Clear();
        (string virtualPath, string tableName) = ResolveCategoryTarget(ActiveCategory);

        try
        {
            if (!_assets.Workspace.TryReadBytes(virtualPath, out byte[] bytes, out _))
            {
                StatusMessage = $"'{virtualPath}' not found in workspace or stock bundles.";
                return;
            }

            Dat64Table table = Dat64Table.Parse(bytes, utf32Strings: false);
            if (!Dat64SchemaRegistry.LoadDefault329().Tables.TryGetValue(tableName, out Dat64TableSchema? schema)
                || schema is null
                || (table.RowCount > 0 && schema.RowStride != table.RowStride))
            {
                StatusMessage = $"Schema mismatch for '{tableName}'.";
                return;
            }

            schema.TryResolveColumn("Name", out Dat64ColumnSchema? nameCol);
            schema.TryResolveColumn("Text", out Dat64ColumnSchema? textCol);
            schema.TryResolveColumn("Text2", out Dat64ColumnSchema? text2Col);
            schema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol);
            schema.TryResolveColumn("PassiveSkillGraphId", out Dat64ColumnSchema? gidCol);

            Dat64ColumnSchema? primaryLabelCol = nameCol ?? textCol ?? text2Col ?? idCol;
            string q = (_searchQuery ?? string.Empty).Trim();

            for (int r = 0; r < table.RowCount && Entities.Count < MaxBrowseRows; r++)
            {
                string display = primaryLabelCol is not null ? table.ReadString(r, primaryLabelCol.Offset) ?? string.Empty : string.Empty;
                string id = idCol is not null ? table.ReadString(r, idCol.Offset) ?? string.Empty : string.Empty;
                uint gid = gidCol is not null ? table.ReadUInt16(r, gidCol.Offset) : 0u;

                if (string.IsNullOrWhiteSpace(display) && string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                string label = string.IsNullOrWhiteSpace(display) ? id : display;
                if (q.Length > 0
                    && !label.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !id.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !(gid > 0 && gid.ToString(CultureInfo.InvariantCulture).Contains(q, StringComparison.Ordinal)))
                {
                    continue;
                }

                string subtitle = gid > 0
                    ? $"GraphId #{gid} · Row #{r}"
                    : string.IsNullOrWhiteSpace(id) || string.Equals(id, label, StringComparison.OrdinalIgnoreCase)
                        ? $"{tableName} · Row #{r}"
                        : $"{id} · Row #{r}";

                Entities.Add(new CardEntityListItem(r, tableName, virtualPath, label, id, subtitle, gid));
            }

            StatusMessage = $"Showing {Entities.Count} {tableName} entry(ies).";
            if (SelectedEntity is null || !Entities.Any(e => e.RowIndex == SelectedEntity.RowIndex && e.TableName == SelectedEntity.TableName))
            {
                SelectedEntity = Entities.FirstOrDefault();
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Failed to load {tableName}: {ex.Message}";
        }
    }

    public void RefreshFilteredStats()
    {
        FilteredStats.Clear();
        IReadOnlyList<StatCatalogEntry> catalog = _assets.Data.ListStatsCatalog();
        IReadOnlyList<StatSearchResult> matches = _assets.StatDescriptions.SearchStats(StatSearchQuery, catalog, limit: 60);
        foreach (StatSearchResult m in matches)
        {
            FilteredStats.Add(m);
        }

        SelectedStatSearchResult = FilteredStats.FirstOrDefault();
    }

    public void AddSelectedStat()
    {
        if (!SupportsStatListEditing || SelectedEntity is null)
        {
            return;
        }

        if (EditableStats.Count >= DataTableService.MaxPassiveStatSlots)
        {
            StatusMessage = $"Maximum {DataTableService.MaxPassiveStatSlots} stats reached.";
            return;
        }

        StatSearchResult? pick = SelectedStatSearchResult ?? FilteredStats.FirstOrDefault();
        if (pick is null)
        {
            StatusMessage = "Pick a stat from the Plain-English Stat Picker first.";
            return;
        }

        if (!int.TryParse((NewStatValueInput ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int val))
        {
            StatusMessage = $"Invalid stat value '{NewStatValueInput}'. Enter a 32-bit integer.";
            return;
        }

        EditableStats.Add(new EditableCardStatItem(
            pick.StatId,
            pick.DescriptionPreview,
            val,
            RefreshLiveTooltip,
            RemoveEditableStat));
        RefreshLiveTooltip();
        StatusMessage = $"Added '{pick.DescriptionPreview}' ({val}) — click Save Card to persist.";
    }

    private void RemoveEditableStat(EditableCardStatItem item)
    {
        if (EditableStats.Remove(item))
        {
            RefreshLiveTooltip();
        }
    }

    public void SaveSelectedEntity()
    {
        if (SelectedEntity is null)
        {
            return;
        }

        if (!_assets.Workspace.AllowWrites)
        {
            StatusMessage = $"Write blocked ({EditorErrorCodes.ReadOnlyMode}): launch with --allow-writes to save.";
            return;
        }

        try
        {
            if (IsPassiveSkillsCategory && SelectedEntity.PassiveSkillGraphId > 0)
            {
                var statEdits = EditableStats
                    .Select(static s => new PassiveStatEditItem(s.StatId, s.ParsedIntValue))
                    .ToList();

                AssetOperationResult<PassiveSkillEffectInfo> res = _assets.Data.UpdatePassiveSkillEffect(
                    new PassiveSkillEffectUpdateRequest(SelectedEntity.PassiveSkillGraphId, EditableName, statEdits));
                if (!res.Ok || res.Data is null)
                {
                    StatusMessage = $"Save failed: {res.ErrorMessage}";
                    return;
                }

                _assets.Graph.InvalidatePassiveSkillMetadataCache();
                string syncNote = string.Empty;
                if (_serverPassiveSync is { IsConfigured: true })
                {
                    ServerPassiveSyncResult sync = _serverPassiveSync.SyncPassiveSkillEffect(res.Data);
                    syncNote = sync.Synced ? " + synced server DB" : $" (server sync: {sync.Message})";
                }

                _onTransactionChanged();
                string savedMsg = $"Saved Passive '{res.Data.Name}' (#{res.Data.PassiveSkillGraphId}){syncNote}.";
                RefreshEntities();
                StatusMessage = savedMsg;
                return;
            }

            string nameColumn = IsWordsCategory ? "Text2" : "Name";
            AssetOperationResult<DatCellEditResult> nameRes = _assets.Data.EditDatCell(
                SelectedEntity.VirtualPath,
                SelectedEntity.RowIndex,
                nameColumn,
                EditableName,
                tableName: SelectedEntity.TableName);

            if (!nameRes.Ok && IsWordsCategory)
            {
                nameRes = _assets.Data.EditDatCell(
                    SelectedEntity.VirtualPath,
                    SelectedEntity.RowIndex,
                    "Text",
                    EditableName,
                    tableName: SelectedEntity.TableName);
            }

            if (!nameRes.Ok)
            {
                StatusMessage = $"Save failed: {nameRes.ErrorMessage}";
                return;
            }

            if (!string.IsNullOrWhiteSpace(_secondaryColumnName))
            {
                AssetOperationResult<DatCellEditResult> secRes = _assets.Data.EditDatCell(
                    SelectedEntity.VirtualPath,
                    SelectedEntity.RowIndex,
                    _secondaryColumnName,
                    EditableSecondaryField,
                    tableName: SelectedEntity.TableName);
                if (!secRes.Ok)
                {
                    StatusMessage = $"Saved Name, but '{_secondaryColumnName}' failed: {secRes.ErrorMessage}";
                    _onTransactionChanged();
                    return;
                }
            }

            _onTransactionChanged();
            string savedRowMsg = $"Saved {SelectedEntity.TableName}[{SelectedEntity.RowIndex}] ('{EditableName}').";
            RefreshEntities();
            StatusMessage = savedRowMsg;
        }
        catch (Exception ex)
        {
            StatusMessage = $"Save error: {ex.Message}";
        }
    }

    private void LoadSelectedEntity()
    {
        EditableStats.Clear();
        _secondaryColumnName = string.Empty;
        SecondaryFieldLabel = string.Empty;
        _editableSecondaryField = string.Empty;
        _editableFlavorText = string.Empty;

        if (SelectedEntity is null)
        {
            LiveTooltip.Clear();
            return;
        }

        _editableName = SelectedEntity.DisplayName;
        OnPropertyChanged(nameof(EditableName));

        if (IsPassiveSkillsCategory && SelectedEntity.PassiveSkillGraphId > 0)
        {
            PassiveSkillEffectInfo? info = _assets.Data.GetPassiveSkillEffect(SelectedEntity.PassiveSkillGraphId);
            if (info is not null)
            {
                _editableName = info.Name;
                OnPropertyChanged(nameof(EditableName));
                foreach (PassiveStatValue st in info.Stats)
                {
                    string preview = _assets.StatDescriptions.GetTemplatePreview(st.StatId);
                    EditableStats.Add(new EditableCardStatItem(
                        st.StatId,
                        preview,
                        st.Value,
                        RefreshLiveTooltip,
                        RemoveEditableStat));
                }
            }
        }
        else if (IsBaseItemTypesCategory)
        {
            LoadScalarSecondaryField("DropLevel", "Drop Level");
        }
        else if (IsModsCategory)
        {
            LoadScalarSecondaryField("Level", "Required Level");
        }

        OnPropertyChanged(nameof(EditableSecondaryField));
        OnPropertyChanged(nameof(EditableFlavorText));
        RefreshLiveTooltip();
    }

    private void LoadScalarSecondaryField(string columnName, string label)
    {
        if (SelectedEntity is null)
        {
            return;
        }

        try
        {
            DatInspectResult res = _assets.Data.InspectDat(
                SelectedEntity.VirtualPath,
                SelectedEntity.TableName,
                offset: SelectedEntity.RowIndex,
                limit: 1);
            if (res.Rows.Count > 0 && res.Rows[0].TryGetValue(columnName, out object? val))
            {
                _secondaryColumnName = columnName;
                SecondaryFieldLabel = label;
                _editableSecondaryField = Convert.ToString(val, CultureInfo.InvariantCulture) ?? string.Empty;
            }
        }
        catch
        {
            // Non-fatal
        }
    }

    private void RefreshLiveTooltip()
    {
        if (SelectedEntity is null)
        {
            LiveTooltip.Clear();
            return;
        }

        if (IsPassiveSkillsCategory)
        {
            PassiveSkillEffectInfo? info = SelectedEntity.PassiveSkillGraphId > 0
                ? _assets.Data.GetPassiveSkillEffect(SelectedEntity.PassiveSkillGraphId)
                : null;
            string role = info?.Role ?? "Passive";
            IReadOnlyList<string> lines = _assets.StatDescriptions.FormatStats(
                EditableStats.Select(static s => (s.StatId, s.ParsedIntValue)));
            LiveTooltip.Update(
                EditableName,
                $"{role} Passive",
                role,
                lines,
                EditableFlavorText,
                $"GraphId #{SelectedEntity.PassiveSkillGraphId} · Row #{SelectedEntity.RowIndex}");
            return;
        }

        if (IsBaseItemTypesCategory)
        {
            var lines = new List<string>();
            if (!string.IsNullOrWhiteSpace(EditableSecondaryField))
            {
                lines.Add($"Requires Level {EditableSecondaryField}");
            }

            if (!string.IsNullOrWhiteSpace(SelectedEntity.Id))
            {
                lines.Add(SelectedEntity.Id);
            }

            LiveTooltip.Update(
                EditableName,
                "Base Item Type",
                "Normal",
                lines,
                EditableFlavorText,
                $"BaseItemTypes · Row #{SelectedEntity.RowIndex}");
            return;
        }

        if (IsModsCategory)
        {
            var lines = new List<string>();
            if (!string.IsNullOrWhiteSpace(EditableSecondaryField))
            {
                lines.Add($"Modifier Level {EditableSecondaryField}");
            }

            if (!string.IsNullOrWhiteSpace(SelectedEntity.Id))
            {
                lines.Add(SelectedEntity.Id);
            }

            LiveTooltip.Update(
                EditableName,
                "Item Modifier",
                "Magic",
                lines,
                EditableFlavorText,
                $"Mods · Row #{SelectedEntity.RowIndex}");
            return;
        }

        // Words (Unique / Rare name pool)
        LiveTooltip.Update(
            EditableName,
            "Unique / Rare Name Word",
            "Unique",
            ["Used by PoE name generation & unique item titles."],
            EditableFlavorText,
            $"Words · Row #{SelectedEntity.RowIndex}");
    }

    private static (string VirtualPath, string TableName) ResolveCategoryTarget(string category)
        => category.ToLowerInvariant() switch
        {
            "baseitemtypes" => ("data/baseitemtypes.datc64", "BaseItemTypes"),
            "mods" => ("data/mods.datc64", "Mods"),
            "words" => ("data/words.datc64", "Words"),
            _ => (DataTableService.PassiveSkillsDatPath, "PassiveSkills"),
        };
}
