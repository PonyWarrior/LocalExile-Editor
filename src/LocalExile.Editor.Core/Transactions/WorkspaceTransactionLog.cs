using System.Text;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Diff;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;

namespace LocalExile.Editor.Core.Transactions;

public sealed record StagedFileEdit(
    string VirtualPath,
    byte[] NewBytes,
    string Description,
    DateTimeOffset StagedAtUtc);

public sealed record UnifiedFileDiff(
    string VirtualPath,
    string Status,
    bool IsBinary,
    string Summary,
    string UnifiedDiff);

public sealed record WorkspaceDiffResult(
    int StagedCount,
    int UndoCount,
    int RedoCount,
    IReadOnlyList<UnifiedFileDiff> Files,
    string UnifiedDiff);

public sealed record WorkspaceCommitResult(
    string? TransactionId,
    string Description,
    IReadOnlyList<string> CommittedPaths,
    int UndoCount,
    int RedoCount);

public sealed record WorkspaceTransactionStatus(
    bool AllowWrites,
    int StagedCount,
    IReadOnlyList<string> StagedPaths,
    int UndoCount,
    int RedoCount,
    bool CanUndo,
    bool CanRedo,
    bool HasStagedChanges,
    IReadOnlyList<TransactionSummary> History);

/// <summary>
/// In-memory staging buffer, unified diff preview, and undo/redo transaction manager
/// for the active <see cref="EditorWorkspace"/>.
/// </summary>
public sealed class WorkspaceTransactionLog
{
    private readonly EditorWorkspace _workspace;
    private readonly TransactionLog _transactions;
    private readonly RevisionHistoryService? _revisions;
    private readonly Dictionary<string, StagedFileEdit> _staged = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public WorkspaceTransactionLog(EditorWorkspace workspace, TransactionLog? transactions = null)
        : this(workspace, transactions, revisions: null)
    {
    }

