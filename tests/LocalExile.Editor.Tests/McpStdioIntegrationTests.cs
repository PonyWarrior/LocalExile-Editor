using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Editor.Core.Diagnostics;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalExile.Editor.Tests;

/// <summary>
/// Real end-to-end stdio JSON-RPC 2.0 MCP protocol integration tests spawning the actual <c>le-editor-mcp</c> process.
/// </summary>
public sealed class McpStdioIntegrationTests : IDisposable
{
    private readonly string _workspaceDir;
    private readonly string _mcpDllPath;

    public McpStdioIntegrationTests()
    {
        _workspaceDir = Path.Combine(Path.GetTempPath(), "le-editor-mcp-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workspaceDir);

        string baseDir = AppContext.BaseDirectory;
        _mcpDllPath = Path.Combine(baseDir, "le-editor-mcp.dll");
        Assert.True(File.Exists(_mcpDllPath), $"Expected le-editor-mcp.dll at '{_mcpDllPath}'.");

        SeedWorkspaceFixtures(_workspaceDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_workspaceDir))
        {
            try { Directory.Delete(_workspaceDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task StdioMcp_FullProtocolLifecycle_AllFamiliesUndoRedoAndPathTraversal()
    {
        byte[] originalPsg = File.ReadAllBytes(Path.Combine(_workspaceDir, "tree.psg"));

        using var client = McpProcessClient.Start(_mcpDllPath, _workspaceDir, allowWrites: true);

        // 1. initialize
        JsonObject init = await client.RequestAsync(1, "initialize", new JsonObject
        {
            ["protocolVersion"] = "2024-11-05",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "xunit-mcp-client", ["version"] = "1.0" },
        });
        Assert.Equal("le-editor-mcp", init["result"]!["serverInfo"]!["name"]!.GetValue<string>());

        // 2. notifications/initialized (no response expected)
        await client.NotifyAsync("notifications/initialized", new JsonObject());

        // 3. tools/list -> all 19 tools exposed
        JsonObject listResp = await client.RequestAsync(2, "tools/list", new JsonObject());
        JsonArray tools = listResp["result"]!["tools"]!.AsArray();
        var toolNames = tools.Select(t => t!["name"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        string[] expectedTools =
        [
            "workspace_list", "workspace_search", "asset_read", "asset_validate", "asset_diff",
            "asset_patch", "asset_undo", "asset_redo", "psg_inspect", "psg_edit",
            "obj_inspect", "obj_edit", "ui_inspect", "ui_edit", "terrain_inspect",
            "terrain_edit", "sqlite_schema", "sqlite_query", "dat_inspect",
        ];
        foreach (string name in expectedTools)
        {
            Assert.Contains(name, toolNames);
        }

        // 4. resources/list & resources/read
        JsonObject resList = await client.RequestAsync(3, "resources/list", new JsonObject());
        Assert.True(resList["result"]!["resources"]!.AsArray().Count >= 2);
        JsonObject resStatus = await client.RequestAsync(4, "resources/read", new JsonObject { ["uri"] = "le://workspace/status" });
        Assert.Contains("\"allowWrites\":true", resStatus["result"]!["contents"]![0]!["text"]!.GetValue<string>());

        // 5. psg_inspect + psg_edit + asset_undo + asset_redo
        JsonObject psgEdit = await client.CallToolAsync(5, "psg_edit", new JsonObject
        {
            ["path"] = "tree.psg",
            ["action"] = "add_node",
            ["nodeId"] = 300,
            ["groupIndex"] = 0,
            ["orbit"] = 1,
            ["orbitIndex"] = 3,
        });
        Assert.True(psgEdit["ok"]!.GetValue<bool>());
        Assert.Equal(3, psgEdit["data"]!["totalNodes"]!.GetValue<int>());

        JsonObject undo = await client.CallToolAsync(6, "asset_undo", new JsonObject());
        Assert.True(undo["ok"]!.GetValue<bool>());
        Assert.Equal(originalPsg, File.ReadAllBytes(Path.Combine(_workspaceDir, "tree.psg")));

        JsonObject redo = await client.CallToolAsync(7, "asset_redo", new JsonObject());
        Assert.True(redo["ok"]!.GetValue<bool>());
        JsonObject psgAfterRedo = await client.CallToolAsync(8, "psg_inspect", new JsonObject { ["path"] = "tree.psg" });
        Assert.Equal(3, psgAfterRedo["data"]!["totalNodes"]!.GetValue<int>());

        // 6. obj_inspect + obj_edit (.ot)
        JsonObject objEdit = await client.CallToolAsync(9, "obj_edit", new JsonObject
        {
            ["path"] = "monster.ot",
            ["action"] = "set_key",
            ["section"] = "Base",
            ["key"] = "life",
            ["value"] = "250",
        });
        Assert.True(objEdit["ok"]!.GetValue<bool>());
        Assert.Empty(AssetTextEncoding.ValidateUtf16LeCrlf(File.ReadAllBytes(Path.Combine(_workspaceDir, "monster.ot")), expectBom: true));

        // 7. ui_inspect + ui_edit (.ui)
        JsonObject uiEdit = await client.CallToolAsync(10, "ui_edit", new JsonObject
        {
            ["path"] = "hud.ui",
            ["action"] = "set_property",
            ["controlId"] = "HudRoot",
            ["key"] = "width",
            ["value"] = "640",
        });
        Assert.True(uiEdit["ok"]!.GetValue<bool>());
        Assert.Empty(AssetTextEncoding.ValidateUtf16LeCrlf(File.ReadAllBytes(Path.Combine(_workspaceDir, "hud.ui")), expectBom: true));

        // 8. terrain_inspect + terrain_edit (.env & .dgr)
        JsonObject envEdit = await client.CallToolAsync(11, "terrain_edit", new JsonObject
        {
            ["path"] = "zone.env",
            ["action"] = "set_json_path",
            ["jsonPath"] = "fog.density",
            ["stringValue"] = "0.5",
        });
        Assert.True(envEdit["ok"]!.GetValue<bool>());

        JsonObject dgrEdit = await client.CallToolAsync(12, "terrain_edit", new JsonObject
        {
            ["path"] = "zone.dgr",
            ["action"] = "set_node_tag",
            ["nodeIndex"] = 0,
            ["tag"] = "boss_arena",
        });
        Assert.True(dgrEdit["ok"]!.GetValue<bool>());

        // 9. sqlite_schema + sqlite_query
        JsonObject sqlSchema = await client.CallToolAsync(13, "sqlite_schema", new JsonObject { ["path"] = "world.db" });
        Assert.True(sqlSchema["ok"]!.GetValue<bool>());
        Assert.Equal("items", sqlSchema["data"]!["tables"]![0]!["name"]!.GetValue<string>());

        JsonObject sqlQuery = await client.CallToolAsync(14, "sqlite_query", new JsonObject
        {
            ["path"] = "world.db",
            ["sql"] = "SELECT name FROM items ORDER BY id",
        });
        Assert.True(sqlQuery["ok"]!.GetValue<bool>());
        Assert.Equal("Chaos Orb", sqlQuery["data"]!["rows"]![0]![0]!.GetValue<string>());

        // 10. Path traversal rejected over real MCP wire
        JsonObject traversal = await client.CallToolAsync(15, "asset_read", new JsonObject { ["path"] = "../../secret.txt" }, expectToolError: true);
        Assert.False(traversal["ok"]!.GetValue<bool>());
        Assert.Equal(EditorErrorCodes.PathOutsideWorkspace, traversal["errorCode"]!.GetValue<string>());
    }

    [Fact]
    public async Task StdioMcp_ReadOnlyDefault_RejectsMutationsAndLeavesFilesUntouched()
    {
        byte[] before = File.ReadAllBytes(Path.Combine(_workspaceDir, "tree.psg"));

        using var client = McpProcessClient.Start(_mcpDllPath, _workspaceDir, allowWrites: false);
        _ = await client.RequestAsync(1, "initialize", new JsonObject());

        JsonObject rejected = await client.CallToolAsync(2, "psg_edit", new JsonObject
        {
            ["path"] = "tree.psg",
            ["action"] = "add_group",
            ["x"] = 50,
            ["y"] = 60,
        }, expectToolError: true);

        Assert.False(rejected["ok"]!.GetValue<bool>());
        Assert.Equal(EditorErrorCodes.ReadOnlyMode, rejected["errorCode"]!.GetValue<string>());
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(_workspaceDir, "tree.psg")));
    }

    private static void SeedWorkspaceFixtures(string dir)
    {
        File.WriteAllBytes(Path.Combine(dir, "tree.psg"), EditorCoreTests.BuildSamplePsg());
        File.WriteAllBytes(Path.Combine(dir, "monster.ot"), AssetTextEncoding.EncodeUtf16LeCrlf("version 2\nBase\n{\n\tlife = 100\n}\n", includeBom: true));
        File.WriteAllBytes(Path.Combine(dir, "hud.ui"), AssetTextEncoding.EncodeUtf16LeCrlf("<LAYOUT>\nbegin Standard::Frame\n\tid = \"HudRoot\";\n\twidth = 320;\nend\n", includeBom: true));
        File.WriteAllBytes(Path.Combine(dir, "zone.env"), AssetTextEncoding.EncodeUtf16LeCrlf("{\"fog\": {\"density\": 0.1}}\n", includeBom: true));
        File.WriteAllBytes(Path.Combine(dir, "zone.dgr"), AssetTextEncoding.EncodeUtf16LeCrlf("version 19\nSize: 4 4\nNodes: 2\nEdges: 1\n0 0 1 0 \"start\"\n1 1 0 \"end\"\n0 1 0 0\n", includeBom: true));

        string dbPath = Path.Combine(dir, "world.db");
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE items (id INTEGER PRIMARY KEY, name TEXT); INSERT INTO items VALUES (1, 'Chaos Orb');";
        cmd.ExecuteNonQuery();
    }

    private sealed class McpProcessClient : IDisposable
    {
        private readonly Process _process;

        private McpProcessClient(Process process) => _process = process;

        public static McpProcessClient Start(string mcpDllPath, string workspaceDir, bool allowWrites)
        {
            string modeFlag = allowWrites ? "--allow-writes" : "--read-only";
            var psi = new ProcessStartInfo("dotnet", $"\"{mcpDllPath}\" --workspace \"{workspaceDir}\" {modeFlag}")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = new UTF8Encoding(false),
            };
            Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start le-editor-mcp.");
            return new McpProcessClient(proc);
        }

        public async Task NotifyAsync(string method, JsonObject @params)
        {
            var req = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = method,
                ["params"] = @params,
            };
            await _process.StandardInput.WriteLineAsync(req.ToJsonString());
            await _process.StandardInput.FlushAsync();
        }

        public async Task<JsonObject> RequestAsync(int id, string method, JsonObject @params)
        {
            var req = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method,
                ["params"] = @params,
            };
            await _process.StandardInput.WriteLineAsync(req.ToJsonString());
            await _process.StandardInput.FlushAsync();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            string? line = await _process.StandardOutput.ReadLineAsync(cts.Token);
            Assert.False(string.IsNullOrWhiteSpace(line), $"No stdout response from le-editor-mcp for '{method}'.");
            return JsonNode.Parse(line!)!.AsObject();
        }

        public async Task<JsonObject> CallToolAsync(int id, string name, JsonObject arguments, bool expectToolError = false)
        {
            JsonObject resp = await RequestAsync(id, "tools/call", new JsonObject
            {
                ["name"] = name,
                ["arguments"] = arguments,
            });
            JsonObject result = resp["result"]!.AsObject();
            bool isError = result["isError"]?.GetValue<bool>() ?? false;
            Assert.Equal(expectToolError, isError);
            string payloadText = result["content"]![0]!["text"]!.GetValue<string>();
            return JsonNode.Parse(payloadText)!.AsObject();
        }

        public void Dispose()
        {
            try
            {
                _process.StandardInput.Close();
                if (!_process.WaitForExit(3000))
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch { /* ignore */ }
            _process.Dispose();
        }
    }
}
