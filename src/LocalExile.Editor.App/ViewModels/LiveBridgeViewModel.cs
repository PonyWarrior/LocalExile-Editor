using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows.Input;
using Avalonia;
using Avalonia.Threading;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.LiveMcp;

namespace LocalExile.Editor.App.ViewModels;

public sealed record LivePlayerEntry(string EntityId, string Name, string WorldAreaId, string LifeSummary);

public sealed record LiveEntityEntry(string EntityId, string MetadataPath, string Kind, string Details);

public sealed record LiveBuffEntry(string Instance, string Row, string Stacks, string Details);

public sealed record LiveStatEntry(string Group, string StatKey, string Value);

public sealed record HotReloadOutcome(
    bool Ok,
    bool ReloadedLive,
    string Channel,
    string Message,
    bool RequiresRestartOrZoneReload = false);

/// <summary>
/// Headless-testable ViewModel for the Live Bridge Panel.
/// Connects to LECE <c>OverlayControlServer</c> and <c>GameServer.Gateway</c> <c>LiveEditorRpcServer</c>
/// over loopback HTTP/1.1 + SSE using <see cref="LiveBridgeClient"/>.
/// </summary>
public sealed partial class LiveBridgeViewModel : ViewModelBase, IDisposable
{
    public const int MaxEventLogEntries = 500;

