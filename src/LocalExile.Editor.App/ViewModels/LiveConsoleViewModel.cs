using System.Collections.ObjectModel;
using System.Text;
using System.Windows.Input;
using Avalonia;
using Avalonia.Threading;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.LiveMcp;

namespace LocalExile.Editor.App.ViewModels;

public enum LiveLogSeverity
{
    Info,
    Warn,
    Error,
}

public sealed record LiveLogEntry(
    DateTimeOffset Timestamp,
    LiveLogSeverity Severity,
    string Source,
    string Message)
{
    public string TimestampText => Timestamp.ToLocalTime().ToString("HH:mm:ss.fff");
    public string SeverityLabel => Severity switch
    {
        LiveLogSeverity.Warn => "WARN",
        LiveLogSeverity.Error => "ERROR",
        _ => "INFO",
    };

    public bool IsInfo => Severity == LiveLogSeverity.Info;
    public bool IsWarn => Severity == LiveLogSeverity.Warn;
    public bool IsError => Severity == LiveLogSeverity.Error;

    public string FormattedLine => $"[{TimestampText}] [{SeverityLabel}] [{Source}] {Message}";
}

public sealed record LiveBridgeStatusSnapshot(
    bool IsClientConnected,
    bool IsServerConnected,
    string ClientStatus,
    string ServerStatus,
    string? CurrentZone);

public sealed record LiveCommandResult(
    bool Ok,
    string Output,
    string? ErrorMessage = null);

public sealed record GmCommandPreset(
    string Label,
    string CommandText,
    bool AutoSend,
    string Tooltip);

public sealed record ApplyAndTestResult(
    bool PreflightOk,
    bool HotReloadAttempted,
    bool HotReloadSucceeded,
    bool ClientRestartRequired,
    bool ClientRestartTriggered,
    bool ServerRestartRequired,
    bool ServerRestartTriggered,
    string Summary);

/// <summary>
/// Abstraction over the LECE + Gateway live bridge so <see cref="LiveConsoleViewModel"/>
/// is fully unit-testable with fake/mock bridges without network or process launches.
/// </summary>
public interface ILiveConsoleBridge
{
    bool AllowWrites { get; }
    bool IsClientConnected { get; }
    bool IsServerConnected { get; }
    bool IsConnected { get; }
    bool CanRestartClient { get; }
    bool CanRestartServer { get; }
    string ClientStatus { get; }
    string ServerStatus { get; }

    event EventHandler? ConnectionStateChanged;

    Task<LiveBridgeStatusSnapshot> ConnectAsync(CancellationToken ct = default);
    void Disconnect();
    Task<IReadOnlyList<SseFrame>> TailClientEventsAsync(string? topics, int limit, int timeoutMs, CancellationToken ct = default);
    Task<IReadOnlyList<SseFrame>> TailServerPacketsAsync(int limit, int timeoutMs, CancellationToken ct = default);
    Task<HotReloadOutcome> HotReloadOverlaysAsync(CancellationToken ct = default);
    Task<LiveCommandResult> SendGmCommandAsync(string command, CancellationToken ct = default);
    Task<bool> RestartClientAsync(CancellationToken ct = default);
    Task<bool> RestartServerAsync(CancellationToken ct = default);
}

/// <summary>
/// Production adapter bridging <see cref="LiveBridgeViewModel"/> into <see cref="ILiveConsoleBridge"/>.
/// </summary>
public sealed class LiveBridgeConsoleAdapter : ILiveConsoleBridge, IDisposable
{
    private readonly LiveBridgeViewModel _bridge;

    public LiveBridgeConsoleAdapter(LiveBridgeViewModel bridge)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _bridge.PropertyChanged += OnBridgePropertyChanged;
    }

    public bool AllowWrites => _bridge.AllowWrites;
    public bool IsClientConnected => _bridge.IsClientConnected;
    public bool IsServerConnected => _bridge.IsServerConnected;
    public bool IsConnected => _bridge.IsConnected;
    public bool CanRestartClient => _bridge.CanRestartClient;
    public bool CanRestartServer => _bridge.CanRestartServer;
    public string ClientStatus => _bridge.ClientStatus;
    public string ServerStatus => _bridge.ServerStatus;

    public event EventHandler? ConnectionStateChanged;

    public async Task<LiveBridgeStatusSnapshot> ConnectAsync(CancellationToken ct = default)
    {
        await _bridge.ConnectAsync(ct).ConfigureAwait(false);
        string? zone = _bridge.IsConnected
            ? await _bridge.FetchCurrentZoneAsync(ct).ConfigureAwait(false)
            : null;
        return new LiveBridgeStatusSnapshot(
            _bridge.IsClientConnected,
            _bridge.IsServerConnected,
            _bridge.ClientStatus,
            _bridge.ServerStatus,
            zone);
    }

    public void Disconnect() => _bridge.Disconnect();

    public Task<IReadOnlyList<SseFrame>> TailClientEventsAsync(string? topics, int limit, int timeoutMs, CancellationToken ct = default)
        => _bridge.FetchClientSseFramesAsync(topics, limit, timeoutMs, ct);

    public Task<IReadOnlyList<SseFrame>> TailServerPacketsAsync(int limit, int timeoutMs, CancellationToken ct = default)
        => _bridge.FetchServerPacketFramesAsync(limit, timeoutMs, ct);

    public Task<HotReloadOutcome> HotReloadOverlaysAsync(CancellationToken ct = default)
        => _bridge.HotReloadAllOverlaysAsync(ct);

    public Task<LiveCommandResult> SendGmCommandAsync(string command, CancellationToken ct = default)
        => _bridge.SendServerCommandAsync(command, ct);

    public Task<bool> RestartClientAsync(CancellationToken ct = default)
        => _bridge.RestartClientAsync(ct: ct);

    public Task<bool> RestartServerAsync(CancellationToken ct = default)
        => _bridge.RestartServerAsync(ct: ct);

    private void OnBridgePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(LiveBridgeViewModel.IsConnected)
            or nameof(LiveBridgeViewModel.IsClientConnected)
            or nameof(LiveBridgeViewModel.IsServerConnected)
            or nameof(LiveBridgeViewModel.ClientStatus)
            or nameof(LiveBridgeViewModel.ServerStatus)
            or nameof(LiveBridgeViewModel.CanRestartClient)
            or nameof(LiveBridgeViewModel.CanRestartServer))
        {
            ConnectionStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Dispose()
    {
        _bridge.PropertyChanged -= OnBridgePropertyChanged;
    }
}

