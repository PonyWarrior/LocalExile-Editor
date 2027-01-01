using System.Text;
using System.Text.Json.Nodes;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;
using LocalExile.Editor.LiveMcp;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class LiveConsoleM4Tests : IDisposable
{
    private readonly string _workspaceDir;

    public LiveConsoleM4Tests()
    {
        _workspaceDir = Path.Combine(Path.GetTempPath(), "le-editor-m4-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workspaceDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspaceDir))
        {
            try { Directory.Delete(_workspaceDir, recursive: true); } catch { /* ignore */ }
        }
    }

    private sealed class FakeLiveConsoleBridge : ILiveConsoleBridge
    {
        public bool AllowWrites { get; set; } = true;
        public bool IsClientConnected { get; set; }
        public bool IsServerConnected { get; set; }
        public bool IsConnected => IsClientConnected || IsServerConnected;
        public bool CanRestartClient { get; set; }
        public bool CanRestartServer { get; set; }
        public string ClientStatus { get; set; } = "Disconnected";
        public string ServerStatus { get; set; } = "Disconnected";
        public string? ZoneToReport { get; set; }

        public int ConnectCalls { get; private set; }
        public int DisconnectCalls { get; private set; }
        public int HotReloadCalls { get; private set; }
        public int RestartClientCalls { get; private set; }
        public int RestartServerCalls { get; private set; }
        public List<string> SentCommands { get; } = [];
        public bool HotReloadSucceeds { get; set; } = true;
        public List<SseFrame> ClientFramesToReturn { get; } = [];
        public List<SseFrame> ServerFramesToReturn { get; } = [];

        public event EventHandler? ConnectionStateChanged;

        public void SetConnected(bool client, bool server, string? zone = null)
        {
            IsClientConnected = client;
            IsServerConnected = server;
            ClientStatus = client ? "Connected (127.0.0.1:45100)" : "Disconnected";
            ServerStatus = server ? "Connected (127.0.0.1:45200)" : "Disconnected";
            ZoneToReport = zone;
            ConnectionStateChanged?.Invoke(this, EventArgs.Empty);
        }

        public Task<LiveBridgeStatusSnapshot> ConnectAsync(CancellationToken ct = default)
        {
            ConnectCalls++;
            return Task.FromResult(new LiveBridgeStatusSnapshot(
                IsClientConnected,
                IsServerConnected,
                ClientStatus,
                ServerStatus,
                ZoneToReport));
        }

        public void Disconnect()
        {
            DisconnectCalls++;
            SetConnected(false, false, null);
        }

        public Task<IReadOnlyList<SseFrame>> TailClientEventsAsync(string? topics, int limit, int timeoutMs, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SseFrame>>(ClientFramesToReturn.Take(limit).ToList());

        public Task<IReadOnlyList<SseFrame>> TailServerPacketsAsync(int limit, int timeoutMs, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SseFrame>>(ServerFramesToReturn.Take(limit).ToList());

        public Task<HotReloadOutcome> HotReloadOverlaysAsync(CancellationToken ct = default)
        {
            HotReloadCalls++;
            return Task.FromResult(HotReloadSucceeds
                ? new HotReloadOutcome(true, true, "E-LECE-01", "Hot-reloaded overlays live via LECE.")
                : new HotReloadOutcome(false, false, "E-LECE-01", "LECE hot-reload failed."));
        }

        public Task<LiveCommandResult> SendGmCommandAsync(string command, CancellationToken ct = default)
        {
            SentCommands.Add(command);
            return Task.FromResult(new LiveCommandResult(true, $"Executed {command}"));
        }

        public Task<bool> RestartClientAsync(CancellationToken ct = default)
        {
            RestartClientCalls++;
            return Task.FromResult(true);
        }

        public Task<bool> RestartServerAsync(CancellationToken ct = default)
        {
            RestartServerCalls++;
            return Task.FromResult(true);
        }
    }

    [Fact]
    public void LiveConsole_RingBufferCap_EvictsOldestAndStaysBounded()
    {
        var fake = new FakeLiveConsoleBridge();
        using var vm = new LiveConsoleViewModel(
            fake,
            () => new PreflightReport(true, 0, []),
            () => [],
            maxLogEntries: LiveConsoleViewModel.DefaultMaxLogEntries);

        Assert.Equal(2_000, vm.MaxLogEntries);

        for (int i = 0; i < 2_150; i++)
        {
            vm.AppendLog(LiveLogSeverity.Info, "LECE", $"Event #{i}");
        }

        Assert.Equal(2_000, vm.TotalLogCount);
        Assert.Equal(2_000, vm.FilteredEntries.Count);
        Assert.Equal("Event #150", vm.FilteredEntries[0].Message);
        Assert.Equal("Event #2149", vm.FilteredEntries[^1].Message);

        vm.ClearLogsCommand.Execute(null);
        Assert.Equal(0, vm.TotalLogCount);
        Assert.Empty(vm.FilteredEntries);
        Assert.True(vm.HasNoFilteredEntries);
    }

    [Fact]
    public void LiveConsole_SeverityAndSearchFilters_AndCopyFiltered_WorkCorrectly()
    {
        var fake = new FakeLiveConsoleBridge();
        using var vm = new LiveConsoleViewModel(
            fake,
            () => new PreflightReport(true, 0, []),
            () => []);

        vm.AppendLog(LiveLogSeverity.Info, "LECE", "Loaded shader water.hlsl");
        vm.AppendLog(LiveLogSeverity.Warn, "HotReload", "PassiveSkillGraph.psg requires client restart");
        vm.AppendLog(LiveLogSeverity.Error, "Shader", "Compile error in water.hlsl line 42");
        vm.AppendLog(LiveLogSeverity.Info, "Core", "Player entered 1_1_town");

        Assert.Equal(4, vm.FilteredEntries.Count);

        // Severity filter: Error only
        vm.SeverityFilter = "Error";
        Assert.True(vm.IsFilterError);
        Assert.Single(vm.FilteredEntries);
        Assert.Contains("Compile error", vm.FilteredEntries[0].Message);

        // Severity filter: Warn only
        vm.SetSeverityFilterCommand.Execute("Warn");
        Assert.True(vm.IsFilterWarn);
        Assert.Single(vm.FilteredEntries);
        Assert.Contains("PassiveSkillGraph.psg", vm.FilteredEntries[0].Message);

        // Severity filter: All + substring search
        vm.SeverityFilter = "All";
        vm.SearchQuery = "water.hlsl";
        Assert.Equal(2, vm.FilteredEntries.Count);

        string copied = vm.BuildFilteredCopyText();
        Assert.Contains("Loaded shader water.hlsl", copied);
        Assert.Contains("Compile error in water.hlsl", copied);
        Assert.DoesNotContain("1_1_town", copied);

        // Auto-scroll toggle
        Assert.True(vm.IsAutoScrollEnabled);
        vm.ToggleAutoScrollCommand.Execute(null);
        Assert.False(vm.IsAutoScrollEnabled);
        Assert.Equal("Auto-Scroll: Paused", vm.AutoScrollButtonLabel);
    }

    [Fact]
    public void ReloadImpactClassifier_ClassifiesHotReload_ClientRestart_AndServerRestart()
    {
        ReloadImpactClassification tex = ReloadImpactClassifier.Classify("Art/Textures/LoadingScreen.dds");
        Assert.Equal(ReloadImpactKind.HotReloadable, tex.Kind);
        Assert.True(tex.IsHotReloadable);

        ReloadImpactClassification shader = ReloadImpactClassifier.Classify("Shaders/water.hlsl");
        Assert.Equal(ReloadImpactKind.HotReloadable, shader.Kind);

        ReloadImpactClassification txt = ReloadImpactClassifier.Classify("Metadata/UI/layout.ui");
        Assert.Equal(ReloadImpactKind.HotReloadable, txt.Kind);

        ReloadImpactClassification psg = ReloadImpactClassifier.Classify("Metadata/PassiveSkillGraph.psg");
        Assert.Equal(ReloadImpactKind.RequiresClientAndServerRestart, psg.Kind);
        Assert.True(psg.RequiresClientRestart);
        Assert.True(psg.RequiresServerRestart);

        ReloadImpactClassification dat = ReloadImpactClassifier.Classify("Data/PassiveSkills.datc64");
        Assert.Equal(ReloadImpactKind.RequiresClientAndServerRestart, dat.Kind);
        Assert.True(dat.RequiresClientRestart);
        Assert.True(dat.RequiresServerRestart);

        ReloadImpactClassification clientDb = ReloadImpactClassifier.Classify("data/client.db");
        Assert.Equal(ReloadImpactKind.RequiresServerRestart, clientDb.Kind);
        Assert.True(clientDb.RequiresServerRestart);

        WorkspaceReloadImpactSummary summary = ReloadImpactClassifier.Summarize([
            "Art/Textures/LoadingScreen.dds",
            "Metadata/PassiveSkillGraph.psg",
            "data/client.db",
        ]);
        Assert.Equal(3, summary.TotalFiles);
        Assert.Equal(1, summary.HotReloadableCount);
        Assert.Equal(1, summary.ClientRestartCount);
        Assert.Equal(2, summary.ServerRestartCount);
        Assert.Equal("Client + Server Restart", summary.SummaryBadgeText);
    }

    [Fact]
    public void ChangesSummaryViewModel_ExposesReloadImpactBadgesPerChangedFile()
    {
        using var ws = new EditorWorkspace(_workspaceDir, bundlesRoot: null, allowWrites: true);
        ws.WriteAtomic("art/textures/hero.dds", Encoding.UTF8.GetBytes("DDS-mod"));
        ws.WriteAtomic("metadata/passiveskillgraph.psg", Encoding.UTF8.GetBytes("psg-mod"));
        ws.WriteAtomic("data/client.db", Encoding.UTF8.GetBytes("db-mod"));

        using var assets = new AssetService(ws);
        var vm = new ChangesSummaryViewModel(assets, () => { }, _ => { });
        vm.Refresh();

        Assert.Equal(3, vm.ChangedFiles.Count);
        ChangedFileItemViewModel ddsItem = vm.ChangedFiles.Single(f => f.VirtualPath.EndsWith("hero.dds", StringComparison.OrdinalIgnoreCase));
        ChangedFileItemViewModel psgItem = vm.ChangedFiles.Single(f => f.VirtualPath.EndsWith(".psg", StringComparison.OrdinalIgnoreCase));
        ChangedFileItemViewModel dbItem = vm.ChangedFiles.Single(f => f.VirtualPath.EndsWith("client.db", StringComparison.OrdinalIgnoreCase));

        Assert.True(ddsItem.IsHotReloadable);
        Assert.Equal("Hot-Reload", ddsItem.ReloadBadgeText);

        Assert.True(psgItem.RequiresClientRestart);
        Assert.True(psgItem.RequiresServerRestart);
        Assert.Equal("Client + Server Restart", psgItem.ReloadBadgeText);

        Assert.True(dbItem.RequiresServerRestart);
        Assert.Equal("Server Restart", dbItem.ReloadBadgeText);
    }

    [Fact]
    public async Task ApplyAndTest_BlocksWhenPreflightFails_AndReloadsWhenClean()
    {
        var fake = new FakeLiveConsoleBridge();
        fake.SetConnected(client: true, server: true, zone: "1_1_town");

        // 1. Broken preflight blocks reload and restart.
        var brokenReport = new PreflightReport(
            Ok: false,
            FilesScanned: 1,
            Issues: [new PreflightIssue("metadata/passiveskillgraph.psg", "error", "Corrupt PSG header")]);

        using var blockedVm = new LiveConsoleViewModel(
            fake,
            () => brokenReport,
            () => ["metadata/passiveskillgraph.psg"]);

        ApplyAndTestResult blockedRes = await blockedVm.ApplyAndTestAsync();
        Assert.False(blockedRes.PreflightOk);
        Assert.False(blockedRes.HotReloadAttempted);
        Assert.Equal(0, fake.HotReloadCalls);
        Assert.Equal(0, fake.RestartClientCalls);
        Assert.Equal(0, fake.RestartServerCalls);
        Assert.Contains("blocked by preflight", blockedRes.Summary, StringComparison.OrdinalIgnoreCase);

        // 2. Clean preflight with hot-reloadable file triggers hot-reload only.
        var cleanReport = new PreflightReport(Ok: true, FilesScanned: 1, Issues: []);
        using var cleanVm = new LiveConsoleViewModel(
            fake,
            () => cleanReport,
            () => ["art/textures/loading.dds"]);

        ApplyAndTestResult cleanRes = await cleanVm.ApplyAndTestAsync();
        Assert.True(cleanRes.PreflightOk);
        Assert.True(cleanRes.HotReloadAttempted);
        Assert.True(cleanRes.HotReloadSucceeded);
        Assert.False(cleanRes.ClientRestartRequired);
        Assert.False(cleanRes.ServerRestartRequired);
        Assert.Equal(1, fake.HotReloadCalls);
        Assert.NotEqual("Never", cleanVm.LastReloadTimestampText);

        // 3. Clean preflight with client.db + .psg triggers restarts when configured.
        fake.CanRestartClient = true;
        fake.CanRestartServer = true;
        using var restartVm = new LiveConsoleViewModel(
            fake,
            () => cleanReport,
            () => ["metadata/passiveskillgraph.psg", "data/client.db"]);

        ApplyAndTestResult restartRes = await restartVm.ApplyAndTestAsync();
        Assert.True(restartRes.PreflightOk);
        Assert.True(restartRes.ClientRestartRequired);
        Assert.True(restartRes.ClientRestartTriggered);
        Assert.True(restartRes.ServerRestartRequired);
        Assert.True(restartRes.ServerRestartTriggered);
        Assert.Equal(1, fake.RestartClientCalls);
        Assert.Equal(1, fake.RestartServerCalls);
    }

    [Fact]
    public async Task HotReloadOverlays_WarnsWhenPsgOrClientDbModified()
    {
        var fake = new FakeLiveConsoleBridge();
        fake.SetConnected(client: true, server: false);

        using var vm = new LiveConsoleViewModel(
            fake,
            () => new PreflightReport(true, 2, []),
            () => ["metadata/passiveskillgraph.psg", "data/client.db"]);

        HotReloadOutcome outcome = await vm.HotReloadOverlaysAsync();
        Assert.True(outcome.Ok);
        Assert.Equal(1, fake.HotReloadCalls);
        Assert.True(vm.IsToastWarning);
        Assert.Contains("Client Restart", vm.ToastMessage);
        Assert.Contains("Server Restart", vm.ToastMessage);
    }

    [Fact]
    public async Task GmCommandBar_HistoryPresets_AndDisconnectedGracefulHandling()
    {
        var fake = new FakeLiveConsoleBridge();
        using var vm = new LiveConsoleViewModel(
            fake,
            () => new PreflightReport(true, 0, []),
            () => []);

        // Offline / disconnected state
        Assert.True(vm.IsDisconnected);
        Assert.False(vm.CanSendGmCommand);
        Assert.Contains("connected Core RPC", vm.GmCommandHint, StringComparison.OrdinalIgnoreCase);

        HotReloadOutcome offlineReload = await vm.HotReloadOverlaysAsync();
        Assert.False(offlineReload.Ok);
        Assert.Equal(0, fake.HotReloadCalls);

        LiveCommandResult offlineCmd = await vm.SendGmCommandAsync("/god");
        Assert.False(offlineCmd.Ok);
        Assert.Empty(fake.SentCommands);

        // Connect bridge and verify zone + GM dispatch + Up/Down history
        fake.SetConnected(client: true, server: true, zone: "1_3_town");
        await vm.ReconnectAsync();
        Assert.True(vm.IsConnected);
        Assert.True(vm.CanSendGmCommand);
        Assert.Equal("1_3_town", vm.CurrentZone);

        LiveCommandResult r1 = await vm.SendGmCommandAsync("/god");
        LiveCommandResult r2 = await vm.SendGmCommandAsync("/level 95");
        Assert.True(r1.Ok);
        Assert.True(r2.Ok);
        Assert.Equal(["/god", "/level 95"], fake.SentCommands);

        // Up/Down history navigation
        vm.GmCommandInput = "/draft";
        vm.NavigateCommandHistoryUp();
        Assert.Equal("/level 95", vm.GmCommandInput);
        vm.NavigateCommandHistoryUp();
        Assert.Equal("/god", vm.GmCommandInput);
        vm.NavigateCommandHistoryDown();
        Assert.Equal("/level 95", vm.GmCommandInput);
        vm.NavigateCommandHistoryDown();
        Assert.Equal("/draft", vm.GmCommandInput);

        // Preset chip without auto-send populates input
        GmCommandPreset gotoPreset = vm.PresetCommands.Single(p => p.Label == "/goto");
        vm.ExecutePreset(gotoPreset);
        Assert.Equal("/goto ", vm.GmCommandInput);

        // SSE ingestion updates zone and severity
        var zoneFrame = new SseFrame("1", "zone_change", "{\"worldAreaId\":\"2_6_town\"}", JsonNode.Parse("{\"worldAreaId\":\"2_6_town\"}"));
        var errFrame = new SseFrame("2", "shader_error", "HLSL compile error", null);
        vm.IngestSseFrame("LECE", zoneFrame);
        vm.IngestSseFrame("LECE", errFrame);
        Assert.Equal("2_6_town", vm.CurrentZone);
        Assert.Contains(vm.FilteredEntries, e => e.Severity == LiveLogSeverity.Error && e.Message.Contains("HLSL compile error"));
    }

    [Fact]
    public void CommandPalette_RegistersM4LiveConsoleActions()
    {
        using var mainVm = MainWindowViewModel.CreateDefault(_workspaceDir, allowWrites: true);
        mainVm.CommandPalette.Open();

        string[] expectedActions =
        [
            "Open Live Console",
            "Hot-Reload Overlays",
            "Apply & Test Changes",
            "Reconnect Live Bridge",
        ];

        foreach (string actionTitle in expectedActions)
        {
            mainVm.CommandPalette.Query = actionTitle;
            Assert.Contains(mainVm.CommandPalette.Results, r =>
                r.Category == "Action" && string.Equals(r.Title, actionTitle, StringComparison.Ordinal));
        }

        // Executing "Open Live Console" switches ActiveSection to LiveConsole
        mainVm.CommandPalette.Query = "Open Live Console";
        Assert.True(mainVm.CommandPalette.ExecuteSelected());
        Assert.Equal(EditorWorkspaceSection.LiveConsole, mainVm.ActiveSection);
        Assert.True(mainVm.IsLiveConsoleSelected);
    }
}
