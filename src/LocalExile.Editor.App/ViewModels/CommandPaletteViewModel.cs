using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;

namespace LocalExile.Editor.App.ViewModels;

public sealed record CommandPaletteItem(
    string Category,
    string Title,
    string Subtitle,
    string SearchKeywords,
    Action ExecuteAction,
    string? ShortcutHint = null);

/// <summary>
/// Instant Ctrl+K Command Palette ViewModel searching across Actions, Workspace/Bundle files,
/// and lazy-indexed Game Entities (Passives, Base Items, Mods, Monsters).
/// </summary>
public sealed class CommandPaletteViewModel : ViewModelBase
{
    private const int MaxDisplayedResults = 40;
    private const int MaxIndexedEntitiesPerTable = 4000;

    private readonly IAssetService _assets;
    private readonly List<CommandPaletteItem> _actions = [];
    private readonly List<CommandPaletteItem> _fileItems = [];
    private readonly List<CommandPaletteItem> _entityItems = [];

    private readonly Action<string> _onOpenFile;
    private readonly Action<uint, string> _onOpenPassive;
    private readonly Action<string, string> _onOpenEntityInCardEditor;
    private readonly Action<string, string> _onOpenMonsterInDataTable;

    private bool _isOpen;
    private bool _indexBuilt;
    private string _query = string.Empty;
    private CommandPaletteItem? _selectedItem;
    private string _statusHint = string.Empty;

    public CommandPaletteViewModel(
        IAssetService assets,
        Action<string> onOpenFile,
        Action<uint, string> onOpenPassive,
        Action<string, string> onOpenEntityInCardEditor,
        Action<string, string> onOpenMonsterInDataTable)
    {
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
        _onOpenFile = onOpenFile ?? throw new ArgumentNullException(nameof(onOpenFile));
        _onOpenPassive = onOpenPassive ?? throw new ArgumentNullException(nameof(onOpenPassive));
        _onOpenEntityInCardEditor = onOpenEntityInCardEditor ?? throw new ArgumentNullException(nameof(onOpenEntityInCardEditor));
        _onOpenMonsterInDataTable = onOpenMonsterInDataTable ?? throw new ArgumentNullException(nameof(onOpenMonsterInDataTable));

        CloseCommand = new RelayCommand(Close);
        ExecuteItemCommand = new RelayCommand(p =>
        {
            if (p is CommandPaletteItem item)
            {
                ExecuteItem(item);
            }
        });
    }

    public ObservableCollection<CommandPaletteItem> Results { get; } = [];

    public ICommand CloseCommand { get; }
    public ICommand ExecuteItemCommand { get; }

    public bool IsOpen
    {
        get => _isOpen;
        private set => SetField(ref _isOpen, value);
    }

    public string Query
    {
        get => _query;
        set
        {
            if (SetField(ref _query, value))
            {
                RefreshResults();
            }
        }
    }

    public CommandPaletteItem? SelectedItem
    {
        get => _selectedItem;
        set => SetField(ref _selectedItem, value);
    }

    public string StatusHint
    {
        get => _statusHint;
        private set => SetField(ref _statusHint, value);
    }

    public bool HasNoResults => Results.Count == 0;
    public bool IsEntityIndexBuilt => _indexBuilt;

    public void RegisterAction(string title, string subtitle, Action action, string? shortcutHint = null, string? keywords = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(action);
        _actions.Add(new CommandPaletteItem(
            Category: "Action",
            Title: title,
            Subtitle: subtitle,
            SearchKeywords: $"{title} {subtitle} {keywords ?? string.Empty}",
            ExecuteAction: action,
            ShortcutHint: shortcutHint));
    }

    public void Open()
    {
        EnsureIndexBuilt();
        _query = string.Empty;
        OnPropertyChanged(nameof(Query));
        RefreshResults();
        IsOpen = true;
    }

    public void Close()
    {
        IsOpen = false;
    }

    public void InvalidateIndex()
    {
        _indexBuilt = false;
        _fileItems.Clear();
        _entityItems.Clear();
    }

    public void MoveSelectionDown()
    {
        if (Results.Count == 0)
        {
            return;
        }

        int idx = SelectedItem is null ? -1 : Results.IndexOf(SelectedItem);
        SelectedItem = Results[(idx + 1) % Results.Count];
    }

    public void MoveSelectionUp()
    {
        if (Results.Count == 0)
        {
            return;
        }

        int idx = SelectedItem is null ? 0 : Results.IndexOf(SelectedItem);
        SelectedItem = Results[idx <= 0 ? Results.Count - 1 : idx - 1];
    }

    public bool ExecuteSelected()
    {
        CommandPaletteItem? target = SelectedItem ?? Results.FirstOrDefault();
        if (target is null)
        {
            return false;
        }

        ExecuteItem(target);
        return true;
    }

    public void ExecuteItem(CommandPaletteItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        Close();
        item.ExecuteAction();
    }

