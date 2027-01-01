using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Editor.App;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;
using LocalExile.Editor.LiveMcp;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class ServerPassiveSyncAndRestartTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _workspaceDir;

    public ServerPassiveSyncAndRestartTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "le-editor-server-sync-tests-" + Guid.NewGuid().ToString("N"));
        _workspaceDir = Path.Combine(_tempDir, "workspace");
        Directory.CreateDirectory(_workspaceDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    // -------------------------------------------------------------------------
    // ServerPassiveSyncService Unit Tests
    // -------------------------------------------------------------------------

    [Fact]
    public void ServerPassiveSyncService_SyncUpdate_MultiStatUpdate_AndResetToStockRestoration()
    {
        string dbPath = Path.Combine(_tempDir, "client.db");
        CreateTestServerDb(
            dbPath,
            stats:
            [
                (10, "spell_damage_+%"),
                (20, "base_maximum_mana"),
                (30, "cast_speed_+%"),
                (40, "base_maximum_life"),
            ],
            passives:
            [
                (0, 30439, "spell_damage721", "Spell Damage and Mana", "[10,20]", 16, 20, 0, 0, 0),
                (1, 27140, "life_small1", "Life", "[40]", 12, 0, 0, 0, 0),
            ]);

        var sync = new ServerPassiveSyncService(dbPath, _workspaceDir);
        Assert.True(sync.IsConfigured);
        Assert.False(sync.HasBackups);

        // 1. Single-stat update (shrink from 2 stats to 1 stat, verifying Stat2Value clears to 0)
        var singleStatEffect = new PassiveSkillEffectInfo(
            RowIndex: 0,
            PassiveSkillGraphId: 30439,
            Id: "spell_damage721",
            Name: "Arcane Power",
            Role: "Notable",
            Stats: [new PassiveStatValue("spell_damage_+%", StatRowIndex: 0, Value: 42)],
            MaxStatSlots: 5);

        ServerPassiveSyncResult res1 = sync.SyncPassiveSkillEffect(singleStatEffect);
        Assert.True(res1.Attempted);
        Assert.True(res1.Synced);
        Assert.Equal(1, res1.RowsUpdated);
        Assert.True(sync.HasBackups);

        PassiveDbRow rowAfterEdit1 = ReadPassiveRow(dbPath, 30439);
        Assert.Equal("Arcane Power", rowAfterEdit1.Name);
        Assert.Equal("[10]", rowAfterEdit1.Stats);
        Assert.Equal(42, rowAfterEdit1.Stat1Value);
        Assert.Equal(0, rowAfterEdit1.Stat2Value);
        Assert.Equal(0, rowAfterEdit1.Stat3Value);

        // 2. Multi-stat update (expand to 4 stats — must NOT overwrite original stock backup)
        var multiStatEffect = new PassiveSkillEffectInfo(
            RowIndex: 0,
            PassiveSkillGraphId: 30439,
            Id: "spell_damage721",
            Name: "Archmage Apex",
            Role: "Notable",
            Stats:
            [
                new PassiveStatValue("spell_damage_+%", StatRowIndex: 0, Value: 35),
                new PassiveStatValue("base_maximum_mana", StatRowIndex: 1, Value: 60),
                new PassiveStatValue("cast_speed_+%", StatRowIndex: 2, Value: 12),
                new PassiveStatValue("base_maximum_life", StatRowIndex: 3, Value: 25),
            ],
            MaxStatSlots: 5);

        ServerPassiveSyncResult res2 = sync.SyncPassiveSkillEffect(multiStatEffect);
        Assert.True(res2.Synced);
        Assert.Equal(1, res2.RowsUpdated);

        PassiveDbRow rowAfterEdit2 = ReadPassiveRow(dbPath, 30439);
        Assert.Equal("Archmage Apex", rowAfterEdit2.Name);
        Assert.Equal("[10,20,30,40]", rowAfterEdit2.Stats);
        Assert.Equal(35, rowAfterEdit2.Stat1Value);
        Assert.Equal(60, rowAfterEdit2.Stat2Value);
        Assert.Equal(12, rowAfterEdit2.Stat3Value);
        Assert.Equal(25, rowAfterEdit2.Stat4Value);
        Assert.Equal(0, rowAfterEdit2.Stat5Value);

        // Untouched sibling row remains intact
        PassiveDbRow sibling = ReadPassiveRow(dbPath, 27140);
        Assert.Equal("Life", sibling.Name);
        Assert.Equal("[40]", sibling.Stats);
        Assert.Equal(12, sibling.Stat1Value);

        // 3. Reset-to-stock restores the ORIGINAL stock values from before edit 1 (even from a fresh service instance)
        var syncReloaded = new ServerPassiveSyncService(dbPath, _workspaceDir);
        Assert.True(syncReloaded.HasBackups);

        ServerPassiveResetResult resetRes = syncReloaded.RestoreStockRows();
        Assert.True(resetRes.Attempted);
        Assert.True(resetRes.Restored);
        Assert.Equal(1, resetRes.RowsRestored);
        Assert.False(syncReloaded.HasBackups);

        PassiveDbRow restored = ReadPassiveRow(dbPath, 30439);
        Assert.Equal("Spell Damage and Mana", restored.Name);
        Assert.Equal("[10,20]", restored.Stats);
        Assert.Equal(16, restored.Stat1Value);
        Assert.Equal(20, restored.Stat2Value);
        Assert.Equal(0, restored.Stat3Value);
        Assert.Equal(0, restored.Stat4Value);
        Assert.Equal(0, restored.Stat5Value);
    }

    [Fact]
    public void ServerPassiveSyncService_HandlesMissingDbAndOfflineModeGracefully()
    {
        var effect = new PassiveSkillEffectInfo(
            RowIndex: 0,
            PassiveSkillGraphId: 100,
            Id: "test_passive",
            Name: "Test",
            Role: "Small",
            Stats: [new PassiveStatValue("base_maximum_life", StatRowIndex: 0, Value: 15)],
            MaxStatSlots: 5);

        // Unconfigured (offline / client-only)
        var offlineSync = new ServerPassiveSyncService(serverDbPath: null, _workspaceDir);
        Assert.False(offlineSync.IsConfigured);
        ServerPassiveSyncResult offlineRes = offlineSync.SyncPassiveSkillEffect(effect);
        Assert.False(offlineRes.Attempted);
        Assert.False(offlineRes.Synced);

        ServerPassiveResetResult offlineReset = offlineSync.RestoreStockRows();
        Assert.False(offlineReset.Attempted);
        Assert.False(offlineReset.Restored);

        // Missing DB path
        string missingDb = Path.Combine(_tempDir, "does-not-exist.db");
        var missingSync = new ServerPassiveSyncService(missingDb, _workspaceDir);
        Assert.True(missingSync.IsConfigured);
        ServerPassiveSyncResult missingRes = missingSync.SyncPassiveSkillEffect(effect);
        Assert.True(missingRes.Attempted);
        Assert.False(missingRes.Synced);
        Assert.Contains("not found", missingRes.Message, StringComparison.OrdinalIgnoreCase);

        // Missing PassiveSkillGraphId in existing DB
        string dbPath = Path.Combine(_tempDir, "partial.db");
        CreateTestServerDb(
            dbPath,
            stats: [(0, "base_maximum_life")],
            passives: [(0, 200, "other_passive", "Other", "[0]", 10, 0, 0, 0, 0)]);

        var existingSync = new ServerPassiveSyncService(dbPath, _workspaceDir);
        ServerPassiveSyncResult notFoundRow = existingSync.SyncPassiveSkillEffect(effect);
        Assert.True(notFoundRow.Attempted);
        Assert.False(notFoundRow.Synced);
        Assert.Contains("100", notFoundRow.Message);
    }

    // -------------------------------------------------------------------------
    // GraphViewModel + ServerPassiveSyncService End-to-End Integration
    // -------------------------------------------------------------------------

    [Fact]
    public void GraphViewModel_SaveAndReset_SyncsServerDbAndReportsExpectedStatusMessages()
    {
        byte[] statsBytes = BuildStatsDatBytes(["spell_damage_+%", "base_maximum_mana", "cast_speed_+%"]);
        byte[] passivesBytes = BuildPassiveSkillsDatBytes(
        [
            new PassiveSeedRow(100, "spell_damage721", "Spell Damage and Mana", IsNotable: true, Stats: [(0, 16), (1, 20)]),
        ]);
        byte[] psgBytes = BuildPsgBytes([100u]);

        // 1. Offline mode (no --server-db): client-tooltip-only notice
        using (var archiveOffline = new InMemoryArchive
        {
            ["metadata/passiveskillgraph.psg"] = psgBytes,
            [DataTableService.StatsDatPath] = statsBytes,
            [DataTableService.PassiveSkillsDatPath] = passivesBytes,
        })
        using (var wsOffline = new EditorWorkspace(Path.Combine(_tempDir, "ws-offline"), archiveOffline, allowWrites: true))
        using (var assetsOffline = new AssetService(wsOffline))
        {
            var vmOffline = new GraphViewModel(assetsOffline, static () => { });
            vmOffline.LoadGraphByPath("metadata/passiveskillgraph.psg");
            Assert.True(vmOffline.SelectNode("100"));
            vmOffline.EditablePassiveName = "Offline Rename";
            vmOffline.SavePassiveEffectCommand.Execute(null);

            Assert.Equal(
                "Saved PassiveSkills.datc64 (client tooltip only — launch with --server-db / -Live to sync server stats).",
                vmOffline.PassiveEffectStatusMessage);
        }

        // 2. Live server-db mode: saves PassiveSkills.datc64 + syncs SQLite + restores both on Reset
        string dbPath = Path.Combine(_tempDir, "live-client.db");
        CreateTestServerDb(
            dbPath,
            stats: [(0, "spell_damage_+%"), (1, "base_maximum_mana"), (2, "cast_speed_+%")],
            passives: [(0, 100, "spell_damage721", "Spell Damage and Mana", "[0,1]", 16, 20, 0, 0, 0)]);

        using var archiveLive = new InMemoryArchive
        {
            ["metadata/passiveskillgraph.psg"] = psgBytes,
            [DataTableService.StatsDatPath] = statsBytes,
            [DataTableService.PassiveSkillsDatPath] = passivesBytes,
        };
        using var wsLive = new EditorWorkspace(_workspaceDir, archiveLive, allowWrites: true);
        using var assetsLive = new AssetService(wsLive);
        var serverSync = new ServerPassiveSyncService(dbPath, _workspaceDir);
        var vmLive = new GraphViewModel(assetsLive, static () => { }, serverPassiveSync: serverSync);

        vmLive.LoadGraphByPath("metadata/passiveskillgraph.psg");
        Assert.True(vmLive.SelectNode("100"));
        vmLive.EditablePassiveName = "Synced Spell Power";
        vmLive.PassiveStatEntries[0].ValueText = "50";
        vmLive.NewStatIdInput = "cast_speed_+%";
        vmLive.NewStatValueInput = "15";
        vmLive.AddPassiveStatCommand.Execute(null);
        vmLive.SavePassiveEffectCommand.Execute(null);

        Assert.Equal(
            "Saved PassiveSkills.datc64 + synced server live-client.db. Restart Server + Client to apply in-game.",
            vmLive.PassiveEffectStatusMessage);

        PassiveDbRow syncedRow = ReadPassiveRow(dbPath, 100);
        Assert.Equal("Synced Spell Power", syncedRow.Name);
        Assert.Equal("[0,1,2]", syncedRow.Stats);
        Assert.Equal(50, syncedRow.Stat1Value);
        Assert.Equal(20, syncedRow.Stat2Value);
        Assert.Equal(15, syncedRow.Stat3Value);

        // Reset restores BOTH PassiveSkills.datc64 AND server DB row
        vmLive.ResetPassiveSkillsToDefaultCommand.Execute(null);
        Assert.False(wsLive.WorkspaceFileExists(DataTableService.PassiveSkillsDatPath));
        PassiveDbRow restoredRow = ReadPassiveRow(dbPath, 100);
        Assert.Equal("Spell Damage and Mana", restoredRow.Name);
        Assert.Equal("[0,1]", restoredRow.Stats);
        Assert.Equal(16, restoredRow.Stat1Value);
        Assert.Equal(20, restoredRow.Stat2Value);
        Assert.Equal(0, restoredRow.Stat3Value);
    }

    [Fact]
    public void GraphViewModel_ToolbarResetToDefault_OnPsg_PreservesSelectedNode_AndResetsPsgPassiveSkillsAndServerDb()
    {
        const string psgPath = "metadata/passiveskillgraph.psg";
        byte[] statsBytes = BuildStatsDatBytes(["spell_damage_+%", "base_maximum_mana", "cast_speed_+%"]);
        byte[] passivesBytes = BuildPassiveSkillsDatBytes(
        [
            new PassiveSeedRow(100, "spell_damage721", "Spell Damage and Mana", IsNotable: true, Stats: [(0, 16), (1, 20)]),
            new PassiveSeedRow(200, "life_small1", "Life", IsNotable: false, Stats: [(1, 12)]),
        ]);
        byte[] psgBytes = BuildPsgBytes([100u, 200u]);

        string dbPath = Path.Combine(_tempDir, "toolbar-reset-client.db");
        CreateTestServerDb(
            dbPath,
            stats: [(0, "spell_damage_+%"), (1, "base_maximum_mana"), (2, "cast_speed_+%")],
            passives:
            [
                (0, 100, "spell_damage721", "Spell Damage and Mana", "[0,1]", 16, 20, 0, 0, 0),
                (1, 200, "life_small1", "Life", "[1]", 12, 0, 0, 0, 0),
            ]);

        using var archive = new InMemoryArchive
        {
            [psgPath] = psgBytes,
            [DataTableService.StatsDatPath] = statsBytes,
            [DataTableService.PassiveSkillsDatPath] = passivesBytes,
        };
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);
        var serverSync = new ServerPassiveSyncService(dbPath, _workspaceDir);
        var vm = new GraphViewModel(assets, static () => { }, serverPassiveSync: serverSync);

        // Simulate Avalonia ListBox TwoWay SelectedItem behavior when GraphAssets[idx] is replaced.
        vm.GraphAssets.CollectionChanged += (_, args) =>
        {
            if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Replace)
            {
                vm.SelectedGraphAsset = null;
            }
        };

        vm.LoadGraphByPath(psgPath);
        Assert.True(vm.SelectNode("100"));
        Assert.False(vm.CanResetToDefault);
        Assert.False(vm.CanResetPassiveSkillsToDefault);

        // 1. Modify BOTH .psg layout (add node 300) AND PassiveSkills.datc64 + server client.db
        vm.NewNodeIdInput = "300";
        vm.AddNode();
        vm.SaveToWorkspace();
        Assert.True(vm.SelectNode("100"));
        Assert.Equal(3, vm.Nodes.Count);
        Assert.True(ws.WorkspaceFileExists(psgPath));

        vm.EditablePassiveName = "Overpowered Spell Surge";
        vm.PassiveStatEntries[0].ValueText = "99";
        vm.SavePassiveEffectCommand.Execute(null);

        Assert.True(ws.WorkspaceFileExists(DataTableService.PassiveSkillsDatPath));
        Assert.True(vm.CanResetToDefault);
        Assert.True(vm.CanResetPassiveSkillsToDefault);
        Assert.Equal("Overpowered Spell Surge", ReadPassiveRow(dbPath, 100).Name);

        // 2. Right-panel Reset PassiveSkills.datc64 resets only PassiveSkills + server DB, keeps .psg layout and SelectedNode
        vm.ResetPassiveSkillsToDefaultCommand.Execute(null);
        Assert.NotNull(vm.SelectedNode);
        Assert.Equal("100", vm.SelectedNode!.Id);
        Assert.Equal("Spell Damage and Mana", vm.EditablePassiveName);
        Assert.Equal("16", vm.PassiveStatEntries[0].ValueText);
        Assert.Equal("Spell Damage and Mana", ReadPassiveRow(dbPath, 100).Name);
        Assert.False(ws.WorkspaceFileExists(DataTableService.PassiveSkillsDatPath));
        Assert.True(ws.WorkspaceFileExists(psgPath));
        Assert.Equal(3, vm.Nodes.Count);
        Assert.False(vm.CanResetPassiveSkillsToDefault);
        Assert.True(vm.CanResetToDefault); // .psg still has a workspace override

        // 3. Re-edit PassiveSkills.datc64 + server DB so BOTH are modified again, then run toolbar ResetToDefault()
        vm.EditablePassiveName = "Dual Edit Surge";
        vm.PassiveStatEntries[0].ValueText = "77";
        vm.SavePassiveEffectCommand.Execute(null);
        Assert.True(vm.CanResetToDefault);
        Assert.True(vm.CanResetPassiveSkillsToDefault);

        vm.ResetToDefaultCommand.Execute(null);

        // Both .psg and PassiveSkills.datc64 + server DB are back to stock
        Assert.False(ws.WorkspaceFileExists(psgPath));
        Assert.False(ws.WorkspaceFileExists(DataTableService.PassiveSkillsDatPath));
        Assert.Equal(2, vm.Nodes.Count);
        Assert.DoesNotContain(vm.Nodes, n => n.Id == "300");
        PassiveDbRow restoredAfterToolbarReset = ReadPassiveRow(dbPath, 100);
        Assert.Equal("Spell Damage and Mana", restoredAfterToolbarReset.Name);
        Assert.Equal(16, restoredAfterToolbarReset.Stat1Value);

        // SelectedNode is preserved and Passive Effect inspector is refreshed
        Assert.NotNull(vm.SelectedNode);
        Assert.Equal("100", vm.SelectedNode!.Id);
        Assert.True(vm.SelectedNode.IsSelected);
        Assert.Equal("Spell Damage and Mana", vm.SelectedNode.Label);
        Assert.Equal("Spell Damage and Mana", vm.EditablePassiveName);
        Assert.Equal("16", vm.PassiveStatEntries[0].ValueText);
        Assert.False(vm.CanResetToDefault);
        Assert.False(vm.ResetToDefaultCommand.CanExecute(null));
        Assert.False(vm.CanResetPassiveSkillsToDefault);
        Assert.False(vm.ResetPassiveSkillsToDefaultCommand.CanExecute(null));

        // 4. Restore revision from History also preserves SelectedNode
        Assert.NotEmpty(vm.Revisions);
        vm.SelectedRevision = vm.Revisions[0];
        vm.RestoreRevisionCommand.Execute(null);
        Assert.NotNull(vm.SelectedNode);
        Assert.Equal("100", vm.SelectedNode!.Id);
        Assert.Equal(3, vm.Nodes.Count);
    }

    [Fact]
    public void GraphViewModel_ToolbarCanResetToDefault_IsTrueWhenOnlyPassiveSkillsModified_AndResetsItPreservingSelection()
    {
        const string psgPath = "metadata/passiveskillgraph.psg";
        byte[] statsBytes = BuildStatsDatBytes(["spell_damage_+%", "base_maximum_mana"]);
        byte[] passivesBytes = BuildPassiveSkillsDatBytes(
        [
            new PassiveSeedRow(100, "spell_damage721", "Spell Damage and Mana", IsNotable: true, Stats: [(0, 16), (1, 20)]),
        ]);
        byte[] psgBytes = BuildPsgBytes([100u]);

        string dbPath = Path.Combine(_tempDir, "passive-only-client.db");
        CreateTestServerDb(
            dbPath,
            stats: [(0, "spell_damage_+%"), (1, "base_maximum_mana")],
            passives: [(0, 100, "spell_damage721", "Spell Damage and Mana", "[0,1]", 16, 20, 0, 0, 0)]);

        using var archive = new InMemoryArchive
        {
            [psgPath] = psgBytes,
            [DataTableService.StatsDatPath] = statsBytes,
            [DataTableService.PassiveSkillsDatPath] = passivesBytes,
        };
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);
        using var mainVm = new MainWindowViewModel(assets, serverDbPath: dbPath);

        mainVm.ActiveSection = EditorWorkspaceSection.GraphsLayouts;
        GraphViewModel vm = mainVm.GraphEditor;
        vm.LoadGraphByPath(psgPath);
        Assert.True(vm.SelectNode("100"));

        Assert.False(ws.WorkspaceFileExists(psgPath));
        Assert.False(vm.CanResetToDefault);
        Assert.False(mainVm.CanResetActiveToDefault);

        // Edit ONLY PassiveSkills.datc64 (do NOT touch .psg)
        vm.EditablePassiveName = "Passive Only Edit";
        vm.PassiveStatEntries[0].ValueText = "33";
        vm.SavePassiveEffectCommand.Execute(null);

        Assert.False(ws.WorkspaceFileExists(psgPath));
        Assert.True(ws.WorkspaceFileExists(DataTableService.PassiveSkillsDatPath));
        Assert.True(vm.CanResetPassiveSkillsToDefault);
        Assert.True(vm.CanResetToDefault);
        Assert.True(vm.ResetToDefaultCommand.CanExecute(null));
        Assert.True(mainVm.CanResetActiveToDefault);
        Assert.True(mainVm.ResetActiveToDefaultCommand.CanExecute(null));

        // Execute toolbar Reset to Default (via MainWindowViewModel)
        mainVm.ResetActiveToDefaultCommand.Execute(null);

        Assert.False(ws.WorkspaceFileExists(DataTableService.PassiveSkillsDatPath));
        Assert.Equal("Spell Damage and Mana", ReadPassiveRow(dbPath, 100).Name);
        Assert.Equal(16, ReadPassiveRow(dbPath, 100).Stat1Value);
        Assert.NotNull(vm.SelectedNode);
        Assert.Equal("100", vm.SelectedNode!.Id);
        Assert.Equal("Spell Damage and Mana", vm.EditablePassiveName);
        Assert.Equal("16", vm.PassiveStatEntries[0].ValueText);
        Assert.False(vm.CanResetPassiveSkillsToDefault);
        Assert.False(vm.CanResetToDefault);
        Assert.False(mainVm.CanResetActiveToDefault);
    }

    // -------------------------------------------------------------------------
    // CLI Parsing & Isolated Server Restart Tests
    // -------------------------------------------------------------------------

    [Fact]
    public void Program_ParseArgs_ParsesServerDbAndServerRestartFlags()
    {
        string[] args =
        [
            "--workspace", @"C:\scratch\workspace",
            "--server-db", @"C:\scratch\live-server\data\client.db",
            "--server-restart-script", @"C:\scratch\live-server\restart-gateway.ps1",
            "--server-restart-workdir", @"C:\scratch\live-server",
            "--server-gateway-port", "29400",
        ];

        EditorStartupOptions opts = LocalExile.Editor.App.Program.ParseArgs(args);

        Assert.Equal(@"C:\scratch\live-server\data\client.db", opts.ServerDb);
        Assert.Equal(@"C:\scratch\live-server\restart-gateway.ps1", opts.ServerRestartScript);
        Assert.Equal(@"C:\scratch\live-server", opts.ServerRestartWorkdir);
        Assert.Equal(29400, opts.ServerGatewayPort);
    }

    [Fact]
    public async Task LiveBridgeViewModel_RestartServer_RunsScript_RefreshesToken_WaitsForPortAndHealth()
    {
        int rpcPort = GetFreeLoopbackPort();
        string tokenFile = Path.Combine(_tempDir, "gateway-rpc.token");
        File.WriteAllText(tokenFile, "old-token-before-restart", Encoding.ASCII);

        const string newToken = "fresh-token-after-restart";
        using var rpcServer = new StubHealthHttpServer(rpcPort, newToken);

        string scriptPath = Path.Combine(_tempDir, "restart-isolated-gateway.ps1");
        var runner = new FakeServerRestartRunner
        {
            ExistingFiles = { scriptPath },
            GatewayPortListening = true,
            OnRunScript = () =>
            {
                File.WriteAllText(tokenFile, newToken, Encoding.ASCII);
                return new ServerRestartRunResult(0, "Restarted isolated Gateway (pid 55555).");
            },
        };

        var cfg = new ServerRestartConfig(
            RestartScriptPath: scriptPath,
            WorkingDirectory: _tempDir,
            GatewayPort: 29400);

        var liveOpts = new LiveMcpOptions(
            ServerUrl: $"http://127.0.0.1:{rpcPort}",
            ServerTokenFile: tokenFile,
            SearchDirectory: _workspaceDir,
            AllowWrites: true);

        using var vm = new LiveBridgeViewModel(
            liveOpts,
            allowWrites: true,
            serverRestartConfig: cfg,
            serverRestartRunner: runner);

        Assert.True(vm.CanRestartServer);
        bool ok = await vm.RestartServerAsync(healthTimeout: TimeSpan.FromSeconds(3));

        Assert.True(ok);
        Assert.Equal(1, runner.RunCount);
        Assert.Equal(scriptPath, runner.LastScriptPath);
        Assert.True(vm.IsServerConnected);
        Assert.Equal(newToken, vm.ServerTokenText);
        Assert.Contains("Server restarted", vm.StatusMessage);
    }

    [Fact]
    public async Task OsServerRestartRunner_RunRestartScriptAsync_ReturnsPromptlyWhenScriptSpawnsDetachedChildProcess()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string childPidFile = Path.Combine(_tempDir, "detached-child.pid");
        string scriptPath = Path.Combine(_tempDir, "spawn-detached-child.ps1");
        // Spawn a child process that inherits handles and sleeps for 12s while the script exits immediately.
        string scriptBody =
            $"$p = Start-Process -FilePath 'powershell.exe' -ArgumentList '-NoProfile','-NonInteractive','-WindowStyle','Hidden','-Command','Start-Sleep -Seconds 12' -WindowStyle Hidden -PassThru\r\n" +
            $"Set-Content -LiteralPath '{childPidFile.Replace("'", "''")}' -Value $p.Id -Encoding ASCII\r\n" +
            "Write-Output \"Restarted detached child pid=$($p.Id)\"\r\n" +
            "exit 0\r\n";
        File.WriteAllText(scriptPath, scriptBody, Encoding.UTF8);

        int? spawnedPid = null;
        try
        {
            var sw = Stopwatch.StartNew();
            ServerRestartRunResult result = await OsServerRestartRunner.Instance
                .RunRestartScriptAsync(scriptPath, _tempDir);
            sw.Stop();

            if (File.Exists(childPidFile)
                && int.TryParse(File.ReadAllText(childPidFile).Trim(), out int parsedPid))
            {
                spawnedPid = parsedPid;
            }

            Assert.Equal(0, result.ExitCode);
            Assert.Contains("Restarted detached child", result.Output);
            Assert.True(
                sw.Elapsed < TimeSpan.FromSeconds(8),
                $"RunRestartScriptAsync hung waiting for detached child pipe handles (elapsed: {sw.Elapsed.TotalSeconds:0.0}s).");
        }
        finally
        {
            if (spawnedPid.HasValue)
            {
                try
                {
                    using Process child = Process.GetProcessById(spawnedPid.Value);
                    if (!child.HasExited)
                    {
                        child.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                    // Child already exited.
                }
            }
        }
    }

    [Fact]
    public async Task MainWindowViewModel_RestartServerCommand_ReEnablesCanExecuteAfterCompletion()
    {
        int rpcPort = GetFreeLoopbackPort();
        string tokenFile = Path.Combine(_tempDir, "mainvm-gateway.token");
        const string token = "mainvm-restart-token";
        File.WriteAllText(tokenFile, token, Encoding.ASCII);

        using var rpcServer = new StubHealthHttpServer(rpcPort, token);

        string scriptPath = Path.Combine(_tempDir, "restart-mainvm-gateway.ps1");
        var runner = new FakeServerRestartRunner
        {
            ExistingFiles = { scriptPath },
            GatewayPortListening = true,
            OnRunScript = () => new ServerRestartRunResult(0, "Restarted isolated server."),
        };

        var cfg = new ServerRestartConfig(
            RestartScriptPath: scriptPath,
            WorkingDirectory: _tempDir,
            GatewayPort: 29400);

        var liveOpts = new LiveMcpOptions(
            ServerUrl: $"http://127.0.0.1:{rpcPort}",
            ServerTokenFile: tokenFile,
            SearchDirectory: _workspaceDir,
            AllowWrites: true);

        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);
        using var mainVm = new MainWindowViewModel(
            assets,
            liveOptions: liveOpts,
            serverRestartConfig: cfg,
            serverRestartRunner: runner);

        Assert.True(mainVm.CanRestartServer);
        Assert.True(mainVm.RestartServerCommand.CanExecute(null));

        // Execute RestartServerCommand twice to prove CanExecute(null) re-enables cleanly after each run.
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            var completedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnCanExecuteChanged(object? sender, EventArgs e)
            {
                if (runner.RunCount >= attempt && mainVm.RestartServerCommand.CanExecute(null))
                {
                    completedTcs.TrySetResult(true);
                }
            }

            mainVm.RestartServerCommand.CanExecuteChanged += OnCanExecuteChanged;
            try
            {
                mainVm.RestartServerCommand.Execute(null);
                Task finished = await Task.WhenAny(completedTcs.Task, Task.Delay(TimeSpan.FromSeconds(5)));
                Assert.Same(completedTcs.Task, finished);
            }
            finally
            {
                mainVm.RestartServerCommand.CanExecuteChanged -= OnCanExecuteChanged;
            }

            Assert.Equal(attempt, runner.RunCount);
            Assert.True(mainVm.CanRestartServer);
            Assert.True(mainVm.RestartServerCommand.CanExecute(null));
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private sealed record PassiveDbRow(
        string? Name,
        string? Stats,
        int? Stat1Value,
        int? Stat2Value,
        int? Stat3Value,
        int? Stat4Value,
        int? Stat5Value);

    private static void CreateTestServerDb(
        string dbPath,
        IReadOnlyList<(int Row, string Id)> stats,
        IReadOnlyList<(int Row, int GraphId, string Id, string Name, string StatsJson, int V1, int V2, int V3, int V4, int V5)> passives)
    {
        var csb = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false };
        using var conn = new SqliteConnection(csb.ToString());
        conn.Open();

        using (SqliteCommand cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE "Stats" (
                    "_row" INTEGER PRIMARY KEY,
                    "Id" TEXT
                );
                CREATE TABLE "PassiveSkills" (
                    "_row" INTEGER PRIMARY KEY,
                    "Id" TEXT,
                    "Stats" JSON,
                    "Stat1Value" INTEGER,
                    "Stat2Value" INTEGER,
                    "Stat3Value" INTEGER,
                    "Stat4Value" INTEGER,
                    "Stat5Value" INTEGER,
                    "PassiveSkillGraphId" INTEGER,
                    "Name" TEXT
                );
                """;
            cmd.ExecuteNonQuery();
        }

        foreach ((int row, string id) in stats)
        {
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO \"Stats\" (\"_row\", \"Id\") VALUES ($r, $id);";
            cmd.Parameters.AddWithValue("$r", row);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }

        foreach (var p in passives)
        {
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO "PassiveSkills"
                    ("_row", "Id", "Stats", "Stat1Value", "Stat2Value", "Stat3Value", "Stat4Value", "Stat5Value", "PassiveSkillGraphId", "Name")
                VALUES ($row, $id, $stats, $v1, $v2, $v3, $v4, $v5, $gid, $name);
                """;
            cmd.Parameters.AddWithValue("$row", p.Row);
            cmd.Parameters.AddWithValue("$id", p.Id);
            cmd.Parameters.AddWithValue("$stats", p.StatsJson);
            cmd.Parameters.AddWithValue("$v1", p.V1);
            cmd.Parameters.AddWithValue("$v2", p.V2);
            cmd.Parameters.AddWithValue("$v3", p.V3);
            cmd.Parameters.AddWithValue("$v4", p.V4);
            cmd.Parameters.AddWithValue("$v5", p.V5);
            cmd.Parameters.AddWithValue("$gid", p.GraphId);
            cmd.Parameters.AddWithValue("$name", p.Name);
            cmd.ExecuteNonQuery();
        }
    }

    private static PassiveDbRow ReadPassiveRow(string dbPath, int graphId)
    {
        var csb = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        using var conn = new SqliteConnection(csb.ToString());
        conn.Open();

        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT "Name", "Stats", "Stat1Value", "Stat2Value", "Stat3Value", "Stat4Value", "Stat5Value"
            FROM "PassiveSkills"
            WHERE "PassiveSkillGraphId" = $gid;
            """;
        cmd.Parameters.AddWithValue("$gid", graphId);

        using SqliteDataReader r = cmd.ExecuteReader();
        Assert.True(r.Read());
        return new PassiveDbRow(
            r.IsDBNull(0) ? null : r.GetString(0),
            r.IsDBNull(1) ? null : r.GetString(1),
            r.IsDBNull(2) ? null : r.GetInt32(2),
            r.IsDBNull(3) ? null : r.GetInt32(3),
            r.IsDBNull(4) ? null : r.GetInt32(4),
            r.IsDBNull(5) ? null : r.GetInt32(5),
            r.IsDBNull(6) ? null : r.GetInt32(6));
    }

    private sealed record PassiveSeedRow(
        ushort GraphId,
        string Id,
        string Name,
        bool IsNotable,
        IReadOnlyList<(int StatRowIndex, int Value)> Stats);

    private static byte[] BuildStatsDatBytes(IReadOnlyList<string> statIds)
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().Tables["Stats"];
        Dat64ColumnSchema idCol = schema.Columns.Single(static c => c.Name == "Id");

        byte[] sentinel = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(sentinel, Dat64Table.Sentinel);
        var emptyTable = new Dat64Table(0, schema.RowStride, [], sentinel, utf32Strings: false);
        var patcher = new Dat64TablePatcher(emptyTable);

        foreach (string statId in statIds)
        {
            byte[] row = patcher.CreateBlankRow(schema);
            patcher.SetStringFresh(row, idCol.Offset, statId);
            patcher.AppendRow(row);
        }

        return patcher.BuildAndVerify().Serialize();
    }

    private static byte[] BuildPassiveSkillsDatBytes(IReadOnlyList<PassiveSeedRow> rows)
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().Tables["PassiveSkills"];
        Dat64ColumnSchema idCol = schema.Columns.Single(static c => c.Name == "Id");
        Dat64ColumnSchema nameCol = schema.Columns.Single(static c => c.Name == "Name");
        Dat64ColumnSchema gidCol = schema.Columns.Single(static c => c.Name == "PassiveSkillGraphId");
        Dat64ColumnSchema statsCol = schema.Columns.Single(static c => c.Name == "Stats");
        Dat64ColumnSchema notableCol = schema.Columns.Single(static c => c.Name == "IsNotable");
        Dat64ColumnSchema[] valCols =
        [
            schema.Columns.Single(static c => c.Name == "Stat1Value"),
            schema.Columns.Single(static c => c.Name == "Stat2Value"),
            schema.Columns.Single(static c => c.Name == "Stat3Value"),
            schema.Columns.Single(static c => c.Name == "Stat4Value"),
            schema.Columns.Single(static c => c.Name == "Stat5Value"),
        ];

        byte[] sentinel = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(sentinel, Dat64Table.Sentinel);
        var emptyTable = new Dat64Table(0, schema.RowStride, [], sentinel, utf32Strings: false);
        var patcher = new Dat64TablePatcher(emptyTable);

        foreach (PassiveSeedRow seed in rows)
        {
            byte[] row = patcher.CreateBlankRow(schema);
            patcher.SetStringFresh(row, idCol.Offset, seed.Id);
            patcher.SetStringFresh(row, nameCol.Offset, seed.Name);
            Dat64TablePatcher.WriteUInt16(row, gidCol.Offset, seed.GraphId);
            Dat64TablePatcher.WriteBool(row, notableCol.Offset, seed.IsNotable);

            ulong[] statRowIndices = seed.Stats.Select(static s => (ulong)s.StatRowIndex).ToArray();
            patcher.SetForeignRowArray(row, statsCol.Offset, statRowIndices);
            for (int i = 0; i < seed.Stats.Count && i < valCols.Length; i++)
            {
                Dat64TablePatcher.WriteInt32(row, valCols[i].Offset, seed.Stats[i].Value);
            }

            patcher.AppendRow(row);
        }

        return patcher.BuildAndVerify().Serialize();
    }

    private static byte[] BuildPsgBytes(uint[] nodeIds)
    {
        var nodes = new List<PassiveSkillGraphNode>();
        for (int i = 0; i < nodeIds.Length; i++)
        {
            uint[] conns = i + 1 < nodeIds.Length ? [nodeIds[i + 1]] : [];
            nodes.Add(new PassiveSkillGraphNode(nodeIds[i], (uint)(i % 4), (uint)i, conns));
        }

        var doc = new PassiveSkillGraphDocument(
            Version: 3,
            Kind: 0,
            Orbits: [1, 6, 12, 12, 40],
            Roots: [],
            Groups: [new PassiveSkillGraphGroup(120f, -80f, 0u, 0u, 0, nodes)]);
        return PassiveSkillGraphCodec.Instance.Write(doc);
    }

    private sealed class FakeServerRestartRunner : IServerRestartRunner
    {
        public HashSet<string> ExistingFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool GatewayPortListening { get; set; }
        public Func<ServerRestartRunResult>? OnRunScript { get; set; }
        public int RunCount { get; private set; }
        public string? LastScriptPath { get; private set; }

        public bool FileExists(string path) => ExistingFiles.Contains(path);

        public Task<ServerRestartRunResult> RunRestartScriptAsync(
            string scriptPath,
            string? workingDirectory,
            CancellationToken ct = default)
        {
            RunCount++;
            LastScriptPath = scriptPath;
            return Task.FromResult(OnRunScript is not null ? OnRunScript() : new ServerRestartRunResult(0, "OK"));
        }

        public Task<bool> IsLoopbackPortListeningAsync(int port, CancellationToken ct = default)
            => Task.FromResult(GatewayPortListening);
    }

    private static int GetFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class StubHealthHttpServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly string _expectedToken;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loopTask;

        public StubHealthHttpServer(int port, string expectedToken)
        {
            _expectedToken = expectedToken;
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
            _loopTask = Task.Run(ServeLoopAsync);
        }

        private async Task ServeLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient? client = null;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                    using (client)
                    using (NetworkStream stream = client.GetStream())
                    using (var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true))
                    {
                        string? reqLine = await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                        if (string.IsNullOrEmpty(reqLine))
                        {
                            continue;
                        }

                        string? authHeader = null;
                        string? line;
                        while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false)))
                        {
                            if (line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
                            {
                                authHeader = line["Authorization:".Length..].Trim();
                            }
                        }

                        bool authorized = string.Equals(authHeader, $"Bearer {_expectedToken}", StringComparison.Ordinal);
                        string body = authorized ? "{\"status\":\"ok\"}" : "{\"error\":\"unauthorized\"}";
                        byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
                        string statusLine = authorized ? "HTTP/1.1 200 OK" : "HTTP/1.1 401 Unauthorized";
                        string header = $"{statusLine}\r\nContent-Type: application/json\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
                        byte[] headerBytes = Encoding.ASCII.GetBytes(header);
                        await stream.WriteAsync(headerBytes, _cts.Token).ConfigureAwait(false);
                        await stream.WriteAsync(bodyBytes, _cts.Token).ConfigureAwait(false);
                        await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    client?.Dispose();
                }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { /* ignore */ }
            try { _loopTask.Wait(500); } catch { /* ignore */ }
            _cts.Dispose();
        }
    }

    private sealed class InMemoryArchive : IGameArchiveReader
    {
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.OrdinalIgnoreCase);

        public byte[] this[string path]
        {
            set => _files[path.Replace('\\', '/')] = value;
        }

        public int FileCount => _files.Count;
        public bool FileExists(string virtualPath) => _files.ContainsKey(virtualPath.Replace('\\', '/'));

        public bool TryReadFile(string virtualPath, out byte[] data)
        {
            if (_files.TryGetValue(virtualPath.Replace('\\', '/'), out byte[]? found))
            {
                data = found.ToArray();
                return true;
            }

            data = [];
            return false;
        }

        public byte[] ReadFile(string virtualPath)
            => TryReadFile(virtualPath, out byte[] data) ? data : throw new FileNotFoundException(virtualPath);

        public IReadOnlyList<string> ListPaths(string? prefix = null)
        {
            if (string.IsNullOrWhiteSpace(prefix))
            {
                return _files.Keys.ToList();
            }

            string norm = prefix.Replace('\\', '/').TrimStart('/');
            return _files.Keys.Where(k => k.StartsWith(norm, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        public void Dispose() { }
    }
}
