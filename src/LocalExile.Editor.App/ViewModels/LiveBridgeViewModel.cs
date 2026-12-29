using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Input;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.LiveMcp;

namespace LocalExile.Editor.App.ViewModels;

/// <summary>
/// Headless-testable ViewModel for the Live Bridge Panel.
/// Connects to LECE <c>OverlayControlServer</c> and <c>GameServer.Gateway</c> <c>LiveEditorRpcServer</c>
/// over loopback HTTP/1.1 + SSE using <see cref="LiveBridgeClient"/>.
/// </summary>
public sealed class LiveBridgeViewModel : ViewModelBase
{
    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
    };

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

    public LiveBridgeViewModel(LiveMcpOptions? liveOptions = null)
    {
        _liveOptions = liveOptions ?? new LiveMcpOptions();
        LiveEndpointConfig? clientEp = SafeResolve(() => LiveEndpointDiscovery.ResolveClientEndpoint(_liveOptions));
        LiveEndpointConfig? serverEp = SafeResolve(() => LiveEndpointDiscovery.ResolveServerEndpoint(_liveOptions));

        _clientUrlText = clientEp?.BaseUri.ToString() ?? string.Empty;
        _clientTokenText = clientEp?.BearerToken ?? string.Empty;
        _serverUrlText = serverEp?.BaseUri.ToString() ?? string.Empty;
        _serverTokenText = serverEp?.BearerToken ?? string.Empty;

        ConnectCommand = new AsyncRelayCommand(() => ConnectAsync());
        DisconnectCommand = new RelayCommand(Disconnect);
        TailClientSseCommand = new AsyncRelayCommand(() => TailClientSseAsync());
        TailServerPacketsCommand = new AsyncRelayCommand(() => TailServerPacketsAsync());
        ClearEventLogCommand = new RelayCommand(() => SseEventLog.Clear());
        PushMemoryFileCommand = new AsyncRelayCommand(() => PushMemoryFileAsync());
        DeleteMemoryFileCommand = new AsyncRelayCommand(() => DeleteMemoryFileAsync());
        HotReloadPathsCommand = new AsyncRelayCommand(() => TriggerHotReloadAsync(scopeAll: false));
        HotReloadAllCommand = new AsyncRelayCommand(() => TriggerHotReloadAsync(scopeAll: true));
    }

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
        (LiveEndpointConfig? clientEp, LiveEndpointConfig? serverEp, StringBuilder sb) = ResolveCurrentEndpoints();
        using var bridge = new LiveBridgeClient(clientEp, serverEp);

        bool anyConnected = false;

        if (clientEp is null)
        {
            if (!ClientStatus.StartsWith("Invalid", StringComparison.Ordinal))
            {
                ClientStatus = "Not Configured";
            }

            sb.AppendLine("LECE Client: not configured.");
        }
        else
        {
            try
            {
                JsonNode? health = await bridge.GetClientJsonAsync("/health", ct);
                ClientStatus = $"Connected ({clientEp.BaseUri.Authority})";
                anyConnected = true;
                sb.AppendLine($"LECE Client ({clientEp.BaseUri}):");
                sb.AppendLine(health?.ToJsonString(PrettyJson) ?? "{}");
            }
            catch (EditorException ex)
            {
                ClientStatus = $"Disconnected ({ex.ErrorCode})";
                sb.AppendLine($"LECE Client ({clientEp.BaseUri}): {ex.Message}");
            }
        }

        sb.AppendLine();

        if (serverEp is null)
        {
            if (!ServerStatus.StartsWith("Invalid", StringComparison.Ordinal))
            {
                ServerStatus = "Not Configured";
            }

            sb.AppendLine("Core Server: not configured.");
        }
        else
        {
            try
            {
                JsonNode? health = await bridge.GetServerJsonAsync("/health", ct);
                ServerStatus = $"Connected ({serverEp.BaseUri.Authority})";
                anyConnected = true;
                sb.AppendLine($"Core Server ({serverEp.BaseUri}):");
                sb.AppendLine(health?.ToJsonString(PrettyJson) ?? "{}");
            }
            catch (EditorException ex)
            {
                ServerStatus = $"Disconnected ({ex.ErrorCode})";
                sb.AppendLine($"Core Server ({serverEp.BaseUri}): {ex.Message}");
            }
        }

        IsConnected = anyConnected;
        LiveDetailsText = sb.ToString().TrimEnd();
        StatusMessage = $"Live Bridge — LECE: {ClientStatus} | Core: {ServerStatus}";
    }

    public void Disconnect()
    {
        IsConnected = false;
        ClientStatus = "Disconnected";
        ServerStatus = "Disconnected";
        StatusMessage = "Disconnected from live endpoints.";
    }

    public async Task TailClientSseAsync(int limit = 25, int timeoutMs = 400, CancellationToken ct = default)
    {
        (LiveEndpointConfig? clientEp, _, _) = ResolveCurrentEndpoints();
        if (clientEp is null)
        {
            StatusMessage = "Configure LECE client endpoint before tailing SSE.";
            return;
        }

        try
        {
            using var bridge = new LiveBridgeClient(clientEp, null);
            string path = string.IsNullOrWhiteSpace(SseTopicsFilter)
                ? "/events/stream"
                : $"/events/stream?topics={Uri.EscapeDataString(SseTopicsFilter.Trim())}";
            IReadOnlyList<SseFrame> frames = await bridge.TailClientSseAsync(path, limit, timeoutMs, ct);
            foreach (SseFrame f in frames)
            {
                SseEventLog.Add($"[LECE #{f.Id ?? "-"}] {f.EventType}: {f.Data}");
            }

            StatusMessage = $"Received {frames.Count} LECE SSE event(s).";
        }
        catch (Exception ex)
        {
            StatusMessage = $"LECE SSE tail failed: {ex.Message}";
        }
    }

    public async Task TailServerPacketsAsync(int limit = 20, int timeoutMs = 400, CancellationToken ct = default)
    {
        (_, LiveEndpointConfig? serverEp, _) = ResolveCurrentEndpoints();
        if (serverEp is null)
        {
            StatusMessage = "Configure Core RPC endpoint before tailing packets.";
            return;
        }

        try
        {
            using var bridge = new LiveBridgeClient(null, serverEp);
            IReadOnlyList<SseFrame> frames = await bridge.TailServerSseAsync("/packets/stream", limit, timeoutMs, ct);
            foreach (SseFrame f in frames)
            {
                SseEventLog.Add($"[CORE {f.EventType}] {f.Data}");
            }

            StatusMessage = $"Received {frames.Count} Core packet event(s).";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Core packet tail failed: {ex.Message}";
        }
    }

    public async Task PushMemoryFileAsync(CancellationToken ct = default)
    {
        (LiveEndpointConfig? clientEp, _, _) = ResolveCurrentEndpoints();
        if (clientEp is null)
        {
            StatusMessage = "Configure LECE client endpoint first.";
            return;
        }

        if (string.IsNullOrWhiteSpace(OverlayVirtualPath))
        {
            StatusMessage = "Enter a virtual path for memory-file overlay.";
            return;
        }

        try
        {
            using var bridge = new LiveBridgeClient(clientEp, null);
            var body = new JsonObject
            {
                ["virtualPath"] = OverlayVirtualPath.Trim(),
                ["contentBase64"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(OverlayContentText ?? string.Empty)),
                ["invalidate"] = true,
                ["clear"] = false,
            };
            JsonNode? resp = await bridge.PutClientJsonAsync("/overlay/memory-file", body, ct);
            string json = resp?.ToJsonString(PrettyJson) ?? "{}";
            LiveDetailsText = json;
            SseEventLog.Add($"[OVERLAY PUSH] {OverlayVirtualPath.Trim()}");
            StatusMessage = $"Pushed memory overlay '{OverlayVirtualPath.Trim()}'.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Push memory file failed: {ex.Message}";
        }
    }

    public async Task DeleteMemoryFileAsync(CancellationToken ct = default)
    {
        (LiveEndpointConfig? clientEp, _, _) = ResolveCurrentEndpoints();
        if (clientEp is null)
        {
            StatusMessage = "Configure LECE client endpoint first.";
            return;
        }

        if (string.IsNullOrWhiteSpace(OverlayVirtualPath))
        {
            StatusMessage = "Enter a virtual path to clear.";
            return;
        }

        try
        {
            using var bridge = new LiveBridgeClient(clientEp, null);
            string vp = OverlayVirtualPath.Trim();
            JsonNode? resp = await bridge.DeleteClientJsonAsync($"/overlay/memory-file?virtualPath={Uri.EscapeDataString(vp)}&invalidate=true", null, ct);
            LiveDetailsText = resp?.ToJsonString(PrettyJson) ?? "{}";
            SseEventLog.Add($"[OVERLAY CLEAR] {vp}");
            StatusMessage = $"Cleared memory overlay '{vp}'.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Clear memory file failed: {ex.Message}";
        }
    }

    public async Task TriggerHotReloadAsync(bool scopeAll, CancellationToken ct = default)
    {
        (LiveEndpointConfig? clientEp, _, _) = ResolveCurrentEndpoints();
        if (clientEp is null)
        {
            StatusMessage = "Configure LECE client endpoint first.";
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

            JsonNode? resp = await bridge.PostClientJsonAsync("/overlay/hot-reload", body, ct);
            LiveDetailsText = resp?.ToJsonString(PrettyJson) ?? "{}";
            SseEventLog.Add($"[HOT-RELOAD] scope={(scopeAll ? "all" : "paths")}");
            StatusMessage = $"Triggered hot-reload (scope={(scopeAll ? "all" : "paths")}).";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Hot-reload failed: {ex.Message}";
        }
    }

    private (LiveEndpointConfig? Client, LiveEndpointConfig? Server, StringBuilder Log) ResolveCurrentEndpoints()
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
        try
        {
            clientEp = LiveEndpointDiscovery.ResolveClientEndpoint(opts);
        }
        catch (EditorException ex)
        {
            ClientStatus = $"Invalid URL ({ex.ErrorCode})";
            sb.AppendLine($"Client URL error: {ex.Message}");
        }

        try
        {
            serverEp = LiveEndpointDiscovery.ResolveServerEndpoint(opts);
        }
        catch (EditorException ex)
        {
            ServerStatus = $"Invalid URL ({ex.ErrorCode})";
            sb.AppendLine($"Server URL error: {ex.Message}");
        }

        return (clientEp, serverEp, sb);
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
