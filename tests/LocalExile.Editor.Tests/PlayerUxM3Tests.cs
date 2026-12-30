using System.Text;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class PlayerUxM3Tests : IDisposable
{
    private readonly string _workspaceDir;

    public PlayerUxM3Tests()
    {
        _workspaceDir = Path.Combine(Path.GetTempPath(), "le-editor-m3-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workspaceDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspaceDir))
        {
            try { Directory.Delete(_workspaceDir, recursive: true); } catch { /* ignore */ }
        }
    }

    private const string SampleStatDescriptions = """
        description
        	1 base_maximum_life
        	1
        		# "{0:+d} to maximum Life"

        description
        	1 maximum_life_+%
        	2
        		1|# "{0}% increased maximum Life"
        		#|-1 "{0}% reduced maximum Life" negate 1

        description
        	1 fire_damage_+%
        	2
        		1|# "{0}% increased Fire Damage"
        		#|-1 "{0}% reduced Fire Damage" negate 1

        description
        	1 base_movement_velocity_+%
        	2
        		1|# "{0}% increased Movement Speed"
        		#|-1 "{0}% reduced Movement Speed" negate 1
        """;

    [Fact]
    public void StatDescriptionService_ParsesFormatsAndSearchesPlainEnglish()
    {
        using var archive = new InMemoryArchive
        {
            [StatDescriptionService.DefaultStatDescriptionsPath] = Encoding.UTF8.GetBytes(SampleStatDescriptions),
        };
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        var svc = new StatDescriptionService(ws);

        Assert.Equal("+50 to maximum Life", svc.FormatStat("base_maximum_life", 50));
        Assert.Equal("10% increased maximum Life", svc.FormatStat("maximum_life_+%", 10));
        Assert.Equal("15% reduced maximum Life", svc.FormatStat("maximum_life_+%", -15));
        Assert.Equal("25% increased Fire Damage", svc.FormatStat("fire_damage_+%", 25));

        // Unknown stat falls back gracefully to readable humanized form.
        string fallback = svc.FormatStat("custom_chaos_resistance_+%", 30);
        Assert.Contains("30", fallback);
        Assert.Contains("Chaos Resistance", fallback, StringComparison.OrdinalIgnoreCase);

        // Plain-English search matches both human descriptions and internal IDs.
        var catalog = new List<StatCatalogEntry>
        {
            new(0, "base_maximum_life", null),
            new(1, "maximum_life_+%", null),
            new(2, "fire_damage_+%", null),
            new(3, "base_movement_velocity_+%", null),
        };

        IReadOnlyList<StatSearchResult> lifeResults = svc.SearchStats("maximum life", catalog);
        Assert.NotEmpty(lifeResults);
        Assert.Contains(lifeResults, r => r.StatId == "base_maximum_life");
        Assert.Contains(lifeResults, r => r.StatId == "maximum_life_+%");

        IReadOnlyList<StatSearchResult> moveResults = svc.SearchStats("movement speed", catalog);
        Assert.Single(moveResults);
        Assert.Equal("base_movement_velocity_+%", moveResults[0].StatId);

        IReadOnlyList<StatSearchResult> fireResults = svc.SearchStats("fire damage", catalog);
        Assert.Single(fireResults);
        Assert.Equal("fire_damage_+%", fireResults[0].StatId);
    }

    [Fact]
    public void StatDescriptionService_FallsBackCleanlyWhenDescriptionFilesAbsent()
    {
        using var archive = new InMemoryArchive();
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        var svc = new StatDescriptionService(ws);

        string formatted = svc.FormatStat("base_maximum_life", 42);
        Assert.Contains("42", formatted);
        Assert.Contains("maximum life", formatted, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WorkspaceSnapshotService_CreateListRestoreDeleteAndResetAllToStock()
    {
        using var archive = new InMemoryArchive
        {
            ["metadata/test.txt"] = Encoding.UTF8.GetBytes("stock-content"),
        };
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);

        // Write override v1 and create snapshot.
        ws.WriteAtomic("metadata/test.txt", Encoding.UTF8.GetBytes("override-v1"));
        ws.WriteAtomic("metadata/custom_extra.txt", Encoding.UTF8.GetBytes("extra-v1"));

        WorkspaceSnapshotInfo snap1 = assets.Snapshots.CreateSnapshot("Before Boss Rebalance", "Initial pass");
        Assert.Equal("Before Boss Rebalance", snap1.Name);
        Assert.Equal(2, snap1.FileCount);

        // Snapshots directory must be excluded from VFS listing and preflight!
        IReadOnlyList<WorkspaceFileEntry> listed = ws.ListFiles(limit: 500, includeStock: false);
        Assert.DoesNotContain(listed, e => e.VirtualPath.Contains(EditorWorkspace.SnapshotsDirectoryName, StringComparison.OrdinalIgnoreCase));
        PreflightReport preflight = assets.Preflight.ValidateWorkspace();
        Assert.True(preflight.Ok);

        // List snapshots returns snap1.
        IReadOnlyList<WorkspaceSnapshotInfo> list = assets.Snapshots.ListSnapshots();
        Assert.Single(list);
        Assert.Equal(snap1.Id, list[0].Id);

        // Mutate workspace to v2, then restore snap1.
        ws.WriteAtomic("metadata/test.txt", Encoding.UTF8.GetBytes("override-v2"));
        ws.WriteAtomic("metadata/only_in_v2.txt", Encoding.UTF8.GetBytes("v2-only"));

        SnapshotRestoreResult restored = assets.Snapshots.RestoreSnapshot(snap1.Id);
        Assert.Equal(snap1.Id, restored.RestoredSnapshotId);
        Assert.False(string.IsNullOrWhiteSpace(restored.PreRestoreSnapshotId));
        Assert.Equal(2, restored.FilesRestored);

        // Verify v1 content restored and v2-only file removed.
        Assert.True(ws.TryReadBytes("metadata/test.txt", out byte[] afterRestore, out _));
        Assert.Equal("override-v1", Encoding.UTF8.GetString(afterRestore));
        Assert.False(ws.TryReadBytes("metadata/only_in_v2.txt", out _, out _));

        // Safety backup snapshot exists in list now.
        Assert.True(assets.Snapshots.ListSnapshots().Count >= 2);

        // ResetAllToStock auto-snapshots current state and clears workspace overrides.
        ResetAllToStockResult reset = assets.Snapshots.ResetAllToStock();
        Assert.Equal(2, reset.FilesReset);
        Assert.False(string.IsNullOrWhiteSpace(reset.PreResetSnapshotId));
        Assert.Empty(ws.ListFiles(limit: 500, includeStock: false));

        // Stock file still resolves through archive.
        Assert.True(ws.TryReadBytes("metadata/test.txt", out byte[] stockBytes, out string source));
        Assert.Equal("stock", source);
        Assert.Equal("stock-content", Encoding.UTF8.GetString(stockBytes));

        // Delete snapshot removes it from list.
        Assert.True(assets.Snapshots.DeleteSnapshot(snap1.Id));
        Assert.DoesNotContain(assets.Snapshots.ListSnapshots(), s => s.Id == snap1.Id);
    }

    [Fact]
    public void ChangesSummary_BuildsPlainEnglishDiffsForDatPsgAndText()
    {
        byte[] statsBytes = BuildStatsDatBytes(["base_maximum_life", "fire_damage_+%"]);
        byte[] stockPassives = BuildPassiveSkillsDatBytes(
        [
            new PassiveSeedRow(100, "oak_might", "Oak's Might", IsNotable: true, Stats: [(0, 20)]),
        ]);
        byte[] stockPsg = BuildPsgBytes([100u]);

        using var archive = new InMemoryArchive
        {
            [DataTableService.StatsDatPath] = statsBytes,
            [DataTableService.PassiveSkillsDatPath] = stockPassives,
            ["metadata/passiveskillgraph.psg"] = stockPsg,
            ["metadata/notes.txt"] = Encoding.UTF8.GetBytes("line1\nline2\n"),
        };
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);

        // Modify PassiveSkills.datc64 row Stat1Value: 20 -> 200
        AssetOperationResult<PassiveSkillEffectInfo> updateRes = assets.Data.UpdatePassiveSkillEffect(
            new PassiveSkillEffectUpdateRequest(
                100u,
                "Oak's Might",
                [new PassiveStatEditItem("base_maximum_life", 200)]));
        Assert.True(updateRes.Ok, updateRes.ErrorMessage);

        // Modify PSG: add node 200 (also ensure row exists or pass pendingValidPassiveSkillIds) and connect to 100
        assets.Psg.AddNode("metadata/passiveskillgraph.psg", 200u, groupIndex: 0, orbit: 1, orbitIndex: 1, pendingValidPassiveSkillIds: new HashSet<uint> { 200u });
        assets.Psg.ConnectNodes("metadata/passiveskillgraph.psg", 200u, 100u);

        // Modify text file
        ws.WriteAtomic("metadata/notes.txt", Encoding.UTF8.GetBytes("line1\nline2\nline3\n"));

        WorkspaceChangesReport report = assets.Snapshots.BuildChangesSummary();
        Assert.Equal(3, report.TotalModifiedFiles);

        WorkspaceFileChangeSummary datSummary = report.Files.Single(f => f.VirtualPath == DataTableService.PassiveSkillsDatPath);
        Assert.Contains(datSummary.Bullets, b => b.Contains("Oak's Might") && b.Contains("20") && b.Contains("200"));

        WorkspaceFileChangeSummary psgSummary = report.Files.Single(f => f.VirtualPath == "metadata/passiveskillgraph.psg");
        Assert.Contains(psgSummary.Bullets, b => b.Contains("+1 node", StringComparison.OrdinalIgnoreCase));

        WorkspaceFileChangeSummary txtSummary = report.Files.Single(f => f.VirtualPath == "metadata/notes.txt");
        Assert.NotEmpty(txtSummary.Bullets);
    }

    [Fact]
    public void CommandPaletteViewModel_LazyIndexesFiltersAndExecutesActionsAndEntities()
    {
        byte[] statsBytes = BuildStatsDatBytes(["base_maximum_life"]);
        byte[] passivesBytes = BuildPassiveSkillsDatBytes(
        [
            new PassiveSeedRow(100, "crimson_fortitude", "Crimson Fortitude", IsNotable: true, Stats: [(0, 40)]),
        ]);
        byte[] psgBytes = BuildPsgBytes([100u]);

        using var archive = new InMemoryArchive
        {
            [DataTableService.StatsDatPath] = statsBytes,
            [DataTableService.PassiveSkillsDatPath] = passivesBytes,
            ["metadata/passiveskillgraph.psg"] = psgBytes,
        };
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);

        bool actionRan = false;
        string? openedFile = null;
        uint openedPassiveId = 0;

        var palette = new CommandPaletteViewModel(
            assets,
            file => openedFile = file,
            (gid, _) => openedPassiveId = gid,
            (_, _) => { },
            (_, _) => { });

        palette.RegisterAction("Validate Workspace", "Run preflight checks", () => actionRan = true, keywords: "preflight");

        // Lazy indexing: not built before Open().
        Assert.False(palette.IsEntityIndexBuilt);
        Assert.False(palette.IsOpen);

        palette.Open();
        Assert.True(palette.IsOpen);
        Assert.True(palette.IsEntityIndexBuilt);

        // Search and execute an Action.
        palette.Query = "Validate";
        Assert.NotEmpty(palette.Results);
        Assert.Equal("Action", palette.Results[0].Category);
        Assert.True(palette.ExecuteSelected());
        Assert.True(actionRan);
        Assert.False(palette.IsOpen);

        // Search and execute a Passive entity.
        palette.Open();
        palette.Query = "Crimson Fortitude";
        Assert.Contains(palette.Results, r => r.Category == "Passive" && r.Title == "Crimson Fortitude");
        palette.SelectedItem = palette.Results.First(r => r.Category == "Passive");
        Assert.True(palette.ExecuteSelected());
        Assert.Equal(100u, openedPassiveId);

        // Search and execute a File.
        palette.Open();
        palette.Query = "passiveskillgraph.psg";
        Assert.Contains(palette.Results, r => r.Category == "File" && r.Subtitle.Contains("passiveskillgraph.psg"));
        palette.SelectedItem = palette.Results.First(r => r.Category == "File");
        Assert.True(palette.ExecuteSelected());
        Assert.Equal("metadata/passiveskillgraph.psg", openedFile);

        // Keyboard navigation Up/Down wraps cleanly.
        palette.Open();
        palette.Query = string.Empty;
        if (palette.Results.Count >= 2)
        {
            CommandPaletteItem first = palette.Results[0];
            CommandPaletteItem second = palette.Results[1];
            Assert.Equal(first, palette.SelectedItem);
            palette.MoveSelectionDown();
            Assert.Equal(second, palette.SelectedItem);
            palette.MoveSelectionUp();
            Assert.Equal(first, palette.SelectedItem);
        }
    }

    [Fact]
    public void SandboxRecipeService_CreateCustomKeystone_PassesM1Preflight()
    {
        byte[] statsBytes = BuildStatsDatBytes(["base_maximum_life", "fire_damage_+%"]);
        byte[] passivesBytes = BuildPassiveSkillsDatBytes(
        [
            new PassiveSeedRow(100, "life_start", "Life Start", IsNotable: false, Stats: [(0, 15)]),
        ]);
        byte[] psgBytes = BuildPsgBytes([100u]);

        using var archive = new InMemoryArchive
        {
            [DataTableService.StatsDatPath] = statsBytes,
            [DataTableService.PassiveSkillsDatPath] = passivesBytes,
            ["metadata/passiveskillgraph.psg"] = psgBytes,
            [StatDescriptionService.DefaultStatDescriptionsPath] = Encoding.UTF8.GetBytes(SampleStatDescriptions),
        };
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);

        SandboxRecipeResult keystone = assets.Recipes.CreateCustomKeystone(
            new CustomKeystoneRequest(
                Name: "Titan's Heart",
                StatId: "base_maximum_life",
                StatValue: 500,
                ConnectToNodeId: 100u));

        Assert.True(keystone.Ok, keystone.ErrorMessage);
        Assert.NotNull(keystone.AllocatedPassiveSkillGraphId);
        uint allocatedId = keystone.AllocatedPassiveSkillGraphId!.Value;
        Assert.True(allocatedId > 100u);

        // Verify PassiveSkills.datc64 has the new Keystone row with IsKeystone = true.
        PassiveSkillEffectInfo? info = assets.Data.GetPassiveSkillEffect(allocatedId);
        Assert.NotNull(info);
        Assert.Equal("Titan's Heart", info!.Name);
        Assert.Equal("Keystone", info.Role);
        Assert.Single(info.Stats);
        Assert.Equal("base_maximum_life", info.Stats[0].StatId);
        Assert.Equal(500, info.Stats[0].Value);

        // Verify PassiveSkillGraph.psg contains the new node connected to node 100.
        byte[] psgData = ws.ReadBytes("metadata/passiveskillgraph.psg", out _);
        PassiveSkillGraphDocument psg = PassiveSkillGraphCodec.Instance.Parse(psgData, "metadata/passiveskillgraph.psg");
        PassiveSkillGraphNode? newNode = psg.Groups.SelectMany(static g => g.Nodes)
            .FirstOrDefault(n => n.Id == allocatedId);
        Assert.NotNull(newNode);
        Assert.Contains(100u, newNode!.Connections);

        // Verify M1 preflight passes cleanly after recipe runs!
        PreflightReport preflight = assets.Preflight.ValidateWorkspace();
        Assert.True(preflight.Ok, string.Join("; ", preflight.Errors.Select(static e => e.Message)));

        // Also test BuffPassiveSkill recipe.
        SandboxRecipeResult buff = assets.Recipes.BuffPassiveSkill(
            new BuffPassiveSkillRequest(100u, Multiplier: 2.0, FlatBonus: 10));
        Assert.True(buff.Ok, buff.ErrorMessage);
        PassiveSkillEffectInfo? buffed = assets.Data.GetPassiveSkillEffect(100u);
        Assert.NotNull(buffed);
        Assert.Equal(40, buffed!.Stats[0].Value); // 15 * 2 + 10 = 40
        Assert.True(assets.Preflight.ValidateWorkspace().Ok);

        // Also test SwapLoadingScreen recipe.
        SandboxRecipeResult swap = assets.Recipes.SwapLoadingScreen(
            new SwapLoadingScreenRequest("art/textures/interface/loadingscreens/custom_bg.png", Encoding.UTF8.GetBytes("PNG-STUB")));
        Assert.True(swap.Ok, swap.ErrorMessage);
        Assert.True(ws.TryReadBytes("art/textures/interface/loadingscreens/custom_bg.png", out _, out _));
    }

    [Fact]
    public void GraphViewModel_LinkedTooltipPreviewUpdatesLiveOnSelectionAndEdits()
    {
        byte[] statsBytes = BuildStatsDatBytes(["base_maximum_life", "maximum_life_+%"]);
        byte[] passivesBytes = BuildPassiveSkillsDatBytes(
        [
            new PassiveSeedRow(100, "heart_of_oak", "Heart of Oak", IsNotable: true, Stats: [(0, 50), (1, 10)]),
        ]);
        byte[] psgBytes = BuildPsgBytes([100u]);

        using var archive = new InMemoryArchive
        {
            [DataTableService.StatsDatPath] = statsBytes,
            [DataTableService.PassiveSkillsDatPath] = passivesBytes,
            ["metadata/passiveskillgraph.psg"] = psgBytes,
            [StatDescriptionService.DefaultStatDescriptionsPath] = Encoding.UTF8.GetBytes(SampleStatDescriptions),
        };
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new GraphViewModel(assets, static () => { });

        vm.LoadGraphByPath("metadata/passiveskillgraph.psg");
        Assert.True(vm.SelectNode("100"));

        Assert.True(vm.PassiveTooltip.HasStatLines);
        Assert.Equal("Heart of Oak", vm.PassiveTooltip.Title);
        Assert.Contains("+50 to maximum Life", vm.PassiveTooltip.StatLines);
        Assert.Contains("10% increased maximum Life", vm.PassiveTooltip.StatLines);

        // Editing name and stat value updates the live PoE tooltip immediately.
        vm.EditablePassiveName = "Heart of the Titan";
        Assert.Equal("Heart of the Titan", vm.PassiveTooltip.Title);

        vm.PassiveStatEntries[0].ValueText = "125";
        Assert.Contains("+125 to maximum Life", vm.PassiveTooltip.StatLines);

        // Plain-English stat search works right inside GraphViewModel!
        vm.StatSearchQuery = "maximum life";
        Assert.Contains("base_maximum_life", vm.FilteredStatIds);
    }

    private sealed record PassiveSeedRow(
        ushort GraphId,
        string Id,
        string Name,
        bool IsNotable = false,
        bool IsKeystone = false,
        bool IsJewelSocket = false,
        bool IsMastery = false,
        IReadOnlyList<(int StatRowIndex, int Value)>? Stats = null);

    private static byte[] BuildStatsDatBytes(IReadOnlyList<string> statIds)
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().Tables["Stats"];
        Dat64ColumnSchema idCol = schema.Columns.Single(static c => c.Name == "Id");

        byte[] sentinel = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(sentinel, Dat64Table.Sentinel);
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
        Dat64ColumnSchema keystoneCol = schema.Columns.Single(static c => c.Name == "IsKeystone");
        Dat64ColumnSchema jewelCol = schema.Columns.Single(static c => c.Name == "IsJewelSocket");
        Dat64ColumnSchema masteryCol = schema.Columns.Single(static c => c.Name == "IsJustIcon");
        Dat64ColumnSchema[] valCols =
        [
            schema.Columns.Single(static c => c.Name == "Stat1Value"),
            schema.Columns.Single(static c => c.Name == "Stat2Value"),
            schema.Columns.Single(static c => c.Name == "Stat3Value"),
            schema.Columns.Single(static c => c.Name == "Stat4Value"),
            schema.Columns.Single(static c => c.Name == "Stat5Value"),
        ];

        byte[] sentinel = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(sentinel, Dat64Table.Sentinel);
        var emptyTable = new Dat64Table(0, schema.RowStride, [], sentinel, utf32Strings: false);
        var patcher = new Dat64TablePatcher(emptyTable);

        foreach (PassiveSeedRow seed in rows)
        {
            byte[] row = patcher.CreateBlankRow(schema);
            patcher.SetStringFresh(row, idCol.Offset, seed.Id);
            patcher.SetStringFresh(row, nameCol.Offset, seed.Name);
            Dat64TablePatcher.WriteUInt16(row, gidCol.Offset, seed.GraphId);
            Dat64TablePatcher.WriteBool(row, notableCol.Offset, seed.IsNotable);
            Dat64TablePatcher.WriteBool(row, keystoneCol.Offset, seed.IsKeystone);
            Dat64TablePatcher.WriteBool(row, jewelCol.Offset, seed.IsJewelSocket);
            Dat64TablePatcher.WriteBool(row, masteryCol.Offset, seed.IsMastery);

            if (seed.Stats is { Count: > 0 })
            {
                ulong[] statRowIndices = seed.Stats.Select(static s => (ulong)s.StatRowIndex).ToArray();
                patcher.SetForeignRowArray(row, statsCol.Offset, statRowIndices);
                for (int i = 0; i < seed.Stats.Count && i < valCols.Length; i++)
                {
                    Dat64TablePatcher.WriteInt32(row, valCols[i].Offset, seed.Stats[i].Value);
                }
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

    private sealed class InMemoryArchive : IGameArchiveReader
    {
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.OrdinalIgnoreCase);

        public byte[] this[string path]
        {
            set => _files[path.Replace('\\', '/')] = value;
        }

        public int FileCount => _files.Count;

        public bool FileExists(string virtualPath)
            => _files.ContainsKey(virtualPath.Replace('\\', '/'));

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
            => TryReadFile(virtualPath, out byte[] data)
                ? data
                : throw new FileNotFoundException($"File not found: '{virtualPath}'.");

        public IReadOnlyList<string> ListPaths(string? prefix = null)
        {
            if (string.IsNullOrWhiteSpace(prefix))
            {
                return _files.Keys.ToList();
            }

            string norm = prefix.Replace('\\', '/').TrimStart('/');
            return _files.Keys.Where(k => k.StartsWith(norm, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        public void Dispose()
        {
        }
    }
}
