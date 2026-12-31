using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.LiveMcp;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class LiveBridgeInspectorTests : IDisposable
{
    private readonly MockLoopbackLiveServer _gatewayServer;

    public LiveBridgeInspectorTests()
    {
        _gatewayServer = new MockLoopbackLiveServer("inspector-server-token-0123456789");
    }

    public void Dispose()
    {
        _gatewayServer.Dispose();
    }

    [Fact]
    public async Task LiveBridgeInspector_RefreshesPlayersEntitiesBuffsAndStats()
    {
        var opts = new LiveMcpOptions(
            ServerUrl: _gatewayServer.BaseUrl,
            ServerToken: _gatewayServer.BearerToken);
        using var vm = new LiveBridgeViewModel(opts, allowWrites: false);

        // 1. Refresh players from GET /areas
        await vm.RefreshPlayersAsync();
        Assert.Single(vm.LivePlayers);
        LivePlayerEntry player = vm.LivePlayers[0];
        Assert.Equal("1", player.EntityId);
        Assert.Equal("ExileHero", player.Name);
        Assert.Equal("1_1_town", player.WorldAreaId);
        Assert.Equal("100/100", player.LifeSummary);

        // Selecting player populates inspector filters & entity ID
        vm.SelectedLivePlayer = player;
        Assert.Equal("ExileHero", vm.InspectorPlayerFilter);
        Assert.Equal("1_1_town", vm.InspectorAreaFilter);
        Assert.Equal("1", vm.InspectorEntityId);

        // 2. Refresh entities from GET /entities with player/area query
        await vm.RefreshEntitiesAsync();
        Assert.Equal(2, vm.LiveEntities.Count);
        Assert.Contains(vm.LiveEntities, e => e.EntityId == "1" && e.Kind == "Player");
        Assert.Contains(vm.LiveEntities, e => e.EntityId == "99" && e.Kind == "Monster");
        Assert.Contains(_gatewayServer.Requests, r => r.Method == "GET" && r.RawPath == "/entities?player=ExileHero&area=1_1_town");

        // Selecting entity updates InspectorEntityId
        vm.SelectedLiveEntity = vm.LiveEntities.Single(e => e.EntityId == "1");
        Assert.Equal("1", vm.InspectorEntityId);

        // 3. Inspect entity from GET /entities/1 -> populates buffs, stats, and JSON
        await vm.InspectEntityAsync();
        Assert.Single(vm.SelectedEntityBuffs);
        Assert.Equal("flask_effect_life", vm.SelectedEntityBuffs[0].Row);
        Assert.Equal("1", vm.SelectedEntityBuffs[0].Stacks);

        Assert.Single(vm.SelectedEntityStats);
        Assert.Equal("areaWritten", vm.SelectedEntityStats[0].Group);
        Assert.Equal("maximum_life", vm.SelectedEntityStats[0].StatKey);
        Assert.Equal("100", vm.SelectedEntityStats[0].Value);
        Assert.Contains("flask_effect_life", vm.SelectedEntityDetailsJson);

        // Invalid entity ID rejected without sending HTTP request
        int reqCountBefore = _gatewayServer.Requests.Count;
        await vm.InspectEntityAsync("../health");
        Assert.Equal(reqCountBefore, _gatewayServer.Requests.Count);
        Assert.Contains("valid Entity ID", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LiveBridgeStageSql_DryRunAllowedInReadOnly_ApplyRequiresWritesAndSafeSql()
    {
        var opts = new LiveMcpOptions(
            ServerUrl: _gatewayServer.BaseUrl,
            ServerToken: _gatewayServer.BearerToken);

        // Read-only mode: Dry-run allowed, Apply blocked before HTTP
        using (var roVm = new LiveBridgeViewModel(opts, allowWrites: false))
        {
            Assert.True(roVm.DryRunStageSqlCommand.CanExecute(null));
            Assert.False(roVm.ApplyStageSqlCommand.CanExecute(null));

            roVm.StageSqlText = "UPDATE items SET name='DryTest' WHERE id=1;";
            HotReloadOutcome dryOutcome = await roVm.StageSqlAsync(dryRun: true);
            Assert.True(dryOutcome.Ok);
            Assert.False(dryOutcome.ReloadedLive);
            Assert.Contains("\"dryRun\": true", roVm.StageSqlResultText);

            int reqCountBefore = _gatewayServer.Requests.Count;
            HotReloadOutcome blockedApply = await roVm.StageSqlAsync(dryRun: false);
            Assert.False(blockedApply.Ok);
            Assert.Contains(EditorErrorCodes.ReadOnlyMode, blockedApply.Message);
            Assert.Equal(reqCountBefore, _gatewayServer.Requests.Count);
        }

        // Write mode: unsafe SQL blocked before HTTP; safe SQL applies & reloads
        using (var rwVm = new LiveBridgeViewModel(opts, allowWrites: true))
        {
            Assert.True(rwVm.ApplyStageSqlCommand.CanExecute(null));

            int reqCountBefore = _gatewayServer.Requests.Count;
            rwVm.StageSqlText = "DROP TABLE items;";
            HotReloadOutcome unsafeOutcome = await rwVm.StageSqlAsync(dryRun: true);
            Assert.False(unsafeOutcome.Ok);
            Assert.Contains(EditorErrorCodes.SqlUnsafe, unsafeOutcome.Message);
            Assert.Equal(reqCountBefore, _gatewayServer.Requests.Count);

            rwVm.StageSqlText = "UPDATE items SET name='Applied' WHERE id=1;";
            rwVm.StageSqlReloadAfterApply = true;
            HotReloadOutcome applyOutcome = await rwVm.StageSqlAsync(dryRun: false);
            Assert.True(applyOutcome.Ok);
            Assert.True(applyOutcome.ReloadedLive);
            Assert.Contains("\"reloaded\": true", rwVm.StageSqlResultText);
        }
    }
}
