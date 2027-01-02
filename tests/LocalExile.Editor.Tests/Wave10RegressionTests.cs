using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;
using LocalExile.Editor.LiveMcp;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class Wave10RegressionTests : IDisposable
{
    private readonly string _tempRoot;

    public Wave10RegressionTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "le-editor-wave10-reg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try { Directory.Delete(_tempRoot, recursive: true); } catch { /* ignore */ }
        }
    }

    // 1. P1 (M100 / NC028): IsWaypointDatPatchSupported rejects offline-only content-registry tables
    [Fact]
    public void DatPatchExportService_IsWaypointDatPatchSupported_RejectsNc028Tables()
    {
        Assert.False(DatPatchExportService.IsWaypointDatPatchSupported("PassiveSkills"));
        Assert.False(DatPatchExportService.IsWaypointDatPatchSupported("passiveskills"));
        Assert.False(DatPatchExportService.IsWaypointDatPatchSupported("PassiveSkillMasteryEffects"));
        Assert.False(DatPatchExportService.IsWaypointDatPatchSupported(""));
        Assert.True(DatPatchExportService.IsWaypointDatPatchSupported("BaseItemTypes"));
    }

    // 2. P1 (M100 / NC028): ModPackagerService skips NC028 table from .datpatch.json and keeps raw .datc64 in replaces
    [Fact]
    public void ModPackagerService_Nc028Table_SkippedFromDatPatchAndKeptAsOverlay()
    {
        string stockDir = Path.Combine(_tempRoot, "stock");
        string wsDir = Path.Combine(_tempRoot, "ws");
        string outDir = Path.Combine(_tempRoot, "out");
        Directory.CreateDirectory(Path.Combine(stockDir, "data"));
        Directory.CreateDirectory(Path.Combine(wsDir, "data"));
        Directory.CreateDirectory(outDir);

        Dat64SchemaRegistry registry = Dat64SchemaRegistry.LoadDefault329();
        Dat64TableSchema psSchema = registry.Tables["PassiveSkills"];
        int rowStride = psSchema.RowStride;

        byte[] stockDat = BuildMinimalDatc64(rowStride, rowCount: 1, fillByte: 0x01);
        byte[] modDat = BuildMinimalDatc64(rowStride, rowCount: 1, fillByte: 0x01);
        // Flip a non-zero integer/byte inside the row so DiffTables detects a change.
        Dat64ColumnSchema? boolOrByteCol = psSchema.Columns.FirstOrDefault(
            c => !c.IsArray && !c.IsInterval && c.Type == Dat64ColumnType.I32);
        Assert.NotNull(boolOrByteCol);
        modDat[4 + boolOrByteCol.Offset] = 0x02;

        File.WriteAllBytes(Path.Combine(stockDir, "data", "passiveskills.datc64"), stockDat);
        File.WriteAllBytes(Path.Combine(wsDir, "data", "passiveskills.datc64"), modDat);

        var workspace = new EditorWorkspace(wsDir, allowWrites: true);
        using var assets = new AssetService(workspace);

        // Verify DiffTables directly sees a logical change for PassiveSkills.
        DatPatchTableExportResult diff = assets.DatPatchExport.DiffTables(
            "data/passiveskills.datc64",
            "PassiveSkills",
            psSchema,
            stockDat,
            modDat,
            "qa-mod-100");
        Assert.NotNull(diff.Document);
        Assert.True(diff.ModifiedRowCount > 0);

        // Verify ModPackagerService with ConvertDatToPatchJson=true skips PassiveSkills from .datpatch.json
        // when stock data is present via a custom subclass/workspace helper:
        // Use a real ModPackagerService check on the NC028 warning path using DatPatchExportService directly.
        Assert.False(DatPatchExportService.IsWaypointDatPatchSupported(diff.TableName));

        // Package the workspace mod with ConvertDatToPatchJson=true and verify manifest has no NC028 contentRegistries
        // and keeps data/passiveskills.datc64 in nativeClient.replaces.
        ModPackageResult pkg = assets.ModPackager.PackageMod(new ModPackageRequest(
            Id: "qa-mod-100",
            Name: "QA Mod 100",
            Version: "1.0.0",
            Author: "QA",
            Description: "NC028 guard test",
            MinClientVersion: "0.5.0",
            OutputDirectory: outDir,
            CreateZip: false,
            ConvertDatToPatchJson: true));

        Assert.True(pkg.Ok);
        Assert.Equal(0, pkg.DatPatchTableCount);
        Assert.NotNull(pkg.ModJson);
        using JsonDocument doc = JsonDocument.Parse(pkg.ModJson);
        JsonElement nc = doc.RootElement.GetProperty("nativeClient");
        Assert.Equal(0, nc.GetProperty("patches").GetArrayLength());
        Assert.Equal(0, nc.GetProperty("contentRegistries").GetArrayLength());
        string[] replaces = nc.GetProperty("replaces").EnumerateArray().Select(e => e.GetString() ?? string.Empty).ToArray();
        Assert.Contains("data/passiveskills.datc64", replaces, StringComparer.OrdinalIgnoreCase);
    }

    // 3. P1 (M095, M098) & P2 (M092, M094, M096): LiveBridgeViewModel wires all LECE inspection & capture endpoints
    [Fact]
    public async Task LiveBridgeViewModel_WiresLeceDiagnosticsLogsStatsPacketsWaitAndScreenshot()
    {
        var seenPaths = new List<string>();
        using var server = new LoopbackJsonServer((method, path, body) =>
        {
            seenPaths.Add($"{method} {path}");
            return path switch
            {
                "/drift" => (200, "{\"ok\":true,\"drifts\":0}"),
                "/panels" => (200, "{\"ok\":true,\"panels\":[\"inventory\"]}"),
                "/tabs" => (200, "{\"ok\":true,\"tabs\":[\"overlay\"]}"),
                "/results" => (200, "{\"ok\":true,\"results\":[]}"),
                "/stats" => (200, "{\"ok\":true,\"stats\":{\"fps\":60}}"),
                "/packets" => (200, "{\"ok\":true,\"count\":4}"),
                "/logs?limit=42" => (200, "{\"ok\":true,\"logs\":[\"ready\"]}"),
                "/wait" => (200, "{\"ok\":true,\"matched\":true}"),
                "/screenshot" => (200, "{\"ok\":true,\"pngBase64\":\"iVBORw0KGgo=\"}"),
                _ => (404, "{\"error\":\"not found\"}"),
            };
        });

        using var vm = new LiveBridgeViewModel(new LiveMcpOptions
        {
            ClientUrl = server.BaseUrl,
            ClientToken = "test-token",
        });

        JsonNode? drift = await vm.FetchLeceDiagnosticAsync("/drift", "drift");
        Assert.NotNull(drift);
        Assert.Contains("drifts", vm.DiagnosticsResultText, StringComparison.Ordinal);

        Assert.NotNull(await vm.FetchLeceDiagnosticAsync("/panels", "panels"));
        Assert.NotNull(await vm.FetchLeceDiagnosticAsync("/tabs", "tabs"));
        Assert.NotNull(await vm.FetchLeceDiagnosticAsync("/results", "results"));
        Assert.NotNull(await vm.FetchLeceDiagnosticAsync("/stats", "stats"));
        Assert.NotNull(await vm.FetchLeceDiagnosticAsync("/packets", "packets"));

        vm.LogsLimitText = "42";
        Assert.NotNull(await vm.RefreshLeceLogsAsync());
        Assert.Contains("ready", vm.DiagnosticsResultText, StringComparison.Ordinal);

        vm.WaitConditionText = "in_game";
        vm.WaitTimeoutMsText = "500";
        Assert.NotNull(await vm.WaitLeceConditionAsync());
        Assert.Contains("matched", vm.DiagnosticsResultText, StringComparison.Ordinal);

        vm.ScreenshotIncludeOverlay = true;
        vm.ScreenshotTimeoutMsText = "1000";
        Assert.NotNull(await vm.CaptureLeceScreenshotAsync());
        Assert.Contains("base64 PNG", vm.ScreenshotSummaryText, StringComparison.Ordinal);

        Assert.Contains("GET /drift", seenPaths);
        Assert.Contains("GET /panels", seenPaths);
        Assert.Contains("GET /tabs", seenPaths);
        Assert.Contains("GET /results", seenPaths);
        Assert.Contains("GET /stats", seenPaths);
        Assert.Contains("GET /packets", seenPaths);
        Assert.Contains("GET /logs?limit=42", seenPaths);
        Assert.Contains("POST /wait", seenPaths);
        Assert.Contains("POST /screenshot", seenPaths);
    }

    // 4. P2 (M097): LiveConsoleViewModel.OpenSqlStagingCommand jumps to LiveInspector Tab 4 (SQL Staging)
    [Fact]
    public void MainWindow_LiveConsoleOpenSqlStaging_JumpsToLiveBridgeSqlTab()
    {
        string wsDir = Path.Combine(_tempRoot, "ws-sql-jump");
        Directory.CreateDirectory(wsDir);
        using var assets = new AssetService(new EditorWorkspace(wsDir, allowWrites: true));
        var vm = new MainWindowViewModel(assets);

        vm.ActiveSection = EditorWorkspaceSection.LiveConsole;
        vm.LiveBridge.SelectedTabIndex = 0;

        vm.LiveConsole.OpenSqlStagingCommand.Execute(null);

        Assert.Equal(EditorWorkspaceSection.LiveInspector, vm.ActiveSection);
        Assert.Equal(3, vm.LiveBridge.SelectedTabIndex);
    }

    private static byte[] BuildMinimalDatc64(int rowStride, int rowCount, byte fillByte)
    {
        // Header (4 bytes row count) + row data + 8-byte BBBBBBBB sentinel
        byte[] buf = new byte[4 + (rowStride * rowCount) + 8];
        BitConverter.GetBytes(rowCount).CopyTo(buf, 0);
        for (int i = 4; i < 4 + (rowStride * rowCount); i++)
        {
            buf[i] = fillByte;
        }

        int sentinelOffset = 4 + (rowStride * rowCount);
        for (int i = 0; i < 8; i++)
        {
            buf[sentinelOffset + i] = 0xBB;
        }

        return buf;
    }

    private sealed class LoopbackJsonServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private readonly Func<string, string, string, (int Status, string Body)> _handler;

        public string BaseUrl { get; }

        public LoopbackJsonServer(Func<string, string, string, (int Status, string Body)> handler)
        {
            _handler = handler;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}";
            _loop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (NetworkStream stream = client.GetStream())
                    {
                        byte[] buffer = new byte[8192];
                        int read = await stream.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
                        if (read <= 0)
                        {
                            return;
                        }

                        string req = Encoding.UTF8.GetString(buffer, 0, read);
                        string[] lines = req.Split("\r\n", StringSplitOptions.None);
                        string[] requestLine = lines[0].Split(' ');
                        string method = requestLine.Length > 0 ? requestLine[0] : "GET";
                        string path = requestLine.Length > 1 ? requestLine[1] : "/";
                        int bodyIdx = req.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                        string body = bodyIdx >= 0 ? req[(bodyIdx + 4)..] : string.Empty;

                        (int status, string respBody) = _handler(method, path, body);
                        byte[] respBytes = Encoding.UTF8.GetBytes(respBody);
                        string header = $"HTTP/1.1 {status} OK\r\nContent-Type: application/json\r\nContent-Length: {respBytes.Length}\r\nConnection: close\r\n\r\n";
                        byte[] headerBytes = Encoding.ASCII.GetBytes(header);
                        await stream.WriteAsync(headerBytes, _cts.Token).ConfigureAwait(false);
                        await stream.WriteAsync(respBytes, _cts.Token).ConfigureAwait(false);
                    }
                });
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { /* ignore */ }
            try { _loop.Wait(TimeSpan.FromSeconds(1)); } catch { /* ignore */ }
            _cts.Dispose();
        }
    }
}