    public WorkspaceTransactionLog(
        EditorWorkspace workspace,
        TransactionLog? transactions,
        RevisionHistoryService? revisions)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _transactions = transactions ?? new TransactionLog();
        _revisions = revisions;
    }

    public int StagedCount { get { lock (_gate) return _staged.Count; } }
    public int UndoCount => _transactions.UndoCount;
    public int RedoCount => _transactions.RedoCount;
    public bool HasStagedChanges => StagedCount > 0;
    public bool CanUndo => UndoCount > 0;
    public bool CanRedo => RedoCount > 0;

    public IReadOnlyList<string> GetStagedPaths()
    {
        lock (_gate)
        {
            return _staged.Keys.OrderBy(static k => k, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    public IReadOnlyList<TransactionSummary> GetHistory()
    {
        IReadOnlyList<TransactionSummary> live = _transactions.GetHistory();
        if (_revisions is null)
        {
            return live;
        }

        IReadOnlyList<TransactionSummary> persisted = _revisions.ListPersistedTransactions();
        if (persisted.Count == 0)
        {
            return live;
        }

        var merged = new List<TransactionSummary>(live.Count + persisted.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (TransactionSummary item in live)
        {
            merged.Add(item);
            seen.Add(item.Id);
        }

        foreach (TransactionSummary item in persisted)
        {
            if (seen.Add(item.Id))
            {
                merged.Add(item);
            }
        }

        return merged;
    }

    public WorkspaceTransactionStatus GetStatus()
    {
        _transactions.MutationSemaphore.Wait();
        try
        {
            IReadOnlyList<string> stagedPaths = GetStagedPaths();
            int undoCount = UndoCount;
            int redoCount = RedoCount;
            IReadOnlyList<TransactionSummary> history = GetHistory();
            return new WorkspaceTransactionStatus(
                AllowWrites: _workspace.AllowWrites,
                StagedCount: stagedPaths.Count,
                StagedPaths: stagedPaths,
                UndoCount: undoCount,
                RedoCount: redoCount,
                CanUndo: undoCount > 0,
                CanRedo: redoCount > 0,
                HasStagedChanges: stagedPaths.Count > 0,
                History: history);
        }
        finally
        {
            _transactions.MutationSemaphore.Release();
        }
    }

    public void StageEdit(string virtualPath, byte[] newBytes, string description = "staged_edit")
    {
        _workspace.EnsureWritesAllowed();
        ArgumentNullException.ThrowIfNull(newBytes);
        string canonical = _workspace.NormalizeVirtualPath(virtualPath);
        byte[] copy = new byte[newBytes.Length];
        Buffer.BlockCopy(newBytes, 0, copy, 0, newBytes.Length);

        lock (_gate)
        {
            _staged[canonical] = new StagedFileEdit(canonical, copy, description, DateTimeOffset.UtcNow);
        }
    }

    public void StageTextEdit(string virtualPath, string newText, string description = "staged_edit")
    {
        _workspace.EnsureWritesAllowed();
        ArgumentNullException.ThrowIfNull(newText);
        string canonical = _workspace.NormalizeVirtualPath(virtualPath);
        byte[] bytes = AssetTextEncoding.EncodeForPath(canonical, newText);
        StageEdit(canonical, bytes, description);
    }

    /// <summary>Computes a unified diff preview for all currently staged (uncommitted) edits.</summary>
    public WorkspaceDiffResult GetPendingDiff(string? virtualPath = null)
    {
        List<StagedFileEdit> snapshot;
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(virtualPath))
            {
                string canonical = _workspace.NormalizeVirtualPath(virtualPath);
                snapshot = _staged.TryGetValue(canonical, out StagedFileEdit? single) ? [single] : [];
            }
            else
            {
                snapshot = _staged.Values.OrderBy(static s => s.VirtualPath, StringComparer.OrdinalIgnoreCase).ToList();
            }
        }

        var files = new List<UnifiedFileDiff>(snapshot.Count);
        var combined = new StringBuilder();

        foreach (StagedFileEdit edit in snapshot)
        {
            byte[]? beforeBytes = _workspace.TryReadBytes(edit.VirtualPath, out byte[] existing, out _) ? existing : null;
            UnifiedFileDiff fileDiff = BuildFileDiff(edit.VirtualPath, beforeBytes, edit.NewBytes);
            files.Add(fileDiff);
            if (!string.IsNullOrEmpty(fileDiff.UnifiedDiff))
            {
                if (combined.Length > 0)
                {
                    combined.Append('\n');
                }

                combined.Append(fileDiff.UnifiedDiff);
            }
        }

        return new WorkspaceDiffResult(
            StagedCount,
            UndoCount,
            RedoCount,
            files,
            combined.ToString());
    }

    /// <summary>
    /// Computes unified diff for staged edits if any exist; otherwise summarizes committed
    /// session changes (workspace current bytes vs. pre-session baseline) or optional single file diff.
    /// </summary>
    public WorkspaceDiffResult GetWorkspaceDiff(string? virtualPath = null)
    {
        if (HasStagedChanges)
        {
            return GetPendingDiff(virtualPath);
        }

        if (!string.IsNullOrWhiteSpace(virtualPath))
        {
            string canonical = _workspace.NormalizeVirtualPath(virtualPath);
            byte[]? stockBytes = _workspace.TryReadStockBytes(canonical, out byte[] s) ? s : null;
            byte[]? wsBytes = _workspace.WorkspaceFileExists(canonical)
                ? File.ReadAllBytes(_workspace.ResolveWorkspaceFullPath(canonical))
                : null;
            UnifiedFileDiff single = BuildFileDiff(canonical, stockBytes, wsBytes);
            return new WorkspaceDiffResult(0, UndoCount, RedoCount, [single], single.UnifiedDiff);
        }

        // Summarize all paths touched in committed session transactions against their stock/initial state.
        IReadOnlyList<TransactionSummary> history = _transactions.GetHistory();
        var touched = history
            .SelectMany(static h => h.MutatedPaths)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var files = new List<UnifiedFileDiff>(touched.Count);
        var combined = new StringBuilder();
        foreach (string path in touched)
        {
            byte[]? stockBytes = _workspace.TryReadStockBytes(path, out byte[] s) ? s : null;
            byte[]? wsBytes = _workspace.WorkspaceFileExists(path)
                ? File.ReadAllBytes(_workspace.ResolveWorkspaceFullPath(path))
                : null;
            UnifiedFileDiff fileDiff = BuildFileDiff(path, stockBytes, wsBytes);
            files.Add(fileDiff);
            if (!string.IsNullOrEmpty(fileDiff.UnifiedDiff))
            {
                if (combined.Length > 0)
                {
                    combined.Append('\n');
                }

                combined.Append(fileDiff.UnifiedDiff);
            }
        }

        return new WorkspaceDiffResult(0, UndoCount, RedoCount, files, combined.ToString());
    }

    /// <summary>Atomically commits all staged edits to the workspace and pushes a single undoable transaction.</summary>
    public WorkspaceCommitResult CommitAll(string? description = null)
    {
        _workspace.EnsureWritesAllowed();

        _transactions.MutationSemaphore.Wait();
        try
        {
            List<StagedFileEdit> stagedList;
            lock (_gate)
            {
                if (_staged.Count == 0)
                {
                    return new WorkspaceCommitResult(null, "No staged changes.", [], UndoCount, RedoCount);
                }

                stagedList = _staged.Values.OrderBy(static s => s.VirtualPath, StringComparer.OrdinalIgnoreCase).ToList();
            }

            var changes = new List<FileChangeRecord>(stagedList.Count);
            var diffEntries = new List<SemanticDiffEntry>();

            foreach (StagedFileEdit edit in stagedList)
            {
                IReadOnlyList<EditorDiagnostic> rtErrors = CodecRoundTripGate.Verify(edit.VirtualPath, edit.NewBytes);
                if (rtErrors.Count > 0)
                {
                    throw new EditorException(
                        EditorErrorCodes.ValidationFailed,
                        $"Round-trip serialization gate failed for staged file '{edit.VirtualPath}': {rtErrors[0].Message}",
                        rtErrors);
                }
            }

            try
            {
                foreach (StagedFileEdit edit in stagedList)
                {
                    bool existed = _workspace.WorkspaceFileExists(edit.VirtualPath);
                    byte[]? beforeBytes = existed ? File.ReadAllBytes(_workspace.ResolveWorkspaceFullPath(edit.VirtualPath)) : null;

                    _workspace.WriteAtomic(edit.VirtualPath, edit.NewBytes);
                    changes.Add(new FileChangeRecord(edit.VirtualPath, beforeBytes, edit.NewBytes, existed));

                    string kind = existed ? "modified" : "added";
                    diffEntries.Add(new SemanticDiffEntry(
                        kind,
                        edit.VirtualPath,
                        beforeBytes is null ? null : $"{beforeBytes.Length} bytes",
                        $"{edit.NewBytes.Length} bytes"));
                }
            }
            catch
            {
                // Roll back already-written files in reverse order so a mid-batch failure leaves disk clean.
                for (int i = changes.Count - 1; i >= 0; i--)
                {
                    FileChangeRecord applied = changes[i];
                    try
                    {
                        if (applied.ExistedBefore && applied.BeforeBytes is not null)
                        {
                            _workspace.WriteAtomic(applied.VirtualPath, applied.BeforeBytes);
                        }
                        else
                        {
                            _workspace.DeleteAtomic(applied.VirtualPath);
                        }
                    }
                    catch
                    {
                        // Best-effort rollback; preserve original exception.
                    }
                }

                throw;
            }

            string txId = _transactions.NextId();
            string desc = string.IsNullOrWhiteSpace(description)
                ? (stagedList.Count == 1 ? stagedList[0].Description : $"commit:{stagedList.Count} files")
                : description;

            if (_revisions is not null)
            {
                foreach (FileChangeRecord change in changes)
                {
                    if (change.AfterBytes is not null)
                    {
                        _revisions.RecordAutomaticSave(change.VirtualPath, change.BeforeBytes, change.AfterBytes, desc);
                    }
                }
            }

            var diff = new SemanticDiff($"Committed {stagedList.Count} file(s).", diffEntries);
            var record = new TransactionRecord(txId, desc, DateTimeOffset.UtcNow, changes, diff);
            _transactions.Push(record);
            _revisions?.RecordTransactionMetadata(new TransactionSummary(
                record.Id,
                record.Description,
                record.TimestampUtc,
                stagedList.Select(static s => s.VirtualPath).ToList(),
                diff.Summary));

            lock (_gate)
            {
                // Remove only the exact staged edits that were committed; preserve concurrent StageEdit calls.
                foreach (StagedFileEdit committed in stagedList)
                {
                    if (_staged.TryGetValue(committed.VirtualPath, out StagedFileEdit? current)
                        && ReferenceEquals(current, committed))
                    {
                        _staged.Remove(committed.VirtualPath);
                    }
                }
            }

            return new WorkspaceCommitResult(
                txId,
                desc,
                stagedList.Select(static s => s.VirtualPath).ToList(),
                UndoCount,
                RedoCount);
        }
        finally
        {
            _transactions.MutationSemaphore.Release();
        }
    }

    /// <summary>Discards all uncommitted staged edits without touching files on disk.</summary>
    public IReadOnlyList<string> DiscardAll()
    {
        _workspace.EnsureWritesAllowed();

        _transactions.MutationSemaphore.Wait();
        try
        {
            lock (_gate)
            {
                var paths = _staged.Keys.OrderBy(static k => k, StringComparer.OrdinalIgnoreCase).ToList();
                _staged.Clear();
                return paths;
            }
        }
        finally
        {
            _transactions.MutationSemaphore.Release();
        }
    }

    public TransactionRecord Undo() => _transactions.Undo(_workspace);

    public TransactionRecord Redo() => _transactions.Redo(_workspace);

    public static UnifiedFileDiff BuildFileDiff(string virtualPath, byte[]? beforeBytes, byte[]? afterBytes)
    {
        bool isBinary = IsBinaryExtension(Path.GetExtension(virtualPath));
        string status = beforeBytes is null && afterBytes is not null
            ? "added"
            : beforeBytes is not null && afterBytes is null
                ? "deleted"
                : (beforeBytes is not null && afterBytes is not null && beforeBytes.AsSpan().SequenceEqual(afterBytes))
                    ? "unchanged"
                    : "modified";

        if (isBinary)
        {
            SemanticDiff binDiff = SemanticDiffEngine.ComputeBinaryDiff(virtualPath, beforeBytes, afterBytes);
            string text = status == "unchanged"
                ? string.Empty
                : $"--- a/{virtualPath}\n+++ b/{virtualPath}\nBinary files differ ({beforeBytes?.Length ?? 0} -> {afterBytes?.Length ?? 0} bytes)";
            return new UnifiedFileDiff(virtualPath, status, IsBinary: true, binDiff.Summary, text);
        }

        string? beforeText = beforeBytes is not null ? AssetTextEncoding.NormalizeToLf(AssetTextEncoding.Decode(beforeBytes)) : null;
        string? afterText = afterBytes is not null ? AssetTextEncoding.NormalizeToLf(AssetTextEncoding.Decode(afterBytes)) : null;
        SemanticDiff semDiff = SemanticDiffEngine.ComputeTextDiff(virtualPath, beforeText, afterText);
        string unified = BuildUnifiedTextDiff(virtualPath, beforeText, afterText);
        return new UnifiedFileDiff(virtualPath, status, IsBinary: false, semDiff.Summary, unified);
    }

    public static string BuildUnifiedTextDiff(string virtualPath, string? beforeText, string? afterText)
    {
        if (string.Equals(beforeText, afterText, StringComparison.Ordinal))
        {
            return string.Empty;
        }

        string[] beforeLines = string.IsNullOrEmpty(beforeText)
            ? []
            : beforeText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        string[] afterLines = string.IsNullOrEmpty(afterText)
            ? []
            : afterText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

        var sb = new StringBuilder();
        sb.Append("--- ").Append(beforeText is null ? "/dev/null" : $"a/{virtualPath}").Append('\n');
        sb.Append("+++ ").Append(afterText is null ? "/dev/null" : $"b/{virtualPath}").Append('\n');
        sb.Append($"@@ -1,{beforeLines.Length} +1,{afterLines.Length} @@\n");

        int max = Math.Max(beforeLines.Length, afterLines.Length);
        for (int i = 0; i < max; i++)
        {
            string? b = i < beforeLines.Length ? beforeLines[i] : null;
            string? a = i < afterLines.Length ? afterLines[i] : null;
            if (string.Equals(b, a, StringComparison.Ordinal))
            {
                sb.Append(' ').Append(b).Append('\n');
            }
            else
            {
                if (b is not null)
                {
                    sb.Append('-').Append(b).Append('\n');
                }

                if (a is not null)
                {
                    sb.Append('+').Append(a).Append('\n');
                }
            }
        }

        return sb.ToString().TrimEnd('\n');
    }

    private static bool IsBinaryExtension(string ext)
        => ext.Equals(".psg", StringComparison.OrdinalIgnoreCase)
           || ext.Equals(".datc64", StringComparison.OrdinalIgnoreCase)
           || ext.Equals(".datcl64", StringComparison.OrdinalIgnoreCase)
           || ext.Equals(".dds", StringComparison.OrdinalIgnoreCase)
           || ext.Equals(".smd", StringComparison.OrdinalIgnoreCase)
           || ext.Equals(".fmt", StringComparison.OrdinalIgnoreCase)
           || ext.Equals(".ast", StringComparison.OrdinalIgnoreCase)
           || ext.Equals(".tgm", StringComparison.OrdinalIgnoreCase)
           || ext.Equals(".ogg", StringComparison.OrdinalIgnoreCase)
           || ext.Equals(".bank", StringComparison.OrdinalIgnoreCase)
           || ext.Equals(".bk2", StringComparison.OrdinalIgnoreCase)
           || ext.Equals(".db", StringComparison.OrdinalIgnoreCase);
}