    private void EnsureIndexBuilt()
    {
        if (_indexBuilt)
        {
            return;
        }

        _fileItems.Clear();
        _entityItems.Clear();

        // 1. Index workspace & bundle files
        try
        {
            IReadOnlyList<WorkspaceFileEntry> files = _assets.Workspace.ListFiles(limit: 1500, includeStock: true);
            foreach (WorkspaceFileEntry f in files)
            {
                string path = f.VirtualPath;
                _fileItems.Add(new CommandPaletteItem(
                    Category: "File",
                    Title: f.DisplayFileName,
                    Subtitle: $"{path} [{f.Source}]",
                    SearchKeywords: $"{f.DisplayFileName} {path} {f.Extension}",
                    ExecuteAction: () => _onOpenFile(path)));
            }
        }
        catch
        {
            // Non-fatal
        }

        // 2. Lazy-index Game Entities from core .datc64 tables
        IndexPassiveSkills();
        IndexDatEntities("data/baseitemtypes.datc64", "BaseItemTypes", "Item", "Name", "Id",
            (name, id) => _onOpenEntityInCardEditor("BaseItemTypes", !string.IsNullOrWhiteSpace(name) ? name : id));
        IndexDatEntities("data/mods.datc64", "Mods", "Mod", "Name", "Id",
            (name, id) => _onOpenEntityInCardEditor("Mods", !string.IsNullOrWhiteSpace(id) ? id : name));
        IndexDatEntities("data/monstervarieties.datc64", "MonsterVarieties", "Monster", "Name", "Id",
            (name, id) => _onOpenMonsterInDataTable("data/monstervarieties.datc64", !string.IsNullOrWhiteSpace(name) ? name : id));

        _indexBuilt = true;
    }

