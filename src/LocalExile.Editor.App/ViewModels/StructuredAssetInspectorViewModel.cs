using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Input;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;

namespace LocalExile.Editor.App.ViewModels;

public sealed record StructuredFieldItem(string Path, string Kind, string Value);

/// <summary>
/// Headless-testable ViewModel for the Structured Asset Inspector covering
/// <c>.ui</c>, <c>.env</c>, <c>.ot</c>/<c>.ao</c>/<c>.aoc</c>/<c>.it</c>, <c>.geal</c>,
/// <c>.mat</c>, <c>.fxgraph</c>, and <c>.ffx</c>.
/// </summary>
public sealed class StructuredAssetInspectorViewModel : ViewModelBase
{
    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ui", ".env", ".ot", ".otc", ".ao", ".aoc", ".it", ".itc", ".geal", ".mat", ".fxgraph", ".ffx",
    };

    private readonly IAssetService _assets;
    private readonly Action _onTransactionChanged;
    private readonly List<StructuredFieldItem> _allFields = [];

    private WorkspaceFileEntry? _selectedAsset;
    private string _fieldFilterText = string.Empty;
    private StructuredFieldItem? _selectedField;
    private string _targetScopeInput = string.Empty;
    private string _editKeyInput = string.Empty;
    private string _editValueInput = string.Empty;
    private string _structuredJsonText = "Select a .ui, .env, .ot/.ao/.it, .geal, .mat, .fxgraph, or .ffx asset.";
    private string _statusMessage = "Ready";

    public StructuredAssetInspectorViewModel(IAssetService assets, Action onTransactionChanged, Func<Task>? onSaveAndHotReload = null)
    {
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
        _onTransactionChanged = onTransactionChanged ?? throw new ArgumentNullException(nameof(onTransactionChanged));

        RefreshAssetsCommand = new RelayCommand(RefreshAssets);
        ValidateAssetCommand = new RelayCommand(ValidateSelectedAsset);
        ApplyStructuredEditCommand = new RelayCommand(ApplyStructuredEdit);
        SaveAndHotReloadCommand = new AsyncRelayCommand(
            () => onSaveAndHotReload is not null ? onSaveAndHotReload() : Task.Run(ApplyStructuredEdit),
            onError: ex => StatusMessage = $"Save & Hot Reload error: {ex.Message}");

        RefreshAssets();
    }

    public ObservableCollection<WorkspaceFileEntry> Assets { get; } = [];
    public ObservableCollection<StructuredFieldItem> FilteredFields { get; } = [];
    public ObservableCollection<EditorDiagnostic> Diagnostics { get; } = [];

    public WorkspaceFileEntry? SelectedAsset
    {
        get => _selectedAsset;
        set
        {
            if (SetField(ref _selectedAsset, value))
            {
                InspectSelected();
            }
        }
    }

    public string FieldFilterText
    {
        get => _fieldFilterText;
        set
        {
            if (SetField(ref _fieldFilterText, value))
            {
                ApplyFieldFilter();
            }
        }
    }

    public StructuredFieldItem? SelectedField
    {
        get => _selectedField;
        set
        {
            if (SetField(ref _selectedField, value) && value is not null)
            {
                int dot = value.Path.LastIndexOf('.');
                if (dot > 0)
                {
                    TargetScopeInput = value.Path[..dot];
                    EditKeyInput = value.Path[(dot + 1)..];
                }
                else
                {
                    TargetScopeInput = string.Empty;
                    EditKeyInput = value.Path;
                }

                EditValueInput = value.Value;
            }
        }
    }

    public string TargetScopeInput { get => _targetScopeInput; set => SetField(ref _targetScopeInput, value); }
    public string EditKeyInput { get => _editKeyInput; set => SetField(ref _editKeyInput, value); }
    public string EditValueInput { get => _editValueInput; set => SetField(ref _editValueInput, value); }
    public string StructuredJsonText { get => _structuredJsonText; private set => SetField(ref _structuredJsonText, value); }
    public string StatusMessage { get => _statusMessage; private set => SetField(ref _statusMessage, value); }

    public ICommand RefreshAssetsCommand { get; }
    public ICommand ValidateAssetCommand { get; }
    public ICommand ApplyStructuredEditCommand { get; }
    public ICommand SaveAndHotReloadCommand { get; }

    public void RefreshAssets()
    {
        Assets.Clear();
        foreach (WorkspaceFileEntry entry in _assets.Workspace.ListFilesByExtensions(SupportedExtensions, limit: 200))
        {
            Assets.Add(entry);
        }

        if (Assets.Count > 0 && (SelectedAsset is null || !Assets.Any(a => string.Equals(a.VirtualPath, SelectedAsset.VirtualPath, StringComparison.OrdinalIgnoreCase))))
        {
            SelectedAsset = Assets[0];
        }
        else if (Assets.Count == 0)
        {
            SelectedAsset = null;
            StructuredJsonText = "No structured assets (.ui, .env, .ot, .ao, .it, .geal, .mat, .fxgraph, .ffx) found in workspace or bundles.";
            StatusMessage = "No structured assets found.";
        }
    }

    public void LoadAssetByPath(string virtualPath)
    {
        WorkspaceFileEntry? match = Assets.FirstOrDefault(
            a => string.Equals(a.VirtualPath, virtualPath, StringComparison.OrdinalIgnoreCase));
        SelectedAsset = match ?? new WorkspaceFileEntry(virtualPath, "workspace", -1, Path.GetExtension(virtualPath));
    }

    public void InspectSelected()
    {
        _allFields.Clear();
        FilteredFields.Clear();
        Diagnostics.Clear();

        if (SelectedAsset is null)
        {
            StructuredJsonText = "Select a structured asset to inspect.";
            return;
        }

        try
        {
            string path = SelectedAsset.VirtualPath;
            string ext = Path.GetExtension(path).ToLowerInvariant();
            object inspected;

            switch (ext)
            {
                case ".ui":
                {
                    UiInspectResult ui = _assets.Ui.Inspect(path);
                    inspected = ui;
                    CollectUiFields(ui.Items, string.Empty);
                    AddDiagnostics(ui.Diagnostics);
                    break;
                }

                case ".env":
                {
                    EnvInspectResult env = _assets.ShaderEnv.InspectEnv(path);
                    inspected = env;
                    CollectJsonFields(env.Root, string.Empty);
                    AddDiagnostics(env.Diagnostics);
                    break;
                }

                case ".ot":
                case ".otc":
                case ".ao":
                case ".aoc":
                case ".it":
                case ".itc":
                {
                    ObjInspectResult obj = _assets.Obj.Inspect(path, resolveInheritance: false);
                    inspected = obj;
                    CollectObjFields(obj.Entries, string.Empty);
                    AddDiagnostics(obj.Diagnostics);
                    break;
                }

                case ".geal":
                {
                    GealInspectResult geal = _assets.Obj.InspectGeal(path);
                    inspected = geal;
                    foreach (GealScriptView sc in geal.Scripts)
                    {
                        _allFields.Add(new StructuredFieldItem($"{sc.Section}.{sc.Key}", "geal_script", $"{sc.StatementCount} stmt(s), {sc.TokenCount} token(s)"));
                    }

                    AddDiagnostics(geal.Diagnostics);
                    break;
                }

                case ".mat":
                {
                    MaterialInspectResult mat = _assets.ShaderEnv.InspectMaterial(path);
                    inspected = mat;
                    if (mat.Root is not null)
                    {
                        CollectJsonFields(mat.Root, string.Empty);
                    }

                    AddDiagnostics(mat.Diagnostics);
                    break;
                }

                case ".fxgraph":
                {
                    FxGraphInspectResult fxg = _assets.ShaderEnv.InspectFxGraph(path);
                    inspected = fxg;
                    foreach (FxGraphNodeSummary n in fxg.Nodes)
                    {
                        _allFields.Add(new StructuredFieldItem($"{n.Type}:{n.Index}", "fx_node", $"stage={n.Stage}, params={n.ParameterCount}"));
                    }

                    AddDiagnostics(fxg.Diagnostics);
                    break;
                }

                default:
                    inspected = _assets.ReadAsset(path);
                    break;
            }

            StructuredJsonText = JsonSerializer.Serialize(inspected, PrettyJson);
            ApplyFieldFilter();
            StatusMessage = $"Inspected '{path}' ({_allFields.Count} field(s), {Diagnostics.Count} diagnostic(s)).";
        }
        catch (Exception ex)
        {
            StructuredJsonText = $"Inspection failed: {ex.Message}";
            StatusMessage = StructuredJsonText;
        }
    }

    public void ValidateSelectedAsset()
    {
        if (SelectedAsset is null)
        {
            StatusMessage = "No asset selected.";
            return;
        }

        try
        {
            AssetValidateResult res = _assets.ValidateAsset(SelectedAsset.VirtualPath);
            Diagnostics.Clear();
            AddDiagnostics(res.Diagnostics);
            StatusMessage = res.Valid
                ? $"VALID ({res.Format}) — 0 error(s)."
                : $"INVALID ({res.Format}) — {res.Diagnostics.Count} diagnostic(s).";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Validation error: {ex.Message}";
        }
    }

    public void ApplyStructuredEdit()
    {
        if (SelectedAsset is null)
        {
            StatusMessage = "Select an asset before editing.";
            return;
        }

        if (string.IsNullOrWhiteSpace(EditKeyInput))
        {
            StatusMessage = "Enter a key / JSON path to update.";
            return;
        }

        string path = SelectedAsset.VirtualPath;
        string ext = Path.GetExtension(path).ToLowerInvariant();
        string key = EditKeyInput.Trim();
        string scope = TargetScopeInput.Trim();

        try
        {
            (bool ok, string? txId, string? errorCode, string? errorMessage) = ext switch
            {
                ".ui" => Unpack(_assets.Ui.Edit(path, new UiEditRequest("set_property", ControlId: scope, Key: key, Value: EditValueInput))),
                ".env" => PatchEnvField(path, string.IsNullOrEmpty(scope) ? key : $"{scope}.{key}", EditValueInput),
                ".mat" => PatchMatField(path, string.IsNullOrEmpty(scope) ? key : $"{scope}.{key}", EditValueInput),
                ".ot" or ".otc" or ".ao" or ".aoc" or ".it" or ".itc" =>
                    Unpack(_assets.Obj.Edit(path, new ObjEditRequest("set_key", Section: string.IsNullOrEmpty(scope) ? null : scope, Key: key, Value: EditValueInput))),
                _ => throw new EditorException(EditorErrorCodes.UnsupportedFormat, $"Inline structured edit is not supported for '{ext}'."),
            };

            if (ok)
            {
                InspectSelected();
                _onTransactionChanged();
                StatusMessage = $"Updated '{key}' in '{path}' ({txId}).";
            }
            else
            {
                StatusMessage = $"Edit failed ({errorCode}): {errorMessage}";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Structured edit error: {ex.Message}";
        }
    }

    private (bool Ok, string? TransactionId, string? ErrorCode, string? ErrorMessage) PatchEnvField(string path, string jsonPath, string rawValue)
    {
        JsonElement? parsed = TryParseJsonLiteral(rawValue);
        return parsed.HasValue
            ? Unpack(_assets.ShaderEnv.PatchEnv(path, jsonPath, value: parsed.Value))
            : Unpack(_assets.ShaderEnv.PatchEnv(path, jsonPath, stringValue: rawValue));
    }

    private (bool Ok, string? TransactionId, string? ErrorCode, string? ErrorMessage) PatchMatField(string path, string jsonPath, string rawValue)
    {
        JsonElement? parsed = TryParseJsonLiteral(rawValue);
        return parsed.HasValue
            ? Unpack(_assets.ShaderEnv.EditMaterial(path, "set_property", jsonPath: jsonPath, value: parsed.Value))
            : Unpack(_assets.ShaderEnv.EditMaterial(path, "set_property", jsonPath: jsonPath, stringValue: rawValue));
    }

    private static (bool Ok, string? TransactionId, string? ErrorCode, string? ErrorMessage) Unpack<T>(AssetOperationResult<T> result)
    {
        return (result.Ok, result.TransactionId, result.ErrorCode, result.ErrorMessage);
    }

    private void CollectUiFields(IReadOnlyList<UiNodeDto> items, string currentControlId)
    {
        foreach (UiNodeDto item in items)
        {
            if (item.Kind == "const" && item.Name is not null)
            {
                _allFields.Add(new StructuredFieldItem(item.Name, "const", item.Value ?? string.Empty));
            }
            else if (item.Kind == "property" && item.Key is not null)
            {
                string path = string.IsNullOrEmpty(currentControlId) ? item.Key : $"{currentControlId}.{item.Key}";
                _allFields.Add(new StructuredFieldItem(path, "ui_property", item.Value ?? string.Empty));
            }
            else if (item.Kind == "block" && item.Items is not null)
            {
                string? idProp = item.Items.FirstOrDefault(static n => n.Kind == "property" && n.Key == "id")?.Value?.Trim().Trim('"');
                string nextScope = !string.IsNullOrEmpty(idProp) ? idProp : (item.TypeName ?? currentControlId);
                CollectUiFields(item.Items, nextScope);
            }
        }
    }

    private void CollectObjFields(IReadOnlyList<ObjEntryDto> entries, string section)
    {
        foreach (ObjEntryDto entry in entries)
        {
            if (entry.Kind == "section" && entry.Name is not null && entry.Entries is not null)
            {
                CollectObjFields(entry.Entries, entry.Name);
            }
            else if (entry.Kind == "kv" && entry.Key is not null)
            {
                string path = string.IsNullOrEmpty(section) ? entry.Key : $"{section}.{entry.Key}";
                _allFields.Add(new StructuredFieldItem(path, "obj_kv", entry.Value ?? string.Empty));
            }
            else if (entry.Kind == "script" && entry.Key is not null)
            {
                string path = string.IsNullOrEmpty(section) ? entry.Key : $"{section}.{entry.Key}";
                _allFields.Add(new StructuredFieldItem(path, "geal_script", $"{entry.StatementCount ?? 0} stmt(s)"));
            }
        }
    }

    private void CollectJsonFields(JsonNode? node, string prefix)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (KeyValuePair<string, JsonNode?> kv in obj)
                {
                    string next = string.IsNullOrEmpty(prefix) ? kv.Key : $"{prefix}.{kv.Key}";
                    CollectJsonFields(kv.Value, next);
                }
                break;

            case JsonArray arr:
                _allFields.Add(new StructuredFieldItem(prefix, "array", arr.ToJsonString()));
                break;

            case JsonValue val:
                _allFields.Add(new StructuredFieldItem(prefix, "value", val.ToJsonString()));
                break;
        }
    }

    private void AddDiagnostics(IReadOnlyList<EditorDiagnostic> diags)
    {
        foreach (EditorDiagnostic d in diags)
        {
            Diagnostics.Add(d);
        }
    }

    private void ApplyFieldFilter()
    {
        FilteredFields.Clear();
        string q = FieldFilterText.Trim();
        foreach (StructuredFieldItem f in _allFields)
        {
            if (string.IsNullOrEmpty(q)
                || f.Path.Contains(q, StringComparison.OrdinalIgnoreCase)
                || f.Value.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredFields.Add(f);
            }
        }
    }

    private static JsonElement? TryParseJsonLiteral(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(raw.Trim());
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
