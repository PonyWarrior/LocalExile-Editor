using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalExile.Editor.Core.Diagnostics;

namespace LocalExile.Editor.LiveMcp;

public sealed record SseFrame(string? Id, string EventType, string Data, JsonNode? DataJson);

/// <summary>
/// Loopback-only HTTP/1.1 + SSE client for LECE <c>OverlayControlServer</c> and
/// <c>GameServer.Gateway</c> <c>LiveEditorRpcServer</c>.
/// </summary>
public sealed class LiveBridgeClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;

    public LiveEndpointConfig? ClientEndpoint { get; }
    public LiveEndpointConfig? ServerEndpoint { get; }

    public LiveBridgeClient(LiveEndpointConfig? clientEndpoint, LiveEndpointConfig? serverEndpoint, HttpClient? httpClient = null)
    {
        if (clientEndpoint is not null)
        {
            _ = LiveEndpointDiscovery.ValidateLoopbackUrl(clientEndpoint.BaseUri.ToString());
        }

        if (serverEndpoint is not null)
        {
            _ = LiveEndpointDiscovery.ValidateLoopbackUrl(serverEndpoint.BaseUri.ToString());
        }

        ClientEndpoint = clientEndpoint;
        ServerEndpoint = serverEndpoint;

        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(5),
            };
            _http = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
            _ownsHttpClient = true;
        }
    }

    public Task<JsonNode?> GetClientJsonAsync(string relativePath, CancellationToken ct = default)
        => SendJsonAsync(RequireEndpoint(ClientEndpoint, "LECE client"), HttpMethod.Get, relativePath, null, ct);

    public Task<JsonNode?> PostClientJsonAsync(string relativePath, JsonObject payload, CancellationToken ct = default)
        => SendJsonAsync(RequireEndpoint(ClientEndpoint, "LECE client"), HttpMethod.Post, relativePath, payload, ct);

    public Task<JsonNode?> DeleteClientJsonAsync(string relativePath, JsonObject? payload = null, CancellationToken ct = default)
        => SendJsonAsync(RequireEndpoint(ClientEndpoint, "LECE client"), HttpMethod.Delete, relativePath, payload, ct);

    public Task<IReadOnlyList<SseFrame>> TailClientSseAsync(string relativePath, int limit, int timeoutMs, CancellationToken ct = default)
        => TailSseAsync(RequireEndpoint(ClientEndpoint, "LECE client"), relativePath, limit, timeoutMs, ct);

    public Task<JsonNode?> GetServerJsonAsync(string relativePath, CancellationToken ct = default)
        => SendJsonAsync(RequireEndpoint(ServerEndpoint, "GameServer.Gateway"), HttpMethod.Get, relativePath, null, ct);

    public Task<JsonNode?> PostServerJsonAsync(string relativePath, JsonObject payload, CancellationToken ct = default)
        => SendJsonAsync(RequireEndpoint(ServerEndpoint, "GameServer.Gateway"), HttpMethod.Post, relativePath, payload, ct);

    public Task<IReadOnlyList<SseFrame>> TailServerSseAsync(string relativePath, int limit, int timeoutMs, CancellationToken ct = default)
        => TailSseAsync(RequireEndpoint(ServerEndpoint, "GameServer.Gateway"), relativePath, limit, timeoutMs, ct);

    private static LiveEndpointConfig RequireEndpoint(LiveEndpointConfig? endpoint, string label)
        => endpoint ?? throw new EditorException(
            LiveErrorCodes.LiveNotConfigured,
            $"{label} endpoint is not configured or discovered. Pass URL/token-file flags or start the live service.");

    private async Task<JsonNode?> SendJsonAsync(
        LiveEndpointConfig endpoint,
        HttpMethod method,
        string relativePath,
        JsonObject? payload,
        CancellationToken ct)
    {
        var uri = new Uri(endpoint.BaseUri, relativePath);
        _ = LiveEndpointDiscovery.ValidateLoopbackUrl(uri.ToString());

        using var req = new HttpRequestMessage(method, uri);
        req.Version = HttpVersion.Version11;
        req.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
        if (!string.IsNullOrEmpty(endpoint.BearerToken))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.BearerToken);
        }

        if (payload is not null)
        {
            req.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new EditorException(LiveErrorCodes.LiveDisconnected, $"Timed out connecting to {uri}.");
        }
        catch (HttpRequestException ex)
        {
            throw new EditorException(LiveErrorCodes.LiveDisconnected, $"Could not reach {uri}: {ex.Message}", inner: ex);
        }

        using (resp)
        {
            string body = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            JsonNode? parsed = TryParseJson(body);

            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw new EditorException(
                    LiveErrorCodes.LiveUnauthorized,
                    $"Unauthorized (401) from {uri}. Verify bearer token or token file.");
            }

            if (!resp.IsSuccessStatusCode)
            {
                string detail = parsed?["error"]?.ToString() ?? body;
                throw new EditorException(
                    LiveErrorCodes.LiveRemoteError,
                    $"Live endpoint {method} {relativePath} returned {(int)resp.StatusCode}: {detail}");
            }

            return parsed ?? JsonValue.Create(body);
        }
    }

    private async Task<IReadOnlyList<SseFrame>> TailSseAsync(
        LiveEndpointConfig endpoint,
        string relativePath,
        int limit,
        int timeoutMs,
        CancellationToken ct)
    {
        var uri = new Uri(endpoint.BaseUri, relativePath);
        _ = LiveEndpointDiscovery.ValidateLoopbackUrl(uri.ToString());

        int maxFrames = Math.Clamp(limit, 1, 500);
        int boundedTimeoutMs = Math.Clamp(timeoutMs, 50, 15_000);

        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Version = HttpVersion.Version11;
        req.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (!string.IsNullOrEmpty(endpoint.BearerToken))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.BearerToken);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(boundedTimeoutMs);

        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new EditorException(LiveErrorCodes.LiveDisconnected, $"Timed out opening SSE stream {uri}.");
        }
        catch (HttpRequestException ex)
        {
            throw new EditorException(LiveErrorCodes.LiveDisconnected, $"Could not reach SSE stream {uri}: {ex.Message}", inner: ex);
        }

        using (resp)
        {
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw new EditorException(
                    LiveErrorCodes.LiveUnauthorized,
                    $"Unauthorized (401) from SSE stream {uri}. Verify bearer token or token file.");
            }

            if (!resp.IsSuccessStatusCode)
            {
                string errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw new EditorException(
                    LiveErrorCodes.LiveRemoteError,
                    $"SSE endpoint {relativePath} returned {(int)resp.StatusCode}: {errBody}");
            }

            var frames = new List<SseFrame>();
            await using Stream stream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            string? curId = null;
            string? curEvent = null;
            var dataLines = new List<string>();

            try
            {
                while (frames.Count < maxFrames && !timeoutCts.IsCancellationRequested)
                {
                    string? line = await reader.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false);
                    if (line is null)
                    {
                        break;
                    }

                    if (line.Length == 0)
                    {
                        if (dataLines.Count > 0)
                        {
                            string data = string.Join('\n', dataLines);
                            frames.Add(new SseFrame(curId, curEvent ?? "message", data, TryParseJson(data)));
                            curId = null;
                            curEvent = null;
                            dataLines.Clear();
                        }

                        continue;
                    }

                    if (line.StartsWith(':'))
                    {
                        continue;
                    }

                    if (line.StartsWith("id:", StringComparison.Ordinal))
                    {
                        curId = line[3..].Trim();
                    }
                    else if (line.StartsWith("event:", StringComparison.Ordinal))
                    {
                        curEvent = line[6..].Trim();
                    }
                    else if (line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        string value = line[5..];
                        if (value.StartsWith(' '))
                        {
                            value = value[1..];
                        }

                        dataLines.Add(value);
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Bounded tail window elapsed; return frames collected so far.
            }
            catch (IOException) when (timeoutCts.IsCancellationRequested)
            {
                // Stream aborted on tail timeout.
            }

            if (dataLines.Count > 0 && frames.Count < maxFrames)
            {
                string data = string.Join('\n', dataLines);
                frames.Add(new SseFrame(curId, curEvent ?? "message", data, TryParseJson(data)));
            }

            return frames;
        }
    }

    private static JsonNode? TryParseJson(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(raw);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _http.Dispose();
        }
    }
}