    private void IndexPassiveSkills()
    {
        try
        {
            if (!_assets.Workspace.TryReadBytes(DataTableService.PassiveSkillsDatPath, out byte[] bytes, out _))
            {
                return;
            }

            Dat64Table table = Dat64Table.Parse(bytes, utf32Strings: false);
            if (!Dat64SchemaRegistry.LoadDefault329().Tables.TryGetValue("PassiveSkills", out Dat64TableSchema? schema)
                || schema is null
                || (table.RowCount > 0 && schema.RowStride != table.RowStride)
                || !schema.TryResolveColumn("PassiveSkillGraphId", out Dat64ColumnSchema? gidCol) || gidCol is null
                || !schema.TryResolveColumn("Name", out Dat64ColumnSchema? nameCol) || nameCol is null)
            {
                return;
            }

            schema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol);
            int max = Math.Min(table.RowCount, MaxIndexedEntitiesPerTable);
            for (int r = 0; r < max; r++)
            {
                ushort gid = table.ReadUInt16(r, gidCol.Offset);
                string name = table.ReadString(r, nameCol.Offset) ?? string.Empty;
                string id = idCol is not null ? table.ReadString(r, idCol.Offset) ?? string.Empty : string.Empty;
                if (gid == 0 || (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(id)))
                {
                    continue;
                }

                string title = string.IsNullOrWhiteSpace(name) ? id : name;
                uint capturedGid = gid;
                string capturedTitle = title;
                _entityItems.Add(new CommandPaletteItem(
                    Category: "Passive",
                    Title: title,
                    Subtitle: $"Passive #{gid}" + (string.IsNullOrWhiteSpace(id) ? string.Empty : $" · {id}"),
                    SearchKeywords: $"{title} {id} {gid} passive",
                    ExecuteAction: () => _onOpenPassive(capturedGid, capturedTitle)));
            }
        }
        catch
        {
            // Non-fatal
        }
    }

    private void IndexDatEntities(
        string virtualPath,
        string tableName,
        string category,
        string nameColumn,
        string idColumn,
        Action<string, string> onSelect)
    {
        try
        {
            if (!_assets.Workspace.TryReadBytes(virtualPath, out byte[] bytes, out _))
            {
                return;
            }

            Dat64Table table = Dat64Table.Parse(bytes, utf32Strings: false);
            if (!Dat64SchemaRegistry.LoadDefault329().Tables.TryGetValue(tableName, out Dat64TableSchema? schema)
                || schema is null
                || (table.RowCount > 0 && schema.RowStride != table.RowStride))
            {
                return;
            }

            schema.TryResolveColumn(nameColumn, out Dat64ColumnSchema? nameCol);
            schema.TryResolveColumn(idColumn, out Dat64ColumnSchema? idCol);
            if (nameCol is null && idCol is null)
            {
                return;
            }

            int max = Math.Min(table.RowCount, MaxIndexedEntitiesPerTable);
            for (int r = 0; r < max; r++)
            {
                string name = nameCol is not null ? table.ReadString(r, nameCol.Offset) ?? string.Empty : string.Empty;
                string id = idCol is not null ? table.ReadString(r, idCol.Offset) ?? string.Empty : string.Empty;
                if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                string title = string.IsNullOrWhiteSpace(name) ? id : name;
                string subtitle = string.IsNullOrWhiteSpace(id) || string.Equals(title, id, StringComparison.OrdinalIgnoreCase)
                    ? $"{tableName} · row #{r}"
                    : $"{id} · {tableName}";
                string capturedName = name;
                string capturedId = id;
                _entityItems.Add(new CommandPaletteItem(
                    Category: category,
                    Title: title,
                    Subtitle: subtitle,
                    SearchKeywords: $"{title} {id} {tableName} {category}",
                    ExecuteAction: () => onSelect(capturedName, capturedId)));
            }
        }
        catch
        {
            // Non-fatal
        }
    }

    private void RefreshResults()
    {
        EnsureIndexBuilt();
        Results.Clear();

        string q = (_query ?? string.Empty).Trim();
        if (q.Length == 0)
        {
            foreach (CommandPaletteItem action in _actions.Take(MaxDisplayedResults))
            {
                Results.Add(action);
            }

            foreach (CommandPaletteItem file in _fileItems.Take(Math.Max(0, MaxDisplayedResults - Results.Count)))
            {
                Results.Add(file);
            }

            SelectedItem = Results.FirstOrDefault();
            StatusHint = $"{_actions.Count} actions · {_fileItems.Count} files · {_entityItems.Count} entities indexed";
            OnPropertyChanged(nameof(HasNoResults));
            return;
        }

        string[] tokens = q.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var scored = new List<(int Score, CommandPaletteItem Item)>();

        ScoreList(_actions, 40, q, tokens, scored);
        ScoreList(_fileItems, 15, q, tokens, scored);
        ScoreList(_entityItems, 20, q, tokens, scored);

        foreach ((_, CommandPaletteItem item) in scored
            .OrderByDescending(static x => x.Score)
            .ThenBy(static x => x.Item.Title.Length)
            .ThenBy(static x => x.Item.Title, StringComparer.OrdinalIgnoreCase)
            .Take(MaxDisplayedResults))
        {
            Results.Add(item);
        }

        if (q.Length >= 3 && Results.Count < MaxDisplayedResults)
        {
            AppendContentSearchResults(q, MaxDisplayedResults - Results.Count);
        }

        SelectedItem = Results.FirstOrDefault();
        StatusHint = Results.Count > 0
            ? $"{Results.Count} match(es) — Enter to run, ↑↓ to navigate, Esc to close"
            : $"No matches for '{q}'";
        OnPropertyChanged(nameof(HasNoResults));
    }

    private void AppendContentSearchResults(string query, int remainingSlots)
    {
        try
        {
            WorkspaceSearchReport report = _assets.Search.Search(
                query,
                useRegex: false,
                caseSensitive: false,
                includeStock: false,
                limit: Math.Min(remainingSlots * 2, 40),
                maxFiles: 500);

            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int added = 0;
            foreach (WorkspaceTextSearchHit hit in report.Hits)
            {
                if (added >= remainingSlots)
                {
                    break;
                }

                if (!seenPaths.Add(hit.VirtualPath))
                {
                    continue;
                }

                string path = hit.VirtualPath;
                string snippet = hit.LineText.Trim();
                if (snippet.Length > 100)
                {
                    snippet = snippet[..97] + "...";
                }

                Results.Add(new CommandPaletteItem(
                    Category: "Content",
                    Title: Path.GetFileName(path),
                    Subtitle: $"{path}:{hit.LineNumber} — {snippet}",
                    SearchKeywords: $"{path} {snippet}",
                    ExecuteAction: () => _onOpenFile(path)));
                added++;
            }
        }
        catch
        {
            // Non-fatal: keep existing action/file/entity matches.
        }
    }

    private static void ScoreList(
        List<CommandPaletteItem> source,
        int categoryBonus,
        string fullQuery,
        string[] tokens,
        List<(int Score, CommandPaletteItem Item)> target)
    {
        for (int i = 0; i < source.Count; i++)
        {
            CommandPaletteItem item = source[i];
            int score = ScoreItem(item, fullQuery, tokens);
            if (score > 0)
            {
                target.Add((score + categoryBonus, item));
            }
        }
    }

    private static int ScoreItem(CommandPaletteItem item, string fullQuery, string[] tokens)
    {
        if (string.Equals(item.Title, fullQuery, StringComparison.OrdinalIgnoreCase))
        {
            return 1000;
        }

        if (item.Title.StartsWith(fullQuery, StringComparison.OrdinalIgnoreCase))
        {
            return 800;
        }

        if (item.Title.Contains(fullQuery, StringComparison.OrdinalIgnoreCase))
        {
            return 650;
        }

        if (item.SearchKeywords.Contains(fullQuery, StringComparison.OrdinalIgnoreCase))
        {
            return 500;
        }

        if (tokens.Length > 1 && tokens.All(t => item.SearchKeywords.Contains(t, StringComparison.OrdinalIgnoreCase)))
        {
            return 420;
        }

        // Lightweight fuzzy subsequence match on Title
        if (fullQuery.Length >= 3 && IsSubsequence(fullQuery, item.Title))
        {
            return 250;
        }

        return 0;
    }

    private static bool IsSubsequence(string needle, string haystack)
    {
        int ni = 0;
        for (int hi = 0; hi < haystack.Length && ni < needle.Length; hi++)
        {
            if (char.ToLowerInvariant(haystack[hi]) == char.ToLowerInvariant(needle[ni]))
            {
                ni++;
            }
        }

        return ni == needle.Length;
    }
}
