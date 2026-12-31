using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.LiveMcp;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class LiveMcpTests : IDisposable
{
    private readonly string _tempDir;
    private readonly MockLoopbackLiveServer _clientServer;
    private readonly MockLoopbackLiveServer _gatewayServer;

    public LiveMcpTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "le-live-mcp-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _clientServer = new MockLoopbackLiveServer("client-secret-token-0123456789abcdef");
        _gatewayServer = new MockLoopbackLiveServer("server-secret-token-fedcba9876543210");
    }

    public void Dispose()
    {
        _clientServer.Dispose();
        _gatewayServer.Dispose();
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Theory]
    [InlineData("http://127.0.0.1:5000")]
    [InlineData("http://localhost:5000")]
    [InlineData("http://[::1]:5000")]
    [InlineData("https://127.0.0.1:8443")]
    public void ValidateLoopbackUrl_AcceptsLoopbackAddresses(string url)
    {
        Uri validated = LiveEndpointDiscovery.ValidateLoopbackUrl(url);
        Assert.NotNull(validated);
    }

    [Theory]
    [InlineData("http://example.com:5000")]
    [InlineData("http://192.168.1.25:5000")]
    [InlineData("http://10.0.0.1:5000")]
    [InlineData("ftp://127.0.0.1:5000")]
    [InlineData("http://user:pass@127.0.0.1:5000")]
    [InlineData("")]
    public void ValidateLoopbackUrl_RejectsNonLoopbackAndUnsafeUrls(string url)
    {
        EditorException ex = Assert.Throws<EditorException>(() => LiveEndpointDiscovery.ValidateLoopbackUrl(url));
        Assert.Equal(LiveErrorCodes.NonLoopbackUrl, ex.ErrorCode);
    }

    [Fact]
    public void TokenFileDiscovery_FindsLoopbackPortAndBearerToken()
    {
        string clientTokenFile = Path.Combine(_tempDir, $"lece-ctl-{_clientServer.Port}.token");
        string serverDataDir = Path.Combine(_tempDir, "data");
        Directory.CreateDirectory(serverDataDir);
        string serverTokenFile = Path.Combine(serverDataDir, $".le-gateway-rpc-{_gatewayServer.Port}.token");

        File.WriteAllText(clientTokenFile, _clientServer.BearerToken);
        File.WriteAllText(serverTokenFile, _gatewayServer.BearerToken);

        var opts = new LiveMcpOptions(SearchDirectory: _tempDir);
        LiveEndpointConfig? clientEp = LiveEndpointDiscovery.ResolveClientEndpoint(opts);
        LiveEndpointConfig? serverEp = LiveEndpointDiscovery.ResolveServerEndpoint(opts);

        Assert.NotNull(clientEp);
        Assert.Equal($"http://127.0.0.1:{_clientServer.Port}/", clientEp!.BaseUri.ToString());
        Assert.Equal(_clientServer.BearerToken, clientEp.BearerToken);

        Assert.NotNull(serverEp);
        Assert.Equal($"http://127.0.0.1:{_gatewayServer.Port}/", serverEp!.BaseUri.ToString());
        Assert.Equal(_gatewayServer.BearerToken, serverEp.BearerToken);
    }

    [Fact]
    public async Task LiveMcp_WrongBearerToken_ReturnsUnauthorizedError()
    {
        using var bridge = new LiveBridgeClient(
            new LiveEndpointConfig(new Uri(_clientServer.BaseUrl), "wrong-token"),
            new LiveEndpointConfig(new Uri(_gatewayServer.BaseUrl), "wrong-token"));
        var server = new LiveMcpServer(bridge, allowWrites: false);

        JsonObject resp = await CallInProcessAsync(server, "live_client_status", new JsonObject(), expectError: true);
        Assert.False(resp["ok"]!.GetValue<bool>());
        Assert.Equal(LiveErrorCodes.LiveUnauthorized, resp["errorCode"]!.GetValue<string>());
    }

    [Fact]
    public async Task LiveMcp_ReadOnlyMode_AllowsAllReadToolsAndRefusesAllWriteTools()
    {
        using var bridge = new LiveBridgeClient(
            new LiveEndpointConfig(new Uri(_clientServer.BaseUrl), _clientServer.BearerToken),
            new LiveEndpointConfig(new Uri(_gatewayServer.BaseUrl), _gatewayServer.BearerToken));
        var server = new LiveMcpServer(bridge, allowWrites: false);

        // Read-only tools succeed
        JsonObject clientStatus = await CallInProcessAsync(server, "live_client_status", new JsonObject());
        Assert.True(clientStatus["ok"]!.GetValue<bool>());
        Assert.Equal("0.12.0", clientStatus["data"]!["health"]!["sdkVersion"]!.GetValue<string>());

        JsonObject shaderErrors = await CallInProcessAsync(server, "live_client_shader_errors", new JsonObject { ["timeoutMs"] = 500 });
        Assert.True(shaderErrors["ok"]!.GetValue<bool>());
        Assert.Equal(1, shaderErrors["data"]!["count"]!.GetValue<int>());
        Assert.Contains("HLSL", shaderErrors["data"]!["shaderErrors"]![0]!["data"]!["message"]!.GetValue<string>());

        JsonObject eventsTail = await CallInProcessAsync(server, "live_client_events_tail", new JsonObject { ["timeoutMs"] = 500 });
        Assert.True(eventsTail["ok"]!.GetValue<bool>());
        Assert.Equal(2, eventsTail["data"]!["count"]!.GetValue<int>());

        JsonObject serverStatus = await CallInProcessAsync(server, "live_server_status", new JsonObject());
        Assert.True(serverStatus["ok"]!.GetValue<bool>());
        Assert.Equal(4242, serverStatus["data"]!["pid"]!.GetValue<int>());

        JsonObject players = await CallInProcessAsync(server, "live_server_players", new JsonObject());
        Assert.True(players["ok"]!.GetValue<bool>());
        Assert.Equal("ExileHero", players["data"]!["players"]![0]!["name"]!.GetValue<string>());

        JsonObject entities = await CallInProcessAsync(server, "live_server_entities", new JsonObject());
        Assert.True(entities["ok"]!.GetValue<bool>());
        Assert.Equal(2, entities["data"]!["entities"]!.AsArray().Count);

        JsonObject buffs = await CallInProcessAsync(server, "live_server_buffs", new JsonObject { ["entityId"] = "1" });
        Assert.True(buffs["ok"]!.GetValue<bool>());
        Assert.Equal("flask_effect_life", buffs["data"]!["value"]![0]!["row"]!.GetValue<string>());

        JsonObject stats = await CallInProcessAsync(server, "live_server_stats", new JsonObject { ["entityId"] = "1" });
        Assert.True(stats["ok"]!.GetValue<bool>());
        Assert.Equal(100, stats["data"]!["value"]!["areaWritten"]!["maximum_life"]!.GetValue<int>());

        JsonObject packets = await CallInProcessAsync(server, "live_server_packets_tail", new JsonObject { ["timeoutMs"] = 500 });
        Assert.True(packets["ok"]!.GetValue<bool>());
        Assert.Equal("0x001a", packets["data"]!["packets"]![0]!["opcode"]!.GetValue<string>());

        JsonObject dryRunSql = await CallInProcessAsync(server, "live_server_stage_sql_dryrun", new JsonObject { ["sql"] = "UPDATE items SET name='X' WHERE id=1;" });
        Assert.True(dryRunSql["ok"]!.GetValue<bool>());
        Assert.True(dryRunSql["dryRun"]!.GetValue<bool>());
        Assert.True(dryRunSql["data"]!["dryRun"]!.GetValue<bool>());

        // All 11 LECE read/inspect tools succeed in read-only mode
        JsonObject leceState = await CallInProcessAsync(server, "live_lece_state", new JsonObject());
        Assert.True(leceState["ok"]!.GetValue<bool>());
        Assert.Equal("3.29.3d", leceState["data"]!["buildVersion"]!.GetValue<string>());

        JsonObject leceStats = await CallInProcessAsync(server, "live_lece_stats", new JsonObject());
        Assert.True(leceStats["ok"]!.GetValue<bool>());
        Assert.Equal(1, leceStats["data"]!["count"]!.GetValue<int>());

        JsonObject leceEntities = await CallInProcessAsync(server, "live_lece_entities", new JsonObject());
        Assert.True(leceEntities["ok"]!.GetValue<bool>());
        Assert.Equal(2, leceEntities["data"]!["entities"]!.AsArray().Count);

        JsonObject lecePanels = await CallInProcessAsync(server, "live_lece_panels", new JsonObject());
        Assert.True(lecePanels["ok"]!.GetValue<bool>());
        Assert.True(lecePanels["data"]!["inGame"]!.GetValue<bool>());

        JsonObject leceTabs = await CallInProcessAsync(server, "live_lece_tabs", new JsonObject());
        Assert.True(leceTabs["ok"]!.GetValue<bool>());
        Assert.Equal(1, leceTabs["data"]!["count"]!.GetValue<int>());

        JsonObject leceLogs = await CallInProcessAsync(server, "live_lece_logs", new JsonObject { ["limit"] = 25 });
        Assert.True(leceLogs["ok"]!.GetValue<bool>());
        Assert.Equal(25, leceLogs["data"]!["limit"]!.GetValue<int>());

        JsonObject leceResults = await CallInProcessAsync(server, "live_lece_results", new JsonObject());
        Assert.True(leceResults["ok"]!.GetValue<bool>());
        Assert.True(leceResults["data"]!["available"]!.GetValue<bool>());

        JsonObject lecePackets = await CallInProcessAsync(server, "live_lece_packets", new JsonObject());
        Assert.True(lecePackets["ok"]!.GetValue<bool>());
        Assert.Equal(4, lecePackets["data"]!["count"]!.GetValue<int>());

        JsonObject leceDrift = await CallInProcessAsync(server, "live_lece_drift", new JsonObject());
        Assert.True(leceDrift["ok"]!.GetValue<bool>());
        Assert.Equal(0, leceDrift["data"]!["driftCount"]!.GetValue<int>());

        JsonObject leceShot = await CallInProcessAsync(server, "live_lece_screenshot", new JsonObject
        {
            ["includeOverlay"] = false,
            ["timeoutMs"] = 1500,
            ["path"] = "shot.png",
        });
        Assert.True(leceShot["ok"]!.GetValue<bool>());
        Assert.Equal("shot.png", leceShot["data"]!["path"]!.GetValue<string>());

        JsonObject leceWait = await CallInProcessAsync(server, "live_lece_wait", new JsonObject
        {
            ["condition"] = "in_game",
            ["timeoutMs"] = 500,
        });
        Assert.True(leceWait["ok"]!.GetValue<bool>());
        Assert.True(leceWait["data"]!["matched"]!.GetValue<bool>());

        // All 13 mutating tools refused with ERR_READ_ONLY_MODE BEFORE sending HTTP requests
        int clientReqsBefore = _clientServer.Requests.Count;
        int gatewayReqsBefore = _gatewayServer.Requests.Count;

        foreach ((string toolName, JsonObject args) in new (string, JsonObject)[]
        {
            ("live_client_memory_file_put", new JsonObject { ["virtualPath"] = "Art/test.mat", ["text"] = "{}" }),
            ("live_client_memory_file_delete", new JsonObject { ["virtualPath"] = "Art/test.mat" }),
            ("live_client_hot_reload", new JsonObject { ["scope"] = "all" }),
            ("live_lece_cmd", new JsonObject { ["command"] = "/oos" }),
            ("live_lece_overlay", new JsonObject { ["visible"] = true }),
            ("live_lece_input", new JsonObject { ["kind"] = "keypress", ["code"] = 65 }),
            ("live_lece_window", new JsonObject { ["mode"] = "focus" }),
            ("live_lece_action", new JsonObject { ["name"] = "run_probe" }),
            ("live_server_cmd", new JsonObject { ["command"] = "/reload" }),
            ("live_server_stage_sql_apply", new JsonObject { ["sql"] = "UPDATE items SET name='Y';" }),
            ("live_server_reload_world", new JsonObject()),
            ("live_server_reload_mods", new JsonObject()),
            ("live_server_reload_modules", new JsonObject()),
        })
        {
            JsonObject refused = await CallInProcessAsync(server, toolName, args, expectError: true);
            Assert.False(refused["ok"]!.GetValue<bool>());
            Assert.Equal(EditorErrorCodes.ReadOnlyMode, refused["errorCode"]!.GetValue<string>());
        }

        Assert.Equal(clientReqsBefore, _clientServer.Requests.Count);
        Assert.Equal(gatewayReqsBefore, _gatewayServer.Requests.Count);
    }

    [Fact]
    public async Task LiveMcp_AllowWrites_ExecutesAllMutatingToolsEndToEnd()
    {
        using var bridge = new LiveBridgeClient(
            new LiveEndpointConfig(new Uri(_clientServer.BaseUrl), _clientServer.BearerToken),
            new LiveEndpointConfig(new Uri(_gatewayServer.BaseUrl), _gatewayServer.BearerToken));
        var server = new LiveMcpServer(bridge, allowWrites: true);

        JsonObject put = await CallInProcessAsync(server, "live_client_memory_file_put", new JsonObject
        {
            ["virtualPath"] = "Art/Materials/test.mat",
            ["contentBase64"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"roughness\":0.5}")),
            ["invalidate"] = true,
        });
        Assert.True(put["ok"]!.GetValue<bool>());
        Assert.Equal("Art/Materials/test.mat", put["data"]!["virtualPath"]!.GetValue<string>());
        Assert.True(_clientServer.MemoryFiles.ContainsKey("Art/Materials/test.mat"));

        JsonObject reload = await CallInProcessAsync(server, "live_client_hot_reload", new JsonObject
        {
            ["scope"] = "paths",
            ["paths"] = new JsonArray("Art/Materials/test.mat"),
        });
        Assert.True(reload["ok"]!.GetValue<bool>());
        Assert.Equal("paths", reload["data"]!["scope"]!.GetValue<string>());

        JsonObject del = await CallInProcessAsync(server, "live_client_memory_file_delete", new JsonObject
        {
            ["virtualPath"] = "Art/Materials/test.mat",
            ["invalidate"] = true,
        });
        Assert.True(del["ok"]!.GetValue<bool>());
        Assert.True(del["data"]!["cleared"]!.GetValue<bool>());
        Assert.False(_clientServer.MemoryFiles.ContainsKey("Art/Materials/test.mat"));

        JsonObject cmd = await CallInProcessAsync(server, "live_server_cmd", new JsonObject
        {
            ["command"] = "/reload",
            ["player"] = "ExileHero",
        });
        Assert.True(cmd["ok"]!.GetValue<bool>());
        Assert.Contains("Executed: /reload", cmd["data"]!["lines"]![0]!.GetValue<string>());

        JsonObject applySql = await CallInProcessAsync(server, "live_server_stage_sql_apply", new JsonObject
        {
            ["sql"] = "UPDATE items SET name='Mirror' WHERE id=1;",
            ["reload"] = true,
        });
        Assert.True(applySql["ok"]!.GetValue<bool>());
        Assert.False(applySql["data"]!["dryRun"]!.GetValue<bool>());
        Assert.True(applySql["data"]!["reloaded"]!.GetValue<bool>());

        // New LECE write-gated control tools
        JsonObject leceCmd = await CallInProcessAsync(server, "live_lece_cmd", new JsonObject { ["command"] = "/oos" });
        Assert.True(leceCmd["ok"]!.GetValue<bool>());
        Assert.Contains("Executed: /oos", leceCmd["data"]!["lines"]![0]!.GetValue<string>());

        JsonObject leceOverlay = await CallInProcessAsync(server, "live_lece_overlay", new JsonObject
        {
            ["visible"] = true,
            ["scale"] = 1.25,
            ["page"] = "logs",
        });
        Assert.True(leceOverlay["ok"]!.GetValue<bool>());
        Assert.True(leceOverlay["data"]!["visible"]!.GetValue<bool>());

        JsonObject leceInput = await CallInProcessAsync(server, "live_lece_input", new JsonObject
        {
            ["kind"] = "mouseclick",
            ["code"] = 1,
            ["x"] = 320,
            ["y"] = 240,
        });
        Assert.True(leceInput["ok"]!.GetValue<bool>());
        Assert.Equal("mouseclick", leceInput["data"]!["kind"]!.GetValue<string>());

        JsonObject leceWindow = await CallInProcessAsync(server, "live_lece_window", new JsonObject
        {
            ["mode"] = "windowed",
            ["width"] = 1280,
            ["height"] = 720,
        });
        Assert.True(leceWindow["ok"]!.GetValue<bool>());
        Assert.Equal("windowed", leceWindow["data"]!["mode"]!.GetValue<string>());

        JsonObject leceAction = await CallInProcessAsync(server, "live_lece_action", new JsonObject
        {
            ["name"] = "run_probe",
            ["payload"] = new JsonObject { ["target"] = "player" },
        });
        Assert.True(leceAction["ok"]!.GetValue<bool>());
        Assert.Equal("run_probe", leceAction["data"]!["action"]!.GetValue<string>());

        // New Core server hot-reload tools
        JsonObject reloadWorld = await CallInProcessAsync(server, "live_server_reload_world", new JsonObject());
        Assert.True(reloadWorld["ok"]!.GetValue<bool>());
        Assert.Equal("world", reloadWorld["data"]!["reloaded"]!.GetValue<string>());

        JsonObject reloadMods = await CallInProcessAsync(server, "live_server_reload_mods", new JsonObject());
        Assert.True(reloadMods["ok"]!.GetValue<bool>());
        Assert.Equal("mods", reloadMods["data"]!["reloaded"]!.GetValue<string>());

        JsonObject reloadModules = await CallInProcessAsync(server, "live_server_reload_modules", new JsonObject());
        Assert.True(reloadModules["ok"]!.GetValue<bool>());
        Assert.Equal("modules", reloadModules["data"]!["reloaded"]!.GetValue<string>());
    }

    [Fact]
    public async Task LiveMcp_NewLeceTools_ValidateArgumentsBeforeDispatch()
    {
        using var bridge = new LiveBridgeClient(
            new LiveEndpointConfig(new Uri(_clientServer.BaseUrl), _clientServer.BearerToken),
            new LiveEndpointConfig(new Uri(_gatewayServer.BaseUrl), _gatewayServer.BearerToken));
        var server = new LiveMcpServer(bridge, allowWrites: true);

        int reqsBefore = _clientServer.Requests.Count;

        JsonObject badAction = await CallInProcessAsync(server, "live_lece_action", new JsonObject { ["name"] = "../state" }, expectError: true);
        Assert.Equal(EditorErrorCodes.InvalidArgument, badAction["errorCode"]!.GetValue<string>());

        JsonObject badLimit = await CallInProcessAsync(server, "live_lece_logs", new JsonObject { ["limit"] = 0 }, expectError: true);
        Assert.Equal(EditorErrorCodes.InvalidArgument, badLimit["errorCode"]!.GetValue<string>());

        JsonObject badCode = await CallInProcessAsync(server, "live_lece_input", new JsonObject { ["kind"] = "keydown", ["code"] = -1 }, expectError: true);
        Assert.Equal(EditorErrorCodes.InvalidArgument, badCode["errorCode"]!.GetValue<string>());

        JsonObject badPayload = await CallInProcessAsync(server, "live_lece_action", new JsonObject { ["name"] = "ok_name", ["payload"] = "not-an-object" }, expectError: true);
        Assert.Equal(EditorErrorCodes.InvalidArgument, badPayload["errorCode"]!.GetValue<string>());

        Assert.Equal(reqsBefore, _clientServer.Requests.Count);
    }

    [Fact]
    public async Task SpawnedLiveMcpProcess_StdioJsonRpc_InitializeListAndCall()
    {
        string liveMcpDll = Path.Combine(AppContext.BaseDirectory, "le-live-mcp.dll");
        Assert.True(File.Exists(liveMcpDll), $"Expected le-live-mcp.dll at '{liveMcpDll}'.");

        string clientTokenFile = Path.Combine(_tempDir, $"lece-ctl-{_clientServer.Port}.token");
        string serverTokenFile = Path.Combine(_tempDir, $".le-gateway-rpc-{_gatewayServer.Port}.token");
        File.WriteAllText(clientTokenFile, _clientServer.BearerToken);
        File.WriteAllText(serverTokenFile, _gatewayServer.BearerToken);

        var psi = new ProcessStartInfo(
            "dotnet",
            $"\"{liveMcpDll}\" --client-token-file \"{clientTokenFile}\" --server-token-file \"{serverTokenFile}\" --read-only")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
        };

        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to spawn le-live-mcp.");
        try
        {
            // 1. initialize
            JsonObject initResp = await SendStdioAsync(proc, 1, "initialize", new JsonObject
            {
                ["protocolVersion"] = "2024-11-05",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "xunit-live-client", ["version"] = "1.0" },
            });
            Assert.Equal("le-live-mcp", initResp["result"]!["serverInfo"]!["name"]!.GetValue<string>());

            // 2. notifications/initialized
            await proc.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized","params":{}}""");
            await proc.StandardInput.FlushAsync();

            // 3. tools/list -> all 34 tools exposed
            JsonObject listResp = await SendStdioAsync(proc, 2, "tools/list", new JsonObject());
            var toolNames = listResp["result"]!["tools"]!.AsArray()
                .Select(t => t!["name"]!.GetValue<string>())
                .ToHashSet(StringComparer.Ordinal);

            string[] expectedTools =
            [
                "live_client_status", "live_client_shader_errors", "live_client_events_tail",
                "live_server_status", "live_server_players", "live_server_entities",
                "live_server_buffs", "live_server_stats", "live_server_packets_tail",
                "live_server_stage_sql_dryrun",
                "live_lece_state", "live_lece_stats", "live_lece_entities", "live_lece_panels",
                "live_lece_tabs", "live_lece_logs", "live_lece_results", "live_lece_packets",
                "live_lece_drift", "live_lece_screenshot", "live_lece_wait",
                "live_client_memory_file_put", "live_client_memory_file_delete",
                "live_client_hot_reload", "live_lece_cmd", "live_lece_overlay",
                "live_lece_input", "live_lece_window", "live_lece_action",
                "live_server_cmd", "live_server_stage_sql_apply",
                "live_server_reload_world", "live_server_reload_mods", "live_server_reload_modules",
            ];
            Assert.Equal(34, toolNames.Count);
            foreach (string expected in expectedTools)
            {
                Assert.Contains(expected, toolNames);
            }

            // 4. tools/call read-only tool
            JsonObject statusResp = await SendStdioAsync(proc, 3, "tools/call", new JsonObject
            {
                ["name"] = "live_server_status",
                ["arguments"] = new JsonObject(),
            });
            Assert.False(statusResp["result"]!["isError"]!.GetValue<bool>());
            JsonObject statusPayload = JsonNode.Parse(statusResp["result"]!["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
            Assert.True(statusPayload["ok"]!.GetValue<bool>());
            Assert.Equal(4242, statusPayload["data"]!["pid"]!.GetValue<int>());

            // 5. tools/call write tool refused in --read-only mode
            JsonObject refusedResp = await SendStdioAsync(proc, 4, "tools/call", new JsonObject
            {
                ["name"] = "live_server_cmd",
                ["arguments"] = new JsonObject { ["command"] = "/reload" },
            });
            Assert.True(refusedResp["result"]!["isError"]!.GetValue<bool>());
            JsonObject refusedPayload = JsonNode.Parse(refusedResp["result"]!["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
            Assert.Equal(EditorErrorCodes.ReadOnlyMode, refusedPayload["errorCode"]!.GetValue<string>());
        }
        finally
        {
            try
            {
                proc.StandardInput.Close();
                if (!proc.WaitForExit(3000))
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch { /* ignore */ }
        }
    }

    private static async Task<JsonObject> SendStdioAsync(Process proc, int id, string method, JsonObject @params)
    {
        var req = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = @params,
        };
        await proc.StandardInput.WriteLineAsync(req.ToJsonString());
        await proc.StandardInput.FlushAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        string? line = await proc.StandardOutput.ReadLineAsync(cts.Token);
        Assert.False(string.IsNullOrWhiteSpace(line), $"No stdout line from le-live-mcp for '{method}'.");
        return JsonNode.Parse(line!)!.AsObject();
    }

    private static async Task<JsonObject> CallInProcessAsync(LiveMcpServer server, string toolName, JsonObject args, bool expectError = false)
    {
        var req = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = toolName,
                ["arguments"] = args,
            },
        };
        string? raw = await server.HandleLineAsync(req.ToJsonString());
        Assert.NotNull(raw);
        JsonObject resp = JsonNode.Parse(raw!)!.AsObject();
        JsonObject result = resp["result"]!.AsObject();
        Assert.Equal(expectError, result["isError"]!.GetValue<bool>());
        return JsonNode.Parse(result["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
    }
}

/// <summary>
/// Minimal in-process loopback HTTP/1.1 + SSE mock server implementing both LECE <c>OverlayControlServer</c>
/// and <c>GameServer.Gateway</c> <c>LiveEditorRpcServer</c> wire contracts for integration tests.
/// </summary>
internal sealed class MockLoopbackLiveServer : IDisposable
{
    public sealed record RecordedRequest(string Method, string RawPath, string Body);

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;

    public int Port { get; }
    public string BaseUrl => $"http://127.0.0.1:{Port}";
    public string BearerToken { get; }
    public ConcurrentQueue<RecordedRequest> Requests { get; } = new();
    public ConcurrentDictionary<string, byte[]> MemoryFiles { get; } = new(StringComparer.OrdinalIgnoreCase);

    public MockLoopbackLiveServer(string bearerToken)
    {
        BearerToken = bearerToken;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client));
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                break;
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        await using (NetworkStream stream = client.GetStream())
        {
            try
            {
                byte[] buf = new byte[64 * 1024];
                int total = 0;
                int headerEnd = -1;
                while (total < buf.Length)
                {
                    int n = await stream.ReadAsync(buf.AsMemory(total, buf.Length - total), _cts.Token).ConfigureAwait(false);
                    if (n <= 0) return;
                    total += n;
                    headerEnd = FindHeaderEnd(buf.AsSpan(0, total));
                    if (headerEnd >= 0) break;
                }

                if (headerEnd < 0) return;

                string headText = Encoding.ASCII.GetString(buf, 0, headerEnd);
                string[] lines = headText.Split("\r\n");
                string[] reqParts = lines[0].Split(' ');
                string method = reqParts[0];
                string rawPath = reqParts[1];

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 1; i < lines.Length; i++)
                {
                    int colon = lines[i].IndexOf(':');
                    if (colon > 0)
                    {
                        headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
                    }
                }

                int contentLen = headers.TryGetValue("content-length", out string? cl)
                    && int.TryParse(cl, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedCl)
                    ? parsedCl
                    : 0;

                byte[] bodyBuf = new byte[contentLen];
                int bodyStart = headerEnd + 4;
                int copied = Math.Min(total - bodyStart, contentLen);
                if (copied > 0) Buffer.BlockCopy(buf, bodyStart, bodyBuf, 0, copied);
                while (copied < contentLen)
                {
                    int n = await stream.ReadAsync(bodyBuf.AsMemory(copied, contentLen - copied), _cts.Token).ConfigureAwait(false);
                    if (n <= 0) break;
                    copied += n;
                }

                string body = Encoding.UTF8.GetString(bodyBuf, 0, copied);

                if (!headers.TryGetValue("authorization", out string? auth) ||
                    !string.Equals(auth, $"Bearer {BearerToken}", StringComparison.Ordinal))
                {
                    await WriteJsonAsync(stream, 401, "Unauthorized", """{"error":"unauthorized"}""").ConfigureAwait(false);
                    return;
                }

                Requests.Enqueue(new RecordedRequest(method, rawPath, body));

                int qIdx = rawPath.IndexOf('?');
                string path = qIdx >= 0 ? rawPath[..qIdx] : rawPath;
                string query = qIdx >= 0 ? rawPath[(qIdx + 1)..] : string.Empty;

                if (method == "GET" && path == "/events/stream")
                {
                    bool shaderOnly = query.Contains("topics=shader", StringComparison.OrdinalIgnoreCase);
                    var sb = new StringBuilder();
                    sb.Append(": connected\n\n");
                    sb.Append("id: 1\nevent: shader_error\ndata: {\"severity\":\"error\",\"message\":\"HLSL undeclared identifier 'foo'\",\"frame\":120}\n\n");
                    if (!shaderOnly)
                    {
                        sb.Append("id: 2\nevent: reload_done\ndata: {\"ok\":true,\"scope\":\"all\",\"reloadedCount\":1}\n\n");
                    }

                    await WriteSseAsync(stream, sb.ToString()).ConfigureAwait(false);
                    return;
                }

                if (method == "GET" && path == "/packets/stream")
                {
                    string sse = ": connected\n\nevent: packet\ndata: {\"dir\":\"S2C\",\"opcode\":\"0x001a\",\"len\":12,\"tsMs\":1000,\"hex\":\"AABB\"}\n\n";
                    await WriteSseAsync(stream, sse).ConfigureAwait(false);
                    return;
                }

                (int status, string reason, string json) = DispatchJson(method, path, query, body);
                await WriteJsonAsync(stream, status, reason, json).ConfigureAwait(false);
            }
            catch
            {
                // Ignore client disconnect during teardown.
            }
        }
    }

    private (int Status, string Reason, string Json) DispatchJson(string method, string path, string query, string body)
    {
        if (method == "GET")
        {
            return path switch
            {
                "/health" => (200, "OK", """{"ok":true,"pid":4242,"sdkVersion":"0.12.0","version":"1.0.0","mutationsEnabled":true}"""),
                "/state" => (200, "OK", """{"buildVersion":"3.29.3d","frameCount":120}"""),
                "/stats" => (200, "OK", """{"count":1,"stats":[{"id":1,"value":100}]}"""),
                "/panels" => (200, "OK", """{"screen":"InGame","inGame":true,"activePanels":"Inventory","overlayVisible":true}"""),
                "/tabs" => (200, "OK", """{"count":1,"tabs":[{"id":"console","label":"Console","group":"Core","order":0,"ownerModId":""}]}"""),
                "/logs" => (200, "OK", JsonSerializer.Serialize(new { count = 1, limit = int.TryParse(GetQueryParam(query, "limit"), out int lim) ? lim : 200, logs = new[] { new { seq = 1, source = "ctl", level = "INFO", message = "ready" } } })),
                "/results" => (200, "OK", """{"available":true,"results":[]}"""),
                "/packets" => (200, "OK", """{"available":true,"count":4,"packets":[]}"""),
                "/drift" => (200, "OK", """{"available":true,"driftCount":0}"""),
                "/areas" => (200, "OK", """{"areas":[{"worldAreaId":"1_1_town","seed":123,"players":[{"id":1,"name":"ExileHero","hp":100,"maxHp":100}]}]}"""),
                "/entities" => (200, "OK", """{"area":"1_1_town","seed":123,"entities":[{"id":1,"metadataPath":"Player/ExileHero","isPlayer":true},{"id":99,"metadataPath":"Metadata/Monsters/Zombie","isMonster":true}]}"""),
                "/entities/1" => (200, "OK", """{"id":1,"metadataPath":"Player/ExileHero","stats":{"areaWritten":{"maximum_life":100}},"buffs":[{"instance":1,"row":"flask_effect_life","stacks":1}]}"""),
                _ => (404, "Not Found", """{"error":"not_found"}"""),
            };
        }

        if (method is "POST" or "PUT")
        {
            JsonObject doc = string.IsNullOrWhiteSpace(body) ? new JsonObject() : JsonNode.Parse(body)!.AsObject();
            if (path.StartsWith("/action/", StringComparison.Ordinal) && path.Length > 8)
            {
                string actionName = Uri.UnescapeDataString(path[8..]);
                return (200, "OK", JsonSerializer.Serialize(new { ok = true, action = actionName, receivedKeys = doc.Select(static kv => kv.Key).ToArray() }));
            }

            switch (path)
            {
                case "/overlay/memory-file":
                {
                    string vp = doc["virtualPath"]!.GetValue<string>();
                    byte[] bytes = Convert.FromBase64String(doc["contentBase64"]!.GetValue<string>());
                    MemoryFiles[vp] = bytes;
                    return (200, "OK", JsonSerializer.Serialize(new { ok = true, virtualPath = vp, bytes = bytes.Length, invalidated = true }));
                }
                case "/overlay/hot-reload":
                {
                    string scope = doc["scope"]?.GetValue<string>() ?? "all";
                    int count = doc["paths"] is JsonArray arr ? arr.Count : 1;
                    return (200, "OK", JsonSerializer.Serialize(new { ok = true, scope, reloadedCount = count, shaderErrors = Array.Empty<object>() }));
                }
                case "/world-db/stage-sql":
                {
                    string sql = doc["sql"]!.GetValue<string>();
                    bool dryRun = doc["dryRun"]?.GetValue<bool>() ?? true;
                    bool reload = doc["reload"]?.GetValue<bool>() ?? false;
                    return (200, "OK", JsonSerializer.Serialize(new { ok = true, dryRun, reloaded = !dryRun && reload, sqlLength = sql.Length }));
                }
                case "/cmd":
                {
                    string command = doc["command"]!.GetValue<string>();
                    return (200, "OK", JsonSerializer.Serialize(new { ok = true, handled = true, lines = new[] { $"Executed: {command}" } }));
                }
                case "/screenshot":
                {
                    string? outPath = doc["path"]?.GetValue<string>();
                    return outPath is not null
                        ? (200, "OK", JsonSerializer.Serialize(new { ok = true, path = outPath, bytes = 64 }))
                        : (200, "OK", JsonSerializer.Serialize(new { ok = true, bytes = 4, pngBase64 = Convert.ToBase64String(new byte[] { 137, 80, 78, 71 }) }));
                }
                case "/wait":
                {
                    string cond = doc["condition"]?.GetValue<string>() ?? string.Empty;
                    return (200, "OK", JsonSerializer.Serialize(new { ok = true, matched = true, condition = cond }));
                }
                case "/overlay":
                {
                    bool visible = doc["visible"]?.GetValue<bool>() ?? true;
                    return (200, "OK", JsonSerializer.Serialize(new { ok = true, visible }));
                }
                case "/input":
                {
                    string kind = doc["kind"]?.GetValue<string>() ?? string.Empty;
                    return (200, "OK", JsonSerializer.Serialize(new { ok = true, kind }));
                }
                case "/window":
                {
                    string mode = doc["mode"]?.GetValue<string>() ?? string.Empty;
                    return (200, "OK", JsonSerializer.Serialize(new { ok = true, mode }));
                }
                case "/world/reload":
                    return (200, "OK", """{"ok":true,"reloaded":"world"}""");
                case "/mods/reload":
                    return (200, "OK", """{"ok":true,"reloaded":"mods"}""");
                case "/modules/reload":
                    return (200, "OK", """{"ok":true,"reloaded":"modules"}""");
            }
        }

        if (method == "DELETE" && path == "/overlay/memory-file")
        {
            string vp = GetQueryParam(query, "virtualPath") ?? string.Empty;
            bool existed = MemoryFiles.TryRemove(vp, out _);
            return (200, "OK", JsonSerializer.Serialize(new { ok = true, virtualPath = vp, cleared = true, existed, invalidated = true }));
        }

        return (404, "Not Found", """{"error":"not_found"}""");
    }

    private static string? GetQueryParam(string query, string key)
    {
        foreach (string part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq > 0 && string.Equals(part[..eq], key, StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(part[(eq + 1)..]);
            }
        }

        return null;
    }

    private static async Task WriteJsonAsync(NetworkStream stream, int status, string reason, string json)
    {
        byte[] payload = Encoding.UTF8.GetBytes(json);
        string head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head)).ConfigureAwait(false);
        await stream.WriteAsync(payload).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
    }

    private static async Task WriteSseAsync(NetworkStream stream, string sseBody)
    {
        byte[] payload = Encoding.UTF8.GetBytes(sseBody);
        string head = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream; charset=utf-8\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head)).ConfigureAwait(false);
        await stream.WriteAsync(payload).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
    }

    private static int FindHeaderEnd(ReadOnlySpan<byte> span)
    {
        for (int i = 0; i <= span.Length - 4; i++)
        {
            if (span[i] == '\r' && span[i + 1] == '\n' && span[i + 2] == '\r' && span[i + 3] == '\n')
                return i;
        }

        return -1;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { /* ignore */ }
        try { _acceptLoop.Wait(TimeSpan.FromMilliseconds(500)); } catch { /* ignore */ }
        _cts.Dispose();
    }
}
