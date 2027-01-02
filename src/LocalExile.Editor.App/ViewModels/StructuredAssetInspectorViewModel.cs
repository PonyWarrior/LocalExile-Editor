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
        ".arm", ".tsi", ".tgt", ".tdt", ".rs", ".hlsl", ".pet", ".dds", ".bank", ".bnk", ".wem",
    };

    private readonly IAssetService _assets;
    private readonly Action _onTransactionChanged;
    private readonly List<StructuredFieldItem> _allFields = [];
    private readonly RelayCommand _restoreRevisionCommand;

    private WorkspaceFileEntry? _selectedAsset;
    private RevisionEntry? _selectedRevision;
    private string _fieldFilterText = string.Empty;
    private StructuredFieldItem? _selectedField;
    private string _selectedAction = "set_key";
    private string _targetScopeInput = string.Empty;
    private string _editKeyInput = string.Empty;
    private string _editValueInput = string.Empty;
    private bool _isDryRunPreview;
    private bool _resolveInheritance;
    private string _dryRunDiffPreview = string.Empty;
    private string _gealSnippetInput = string.Empty;
    private string _gealSnippetOutput = string.Empty;
    private string _scaffoldKind = AssetScaffoldKind.EntityOtAo;
    private string _scaffoldId = string.Empty;
    private string _scaffoldDisplayName = string.Empty;
    private bool _scaffoldForce;
    private string _armAsciiPreview = string.Empty;
    private string _armGridSummary = string.Empty;
    private string _structuredJsonText = "Select a .ui, .env, .ot/.ao/.it, .geal, .mat, .fxgraph, .ffx, .arm, .tsi, .tgt, .tdt, .rs, .hlsl, or .pet asset.";
    private string _statusMessage = "Ready";

    public StructuredAssetInspectorViewModel(IAssetService assets, Action onTransactionChanged, Func<Task>? onSaveAndHotReload = null)
    {
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
        _onTransactionChanged = onTransactionChanged ?? throw new ArgumentNullException(nameof(onTransactionChanged));

        foreach (AssetScaffoldTemplateInfo t in _assets.Scaffolds.ListTemplates())
        {
            ScaffoldKinds.Add(t.Kind);
        }

        RefreshAssetsCommand = new RelayCommand(RefreshAssets);
        ValidateAssetCommand = new RelayCommand(ValidateSelectedAsset);
        ValidateGealCommand = new RelayCommand(ValidateSelectedGeal);
        ValidateGealSnippetCommand = new RelayCommand(ValidateGealSnippet);
        ScaffoldAssetCommand = new RelayCommand(RunScaffoldAsset);
        PreviewStructuredEditCommand = new RelayCommand(() => ExecuteStructuredEdit(dryRunOverride: true));
        ApplyStructuredEditCommand = new RelayCommand(ApplyStructuredEdit);
        SaveAndHotReloadCommand = new AsyncRelayCommand(
            () => onSaveAndHotReload is not null ? onSaveAndHotReload() : Task.Run(ApplyStructuredEdit),
            onError: ex => StatusMessage = $"Hot-reload error: {ex.Message}");
        RefreshRevisionsCommand = new RelayCommand(RefreshRevisions);
        _restoreRevisionCommand = new RelayCommand(RestoreSelectedRevision, () => CanRestoreRevision);
        RestoreRevisionCommand = _restoreRevisionCommand;

        RefreshAssets();
    }

    public ObservableCollection<WorkspaceFileEntry> Assets { get; } = [];
    public ObservableCollection<StructuredFieldItem> FilteredFields { get; } = [];
    public ObservableCollection<EditorDiagnostic> Diagnostics { get; } = [];
    public ObservableCollection<string> AvailableActions { get; } = [];
    public ObservableCollection<string> ScaffoldKinds { get; } = [];
    public ObservableCollection<RevisionEntry> Revisions { get; } = [];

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
    public bool CanRestoreRevision => _assets.Workspace.AllowWrites && SelectedAsset is not null && SelectedRevision is not null;
    public ICommand RefreshRevisionsCommand { get; }
    public ICommand RestoreRevisionCommand { get; }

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

    public string SelectedAction { get => _selectedAction; set => SetField(ref _selectedAction, value); }
    public string TargetScopeInput { get => _targetScopeInput; set => SetField(ref _targetScopeInput, value); }
    public string EditKeyInput { get => _editKeyInput; set => SetField(ref _editKeyInput, value); }
    public string EditValueInput { get => _editValueInput; set => SetField(ref _editValueInput, value); }
    public bool IsDryRunPreview { get => _isDryRunPreview; set => SetField(ref _isDryRunPreview, value); }
    public bool ResolveInheritance
    {
        get => _resolveInheritance;
        set
        {
            if (SetField(ref _resolveInheritance, value) && SelectedAsset is not null)
            {
                InspectSelected();
            }
        }
    }
    public string DryRunDiffPreview { get => _dryRunDiffPreview; private set => SetField(ref _dryRunDiffPreview, value); }
    public bool HasDryRunDiffPreview => !string.IsNullOrWhiteSpace(_dryRunDiffPreview);
    public string GealSnippetInput { get => _gealSnippetInput; set => SetField(ref _gealSnippetInput, value); }
    public string GealSnippetOutput { get => _gealSnippetOutput; private set => SetField(ref _gealSnippetOutput, value); }
    public string ScaffoldKind { get => _scaffoldKind; set => SetField(ref _scaffoldKind, value); }
    public string ScaffoldId { get => _scaffoldId; set => SetField(ref _scaffoldId, value); }
    public string ScaffoldDisplayName { get => _scaffoldDisplayName; set => SetField(ref _scaffoldDisplayName, value); }
    public bool ScaffoldForce { get => _scaffoldForce; set => SetField(ref _scaffoldForce, value); }
    public string ArmAsciiPreview { get => _armAsciiPreview; private set => SetField(ref _armAsciiPreview, value); }
    public string ArmGridSummary { get => _armGridSummary; private set => SetField(ref _armGridSummary, value); }
    public bool HasArmGridPreview => !string.IsNullOrEmpty(_armAsciiPreview);
    public string StructuredJsonText { get => _structuredJsonText; private set => SetField(ref _structuredJsonText, value); }
    public string StatusMessage { get => _statusMessage; private set => SetField(ref _statusMessage, value); }

    public ICommand RefreshAssetsCommand { get; }
    public ICommand ValidateAssetCommand { get; }
    public ICommand ValidateGealCommand { get; }
    public ICommand ValidateGealSnippetCommand { get; }
    public ICommand ScaffoldAssetCommand { get; }
    public ICommand PreviewStructuredEditCommand { get; }
    public ICommand ApplyStructuredEditCommand { get; }
    public ICommand SaveAndHotReloadCommand { get; }

    public void RefreshAssets()
    {
        Assets.Clear();
        foreach (WorkspaceFileEntry entry in _assets.Workspace.ListFilesByExtensions(SupportedExtensions, limit: int.MaxValue))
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
        WorkspaceFileEntry target = match ?? new WorkspaceFileEntry(virtualPath, "workspace", -1, Path.GetExtension(virtualPath));
        bool sameValue = Equals(_selectedAsset, target);
        SelectedAsset = target;
        if (sameValue)
        {
            // Force a fresh disk read when reloading the same virtual path (WorkspaceFileEntry is a record).
            InspectSelected();
        }
    }

    public void InspectSelected()
    {
        _allFields.Clear();
        FilteredFields.Clear();
        Diagnostics.Clear();
        ArmAsciiPreview = string.Empty;
        ArmGridSummary = string.Empty;
        OnPropertyChanged(nameof(HasArmGridPreview));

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
                    ObjInspectResult obj = _assets.Obj.Inspect(path, resolveInheritance: ResolveInheritance);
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

                case ".arm":
                case ".tsi":
                case ".tgt":
                case ".tdt":
                case ".rs":
                {
                    TerrainInspectResult terrain = _assets.Terrain.Inspect(path);
                    inspected = terrain;
                    JsonNode? modelNode = JsonSerializer.SerializeToNode(terrain.Model, PrettyJson);
                    CollectJsonFields(modelNode, string.Empty);
                    AddDiagnostics(terrain.Diagnostics);
                    if (ext == ".arm")
                    {
                        byte[] armBytes = _assets.Workspace.ReadBytes(path, out _);
                        ArmGridPreviewModel preview = ArmGridPreviewService.BuildPreview(armBytes, path);
                        ArmAsciiPreview = preview.AsciiPreview;
                        ArmGridSummary = $"{preview.Width}x{preview.Height}, {preview.Dictionary.Count} dict entry(ies)";
                        OnPropertyChanged(nameof(HasArmGridPreview));
                    }
                    break;
                }

                case ".pet":
                {
                    byte[] petBytes = _assets.Workspace.ReadBytes(path, out string petSource);
                    string petText = LocalExile.Client.AssetPipeline.Codecs.AssetTextEncoding.NormalizeToLf(
                        LocalExile.Client.AssetPipeline.Codecs.AssetTextEncoding.DecodeForPath(petBytes, path));
                    PetDocument petDoc = PetParticleCodec.ParseText(petText, path);
                    IReadOnlyList<EditorDiagnostic> petDiags = PetParticleCodec.ValidateText(petText, path);
                    inspected = new PetInspectResult(path, petSource, petDoc, petDiags);
                    foreach (PetProperty p in petDoc.RootProperties)
                    {
                        _allFields.Add(new StructuredFieldItem(p.Key, "pet_root", p.Value));
                    }

                    foreach (PetSection sec in petDoc.Sections)
                    {
                        foreach (PetProperty p in sec.Properties)
                        {
                            _allFields.Add(new StructuredFieldItem($"{sec.Name}.{p.Key}", "pet_prop", p.Value));
                        }
                    }

                    AddDiagnostics(petDiags);
                    break;
                }

                case ".hlsl":
                {
                    byte[] hlslBytes = _assets.Workspace.ReadBytes(path, out string hlslSource);
                    string hlslText = LocalExile.Client.AssetPipeline.Codecs.AssetTextEncoding.NormalizeToLf(
                        LocalExile.Client.AssetPipeline.Codecs.AssetTextEncoding.DecodeForPath(hlslBytes, path));
                    HlslValidationResult hlslRes = HlslValidationService.Validate(hlslText, path);
                    inspected = new { virtualPath = path, source = hlslSource, validation = hlslRes };
                    foreach (HlslSymbolInfo sym in hlslRes.Symbols)
                    {
                        _allFields.Add(new StructuredFieldItem(sym.Name, $"hlsl_{sym.Kind}", $"line {sym.LineNumber}"));
                    }

                    AddDiagnostics(hlslRes.Diagnostics);
                    break;
                }

                case ".dds":
                {
                    byte[] ddsBytes = _assets.Workspace.ReadBytes(path, out string ddsSource);
                    DdsDetailedInfo ddsInfo = DdsInspectionService.Inspect(ddsBytes);
                    inspected = new { virtualPath = path, source = ddsSource, sizeBytes = ddsBytes.Length, dds = ddsInfo };
                    _allFields.Add(new StructuredFieldItem("header.isValid", "bool", ddsInfo.Header.IsValid.ToString()));
                    _allFields.Add(new StructuredFieldItem("header.dimensions", "size", $"{ddsInfo.Header.Width}x{ddsInfo.Header.Height}"));
                    _allFields.Add(new StructuredFieldItem("header.format", "string", ddsInfo.Header.FormatName));
                    _allFields.Add(new StructuredFieldItem("header.dxgiFormat", "uint", ddsInfo.Header.DxgiFormat?.ToString() ?? string.Empty));
                    _allFields.Add(new StructuredFieldItem("header.mipCount", "uint", ddsInfo.Header.MipCount.ToString()));
                    _allFields.Add(new StructuredFieldItem("hasAlphaChannel", "bool", ddsInfo.HasAlphaChannel.ToString()));
                    _allFields.Add(new StructuredFieldItem("pixelDataOffset", "int", ddsInfo.PixelDataOffset.ToString()));
                    _allFields.Add(new StructuredFieldItem("sizeBytes", "int", ddsBytes.Length.ToString()));
                    if (!ddsInfo.Header.IsValid)
                    {
                        Diagnostics.Add(new EditorDiagnostic("DDS001", "error", path, "header", $"Invalid DDS payload ({ddsBytes.Length} byte(s))."));
                    }
                    break;
                }

                case ".bnk":
                {
                    byte[] bnkBytes = _assets.Workspace.ReadBytes(path, out string bnkSource);
                    WwiseBankInfo bnkInfo = WwiseAudioInspector.InspectBank(bnkBytes);
                    inspected = new { virtualPath = path, source = bnkSource, parsed = bnkInfo };
                    _allFields.Add(new StructuredFieldItem("isValid", "bool", bnkInfo.IsValid.ToString()));
                    _allFields.Add(new StructuredFieldItem("bankVersion", "uint", bnkInfo.BankVersion.ToString()));
                    _allFields.Add(new StructuredFieldItem("soundBankId", "hex", $"0x{bnkInfo.SoundBankId:X8}"));
                    _allFields.Add(new StructuredFieldItem("chunks", "int", bnkInfo.Chunks.Count.ToString()));
                    _allFields.Add(new StructuredFieldItem("mediaEntries", "int", bnkInfo.MediaEntries.Count.ToString()));
                    _allFields.Add(new StructuredFieldItem("hircObjectCount", "uint", bnkInfo.HircObjectCount.ToString()));
                    _allFields.Add(new StructuredFieldItem("sizeBytes", "int", bnkInfo.SizeBytes.ToString()));
                    if (!bnkInfo.IsValid)
                    {
                        Diagnostics.Add(new EditorDiagnostic("BNK001", "error", path, "header", bnkInfo.Summary));
                    }
                    break;
                }

                case ".wem":
                {
                    byte[] wemBytes = _assets.Workspace.ReadBytes(path, out string wemSource);
                    WwiseWemInfo wemInfo = WwiseAudioInspector.InspectWem(wemBytes);
                    inspected = new { virtualPath = path, source = wemSource, parsed = wemInfo };
                    _allFields.Add(new StructuredFieldItem("isValid", "bool", wemInfo.IsValid.ToString()));
                    _allFields.Add(new StructuredFieldItem("codecName", "string", wemInfo.CodecName));
                    _allFields.Add(new StructuredFieldItem("channels", "ushort", wemInfo.Channels.ToString()));
                    _allFields.Add(new StructuredFieldItem("sampleRate", "uint", wemInfo.SampleRate.ToString()));
                    _allFields.Add(new StructuredFieldItem("bitsPerSample", "ushort", wemInfo.BitsPerSample.ToString()));
                    _allFields.Add(new StructuredFieldItem("dataChunkBytes", "uint", wemInfo.DataChunkBytes.ToString()));
                    _allFields.Add(new StructuredFieldItem("sizeBytes", "int", wemInfo.SizeBytes.ToString()));
                    if (!wemInfo.IsValid)
                    {
                        Diagnostics.Add(new EditorDiagnostic("WEM001", "error", path, "header", wemInfo.Summary));
                    }
                    break;
                }

                case ".bank":
                {
                    byte[] bankBytes = _assets.Workspace.ReadBytes(path, out string bankSource);
                    string magic = bankBytes.Length >= 4 ? System.Text.Encoding.ASCII.GetString(bankBytes, 0, 4) : string.Empty;
                    bool isValidBank = string.Equals(magic, "FSB5", StringComparison.Ordinal)
                        || string.Equals(magic, "RIFF", StringComparison.Ordinal);
                    inspected = new { virtualPath = path, source = bankSource, sizeBytes = bankBytes.Length, magic, isValid = isValidBank };
                    _allFields.Add(new StructuredFieldItem("magic", "string", magic));
                    _allFields.Add(new StructuredFieldItem("isValid", "bool", isValidBank.ToString()));
                    _allFields.Add(new StructuredFieldItem("sizeBytes", "int", bankBytes.Length.ToString()));
                    if (!isValidBank)
                    {
                        Diagnostics.Add(new EditorDiagnostic("BANK001", "error", path, "header", $"Invalid FMOD .bank payload ({bankBytes.Length} byte(s)): expected RIFF or FSB5 header."));
                    }
                    break;
                }

                default:
                    inspected = _assets.ReadAsset(path);
                    break;
            }

            UpdateAvailableActions(ext);
            StructuredJsonText = JsonSerializer.Serialize(inspected, PrettyJson);
            ApplyFieldFilter();
            RefreshRevisions();
            StatusMessage = $"Inspected '{path}' ({_allFields.Count} field(s), {Diagnostics.Count} diagnostic(s)).";
        }
        catch (Exception ex)
        {
            RefreshRevisions();
            StructuredJsonText = $"Inspection failed: {ex.Message}";
            StatusMessage = StructuredJsonText;
        }
    }

    public void RefreshRevisions()
    {
        Revisions.Clear();
        if (SelectedAsset is not null)
        {
            try
            {
                foreach (RevisionEntry entry in _assets.Revisions.ListRevisions(SelectedAsset.VirtualPath))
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
        if (SelectedAsset is null || SelectedRevision is null)
        {
            StatusMessage = "Select a revision to restore.";
            return;
        }

        if (!_assets.Workspace.AllowWrites)
        {
            StatusMessage = $"Write blocked ({EditorErrorCodes.ReadOnlyMode}): launch with --allow-writes to restore revisions.";
            return;
        }

        try
        {
            RestoreRevisionResult res = _assets.Revisions.RestoreRevision(SelectedAsset.VirtualPath, SelectedRevision.Id);
            InspectSelected();
            _onTransactionChanged();
            StatusMessage = res.Message;
        }
        catch (Exception ex)
        {
            StatusMessage = $"Restore revision failed: {ex.Message}";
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

    public void ValidateSelectedGeal()
    {
        if (SelectedAsset is null)
        {
            StatusMessage = "No asset selected.";
            return;
        }

        try
        {
            GealInspectResult geal = _assets.Obj.InspectGeal(SelectedAsset.VirtualPath);
            Diagnostics.Clear();
            AddDiagnostics(geal.Diagnostics);
            StructuredJsonText = JsonSerializer.Serialize(geal, PrettyJson);
            int errorCount = geal.Diagnostics.Count(static d => string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase));
            StatusMessage = errorCount == 0
                ? $"GEAL VALID — {geal.Scripts.Count} script(s), 0 error(s)."
                : $"GEAL INVALID — {geal.Scripts.Count} script(s), {errorCount} error(s).";
        }
        catch (Exception ex)
        {
            StatusMessage = $"GEAL validation error: {ex.Message}";
        }
    }

    public void ValidateGealSnippet()
    {
        try
        {
            GealValidateResult result = _assets.Obj.ValidateGeal(scriptSource: GealSnippetInput ?? string.Empty);
            Diagnostics.Clear();
            AddDiagnostics(result.Diagnostics);

            if (result.Valid)
            {
                GealSnippetOutput = string.IsNullOrWhiteSpace(result.FormattedSource)
                    ? $"VALID ({result.ScriptCount} script(s), 0 error(s))."
                    : $"VALID ({result.ScriptCount} script(s), 0 error(s)).\n\n{result.FormattedSource}";
                StatusMessage = $"GEAL snippet VALID ({result.ScriptCount} script(s), 0 error(s)).";
            }
            else
            {
                string errors = string.Join("\n", result.Diagnostics.Select(static d => $"[{d.Severity}] {d.Code}: {d.Message}"));
                GealSnippetOutput = $"INVALID ({result.Diagnostics.Count} diagnostic(s)):\n{errors}";
                StatusMessage = $"GEAL snippet INVALID ({result.Diagnostics.Count} diagnostic(s)).";
            }
        }
        catch (Exception ex)
        {
            GealSnippetOutput = $"GEAL validation error: {ex.Message}";
            StatusMessage = GealSnippetOutput;
        }
    }

    public void RunScaffoldAsset()
    {
        if (string.IsNullOrWhiteSpace(ScaffoldId))
        {
            StatusMessage = "Enter a Scaffold ID before creating an overlay.";
            return;
        }

        string displayName = string.IsNullOrWhiteSpace(ScaffoldDisplayName) ? ScaffoldId.Trim() : ScaffoldDisplayName.Trim();
        var req = new AssetScaffoldRequest(
            Kind: string.IsNullOrWhiteSpace(ScaffoldKind) ? AssetScaffoldKind.EntityOtAo : ScaffoldKind,
            Id: ScaffoldId.Trim(),
            DisplayName: displayName);

        AssetOperationResult<AssetScaffoldResult> res = _assets.Scaffolds.CreateScaffold(req, dryRun: IsDryRunPreview, force: ScaffoldForce);
        if (!res.Ok || res.Data is null)
        {
            StatusMessage = $"Scaffold failed ({res.ErrorCode}): {res.ErrorMessage}";
            return;
        }

        if (IsDryRunPreview)
        {
            DryRunDiffPreview = FormatDiffPreview(res.Diff);
            OnPropertyChanged(nameof(HasDryRunDiffPreview));
            StatusMessage = $"Scaffold dry-run OK ({res.Data.CreatedPaths.Count} file(s)).";
            return;
        }

        RefreshAssets();
        string? firstSupported = res.Data.CreatedPaths.FirstOrDefault(p => SupportedExtensions.Contains(Path.GetExtension(p)));
        if (firstSupported is not null)
        {
            LoadAssetByPath(firstSupported);
        }

        _onTransactionChanged();
        StatusMessage = $"Scaffolded {res.Data.Kind} '{res.Data.DisplayName}' ({res.Data.CreatedPaths.Count} file(s)).";
    }

    public void ApplyStructuredEdit() => TryApplyStructuredEdit();

    public bool TryApplyStructuredEdit() => ExecuteStructuredEdit(dryRunOverride: null);

    public bool ExecuteStructuredEdit(bool? dryRunOverride = null)
    {
        if (SelectedAsset is null)
        {
            StatusMessage = "Select an asset before editing.";
            return false;
        }

        string path = SelectedAsset.VirtualPath;
        string ext = Path.GetExtension(path).ToLowerInvariant();
        string action = string.IsNullOrWhiteSpace(SelectedAction)
            ? GetDefaultActionForExtension(ext)
            : SelectedAction.Trim().ToLowerInvariant();
        string key = (EditKeyInput ?? string.Empty).Trim();
        string scope = (TargetScopeInput ?? string.Empty).Trim();
        bool dryRun = dryRunOverride ?? IsDryRunPreview;

        try
        {
            (bool ok, string? txId, string? errorCode, string? errorMessage, SemanticDiff? diff) = ext switch
            {
                ".ui" => ExecuteUiEdit(path, action, scope, key, EditValueInput, dryRun),
                ".env" => ExecuteEnvEdit(path, action, scope, key, EditValueInput, dryRun),
                ".mat" => ExecuteMatEdit(path, action, scope, key, EditValueInput, dryRun),
                ".ot" or ".otc" or ".ao" or ".aoc" or ".it" or ".itc" => ExecuteObjEdit(path, action, scope, key, EditValueInput, dryRun),
                ".arm" => ExecuteArmEdit(path, action, scope, key, EditValueInput, dryRun),
                ".tsi" => ExecuteTsiEdit(path, action, key, EditValueInput, dryRun),
                ".tgt" or ".tdt" or ".rs" => ExecuteTerrainLineEdit(path, action, key, EditValueInput, dryRun),
                ".pet" => ExecutePetEdit(path, action, scope, key, EditValueInput, dryRun),
                ".hlsl" => ExecuteHlslEdit(path, action, key, EditValueInput, dryRun),
                ".dds" => ExecuteDdsEdit(path, action, EditValueInput, dryRun),
                _ => throw new EditorException(EditorErrorCodes.UnsupportedFormat, $"Inline structured edit is not supported for '{ext}'."),
            };

            if (ok)
            {
                if (dryRun)
                {
                    DryRunDiffPreview = FormatDiffPreview(diff);
                    OnPropertyChanged(nameof(HasDryRunDiffPreview));
                    StatusMessage = $"Dry-run preview OK ({action} on '{path}'): {diff?.Summary ?? "no changes"}";
                }
                else
                {
                    DryRunDiffPreview = string.Empty;
                    OnPropertyChanged(nameof(HasDryRunDiffPreview));
                    InspectSelected();
                    _onTransactionChanged();
                    StatusMessage = action is "set_key" or "set_property"
                        ? $"Updated '{key}' in '{path}' ({txId})."
                        : $"Applied '{action}' on '{path}' ({txId}).";
                }

                return true;
            }

            StatusMessage = $"Edit failed ({errorCode}): {errorMessage}";
            return false;
        }
        catch (Exception ex)
        {
            StatusMessage = $"Structured edit error: {ex.Message}";
            return false;
        }
    }

    private (bool Ok, string? TransactionId, string? ErrorCode, string? ErrorMessage, SemanticDiff? Diff) ExecuteUiEdit(
        string path, string action, string scope, string key, string rawValue, bool dryRun)
    {
        UiEditRequest req = action switch
        {
            "set_property" => new UiEditRequest("set_property", ControlId: scope, Key: RequireInput(key, "key"), Value: rawValue),
            "remove_property" or "remove_key" => new UiEditRequest("remove_property", ControlId: scope, Key: RequireInput(key, "key")),
            "add_control" => new UiEditRequest("add_control", ControlId: key, ControlType: string.IsNullOrWhiteSpace(rawValue) ? "Control" : rawValue.Trim(), ParentControlId: string.IsNullOrWhiteSpace(scope) ? null : scope),
            "remove_control" => new UiEditRequest("remove_control", ControlId: string.IsNullOrWhiteSpace(scope) ? RequireInput(key, "controlId") : scope),
            "set_const" => new UiEditRequest("set_const", ConstName: RequireInput(key, "constName"), Value: rawValue),
            _ => throw new EditorException(EditorErrorCodes.InvalidArgument, $"Unsupported .ui action '{action}'."),
        };

        return Unpack(_assets.Ui.Edit(path, req, dryRun));
    }

    private (bool Ok, string? TransactionId, string? ErrorCode, string? ErrorMessage, SemanticDiff? Diff) ExecuteObjEdit(
        string path, string action, string scope, string key, string rawValue, bool dryRun)
    {
        ObjEditRequest req = action switch
        {
            "set_key" or "set_property" => new ObjEditRequest("set_key", Section: string.IsNullOrEmpty(scope) ? null : scope, Key: RequireInput(key, "key"), Value: rawValue),
            "remove_key" or "remove_property" => new ObjEditRequest("remove_key", Section: string.IsNullOrEmpty(scope) ? null : scope, Key: RequireInput(key, "key")),
            "add_section" => new ObjEditRequest("add_section", Section: string.IsNullOrEmpty(scope) ? RequireInput(key, "section") : scope),
            "set_extends" or "add_extends" => new ObjEditRequest("add_extends", ParentPath: string.IsNullOrWhiteSpace(rawValue) ? RequireInput(key, "parentPath") : rawValue.Trim()),
            "remove_extends" => new ObjEditRequest("remove_extends", ParentPath: string.IsNullOrWhiteSpace(rawValue) ? RequireInput(key, "parentPath") : rawValue.Trim()),
            "set_script" => new ObjEditRequest("set_script", Section: string.IsNullOrEmpty(scope) ? null : scope, Key: RequireInput(key, "key"), ScriptSource: rawValue),
            _ => throw new EditorException(EditorErrorCodes.InvalidArgument, $"Unsupported object action '{action}'."),
        };

        return Unpack(_assets.Obj.Edit(path, req, dryRun));
    }

    private (bool Ok, string? TransactionId, string? ErrorCode, string? ErrorMessage, SemanticDiff? Diff) ExecuteEnvEdit(
        string path, string action, string scope, string key, string rawValue, bool dryRun)
    {
        string jsonPath = string.IsNullOrEmpty(scope) ? RequireInput(key, "jsonPath") : $"{scope}.{RequireInput(key, "key")}";
        if (action is "remove_property" or "remove_key" or "remove_json_path")
        {
            return Unpack(_assets.Terrain.Edit(path, new TerrainEditRequest("remove_json_path", JsonPath: jsonPath), dryRun));
        }

        JsonElement? parsed = TryParseJsonLiteral(rawValue);
        return parsed.HasValue
            ? Unpack(_assets.ShaderEnv.PatchEnv(path, jsonPath, value: parsed.Value, dryRun: dryRun))
            : Unpack(_assets.ShaderEnv.PatchEnv(path, jsonPath, stringValue: rawValue, dryRun: dryRun));
    }

    private (bool Ok, string? TransactionId, string? ErrorCode, string? ErrorMessage, SemanticDiff? Diff) ExecuteMatEdit(
        string path, string action, string scope, string key, string rawValue, bool dryRun)
    {
        if (action == "set_graph")
        {
            return Unpack(_assets.ShaderEnv.EditMaterial(path, "set_graph", stringValue: RequireInput(rawValue, "graph path"), dryRun: dryRun));
        }

        string jsonPath = string.IsNullOrEmpty(scope) ? RequireInput(key, "jsonPath") : $"{scope}.{RequireInput(key, "key")}";
        if (action is "remove_property" or "remove_key")
        {
            return Unpack(_assets.ShaderEnv.EditMaterial(path, "remove_property", jsonPath: jsonPath, dryRun: dryRun));
        }

        JsonElement? parsed = TryParseJsonLiteral(rawValue);
        return parsed.HasValue
            ? Unpack(_assets.ShaderEnv.EditMaterial(path, "set_property", jsonPath: jsonPath, value: parsed.Value, dryRun: dryRun))
            : Unpack(_assets.ShaderEnv.EditMaterial(path, "set_property", jsonPath: jsonPath, stringValue: rawValue, dryRun: dryRun));
    }

    private (bool Ok, string? TransactionId, string? ErrorCode, string? ErrorMessage, SemanticDiff? Diff) ExecutePetEdit(
        string path, string action, string scope, string key, string rawValue, bool dryRun)
    {
        string targetKey = RequireInput(key, "key");
        byte[] beforeBytes = _assets.Workspace.ReadBytes(path, out _);
        string beforeText = LocalExile.Client.AssetPipeline.Codecs.AssetTextEncoding.NormalizeToLf(
            LocalExile.Client.AssetPipeline.Codecs.AssetTextEncoding.DecodeForPath(beforeBytes, path));
        PetDocument doc = PetParticleCodec.ParseText(beforeText, path);
        var lines = doc.RawLines is not null
            ? doc.RawLines.ToList()
            : PetParticleCodec.Format(doc).Split('\n').ToList();

        PetProperty? match = null;
        if (!string.IsNullOrWhiteSpace(scope))
        {
            PetSection? sec = doc.Sections.FirstOrDefault(s => string.Equals(s.Name, scope, StringComparison.OrdinalIgnoreCase));
            match = sec?.Properties.FirstOrDefault(p => string.Equals(p.Key, targetKey, StringComparison.OrdinalIgnoreCase));
        }

        match ??= doc.RootProperties
            .Concat(doc.Sections.SelectMany(static s => s.Properties))
            .FirstOrDefault(p => string.Equals(p.Key, targetKey, StringComparison.OrdinalIgnoreCase));

        if (action is "remove_property" or "remove_key")
        {
            if (match is null || match.LineNumber < 1 || match.LineNumber > lines.Count)
            {
                throw new EditorException(EditorErrorCodes.NotFound, $"Property '{targetKey}' not found in '{path}'.");
            }

            lines.RemoveAt(match.LineNumber - 1);
        }
        else if (match is not null && match.LineNumber >= 1 && match.LineNumber <= lines.Count)
        {
            string origLine = lines[match.LineNumber - 1];
            int indentLen = origLine.Length - origLine.TrimStart().Length;
            string indent = origLine[..indentLen];
            lines[match.LineNumber - 1] = match.UsesEquals
                ? $"{indent}{targetKey} = {rawValue}"
                : string.IsNullOrEmpty(rawValue)
                    ? $"{indent}{targetKey}"
                    : $"{indent}{targetKey} {rawValue}";
        }
        else
        {
            int insertAt = lines.Count;
            if (!string.IsNullOrWhiteSpace(scope))
            {
                PetSection? sec = doc.Sections.FirstOrDefault(s => string.Equals(s.Name, scope, StringComparison.OrdinalIgnoreCase));
                if (sec is not null && sec.Properties.Count > 0)
                {
                    insertAt = Math.Min(lines.Count, sec.Properties[^1].LineNumber);
                }
            }

            string indent = string.IsNullOrWhiteSpace(scope) ? string.Empty : "\t";
            lines.Insert(insertAt, string.IsNullOrEmpty(rawValue) ? $"{indent}{targetKey}" : $"{indent}{targetKey} {rawValue}");
        }

        string afterText = string.Join('\n', lines);
        byte[] newBytes = LocalExile.Client.AssetPipeline.Codecs.AssetTextEncoding.EncodeForPath(path, afterText);
        IReadOnlyList<EditorDiagnostic> diags = PetParticleCodec.ValidateText(afterText, path);
        SemanticDiff diff = LocalExile.Editor.Core.Diff.SemanticDiffEngine.ComputeTextDiff(path, beforeText, afterText);
        if (_assets is AssetService concrete)
        {
            return Unpack(concrete.Session.CommitSingleFile(path, newBytes, $"pet_edit:{action}", diff, diags, afterText, dryRun));
        }

        return Unpack(_assets.PatchAsset(path, new AssetPatchRequest(Text: afterText), dryRun));
    }

    private (bool Ok, string? TransactionId, string? ErrorCode, string? ErrorMessage, SemanticDiff? Diff) ExecuteHlslEdit(
        string path, string action, string key, string rawValue, bool dryRun)
    {
        if (action == "replace_text")
        {
            return Unpack(_assets.PatchAsset(path, new AssetPatchRequest(Find: RequireInput(key, "find text"), Replace: rawValue), dryRun));
        }

        byte[] beforeBytes = _assets.Workspace.ReadBytes(path, out _);
        string beforeText = LocalExile.Client.AssetPipeline.Codecs.AssetTextEncoding.NormalizeToLf(
            LocalExile.Client.AssetPipeline.Codecs.AssetTextEncoding.DecodeForPath(beforeBytes, path));
        var lines = beforeText.Split('\n').ToList();
        if (action == "append_line")
        {
            lines.Add(rawValue);
        }
        else if (action == "set_line")
        {
            if (!int.TryParse(key, out int lineNum) || lineNum < 1 || lineNum > lines.Count)
            {
                throw new EditorException(EditorErrorCodes.InvalidArgument, $"Enter a valid 1-based line number (1-{lines.Count}) in Key for 'set_line'.");
            }

            lines[lineNum - 1] = rawValue;
        }
        else
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, $"Unsupported .hlsl action '{action}'.");
        }

        return Unpack(_assets.PatchAsset(path, new AssetPatchRequest(Text: string.Join('\n', lines)), dryRun));
    }

    private (bool Ok, string? TransactionId, string? ErrorCode, string? ErrorMessage, SemanticDiff? Diff) ExecuteArmEdit(
        string path, string action, string scope, string key, string rawValue, bool dryRun)
    {
        if (action == "add_dictionary_entry")
        {
            return Unpack(_assets.Terrain.Edit(path, new TerrainEditRequest("add_dictionary_entry", StringValue: rawValue), dryRun));
        }

        if (action == "set_cell")
        {
            // Scope/Key accepts "row,col" or scope=row, key=col; value accepts "n"|"s"|"o"|"f:tagIndex".
            int row = 0;
            int col = 0;
            if (int.TryParse(scope, out int rVal) && int.TryParse(key, out int cVal))
            {
                row = rVal;
                col = cVal;
            }
            else if (key.Contains(','))
            {
                string[] parts = key.Split(',', StringSplitOptions.TrimEntries);
                if (parts.Length >= 2)
                {
                    int.TryParse(parts[0], out row);
                    int.TryParse(parts[1], out col);
                }
            }

            string cellKind = rawValue.Trim();
            int? tagIdx = null;
            if (cellKind.StartsWith("f:", StringComparison.OrdinalIgnoreCase))
            {
                int.TryParse(cellKind[2..], out int t);
                tagIdx = t;
                cellKind = "f";
            }

            return Unpack(_assets.Terrain.Edit(path, new TerrainEditRequest("set_cell", Row: row, Col: col, CellKind: cellKind, TagIndex: tagIdx), dryRun));
        }

        throw new EditorException(EditorErrorCodes.InvalidArgument, $"Unsupported .arm action '{action}'.");
    }

    private (bool Ok, string? TransactionId, string? ErrorCode, string? ErrorMessage, SemanticDiff? Diff) ExecuteTsiEdit(
        string path, string action, string key, string rawValue, bool dryRun)
    {
        string normalized = action is "remove_entry" or "remove_key" ? "remove_entry" : "set_entry";
        return Unpack(_assets.Terrain.Edit(path, new TerrainEditRequest(normalized, Key: RequireInput(key, "key"), StringValue: rawValue), dryRun));
    }

    private (bool Ok, string? TransactionId, string? ErrorCode, string? ErrorMessage, SemanticDiff? Diff) ExecuteTerrainLineEdit(
        string path, string action, string key, string rawValue, bool dryRun)
    {
        if (action == "append_line")
        {
            return Unpack(_assets.Terrain.Edit(path, new TerrainEditRequest("append_line", StringValue: rawValue), dryRun));
        }

        if (!int.TryParse(key, out int lineIdx))
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, $"Enter a numeric line index in Key for '{action}'.");
        }

        string normalized = action == "remove_line" ? "remove_line" : "set_line";
        return Unpack(_assets.Terrain.Edit(path, new TerrainEditRequest(normalized, LineIndex: lineIdx, StringValue: rawValue), dryRun));
    }

    private (bool Ok, string? TransactionId, string? ErrorCode, string? ErrorMessage, SemanticDiff? Diff) ExecuteDdsEdit(
        string path, string action, string rawValue, bool dryRun)
    {
        if (action != "replace_dds")
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, $"Unsupported .dds action '{action}'.");
        }

        string trimmed = RequireInput(rawValue, "local .dds file path or base64 payload").Trim();
        byte[] payload;
        if (File.Exists(trimmed))
        {
            payload = File.ReadAllBytes(trimmed);
        }
        else if (Path.IsPathRooted(trimmed))
        {
            throw new EditorException(EditorErrorCodes.NotFound, $"Local .dds file not found: '{trimmed}'.");
        }
        else
        {
            try
            {
                payload = Convert.FromBase64String(trimmed);
            }
            catch (FormatException ex)
            {
                throw new EditorException(EditorErrorCodes.InvalidArgument, $"Value is neither an existing file path nor valid base64: {ex.Message}", inner: ex);
            }
        }

        return Unpack(_assets.PatchAsset(path, new AssetPatchRequest(Base64: Convert.ToBase64String(payload)), dryRun));
    }

    private void UpdateAvailableActions(string ext)
    {
        string[] actions = ext switch
        {
            ".ui" => ["set_property", "remove_property", "add_control", "remove_control", "set_const"],
            ".env" => ["set_property", "remove_property"],
            ".mat" => ["set_property", "remove_property", "set_graph"],
            ".pet" => ["set_property", "remove_property"],
            ".hlsl" => ["replace_text", "set_line", "append_line"],
            ".dds" => ["replace_dds"],
            ".ot" or ".otc" or ".ao" or ".aoc" or ".it" or ".itc" => ["set_key", "remove_key", "add_section", "set_extends", "remove_extends", "set_script"],
            ".arm" => ["add_dictionary_entry", "set_cell"],
            ".tsi" => ["set_entry", "remove_entry"],
            ".tgt" or ".tdt" or ".rs" => ["append_line", "set_line", "remove_line"],
            _ => [],
        };

        string previous = _selectedAction;
        AvailableActions.Clear();
        foreach (string a in actions)
        {
            AvailableActions.Add(a);
        }

        string? preserved = !string.IsNullOrWhiteSpace(previous)
            ? actions.FirstOrDefault(a => string.Equals(a, previous, StringComparison.OrdinalIgnoreCase))
            : null;
        SelectedAction = preserved ?? (actions.Length > 0 ? actions[0] : string.Empty);
    }

    private static string GetDefaultActionForExtension(string ext) => ext switch
    {
        ".ui" or ".env" or ".mat" or ".pet" => "set_property",
        ".hlsl" => "replace_text",
        ".dds" => "replace_dds",
        ".arm" => "add_dictionary_entry",
        ".tsi" => "set_entry",
        ".tgt" or ".tdt" or ".rs" => "append_line",
        _ => "set_key",
    };

    private static string RequireInput(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, $"Enter a non-empty {name} first.");
        }

        return value;
    }

    private static string FormatDiffPreview(SemanticDiff? diff)
    {
        if (diff is null)
        {
            return "No diff available.";
        }

        var lines = new List<string> { diff.Summary };
        foreach (SemanticDiffEntry change in diff.Changes)
        {
            lines.Add($"[{change.Kind}] {change.Path}: {change.Before ?? "(null)"} -> {change.After ?? "(null)"}");
        }

        return string.Join("\n", lines);
    }

    private static (bool Ok, string? TransactionId, string? ErrorCode, string? ErrorMessage, SemanticDiff? Diff) Unpack<T>(AssetOperationResult<T> result)
    {
        return (result.Ok, result.TransactionId, result.ErrorCode, result.ErrorMessage, result.Diff);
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
                string nextSection = string.IsNullOrEmpty(section) ? entry.Name : $"{section}.{entry.Name}";
                CollectObjFields(entry.Entries, nextSection);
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