/// <summary>
/// Milestone 4 Live Sandbox &amp; Telemetry Console ViewModel.
/// Provides bounded ring-buffered event streaming, severity/search filtering,
/// quick sandbox actions (Hot-Reload Overlays, GM command bar with history/presets,
/// Apply &amp; Test preflight workflow), and live reload-impact tracking.
/// </summary>
public sealed class LiveConsoleViewModel : ViewModelBase, IDisposable
{
    public const int DefaultMaxLogEntries = 2_000;
    private const int MaxCommandHistory = 100;

    private readonly ILiveConsoleBridge _bridge;
    private readonly Func<PreflightReport> _runPreflight;
    private readonly Func<IReadOnlyList<string>> _getModifiedVirtualPaths;
    private readonly Action? _onOpenSqlStaging;
    private readonly int _maxLogEntries;

    private readonly Queue<LiveLogEntry> _ringBuffer;
    private readonly List<string> _commandHistory = [];
    private int _commandHistoryIndex = -1;
    private string _commandDraft = string.Empty;

    private readonly AsyncRelayCommand _reconnectCommand;
    private readonly AsyncRelayCommand _hotReloadOverlaysCommand;
    private readonly AsyncRelayCommand _applyAndTestCommand;
    private readonly AsyncRelayCommand _sendGmCommand;
    private readonly AsyncRelayCommand _tailClientEventsCommand;
    private readonly AsyncRelayCommand _tailServerPacketsCommand;
    private readonly AsyncRelayCommand _restartClientCommand;
    private readonly AsyncRelayCommand _restartServerCommand;

    private string _severityFilter = "All";
    private string _searchQuery = string.Empty;
    private bool _isAutoScrollEnabled = true;
    private bool _isBusy;
    private string _currentZone = "Unknown";
    private string _lastReloadTimestampText = "Never";
    private string _hotReloadStatusText = "Idle";
    private string _gmCommandInput = string.Empty;
    private string _sseTopicsFilter = "shader,reload";
    private string _statusMessage = "Live bridge offline. Connect when LECE or Core RPC is running.";
    private string _toastMessage = string.Empty;
    private bool _isToastWarning;
    private bool _isToastError;
    private WorkspaceReloadImpactSummary _reloadImpact = ReloadImpactClassifier.Summarize([]);
    private bool _disposed;

    public LiveConsoleViewModel(
        ILiveConsoleBridge bridge,
        Func<PreflightReport> runPreflight,
        Func<IReadOnlyList<string>> getModifiedVirtualPaths,
        int maxLogEntries = DefaultMaxLogEntries,
        Action? onOpenSqlStaging = null)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _runPreflight = runPreflight ?? throw new ArgumentNullException(nameof(runPreflight));
        _getModifiedVirtualPaths = getModifiedVirtualPaths ?? throw new ArgumentNullException(nameof(getModifiedVirtualPaths));
        _onOpenSqlStaging = onOpenSqlStaging;
        _maxLogEntries = Math.Max(10, maxLogEntries);
        _ringBuffer = new Queue<LiveLogEntry>(_maxLogEntries);

        _bridge.ConnectionStateChanged += OnBridgeConnectionStateChanged;

        Action<Exception> onError = ex => RunOnUiThread(() =>
        {
            AppendLog(LiveLogSeverity.Error, "Console", ex.Message);
            ShowToast($"Error: {ex.Message}", isError: true);
        });

        _reconnectCommand = new AsyncRelayCommand(() => ReconnectAsync(), () => !IsBusy, onError);
        DisconnectCommand = new RelayCommand(Disconnect);
        _hotReloadOverlaysCommand = new AsyncRelayCommand(() => HotReloadOverlaysAsync(), () => !IsBusy, onError);
        _applyAndTestCommand = new AsyncRelayCommand(() => ApplyAndTestAsync(), () => !IsBusy, onError);
        _sendGmCommand = new AsyncRelayCommand(() => SendGmCommandAsync(), () => CanSendGmCommand && !IsBusy, onError);
        _tailClientEventsCommand = new AsyncRelayCommand(() => TailClientEventsAsync(), () => IsClientConnected && !IsBusy, onError);
        _tailServerPacketsCommand = new AsyncRelayCommand(() => TailServerPacketsAsync(), () => IsServerConnected && !IsBusy, onError);
        _restartClientCommand = new AsyncRelayCommand(() => TriggerRestartClientAsync(), () => CanRestartClient && !IsBusy, onError);
        _restartServerCommand = new AsyncRelayCommand(() => TriggerRestartServerAsync(), () => CanRestartServer && !IsBusy, onError);

