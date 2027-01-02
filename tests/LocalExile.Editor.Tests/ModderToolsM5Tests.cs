using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class ModderToolsM5Tests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _workspaceDir;
    private readonly string _outputDir;
    private readonly string _otherModDir;

    public ModderToolsM5Tests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "le-editor-m5-tests-" + Guid.NewGuid().ToString("N"));
        _workspaceDir = Path.Combine(_rootDir, "workspace");
        _outputDir = Path.Combine(_rootDir, "out");
        _otherModDir = Path.Combine(_rootDir, "other-mod");
        Directory.CreateDirectory(_workspaceDir);
        Directory.CreateDirectory(_outputDir);
        Directory.CreateDirectory(_otherModDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_rootDir))
        {
            try { Directory.Delete(_rootDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void DatPatchExportService_EmitsMinimalDiffOfChangedAndAppendedRowsOnly()
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().Tables["BaseItemTypes"];
        byte[] stockBytes = BuildBaseItemTypesDat(schema,
        [
            ("Metadata/Items/Weapons/Sword1", "Rusted Sword", 10),
            ("Metadata/Items/Weapons/Sword2", "Copper Sword", 20),
        ]);

        // Modify row 1's Name only, leave row 0 untouched, and append row 2.
        Dat64Table stockTable = Dat64Table.Parse(stockBytes, utf32Strings: false);
        var patcher = new Dat64TablePatcher(stockTable);
        schema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol);
        schema.TryResolveColumn("Name", out Dat64ColumnSchema? nameCol);
        schema.TryResolveColumn("DropLevel", out Dat64ColumnSchema? dropCol);
        Assert.NotNull(idCol);
        Assert.NotNull(nameCol);
        Assert.NotNull(dropCol);

        byte[] modRow1 = patcher.CloneRow(1);
        patcher.SetStringFresh(modRow1, nameCol!.Offset, "Reforged Copper Sword");
        patcher.UpdateRow(1, modRow1);

        byte[] newRow2 = patcher.CloneRow(0);
        patcher.SetStringFresh(newRow2, idCol!.Offset, "Metadata/Items/Weapons/AetherBlade");
        patcher.SetStringFresh(newRow2, nameCol.Offset, "Aether Blade");
        Dat64TablePatcher.WriteInt32(newRow2, dropCol!.Offset, 68);
        patcher.AppendRow(newRow2);

        byte[] modifiedBytes = patcher.BuildAndVerify().Serialize();

        using var archive = new InMemoryArchive
        {
            ["data/baseitemtypes.datc64"] = stockBytes,
        };
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        ws.WriteAtomic("data/baseitemtypes.datc64", modifiedBytes);

        var exporter = new DatPatchExportService(ws);
        DatPatchTableExportResult res = exporter.ExportTablePatch("data/baseitemtypes.datc64", "aether-blades");

        Assert.Null(res.Warning);
        Assert.NotNull(res.Document);
        Assert.NotNull(res.Json);
        Assert.Equal("BaseItemTypes", res.TableName);
        Assert.Equal(1, res.ModifiedRowCount);
        Assert.Equal(1, res.AppendedRowCount);

        // Must round-trip through LECE DatPatchDocument.Parse cleanly.
        DatPatchDocument parsed = DatPatchDocument.Parse(res.Json!);
        Assert.Equal("aether-blades", parsed.ModId);
        Assert.True(parsed.Tables.TryGetValue("BaseItemTypes", out DatTablePatch? tablePatch));
        Assert.Single(tablePatch!.Modify);
        Assert.Equal("Metadata/Items/Weapons/Sword2", tablePatch.Modify[0].Id);
        // Only the changed column ("Name") should be emitted in Modify.Fields.
        Assert.Single(tablePatch.Modify[0].Fields);
        Assert.Equal("Reforged Copper Sword", tablePatch.Modify[0].Fields["Name"].GetString());

        Assert.Single(tablePatch.Append);
        Assert.Equal(0, tablePatch.Append[0].CloneFromRow);
        Assert.Equal("Metadata/Items/Weapons/AetherBlade", tablePatch.Append[0].Fields["Id"].GetString());
        Assert.Equal("Aether Blade", tablePatch.Append[0].Fields["Name"].GetString());
        Assert.Equal(68, tablePatch.Append[0].Fields["DropLevel"].GetInt32());
    }

    [Fact]
    public void ModPackagerService_ProducesValidModJsonAndZip_ExcludesHistoryAndSnapshots()
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().Tables["BaseItemTypes"];
        byte[] stockDat = BuildBaseItemTypesDat(schema, [("Metadata/Items/Rings/Ring1", "Iron Ring", 1)]);
        Dat64Table stockTable = Dat64Table.Parse(stockDat, utf32Strings: false);
        var patcher = new Dat64TablePatcher(stockTable);
        schema.TryResolveColumn("Name", out Dat64ColumnSchema? nameCol);
        byte[] row0 = patcher.CloneRow(0);
        patcher.SetStringFresh(row0, nameCol!.Offset, "Mythic Iron Ring");
        patcher.UpdateRow(0, row0);
        byte[] modDat = patcher.BuildAndVerify().Serialize();

        using var archive = new InMemoryArchive
        {
            ["data/baseitemtypes.datc64"] = stockDat,
            ["metadata/statdescriptions/custom.txt"] = Encoding.UTF8.GetBytes("description\n"),
        };
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);

        ws.WriteAtomic("data/baseitemtypes.datc64", modDat);
        ws.WriteAtomic("metadata/statdescriptions/custom.txt", Encoding.UTF8.GetBytes("description\n\t1 custom_stat\n"));

        // Create history and snapshot directories with files inside — must be excluded from package!
        string histDir = Path.Combine(_workspaceDir, EditorWorkspace.HistoryDirectoryName, "test");
        string snapDir = Path.Combine(_workspaceDir, EditorWorkspace.SnapshotsDirectoryName, "snap1");
        Directory.CreateDirectory(histDir);
        Directory.CreateDirectory(snapDir);
        File.WriteAllText(Path.Combine(histDir, "old.bak"), "secret-history");
        File.WriteAllText(Path.Combine(snapDir, "manifest.json"), "{}");

        ModPackageResult result = assets.ModPackager.PackageMod(new ModPackageRequest(
            Id: "mythic-rings",
            Name: "Mythic Rings",
            Version: "1.2.0",
            Author: "Tester",
            Description: "Upgrades Iron Ring.",
            MinClientVersion: "0.5.2",
            OutputDirectory: _outputDir,
            CreateZip: true,
            ConvertDatToPatchJson: true));

        Assert.True(result.Ok, result.Summary);
        Assert.False(result.BlockedByPreflight);
        Assert.NotNull(result.OutputFolderPath);
        Assert.NotNull(result.ZipFilePath);
        Assert.True(File.Exists(result.ZipFilePath));
        Assert.Equal(1, result.PackagedAssetCount);
        Assert.Equal(1, result.DatPatchTableCount);

        string modJsonPath = Path.Combine(result.OutputFolderPath!, "mod.json");
        Assert.True(File.Exists(modJsonPath));
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(modJsonPath));
        Assert.Equal("mythic-rings", doc.RootElement.GetProperty("id").GetString());
        Assert.Equal("Mythic Rings", doc.RootElement.GetProperty("name").GetString());
        Assert.Equal("1.2.0", doc.RootElement.GetProperty("version").GetString());
        Assert.Equal("Tester", doc.RootElement.GetProperty("author").GetString());
        Assert.Equal("0.5.2", doc.RootElement.GetProperty("minClientVersion").GetString());
        Assert.Equal("client", doc.RootElement.GetProperty("nativeClient").GetProperty("payloadDir").GetString());

        // Verify zip contents: has mod.json, .datpatch.json, overlay file under client/, and NO history/snapshots/client/overlay.
        using ZipArchive zip = ZipFile.OpenRead(result.ZipFilePath!);
        List<string> entryNames = zip.Entries.Select(static e => e.FullName.Replace('\\', '/')).ToList();
        Assert.Contains(entryNames, e => e.EndsWith("/mod.json", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(entryNames, e => e.EndsWith("/client/patches/mythic-rings.datpatch.json", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(entryNames, e => e.EndsWith("/client/metadata/statdescriptions/custom.txt", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(entryNames, e => e.Contains("/client/overlay/", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(entryNames, e => e.Contains(".le-editor-history", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(entryNames, e => e.Contains(".le-editor-snapshots", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ModPackagerService_EmitsRawOverlayFilesUnderClientWithPayloadDirClient()
    {
        using var archive = new InMemoryArchive();
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);

        Dat64TableSchema psSchema = Dat64SchemaRegistry.LoadDefault329().Tables["PassiveSkills"];
        byte[] datBytes = new byte[4 + psSchema.RowStride + 8];
        BinaryPrimitives.WriteInt32LittleEndian(datBytes.AsSpan(0, 4), 1);
        Dat64ColumnSchema? graphIdCol = psSchema.Columns.FirstOrDefault(c => string.Equals(c.Name, "PassiveSkillGraphId", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(graphIdCol);
        BinaryPrimitives.WriteUInt16LittleEndian(datBytes.AsSpan(4 + graphIdCol.Offset, 2), 100);
        Array.Fill<byte>(datBytes, 0xBB, 4 + psSchema.RowStride, 8);
        byte[] psgBytes = PassiveSkillGraphCodec.Instance.Write(new PassiveSkillGraphDocument(
            3, 0, [1, 6, 16], [100u], [new PassiveSkillGraphGroup(0, 0, 0, 0, 0, [new PassiveSkillGraphNode(100u, 0, 0, [])])]));
        ws.WriteAtomic("data/passiveskills.datc64", datBytes);
        ws.WriteAtomic("metadata/passiveskillgraph.psg", psgBytes);

        ModPackageResult result = assets.ModPackager.PackageMod(new ModPackageRequest(
            Id: "qa-client-layout",
            Name: "QA Client Layout",
            Version: "1.0.0",
            Author: "Tester",
            Description: "Verifies LECE t=0 startup overlay layout.",
            MinClientVersion: "0.5.2",
            OutputDirectory: _outputDir,
            CreateZip: true,
            ConvertDatToPatchJson: false));

        Assert.True(result.Ok, $"{result.Summary} | {string.Join("; ", result.PreflightErrors.Select(e => e.Message))}");
        Assert.NotNull(result.ZipFilePath);
        Assert.NotNull(result.ModJson);

        using JsonDocument doc = JsonDocument.Parse(result.ModJson);
        JsonElement nc = doc.RootElement.GetProperty("nativeClient");
        Assert.Equal("client", nc.GetProperty("payloadDir").GetString());
        string[] replaces = nc.GetProperty("replaces").EnumerateArray().Select(e => e.GetString() ?? string.Empty).ToArray();
        Assert.Contains("data/passiveskills.datc64", replaces, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("metadata/passiveskillgraph.psg", replaces, StringComparer.OrdinalIgnoreCase);

        using ZipArchive zip = ZipFile.OpenRead(result.ZipFilePath!);
        List<string> entryNames = zip.Entries.Select(static e => e.FullName.Replace('\\', '/')).ToList();
        Assert.Contains(entryNames, e => e.EndsWith("/client/data/passiveskills.datc64", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(entryNames, e => e.EndsWith("/client/metadata/passiveskillgraph.psg", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(entryNames, e => e.Contains("client/overlay", StringComparison.OrdinalIgnoreCase));

        const string nativemodsExe = @"H:\AI\Work\work-area-16\temp\LocalExile-ClientExtender\src\LocalExile.Client.Cli\bin\Release\net10.0\nativemods.exe";
        if (File.Exists(nativemodsExe))
        {
            using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = nativemodsExe,
                Arguments = $"validate \"{result.OutputFolderPath}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            })!;
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            Assert.True(proc.ExitCode == 0, $"nativemods validate failed (exit {proc.ExitCode}): {stdout} {stderr}");
            Assert.Contains("0 error(s), 0 warning(s)", stdout, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void ModPackagerService_BlocksPackagingOnPreflightErrors()
    {
        using var archive = new InMemoryArchive();
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);

        // Write a corrupt .psg file that fails preflight validation.
        ws.WriteAtomic("metadata/passiveskillgraph.psg", [0x01, 0x02, 0x03]);

        ModPackageResult result = assets.ModPackager.PackageMod(new ModPackageRequest(
            Id: "broken-mod",
            Name: "Broken Mod",
            Version: "1.0.0",
            Author: "Tester",
            Description: string.Empty,
            MinClientVersion: "0.5.0",
            OutputDirectory: _outputDir,
            CreateZip: true));

        Assert.False(result.Ok);
        Assert.True(result.BlockedByPreflight);
        Assert.NotEmpty(result.PreflightErrors);
        Assert.Null(result.ZipFilePath);
    }

    [Fact]
    public void AssetReferenceIndexService_FindsReferencesAcrossDatTextAndPsg()
    {
        Dat64TableSchema baseItemSchema = Dat64SchemaRegistry.LoadDefault329().Tables["BaseItemTypes"];
        byte[] baseItemsDat = BuildBaseItemTypesDat(baseItemSchema,
        [
            ("Metadata/Items/Currency/AetherOrb", "Aether Orb", 1),
        ]);
        byte[] psgBytes = BuildPsgBytes([1001u, 26725u]);

        using var archive = new InMemoryArchive
        {
            ["data/baseitemtypes.datc64"] = baseItemsDat,
            ["metadata/passiveskillgraph.psg"] = psgBytes,
            ["metadata/items/currency/aetherorb.ot"] = Encoding.UTF8.GetBytes("version 2\nextends \"Metadata/Items/Currency/AbstractCurrency\"\n// AetherOrb note\n"),
        };
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        var index = new AssetReferenceIndexService(ws);

        // 1. Find base item across .datc64 and .ot text file
        AssetUsageReport itemReport = index.FindUsages("AetherOrb", includeStock: true);
        Assert.False(itemReport.Cancelled);
        Assert.Contains(itemReport.Hits, h => h.VirtualPath == "data/baseitemtypes.datc64" && h.NavigationKind == UsageNavigationKind.DataTable);
        Assert.Contains(itemReport.Hits, h => h.VirtualPath == "metadata/items/currency/aetherorb.ot" && h.NavigationKind == UsageNavigationKind.AssetDocument);

        // 2. Find passive node by graph ID in .psg
        AssetUsageReport psgReport = index.FindUsages("26725", includeStock: true);
        Assert.Contains(psgReport.Hits, h => h.VirtualPath == "metadata/passiveskillgraph.psg"
            && h.NavigationKind == UsageNavigationKind.GraphNode
            && h.Location.Contains("26725", StringComparison.Ordinal));
    }

    [Fact]
    public void ModConflictService_DetectsOverlappingFilesDatRowConflictsAndStockDrift()
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().Tables["BaseItemTypes"];
        byte[] stockDat = BuildBaseItemTypesDat(schema,
        [
            ("Metadata/Items/Weapons/Sword1", "Rusted Sword", 1),
            ("Metadata/Items/Weapons/Sword2", "Copper Sword", 5),
        ]);
        schema.TryResolveColumn("Name", out Dat64ColumnSchema? nameCol);

        // Workspace edits row 0
        var wsPatcher = new Dat64TablePatcher(Dat64Table.Parse(stockDat, utf32Strings: false));
        byte[] wsRow0 = wsPatcher.CloneRow(0);
        wsPatcher.SetStringFresh(wsRow0, nameCol!.Offset, "Workspace Sword");
        wsPatcher.UpdateRow(0, wsRow0);
        byte[] wsDat = wsPatcher.BuildAndVerify().Serialize();

        // Other mod ALSO edits row 0 (conflict!) and overlaps a text file with different content
        var otherPatcher = new Dat64TablePatcher(Dat64Table.Parse(stockDat, utf32Strings: false));
        byte[] otherRow0 = otherPatcher.CloneRow(0);
        otherPatcher.SetStringFresh(otherRow0, nameCol.Offset, "Other Mod Sword");
        otherPatcher.UpdateRow(0, otherRow0);
        byte[] otherDat = otherPatcher.BuildAndVerify().Serialize();

        string otherOverlay = Path.Combine(_otherModDir, "client", "overlay");
        Directory.CreateDirectory(Path.Combine(otherOverlay, "data"));
        Directory.CreateDirectory(Path.Combine(otherOverlay, "metadata"));
        File.WriteAllBytes(Path.Combine(otherOverlay, "data", "baseitemtypes.datc64"), otherDat);
        File.WriteAllText(Path.Combine(otherOverlay, "metadata", "overlap.txt"), "other-mod-version");

        using var archive = new InMemoryArchive
        {
            ["data/baseitemtypes.datc64"] = stockDat,
            ["metadata/overlap.txt"] = Encoding.UTF8.GetBytes("stock-version"),
            ["metadata/redundant.txt"] = Encoding.UTF8.GetBytes("same-as-stock"),
        };
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        ws.WriteAtomic("data/baseitemtypes.datc64", wsDat);
        ws.WriteAtomic("metadata/overlap.txt", Encoding.UTF8.GetBytes("workspace-version"));
        ws.WriteAtomic("metadata/redundant.txt", Encoding.UTF8.GetBytes("same-as-stock"));

        var conflictSvc = new ModConflictService(ws, new DatPatchExportService(ws));
        ModConflictReport report = conflictSvc.Analyze(_otherModDir);

        Assert.Equal(2, report.ConflictCount);
        Assert.Equal(1, report.DriftCount);
        Assert.Contains(report.Items, i => i.VirtualPath == "data/baseitemtypes.datc64" && i.Severity == ModConflictSeverity.Conflict && i.ConflictingRows.Count > 0);
        Assert.Contains(report.Items, i => i.VirtualPath == "metadata/overlap.txt" && i.Severity == ModConflictSeverity.Conflict);
        Assert.Contains(report.Items, i => i.VirtualPath == "metadata/redundant.txt" && i.Severity == ModConflictSeverity.Drift);
    }

    [Fact]
    public void AssetPreviewMetadataService_ParsesDdsDx10AndPngHeadersAndLineNumbers()
    {
        // Synthetic DX10 DDS header (148 bytes): 512x256, 9 mips, DXGI 98 (BC7_UNORM), arraySize 2
        byte[] dds = new byte[148];
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(0, 4), AssetPreviewMetadataService.DdsMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(12, 4), 256u); // height
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(16, 4), 512u); // width
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(28, 4), 9u);   // mipCount
        Encoding.ASCII.GetBytes("DX10").CopyTo(dds.AsSpan(84, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(128, 4), 98u); // BC7_UNORM
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(140, 4), 2u);  // arraySize

        DdsHeaderInfo ddsInfo = AssetPreviewMetadataService.ParseDdsHeader(dds);
        Assert.True(ddsInfo.IsValid);
        Assert.Equal(512u, ddsInfo.Width);
        Assert.Equal(256u, ddsInfo.Height);
        Assert.Equal(9u, ddsInfo.MipCount);
        Assert.Equal("DX10", ddsInfo.FourCc);
        Assert.Equal(98u, ddsInfo.DxgiFormat);
        Assert.Equal(2u, ddsInfo.ArraySize);
        Assert.Contains("BC7_UNORM", ddsInfo.FormatName);

        // Synthetic PNG IHDR header: 128x64, 8-bit RGBA (colorType 6)
        byte[] png = new byte[33];
        byte[] pngSig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        pngSig.CopyTo(png, 0);
        Encoding.ASCII.GetBytes("IHDR").CopyTo(png, 12);
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(16, 4), 128u);
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(20, 4), 64u);
        png[24] = 8; // bitDepth
        png[25] = 6; // RGBA

        PngHeaderInfo pngInfo = AssetPreviewMetadataService.ParsePngHeader(png);
        Assert.True(pngInfo.IsValid);
        Assert.Equal(128u, pngInfo.Width);
        Assert.Equal(64u, pngInfo.Height);
        Assert.Equal((byte)8, pngInfo.BitDepth);
        Assert.Contains("RGBA", pngInfo.FormatName);

        // Line-numbered text formatting
        string numbered = AssetPreviewMetadataService.FormatWithLineNumbers("lineA\nlineB");
        Assert.Equal("  1 | lineA\n  2 | lineB", numbered);
    }

    [Fact]
    public void MainWindowViewModel_WiresM5CommandPaletteAndGraphPreviewSummary()
    {
        byte[] psgBytes = BuildPsgBytes([100u, 200u, 300u]);
        using var archive = new InMemoryArchive
        {
            ["metadata/passiveskillgraph.psg"] = psgBytes,
        };
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);
        using var vm = new MainWindowViewModel(assets);

        // Command Palette includes M5 actions
        vm.CommandPalette.Open();
        vm.CommandPalette.Query = "Patch JSON";
        Assert.Contains(vm.CommandPalette.Results, r => r.Title.Contains("Export .datc64 Patch JSON", StringComparison.Ordinal));
        vm.CommandPalette.Query = "Find All Usages";
        Assert.Contains(vm.CommandPalette.Results, r => r.Title.Contains("Find All Usages", StringComparison.Ordinal));

        // Opening .psg in Asset Document tab shows node/edge summary and enables 1-click Open in Graph Editor
        vm.LoadAssetDocument("metadata/passiveskillgraph.psg");
        Assert.True(vm.CanOpenDocumentInGraphEditor);
        Assert.Contains("3 nodes", vm.DocumentMetadataText);
        Assert.Contains("2 edges", vm.DocumentMetadataText);
    }

    private static byte[] BuildBaseItemTypesDat(Dat64TableSchema schema, (string Id, string Name, int DropLevel)[] rows)
    {
        schema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol);
        schema.TryResolveColumn("Name", out Dat64ColumnSchema? nameCol);
        schema.TryResolveColumn("DropLevel", out Dat64ColumnSchema? dropCol);

        byte[] emptyVar = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(emptyVar, Dat64Table.Sentinel);
        var emptyTable = new Dat64Table(0, schema.RowStride, [], emptyVar);
        var patcher = new Dat64TablePatcher(emptyTable);

        foreach ((string id, string name, int dropLevel) in rows)
        {
            byte[] row = new byte[schema.RowStride];
            patcher.SetStringFresh(row, idCol!.Offset, id);
            patcher.SetStringFresh(row, nameCol!.Offset, name);
            Dat64TablePatcher.WriteInt32(row, dropCol!.Offset, dropLevel);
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
