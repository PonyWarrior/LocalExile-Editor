using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Input;
using Avalonia;
using Avalonia.Threading;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.LiveMcp;

namespace LocalExile.Editor.App.ViewModels;

/// <summary>
/// Headless-testable ViewModel for the Live Bridge Panel.
/// Connects to LECE <c>OverlayControlServer</c> and <c>GameServer.Gateway</c> <c>LiveEditorRpcServer</c>
/// over loopback HTTP/1.1 + SSE using <see cref="LiveBridgeClient"/>.
/// </summary>
public sealed class LiveBridgeViewModel : ViewModelBase, IDisposable
{
    public const int MaxEventLogEntries = 500;

    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
    };

    private readonly object _ctsLock = new();
    private CancellationTokenSource _sessionCts = new();
    private long _sessionGeneration;
    private bool _disposed;

    private LiveMcpOptions _liveOptions;
    private string _clientUrlText;
    private string _clientTokenText;
    private string _serverUrlText;
    private string _serverTokenText;
    private bool _isConnected;
    private string _clientStatus = "Disconnected";
    private string _serverStatus = "Disconnected";
    private string _sseTopicsFilter = "shader,reload";
    private string _overlayVirtualPath = "Art/Materials/live_override.mat";
    private string _overlayContentText = "{\n  \"version\": 1\n}";
    private string _hotReloadPathsText = "Art/Materials/live_override.mat";
    private string _liveDetailsText = "Configure loopback LECE and Gateway URLs, then click Connect.";
    private string _statusMessage = "Disconnected";

    public LiveBridgeViewModel(LiveMcpOptions? liveOptions = null, bool allowWrites = false)
    {
        AllowWrites = allowWrites;
        _liveOptions = liveOptions ?? new LiveMcpOptions();
        LiveEndpointConfig? clientEp = SafeResolve(() => LiveEndpointDiscovery.ResolveClientEndpoint(_liveOptions));
        LiveEndpointConfig? serverEp = SafeResolve(() => LiveEndpointDiscovery.ResolveServerEndpoint(_liveOptions));

        _clientUrlText = clientEp?.BaseUri.ToString() ?? string.Empty;
        _clientTokenText = clientEp?.BearerToken ?? string.Empty;
        _serverUrlText = serverEp?.BaseUri.ToString() ?? string.Empty;
        _serverTokenText = serverEp?.BearerToken ?? string.Empty;

        Action<Exception> reportError = ex => RunOnUiThread(() => StatusMessage = $"Live bridge error: {ex.Message}");

        ConnectCommand = new AsyncRelayCommand(() => ConnectAsync(), onError: reportError);
        DisconnectCommand = new RelayCommand(Disconnect);
        TailClientSseCommand = new AsyncRelayCommand(() => TailClientSseAsync(), onError: reportError);
        TailServerPacketsCommand = new AsyncRelayCommand(() => TailServerPacketsAsync(), onError: reportError);
        ClearEventLogCommand = new RelayCommand(() => RunOnUiThread(() => SseEventLog.Clear()));
        PushMemoryFileCommand = new AsyncRelayCommand(() => PushMemoryFileAsync(), () => AllowWrites, reportError);
        DeleteMemoryFileCommand = new AsyncRelayCommand(() => DeleteMemoryFileAsync(), () => AllowWrites, reportError);
        HotReloadPathsCommand = new AsyncRelayCommand(() => TriggerHotReloadAsync(scopeAll: false), () => AllowWrites, reportError);
        HotReloadAllCommand = new AsyncRelayCommand(() => TriggerHotReloadAsync(scopeAll: true), () => AllowWrites, reportError);
    }

    public bool AllowWrites { get; }

    public ObservableCollection<string> SseEventLog { get; } = [];

    public string ClientUrlText { get => _clientUrlText; set => SetField(ref _clientUrlText, value); }
    public string ClientTokenText { get => _clientTokenText; set => SetField(ref _clientTokenText, value); }
    public string ServerUrlText { get => _serverUrlText; set => SetField(ref _serverUrlText, value); }
    public string ServerTokenText { get => _serverTokenText; set => SetField(ref _serverTokenText, value); }
    public bool IsConnected { get => _isConnected; private set => SetField(ref _isConnected, value); }
    public string ClientStatus { get => _clientStatus; private set => SetField(ref _clientStatus, value); }
    public string ServerStatus { get => _serverStatus; private set => SetField(ref _serverStatus, value); }
    public string SseTopicsFilter { get => _sseTopicsFilter; set => SetField(ref _sseTopicsFilter, value); }
    public string OverlayVirtualPath { get => _overlayVirtualPath; set => SetField(ref _overlayVirtualPath, value); }
    public string OverlayContentText { get => _overlayContentText; set => SetField(ref _overlayContentText, value); }
    public string HotReloadPathsText { get => _hotReloadPathsText; set => SetField(ref _hotReloadPathsText, value); }
    public string LiveDetailsText { get => _liveDetailsText; private set => SetField(ref _liveDetailsText, value); }
    public string StatusMessage { get => _statusMessage; private set => SetField(ref _statusMessage, value); }

    public ICommand ConnectCommand { get; }
    public ICommand DisconnectCommand { get; }
    public ICommand TailClientSseCommand { get; }
    public ICommand TailServerPacketsCommand { get; }
    public ICommand ClearEventLogCommand { get; }
    public ICommand PushMemoryFileCommand { get; }
    public ICommand DeleteMemoryFileCommand { get; }
    public ICommand HotReloadPathsCommand { get; }
    public ICommand HotReloadAllCommand { get; }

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

            bool anyConnected = false;
            string nextClientStatus = clientErrStatus ?? "Not Configured";
            string nextServerStatus = serverErrStatus ?? "Not Configured";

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
                    anyConnected = true;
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
                    sb.AppendLine($"LECE Client ({clientEp.BaseUri}): {ex.Message}");
                }
                catch (Exception ex)
                {
                    nextClientStatus = "Error";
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
                    anyConnected = true;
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
                    sb.AppendLine($"Core Server ({serverEp.BaseUri}): {ex.Message}");
                }
                catch (Exception ex)
                {
                    nextServerStatus = "Error";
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

                ClientStatus = nextClientStatus;
                ServerStatus = nextServerStatus;
                IsConnected = anyConnected;
                LiveDetailsText = details;
                StatusMessage = $"Live Bridge — LECE: {nextClientStatus} | Core: {nextServerStatus}";
            });
        }
    }

    public void Disconnect()
    {
        RotateSessionCancellation(recreate: true);
        RunOnUiThread(() =>
        {
            IsConnected = false;
            ClientStatus = "Disconnected";
            ServerStatus = "Disconnected";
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
                JsonNode? resp = await bridge.PutClientJsonAsync("/overlay/memory-file", body, token).ConfigureAwait(false);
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
        if (Application.Current is not null && !Dispatcher.UIThread.CheckAccess())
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