    [GeneratedRegex(@"^[A-Za-z0-9_-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidEntityIdRegex();

    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
    };

    private readonly object _ctsLock = new();
    private CancellationTokenSource _sessionCts = new();
    private long _sessionGeneration;
    private bool _disposed;

    private LiveMcpOptions _liveOptions;
    private readonly ClientRestartConfig? _clientRestartConfig;
    private readonly IClientProcessRunner _processRunner;
    private readonly ServerRestartConfig? _serverRestartConfig;
    private readonly IServerRestartRunner _serverRestartRunner;
    private int? _lastLaunchedClientPid;
    private bool _isRestartingClient;
    private bool _isRestartingServer;
    private readonly AsyncRelayCommand _restartClientCommand;
    private readonly AsyncRelayCommand _restartServerCommand;
    private string _clientUrlText;
    private string _clientTokenText;
    private string _serverUrlText;
    private string _serverTokenText;
    private bool _isConnected;
    private bool _isClientConnected;
    private bool _isServerConnected;
    private string _clientStatus = "Disconnected";
    private string _serverStatus = "Disconnected";
    private string _clientCapabilitiesText = "Not connected";
    private string _serverCapabilitiesText = "Not connected";
    private string _sseTopicsFilter = "shader,reload";
    private string _overlayVirtualPath = "Art/Materials/live_override.mat";
    private string _overlayContentText = "{\n  \"version\": 1\n}";
    private string _hotReloadPathsText = "Art/Materials/live_override.mat";
    private string _liveDetailsText = "Configure loopback LECE and Gateway URLs, then click Connect.";
    private string _statusMessage = "Disconnected";
    private string _inspectorPlayerFilter = string.Empty;
    private string _inspectorAreaFilter = string.Empty;
    private string _inspectorEntityId = string.Empty;
    private LivePlayerEntry? _selectedLivePlayer;
    private LiveEntityEntry? _selectedLiveEntity;
    private string _selectedEntityDetailsJson = "Select or enter an Entity ID, then click Inspect Entity.";
    private string _stageSqlText = string.Empty;
    private bool _stageSqlReloadAfterApply = true;
    private string _stageSqlResultText = "Enter SQL statements to dry-run or apply against live world.db.";
    private int _selectedTabIndex;
    private string _diagnosticsResultText = "Run a LECE diagnostic endpoint (/drift, /panels, /tabs, /results, /logs, /stats, /packets), /wait, or /screenshot.";
    private string _logsLimitText = "200";
    private string _waitConditionText = "in_game";
    private string _waitValueText = string.Empty;
    private string _waitTimeoutMsText = "5000";
    private bool _screenshotIncludeOverlay = true;
    private string _screenshotTimeoutMsText = "3000";
    private string _screenshotPathText = string.Empty;
    private string _screenshotSummaryText = "No screenshot captured yet.";

    public LiveBridgeViewModel(
        LiveMcpOptions? liveOptions = null,
        bool allowWrites = false,
        ClientRestartConfig? clientRestartConfig = null,
        IClientProcessRunner? processRunner = null,
        ServerRestartConfig? serverRestartConfig = null,
        IServerRestartRunner? serverRestartRunner = null)
    {
        AllowWrites = allowWrites;
        _liveOptions = liveOptions ?? new LiveMcpOptions();
        _clientRestartConfig = clientRestartConfig;
        _processRunner = processRunner ?? OsClientProcessRunner.Instance;
        _serverRestartConfig = serverRestartConfig;
        _serverRestartRunner = serverRestartRunner ?? OsServerRestartRunner.Instance;
        LiveEndpointConfig? clientEp = SafeResolve(() => LiveEndpointDiscovery.ResolveClientEndpoint(_liveOptions));
        LiveEndpointConfig? serverEp = SafeResolve(() => LiveEndpointDiscovery.ResolveServerEndpoint(_liveOptions));

        _clientUrlText = clientEp?.BaseUri.ToString() ?? string.Empty;
        _clientTokenText = clientEp?.BearerToken ?? string.Empty;
        _serverUrlText = serverEp?.BaseUri.ToString() ?? string.Empty;
        _serverTokenText = serverEp?.BearerToken ?? string.Empty;

        Action<Exception> reportError = ex => RunOnUiThread(() => StatusMessage = $"Live bridge error: {ex.Message}");

        ConnectCommand = new AsyncRelayCommand(() => ConnectAsync(), onError: reportError);
        DisconnectCommand = new RelayCommand(Disconnect);
        _restartClientCommand = new AsyncRelayCommand(
            () => RestartClientAsync(),
            () => CanRestartClient && !IsRestartingClient,
            onError: reportError);
        RestartClientCommand = _restartClientCommand;
        _restartServerCommand = new AsyncRelayCommand(
            () => RestartServerAsync(),
            () => CanRestartServer && !IsRestartingServer,
            onError: reportError);
        RestartServerCommand = _restartServerCommand;
        TailClientSseCommand = new AsyncRelayCommand(() => TailClientSseAsync(), onError: reportError);
        TailServerPacketsCommand = new AsyncRelayCommand(() => TailServerPacketsAsync(), onError: reportError);
        ClearEventLogCommand = new RelayCommand(() => RunOnUiThread(() => SseEventLog.Clear()));
        RefreshShaderErrorsCommand = new AsyncRelayCommand(() => RefreshShaderErrorsAsync(), onError: reportError);
        ClearShaderErrorsCommand = new RelayCommand(ClearShaderErrors);
        PushMemoryFileCommand = new AsyncRelayCommand(() => PushMemoryFileAsync(), () => AllowWrites, reportError);
        DeleteMemoryFileCommand = new AsyncRelayCommand(() => DeleteMemoryFileAsync(), () => AllowWrites, reportError);
        HotReloadPathsCommand = new AsyncRelayCommand(() => TriggerHotReloadAsync(scopeAll: false), () => AllowWrites, reportError);
        HotReloadAllCommand = new AsyncRelayCommand(() => TriggerHotReloadAsync(scopeAll: true), () => AllowWrites, reportError);
        ReloadCoreWorldCommand = new AsyncRelayCommand(() => TriggerCoreReloadAsync("/world/reload", "world.db"), () => AllowWrites, reportError);
        ReloadCoreModsCommand = new AsyncRelayCommand(() => TriggerCoreReloadAsync("/mods/reload", "mods"), () => AllowWrites, reportError);
        ReloadCoreModulesCommand = new AsyncRelayCommand(() => TriggerCoreReloadAsync("/modules/reload", "modules"), () => AllowWrites, reportError);
        RefreshPlayersCommand = new AsyncRelayCommand(() => RefreshPlayersAsync(), onError: reportError);
        RefreshEntitiesCommand = new AsyncRelayCommand(() => RefreshEntitiesAsync(), onError: reportError);
        InspectEntityCommand = new AsyncRelayCommand(() => InspectEntityAsync(), onError: reportError);
        DryRunStageSqlCommand = new AsyncRelayCommand(() => StageSqlAsync(dryRun: true), onError: reportError);
        ApplyStageSqlCommand = new AsyncRelayCommand(() => StageSqlAsync(dryRun: false), () => AllowWrites, reportError);
        RefreshLeceDriftCommand = new AsyncRelayCommand(() => FetchLeceDiagnosticAsync("/drift", "drift"), onError: reportError);
        RefreshLecePanelsCommand = new AsyncRelayCommand(() => FetchLeceDiagnosticAsync("/panels", "panels"), onError: reportError);
        RefreshLeceTabsCommand = new AsyncRelayCommand(() => FetchLeceDiagnosticAsync("/tabs", "tabs"), onError: reportError);
        RefreshLeceResultsCommand = new AsyncRelayCommand(() => FetchLeceDiagnosticAsync("/results", "results"), onError: reportError);
        RefreshLeceLogsCommand = new AsyncRelayCommand(() => RefreshLeceLogsAsync(), onError: reportError);
        RefreshLeceStatsCommand = new AsyncRelayCommand(() => FetchLeceDiagnosticAsync("/stats", "stats"), onError: reportError);
        RefreshLecePacketsCommand = new AsyncRelayCommand(() => FetchLeceDiagnosticAsync("/packets", "packets"), onError: reportError);
        WaitLeceConditionCommand = new AsyncRelayCommand(() => WaitLeceConditionAsync(), onError: reportError);
        CaptureLeceScreenshotCommand = new AsyncRelayCommand(() => CaptureLeceScreenshotAsync(), onError: reportError);
    }

    public bool AllowWrites { get; }

    public ClientRestartConfig? ClientRestartConfig => _clientRestartConfig;

    public bool CanRestartClient => _clientRestartConfig is { IsConfigured: true };

    public bool IsRestartingClient
    {
        get => _isRestartingClient;
        private set
        {
            if (SetField(ref _isRestartingClient, value))
            {
                _restartClientCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public ServerRestartConfig? ServerRestartConfig => _serverRestartConfig;

    public bool CanRestartServer => _serverRestartConfig is { IsConfigured: true };

    public bool IsRestartingServer
    {
        get => _isRestartingServer;
        private set
        {
            if (SetField(ref _isRestartingServer, value))
            {
                _restartServerCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasConfiguredEndpoints =>
        !string.IsNullOrWhiteSpace(ClientUrlText) || !string.IsNullOrWhiteSpace(ServerUrlText);

    public ObservableCollection<string> SseEventLog { get; } = [];
    public ObservableCollection<string> ShaderErrors { get; } = [];
    public ObservableCollection<LivePlayerEntry> LivePlayers { get; } = [];
    public ObservableCollection<LiveEntityEntry> LiveEntities { get; } = [];
    public ObservableCollection<LiveBuffEntry> SelectedEntityBuffs { get; } = [];
    public ObservableCollection<LiveStatEntry> SelectedEntityStats { get; } = [];

    public int ShaderErrorCount => ShaderErrors.Count;
    public bool HasShaderErrors => ShaderErrors.Count > 0;
    public string LatestShaderError => ShaderErrors.Count > 0 ? ShaderErrors[^1] : string.Empty;

    public string ClientUrlText { get => _clientUrlText; set => SetField(ref _clientUrlText, value); }
    public string ClientTokenText { get => _clientTokenText; set => SetField(ref _clientTokenText, value); }
    public string ServerUrlText { get => _serverUrlText; set => SetField(ref _serverUrlText, value); }
    public string ServerTokenText { get => _serverTokenText; set => SetField(ref _serverTokenText, value); }
    public bool IsConnected { get => _isConnected; private set => SetField(ref _isConnected, value); }
    public bool IsClientConnected { get => _isClientConnected; private set => SetField(ref _isClientConnected, value); }
    public bool IsServerConnected { get => _isServerConnected; private set => SetField(ref _isServerConnected, value); }
    public string ClientStatus { get => _clientStatus; private set => SetField(ref _clientStatus, value); }
    public string ServerStatus { get => _serverStatus; private set => SetField(ref _serverStatus, value); }
    public string ClientCapabilitiesText { get => _clientCapabilitiesText; private set => SetField(ref _clientCapabilitiesText, value); }
    public string ServerCapabilitiesText { get => _serverCapabilitiesText; private set => SetField(ref _serverCapabilitiesText, value); }
    public string SseTopicsFilter { get => _sseTopicsFilter; set => SetField(ref _sseTopicsFilter, value); }
    public string OverlayVirtualPath { get => _overlayVirtualPath; set => SetField(ref _overlayVirtualPath, value); }
    public string OverlayContentText { get => _overlayContentText; set => SetField(ref _overlayContentText, value); }
    public string HotReloadPathsText { get => _hotReloadPathsText; set => SetField(ref _hotReloadPathsText, value); }
    public string LiveDetailsText { get => _liveDetailsText; private set => SetField(ref _liveDetailsText, value); }
    public string StatusMessage { get => _statusMessage; private set => SetField(ref _statusMessage, value); }
    public string InspectorPlayerFilter { get => _inspectorPlayerFilter; set => SetField(ref _inspectorPlayerFilter, value); }
    public string InspectorAreaFilter { get => _inspectorAreaFilter; set => SetField(ref _inspectorAreaFilter, value); }
    public string InspectorEntityId { get => _inspectorEntityId; set => SetField(ref _inspectorEntityId, value); }
    public string SelectedEntityDetailsJson { get => _selectedEntityDetailsJson; private set => SetField(ref _selectedEntityDetailsJson, value); }
    public string StageSqlText { get => _stageSqlText; set => SetField(ref _stageSqlText, value); }
    public bool StageSqlReloadAfterApply { get => _stageSqlReloadAfterApply; set => SetField(ref _stageSqlReloadAfterApply, value); }
    public string StageSqlResultText { get => _stageSqlResultText; private set => SetField(ref _stageSqlResultText, value); }
    public int SelectedTabIndex { get => _selectedTabIndex; set => SetField(ref _selectedTabIndex, value); }
    public string DiagnosticsResultText { get => _diagnosticsResultText; private set => SetField(ref _diagnosticsResultText, value); }
    public string LogsLimitText { get => _logsLimitText; set => SetField(ref _logsLimitText, value); }
    public string WaitConditionText { get => _waitConditionText; set => SetField(ref _waitConditionText, value); }
    public string WaitValueText { get => _waitValueText; set => SetField(ref _waitValueText, value); }
    public string WaitTimeoutMsText { get => _waitTimeoutMsText; set => SetField(ref _waitTimeoutMsText, value); }
    public bool ScreenshotIncludeOverlay { get => _screenshotIncludeOverlay; set => SetField(ref _screenshotIncludeOverlay, value); }
    public string ScreenshotTimeoutMsText { get => _screenshotTimeoutMsText; set => SetField(ref _screenshotTimeoutMsText, value); }
    public string ScreenshotPathText { get => _screenshotPathText; set => SetField(ref _screenshotPathText, value); }
    public string ScreenshotSummaryText { get => _screenshotSummaryText; private set => SetField(ref _screenshotSummaryText, value); }

    public LivePlayerEntry? SelectedLivePlayer
    {
        get => _selectedLivePlayer;
        set
        {
            if (SetField(ref _selectedLivePlayer, value) && value is not null)
            {
                if (!string.IsNullOrWhiteSpace(value.Name))
                {
                    InspectorPlayerFilter = value.Name;
                }

                if (!string.IsNullOrWhiteSpace(value.WorldAreaId))
                {
                    InspectorAreaFilter = value.WorldAreaId;
                }

                if (!string.IsNullOrWhiteSpace(value.EntityId))
                {
                    InspectorEntityId = value.EntityId;
                }
            }
        }
    }

    public LiveEntityEntry? SelectedLiveEntity
    {
        get => _selectedLiveEntity;
        set
        {
            if (SetField(ref _selectedLiveEntity, value) && value is not null && !string.IsNullOrWhiteSpace(value.EntityId))
            {
                InspectorEntityId = value.EntityId;
            }
        }
    }

    public ICommand ConnectCommand { get; }
    public ICommand DisconnectCommand { get; }
    public ICommand RestartClientCommand { get; }
    public ICommand RestartServerCommand { get; }
    public ICommand TailClientSseCommand { get; }
    public ICommand TailServerPacketsCommand { get; }
    public ICommand ClearEventLogCommand { get; }
    public ICommand RefreshShaderErrorsCommand { get; }
    public ICommand ClearShaderErrorsCommand { get; }
    public ICommand PushMemoryFileCommand { get; }
    public ICommand DeleteMemoryFileCommand { get; }
    public ICommand HotReloadPathsCommand { get; }
    public ICommand HotReloadAllCommand { get; }
    public ICommand ReloadCoreWorldCommand { get; }
    public ICommand ReloadCoreModsCommand { get; }
    public ICommand ReloadCoreModulesCommand { get; }
    public ICommand RefreshPlayersCommand { get; }
    public ICommand RefreshEntitiesCommand { get; }
    public ICommand InspectEntityCommand { get; }
    public ICommand DryRunStageSqlCommand { get; }
    public ICommand ApplyStageSqlCommand { get; }
    public ICommand RefreshLeceDriftCommand { get; }
    public ICommand RefreshLecePanelsCommand { get; }
    public ICommand RefreshLeceTabsCommand { get; }
    public ICommand RefreshLeceResultsCommand { get; }
    public ICommand RefreshLeceLogsCommand { get; }
    public ICommand RefreshLeceStatsCommand { get; }
    public ICommand RefreshLecePacketsCommand { get; }
    public ICommand WaitLeceConditionCommand { get; }
    public ICommand CaptureLeceScreenshotCommand { get; }

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        (CancellationTokenSource linkedCts, long generation) = BeginOperation(ct);
        using (linkedCts)
        {
            CancellationToken token = linkedCts.Token;
            if (token.IsCancellationRequested)
            {
                return;
            }

            (LiveEndpointConfig? clientEp, LiveEndpointConfig? serverEp, string? clientErrStatus, string? serverErrStatus, StringBuilder sb) =
                ResolveCurrentEndpoints();
            using var bridge = new LiveBridgeClient(clientEp, serverEp);

            bool clientConnected = false;
            bool serverConnected = false;
            string nextClientStatus = clientErrStatus ?? "Not Configured";
            string nextServerStatus = serverErrStatus ?? "Not Configured";
            string nextClientCaps = "Not connected";
            string nextServerCaps = "Not connected";

            if (clientEp is null)
            {
                sb.AppendLine("LECE Client: not configured.");
            }
            else
            {
                try
                {
                    JsonNode? health = await bridge.GetClientJsonAsync("/health", token).ConfigureAwait(false);
                    nextClientStatus = $"Connected ({clientEp.BaseUri.Authority})";
                    clientConnected = true;
                    nextClientCaps = FormatCapabilities(health, "overlay/memory-file, overlay/hot-reload, events/stream");
                    sb.AppendLine($"LECE Client ({clientEp.BaseUri}):");
                    sb.AppendLine(health?.ToJsonString(PrettyJson) ?? "{}");
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (EditorException ex)
                {
                    nextClientStatus = $"Disconnected ({ex.ErrorCode})";
                    nextClientCaps = ex.ErrorCode;
                    sb.AppendLine($"LECE Client ({clientEp.BaseUri}): {ex.Message}");
                }
                catch (Exception ex)
                {
                    nextClientStatus = "Error";
                    nextClientCaps = "Error";
                    sb.AppendLine($"LECE Client ({clientEp.BaseUri}): {ex.Message}");
                }
            }

            sb.AppendLine();

            if (serverEp is null)
            {
                sb.AppendLine("Core Server: not configured.");
            }
            else
            {
                try
                {
                    JsonNode? health = await bridge.GetServerJsonAsync("/health", token).ConfigureAwait(false);
                    nextServerStatus = $"Connected ({serverEp.BaseUri.Authority})";
                    serverConnected = true;
                    nextServerCaps = FormatCapabilities(health, "world.reload, world-db.stage-sql, mods.reload");
                    sb.AppendLine($"Core Server ({serverEp.BaseUri}):");
                    sb.AppendLine(health?.ToJsonString(PrettyJson) ?? "{}");
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (EditorException ex)
                {
                    nextServerStatus = $"Disconnected ({ex.ErrorCode})";
                    nextServerCaps = ex.ErrorCode;
                    sb.AppendLine($"Core Server ({serverEp.BaseUri}): {ex.Message}");
                }
                catch (Exception ex)
                {
                    nextServerStatus = "Error";
                    nextServerCaps = "Error";
                    sb.AppendLine($"Core Server ({serverEp.BaseUri}): {ex.Message}");
                }
            }

            if (!IsCurrentGeneration(generation) || token.IsCancellationRequested)
            {
                return;
            }

            string details = sb.ToString().TrimEnd();
            RunOnUiThread(() =>
            {
                if (!IsCurrentGeneration(generation))
                {
                    return;
                }

                IsClientConnected = clientConnected;
                IsServerConnected = serverConnected;
                ClientStatus = nextClientStatus;
                ServerStatus = nextServerStatus;
                ClientCapabilitiesText = nextClientCaps;
                ServerCapabilitiesText = nextServerCaps;
                IsConnected = clientConnected || serverConnected;
                LiveDetailsText = details;
                StatusMessage = $"Live Bridge — LECE: {nextClientStatus} | Core: {nextServerStatus}";
            });
        }
    }

    public async Task<bool> RestartClientAsync(TimeSpan? healthTimeout = null, CancellationToken ct = default)
    {
        ClientRestartConfig? cfg = _clientRestartConfig;
        if (cfg is null || !cfg.IsConfigured)
        {
            RunOnUiThread(() => StatusMessage = "Client restart is not configured (launch via Live mode to enable).");
            return false;
        }

        if (!_processRunner.FileExists(cfg.ClientExePath))
        {
            RunOnUiThread(() => StatusMessage = $"Cannot restart client: executable not found at '{cfg.ClientExePath}'.");
            return false;
        }

        (CancellationTokenSource linkedCts, long generation) = BeginOperation(ct);
        using (linkedCts)
        {
            CancellationToken token = linkedCts.Token;
            if (token.IsCancellationRequested)
            {
                return false;
            }

            RunOnUiThread(() =>
            {
                IsRestartingClient = true;
                StatusMessage = "Restarting client...";
                AppendEventLogCore("[CLIENT RESTART] Stopping tracked sandboxed client...");
            });

            try
            {
                int? trackedPid = ClientRestartGuard.TryReadPidFile(cfg.PidFilePath) ?? _lastLaunchedClientPid;
                if (trackedPid.HasValue)
                {
                    string? runningPath = _processRunner.TryGetProcessExecutablePath(trackedPid.Value);
                    if (!string.IsNullOrWhiteSpace(runningPath))
                    {
                        if (!ClientRestartGuard.IsExecutablePathMatch(runningPath, cfg.ClientExePath))
                        {
                            string mismatchMsg = $"Refused to stop pid {trackedPid.Value}: executable path mismatch ('{runningPath}' != '{cfg.ClientExePath}').";
                            RunOnUiThread(() =>
                            {
                                StatusMessage = mismatchMsg;
                                AppendEventLogCore($"[CLIENT RESTART BLOCKED] {mismatchMsg}");
                            });
                            return false;
                        }

                        _processRunner.TryStopProcess(trackedPid.Value);
                    }
                }

                (LiveEndpointConfig? clientEp, _, _, _, _) = ResolveCurrentEndpoints();
                var envVars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                int? port = cfg.LecePort ?? clientEp?.BaseUri.Port;
                if (port is > 0 and <= 65535)
                {
                    envVars["LECE_CTL_PORT"] = port.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }

                string? leceToken = !string.IsNullOrWhiteSpace(clientEp?.BearerToken)
                    ? clientEp.BearerToken
                    : !string.IsNullOrWhiteSpace(ClientTokenText)
                        ? ClientTokenText.Trim()
                        : null;
                if (!string.IsNullOrWhiteSpace(leceToken))
                {
                    envVars["LECE_CTL_TOKEN"] = leceToken;
                }

                string? overlayDir = !string.IsNullOrWhiteSpace(cfg.LeceOverlayDir)
                    ? cfg.LeceOverlayDir
                    : _liveOptions.SearchDirectory;
                if (!string.IsNullOrWhiteSpace(overlayDir))
                {
                    envVars["LECE_OVERLAY_DIR"] = overlayDir;
                }

                int newPid = _processRunner.StartProcess(
                    cfg.ClientExePath,
                    cfg.WorkingDirectory,
                    cfg.Arguments,
                    envVars);
                _lastLaunchedClientPid = newPid;
                ClientRestartGuard.WritePidFile(cfg.PidFilePath, newPid);

                if (clientEp is null)
                {
                    RunOnUiThread(() =>
                    {
                        StatusMessage = $"Client restarted (pid {newPid}).";
                        AppendEventLogCore($"[CLIENT RESTART] Launched pid {newPid} (no LECE endpoint configured).");
                    });
                    return true;
                }

                RunOnUiThread(() =>
                {
                    IsClientConnected = false;
                    ClientStatus = "Restarting...";
                    StatusMessage = $"Client restarted (pid {newPid}), waiting for LECE...";
                    AppendEventLogCore($"[CLIENT RESTART] Launched pid {newPid}; polling {clientEp.BaseUri}/health...");
                });

                TimeSpan timeout = healthTimeout ?? TimeSpan.FromSeconds(20);
                TimeSpan pollDelay = timeout < TimeSpan.FromSeconds(1)
                    ? TimeSpan.FromMilliseconds(25)
                    : TimeSpan.FromMilliseconds(350);
                DateTime deadline = DateTime.UtcNow + timeout;
                bool leceReady = false;

                using (var bridge = new LiveBridgeClient(clientEp, null))
                {
                    while (DateTime.UtcNow < deadline && !token.IsCancellationRequested && IsCurrentGeneration(generation))
                    {
                        try
                        {
                            JsonNode? health = await bridge.GetClientJsonAsync("/health", token).ConfigureAwait(false);
                            if (health is not null)
                            {
                                leceReady = true;
                                break;
                            }
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            return false;
                        }
                        catch
                        {
                            // Client is still booting or binding LECE HTTP port.
                        }

                        try
                        {
                            await Task.Delay(pollDelay, token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            return false;
                        }
                    }
                }

                if (!IsCurrentGeneration(generation) || token.IsCancellationRequested)
                {
                    return false;
                }

                if (leceReady)
                {
                    await ConnectAsync(token).ConfigureAwait(false);
                    RunOnUiThread(() =>
                    {
                        StatusMessage = $"Client restarted (pid {newPid}), LECE reconnected.";
                        AppendEventLogCore($"[CLIENT RESTART] LECE reconnected (pid {newPid}).");
                    });
                }
                else
                {
                    RunOnUiThread(() =>
                    {
                        ClientStatus = "Starting (LECE pending)";
                        StatusMessage = $"Client restarted (pid {newPid}), LECE /health timed out — click Connect once loaded.";
                        AppendEventLogCore($"[CLIENT RESTART] Launched pid {newPid}; LECE /health timed out.");
                    });
                }

                return true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex)
            {
                if (IsCurrentGeneration(generation))
                {
                    RunOnUiThread(() =>
                    {
                        StatusMessage = $"Client restart failed: {ex.Message}";
                        AppendEventLogCore($"[CLIENT RESTART ERROR] {ex.Message}");
                    });
                }

                return false;
            }
            finally
            {
                RunOnUiThread(() => IsRestartingClient = false);
            }
        }
    }

    public async Task<bool> RestartServerAsync(TimeSpan? healthTimeout = null, CancellationToken ct = default)
    {
        ServerRestartConfig? cfg = _serverRestartConfig;
        if (cfg is null || !cfg.IsConfigured)
        {
            RunOnUiThread(() => StatusMessage = "Server restart is not configured (launch via Live mode to enable).");
            return false;
        }

        if (!_serverRestartRunner.FileExists(cfg.RestartScriptPath))
        {
            RunOnUiThread(() => StatusMessage = $"Cannot restart server: script not found at '{cfg.RestartScriptPath}'.");
            return false;
        }

        (CancellationTokenSource linkedCts, long generation) = BeginOperation(ct);
        using (linkedCts)
        {
            CancellationToken token = linkedCts.Token;
            if (token.IsCancellationRequested)
            {
                return false;
            }

            RunOnUiThread(() =>
            {
                IsRestartingServer = true;
                IsServerConnected = false;
                ServerStatus = "Restarting...";
                StatusMessage = "Restarting isolated LocalExile server...";
                AppendEventLogCore("[SERVER RESTART] Running isolated server restart script...");
            });

            try
            {
                ServerRestartRunResult runResult = await _serverRestartRunner
                    .RunRestartScriptAsync(cfg.RestartScriptPath, cfg.WorkingDirectory, token)
                    .ConfigureAwait(false);

                if (!IsCurrentGeneration(generation) || token.IsCancellationRequested)
                {
                    return false;
                }

                if (runResult.ExitCode != 0)
                {
                    string detail = string.IsNullOrWhiteSpace(runResult.Output)
                        ? $"exit code {runResult.ExitCode}"
                        : runResult.Output;
                    RunOnUiThread(() =>
                    {
                        ServerStatus = "Restart failed";
                        StatusMessage = $"Server restart failed ({detail}).";
                        AppendEventLogCore($"[SERVER RESTART ERROR] {detail}");
                    });
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(runResult.Output))
                {
                    RunOnUiThread(() => AppendEventLogCore($"[SERVER RESTART] {runResult.Output}"));
                }

                // Refresh server RPC token if Gateway rotated its token file during restart.
                RefreshServerTokenFromFile();

                TimeSpan timeout = healthTimeout ?? TimeSpan.FromSeconds(25);
                TimeSpan pollDelay = timeout < TimeSpan.FromSeconds(1)
                    ? TimeSpan.FromMilliseconds(25)
                    : TimeSpan.FromMilliseconds(300);
                DateTime deadline = DateTime.UtcNow + timeout;

                bool waitGatewayPort = cfg.GatewayPort is > 0 and <= 65535;
                bool gatewayReady = !waitGatewayPort;
                (_, LiveEndpointConfig? initialServerEp, _, _, _) = ResolveCurrentEndpoints();
                bool waitRpc = initialServerEp is not null;
                bool rpcReady = !waitRpc;

                while (DateTime.UtcNow < deadline && (!gatewayReady || !rpcReady) && !token.IsCancellationRequested && IsCurrentGeneration(generation))
                {
                    if (!gatewayReady && cfg.GatewayPort.HasValue)
                    {
                        gatewayReady = await _serverRestartRunner
                            .IsLoopbackPortListeningAsync(cfg.GatewayPort.Value, token)
                            .ConfigureAwait(false);
                    }

                    if (!rpcReady)
                    {
                        RefreshServerTokenFromFile();
                        (_, LiveEndpointConfig? serverEp, _, _, _) = ResolveCurrentEndpoints();
                        if (serverEp is not null)
                        {
                            try
                            {
                                using var bridge = new LiveBridgeClient(null, serverEp);
                                JsonNode? health = await bridge.GetServerJsonAsync("/health", token).ConfigureAwait(false);
                                if (health is not null)
                                {
                                    rpcReady = true;
                                }
                            }
                            catch (OperationCanceledException) when (token.IsCancellationRequested)
                            {
                                return false;
                            }
                            catch
                            {
                                // Server RPC still booting.
                            }
                        }
                    }

                    if (gatewayReady && rpcReady)
                    {
                        break;
                    }

                    try
                    {
                        await Task.Delay(pollDelay, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        return false;
                    }
                }

                if (!IsCurrentGeneration(generation) || token.IsCancellationRequested)
                {
                    return false;
                }

                if (rpcReady && waitRpc)
                {
                    await ConnectAsync(token).ConfigureAwait(false);
                }

                if (gatewayReady && rpcReady)
                {
                    string readyMsg = waitGatewayPort && waitRpc
                        ? $"Server restarted (Gateway :{cfg.GatewayPort} & Core RPC ready)."
                        : waitGatewayPort
                            ? $"Server restarted (Gateway :{cfg.GatewayPort} ready)."
                            : waitRpc
                                ? "Server restarted (Core RPC reconnected)."
                                : "Server restarted.";
                    RunOnUiThread(() =>
                    {
                        StatusMessage = readyMsg;
                        AppendEventLogCore($"[SERVER RESTART] {readyMsg}");
                    });
                    return true;
                }

                string timeoutMsg = !gatewayReady
                    ? $"Server restart script finished, but Gateway port {cfg.GatewayPort} did not come up in time."
                    : "Server restarted, but Core RPC /health timed out — click Connect once ready.";
                RunOnUiThread(() =>
                {
                    ServerStatus = "Starting (pending)";
                    StatusMessage = timeoutMsg;
                    AppendEventLogCore($"[SERVER RESTART] {timeoutMsg}");
                });
                return false;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex)
            {
                if (IsCurrentGeneration(generation))
                {
                    RunOnUiThread(() =>
                    {
                        ServerStatus = "Error";
                        StatusMessage = $"Server restart failed: {ex.Message}";
                        AppendEventLogCore($"[SERVER RESTART ERROR] {ex.Message}");
                    });
                }

                return false;
            }
            finally
            {
                RunOnUiThread(() => IsRestartingServer = false);
            }
        }
    }

    private void RefreshServerTokenFromFile()
    {
        string? tokenFile = _liveOptions.ServerTokenFile;
        if (string.IsNullOrWhiteSpace(tokenFile) || !File.Exists(tokenFile))
        {
            return;
        }

        try
        {
            string fresh = File.ReadAllText(tokenFile).Trim();
            if (!string.IsNullOrWhiteSpace(fresh))
            {
                RunOnUiThread(() => ServerTokenText = fresh);
            }
        }
        catch
        {
            // Ignore transient read error while Gateway writes its new token file.
        }
    }

    public async Task<JsonNode?> FetchLeceDiagnosticAsync(string relativePath, string label, CancellationToken ct = default)
    {
        (CancellationTokenSource linkedCts, long generation) = BeginOperation(ct);
        using (linkedCts)
        {
            CancellationToken token = linkedCts.Token;
            if (token.IsCancellationRequested)
            {
                return null;
            }

            (LiveEndpointConfig? clientEp, _, _, _, _) = ResolveCurrentEndpoints();
            if (clientEp is null)
            {
                RunOnUiThread(() => StatusMessage = $"Configure LECE client endpoint before querying {relativePath}.");
                return null;
            }

            try
            {
                using var bridge = new LiveBridgeClient(clientEp, null);
                JsonNode? resp = await bridge.GetClientJsonAsync(relativePath, token).ConfigureAwait(false);
                if (!IsCurrentGeneration(generation) || token.IsCancellationRequested)
                {
                    return null;
                }

                string json = resp?.ToJsonString(PrettyJson) ?? "{}";
                RunOnUiThread(() =>
                {
                    if (!IsCurrentGeneration(generation))
                    {
                        return;
                    }

                    DiagnosticsResultText = json;
                    LiveDetailsText = json;
                    AppendEventLogCore($"[LECE {label.ToUpperInvariant()}] GET {relativePath}");
                    StatusMessage = $"Fetched LECE {label} ({relativePath}).";
                });
                return resp;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                if (IsCurrentGeneration(generation))
                {
                    RunOnUiThread(() =>
                    {
                        string msg = $"LECE {label} ({relativePath}) failed: {ex.Message}";
                        DiagnosticsResultText = msg;
                        StatusMessage = msg;
                    });
                }

                return null;
            }
        }
    }

    public Task<JsonNode?> RefreshLeceLogsAsync(int? limitOverride = null, CancellationToken ct = default)
    {
        int? limit = limitOverride;
        if (!limit.HasValue && int.TryParse(LogsLimitText?.Trim(), out int parsed) && parsed > 0)
        {
            limit = parsed;
        }

        string path = limit.HasValue ? $"/logs?limit={limit.Value}" : "/logs";
        return FetchLeceDiagnosticAsync(path, "logs", ct);
    }

    public async Task<JsonNode?> WaitLeceConditionAsync(CancellationToken ct = default)
    {
        string condition = (WaitConditionText ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(condition))
        {
            RunOnUiThread(() => StatusMessage = "Enter a LECE wait condition (e.g. in_game, area, mod_loaded).");
            return null;
        }

        (CancellationTokenSource linkedCts, long generation) = BeginOperation(ct);
        using (linkedCts)
        {
            CancellationToken token = linkedCts.Token;
            if (token.IsCancellationRequested)
            {
                return null;
            }

            (LiveEndpointConfig? clientEp, _, _, _, _) = ResolveCurrentEndpoints();
            if (clientEp is null)
            {
                RunOnUiThread(() => StatusMessage = "Configure LECE client endpoint before waiting on a condition.");
                return null;
            }

            var body = new JsonObject { ["condition"] = condition };
            if (!string.IsNullOrWhiteSpace(WaitValueText))
            {
                body["value"] = WaitValueText.Trim();
            }

            if (int.TryParse(WaitTimeoutMsText?.Trim(), out int timeoutMs) && timeoutMs > 0)
            {
                body["timeoutMs"] = Math.Clamp(timeoutMs, 50, 60_000);
            }

            try
            {
                using var bridge = new LiveBridgeClient(clientEp, null);
                JsonNode? resp = await bridge.PostClientJsonAsync("/wait", body, token).ConfigureAwait(false);
                if (!IsCurrentGeneration(generation) || token.IsCancellationRequested)
                {
                    return null;
                }

                string json = resp?.ToJsonString(PrettyJson) ?? "{}";
                RunOnUiThread(() =>
                {
                    if (!IsCurrentGeneration(generation))
                    {
                        return;
                    }

                    DiagnosticsResultText = json;
                    LiveDetailsText = json;
                    AppendEventLogCore($"[LECE WAIT] {condition}");
                    StatusMessage = $"LECE wait '{condition}' completed.";
                });
                return resp;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                if (IsCurrentGeneration(generation))
                {
                    RunOnUiThread(() =>
                    {
                        string msg = $"LECE wait '{condition}' failed: {ex.Message}";
                        DiagnosticsResultText = msg;
                        StatusMessage = msg;
                    });
                }

                return null;
            }
        }
    }

    public async Task<JsonNode?> CaptureLeceScreenshotAsync(CancellationToken ct = default)
    {
        (CancellationTokenSource linkedCts, long generation) = BeginOperation(ct);
        using (linkedCts)
        {
            CancellationToken token = linkedCts.Token;
            if (token.IsCancellationRequested)
            {
                return null;
            }

            (LiveEndpointConfig? clientEp, _, _, _, _) = ResolveCurrentEndpoints();
            if (clientEp is null)
            {
                RunOnUiThread(() => StatusMessage = "Configure LECE client endpoint before capturing a screenshot.");
                return null;
            }

            var body = new JsonObject
            {
                ["includeOverlay"] = ScreenshotIncludeOverlay,
            };
            if (int.TryParse(ScreenshotTimeoutMsText?.Trim(), out int timeoutMs) && timeoutMs > 0)
            {
                body["timeoutMs"] = Math.Clamp(timeoutMs, 50, 60_000);
            }

            if (!string.IsNullOrWhiteSpace(ScreenshotPathText))
            {
                body["path"] = ScreenshotPathText.Trim();
            }

            try
            {
                using var bridge = new LiveBridgeClient(clientEp, null);
                JsonNode? resp = await bridge.PostClientJsonAsync("/screenshot", body, token).ConfigureAwait(false);
                if (!IsCurrentGeneration(generation) || token.IsCancellationRequested)
                {
                    return null;
                }

                string summary = BuildScreenshotSummary(resp);
                string json = resp?.ToJsonString(PrettyJson) ?? "{}";
                RunOnUiThread(() =>
                {
                    if (!IsCurrentGeneration(generation))
                    {
                        return;
                    }

                    ScreenshotSummaryText = summary;
                    DiagnosticsResultText = json;
                    LiveDetailsText = json;
                    AppendEventLogCore($"[LECE SCREENSHOT] {summary}");
                    StatusMessage = summary;
                });
                return resp;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                if (IsCurrentGeneration(generation))
                {
                    RunOnUiThread(() =>
                    {
                        string msg = $"LECE screenshot failed: {ex.Message}";
                        ScreenshotSummaryText = msg;
                        DiagnosticsResultText = msg;
                        StatusMessage = msg;
                    });
                }

                return null;
            }
        }
    }

    private static string BuildScreenshotSummary(JsonNode? resp)
    {
        if (resp is JsonObject obj)
        {
            string? path = obj["path"]?.ToString();
            if (!string.IsNullOrWhiteSpace(path))
            {
                return $"Captured screenshot -> {path}";
            }

            string? b64 = obj["pngBase64"]?.ToString() ?? obj["imageBase64"]?.ToString() ?? obj["data"]?.ToString();
            if (!string.IsNullOrWhiteSpace(b64))
            {
                int approxBytes = (b64.Length * 3) / 4;
                return $"Captured screenshot (base64 PNG, ~{approxBytes} bytes).";
            }
        }

        return "Captured screenshot from LECE.";
    }

    public void Disconnect()
    {
        RotateSessionCancellation(recreate: true);
        RunOnUiThread(() =>
        {
            IsConnected = false;
            IsClientConnected = false;
            IsServerConnected = false;
            ClientStatus = "Disconnected";
            ServerStatus = "Disconnected";
            ClientCapabilitiesText = "Not connected";
            ServerCapabilitiesText = "Not connected";
            StatusMessage = "Disconnected from live endpoints.";
        });
    }

    public async Task TailClientSseAsync(int limit = 25, int timeoutMs = 400, CancellationToken ct = default)
    {
        (CancellationTokenSource linkedCts, long generation) = BeginOperation(ct);
        using (linkedCts)
        {
            CancellationToken token = linkedCts.Token;
            if (token.IsCancellationRequested)
            {
                return;
            }

            (LiveEndpointConfig? clientEp, _, _, _, _) = ResolveCurrentEndpoints();
            if (clientEp is null)
            {
                RunOnUiThread(() => StatusMessage = "Configure LECE client endpoint before tailing SSE.");
                return;
            }

            try
            {
                using var bridge = new LiveBridgeClient(clientEp, null);
                string path = string.IsNullOrWhiteSpace(SseTopicsFilter)
                    ? "/events/stream"
                    : $"/events/stream?topics={Uri.EscapeDataString(SseTopicsFilter.Trim())}";
                IReadOnlyList<SseFrame> frames = await bridge.TailClientSseAsync(path, limit, timeoutMs, token).ConfigureAwait(false);
                if (!IsCurrentGeneration(generation) || token.IsCancellationRequested)
                {
                    return;
                }

                RunOnUiThread(() =>
                {
                    if (!IsCurrentGeneration(generation))
                    {
                        return;
                    }

                    foreach (SseFrame f in frames)
                    {
                        AppendEventLogCore($"[LECE #{f.Id ?? "-"}] {f.EventType}: {f.Data}");
                        if (IsShaderErrorFrame(f))
                        {
                            RecordShaderErrorCore($"[{f.EventType}] {f.Data}");
                        }
                    }

                    StatusMessage = $"Received {frames.Count} LECE SSE event(s).";
                });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Cancelled by Disconnect/Dispose or caller.
            }
            catch (Exception ex)
            {
                if (IsCurrentGeneration(generation))
                {
                    RunOnUiThread(() => StatusMessage = $"LECE SSE tail failed: {ex.Message}");
                }
            }
        }
    }

    public async Task TailServerPacketsAsync(int limit = 20, int timeoutMs = 400, CancellationToken ct = default)
    {
        (CancellationTokenSource linkedCts, long generation) = BeginOperation(ct);
        using (linkedCts)
        {
            CancellationToken token = linkedCts.Token;
            if (token.IsCancellationRequested)
            {
                return;
            }

            (_, LiveEndpointConfig? serverEp, _, _, _) = ResolveCurrentEndpoints();
            if (serverEp is null)
            {
                RunOnUiThread(() => StatusMessage = "Configure Core RPC endpoint before tailing packets.");
                return;
            }

            try
            {
                using var bridge = new LiveBridgeClient(null, serverEp);
                IReadOnlyList<SseFrame> frames = await bridge.TailServerSseAsync("/packets/stream", limit, timeoutMs, token).ConfigureAwait(false);
                if (!IsCurrentGeneration(generation) || token.IsCancellationRequested)
                {
                    return;
                }

                RunOnUiThread(() =>
                {
                    if (!IsCurrentGeneration(generation))
                    {
                        return;
                    }

                    foreach (SseFrame f in frames)
                    {
                        AppendEventLogCore($"[CORE {f.EventType}] {f.Data}");
                    }

                    StatusMessage = $"Received {frames.Count} Core packet event(s).";
                });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Cancelled by Disconnect/Dispose or caller.
            }
            catch (Exception ex)
            {
                if (IsCurrentGeneration(generation))
                {
                    RunOnUiThread(() => StatusMessage = $"Core packet tail failed: {ex.Message}");
                }
            }
        }
    }

    public async Task PushMemoryFileAsync(CancellationToken ct = default)
    {
        if (!AllowWrites)
        {
            RunOnUiThread(() => StatusMessage = $"Write blocked ({EditorErrorCodes.ReadOnlyMode}): launch with --allow-writes to push memory overlays.");
            return;
        }

        (CancellationTokenSource linkedCts, long generation) = BeginOperation(ct);
        using (linkedCts)
        {
            CancellationToken token = linkedCts.Token;
            if (token.IsCancellationRequested)
            {
                return;
            }

            (LiveEndpointConfig? clientEp, _, _, _, _) = ResolveCurrentEndpoints();
            if (clientEp is null)
            {
                RunOnUiThread(() => StatusMessage = "Configure LECE client endpoint first.");
                return;
            }

            if (string.IsNullOrWhiteSpace(OverlayVirtualPath))
            {
                RunOnUiThread(() => StatusMessage = "Enter a virtual path for memory-file overlay.");
                return;
            }

            try
            {
                string vp = OverlayVirtualPath.Trim();
                using var bridge = new LiveBridgeClient(clientEp, null);
                var body = new JsonObject
                {
                    ["virtualPath"] = vp,
                    ["contentBase64"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(OverlayContentText ?? string.Empty)),
                    ["invalidate"] = true,
                    ["clear"] = false,
                };
                JsonNode? resp = await bridge.PostClientJsonAsync("/overlay/memory-file", body, token).ConfigureAwait(false);
                if (!IsCurrentGeneration(generation) || token.IsCancellationRequested)
                {
                    return;
                }

                string json = resp?.ToJsonString(PrettyJson) ?? "{}";
                RunOnUiThread(() =>
                {
                    if (!IsCurrentGeneration(generation))
                    {
                        return;
                    }

                    LiveDetailsText = json;
                    AppendEventLogCore($"[OVERLAY PUSH] {vp}");
                    StatusMessage = $"Pushed memory overlay '{vp}'.";
                });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Cancelled by Disconnect/Dispose or caller.
            }
            catch (Exception ex)
            {
                if (IsCurrentGeneration(generation))
                {
                    RunOnUiThread(() => StatusMessage = $"Push memory file failed: {ex.Message}");
                }
            }
        }
    }

    public async Task DeleteMemoryFileAsync(CancellationToken ct = default)
    {
        if (!AllowWrites)
        {
            RunOnUiThread(() => StatusMessage = $"Write blocked ({EditorErrorCodes.ReadOnlyMode}): launch with --allow-writes to clear memory overlays.");
            return;
        }

        (CancellationTokenSource linkedCts, long generation) = BeginOperation(ct);
        using (linkedCts)
        {
            CancellationToken token = linkedCts.Token;
            if (token.IsCancellationRequested)
            {
                return;
            }

            (LiveEndpointConfig? clientEp, _, _, _, _) = ResolveCurrentEndpoints();
            if (clientEp is null)
            {
                RunOnUiThread(() => StatusMessage = "Configure LECE client endpoint first.");
                return;
            }

            if (string.IsNullOrWhiteSpace(OverlayVirtualPath))
            {
                RunOnUiThread(() => StatusMessage = "Enter a virtual path to clear.");
                return;
            }

            try
            {
                using var bridge = new LiveBridgeClient(clientEp, null);
                string vp = OverlayVirtualPath.Trim();
                JsonNode? resp = await bridge.DeleteClientJsonAsync($"/overlay/memory-file?virtualPath={Uri.EscapeDataString(vp)}&invalidate=true", null, token).ConfigureAwait(false);
                if (!IsCurrentGeneration(generation) || token.IsCancellationRequested)
                {
                    return;
                }

                string json = resp?.ToJsonString(PrettyJson) ?? "{}";
                RunOnUiThread(() =>
                {
                    if (!IsCurrentGeneration(generation))
                    {
                        return;
                    }

                    LiveDetailsText = json;
                    AppendEventLogCore($"[OVERLAY CLEAR] {vp}");
                    StatusMessage = $"Cleared memory overlay '{vp}'.";
                });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Cancelled by Disconnect/Dispose or caller.
            }
            catch (Exception ex)
            {
                if (IsCurrentGeneration(generation))
                {
                    RunOnUiThread(() => StatusMessage = $"Clear memory file failed: {ex.Message}");
                }
            }
        }
    }

    public async Task TriggerHotReloadAsync(bool scopeAll, CancellationToken ct = default)
    {
        if (!AllowWrites)
        {
            RunOnUiThread(() => StatusMessage = $"Write blocked ({EditorErrorCodes.ReadOnlyMode}): launch with --allow-writes to trigger hot-reload.");
            return;
        }

        (CancellationTokenSource linkedCts, long generation) = BeginOperation(ct);
        using (linkedCts)
        {
            CancellationToken token = linkedCts.Token;
            if (token.IsCancellationRequested)
            {
                return;
            }

            (LiveEndpointConfig? clientEp, _, _, _, _) = ResolveCurrentEndpoints();
            if (clientEp is null)
            {
                RunOnUiThread(() => StatusMessage = "Configure LECE client endpoint first.");
                return;
            }

            try
            {
                using var bridge = new LiveBridgeClient(clientEp, null);
                var body = new JsonObject
                {
                    ["scope"] = scopeAll ? "all" : "paths",
                };

                if (!scopeAll)
                {
                    var pathsArr = new JsonArray();
                    foreach (string p in HotReloadPathsText.Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        string trimmed = p.Trim();
                        if (!string.IsNullOrEmpty(trimmed))
                        {
                            pathsArr.Add(trimmed);
                        }
                    }

                    body["paths"] = pathsArr;
                }

                JsonNode? resp = await bridge.PostClientJsonAsync("/overlay/hot-reload", body, token).ConfigureAwait(false);
                if (!IsCurrentGeneration(generation) || token.IsCancellationRequested)
                {
                    return;
                }

                string json = resp?.ToJsonString(PrettyJson) ?? "{}";
                string scopeLabel = scopeAll ? "all" : "paths";
                RunOnUiThread(() =>
                {
                    if (!IsCurrentGeneration(generation))
                    {
                        return;
                    }

                    LiveDetailsText = json;
                    AppendEventLogCore($"[HOT-RELOAD] scope={scopeLabel}");
                    StatusMessage = $"Triggered hot-reload (scope={scopeLabel}).";
                });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Cancelled by Disconnect/Dispose or caller.
            }
            catch (Exception ex)
            {
                if (IsCurrentGeneration(generation))
                {
                    RunOnUiThread(() => StatusMessage = $"Hot-reload failed: {ex.Message}");
                }
            }
        }
    }

    public async Task<HotReloadOutcome> TriggerCoreReloadAsync(string endpoint, string label, CancellationToken ct = default)
    {
        if (!AllowWrites)
        {
            string msg = $"Write blocked ({EditorErrorCodes.ReadOnlyMode}): launch with --allow-writes to reload Core {label}.";
            RunOnUiThread(() => StatusMessage = msg);
            return new HotReloadOutcome(false, false, "E-CORE-01", msg);
        }

        (CancellationTokenSource linkedCts, long generation) = BeginOperation(ct);
        using (linkedCts)
        {
            CancellationToken token = linkedCts.Token;
            if (token.IsCancellationRequested)
            {
                return new HotReloadOutcome(false, false, "E-CORE-01", "Core reload cancelled.");
            }

            (_, LiveEndpointConfig? serverEp, _, _, _) = ResolveCurrentEndpoints();
            if (serverEp is null)
            {
                string msg = $"Core RPC endpoint not configured — cannot reload {label} live.";
                RunOnUiThread(() => StatusMessage = msg);
                return new HotReloadOutcome(false, false, "E-CORE-01", msg);
            }

            try
            {
                using var bridge = new LiveBridgeClient(null, serverEp);
                JsonNode? resp = await bridge.PostServerJsonAsync(endpoint, new JsonObject(), token).ConfigureAwait(false);
                if (!IsCurrentGeneration(generation) || token.IsCancellationRequested)
                {
                    return new HotReloadOutcome(false, false, "E-CORE-01", "Core reload cancelled.");
                }

                string json = resp?.ToJsonString(PrettyJson) ?? "{}";
                bool ok = resp?["ok"]?.GetValue<bool>() ?? true;
                string msg = ok
                    ? $"Core RPC reloaded {label} live ({endpoint})."
                    : $"Core RPC {endpoint} returned ok=false (see Live Bridge details).";

                RunOnUiThread(() =>
                {
                    if (!IsCurrentGeneration(generation))
                    {
                        return;
                    }

                    LiveDetailsText = json;
                    AppendEventLogCore($"[CORE RELOAD] {endpoint} ok={ok}");
                    StatusMessage = msg;
                });

                return new HotReloadOutcome(ok, ok, "E-CORE-01", msg);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return new HotReloadOutcome(false, false, "E-CORE-01", "Core reload cancelled.");
            }
            catch (Exception ex)
            {
                string msg = $"Core RPC {endpoint} failed: {ex.Message}";
                if (IsCurrentGeneration(generation))
                {
                    RunOnUiThread(() => StatusMessage = msg);
                }

                return new HotReloadOutcome(false, false, "E-CORE-01", msg);
            }
        }
    }

    /// <summary>
    /// Pushes a saved workspace/overlay file to <c>E-LECE-01</c> (<c>POST /overlay/memory-file</c> +
    /// <c>POST /overlay/hot-reload</c>) and reports honest engine reload semantics.
    /// </summary>
    public async Task<HotReloadOutcome> PushAndHotReloadAssetAsync(string virtualPath, byte[] bytes, CancellationToken ct = default)
    {
        string vp = (virtualPath ?? string.Empty).Trim().Replace('\\', '/').TrimStart('/');
        if (string.IsNullOrEmpty(vp))
        {
            return new HotReloadOutcome(false, false, "E-LECE-01", "Virtual path is empty.");
        }

        if (!AllowWrites)
        {
            return new HotReloadOutcome(
                false,
                false,
                "E-LECE-01",
                $"Saved locally blocked ({EditorErrorCodes.ReadOnlyMode}): launch with --allow-writes for live hot-reload.");
        }

        (CancellationTokenSource linkedCts, long generation) = BeginOperation(ct);
        using (linkedCts)
        {
            CancellationToken token = linkedCts.Token;
            if (token.IsCancellationRequested)
            {
                return new HotReloadOutcome(false, false, "E-LECE-01", "Hot-reload cancelled.");
            }

            (LiveEndpointConfig? clientEp, _, _, _, _) = ResolveCurrentEndpoints();
            if (clientEp is null)
            {
                return new HotReloadOutcome(
                    false,
                    false,
                    "E-LECE-01",
                    $"Saved '{vp}' to workspace (LECE client not configured — no live hot-reload sent).");
            }

            (bool requiresExtraStep, string caveat) = ClassifyClientAssetReloadCaveat(vp);

            try
            {
                using var bridge = new LiveBridgeClient(clientEp, null);
                var putBody = new JsonObject
                {
                    ["virtualPath"] = vp,
                    ["contentBase64"] = Convert.ToBase64String(bytes),
                    ["invalidate"] = false,
                    ["clear"] = false,
                };
                JsonNode? putResp = await bridge.PostClientJsonAsync("/overlay/memory-file", putBody, token).ConfigureAwait(false);
                bool putOk = putResp?["ok"]?.GetValue<bool>() ?? true;
                if (!putOk)
                {
                    string errCode = putResp?["error"]?.ToString() ?? "unknown_error";
                    string failMsg = $"Saved '{vp}' to workspace, but LECE /overlay/memory-file rejected it ({errCode}).";
                    if (IsCurrentGeneration(generation))
                    {
                        RunOnUiThread(() => StatusMessage = failMsg);
                    }

                    return new HotReloadOutcome(false, false, "E-LECE-01", failMsg);
                }

                var reloadBody = new JsonObject
                {
                    ["scope"] = "paths",
                    ["paths"] = new JsonArray(vp),
                };
                JsonNode? reloadResp = await bridge.PostClientJsonAsync("/overlay/hot-reload", reloadBody, token).ConfigureAwait(false);

                if (!IsCurrentGeneration(generation) || token.IsCancellationRequested)
                {
                    return new HotReloadOutcome(false, false, "E-LECE-01", "Hot-reload cancelled.");
                }

                bool reloadOk = reloadResp?["ok"]?.GetValue<bool>() ?? true;
                bool hasRefused = reloadResp?["refusedPaths"] is JsonArray refusedArr && refusedArr.Count > 0;
                string reloadStatus = reloadResp?["status"]?.ToString() ?? string.Empty;

                string combinedJson = new JsonObject
                {
                    ["overlayPut"] = putResp?.DeepClone(),
                    ["hotReload"] = reloadResp?.DeepClone(),
                }.ToJsonString(PrettyJson);

                bool effectiveExtraStep = requiresExtraStep || !reloadOk || hasRefused;
                string effectiveCaveat = (!reloadOk || hasRefused) && !requiresExtraStep
                    ? $"LECE deferred/refused live invalidation ({(string.IsNullOrWhiteSpace(reloadStatus) ? "refused" : reloadStatus)}) — client restart required"
                    : caveat;

                string msg = effectiveExtraStep
                    ? $"Saved & pushed '{vp}' to LECE overlay ({effectiveCaveat})."
                    : $"Saved & hot-reloaded '{vp}' live via LECE.";

                RunOnUiThread(() =>
                {
                    if (!IsCurrentGeneration(generation))
                    {
                        return;
                    }

                    IsClientConnected = true;
                    ClientStatus = $"Connected ({clientEp.BaseUri.Authority})";
                    IsConnected = true;
                    LiveDetailsText = combinedJson;
                    AppendEventLogCore($"[SAVE+RELOAD] {vp}{(effectiveExtraStep ? $" ({effectiveCaveat})" : string.Empty)}");
                    StatusMessage = msg;
                });

                return new HotReloadOutcome(true, !effectiveExtraStep, "E-LECE-01", msg, effectiveExtraStep);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return new HotReloadOutcome(false, false, "E-LECE-01", "Hot-reload cancelled.");
            }
            catch (Exception ex)
            {
                string msg = $"Saved '{vp}' to workspace, but LECE hot-reload failed: {ex.Message}";
                if (IsCurrentGeneration(generation))
                {
                    RunOnUiThread(() => StatusMessage = msg);
                }

                return new HotReloadOutcome(false, false, "E-LECE-01", msg);
            }
        }
    }

    /// <summary>
    /// Applies SQL to the live <c>E-CORE-01</c> server via <c>POST /world-db/stage-sql</c> with
    /// <c>reload: true</c> when targeting <c>world.db</c>, or reports honest restart requirements for other DBs.
    /// </summary>
    public async Task<HotReloadOutcome> ApplySqlAndHotReloadCoreAsync(string databasePath, string sql, CancellationToken ct = default)
    {
        string dbName = Path.GetFileName((databasePath ?? string.Empty).Replace('\\', '/'));
        if (!string.Equals(dbName, "world.db", StringComparison.OrdinalIgnoreCase))
        {
            string caveatMsg = $"Applied SQL to workspace '{dbName}'. Live Core RPC only hot-reloads world.db — '{dbName}' changes require a server/client restart.";
            RunOnUiThread(() => StatusMessage = caveatMsg);
            return new HotReloadOutcome(true, false, "E-CORE-01", caveatMsg, RequiresRestartOrZoneReload: true);
        }

        if (!AllowWrites)
        {
            string msg = $"Write blocked ({EditorErrorCodes.ReadOnlyMode}): launch with --allow-writes to hot-reload world.db.";
            RunOnUiThread(() => StatusMessage = msg);
            return new HotReloadOutcome(false, false, "E-CORE-01", msg);
        }

        (CancellationTokenSource linkedCts, long generation) = BeginOperation(ct);
        using (linkedCts)
        {
            CancellationToken token = linkedCts.Token;
            if (token.IsCancellationRequested)
            {
                return new HotReloadOutcome(false, false, "E-CORE-01", "Core SQL hot-reload cancelled.");
            }

            (_, LiveEndpointConfig? serverEp, _, _, _) = ResolveCurrentEndpoints();
            if (serverEp is null)
            {
                string msg = "Applied SQL to workspace world.db (Core RPC not configured — no live server reload sent).";
                RunOnUiThread(() => StatusMessage = msg);
                return new HotReloadOutcome(false, false, "E-CORE-01", msg);
            }

            try
            {
                using var bridge = new LiveBridgeClient(null, serverEp);
                var body = new JsonObject
                {
                    ["sql"] = sql,
                    ["dryRun"] = false,
                    ["reload"] = true,
                };
                JsonNode? resp = await bridge.PostServerJsonAsync("/world-db/stage-sql", body, token).ConfigureAwait(false);
                if (!IsCurrentGeneration(generation) || token.IsCancellationRequested)
                {
                    return new HotReloadOutcome(false, false, "E-CORE-01", "Core SQL hot-reload cancelled.");
                }

                bool ok = resp?["ok"]?.GetValue<bool>() ?? true;
                bool reloaded = resp?["reloaded"]?.GetValue<bool>() ?? false;
                string json = resp?.ToJsonString(PrettyJson) ?? "{}";
                string msg = ok && reloaded
                    ? "Applied SQL to live world.db & reloaded Core server live."
                    : ok
                        ? "Applied SQL to live world.db (Core server did not reload — check Live Bridge details)."
                        : "Live Core world.db stage-sql returned ok=false (check Live Bridge details).";

                RunOnUiThread(() =>
                {
                    if (!IsCurrentGeneration(generation))
                    {
                        return;
                    }

                    IsServerConnected = true;
                    ServerStatus = $"Connected ({serverEp.BaseUri.Authority})";
                    IsConnected = true;
                    LiveDetailsText = json;
                    AppendEventLogCore($"[CORE SQL+RELOAD] world.db ok={ok} reloaded={reloaded}");
                    StatusMessage = msg;
                });

                return new HotReloadOutcome(ok, ok && reloaded, "E-CORE-01", msg);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return new HotReloadOutcome(false, false, "E-CORE-01", "Core SQL hot-reload cancelled.");
            }
            catch (Exception ex)
            {
                string msg = $"Applied SQL to workspace world.db, but Core RPC hot-reload failed: {ex.Message}";
                if (IsCurrentGeneration(generation))
                {
                    RunOnUiThread(() => StatusMessage = msg);
                }

                return new HotReloadOutcome(false, false, "E-CORE-01", msg);
            }
        }
    }

    /// <summary>
    /// Triggers LECE <c>POST /overlay/hot-reload</c> with <c>scope: "all"</c> and returns a structured outcome.
    /// </summary>
    public async Task<HotReloadOutcome> HotReloadAllOverlaysAsync(CancellationToken ct = default)
    {
        if (!AllowWrites)
        {
            string msg = $"Write blocked ({EditorErrorCodes.ReadOnlyMode}): launch with --allow-writes to hot-reload overlays.";
            RunOnUiThread(() => StatusMessage = msg);
            return new HotReloadOutcome(false, false, "E-LECE-01", msg);
        }

        (CancellationTokenSource linkedCts, long generation) = BeginOperation(ct);
        using (linkedCts)
        {
            CancellationToken token = linkedCts.Token;
            if (token.IsCancellationRequested)
            {
                return new HotReloadOutcome(false, false, "E-LECE-01", "Hot-reload cancelled.");
            }

            (LiveEndpointConfig? clientEp, _, _, _, _) = ResolveCurrentEndpoints();
            if (clientEp is null)
            {
                string msg = "LECE client endpoint is not configured or connected.";
                RunOnUiThread(() => StatusMessage = msg);
                return new HotReloadOutcome(false, false, "E-LECE-01", msg);
            }

            try
            {
                using var bridge = new LiveBridgeClient(clientEp, null);
                var body = new JsonObject { ["scope"] = "all" };
                JsonNode? resp = await bridge.PostClientJsonAsync("/overlay/hot-reload", body, token).ConfigureAwait(false);
                if (!IsCurrentGeneration(generation) || token.IsCancellationRequested)
                {
                    return new HotReloadOutcome(false, false, "E-LECE-01", "Hot-reload cancelled.");
                }

                bool ok = resp?["ok"]?.GetValue<bool>() ?? true;
                bool hasRefused = resp?["refusedPaths"] is JsonArray refused && refused.Count > 0;
                string json = resp?.ToJsonString(PrettyJson) ?? "{}";
                string msg = ok && !hasRefused
                    ? "Hot-reloaded overlays live via LECE."
                    : "LECE hot-reload completed with deferred/refused paths (client restart may be required).";

                RunOnUiThread(() =>
                {
                    if (!IsCurrentGeneration(generation))
                    {
                        return;
                    }

                    IsClientConnected = true;
                    IsConnected = true;
                    ClientStatus = $"Connected ({clientEp.BaseUri.Authority})";
                    LiveDetailsText = json;
                    AppendEventLogCore("[HOT-RELOAD] scope=all");
                    StatusMessage = msg;
                });

                return new HotReloadOutcome(ok, ok && !hasRefused, "E-LECE-01", msg, RequiresRestartOrZoneReload: hasRefused);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return new HotReloadOutcome(false, false, "E-LECE-01", "Hot-reload cancelled.");
            }
            catch (Exception ex)
            {
                string msg = $"Hot-reload failed: {ex.Message}";
                if (IsCurrentGeneration(generation))
                {
                    RunOnUiThread(() => StatusMessage = msg);
                }

                return new HotReloadOutcome(false, false, "E-LECE-01", msg);
            }
        }
    }

    /// <summary>
    /// Dispatches a Gateway GM slash command via Core RPC <c>POST /cmd</c>.
    /// </summary>
    public async Task<LiveCommandResult> SendServerCommandAsync(string command, CancellationToken ct = default)
    {
        string trimmed = (command ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return new LiveCommandResult(false, string.Empty, "Command is empty.");
        }

        if (!AllowWrites)
        {
            return new LiveCommandResult(
                false,
                string.Empty,
                $"Write blocked ({EditorErrorCodes.ReadOnlyMode}): launch with --allow-writes to send GM commands.");
        }

        (CancellationTokenSource linkedCts, long generation) = BeginOperation(ct);
        using (linkedCts)
        {
            CancellationToken token = linkedCts.Token;
            if (token.IsCancellationRequested)
            {
                return new LiveCommandResult(false, string.Empty, "Command cancelled.");
            }

            (_, LiveEndpointConfig? serverEp, _, _, _) = ResolveCurrentEndpoints();
            if (serverEp is null)
            {
                return new LiveCommandResult(false, string.Empty, "Core RPC endpoint is not configured.");
            }

            try
            {
                using var bridge = new LiveBridgeClient(null, serverEp);
                var body = new JsonObject { ["command"] = trimmed };
                JsonNode? resp = await bridge.PostServerJsonAsync("/cmd", body, token).ConfigureAwait(false);
                if (!IsCurrentGeneration(generation) || token.IsCancellationRequested)
                {
                    return new LiveCommandResult(false, string.Empty, "Command cancelled.");
                }

                bool ok = resp?["ok"]?.GetValue<bool>() ?? true;
                string output = resp?["output"]?.ToString()
                    ?? resp?["message"]?.ToString()
                    ?? resp?.ToJsonString(PrettyJson)
                    ?? "OK";
                string? err = ok ? null : (resp?["error"]?.ToString() ?? output);

                RunOnUiThread(() =>
                {
                    if (!IsCurrentGeneration(generation))
                    {
                        return;
                    }

                    IsServerConnected = true;
                    IsConnected = true;
                    ServerStatus = $"Connected ({serverEp.BaseUri.Authority})";
                    AppendEventLogCore($"[GM CMD] {trimmed} -> {(ok ? "OK" : "ERR")}");
                    StatusMessage = ok ? $"Executed '{trimmed}'." : $"Command '{trimmed}' failed: {err}";
                });

                return new LiveCommandResult(ok, output, err);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return new LiveCommandResult(false, string.Empty, "Command cancelled.");
            }
            catch (Exception ex)
            {
                return new LiveCommandResult(false, string.Empty, ex.Message);
            }
        }
    }

    /// <summary>
    /// Queries Core RPC <c>GET /areas</c> or LECE <c>GET /state</c> to report the current active zone/area if available.
    /// </summary>
    public async Task<string?> FetchCurrentZoneAsync(CancellationToken ct = default)
    {
        (CancellationTokenSource linkedCts, _) = BeginOperation(ct);
        using (linkedCts)
        {
            CancellationToken token = linkedCts.Token;
            if (token.IsCancellationRequested)
            {
                return null;
            }

            (LiveEndpointConfig? clientEp, LiveEndpointConfig? serverEp, _, _, _) = ResolveCurrentEndpoints();
            if (serverEp is not null)
            {
                try
                {
                    using var bridge = new LiveBridgeClient(null, serverEp);
                    JsonNode? areasResp = await bridge.GetServerJsonAsync("/areas", token).ConfigureAwait(false);
                    if (areasResp?["areas"] is JsonArray areasArr)
                    {
                        foreach (JsonNode? areaNode in areasArr)
                        {
                            string? areaId = areaNode?["worldAreaId"]?.ToString()
                                ?? areaNode?["area"]?.ToString()
                                ?? areaNode?["name"]?.ToString();
                            if (!string.IsNullOrWhiteSpace(areaId))
                            {
                                return areaId;
                            }
                        }
                    }
                }
                catch
                {
                    // Best-effort zone lookup.
                }
            }

            if (clientEp is not null)
            {
                try
                {
                    using var bridge = new LiveBridgeClient(clientEp, null);
                    JsonNode? stateResp = await bridge.GetClientJsonAsync("/state", token).ConfigureAwait(false);
                    string? zone = stateResp?["zone"]?.ToString()
                        ?? stateResp?["area"]?.ToString()
                        ?? stateResp?["worldAreaId"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(zone))
                    {
                        return zone;
                    }
                }
                catch
                {
                    // Best-effort zone lookup.
                }
            }

            return null;
        }
    }

    public async Task<IReadOnlyList<SseFrame>> FetchClientSseFramesAsync(string? topics, int limit = 25, int timeoutMs = 400, CancellationToken ct = default)
    {
        (CancellationTokenSource linkedCts, _) = BeginOperation(ct);
        using (linkedCts)
        {
            (LiveEndpointConfig? clientEp, _, _, _, _) = ResolveCurrentEndpoints();
            if (clientEp is null)
            {
                return [];
            }

            using var bridge = new LiveBridgeClient(clientEp, null);
            string path = string.IsNullOrWhiteSpace(topics)
                ? "/events/stream"
                : $"/events/stream?topics={Uri.EscapeDataString(topics.Trim())}";
            return await bridge.TailClientSseAsync(path, limit, timeoutMs, linkedCts.Token).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<SseFrame>> FetchServerPacketFramesAsync(int limit = 20, int timeoutMs = 400, CancellationToken ct = default)
    {
        (CancellationTokenSource linkedCts, _) = BeginOperation(ct);
        using (linkedCts)
        {
            (_, LiveEndpointConfig? serverEp, _, _, _) = ResolveCurrentEndpoints();
            if (serverEp is null)
            {
                return [];
            }

            using var bridge = new LiveBridgeClient(null, serverEp);
            return await bridge.TailServerSseAsync("/packets/stream", limit, timeoutMs, linkedCts.Token).ConfigureAwait(false);
        }
    }

    public async Task RefreshPlayersAsync(CancellationToken ct = default)
    {
        (CancellationTokenSource linkedCts, long generation) = BeginOperation(ct);
        using (linkedCts)
        {
            CancellationToken token = linkedCts.Token;
            if (token.IsCancellationRequested)
            {
                return;
            }

            (_, LiveEndpointConfig? serverEp, _, _, _) = ResolveCurrentEndpoints();
            if (serverEp is null)
            {
                RunOnUiThread(() => StatusMessage = "Configure Core RPC endpoint before refreshing players.");
                return;
            }

            try
            {
                using var bridge = new LiveBridgeClient(null, serverEp);
                JsonNode? areasResp = await bridge.GetServerJsonAsync("/areas", token).ConfigureAwait(false);
                if (!IsCurrentGeneration(generation) || token.IsCancellationRequested)
                {
                    return;
                }

                var players = new List<LivePlayerEntry>();
                if (areasResp?["areas"] is JsonArray areasArr)
                {
                    foreach (JsonNode? areaNode in areasArr)
                    {
                        string worldAreaId = areaNode?["worldAreaId"]?.ToString()
                            ?? areaNode?["area"]?.ToString()
                            ?? string.Empty;
                        if (areaNode?["players"] is JsonArray pArr)
                        {
                            foreach (JsonNode? p in pArr)
                            {
                                if (p is null)
                                {
                                    continue;
                                }

                                string id = p["id"]?.ToString() ?? string.Empty;
                                string name = p["name"]?.ToString() ?? "(unnamed)";
                                string hp = p["hp"]?.ToString() ?? "?";
                                string maxHp = p["maxHp"]?.ToString() ?? "?";
                                players.Add(new LivePlayerEntry(id, name, worldAreaId, $"{hp}/{maxHp}"));
                            }
                        }
                    }
                }

                string json = areasResp?.ToJsonString(PrettyJson) ?? "{}";
                RunOnUiThread(() =>
                {
                    if (!IsCurrentGeneration(generation))
                    {
                        return;
                    }

                    LivePlayers.Clear();
                    foreach (LivePlayerEntry entry in players)
                    {
                        LivePlayers.Add(entry);
                    }

                    LiveDetailsText = json;
                    StatusMessage = $"Loaded {players.Count} live player(s) from Core RPC.";
                });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Cancelled.
            }
            catch (Exception ex)
            {
                if (IsCurrentGeneration(generation))
                {
                    RunOnUiThread(() => StatusMessage = $"Refresh players failed: {ex.Message}");
                }
            }
        }
    }

    public async Task RefreshEntitiesAsync(CancellationToken ct = default)
    {
        (CancellationTokenSource linkedCts, long generation) = BeginOperation(ct);
        using (linkedCts)
        {
            CancellationToken token = linkedCts.Token;
            if (token.IsCancellationRequested)
            {
                return;
            }

            (_, LiveEndpointConfig? serverEp, _, _, _) = ResolveCurrentEndpoints();
            if (serverEp is null)
            {
                RunOnUiThread(() => StatusMessage = "Configure Core RPC endpoint before refreshing entities.");
                return;
            }

            try
            {
                using var bridge = new LiveBridgeClient(null, serverEp);
                string path = BuildInspectorEntityQueryPath("/entities");
                JsonNode? resp = await bridge.GetServerJsonAsync(path, token).ConfigureAwait(false);
                if (!IsCurrentGeneration(generation) || token.IsCancellationRequested)
                {
                    return;
                }

                var entities = new List<LiveEntityEntry>();
                if (resp?["entities"] is JsonArray arr)
                {
                    foreach (JsonNode? e in arr)
                    {
                        if (e is null)
                        {
                            continue;
                        }

                        string id = e["id"]?.ToString() ?? string.Empty;
                        string meta = e["metadataPath"]?.ToString() ?? e["path"]?.ToString() ?? string.Empty;
                        bool isPlayer = e["isPlayer"]?.GetValue<bool>() ?? false;
                        bool isMonster = e["isMonster"]?.GetValue<bool>() ?? false;
                        string kind = e["kind"]?.ToString()
                            ?? (isPlayer ? "Player" : isMonster ? "Monster" : "Entity");
                        string hp = e["hp"]?.ToString() ?? string.Empty;
                        string maxHp = e["maxHp"]?.ToString() ?? string.Empty;
                        string details = !string.IsNullOrEmpty(hp) && !string.IsNullOrEmpty(maxHp)
                            ? $"HP {hp}/{maxHp}"
                            : resp["area"]?.ToString() ?? string.Empty;
                        entities.Add(new LiveEntityEntry(id, meta, kind, details));
                    }
                }

                string json = resp?.ToJsonString(PrettyJson) ?? "{}";
                RunOnUiThread(() =>
                {
                    if (!IsCurrentGeneration(generation))
                    {
                        return;
                    }

                    LiveEntities.Clear();
                    foreach (LiveEntityEntry entry in entities)
                    {
                        LiveEntities.Add(entry);
                    }

                    LiveDetailsText = json;
                    StatusMessage = $"Loaded {entities.Count} live entit(ies) from Core RPC.";
                });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Cancelled.
            }
            catch (Exception ex)
            {
                if (IsCurrentGeneration(generation))
                {
                    RunOnUiThread(() => StatusMessage = $"Refresh entities failed: {ex.Message}");
                }
            }
        }
    }

    public async Task InspectEntityAsync(string? entityIdOverride = null, CancellationToken ct = default)
    {
        string entityId = (entityIdOverride ?? InspectorEntityId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(entityId) || !ValidEntityIdRegex().IsMatch(entityId))
        {
            RunOnUiThread(() => StatusMessage = "Enter a valid Entity ID (alphanumeric, '_' or '-').");
            return;
        }

        (CancellationTokenSource linkedCts, long generation) = BeginOperation(ct);
        using (linkedCts)
        {
            CancellationToken token = linkedCts.Token;
            if (token.IsCancellationRequested)
            {
                return;
            }

            (_, LiveEndpointConfig? serverEp, _, _, _) = ResolveCurrentEndpoints();
            if (serverEp is null)
            {
                RunOnUiThread(() => StatusMessage = "Configure Core RPC endpoint before inspecting an entity.");
                return;
            }

            try
            {
                using var bridge = new LiveBridgeClient(null, serverEp);
                string path = BuildInspectorEntityQueryPath($"/entities/{Uri.EscapeDataString(entityId)}");
                JsonNode? detail = await bridge.GetServerJsonAsync(path, token).ConfigureAwait(false);
                if (!IsCurrentGeneration(generation) || token.IsCancellationRequested)
                {
                    return;
                }

                var buffs = ParseEntityBuffs(detail?["buffs"]);
                var stats = ParseEntityStats(detail?["stats"]);
                string json = detail?.ToJsonString(PrettyJson) ?? "{}";

                RunOnUiThread(() =>
                {
                    if (!IsCurrentGeneration(generation))
                    {
                        return;
                    }

                    SelectedEntityBuffs.Clear();
                    foreach (LiveBuffEntry b in buffs)
                    {
                        SelectedEntityBuffs.Add(b);
                    }

                    SelectedEntityStats.Clear();
                    foreach (LiveStatEntry s in stats)
                    {
                        SelectedEntityStats.Add(s);
                    }

                    SelectedEntityDetailsJson = json;
                    LiveDetailsText = json;
                    StatusMessage = $"Inspected entity {entityId}: {buffs.Count} buff(s), {stats.Count} stat(s).";
                });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Cancelled.
            }
            catch (Exception ex)
            {
                if (IsCurrentGeneration(generation))
                {
                    RunOnUiThread(() => StatusMessage = $"Inspect entity '{entityId}' failed: {ex.Message}");
                }
            }
        }
    }

    public async Task<HotReloadOutcome> StageSqlAsync(bool dryRun, CancellationToken ct = default)
    {
        if (!dryRun && !AllowWrites)
        {
            string msg = $"Write blocked ({EditorErrorCodes.ReadOnlyMode}): launch with --allow-writes to apply staged SQL.";
            RunOnUiThread(() =>
            {
                StageSqlResultText = msg;
                StatusMessage = msg;
            });
            return new HotReloadOutcome(false, false, "E-CORE-01", msg);
        }

        string sql = (StageSqlText ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(sql))
        {
            string msg = "Enter SQL statements to dry-run or apply.";
            RunOnUiThread(() =>
            {
                StageSqlResultText = msg;
                StatusMessage = msg;
            });
            return new HotReloadOutcome(false, false, "E-CORE-01", msg);
        }

        if (!DataTableService.IsSafeStageSql(sql))
        {
            string msg = $"SQL blocked ({EditorErrorCodes.SqlUnsafe}): statement violates safety denylist (ATTACH/DETACH/VACUUM/PRAGMA/load_extension/DROP/transaction-control forbidden).";
            RunOnUiThread(() =>
            {
                StageSqlResultText = msg;
                StatusMessage = msg;
            });
            return new HotReloadOutcome(false, false, "E-CORE-01", msg);
        }

        (CancellationTokenSource linkedCts, long generation) = BeginOperation(ct);
        using (linkedCts)
        {
            CancellationToken token = linkedCts.Token;
            if (token.IsCancellationRequested)
            {
                return new HotReloadOutcome(false, false, "E-CORE-01", "SQL staging cancelled.");
            }

            (_, LiveEndpointConfig? serverEp, _, _, _) = ResolveCurrentEndpoints();
            if (serverEp is null)
            {
                string msg = "Core RPC endpoint is not configured — cannot stage SQL.";
                RunOnUiThread(() =>
                {
                    StageSqlResultText = msg;
                    StatusMessage = msg;
                });
                return new HotReloadOutcome(false, false, "E-CORE-01", msg);
            }

            try
            {
                bool reload = !dryRun && StageSqlReloadAfterApply;
                using var bridge = new LiveBridgeClient(null, serverEp);
                var body = new JsonObject
                {
                    ["sql"] = sql,
                    ["dryRun"] = dryRun,
                    ["reload"] = reload,
                };
                JsonNode? resp = await bridge.PostServerJsonAsync("/world-db/stage-sql", body, token).ConfigureAwait(false);
                if (!IsCurrentGeneration(generation) || token.IsCancellationRequested)
                {
                    return new HotReloadOutcome(false, false, "E-CORE-01", "SQL staging cancelled.");
                }

                bool ok = resp?["ok"]?.GetValue<bool>() ?? true;
                bool reloaded = resp?["reloaded"]?.GetValue<bool>() ?? false;
                string json = resp?.ToJsonString(PrettyJson) ?? "{}";
                string modeLabel = dryRun ? "Dry-run" : "Apply";
                string msg = dryRun
                    ? (ok ? "Dry-run SQL succeeded (rolled back)." : "Dry-run SQL reported ok=false.")
                    : (ok && reloaded
                        ? "Applied SQL to live world.db and reloaded Core server."
                        : ok
                            ? "Applied SQL to live world.db (without server reload)."
                            : "Apply SQL reported ok=false.");

                RunOnUiThread(() =>
                {
                    if (!IsCurrentGeneration(generation))
                    {
                        return;
                    }

                    StageSqlResultText = json;
                    LiveDetailsText = json;
                    AppendEventLogCore($"[SQL {modeLabel.ToUpperInvariant()}] ok={ok} reloaded={reloaded}");
                    StatusMessage = msg;
                });

                return new HotReloadOutcome(ok, !dryRun && ok && reloaded, "E-CORE-01", msg);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return new HotReloadOutcome(false, false, "E-CORE-01", "SQL staging cancelled.");
            }
            catch (Exception ex)
            {
                string msg = $"Stage SQL failed: {ex.Message}";
                if (IsCurrentGeneration(generation))
                {
                    RunOnUiThread(() =>
                    {
                        StageSqlResultText = msg;
                        StatusMessage = msg;
                    });
                }

                return new HotReloadOutcome(false, false, "E-CORE-01", msg);
            }
        }
    }

    private string BuildInspectorEntityQueryPath(string basePath)
    {
        var qp = new List<string>();
        if (!string.IsNullOrWhiteSpace(InspectorPlayerFilter))
        {
            qp.Add($"player={Uri.EscapeDataString(InspectorPlayerFilter.Trim())}");
        }

        if (!string.IsNullOrWhiteSpace(InspectorAreaFilter))
        {
            qp.Add($"area={Uri.EscapeDataString(InspectorAreaFilter.Trim())}");
        }

        return qp.Count > 0 ? $"{basePath}?{string.Join('&', qp)}" : basePath;
    }

    private static List<LiveBuffEntry> ParseEntityBuffs(JsonNode? buffsNode)
    {
        var result = new List<LiveBuffEntry>();
        if (buffsNode is JsonArray arr)
        {
            foreach (JsonNode? item in arr)
            {
                if (item is JsonObject obj)
                {
                    string instance = obj["instance"]?.ToString() ?? obj["id"]?.ToString() ?? string.Empty;
                    string row = obj["row"]?.ToString() ?? obj["name"]?.ToString() ?? "(buff)";
                    string stacks = obj["stacks"]?.ToString() ?? "1";
                    string details = obj.ToJsonString();
                    result.Add(new LiveBuffEntry(instance, row, stacks, details));
                }
                else if (item is not null)
                {
                    result.Add(new LiveBuffEntry(string.Empty, item.ToString(), string.Empty, item.ToJsonString()));
                }
            }
        }

        return result;
    }

    private static List<LiveStatEntry> ParseEntityStats(JsonNode? statsNode)
    {
        var result = new List<LiveStatEntry>();
        if (statsNode is JsonObject obj)
        {
            foreach (KeyValuePair<string, JsonNode?> kv in obj)
            {
                if (kv.Value is JsonObject groupObj)
                {
                    foreach (KeyValuePair<string, JsonNode?> statKv in groupObj)
                    {
                        result.Add(new LiveStatEntry(kv.Key, statKv.Key, statKv.Value?.ToString() ?? string.Empty));
                    }
                }
                else
                {
                    result.Add(new LiveStatEntry("stats", kv.Key, kv.Value?.ToString() ?? string.Empty));
                }
            }
        }
        else if (statsNode is JsonArray arr)
        {
            foreach (JsonNode? item in arr)
            {
                if (item is JsonObject statObj)
                {
                    string key = statObj["id"]?.ToString() ?? statObj["key"]?.ToString() ?? string.Empty;
                    string val = statObj["value"]?.ToString() ?? string.Empty;
                    result.Add(new LiveStatEntry("stats", key, val));
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Honest classification of what PoE 3.29.3d reloads immediately vs what requires zone reload / client restart.
    /// </summary>
    public static (bool RequiresExtraStep, string Caveat) ClassifyClientAssetReloadCaveat(string virtualPath)
    {
        string norm = (virtualPath ?? string.Empty).Trim().Replace('\\', '/').TrimStart('/');
        string ext = Path.GetExtension(norm);

        if (string.Equals(ext, ".datc64", StringComparison.OrdinalIgnoreCase)
            || string.Equals(norm, "art/uiimages1.txt", StringComparison.OrdinalIgnoreCase))
        {
            return (true, "startup-cached by PoE — saved to overlay; client restart required");
        }

        if (string.Equals(ext, ".psg", StringComparison.OrdinalIgnoreCase))
        {
            return (true, "startup-cached by PoE — saved to overlay; client restart required for Passive/Atlas tree changes");
        }

        if (string.Equals(ext, ".dgr", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ext, ".tgr", StringComparison.OrdinalIgnoreCase))
        {
            return (true, "invalidated in LECE — takes effect on next zone/instance load");
        }

        if (string.Equals(ext, ".ffx", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ext, ".inc", StringComparison.OrdinalIgnoreCase)
            || (string.Equals(ext, ".hlsl", StringComparison.OrdinalIgnoreCase)
                && norm.StartsWith("shaders/include/", StringComparison.OrdinalIgnoreCase)))
        {
            return (true, "saved to overlay — global shader include reload requires client restart");
        }

        return (false, string.Empty);
    }

    private static string FormatCapabilities(JsonNode? health, string fallback)
    {
        if (health is JsonObject obj)
        {
            if (obj.TryGetPropertyValue("capabilities", out JsonNode? capsNode) && capsNode is JsonArray arr && arr.Count > 0)
            {
                return string.Join(", ", arr.Select(static n => n?.ToString()).Where(static s => !string.IsNullOrWhiteSpace(s)));
            }

            if (obj.TryGetPropertyValue("version", out JsonNode? verNode) && verNode is not null)
            {
                return $"v{verNode} ({fallback})";
            }
        }

        return fallback;
    }

    public void Dispose()
    {
        RotateSessionCancellation(recreate: false);
    }

    private (CancellationTokenSource LinkedCts, long Generation) BeginOperation(CancellationToken externalCt)
    {
        lock (_ctsLock)
        {
            if (_disposed)
            {
                var cancelled = new CancellationTokenSource();
                cancelled.Cancel();
                return (cancelled, _sessionGeneration);
            }

            return (CancellationTokenSource.CreateLinkedTokenSource(_sessionCts.Token, externalCt), _sessionGeneration);
        }
    }

    private bool IsCurrentGeneration(long generation)
    {
        lock (_ctsLock)
        {
            return !_disposed && generation == _sessionGeneration;
        }
    }

    private void RotateSessionCancellation(bool recreate)
    {
        CancellationTokenSource oldCts;
        lock (_ctsLock)
        {
            if (_disposed)
            {
                return;
            }

            _sessionGeneration++;
            oldCts = _sessionCts;
            if (recreate)
            {
                _sessionCts = new CancellationTokenSource();
            }
            else
            {
                _disposed = true;
            }
        }

        try { oldCts.Cancel(); } catch { /* ignore */ }
        oldCts.Dispose();
    }

    public void RecordShaderError(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        RunOnUiThread(() => RecordShaderErrorCore(message.Trim()));
    }

    public void ClearShaderErrors()
    {
        RunOnUiThread(() =>
        {
            if (ShaderErrors.Count == 0)
            {
                return;
            }

            ShaderErrors.Clear();
            NotifyShaderErrorStateChanged();
        });
    }

    public async Task RefreshShaderErrorsAsync(int limit = 50, int timeoutMs = 400, CancellationToken ct = default)
    {
        (CancellationTokenSource linkedCts, long generation) = BeginOperation(ct);
        using (linkedCts)
        {
            CancellationToken token = linkedCts.Token;
            if (token.IsCancellationRequested)
            {
                return;
            }

            (LiveEndpointConfig? clientEp, _, _, _, _) = ResolveCurrentEndpoints();
            if (clientEp is null)
            {
                RunOnUiThread(() => StatusMessage = "Configure LECE client endpoint before checking shader errors.");
                return;
            }

            try
            {
                using var bridge = new LiveBridgeClient(clientEp, null);
                IReadOnlyList<SseFrame> frames = await bridge.TailClientSseAsync("/events/stream?topics=shader", limit, timeoutMs, token).ConfigureAwait(false);
                if (!IsCurrentGeneration(generation) || token.IsCancellationRequested)
                {
                    return;
                }

                RunOnUiThread(() =>
                {
                    if (!IsCurrentGeneration(generation))
                    {
                        return;
                    }

                    int added = 0;
                    foreach (SseFrame f in frames)
                    {
                        if (IsShaderErrorFrame(f))
                        {
                            RecordShaderErrorCore($"[{f.EventType}] {f.Data}");
                            added++;
                        }
                    }

                    StatusMessage = added > 0
                        ? $"Detected {added} shader error(s) ({ShaderErrorCount} total)."
                        : $"No new shader errors ({ShaderErrorCount} total).";
                });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Cancelled by Disconnect/Dispose or caller.
            }
            catch (Exception ex)
            {
                if (IsCurrentGeneration(generation))
                {
                    RunOnUiThread(() => StatusMessage = $"Shader error poll failed: {ex.Message}");
                }
            }
        }
    }

    private static bool IsShaderErrorFrame(SseFrame frame) =>
        string.Equals(frame.EventType, "shader_error", StringComparison.OrdinalIgnoreCase)
        || string.Equals(frame.EventType, "shader", StringComparison.OrdinalIgnoreCase);

    private void RecordShaderErrorCore(string message)
    {
        while (ShaderErrors.Count >= MaxEventLogEntries)
        {
            ShaderErrors.RemoveAt(0);
        }

        ShaderErrors.Add(message);
        NotifyShaderErrorStateChanged();
    }

    private void NotifyShaderErrorStateChanged()
    {
        OnPropertyChanged(nameof(ShaderErrorCount));
        OnPropertyChanged(nameof(HasShaderErrors));
        OnPropertyChanged(nameof(LatestShaderError));
    }

    private void AppendEventLogCore(string entry)
    {
        while (SseEventLog.Count >= MaxEventLogEntries)
        {
            SseEventLog.RemoveAt(0);
        }

        SseEventLog.Add(entry);
    }

    private static void RunOnUiThread(Action action)
    {
        if (Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime
            && !Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(action);
        }
        else
        {
            action();
        }
    }

    private (LiveEndpointConfig? Client, LiveEndpointConfig? Server, string? ClientErrStatus, string? ServerErrStatus, StringBuilder Log) ResolveCurrentEndpoints()
    {
        var sb = new StringBuilder();
        var opts = _liveOptions with
        {
            ClientUrl = string.IsNullOrWhiteSpace(ClientUrlText) ? null : ClientUrlText.Trim(),
            ClientToken = string.IsNullOrWhiteSpace(ClientTokenText) ? _liveOptions.ClientToken : ClientTokenText.Trim(),
            ServerUrl = string.IsNullOrWhiteSpace(ServerUrlText) ? null : ServerUrlText.Trim(),
            ServerToken = string.IsNullOrWhiteSpace(ServerTokenText) ? _liveOptions.ServerToken : ServerTokenText.Trim(),
        };

        LiveEndpointConfig? clientEp = null;
        LiveEndpointConfig? serverEp = null;
        string? clientErrStatus = null;
        string? serverErrStatus = null;

        try
        {
            clientEp = LiveEndpointDiscovery.ResolveClientEndpoint(opts);
        }
        catch (EditorException ex)
        {
            clientErrStatus = $"Invalid URL ({ex.ErrorCode})";
            sb.AppendLine($"Client URL error: {ex.Message}");
        }

        try
        {
            serverEp = LiveEndpointDiscovery.ResolveServerEndpoint(opts);
        }
        catch (EditorException ex)
        {
            serverErrStatus = $"Invalid URL ({ex.ErrorCode})";
            sb.AppendLine($"Server URL error: {ex.Message}");
        }

        return (clientEp, serverEp, clientErrStatus, serverErrStatus, sb);
    }

    private static LiveEndpointConfig? SafeResolve(Func<LiveEndpointConfig?> resolver)
    {
        try
        {
            return resolver();
        }
        catch
        {
            return null;
        }
    }
}
