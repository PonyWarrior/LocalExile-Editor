using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class InlinePassiveEffectEditorTests : IDisposable
{
    private readonly string _workspaceDir;

    public InlinePassiveEffectEditorTests()
    {
        _workspaceDir = Path.Combine(Path.GetTempPath(), "le-editor-passive-fx-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workspaceDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspaceDir))
        {
            try { Directory.Delete(_workspaceDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void GraphViewModel_SelectPsgNode_ResolvesPassiveNameRoleStatsAndLayoutTooltips()
    {
        byte[] statsBytes = BuildStatsDatBytes(
        [
            "spell_damage_+%",
            "base_maximum_mana",
            "cast_speed_+%",
            "base_maximum_life",
            "critical_strike_chance_+%",
            "attack_speed_+%",
        ]);
        byte[] passivesBytes = BuildPassiveSkillsDatBytes(
        [
            new PassiveSeedRow(100, "spell_damage721", "Spell Damage and Mana", IsNotable: true, Stats: [(0, 16), (1, 20)]),
            new PassiveSeedRow(200, "life_small1", "Life", IsNotable: false, Stats: [(3, 12)]),
        ]);
        byte[] psgBytes = BuildPsgBytes([100u, 200u, 999u]);

        using var archive = new InMemoryArchive
        {
            ["metadata/passiveskillgraph.psg"] = psgBytes,
            [DataTableService.StatsDatPath] = statsBytes,
            [DataTableService.PassiveSkillsDatPath] = passivesBytes,
        };
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new GraphViewModel(assets, static () => { });

        vm.LoadGraphByPath("metadata/passiveskillgraph.psg");
        Assert.True(vm.IsPsgLoaded);
        Assert.False(vm.IsNonPsgLoaded);

        // Select matched Notable node
        Assert.True(vm.SelectNode("100"));
        Assert.True(vm.HasPassiveEffect);
        Assert.False(vm.ShowPassiveEffectUnavailable);
        Assert.Equal("Spell Damage and Mana", vm.EditablePassiveName);
        Assert.Equal("spell_damage721 · Row #0", vm.PassiveEffectIdCaption);
        Assert.Equal("Notable", vm.PassiveEffectRole);
        Assert.Equal("Stats (2/5)", vm.PassiveStatSlotsCaption);
        Assert.Equal(2, vm.PassiveStatEntries.Count);
        Assert.Equal("spell_damage_+%", vm.PassiveStatEntries[0].StatId);
        Assert.Equal("16", vm.PassiveStatEntries[0].ValueText);
        Assert.Equal("base_maximum_mana", vm.PassiveStatEntries[1].StatId);
        Assert.Equal("20", vm.PassiveStatEntries[1].ValueText);

        // Stat search filters Stats.datc64 catalog
        vm.StatSearchQuery = "cast_speed";
        Assert.Contains("cast_speed_+%", vm.FilteredStatIds);
        Assert.DoesNotContain("base_maximum_life", vm.FilteredStatIds);

        // PSG layout properties carry human-friendly tooltips/descriptions
        GraphPropertyItem orbitProp = vm.SelectedNode!.Properties.Single(p => p.Key == "orbit");
        Assert.Contains("Ring distance from group center", orbitProp.EffectiveTooltip);
        Assert.NotNull(orbitProp.ShortDescription);
        GraphPropertyItem orbitIdxProp = vm.SelectedNode.Properties.Single(p => p.Key == "orbitIndex");
        Assert.Contains("Slot around the ring", orbitIdxProp.EffectiveTooltip);
        GraphPropertyItem groupXProp = vm.SelectedNode.Properties.Single(p => p.Key == "groupX");
        Assert.Contains("Group center X", groupXProp.EffectiveTooltip);

        // Select unmatched PSG node -> graceful fallback
        Assert.True(vm.SelectNode("999"));
        Assert.False(vm.HasPassiveEffect);
        Assert.True(vm.ShowPassiveEffectUnavailable);
        Assert.Contains("999", vm.PassiveEffectUnavailableReason);
    }

    [Fact]
    public void GraphViewModel_EditNameModifyAddRemoveStats_PersistsRoundTripsRecordsRevisionAndResets()
    {
        byte[] statsBytes = BuildStatsDatBytes(
        [
            "spell_damage_+%",
            "base_maximum_mana",
            "cast_speed_+%",
            "base_maximum_life",
        ]);
        byte[] stockPassivesBytes = BuildPassiveSkillsDatBytes(
        [
            new PassiveSeedRow(100, "spell_damage721", "Spell Damage and Mana", IsNotable: true, Stats: [(0, 16), (1, 20)]),
            new PassiveSeedRow(200, "life_small1", "Life", IsNotable: false, Stats: [(3, 12)]),
        ]);
        byte[] psgBytes = BuildPsgBytes([100u, 200u]);

        // Session 1: Edit Name, modify stat value, remove stat, add stat, save.
        using (var archive1 = new InMemoryArchive
        {
            ["metadata/passiveskillgraph.psg"] = psgBytes,
            [DataTableService.StatsDatPath] = statsBytes,
            [DataTableService.PassiveSkillsDatPath] = stockPassivesBytes,
        })
        using (var ws1 = new EditorWorkspace(_workspaceDir, archive1, allowWrites: true))
        using (var assets1 = new AssetService(ws1))
        {
            int txCallbacks = 0;
            int visualEvents = 0;
            var vm1 = new GraphViewModel(assets1, () => txCallbacks++);
            vm1.VisualChanged += (_, _) => visualEvents++;

            vm1.LoadGraphByPath("metadata/passiveskillgraph.psg");
            Assert.True(vm1.SelectNode("100"));
            Assert.False(vm1.CanResetPassiveSkillsToDefault);

            // Edit Name
            vm1.EditablePassiveName = "Arcane Surge Mastery";

            // Modify first stat value (16 -> 25)
            vm1.PassiveStatEntries[0].ValueText = "25";

            // Remove second stat (base_maximum_mana) via its RemoveCommand
            vm1.PassiveStatEntries[1].RemoveCommand.Execute(null);
            Assert.Single(vm1.PassiveStatEntries);

            // Add new stat (cast_speed_+% = 8)
            vm1.NewStatIdInput = "cast_speed_+%";
            vm1.NewStatValueInput = "8";
            vm1.AddPassiveStatCommand.Execute(null);
            Assert.Equal(2, vm1.PassiveStatEntries.Count);

            int visualBeforeSave = visualEvents;
            vm1.SavePassiveEffectCommand.Execute(null);

            // Canvas label refreshed immediately + VisualChanged fired + status confirmation
            Assert.Equal("Arcane Surge Mastery", vm1.SelectedNode!.Label);
            Assert.True(visualEvents > visualBeforeSave);
            Assert.True(txCallbacks > 0);
            Assert.Contains("Saved PassiveSkills.datc64", vm1.PassiveEffectStatusMessage);
            Assert.True(ws1.WorkspaceFileExists(DataTableService.PassiveSkillsDatPath));
            Assert.True(vm1.CanResetPassiveSkillsToDefault);

            // RevisionHistoryService snapshot recorded
            IReadOnlyList<RevisionEntry> revisions = assets1.Revisions.ListRevisions(DataTableService.PassiveSkillsDatPath);
            Assert.NotEmpty(revisions);
            Assert.Contains("passive_effect_edit:spell_damage721", revisions[0].Label);
        }

        // Session 2: Fresh workspace reload verifies binary round-trip + untouched sibling row + Reset to Stock.
        using var archive2 = new InMemoryArchive
        {
            ["metadata/passiveskillgraph.psg"] = psgBytes,
            [DataTableService.StatsDatPath] = statsBytes,
            [DataTableService.PassiveSkillsDatPath] = stockPassivesBytes,
        };
        using var ws2 = new EditorWorkspace(_workspaceDir, archive2, allowWrites: true);
        using var assets2 = new AssetService(ws2);
        var vm2 = new GraphViewModel(assets2, static () => { });

        vm2.LoadGraphByPath("metadata/passiveskillgraph.psg");
        Assert.True(vm2.SelectNode("100"));
        Assert.Equal("Arcane Surge Mastery", vm2.SelectedNode!.Label);
        Assert.Equal("Arcane Surge Mastery", vm2.EditablePassiveName);
        Assert.Equal(2, vm2.PassiveStatEntries.Count);
        Assert.Equal("spell_damage_+%", vm2.PassiveStatEntries[0].StatId);
        Assert.Equal("25", vm2.PassiveStatEntries[0].ValueText);
        Assert.Equal("cast_speed_+%", vm2.PassiveStatEntries[1].StatId);
        Assert.Equal("8", vm2.PassiveStatEntries[1].ValueText);

        // Untouched sibling node remains intact
        Assert.True(vm2.SelectNode("200"));
        Assert.Equal("Life", vm2.EditablePassiveName);
        Assert.Single(vm2.PassiveStatEntries);
        Assert.Equal("base_maximum_life", vm2.PassiveStatEntries[0].StatId);
        Assert.Equal("12", vm2.PassiveStatEntries[0].ValueText);

        // Reset PassiveSkills.datc64 back to stock default
        Assert.True(vm2.SelectNode("100"));
        Assert.True(vm2.CanResetPassiveSkillsToDefault);
        vm2.ResetPassiveSkillsToDefaultCommand.Execute(null);

        Assert.False(ws2.WorkspaceFileExists(DataTableService.PassiveSkillsDatPath));
        Assert.Equal("Spell Damage and Mana", vm2.SelectedNode!.Label);
        Assert.Equal("Spell Damage and Mana", vm2.EditablePassiveName);
        Assert.Equal("16", vm2.PassiveStatEntries[0].ValueText);
        Assert.Equal("base_maximum_mana", vm2.PassiveStatEntries[1].StatId);
        Assert.Equal("Before reset to stock", assets2.Revisions.ListRevisions(DataTableService.PassiveSkillsDatPath)[0].Label);
    }

    [Fact]
    public void InlinePassiveEffect_RejectsUnknownStatOutOfRangeValueAndSlotOverflowWithoutCorruptingDat()
    {
        byte[] statsBytes = BuildStatsDatBytes(
        [
            "stat_one",
            "stat_two",
            "stat_three",
            "stat_four",
            "stat_five",
            "stat_six",
        ]);
        byte[] passivesBytes = BuildPassiveSkillsDatBytes(
        [
            new PassiveSeedRow(100, "test_passive", "Original Name", IsNotable: false, Stats: [(0, 10)]),
        ]);
        byte[] psgBytes = BuildPsgBytes([100u]);

        // Seed workspace copy so we can verify exact bytes remain untouched on every rejected edit.
        string datFullPath = Path.Combine(_workspaceDir, "data", "passiveskills.datc64");
        Directory.CreateDirectory(Path.GetDirectoryName(datFullPath)!);
        File.WriteAllBytes(datFullPath, passivesBytes);

        using var archive = new InMemoryArchive
        {
            ["metadata/passiveskillgraph.psg"] = psgBytes,
            [DataTableService.StatsDatPath] = statsBytes,
            [DataTableService.PassiveSkillsDatPath] = passivesBytes,
        };
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new GraphViewModel(assets, static () => { });

        vm.LoadGraphByPath("metadata/passiveskillgraph.psg");
        Assert.True(vm.SelectNode("100"));

        // 1. Unknown stat ID in ViewModel AddPassiveStat
        vm.NewStatIdInput = "nonexistent_fake_stat_xyz";
        vm.NewStatValueInput = "50";
        vm.AddPassiveStat();
        Assert.Single(vm.PassiveStatEntries);
        Assert.Contains("Unknown stat ID", vm.PassiveEffectStatusMessage);
        Assert.Equal(passivesBytes, File.ReadAllBytes(datFullPath));

        // 2. Unknown stat ID directly in DataTableService
        AssetOperationResult<PassiveSkillEffectInfo> unknownRes = assets.Data.UpdatePassiveSkillEffect(
            new PassiveSkillEffectUpdateRequest(100, "Should Not Save", [new PassiveStatEditItem("bogus_stat", 10)]));
        Assert.False(unknownRes.Ok);
        Assert.Equal(EditorErrorCodes.ValidationFailed, unknownRes.ErrorCode);
        Assert.Equal(passivesBytes, File.ReadAllBytes(datFullPath));

        // 3. Out-of-range Int32 value in AddPassiveStat
        vm.NewStatIdInput = "stat_two";
        vm.NewStatValueInput = "999999999999999";
        vm.AddPassiveStat();
        Assert.Single(vm.PassiveStatEntries);
        Assert.Contains("Invalid stat value", vm.PassiveEffectStatusMessage);
        Assert.Equal(passivesBytes, File.ReadAllBytes(datFullPath));

        // 4. Out-of-range / non-integer value on existing entry during SavePassiveEffect
        vm.PassiveStatEntries[0].ValueText = "-999999999999999";
        vm.SavePassiveEffect();
        Assert.Contains("Invalid value", vm.PassiveEffectStatusMessage);
        Assert.Equal(passivesBytes, File.ReadAllBytes(datFullPath));

        vm.PassiveStatEntries[0].ValueText = "not_a_number";
        vm.SavePassiveEffect();
        Assert.Contains("Invalid value", vm.PassiveEffectStatusMessage);
        Assert.Equal(passivesBytes, File.ReadAllBytes(datFullPath));
        vm.PassiveStatEntries[0].ValueText = "10";

        // 5. Max 5 stat slot limit enforced in both ViewModel and DataTableService
        foreach (string id in new[] { "stat_two", "stat_three", "stat_four", "stat_five" })
        {
            vm.NewStatIdInput = id;
            vm.NewStatValueInput = "5";
            vm.AddPassiveStat();
        }

        Assert.Equal(5, vm.PassiveStatEntries.Count);
        Assert.False(vm.CanAddMorePassiveStats);
        Assert.True(vm.IsPassiveStatSlotsFull);

        vm.NewStatIdInput = "stat_six";
        vm.NewStatValueInput = "5";
        vm.AddPassiveStat();
        Assert.Equal(5, vm.PassiveStatEntries.Count);
        Assert.Contains("Maximum 5 stats", vm.PassiveEffectStatusMessage);

        AssetOperationResult<PassiveSkillEffectInfo> overflowRes = assets.Data.UpdatePassiveSkillEffect(
            new PassiveSkillEffectUpdateRequest(
                100,
                "Overflow",
                [
                    new PassiveStatEditItem("stat_one", 1),
                    new PassiveStatEditItem("stat_two", 2),
                    new PassiveStatEditItem("stat_three", 3),
                    new PassiveStatEditItem("stat_four", 4),
                    new PassiveStatEditItem("stat_five", 5),
                    new PassiveStatEditItem("stat_six", 6),
                ]));
        Assert.False(overflowRes.Ok);
        Assert.Equal(EditorErrorCodes.ValidationFailed, overflowRes.ErrorCode);
        Assert.Equal(passivesBytes, File.ReadAllBytes(datFullPath));
    }

    // -------------------------------------------------------------------------
    // Schema-compliant .datc64 & .psg fixture builders
    // -------------------------------------------------------------------------

    private sealed record PassiveSeedRow(
        ushort GraphId,
        string Id,
        string Name,
        bool IsNotable,
        IReadOnlyList<(int StatRowIndex, int Value)> Stats,
        bool IsKeystone = false,
        bool IsJewelSocket = false,
        bool IsMastery = false);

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
