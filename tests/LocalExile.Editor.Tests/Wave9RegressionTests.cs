using System.Text;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class Wave9RegressionTests : IDisposable
{
    private readonly string _tempRoot;

    public Wave9RegressionTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "le-editor-wave9-reg-" + Guid.NewGuid().ToString("N"));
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

    private static string CreateTestSqliteDb(string fullPath)
    {
        using var conn = new SqliteConnection($"Data Source={fullPath}");
        conn.Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE PassiveSkills (Id INTEGER PRIMARY KEY, Name TEXT NOT NULL);
            INSERT INTO PassiveSkills (Id, Name) VALUES (1, 'Oak');
            """;
        cmd.ExecuteNonQuery();
        return fullPath;
    }

    // 1. P1 (BUG_W8R2_001 / M079): ConfirmSaveAndCloseTab persists edited DocumentText before closing
    [Fact]
    public void MainWindow_ConfirmSaveAndCloseTab_PersistsEditedDocumentText()
    {
        (AssetService assets, string wsDir) = CreateSession();
        using (assets)
        {
            string qaDir = Path.Combine(wsDir, "qa");
            Directory.CreateDirectory(qaDir);
            string docPath = Path.Combine(qaDir, "m079_save_close.txt");
            File.WriteAllText(docPath, "initial-b");

            var vm = new MainWindowViewModel(assets);
            WorkspaceTabItem tab = vm.OpenAssetTab("qa/m079_save_close.txt");
            vm.DocumentText = "saved-b";

            vm.CloseTab(tab);
            Assert.True(vm.HasPendingCloseTab);
            Assert.Same(tab, vm.PendingCloseTab);

            vm.ConfirmSaveAndCloseTab();
            Assert.False(vm.HasPendingCloseTab);
            Assert.DoesNotContain(tab, vm.OpenTabs);
            Assert.Equal("saved-b", File.ReadAllText(docPath));
        }
    }

    // 2. P1 (M086): Missing --other-mod / CompareModFolder returns ERR_NOT_FOUND instead of silent skip
    [Fact]
    public void ModConflictService_MissingOtherModFolder_ThrowsNotFound()
    {
        (AssetService assets, string wsDir) = CreateSession();
        using (assets)
        {
            string missingDir = Path.Combine(wsDir, "does_not_exist_other_mod_xyz");

            EditorException ex = Assert.Throws<EditorException>(() => assets.ModConflicts.Analyze(missingDir));
            Assert.Equal(EditorErrorCodes.NotFound, ex.ErrorCode);

            var packagerVm = new ModPackagerViewModel(assets, _ => { });
            packagerVm.CompareModFolder = missingDir;
            ModConflictReport report = packagerVm.RunConflictCheck();

            Assert.Contains(EditorErrorCodes.NotFound, packagerVm.ConflictSummary, StringComparison.Ordinal);
            Assert.Equal(missingDir, report.ComparedModPath);
            Assert.Empty(packagerVm.ConflictItems);
        }
    }

    // 3. P2 (M081): Invalid semver emits PKG_INVALID_VERSION warning; valid semver emits none
    [Fact]
    public void ModPackagerService_SemverValidation_EmitsWarningForInvalidVersion()
    {
        (AssetService assets, string wsDir) = CreateSession();
        using (assets)
        {
            string qaDir = Path.Combine(wsDir, "qa");
            Directory.CreateDirectory(qaDir);
            File.WriteAllText(Path.Combine(qaDir, "sample.txt"), "hello world\n");
            string outDir = Path.Combine(_tempRoot, "pkg-out");

            ModPackageResult bad = assets.ModPackager.PackageMod(new ModPackageRequest(
                Id: "qa-mod-081-bad",
                Name: "QA Bad Ver",
                Version: "not-a-semver",
                Author: "QA",
                Description: "bad semver",
                MinClientVersion: "0.5.0",
                OutputDirectory: outDir));

            Assert.True(bad.Ok);
            Assert.NotNull(bad.Warnings);
            PreflightIssue warning = Assert.Single(bad.Warnings);
            Assert.Equal("warning", warning.Severity);
            Assert.Contains("PKG_INVALID_VERSION", warning.Message, StringComparison.Ordinal);
            Assert.Contains("PKG_INVALID_VERSION", bad.Summary, StringComparison.Ordinal);

            ModPackageResult good = assets.ModPackager.PackageMod(new ModPackageRequest(
                Id: "qa-mod-081-good",
                Name: "QA Good Ver",
                Version: "1.2.3-alpha.1+build.7",
                Author: "QA",
                Description: "good semver",
                MinClientVersion: "0.5.0",
                OutputDirectory: outDir));

            Assert.True(good.Ok);
            Assert.NotNull(good.Warnings);
            Assert.Empty(good.Warnings);
            Assert.DoesNotContain("PKG_INVALID_VERSION", good.Summary, StringComparison.Ordinal);
        }
    }

    // 4. P2 (M088): Stale SqlResultText cleared/replaced on ERR_SQL_UNSAFE rejection
    [Fact]
    public void DataTableEditorViewModel_UnsafeStageSql_ReplacesStaleSqlResultText()
    {
        (AssetService assets, string wsDir) = CreateSession();
        using (assets)
        {
            string dbPath = CreateTestSqliteDb(Path.Combine(wsDir, "qa_m088.db"));
            Assert.True(File.Exists(dbPath));

            var vm = new DataTableEditorViewModel(assets, () => { });
            Assert.Contains("qa_m088.db", vm.Databases);
            vm.SelectedDatabase = "qa_m088.db";
            vm.SqlQueryText = "SELECT * FROM PassiveSkills;";
            vm.ExecuteSqlQuery();
            Assert.Contains("Oak", vm.SqlResultText, StringComparison.Ordinal);

            vm.StagedSqlText = "DROP TABLE PassiveSkills;";
            vm.ExecuteStageSql(dryRun: true);

            Assert.Contains(EditorErrorCodes.SqlUnsafe, vm.StatusMessage, StringComparison.Ordinal);
            Assert.Contains(EditorErrorCodes.SqlUnsafe, vm.SqlResultText, StringComparison.Ordinal);
            Assert.DoesNotContain("Oak", vm.SqlResultText, StringComparison.Ordinal);
        }
    }

    // 5. P2 (M084): Corrupt serverDbPath inside workspace is not reported twice
    [Fact]
    public void WorkspacePreflightService_CorruptInWorkspaceServerDb_ReportsSingleError()
    {
        (AssetService assets, string wsDir) = CreateSession();
        using (assets)
        {
            string corruptDb = Path.Combine(wsDir, "corrupt_server.db");
            File.WriteAllBytes(corruptDb, Encoding.ASCII.GetBytes("NOT_A_SQLITE_DATABASE_HEADER_XYZ"));

            PreflightReport report = assets.Preflight.ValidateWorkspace(serverDbPath: corruptDb);

            Assert.False(report.Ok);
            Assert.Single(report.Errors);
        }
    }
}
