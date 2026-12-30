using System.Buffers.Binary;
using System.Text;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Dds;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Editor.App.Controls;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class InGameGraphPreviewTests : IDisposable
{
    private readonly string _workspaceDir;

    public InGameGraphPreviewTests()
    {
        _workspaceDir = Path.Combine(Path.GetTempPath(), "le-editor-ingame-preview-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workspaceDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspaceDir))
        {
            try { Directory.Delete(_workspaceDir, recursive: true); } catch { /* ignore */ }
        }
    }

    // ---------------------------------------------------------------------
    // 1. PsgArcGeometry: same-group/same-orbit arc detection & wrap-around
    // ---------------------------------------------------------------------

    [Fact]
    public void TryComputeOrbitArc_SameGroupSameOrbit_ComputesAccurateCircularArc()
    {
        const double cx = 200.0;
        const double cy = -100.0;
        const double radius = 162.0;

        double x1 = cx + radius; // 0 rad
        double y1 = cy;
        double x2 = cx;          // +pi/2 rad
        double y2 = cy + radius;

        bool ok = PsgArcGeometry.TryComputeOrbitArc(
            srcGroupIndex: 4, srcOrbit: 2, srcX: x1, srcY: y1,
            dstGroupIndex: 4, dstOrbit: 2, dstX: x2, dstY: y2,
            groupCenterX: cx, groupCenterY: cy,
            out PsgOrbitArc arc);

        Assert.True(ok);
        Assert.Equal(cx, arc.CenterX, 4);
        Assert.Equal(cy, arc.CenterY, 4);
        Assert.Equal(radius, arc.Radius, 4);
        Assert.Equal(Math.PI / 2.0, arc.SweepAngleRad, 4);
        Assert.True(arc.IsClockwise);
        Assert.False(arc.IsLargeArc);

        (double midX, double midY) = PsgArcGeometry.EvaluatePoint(arc, 0.5);
        double midRadius = double.Hypot(midX - cx, midY - cy);
        Assert.Equal(radius, midRadius, 3);
        Assert.True(midX > cx && midY > cy);
    }

    [Fact]
    public void TryComputeOrbitArc_ZeroTwoPiWrapAround_TakesShortestAngularPath()
    {
        const double cx = 0.0;
        const double cy = 0.0;
        const double r = 335.0;

        // 350 degrees -> 10 degrees should sweep +20 degrees (clockwise), NOT -340 degrees
        double a1 = 350.0 * Math.PI / 180.0;
        double a2 = 10.0 * Math.PI / 180.0;
        bool okForward = PsgArcGeometry.TryComputeOrbitArc(
            1, 3, r * Math.Cos(a1), r * Math.Sin(a1),
            1, 3, r * Math.Cos(a2), r * Math.Sin(a2),
            cx, cy, out PsgOrbitArc arcForward);

        Assert.True(okForward);
        Assert.Equal(20.0 * Math.PI / 180.0, arcForward.SweepAngleRad, 4);
        Assert.True(arcForward.IsClockwise);
        Assert.False(arcForward.IsLargeArc);

        // Midpoint should sit right on +X axis (angle 0)
        (double midX, double midY) = PsgArcGeometry.EvaluatePoint(arcForward, 0.5);
        Assert.Equal(r, midX, 2);
        Assert.Equal(0.0, midY, 2);

        // Reverse: 10 degrees -> 350 degrees should sweep -20 degrees (counter-clockwise)
        bool okReverse = PsgArcGeometry.TryComputeOrbitArc(
            1, 3, r * Math.Cos(a2), r * Math.Sin(a2),
            1, 3, r * Math.Cos(a1), r * Math.Sin(a1),
            cx, cy, out PsgOrbitArc arcReverse);

        Assert.True(okReverse);
        Assert.Equal(-20.0 * Math.PI / 180.0, arcReverse.SweepAngleRad, 4);
        Assert.False(arcReverse.IsClockwise);

        // Direct NormalizeShortestAngle boundary checks
        Assert.Equal(Math.PI, PsgArcGeometry.NormalizeShortestAngle(-Math.PI), 6);
        Assert.Equal(-Math.PI / 2.0, PsgArcGeometry.NormalizeShortestAngle(3.0 * Math.PI / 2.0), 6);
        Assert.Equal(Math.PI / 2.0, PsgArcGeometry.NormalizeShortestAngle(-3.0 * Math.PI / 2.0), 6);
    }

    [Fact]
    public void TryComputeOrbitArc_DifferentGroupOrOrbitOrOrbitZero_ReturnsFalse()
    {
        // Different group
        Assert.False(PsgArcGeometry.TryComputeOrbitArc(1, 2, 162, 0, 2, 2, 0, 162, 0, 0, out _));
        // Different orbit
        Assert.False(PsgArcGeometry.TryComputeOrbitArc(1, 1, 82, 0, 1, 2, 0, 162, 0, 0, out _));
        // Orbit 0 (group center)
        Assert.False(PsgArcGeometry.TryComputeOrbitArc(1, 0, 0, 0, 1, 0, 10, 0, 0, 0, out _));
        // Negative group index
        Assert.False(PsgArcGeometry.TryComputeOrbitArc(-1, 2, 162, 0, -1, 2, 0, 162, 0, 0, out _));
    }

    // ---------------------------------------------------------------------
    // 2. GameTextureCache: LRU eviction, missing fallback, sprite crop, dispose
    // ---------------------------------------------------------------------

    private sealed class TrackedResource : IDisposable
    {
        public TrackedResource(int width, int height)
        {
            Width = width;
            Height = height;
        }

        public int Width { get; }
        public int Height { get; }
        public bool IsDisposed { get; private set; }
        public void Dispose() => IsDisposed = true;
    }

    [Fact]
    public void GameTextureCache_LruEvictionAndDispose_DisposesEvictedAndRemainingResources()
    {
        byte[] ddsA = BuildMinimalRgbaDds(4, 4, 255, 0, 0, 255);
        byte[] ddsB = BuildMinimalRgbaDds(4, 4, 0, 255, 0, 255);
        byte[] ddsC = BuildMinimalRgbaDds(4, 4, 0, 0, 255, 255);

        var assets = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["Art/Icons/a.dds"] = ddsA,
            ["Art/Icons/b.dds"] = ddsB,
            ["Art/Icons/c.dds"] = ddsC,
        };

        var created = new List<TrackedResource>();
        using var cache = new GameTextureCache(
            path => assets.TryGetValue(path, out byte[]? b) ? b : null,
            maxEntries: 2,
            bitmapFactory: img =>
            {
                var r = new TrackedResource(img.Width, img.Height);
                created.Add(r);
                return r;
            });

        var resA = Assert.IsType<TrackedResource>(cache.GetOrLoadSync("Art/Icons/a.dds"));
        var resB = Assert.IsType<TrackedResource>(cache.GetOrLoadSync("Art/Icons/b.dds"));
        Assert.Equal(2, cache.CachedCount);
        Assert.False(resA.IsDisposed);
        Assert.False(resB.IsDisposed);

        // Touch A so B becomes least-recently-used
        var resA2 = cache.GetOrLoadSync("Art/Icons/a.dds");
        Assert.Same(resA, resA2);

        // Loading C must evict and dispose B, keeping A and C
        var resC = Assert.IsType<TrackedResource>(cache.GetOrLoadSync("Art/Icons/c.dds"));
        Assert.Equal(2, cache.CachedCount);
        Assert.True(resB.IsDisposed);
        Assert.False(resA.IsDisposed);
        Assert.False(resC.IsDisposed);

        // Dispose must dispose all remaining cached bitmaps
        cache.Dispose();
        Assert.Equal(0, cache.CachedCount);
        Assert.True(resA.IsDisposed);
        Assert.True(resC.IsDisposed);
    }

    [Fact]
    public void GameTextureCache_MissingAsset_ReturnsNullAndCachesNegativeLookup()
    {
        int readCalls = 0;
        using var cache = new GameTextureCache(
            _ =>
            {
                readCalls++;
                return null;
            },
            maxEntries: 16,
            bitmapFactory: img => new TrackedResource(img.Width, img.Height));

        Assert.Null(cache.GetOrLoadSync("Art/Missing/icon.dds"));
        Assert.Equal(1, readCalls);
        Assert.Equal(1, cache.MissingCount);

        // Second lookup hits negative cache and does not re-read
        Assert.Null(cache.GetOrLoadSync("Art/Missing/icon.dds"));
        Assert.Equal(1, readCalls);
    }

    [Fact]
    public void GameTextureCache_UiSpriteIndex_ParsesAndCropsSubRect()
    {
        // 8x8 atlas DDS
        byte[] atlasBytes = BuildMinimalRgbaDds(8, 8, 200, 160, 80, 255);
        string uiIndexText = "\"Art/2DArt/UIImages/InGame/TestPlate\" \"Art/Textures/Interface/Atlas1.dds\" 2 1 5 4\n";
        byte[] uiIndexBytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(uiIndexText)).ToArray();

        var assets = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["art/uiimages1.txt"] = uiIndexBytes,
            ["Art/Textures/Interface/Atlas1.dds"] = atlasBytes,
        };

        using var cache = new GameTextureCache(
            path => assets.TryGetValue(path, out byte[]? b) ? b : null,
            maxEntries: 16,
            bitmapFactory: img => new TrackedResource(img.Width, img.Height));

        var cropped = Assert.IsType<TrackedResource>(
            cache.GetOrLoadSync("Art/2DArt/UIImages/InGame/TestPlate", isUiSprite: true));
        Assert.Equal(4, cropped.Width);  // 5 - 2 + 1
        Assert.Equal(4, cropped.Height); // 4 - 1 + 1
    }

    // ---------------------------------------------------------------------
    // 3. GraphViewModel: In-Game Preview toggles + PSG group/icon metadata
    // ---------------------------------------------------------------------

    [Fact]
    public void GraphViewModel_InGamePreviewToggle_AndPsgGroupIconMetadata()
    {
        var psgDoc = new PassiveSkillGraphDocument(
            Version: 3,
            Kind: 0,
            Orbits: [1, 6, 12, 16, 40],
            Roots: [10u],
            Groups:
            [
                new PassiveSkillGraphGroup(
                    120f,
                    -80f,
                    0u,
                    3u,
                    0,
                    [
                        new PassiveSkillGraphNode(10u, 0u, 0u, [20u]),
                        new PassiveSkillGraphNode(20u, 2u, 0u, [30u]),
                        new PassiveSkillGraphNode(30u, 2u, 1u, []),
                    ]),
            ]);
        File.WriteAllBytes(
            Path.Combine(_workspaceDir, "metadata_passiveskillgraph.psg"),
            PassiveSkillGraphCodec.Instance.Write(psgDoc));

        byte[] datBytes = BuildPassiveSkillsDatWithPreviewMetadata(
        [
            (10, "root_start", "Class Start", "Art/2DArt/SkillIcons/passives/root.dds", false, false, false, false, true, false),
            (20, "iron_reflexes", "Iron Reflexes", "Art/2DArt/SkillIcons/passives/ironreflexes.dds", true, false, false, false, false, false),
            (30, "jewel_1", "Jewel Socket", "Art/2DArt/SkillIcons/passives/jewel.dds", false, false, true, false, false, false),
        ]);
        Directory.CreateDirectory(Path.Combine(_workspaceDir, "Data"));
        File.WriteAllBytes(Path.Combine(_workspaceDir, "Data", "PassiveSkills.datc64"), datBytes);

        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new GraphViewModel(assets, () => { });
        vm.RefreshGraphAssets();

        WorkspaceFileEntry psgAsset = Assert.Single(vm.GraphAssets, a => a.VirtualPath.EndsWith(".psg", StringComparison.OrdinalIgnoreCase));
        vm.SelectedGraphAsset = psgAsset;

        Assert.True(vm.IsPsgLoaded);
        Assert.False(vm.IsAtlasPsg);
        Assert.False(vm.IsInGamePreview);
        Assert.False(vm.IsInGamePreviewActive);
        Assert.False(vm.ShowAlignmentGuides);

        // Toggle In-Game Preview ON
        vm.ToggleInGamePreviewCommand.Execute(null);
        Assert.True(vm.IsInGamePreview);
        Assert.True(vm.IsInGamePreviewActive);

        // Toggle Alignment Guides ON and back OFF
        vm.ToggleAlignmentGuidesCommand.Execute(null);
        Assert.True(vm.ShowAlignmentGuides);
        vm.ToggleAlignmentGuidesCommand.Execute(null);
        Assert.False(vm.ShowAlignmentGuides);

        // Group metadata populated
        GraphGroupViewModel group = Assert.Single(vm.Groups);
        Assert.Equal(0, group.GroupIndex);
        Assert.Equal(120.0, group.X, 2);
        Assert.Equal(-80.0, group.Y, 2);
        Assert.Equal(3u, group.BackgroundOverride);
        Assert.Equal(2, group.MaxOrbit);
        Assert.Equal(new byte[] { 1, 6, 12, 16, 40 }, vm.PsgOrbits);

        // Node metadata populated (IconPath + typed passive flags)
        GraphNodeViewModel keystone = Assert.Single(vm.Nodes, n => n.Id == "20");
        Assert.Equal("Art/2DArt/SkillIcons/passives/ironreflexes.dds", keystone.IconPath);
        Assert.True(keystone.IsKeystone);
        Assert.False(keystone.IsNotable);
        Assert.Equal(0, keystone.GroupIndex);
        Assert.Equal(2, keystone.Orbit);
        Assert.Equal(0, keystone.OrbitIndex);
        Assert.Equal(3u, keystone.GroupBackground);

        GraphNodeViewModel jewel = Assert.Single(vm.Nodes, n => n.Id == "30");
        Assert.True(jewel.IsJewelSocket);
        Assert.Equal("Art/2DArt/SkillIcons/passives/jewel.dds", jewel.IconPath);

        GraphNodeViewModel root = Assert.Single(vm.Nodes, n => n.Id == "10");
        Assert.True(root.IsAscendancyStartingNode);
        Assert.True(root.IsRoot);

        // Dragging a PSG node shifts its group center live so group art stays aligned
        double oldGroupX = group.X;
        double oldGroupY = group.Y;
        vm.DragNodeTo(keystone, keystone.X + 50.0, keystone.Y - 25.0);
        Assert.Equal(oldGroupX + 50.0, group.X, 2);
        Assert.Equal(oldGroupY - 25.0, group.Y, 2);
    }

    // ---------------------------------------------------------------------
    // Minimal synthetic fixture builders (zero external/local file deps)
    // ---------------------------------------------------------------------

    private static byte[] BuildMinimalRgbaDds(int width, int height, byte r, byte g, byte b, byte a)
    {
        // Standard uncompressed 32-bit RGBA8888 DDS (4-byte magic + 124-byte DDS_HEADER + pixel data)
        int headerSize = 128;
        byte[] bytes = new byte[headerSize + (width * height * 4)];
        bytes[0] = (byte)'D';
        bytes[1] = (byte)'D';
        bytes[2] = (byte)'S';
        bytes[3] = (byte)' ';

        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), 124u);   // dwSize
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8, 4), 0x1007u); // CAPS | HEIGHT | WIDTH | PIXELFORMAT
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12, 4), (uint)height);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16, 4), (uint)width);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20, 4), (uint)(width * 4)); // pitch

        // DDS_PIXELFORMAT at offset 76
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(76, 4), 32u);    // dwSize
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(80, 4), 0x41u);  // DDPF_RGB | DDPF_ALPHAPIXELS
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(88, 4), 32u);    // dwRGBBitCount
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(92, 4), 0x000000FFu); // R mask
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(96, 4), 0x0000FF00u); // G mask
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(100, 4), 0x00FF0000u); // B mask
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(104, 4), 0xFF000000u); // A mask
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(108, 4), 0x1000u); // DDSCAPS_TEXTURE

        for (int i = headerSize; i < bytes.Length; i += 4)
        {
            bytes[i] = r;
            bytes[i + 1] = g;
            bytes[i + 2] = b;
            bytes[i + 3] = a;
        }

        return bytes;
    }

    private static byte[] BuildPassiveSkillsDatWithPreviewMetadata(
        IReadOnlyList<(ushort GraphId, string Id, string Name, string IconPath, bool IsKeystone, bool IsNotable, bool IsJewelSocket, bool IsMultipleChoice, bool IsAscendancyStartingNode, bool IsJustIcon)> rows)
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().Tables["PassiveSkills"];
        Dat64ColumnSchema idCol = schema.Columns.Single(static c => c.Name == "Id");
        Dat64ColumnSchema iconCol = schema.Columns.Single(static c => c.Name == "Icon_DDSFile");
        Dat64ColumnSchema gidCol = schema.Columns.Single(static c => c.Name == "PassiveSkillGraphId");
        Dat64ColumnSchema nameCol = schema.Columns.Single(static c => c.Name == "Name");
        Dat64ColumnSchema keystoneCol = schema.Columns.Single(static c => c.Name == "IsKeystone");
        Dat64ColumnSchema notableCol = schema.Columns.Single(static c => c.Name == "IsNotable");
        Dat64ColumnSchema justIconCol = schema.Columns.Single(static c => c.Name == "IsJustIcon");
        Dat64ColumnSchema jewelCol = schema.Columns.Single(static c => c.Name == "IsJewelSocket");
        Dat64ColumnSchema ascStartCol = schema.Columns.Single(static c => c.Name == "IsAscendancyStartingNode");
        Dat64ColumnSchema multiChoiceCol = schema.Columns.Single(static c => c.Name == "IsMultipleChoice");

        byte[] sentinel = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(sentinel, Dat64Table.Sentinel);
        var emptyTable = new Dat64Table(0, schema.RowStride, [], sentinel, utf32Strings: false);
        var patcher = new Dat64TablePatcher(emptyTable);

        foreach (var r in rows)
        {
            byte[] row = patcher.CreateBlankRow(schema);
            patcher.SetStringFresh(row, idCol.Offset, r.Id);
            patcher.SetStringFresh(row, iconCol.Offset, r.IconPath);
            Dat64TablePatcher.WriteUInt16(row, gidCol.Offset, r.GraphId);
            patcher.SetStringFresh(row, nameCol.Offset, r.Name);
            Dat64TablePatcher.WriteBool(row, keystoneCol.Offset, r.IsKeystone);
            Dat64TablePatcher.WriteBool(row, notableCol.Offset, r.IsNotable);
            Dat64TablePatcher.WriteBool(row, justIconCol.Offset, r.IsJustIcon);
            Dat64TablePatcher.WriteBool(row, jewelCol.Offset, r.IsJewelSocket);
            Dat64TablePatcher.WriteBool(row, ascStartCol.Offset, r.IsAscendancyStartingNode);
            Dat64TablePatcher.WriteBool(row, multiChoiceCol.Offset, r.IsMultipleChoice);
            patcher.AppendRow(row);
        }

        return patcher.BuildAndVerify().Serialize();
    }

    // ---------------------------------------------------------------------
    // 5. PsgPreviewRules: visibility, connector filtering, group tiers, sprites
    // ---------------------------------------------------------------------

    [Fact]
    public void PsgPreviewRules_HidesAnointmentProxyExpansion_AndFiltersStrayConnectors()
    {
        var witch = MakeNode("54447", "psg_root", new() { ["isRoot"] = "true", ["classStartKey"] = "Int" });
        var starter = MakeNode("57264", "psg_node", new());
        var necroStart = MakeNode("60791", "psg_node", new() { ["isAscendancyStartingNode"] = "true", ["ascendancyId"] = "Necromancer" });
        var necroNode = MakeNode("60792", "psg_node", new() { ["ascendancyId"] = "Necromancer" });
        var occultistNode = MakeNode("18378", "psg_node", new() { ["ascendancyId"] = "Occultist" });
        var anointOnly = MakeNode("33722", "psg_notable", new() { ["isNotable"] = "true", ["isAnointmentOnly"] = "true" });
        var proxy = MakeNode("99001", "psg_node", new() { ["isProxy"] = "true" });
        var expansion = MakeNode("99002", "psg_node", new() { ["isExpansion"] = "true" });
        var mastery = MakeNode("99003", "psg_mastery", new() { ["isMastery"] = "true" });

        Assert.True(PsgPreviewRules.ShouldShowNodeInGamePreview(witch));
        Assert.True(PsgPreviewRules.ShouldShowNodeInGamePreview(starter));
        Assert.True(PsgPreviewRules.ShouldShowNodeInGamePreview(necroStart));
        Assert.True(PsgPreviewRules.ShouldShowNodeInGamePreview(mastery));
        Assert.False(PsgPreviewRules.ShouldShowNodeInGamePreview(anointOnly));
        Assert.False(PsgPreviewRules.ShouldShowNodeInGamePreview(proxy));
        Assert.False(PsgPreviewRules.ShouldShowNodeInGamePreview(expansion));

        // Valid main-to-main and same-ascendancy connectors pass
        Assert.True(PsgPreviewRules.ShouldDrawConnectorInGamePreview(witch, starter));
        Assert.True(PsgPreviewRules.ShouldDrawConnectorInGamePreview(necroStart, necroNode));

        // Cross-boundary main <-> Ascendancy, cross-Ascendancy, Mastery, and hidden-node connectors are filtered
        Assert.False(PsgPreviewRules.ShouldDrawConnectorInGamePreview(witch, necroStart));
        Assert.False(PsgPreviewRules.ShouldDrawConnectorInGamePreview(necroNode, occultistNode));
        Assert.False(PsgPreviewRules.ShouldDrawConnectorInGamePreview(starter, mastery));
        Assert.False(PsgPreviewRules.ShouldDrawConnectorInGamePreview(starter, anointOnly));
    }

    [Fact]
    public void PsgPreviewRules_AutoInfersGroupBackgroundTier_AndResolvesSprites()
    {
        var wheelGroup = new GraphGroupViewModel(new GraphGroupDto(432, -4.1, -4501.3, BackgroundOverride: 0, MaxOrbit: 6));
        var wheelNodes = new[]
        {
            MakeNode("1", "psg_node", new() { ["orbit"] = "2" }),
            MakeNode("2", "psg_node", new() { ["orbit"] = "5" }),
            MakeNode("3", "psg_node", new() { ["orbit"] = "6" }),
        };
        // Max orbit in {1,2,3} is 2 -> Medium medallion
        Assert.Equal(2, PsgPreviewRules.ResolveGroupBackgroundTier(wheelGroup, wheelNodes));

        // Class Start group never gets PSGroupBackground
        var startGroup = new GraphGroupViewModel(new GraphGroupDto(433, -4.1, -3179.9, BackgroundOverride: 0, MaxOrbit: 3));
        var startNodes = new[]
        {
            MakeNode("54447", "psg_root", new() { ["isRoot"] = "true", ["classStartKey"] = "Int", ["orbit"] = "0" }),
            MakeNode("57264", "psg_node", new() { ["orbit"] = "3" }),
        };
        Assert.Equal(0, PsgPreviewRules.ResolveGroupBackgroundTier(startGroup, startNodes));

        // Pure orbit-6 bridge group gets no medallion
        var bridgeGroup = new GraphGroupViewModel(new GraphGroupDto(420, -482.9, -4439.5, BackgroundOverride: 0, MaxOrbit: 6));
        var bridgeNodes = new[] { MakeNode("36542", "psg_node", new() { ["orbit"] = "6" }) };
        Assert.Equal(0, PsgPreviewRules.ResolveGroupBackgroundTier(bridgeGroup, bridgeNodes));

        // Passive LargeHalf mirrors bottom; Atlas Large is full circle (no mirror)
        var (passiveLarge, passiveMirror) = PsgPreviewRules.ResolveGroupBackgroundSpriteSpec(3, isAtlas: false);
        Assert.Equal(PsgPreviewRules.PassiveGroupLargeHalfSprite, passiveLarge);
        Assert.True(passiveMirror);

        var (atlasLarge, atlasMirror) = PsgPreviewRules.ResolveGroupBackgroundSpriteSpec(3, isAtlas: true);
        Assert.Equal(PsgPreviewRules.AtlasGroupLargeSprite, atlasLarge);
        Assert.False(atlasMirror);

        // Node frame resolution matches PoE 3.29 sprite names
        var jewel = MakeNode("77", "psg_jewel", new() { ["isJewelSocket"] = "true" });
        Assert.Equal(PsgPreviewRules.PassiveFrameJewelNormal, PsgPreviewRules.ResolveNodeFrameSpriteName(jewel, isAtlas: false));
        jewel.IsSelected = true;
        Assert.Equal(PsgPreviewRules.PassiveFrameJewelActive, PsgPreviewRules.ResolveNodeFrameSpriteName(jewel, isAtlas: false));

        // Class start portrait mapping
        Assert.Equal("Int", PsgPreviewRules.MapPreviewClassToKey("Witch"));
        Assert.Equal(
            "Art/2DArt/UIImages/InGame/Classes/Int/PassiveSkillScreenStartNodeBackground",
            PsgPreviewRules.GetClassStartActiveSprite("Int"));
    }

    // ---------------------------------------------------------------------
    // 6. Edge selection + Delete key UX (GraphViewModel.DeleteSelection)
    // ---------------------------------------------------------------------

    [Fact]
    public void GraphViewModel_DeleteSelection_DisconnectsSelectedEdge_AndFallsBackToNodeDelete()
    {
        var psgDoc = new PassiveSkillGraphDocument(
            Version: 3,
            Kind: 0,
            Orbits: [1, 6, 12, 16, 40],
            Roots: [10u],
            Groups:
            [
                new PassiveSkillGraphGroup(
                    0f,
                    0f,
                    0u,
                    0u,
                    0,
                    [
                        new PassiveSkillGraphNode(10u, 0u, 0u, [20u]),
                        new PassiveSkillGraphNode(20u, 2u, 0u, [30u]),
                        new PassiveSkillGraphNode(30u, 2u, 1u, []),
                    ]),
            ]);
        File.WriteAllBytes(
            Path.Combine(_workspaceDir, "metadata_passiveskillgraph.psg"),
            PassiveSkillGraphCodec.Instance.Write(psgDoc));

        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new GraphViewModel(assets, () => { });
        vm.RefreshGraphAssets();
        vm.SelectedGraphAsset = Assert.Single(vm.GraphAssets, a => a.VirtualPath.EndsWith(".psg", StringComparison.OrdinalIgnoreCase));

        Assert.Equal(3, vm.Nodes.Count);
        Assert.Equal(2, vm.Edges.Count);

        // Select the edge between 20 and 30 and press Delete -> disconnects ONLY that edge, nodes stay intact
        GraphEdgeViewModel edge2030 = Assert.Single(vm.Edges, e =>
            (e.SourceId == "20" && e.TargetId == "30") || (e.SourceId == "30" && e.TargetId == "20"));
        vm.SelectedEdge = edge2030;

        Assert.True(vm.DeleteSelection());
        Assert.Null(vm.SelectedEdge);
        Assert.Equal(3, vm.Nodes.Count);
        Assert.Single(vm.Edges);

        // With no edge selected and node 30 selected, Delete removes node 30
        vm.SelectedNode = Assert.Single(vm.Nodes, n => n.Id == "30");
        Assert.True(vm.DeleteSelection());
        Assert.Equal(2, vm.Nodes.Count);
        Assert.DoesNotContain(vm.Nodes, n => n.Id == "30");
    }

    private static GraphNodeViewModel MakeNode(string id, string kind, Dictionary<string, string> props)
        => new(new GraphNodeDto(id, id, kind, 0.0, 0.0, props), "psg");
}
