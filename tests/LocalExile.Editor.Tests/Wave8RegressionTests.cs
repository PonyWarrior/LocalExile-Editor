using System.Text;
using System.Text.Json.Nodes;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;
using LocalExile.Editor.Mcp;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class Wave8RegressionTests : IDisposable
{
    private readonly string _tempRoot;

    public Wave8RegressionTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "le-editor-wave8-reg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try { Directory.Delete(_tempRoot, recursive: true); } catch { /* ignore */ }
        }
    }

    private (AssetService Assets, string WorkspaceDir) CreateSession(bool allowWrites = true)
    {
        string wsDir = Path.Combine(_tempRoot, "ws-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(wsDir);
        var workspace = new EditorWorkspace(wsDir, allowWrites: allowWrites);
        return (new AssetService(workspace), wsDir);
    }

    private static JsonObject CallMcpTool(McpServer server, string toolName, JsonObject args)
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
        string? respJson = server.HandleLine(req.ToJsonString());
        Assert.NotNull(respJson);
        JsonObject resp = JsonNode.Parse(respJson!)!.AsObject();
        string text = resp["result"]!["content"]![0]!["text"]!.GetValue<string>();
        return JsonNode.Parse(text)!.AsObject();
    }

    // 1. P2 (BUG_W7R2_001 / M064): Accept BOTH RIFF and FSB5 magic for .bank files
    [Fact]
    public void BankValidation_AcceptsRiffAndFsb5_AndRejectsInvalid()
    {
        (AssetService assets, string wsDir) = CreateSession();
        using (assets)
        {
            string fmodDir = Path.Combine(wsDir, "fmod", "Desktop");
            Directory.CreateDirectory(fmodDir);
            File.WriteAllBytes(Path.Combine(fmodDir, "riff.bank"), Encoding.ASCII.GetBytes("RIFF\x24\x00\x00\x00FEV "));
            File.WriteAllBytes(Path.Combine(fmodDir, "fsb5.bank"), Encoding.ASCII.GetBytes("FSB5\x01\x00\x00\x00"));
            File.WriteAllBytes(Path.Combine(fmodDir, "bad.bank"), Encoding.ASCII.GetBytes("NOPE\x00\x00\x00\x00"));

            AssetValidateResult riffVal = assets.ValidateAsset("fmod/Desktop/riff.bank");
            Assert.True(riffVal.Valid);
            Assert.DoesNotContain(riffVal.Diagnostics, d => d.Code == "BANK001");

            AssetValidateResult fsbVal = assets.ValidateAsset("fmod/Desktop/fsb5.bank");
            Assert.True(fsbVal.Valid);
            Assert.DoesNotContain(fsbVal.Diagnostics, d => d.Code == "BANK001");

            AssetValidateResult badVal = assets.ValidateAsset("fmod/Desktop/bad.bank");
            Assert.False(badVal.Valid);
            Assert.Contains(badVal.Diagnostics, d => d.Code == "BANK001");

            var inspector = new StructuredAssetInspectorViewModel(assets, () => { });
            inspector.LoadAssetByPath("fmod/Desktop/riff.bank");
            Assert.DoesNotContain(inspector.Diagnostics, d => d.Code == "BANK001");
            inspector.LoadAssetByPath("fmod/Desktop/bad.bank");
            Assert.Contains(inspector.Diagnostics, d => d.Code == "BANK001");
        }
    }

    // 2. P1 (M074): CommandPaletteViewModel searches file contents via WorkspaceSearchService
    [Fact]
    public void CommandPalette_FindsFileContentMatches()
    {
        (AssetService assets, string wsDir) = CreateSession();
        using (assets)
        {
            string qaDir = Path.Combine(wsDir, "qa");
            Directory.CreateDirectory(qaDir);
            File.WriteAllText(Path.Combine(qaDir, "m074_note.txt"), "hello UNIQUE_QA_CONTENT_TOKEN_98765 world\n");

            string? opened = null;
            var palette = new CommandPaletteViewModel(
                assets,
                path => opened = path,
                (_, _) => { },
                (_, _) => { },
                (_, _) => { });

            palette.Open();
            palette.Query = "UNIQUE_QA_CONTENT_TOKEN_98765";

            CommandPaletteItem hit = Assert.Single(palette.Results, r => r.Category == "Content");
            Assert.Contains("qa/m074_note.txt", hit.Subtitle, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("UNIQUE_QA_CONTENT_TOKEN_98765", hit.Subtitle, StringComparison.Ordinal);

            palette.ExecuteItem(hit);
            Assert.Equal("qa/m074_note.txt", opened);
        }
    }

    // 3. P1 (M074): MCP workspace_search routes content & regex through WorkspaceSearchService
    [Fact]
    public void Mcp_WorkspaceSearch_ContentAndInvalidRegex()
    {
        (AssetService assets, string wsDir) = CreateSession();
        using (assets)
        {
            string qaDir = Path.Combine(wsDir, "qa");
            Directory.CreateDirectory(qaDir);
            File.WriteAllText(Path.Combine(qaDir, "m074.txt"), "alpha UNIQUE_MCP_TOKEN_42 beta\n");

            var server = new McpServer(assets);

            JsonObject contentHit = CallMcpTool(server, "workspace_search", new JsonObject
            {
                ["query"] = "UNIQUE_MCP_TOKEN_42",
                ["searchContent"] = true,
            });
            Assert.True(contentHit["ok"]!.GetValue<bool>());
            JsonArray hits = contentHit["data"]!.AsArray();
            Assert.Single(hits);
            Assert.Equal("content", hits[0]!["matchKind"]!.GetValue<string>());
            Assert.Equal("qa/m074.txt", hits[0]!["virtualPath"]!.GetValue<string>());

            JsonObject badRegex = CallMcpTool(server, "workspace_search", new JsonObject
            {
                ["query"] = "a[b",
                ["useRegex"] = true,
            });
            Assert.False(badRegex["ok"]!.GetValue<bool>());
            Assert.Equal(EditorErrorCodes.InvalidArgument, badRegex["errorCode"]!.GetValue<string>());
        }
    }

    // 4 & 10. P1/P2 (M079): CloseTab dirty guard & SyncOpenTabDirtyStates
    [Fact]
    public void MainWindow_CloseTab_GuardsDirtyTabs_AndSupportsConfirmOrCancel()
    {
        (AssetService assets, string wsDir) = CreateSession();
        using (assets)
        {
            string qaDir = Path.Combine(wsDir, "qa");
            Directory.CreateDirectory(qaDir);
            string docPath = Path.Combine(qaDir, "m079_doc.txt");
            File.WriteAllText(docPath, "original");

            var vm = new MainWindowViewModel(assets);
            WorkspaceTabItem tab = vm.OpenAssetTab("qa/m079_doc.txt");
            vm.DocumentText = "unsaved-edit";

            vm.CloseTab(tab);
            Assert.Contains(tab, vm.OpenTabs);
            Assert.True(vm.HasPendingCloseTab);
            Assert.Same(tab, vm.PendingCloseTab);

            vm.CancelCloseTab();
            Assert.False(vm.HasPendingCloseTab);
            Assert.Contains(tab, vm.OpenTabs);

            vm.CloseTab(tab);
            Assert.True(vm.HasPendingCloseTab);
            vm.ConfirmDiscardAndCloseTab();
            Assert.False(vm.HasPendingCloseTab);
            Assert.DoesNotContain(tab, vm.OpenTabs);
            Assert.Equal("original", File.ReadAllText(docPath));
        }
    }

    // 5. P1 (M080): Revision history wired into StructuredAssetInspectorViewModel & ChangesSummaryViewModel
    [Fact]
    public void RevisionHistory_ListAndRestore_InInspectorAndChangesSummary()
    {
        (AssetService assets, string wsDir) = CreateSession();
        using (assets)
        {
            string otDir = Path.Combine(wsDir, "metadata", "items");
            Directory.CreateDirectory(otDir);
            string relPath = "metadata/items/m080.ot";
            string fullPath = Path.Combine(otDir, "m080.ot");
            File.WriteAllText(fullPath, "extends \"nothing\"\n\nBase\n{\n\tlife = 100\n}\n");

            Assert.True(assets.PatchAsset(relPath, new AssetPatchRequest(Text: "extends \"nothing\"\n\nBase\n{\n\tlife = 200\n}\n")).Ok);
            Assert.True(assets.PatchAsset(relPath, new AssetPatchRequest(Text: "extends \"nothing\"\n\nBase\n{\n\tlife = 300\n}\n")).Ok);

            var inspector = new StructuredAssetInspectorViewModel(assets, () => { });
            inspector.LoadAssetByPath(relPath);
            Assert.True(inspector.HasRevisions);
            Assert.True(inspector.CanRestoreRevision);
            Assert.True(inspector.Revisions.Count >= 2);

            RevisionEntry oldest = inspector.Revisions[^1];
            inspector.SelectedRevision = oldest;
            inspector.RestoreSelectedRevision();
            Assert.Contains("life = 100", File.ReadAllText(fullPath));

            var changes = new ChangesSummaryViewModel(assets, () => { }, _ => { });
            changes.Refresh();
            ChangedFileItemViewModel item = Assert.Single(changes.ChangedFiles, f => f.VirtualPath == relPath);
            changes.SelectedChangedFile = item;
            Assert.True(changes.HasRevisions);
            Assert.True(changes.CanRestoreRevision);
        }
    }

    // 6. P2 (M071): Duplicate snapshot names rejected (case-insensitive)
    [Fact]
    public void WorkspaceSnapshot_RejectsDuplicateNamesCaseInsensitive()
    {
        (AssetService assets, _) = CreateSession();
        using (assets)
        {
            WorkspaceSnapshotInfo first = assets.Snapshots.CreateSnapshot("qa-snap-dup");
            Assert.Equal("qa-snap-dup", first.Name);

            EditorException ex = Assert.Throws<EditorException>(() => assets.Snapshots.CreateSnapshot("QA-SNAP-DUP"));
            Assert.Equal(EditorErrorCodes.Conflict, ex.ErrorCode);
        }
    }

    // 7. P2 (M076): PatchAsset checks EnsureWritesAllowed BEFORE missing-file/find lookup
    [Fact]
    public void PatchAsset_ReadOnlyGuard_RunsBeforeNotFound()
    {
        (AssetService assets, _) = CreateSession(allowWrites: false);
        using (assets)
        {
            EditorException ex = Assert.Throws<EditorException>(() =>
                assets.PatchAsset("qa/missing.ui", new AssetPatchRequest(Find: "a", Replace: "b"), dryRun: false));
            Assert.Equal(EditorErrorCodes.ReadOnlyMode, ex.ErrorCode);
        }
    }

    // 8. P2 (M077): PatchAsset returns Failure on path traversal instead of throwing
    [Fact]
    public void PatchAsset_PathTraversal_ReturnsFailureResult()
    {
        (AssetService assets, _) = CreateSession();
        using (assets)
        {
            foreach (string bad in new[] { "../../escape.txt", @"..\..\secret.txt", @"C:\Windows\win.ini", "//server/share/a.txt" })
            {
                AssetOperationResult<AssetReadResult> res = assets.PatchAsset(bad, new AssetPatchRequest(Text: "x"));
                Assert.False(res.Ok);
                Assert.Equal(EditorErrorCodes.PathOutsideWorkspace, res.ErrorCode);
            }
        }
    }
}