        SetSeverityFilterCommand = new RelayCommand(p =>
        {
            if (p is string sev && !string.IsNullOrWhiteSpace(sev))
            {
                SeverityFilter = sev;
            }
        });
        ToggleAutoScrollCommand = new RelayCommand(() => IsAutoScrollEnabled = !IsAutoScrollEnabled);
        ClearLogsCommand = new RelayCommand(ClearLogs);
        OpenSqlStagingCommand = new RelayCommand(() => _onOpenSqlStaging?.Invoke());
        ApplyPresetCommand = new RelayCommand(p =>
        {
            if (p is GmCommandPreset preset)
            {
                ExecutePreset(preset);
            }
            else if (p is string raw)
            {
                ExecutePreset(new GmCommandPreset(raw, raw, AutoSend: !raw.EndsWith(' '), raw));
            }
        });

        RefreshReloadImpact();
    }

    public int MaxLogEntries => _maxLogEntries;
    public int TotalLogCount => _ringBuffer.Count;

    public ObservableCollection<LiveLogEntry> FilteredEntries { get; } = [];

    public IReadOnlyList<GmCommandPreset> PresetCommands { get; } =
    [
        new("/god", "/god", true, "Toggle god mode on active sandbox character"),
        new("/level 95", "/level 95", true, "Set character level to 95"),
        new("/clear", "/clear", true, "Clear monsters/ground state in current zone"),
        new("/goto", "/goto ", false, "Populate /goto <area_id> command"),
        new("/item", "/item ", false, "Populate /item <item_id> command"),
    ];

    public bool IsConnected => _bridge.IsConnected;
    public bool IsDisconnected => !_bridge.IsConnected;
    public bool IsClientConnected => _bridge.IsClientConnected;
    public bool IsServerConnected => _bridge.IsServerConnected;
    public bool CanRestartClient => _bridge.CanRestartClient;
    public bool CanRestartServer => _bridge.CanRestartServer;
    public string ClientStatus => _bridge.ClientStatus;
    public string ServerStatus => _bridge.ServerStatus;

    public string ConnectionSummaryLabel => IsConnected
        ? IsClientConnected && IsServerConnected
            ? "Connected (LECE + Core)"
            : IsClientConnected
                ? "Connected (LECE)"
                : "Connected (Core RPC)"
        : "Offline";

    public bool CanSendGmCommand => IsServerConnected && _bridge.AllowWrites;

    public string GmCommandHint => !IsServerConnected
        ? "GM commands require a connected Core RPC server (-Live mode)."
        : !_bridge.AllowWrites
            ? "Launch with --allow-writes to dispatch GM commands."
            : "Type a Gateway slash command (Up/Down for history, Enter to send)…";

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetField(ref _isBusy, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public string SeverityFilter
    {
        get => _severityFilter;
        set
        {
            string normalized = NormalizeSeverityFilter(value);
            if (SetField(ref _severityFilter, normalized))
            {
                OnPropertyChanged(nameof(IsFilterAll));
                OnPropertyChanged(nameof(IsFilterInfo));
                OnPropertyChanged(nameof(IsFilterWarn));
                OnPropertyChanged(nameof(IsFilterError));
                RebuildFilteredEntries();
            }
        }
    }

    public bool IsFilterAll => string.Equals(_severityFilter, "All", StringComparison.OrdinalIgnoreCase);
    public bool IsFilterInfo => string.Equals(_severityFilter, "Info", StringComparison.OrdinalIgnoreCase);
    public bool IsFilterWarn => string.Equals(_severityFilter, "Warn", StringComparison.OrdinalIgnoreCase);
    public bool IsFilterError => string.Equals(_severityFilter, "Error", StringComparison.OrdinalIgnoreCase);

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetField(ref _searchQuery, value ?? string.Empty))
            {
                RebuildFilteredEntries();
            }
        }
    }

    public bool IsAutoScrollEnabled
    {
        get => _isAutoScrollEnabled;
        set
        {
            if (SetField(ref _isAutoScrollEnabled, value))
            {
                OnPropertyChanged(nameof(AutoScrollButtonLabel));
            }
        }
    }

    public string AutoScrollButtonLabel => IsAutoScrollEnabled ? "Auto-Scroll: On" : "Auto-Scroll: Paused";

    public string CurrentZone
    {
        get => _currentZone;
        private set => SetField(ref _currentZone, value);
    }

    public string LastReloadTimestampText
    {
        get => _lastReloadTimestampText;
        private set => SetField(ref _lastReloadTimestampText, value);
    }

    public string HotReloadStatusText
    {
        get => _hotReloadStatusText;
        private set => SetField(ref _hotReloadStatusText, value);
    }

    public string GmCommandInput
    {
        get => _gmCommandInput;
        set => SetField(ref _gmCommandInput, value ?? string.Empty);
    }

    public string SseTopicsFilter
    {
        get => _sseTopicsFilter;
        set => SetField(ref _sseTopicsFilter, value ?? string.Empty);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetField(ref _statusMessage, value);
    }

    public string ToastMessage
    {
        get => _toastMessage;
        private set
        {
            if (SetField(ref _toastMessage, value))
            {
                OnPropertyChanged(nameof(HasToast));
            }
        }
    }

    public bool HasToast => !string.IsNullOrWhiteSpace(_toastMessage);

    public bool IsToastWarning
    {
        get => _isToastWarning;
        private set => SetField(ref _isToastWarning, value);
    }

    public bool IsToastError
    {
        get => _isToastError;
        private set => SetField(ref _isToastError, value);
    }

    public WorkspaceReloadImpactSummary ReloadImpact => _reloadImpact;
    public string ReloadImpactBadgeText => _reloadImpact.SummaryBadgeText;
    public string ReloadImpactDetailText => _reloadImpact.SummaryDetailText;
    public bool IsReloadImpactCleanOrHot => !_reloadImpact.RequiresClientRestart && !_reloadImpact.RequiresServerRestart;
    public bool IsReloadImpactClientRestart => _reloadImpact.RequiresClientRestart && !_reloadImpact.RequiresServerRestart;
    public bool IsReloadImpactServerRestart => _reloadImpact.RequiresServerRestart;

    public string LogCountLabel => $"{FilteredEntries.Count} / {_ringBuffer.Count} (cap {_maxLogEntries:N0})";
    public bool HasNoFilteredEntries => FilteredEntries.Count == 0;
    public IReadOnlyList<string> CommandHistory => _commandHistory;

    public ICommand ReconnectCommand => _reconnectCommand;
    public ICommand DisconnectCommand { get; }
    public ICommand HotReloadOverlaysCommand => _hotReloadOverlaysCommand;
    public ICommand ApplyAndTestCommand => _applyAndTestCommand;
    public ICommand SendGmCommand => _sendGmCommand;
    public ICommand TailClientEventsCommand => _tailClientEventsCommand;
    public ICommand TailServerPacketsCommand => _tailServerPacketsCommand;
    public ICommand RestartClientCommand => _restartClientCommand;
    public ICommand RestartServerCommand => _restartServerCommand;
    public ICommand SetSeverityFilterCommand { get; }
    public ICommand ToggleAutoScrollCommand { get; }
    public ICommand ClearLogsCommand { get; }
    public ICommand OpenSqlStagingCommand { get; }
    public ICommand ApplyPresetCommand { get; }

    public event EventHandler<LiveLogEntry>? EntryAppended;

    public void RefreshReloadImpact()
    {
        IReadOnlyList<string> modified = _getModifiedVirtualPaths();
        _reloadImpact = ReloadImpactClassifier.Summarize(modified);
        OnPropertyChanged(nameof(ReloadImpact));
        OnPropertyChanged(nameof(ReloadImpactBadgeText));
        OnPropertyChanged(nameof(ReloadImpactDetailText));
        OnPropertyChanged(nameof(IsReloadImpactCleanOrHot));
        OnPropertyChanged(nameof(IsReloadImpactClientRestart));
        OnPropertyChanged(nameof(IsReloadImpactServerRestart));
    }

    public void AppendLog(LiveLogSeverity severity, string source, string message, DateTimeOffset? timestamp = null)
    {
        var entry = new LiveLogEntry(
            timestamp ?? DateTimeOffset.UtcNow,
            severity,
            string.IsNullOrWhiteSpace(source) ? "System" : source.Trim(),
            message ?? string.Empty);

        RunOnUiThread(() => AppendLogCore(entry));
    }

    public void ClearLogs()
    {
        RunOnUiThread(() =>
        {
            _ringBuffer.Clear();
            FilteredEntries.Clear();
            OnPropertyChanged(nameof(TotalLogCount));
            OnPropertyChanged(nameof(LogCountLabel));
            OnPropertyChanged(nameof(HasNoFilteredEntries));
        });
    }

    public string BuildFilteredCopyText()
    {
        if (FilteredEntries.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(FilteredEntries.Count * 64);
        foreach (LiveLogEntry entry in FilteredEntries)
        {
            sb.AppendLine(entry.FormattedLine);
        }

        return sb.ToString().TrimEnd();
    }

    public async Task ReconnectAsync(CancellationToken ct = default)
    {
        IsBusy = true;
        try
        {
            LiveBridgeStatusSnapshot snap = await _bridge.ConnectAsync(ct).ConfigureAwait(false);
            RunOnUiThread(() =>
            {
                CurrentZone = string.IsNullOrWhiteSpace(snap.CurrentZone) ? "Unknown" : snap.CurrentZone;
                NotifyConnectionPropertiesChanged();

                if (snap.IsClientConnected || snap.IsServerConnected)
                {
                    string msg = $"Connected — LECE: {snap.ClientStatus} | Core: {snap.ServerStatus}";
                    StatusMessage = msg;
                    AppendLogCore(new LiveLogEntry(DateTimeOffset.UtcNow, LiveLogSeverity.Info, "Bridge", msg));
                    ShowToast("Live bridge connected.");
                }
                else
                {
                    string msg = $"Offline — LECE: {snap.ClientStatus} | Core: {snap.ServerStatus}";
                    StatusMessage = msg;
                    AppendLogCore(new LiveLogEntry(DateTimeOffset.UtcNow, LiveLogSeverity.Warn, "Bridge", msg));
                    ShowToast("Live endpoints unreachable. Start client/server in -Live mode and click Reconnect.", isWarning: true);
                }
            });
        }
        finally
        {
            RunOnUiThread(() => IsBusy = false);
        }
    }

    public void Disconnect()
    {
        _bridge.Disconnect();
        RunOnUiThread(() =>
        {
            CurrentZone = "Unknown";
            NotifyConnectionPropertiesChanged();
            StatusMessage = "Disconnected from live bridge.";
            AppendLogCore(new LiveLogEntry(DateTimeOffset.UtcNow, LiveLogSeverity.Info, "Bridge", "Disconnected."));
            ShowToast("Disconnected from live bridge.");
        });
    }

    public async Task TailClientEventsAsync(int limit = 50, int timeoutMs = 400, CancellationToken ct = default)
    {
        if (!IsClientConnected)
        {
            ShowToast("LECE client is not connected. Click Reconnect first.", isWarning: true);
            return;
        }

        IsBusy = true;
        try
        {
            IReadOnlyList<SseFrame> frames = await _bridge.TailClientEventsAsync(SseTopicsFilter, limit, timeoutMs, ct).ConfigureAwait(false);
            RunOnUiThread(() =>
            {
                foreach (SseFrame f in frames)
                {
                    IngestSseFrame("LECE", f);
                }

                StatusMessage = $"Tailed {frames.Count} LECE event(s).";
            });
        }
        finally
        {
            RunOnUiThread(() => IsBusy = false);
        }
    }

    public async Task TailServerPacketsAsync(int limit = 30, int timeoutMs = 400, CancellationToken ct = default)
    {
        if (!IsServerConnected)
        {
            ShowToast("Core RPC server is not connected. Click Reconnect first.", isWarning: true);
            return;
        }

        IsBusy = true;
        try
        {
            IReadOnlyList<SseFrame> frames = await _bridge.TailServerPacketsAsync(limit, timeoutMs, ct).ConfigureAwait(false);
            RunOnUiThread(() =>
            {
                foreach (SseFrame f in frames)
                {
                    IngestSseFrame("Core", f);
                }

                StatusMessage = $"Tailed {frames.Count} Core packet event(s).";
            });
        }
        finally
        {
            RunOnUiThread(() => IsBusy = false);
        }
    }

    public async Task<HotReloadOutcome> HotReloadOverlaysAsync(CancellationToken ct = default)
    {
        RefreshReloadImpact();

        if (!IsClientConnected)
        {
            string offlineMsg = "Cannot hot-reload overlays: LECE client is disconnected.";
            RunOnUiThread(() =>
            {
                HotReloadStatusText = "Offline";
                StatusMessage = offlineMsg;
                AppendLogCore(new LiveLogEntry(DateTimeOffset.UtcNow, LiveLogSeverity.Warn, "HotReload", offlineMsg));
                ShowToast(offlineMsg, isWarning: true);
            });
            return new HotReloadOutcome(false, false, "E-LECE-01", offlineMsg);
        }

        IsBusy = true;
        try
        {
            HotReloadOutcome outcome = await _bridge.HotReloadOverlaysAsync(ct).ConfigureAwait(false);
            WorkspaceReloadImpactSummary impact = _reloadImpact;

            RunOnUiThread(() =>
            {
                string warningSuffix = BuildRestartWarningSuffix(impact);
                if (outcome.Ok)
                {
                    LastReloadTimestampText = DateTime.Now.ToString("HH:mm:ss");
                    HotReloadStatusText = impact.RequiresClientRestart || impact.RequiresServerRestart
                        ? "Reloaded (Restart Needed)"
                        : "Reloaded";

                    string fullMsg = string.IsNullOrEmpty(warningSuffix)
                        ? outcome.Message
                        : $"{outcome.Message} Warning: {warningSuffix}";
                    StatusMessage = fullMsg;
                    AppendLogCore(new LiveLogEntry(
                        DateTimeOffset.UtcNow,
                        string.IsNullOrEmpty(warningSuffix) ? LiveLogSeverity.Info : LiveLogSeverity.Warn,
                        "HotReload",
                        fullMsg));
                    ShowToast(fullMsg, isWarning: !string.IsNullOrEmpty(warningSuffix));
                }
                else
                {
                    HotReloadStatusText = "Failed";
                    StatusMessage = outcome.Message;
                    AppendLogCore(new LiveLogEntry(DateTimeOffset.UtcNow, LiveLogSeverity.Error, "HotReload", outcome.Message));
                    ShowToast(outcome.Message, isError: true);
                }
            });

            return outcome;
        }
        finally
        {
            RunOnUiThread(() => IsBusy = false);
        }
    }

    public async Task<ApplyAndTestResult> ApplyAndTestAsync(CancellationToken ct = default)
    {
        RefreshReloadImpact();
        IsBusy = true;
        try
        {
            PreflightReport preflight = _runPreflight();
            if (!preflight.Ok)
            {
                string broken = string.Join(", ", preflight.BrokenVirtualPaths.Take(3));
                string blockedMsg = $"Apply & Test blocked by preflight ({preflight.Errors.Count} error(s) in {broken}): {preflight.Errors[0].Message}";
                RunOnUiThread(() =>
                {
                    HotReloadStatusText = "Preflight Failed";
                    StatusMessage = blockedMsg;
                    AppendLogCore(new LiveLogEntry(DateTimeOffset.UtcNow, LiveLogSeverity.Error, "Preflight", blockedMsg));
                    ShowToast(blockedMsg, isError: true);
                });

                return new ApplyAndTestResult(
                    PreflightOk: false,
                    HotReloadAttempted: false,
                    HotReloadSucceeded: false,
                    ClientRestartRequired: _reloadImpact.RequiresClientRestart,
                    ClientRestartTriggered: false,
                    ServerRestartRequired: _reloadImpact.RequiresServerRestart,
                    ServerRestartTriggered: false,
                    Summary: blockedMsg);
            }

            RunOnUiThread(() => AppendLogCore(new LiveLogEntry(
                DateTimeOffset.UtcNow,
                LiveLogSeverity.Info,
                "Preflight",
                $"Preflight passed ({preflight.FilesScanned} override(s) clean).")));

            WorkspaceReloadImpactSummary impact = _reloadImpact;
            bool hotAttempted = false;
            bool hotSucceeded = false;
            bool serverTriggered = false;
            bool clientTriggered = false;
            var notes = new List<string>();

            if (IsClientConnected)
            {
                hotAttempted = true;
                HotReloadOutcome reloadOutcome = await _bridge.HotReloadOverlaysAsync(ct).ConfigureAwait(false);
                hotSucceeded = reloadOutcome.Ok;
                if (reloadOutcome.Ok)
                {
                    RunOnUiThread(() => LastReloadTimestampText = DateTime.Now.ToString("HH:mm:ss"));
                    notes.Add("Overlays hot-reloaded");
                }
                else
                {
                    notes.Add($"Hot-reload failed ({reloadOutcome.Message})");
                }
            }
            else if (!impact.RequiresServerRestart && !impact.RequiresClientRestart)
            {
                notes.Add("Preflight clean (LECE offline — reconnect to hot-reload)");
            }

            if (impact.RequiresServerRestart)
            {
                if (_bridge.CanRestartServer)
                {
                    serverTriggered = await _bridge.RestartServerAsync(ct).ConfigureAwait(false);
                    notes.Add(serverTriggered
                        ? "Server restarted for client.db changes"
                        : "Server restart failed (check logs)");
                }
                else
                {
                    notes.Add("Server restart required for client.db (configure server restart or restart manually)");
                }
            }

            if (impact.RequiresClientRestart)
            {
                if (_bridge.CanRestartClient)
                {
                    clientTriggered = await _bridge.RestartClientAsync(ct).ConfigureAwait(false);
                    notes.Add(clientTriggered
                        ? "Client restarted for .psg/.datc64 changes"
                        : "Client restart failed (check logs)");
                }
                else
                {
                    notes.Add("Client restart required for .psg/.datc64 (configure client restart or restart manually)");
                }
            }

            string summary = notes.Count > 0
                ? $"Apply & Test: {string.Join("; ", notes)}."
                : "Apply & Test complete — workspace is clean.";

            bool anyWarn = (impact.RequiresServerRestart && !serverTriggered)
                || (impact.RequiresClientRestart && !clientTriggered)
                || (hotAttempted && !hotSucceeded)
                || (!IsClientConnected && !serverTriggered && !clientTriggered);

            RunOnUiThread(() =>
            {
                HotReloadStatusText = anyWarn ? "Action Needed" : "Applied";
                StatusMessage = summary;
                AppendLogCore(new LiveLogEntry(
                    DateTimeOffset.UtcNow,
                    anyWarn ? LiveLogSeverity.Warn : LiveLogSeverity.Info,
                    "Apply&Test",
                    summary));
                ShowToast(summary, isWarning: anyWarn);
            });

            return new ApplyAndTestResult(
                PreflightOk: true,
                HotReloadAttempted: hotAttempted,
                HotReloadSucceeded: hotSucceeded,
                ClientRestartRequired: impact.RequiresClientRestart,
                ClientRestartTriggered: clientTriggered,
                ServerRestartRequired: impact.RequiresServerRestart,
                ServerRestartTriggered: serverTriggered,
                Summary: summary);
        }
        finally
        {
            RunOnUiThread(() => IsBusy = false);
        }
    }

    public async Task<LiveCommandResult> SendGmCommandAsync(string? commandOverride = null, CancellationToken ct = default)
    {
        string cmd = (commandOverride ?? GmCommandInput ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cmd))
        {
            return new LiveCommandResult(false, string.Empty, "Enter a GM command first.");
        }

        if (!IsServerConnected)
        {
            string msg = "Cannot send GM command: Core RPC server is disconnected.";
            RunOnUiThread(() =>
            {
                StatusMessage = msg;
                AppendLogCore(new LiveLogEntry(DateTimeOffset.UtcNow, LiveLogSeverity.Warn, "GM", msg));
                ShowToast(msg, isWarning: true);
            });
            return new LiveCommandResult(false, string.Empty, msg);
        }

        if (!_bridge.AllowWrites)
        {
            string msg = "GM commands require --allow-writes mode.";
            RunOnUiThread(() =>
            {
                StatusMessage = msg;
                AppendLogCore(new LiveLogEntry(DateTimeOffset.UtcNow, LiveLogSeverity.Warn, "GM", msg));
                ShowToast(msg, isWarning: true);
            });
            return new LiveCommandResult(false, string.Empty, msg);
        }

        RecordCommandHistory(cmd);
        RunOnUiThread(() =>
        {
            if (commandOverride is null)
            {
                GmCommandInput = string.Empty;
            }

            AppendLogCore(new LiveLogEntry(DateTimeOffset.UtcNow, LiveLogSeverity.Info, "GM>", cmd));
        });

        IsBusy = true;
        try
        {
            LiveCommandResult res = await _bridge.SendGmCommandAsync(cmd, ct).ConfigureAwait(false);
            RunOnUiThread(() =>
            {
                if (res.Ok)
                {
                    string outText = string.IsNullOrWhiteSpace(res.Output) ? "OK" : res.Output;
                    StatusMessage = $"GM '{cmd}': {outText}";
                    AppendLogCore(new LiveLogEntry(DateTimeOffset.UtcNow, LiveLogSeverity.Info, "GM", outText));
                }
                else
                {
                    string err = res.ErrorMessage ?? "Command failed.";
                    StatusMessage = $"GM '{cmd}' failed: {err}";
                    AppendLogCore(new LiveLogEntry(DateTimeOffset.UtcNow, LiveLogSeverity.Error, "GM", err));
                    ShowToast($"GM command failed: {err}", isError: true);
                }
            });

            return res;
        }
        finally
        {
            RunOnUiThread(() => IsBusy = false);
        }
    }

    public void ExecutePreset(GmCommandPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        if (!CanSendGmCommand)
        {
            ShowToast(GmCommandHint, isWarning: true);
            return;
        }

        if (preset.AutoSend)
        {
            _ = SendGmCommandAsync(preset.CommandText);
        }
        else
        {
            GmCommandInput = preset.CommandText;
            StatusMessage = $"Prepared '{preset.CommandText.Trim()}' — complete arguments and press Enter.";
        }
    }

    public void NavigateCommandHistoryUp()
    {
        if (_commandHistory.Count == 0)
        {
            return;
        }

        if (_commandHistoryIndex == -1)
        {
            _commandDraft = GmCommandInput;
            _commandHistoryIndex = _commandHistory.Count - 1;
        }
        else if (_commandHistoryIndex > 0)
        {
            _commandHistoryIndex--;
        }

        GmCommandInput = _commandHistory[_commandHistoryIndex];
    }

    public void NavigateCommandHistoryDown()
    {
        if (_commandHistoryIndex == -1)
        {
            return;
        }

        if (_commandHistoryIndex < _commandHistory.Count - 1)
        {
            _commandHistoryIndex++;
            GmCommandInput = _commandHistory[_commandHistoryIndex];
        }
        else
        {
            _commandHistoryIndex = -1;
            GmCommandInput = _commandDraft;
        }
    }

    public void IngestSseFrame(string source, SseFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        LiveLogSeverity sev = ClassifySseSeverity(frame);
        string msg = $"[{frame.EventType}] {frame.Data}";

        // Extract zone updates if reported in SSE JSON payload.
        string? zone = frame.DataJson?["worldAreaId"]?.ToString()
            ?? frame.DataJson?["zone"]?.ToString()
            ?? frame.DataJson?["area"]?.ToString();
        if (!string.IsNullOrWhiteSpace(zone))
        {
            CurrentZone = zone;
        }

        AppendLogCore(new LiveLogEntry(DateTimeOffset.UtcNow, sev, source, msg));
    }

    private async Task TriggerRestartClientAsync(CancellationToken ct = default)
    {
        IsBusy = true;
        try
        {
            bool ok = await _bridge.RestartClientAsync(ct).ConfigureAwait(false);
            RunOnUiThread(() =>
            {
                string msg = ok ? "Client restart completed." : "Client restart did not complete cleanly.";
                AppendLogCore(new LiveLogEntry(DateTimeOffset.UtcNow, ok ? LiveLogSeverity.Info : LiveLogSeverity.Warn, "Client", msg));
                ShowToast(msg, isWarning: !ok);
            });
        }
        finally
        {
            RunOnUiThread(() => IsBusy = false);
        }
    }

    private async Task TriggerRestartServerAsync(CancellationToken ct = default)
    {
        IsBusy = true;
        try
        {
            bool ok = await _bridge.RestartServerAsync(ct).ConfigureAwait(false);
            RunOnUiThread(() =>
            {
                string msg = ok ? "Server restart completed." : "Server restart did not complete cleanly.";
                AppendLogCore(new LiveLogEntry(DateTimeOffset.UtcNow, ok ? LiveLogSeverity.Info : LiveLogSeverity.Warn, "Server", msg));
                ShowToast(msg, isWarning: !ok);
            });
        }
        finally
        {
            RunOnUiThread(() => IsBusy = false);
        }
    }

    private void RecordCommandHistory(string command)
    {
        if (_commandHistory.Count == 0 || !string.Equals(_commandHistory[^1], command, StringComparison.Ordinal))
        {
            _commandHistory.Add(command);
            if (_commandHistory.Count > MaxCommandHistory)
            {
                _commandHistory.RemoveAt(0);
            }
        }

        _commandHistoryIndex = -1;
        _commandDraft = string.Empty;
    }

    private void AppendLogCore(LiveLogEntry entry)
    {
        if (_ringBuffer.Count >= _maxLogEntries)
        {
            LiveLogEntry evicted = _ringBuffer.Dequeue();
            if (FilteredEntries.Count > 0 && ReferenceEquals(FilteredEntries[0], evicted))
            {
                FilteredEntries.RemoveAt(0);
            }
        }

        _ringBuffer.Enqueue(entry);
        if (MatchesFilters(entry))
        {
            FilteredEntries.Add(entry);
            EntryAppended?.Invoke(this, entry);
        }

        OnPropertyChanged(nameof(TotalLogCount));
        OnPropertyChanged(nameof(LogCountLabel));
        OnPropertyChanged(nameof(HasNoFilteredEntries));
    }

    private void RebuildFilteredEntries()
    {
        FilteredEntries.Clear();
        foreach (LiveLogEntry entry in _ringBuffer)
        {
            if (MatchesFilters(entry))
            {
                FilteredEntries.Add(entry);
            }
        }

        OnPropertyChanged(nameof(LogCountLabel));
        OnPropertyChanged(nameof(HasNoFilteredEntries));
    }

    private bool MatchesFilters(LiveLogEntry entry)
    {
        if (!IsFilterAll)
        {
            bool sevMatch = _severityFilter switch
            {
                "Info" => entry.Severity == LiveLogSeverity.Info,
                "Warn" => entry.Severity == LiveLogSeverity.Warn,
                "Error" => entry.Severity == LiveLogSeverity.Error,
                _ => true,
            };
            if (!sevMatch)
            {
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(_searchQuery))
        {
            string q = _searchQuery.Trim();
            if (!entry.Message.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !entry.Source.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !entry.SeverityLabel.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static LiveLogSeverity ClassifySseSeverity(SseFrame frame)
    {
        string ev = frame.EventType ?? string.Empty;
        string data = frame.Data ?? string.Empty;
        if (ev.Contains("error", StringComparison.OrdinalIgnoreCase)
            || ev.Contains("fail", StringComparison.OrdinalIgnoreCase)
            || data.Contains("\"severity\":\"error\"", StringComparison.OrdinalIgnoreCase)
            || data.Contains("\"level\":\"error\"", StringComparison.OrdinalIgnoreCase))
        {
            return LiveLogSeverity.Error;
        }

        if (ev.Contains("warn", StringComparison.OrdinalIgnoreCase)
            || data.Contains("\"severity\":\"warn", StringComparison.OrdinalIgnoreCase)
            || data.Contains("\"level\":\"warn", StringComparison.OrdinalIgnoreCase))
        {
            return LiveLogSeverity.Warn;
        }

        return LiveLogSeverity.Info;
    }

    private static string BuildRestartWarningSuffix(WorkspaceReloadImpactSummary impact)
    {
        var parts = new List<string>(2);
        if (impact.RequiresClientRestart)
        {
            parts.Add($"{impact.ClientRestartCount} file(s) require Client Restart ({string.Join(", ", impact.ClientRestartFiles.Take(2))})");
        }

        if (impact.RequiresServerRestart)
        {
            parts.Add($"{impact.ServerRestartCount} file(s) require Server Restart ({string.Join(", ", impact.ServerRestartFiles.Take(2))})");
        }

        return string.Join("; ", parts);
    }

    private static string NormalizeSeverityFilter(string? value)
    {
        if (string.Equals(value, "Info", StringComparison.OrdinalIgnoreCase))
        {
            return "Info";
        }

        if (string.Equals(value, "Warn", StringComparison.OrdinalIgnoreCase))
        {
            return "Warn";
        }

        if (string.Equals(value, "Error", StringComparison.OrdinalIgnoreCase))
        {
            return "Error";
        }

        return "All";
    }

    private void ShowToast(string message, bool isWarning = false, bool isError = false)
    {
        IsToastWarning = isWarning;
        IsToastError = isError;
        ToastMessage = message;
    }

    private void OnBridgeConnectionStateChanged(object? sender, EventArgs e)
    {
        RunOnUiThread(NotifyConnectionPropertiesChanged);
    }

    private void NotifyConnectionPropertiesChanged()
    {
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(IsDisconnected));
        OnPropertyChanged(nameof(IsClientConnected));
        OnPropertyChanged(nameof(IsServerConnected));
        OnPropertyChanged(nameof(CanRestartClient));
        OnPropertyChanged(nameof(CanRestartServer));
        OnPropertyChanged(nameof(ClientStatus));
        OnPropertyChanged(nameof(ServerStatus));
        OnPropertyChanged(nameof(ConnectionSummaryLabel));
        OnPropertyChanged(nameof(CanSendGmCommand));
        OnPropertyChanged(nameof(GmCommandHint));
        RaiseCommandStates();
    }

    private void RaiseCommandStates()
    {
        _reconnectCommand.RaiseCanExecuteChanged();
        _hotReloadOverlaysCommand.RaiseCanExecuteChanged();
        _applyAndTestCommand.RaiseCanExecuteChanged();
        _sendGmCommand.RaiseCanExecuteChanged();
        _tailClientEventsCommand.RaiseCanExecuteChanged();
        _tailServerPacketsCommand.RaiseCanExecuteChanged();
        _restartClientCommand.RaiseCanExecuteChanged();
        _restartServerCommand.RaiseCanExecuteChanged();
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

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _bridge.ConnectionStateChanged -= OnBridgeConnectionStateChanged;
        if (_bridge is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}
