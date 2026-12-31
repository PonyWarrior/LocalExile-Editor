using System.Diagnostics;
using System.Net;
using System.Text;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Tools;
using LocalExile.Editor.Core.Transactions;
using LocalExile.Editor.Core.Workspace;
using LocalExile.Editor.LiveMcp;
using LocalExile.Editor.Mcp;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class HardeningRegressionTests : IDisposable
{
    private readonly string _tempDir;

    public HardeningRegressionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "le-editor-hardening-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    // 1. ReadBoundedLineAsync: non-peekable TextReader & cancellation

    [Fact]
    public async Task ReadBoundedLineAsync_NonPeekableReader_ReadsLinesAndEnforcesCap()
    {
        using var reader = new NonPeekableTextReader("abc\r\n1234567890\nnext\ntail");

        (string? line1, bool tooLong1) = await McpServer.ReadBoundedLineAsync(reader, maxChars: 5, CancellationToken.None);
        Assert.False(tooLong1);
        Assert.Equal("abc", line1);

        (string? line2, bool tooLong2) = await McpServer.ReadBoundedLineAsync(reader, maxChars: 5, CancellationToken.None);
        Assert.True(tooLong2);
        Assert.Null(line2);

        (string? line3, bool tooLong3) = await McpServer.ReadBoundedLineAsync(reader, maxChars: 5, CancellationToken.None);
        Assert.False(tooLong3);
        Assert.Equal("next", line3);

        (string? line4, bool tooLong4) = await McpServer.ReadBoundedLineAsync(reader, maxChars: 5, CancellationToken.None);
        Assert.False(tooLong4);
        Assert.Equal("tail", line4);

        (string? eof, bool tooLongEof) = await McpServer.ReadBoundedLineAsync(reader, maxChars: 5, CancellationToken.None);
        Assert.False(tooLongEof);
        Assert.Null(eof);
    }

    [Fact]
    public async Task ReadBoundedLineAsync_CancelsCleanlyWithoutCallingPeek()
    {
        using var reader = new BlockingNoPeekTextReader();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => McpServer.ReadBoundedLineAsync(reader, maxChars: 1024, cts.Token));
        Assert.False(reader.PeekCalled);
    }

    // 2. Concurrent Undo / Redo / CommitAll serialization

    [Fact]
    public async Task WorkspaceTransactionLog_ConcurrentCommitUndoRedo_AreSerialized()
    {
        using var ws = new EditorWorkspace(_tempDir, allowWrites: true);
        var log = new WorkspaceTransactionLog(ws);

        // Concurrent CommitAll: exactly one commit succeeds, all others see no staged changes.
        log.StageTextEdit("notes.txt", "version-1\n", "commit-1");
        using var commitStart = new ManualResetEventSlim(false);
        Task<WorkspaceCommitResult>[] commitTasks = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() =>
            {
                commitStart.Wait();
                return log.CommitAll("concurrent-commit");
            }))
            .ToArray();

        commitStart.Set();
        WorkspaceCommitResult[] commitResults = await Task.WhenAll(commitTasks);

        Assert.Equal(1, commitResults.Count(r => r.TransactionId is not null));
        Assert.Equal(7, commitResults.Count(r => r.TransactionId is null));
        Assert.Equal(1, log.UndoCount);
        Assert.Equal(0, log.RedoCount);
        Assert.Equal(0, log.StagedCount);

        // Concurrent Undo: exactly one succeeds, all others throw ERR_NOT_FOUND, RedoCount == 1.
        using var undoStart = new ManualResetEventSlim(false);
        Task<(bool Ok, string? ErrorCode)>[] undoTasks = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() =>
            {
                undoStart.Wait();
                try
                {
                    log.Undo();
                    return (true, (string?)null);
                }
                catch (EditorException ex)
                {
                    return (false, (string?)ex.ErrorCode);
                }
            }))
            .ToArray();

        undoStart.Set();
        (bool Ok, string? ErrorCode)[] undoResults = await Task.WhenAll(undoTasks);

        Assert.Equal(1, undoResults.Count(r => r.Ok));
        Assert.Equal(7, undoResults.Count(r => !r.Ok && r.ErrorCode == EditorErrorCodes.NotFound));
        Assert.Equal(0, log.UndoCount);
        Assert.Equal(1, log.RedoCount);

        // Concurrent Redo: exactly one succeeds, all others throw ERR_NOT_FOUND, UndoCount == 1.
        using var redoStart = new ManualResetEventSlim(false);
        Task<(bool Ok, string? ErrorCode)>[] redoTasks = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() =>
            {
                redoStart.Wait();
                try
                {
                    log.Redo();
                    return (true, (string?)null);
                }
                catch (EditorException ex)
                {
                    return (false, (string?)ex.ErrorCode);
                }
            }))
            .ToArray();

        redoStart.Set();
        (bool Ok, string? ErrorCode)[] redoResults = await Task.WhenAll(redoTasks);

        Assert.Equal(1, redoResults.Count(r => r.Ok));
        Assert.Equal(7, redoResults.Count(r => !r.Ok && r.ErrorCode == EditorErrorCodes.NotFound));
        Assert.Equal(1, log.UndoCount);
        Assert.Equal(0, log.RedoCount);

        // Concurrent CommitAll + DiscardAll + GetStatus: serialized under MutationSemaphore.
        log.StageTextEdit("notes2.txt", "version-2\n", "commit-2");
        using var mixStart = new ManualResetEventSlim(false);
        Task<bool>[] mixTasks = Enumerable.Range(0, 6)
            .Select(i => Task.Run(() =>
            {
                mixStart.Wait();
                if (i == 0)
                {
                    WorkspaceCommitResult c = log.CommitAll("mix-commit");
                    return c.TransactionId is not null;
                }

                if (i == 1)
                {
                    IReadOnlyList<string> d = log.DiscardAll();
                    return d.Count > 0;
                }

                WorkspaceTransactionStatus st = log.GetStatus();
                Assert.Equal(st.UndoCount, st.History.Count);
                Assert.Equal(st.StagedCount, st.StagedPaths.Count);
                return false;
            }))
            .ToArray();

        mixStart.Set();
        bool[] mixWinners = await Task.WhenAll(mixTasks);
        // Exactly one of CommitAll or DiscardAll won the staged edit, never both.
        Assert.Equal(1, mixWinners.Count(w => w));
        Assert.Equal(0, log.StagedCount);
    }

    // 3. Symlink / junction traversal & forbidden metadata target rejection

    [Fact]
    public void EditorWorkspace_RejectsDirectoryLinksToOutsideAndForbiddenMetadataDirs()
    {
        string wsDir = Path.Combine(_tempDir, "ws");
        string outsideDir = Path.Combine(_tempDir, "outside");
        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(outsideDir);
        File.WriteAllText(Path.Combine(outsideDir, "secret.txt"), "secret");

        string gitDir = Path.Combine(wsDir, ".git");
        string leEditorDir = Path.Combine(wsDir, ".le-editor");
        string bakDir = Path.Combine(wsDir, "stash.bak");
        Directory.CreateDirectory(gitDir);
        Directory.CreateDirectory(leEditorDir);
        Directory.CreateDirectory(bakDir);
        File.WriteAllText(Path.Combine(gitDir, "config"), "git-config");
        File.WriteAllText(Path.Combine(leEditorDir, "state.json"), "{}");
        File.WriteAllText(Path.Combine(bakDir, "backup.txt"), "bak");

        CreateDirectoryLink(Path.Combine(wsDir, "link_outside"), outsideDir);
        CreateDirectoryLink(Path.Combine(wsDir, "link_git"), gitDir);
        CreateDirectoryLink(Path.Combine(wsDir, "link_le_editor"), leEditorDir);
        CreateDirectoryLink(Path.Combine(wsDir, "link_bak"), bakDir);

        using var ws = new EditorWorkspace(wsDir, allowWrites: true);

        foreach (string path in new[]
        {
            "link_outside/secret.txt",
            "link_git/config",
            "link_le_editor/state.json",
            "link_bak/backup.txt",
        })
        {
            EditorException ex = Assert.Throws<EditorException>(() => ws.ResolveWorkspaceFullPath(path));
            Assert.Equal(EditorErrorCodes.PathOutsideWorkspace, ex.ErrorCode);
        }
    }

    // 4. ValidateCliPath control-char rejection

    [Theory]
    [InlineData("mesh\0.glb")]
    [InlineData("mesh\r.glb")]
    [InlineData("mesh\n.glb")]
    [InlineData("-injected.glb")]
    public void ExternalToolRegistry_BuildBlenderGlbArgs_RejectsControlCharsAndOptionInjection(string badGlbPath)
    {
        Assert.Throws<ArgumentException>(() => ExternalToolRegistry.BuildBlenderGlbArgs(badGlbPath));
        Assert.Throws<ArgumentException>(() => ExternalToolRegistry.BuildBlenderGlbArgs("valid.glb", pythonScriptPath: badGlbPath));
    }

    // 5. DataTableService SQL safety & dryRun isolation

    [Fact]
    public void DataTableService_SqlSafetyAndDryRunIsolation()
    {
        string dbPath = Path.Combine(_tempDir, "world.db");
        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE areas (id TEXT PRIMARY KEY, level INTEGER); INSERT INTO areas VALUES ('act1_town', 1);";
            cmd.ExecuteNonQuery();
        }

        byte[] dbBytesBefore = File.ReadAllBytes(dbPath);

        // Read-only workspace: dryRun must still work against an isolated temp copy without touching workspace DB.
        using var roWs = new EditorWorkspace(_tempDir, allowWrites: false);
        using var roSvc = new AssetService(roWs);

        // String literal containing dangerous keyword is allowed in SELECT.
        SqliteQueryResult literalQuery = roSvc.Data.QuerySqlite("world.db", "SELECT 'DROP TABLE areas' AS label");
        Assert.Single(literalQuery.Rows);
        Assert.Equal("DROP TABLE areas", literalQuery.Rows[0][0]);

        // Comment-obfuscated mutations and PRAGMA are rejected in QuerySqlite.
        foreach (string unsafeQuery in new[]
        {
            "SELECT 1; -- '\nDELETE FROM areas",
            "/* comment */ UPDATE areas SET level = 99",
            "PRAGMA table_info(areas)",
            "ATTACH DATABASE 'other.db' AS x",
        })
        {
            EditorException ex = Assert.Throws<EditorException>(() => roSvc.Data.QuerySqlite("world.db", unsafeQuery));
            Assert.Equal(EditorErrorCodes.SqlUnsafe, ex.ErrorCode);
        }

        // StageSqlite dryRun succeeds even on read-only workspace and does not touch disk bytes.
        AssetOperationResult<SqliteStageResult> dryRes = roSvc.Data.StageSqlite(
            "world.db",
            "INSERT INTO areas VALUES ('act1_coast', 2);",
            dryRun: true);
        Assert.True(dryRes.Ok);
        Assert.True(dryRes.DryRun);
        Assert.Equal(1, dryRes.Data!.RowsAffected);
        Assert.Equal(dbBytesBefore, File.ReadAllBytes(dbPath));
        Assert.Single(roSvc.Data.QuerySqlite("world.db", "SELECT id FROM areas").Rows);

        // StageSqlite denylist rejects transaction control and dangerous statements.
        foreach (string forbiddenStageSql in new[]
        {
            "BEGIN; INSERT INTO areas VALUES ('x', 1); COMMIT;",
            "ROLLBACK;",
            "DROP TABLE areas;",
            "PRAGMA journal_mode = WAL;",
            "VACUUM;",
            "ATTACH DATABASE 'x.db' AS x;",
        })
        {
            AssetOperationResult<SqliteStageResult> denied = roSvc.Data.StageSqlite("world.db", forbiddenStageSql, dryRun: true);
            Assert.False(denied.Ok);
            Assert.Equal(EditorErrorCodes.SqlUnsafe, denied.ErrorCode);
        }
    }

    // 6. LiveBridgeClient mid-body IO error handling

    [Fact]
    public async Task LiveBridgeClient_MidBodyIOException_ReturnsStructuredDisconnectedError()
    {
        var handler = new FaultingBodyHttpHandler(HttpStatusCode.OK);
        using var http = new HttpClient(handler);
        using var client = new LiveBridgeClient(
            new LiveEndpointConfig(new Uri("http://127.0.0.1:59999/"), "tok"),
            serverEndpoint: null,
            httpClient: http);

        EditorException ex = await Assert.ThrowsAsync<EditorException>(() => client.GetClientJsonAsync("/health"));
        Assert.Equal(LiveErrorCodes.LiveDisconnected, ex.ErrorCode);
        Assert.IsType<IOException>(ex.InnerException);
    }

    [Fact]
    public async Task LiveBridgeClient_SseErrorBodyMidBodyIOException_ReturnsStructuredDisconnectedError()
    {
        var handler = new FaultingBodyHttpHandler(HttpStatusCode.InternalServerError);
        using var http = new HttpClient(handler);
        using var client = new LiveBridgeClient(
            new LiveEndpointConfig(new Uri("http://127.0.0.1:59999/"), "tok"),
            serverEndpoint: null,
            httpClient: http);

        EditorException ex = await Assert.ThrowsAsync<EditorException>(() => client.TailClientSseAsync("/events/stream", limit: 5, timeoutMs: 1000));
        Assert.Equal(LiveErrorCodes.LiveDisconnected, ex.ErrorCode);
        Assert.IsType<IOException>(ex.InnerException);
    }

    private static void CreateDirectoryLink(string linkPath, string targetPath)
    {
        if (OperatingSystem.IsWindows())
        {
            // NTFS directory junction does not require elevation/Developer Mode on Windows.
            var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start cmd.exe.");
            proc.WaitForExit(5000);
            Assert.Equal(0, proc.ExitCode);
        }
        else
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
        }
    }

    private sealed class NonPeekableTextReader(string text) : TextReader
    {
        private int _pos;

        public override int Peek() => -1;

        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_pos >= text.Length || buffer.Length == 0)
            {
                return ValueTask.FromResult(0);
            }

            int count = Math.Min(buffer.Length, text.Length - _pos);
            text.AsSpan(_pos, count).CopyTo(buffer.Span);
            _pos += count;
            return ValueTask.FromResult(count);
        }
    }

    private sealed class BlockingNoPeekTextReader : TextReader
    {
        public bool PeekCalled { get; private set; }

        public override int Peek()
        {
            PeekCalled = true;
            throw new InvalidOperationException("Peek must not be called.");
        }

        public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }

    private sealed class FaultingBodyHttpHandler(HttpStatusCode statusCode) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = new HttpResponseMessage(statusCode)
            {
                Content = new StreamContent(new FaultingReadStream()),
            };
            return Task.FromResult(resp);
        }
    }

    private sealed class FaultingReadStream : Stream
    {
        private bool _sentFirstChunk;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("Simulated mid-body disconnect.");
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sentFirstChunk)
            {
                _sentFirstChunk = true;
                byte[] partial = Encoding.UTF8.GetBytes("{\"partial\":");
                int n = Math.Min(buffer.Length, partial.Length);
                partial.AsSpan(0, n).CopyTo(buffer.Span);
                return ValueTask.FromResult(n);
            }

            return ValueTask.FromException<int>(new IOException("Simulated mid-body disconnect."));
        }
    }
}
