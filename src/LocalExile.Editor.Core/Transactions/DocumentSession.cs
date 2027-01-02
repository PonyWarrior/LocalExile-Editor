using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;

namespace LocalExile.Editor.Core.Transactions;

public sealed record FileChangeRecord(
    string VirtualPath,
    byte[]? BeforeBytes,
    byte[]? AfterBytes,
    bool ExistedBefore);

public sealed record TransactionRecord(
    string Id,
    string Description,
    DateTimeOffset TimestampUtc,
    IReadOnlyList<FileChangeRecord> Changes,
    SemanticDiff Diff);

public sealed record TransactionSummary(
    string Id,
    string Description,
    DateTimeOffset TimestampUtc,
    IReadOnlyList<string> MutatedPaths,
    string DiffSummary);

/// <summary>In-memory undo/redo transaction log shared by MCP, CLI, and future GUI views.</summary>
public sealed class TransactionLog
{
    public const int DefaultMaxHistoryCount = 100;
    public const long DefaultMaxHistoryBytes = 64L * 1024 * 1024;

    private readonly LinkedList<TransactionRecord> _undoStack = new();
    private readonly LinkedList<TransactionRecord> _redoStack = new();
    private readonly object _gate = new();
    private readonly int _maxHistoryCount;
    private readonly long _maxHistoryBytes;
    private long _undoBytes;
    private int _sequence;

    internal SemaphoreSlim MutationSemaphore { get; } = new(1, 1);

    public TransactionLog(int maxHistoryCount = DefaultMaxHistoryCount, long maxHistoryBytes = DefaultMaxHistoryBytes)
    {
        _maxHistoryCount = Math.Max(1, maxHistoryCount);
        _maxHistoryBytes = Math.Max(1024, maxHistoryBytes);
    }

    public int UndoCount { get { lock (_gate) return _undoStack.Count; } }
    public int RedoCount { get { lock (_gate) return _redoStack.Count; } }

    /// <summary>
    /// Collapses the most recent transactions pushed after <paramref name="startUndoCount"/> into a single
    /// atomic undoable transaction preserving the earliest before-bytes and latest after-bytes per file.
    /// </summary>
    public TransactionRecord? SquashSince(int startUndoCount, string description, SemanticDiff diff)
        => SquashSince(startUndoCount, description, diff, out _);

    public TransactionRecord? SquashSince(int startUndoCount, string description, SemanticDiff diff, out IReadOnlyList<string> squashedIds)
    {
        lock (_gate)
        {
            int toSquash = _undoStack.Count - startUndoCount;
            if (toSquash <= 0)
            {
                squashedIds = [];
                return null;
            }

            var popped = new List<TransactionRecord>(toSquash);
            for (int i = 0; i < toSquash; i++)
            {
                TransactionRecord r = _undoStack.Last!.Value;
                _undoStack.RemoveLast();
                _undoBytes = Math.Max(0, _undoBytes - EstimateRecordBytes(r));
                popped.Add(r);
            }

            // Oldest first so ExistedBefore/BeforeBytes come from the earliest touch
            // and AfterBytes come from the latest touch of each virtual path.
            popped.Reverse();
            squashedIds = popped.Select(static r => r.Id).ToList();
            var mergedByPath = new Dictionary<string, FileChangeRecord>(StringComparer.OrdinalIgnoreCase);
            var orderedPaths = new List<string>();
            foreach (TransactionRecord rec in popped)
            {
                foreach (FileChangeRecord ch in rec.Changes)
                {
                    if (mergedByPath.TryGetValue(ch.VirtualPath, out FileChangeRecord? existing))
                    {
                        mergedByPath[ch.VirtualPath] = existing with { AfterBytes = ch.AfterBytes };
                    }
                    else
                    {
                        mergedByPath[ch.VirtualPath] = ch;
                        orderedPaths.Add(ch.VirtualPath);
                    }
                }
            }

            var mergedChanges = orderedPaths.Select(p => mergedByPath[p]).ToList();
            var atomic = new TransactionRecord(
                popped[^1].Id,
                description,
                DateTimeOffset.UtcNow,
                mergedChanges,
                diff);
            _undoStack.AddLast(atomic);
            _undoBytes += EstimateRecordBytes(atomic);
            TrimUndoHistoryLocked();
            return atomic;
        }
    }

    /// <summary>Reverts all transactions pushed after <paramref name="startUndoCount"/> and clears them from redo history.</summary>
    public void RollbackSince(EditorWorkspace workspace, int startUndoCount)
    {
        while (UndoCount > startUndoCount)
        {
            Undo(workspace);
        }

        lock (_gate)
        {
            _redoStack.Clear();
        }
    }

    public string NextId()
    {
        lock (_gate)
        {
            _sequence++;
            return $"tx_{_sequence:D6}";
        }
    }

    public void Push(TransactionRecord record)
    {
        lock (_gate)
        {
            _undoStack.AddLast(record);
            _undoBytes += EstimateRecordBytes(record);
            _redoStack.Clear();
            TrimUndoHistoryLocked();
        }
    }

    public TransactionRecord Undo(EditorWorkspace workspace)
    {
        workspace.EnsureWritesAllowed();
        MutationSemaphore.Wait();
        try
        {
            TransactionRecord record;
            lock (_gate)
            {
                if (_undoStack.Last is null)
                {
                    throw new EditorException(EditorErrorCodes.NotFound, "Nothing to undo.");
                }

                record = _undoStack.Last.Value;
            }

            // Apply inverse in reverse order; roll back already-applied changes on failure.
            var applied = new List<FileChangeRecord>(record.Changes.Count);
            try
            {
                for (int i = record.Changes.Count - 1; i >= 0; i--)
                {
                    FileChangeRecord change = record.Changes[i];
                    if (change.ExistedBefore && change.BeforeBytes is not null)
                    {
                        workspace.WriteAtomic(change.VirtualPath, change.BeforeBytes);
                    }
                    else
                    {
                        workspace.DeleteAtomic(change.VirtualPath);
                    }

                    applied.Add(change);
                }
            }
            catch
            {
                for (int i = applied.Count - 1; i >= 0; i--)
                {
                    FileChangeRecord reverted = applied[i];
                    try
                    {
                        if (reverted.AfterBytes is not null)
                        {
                            workspace.WriteAtomic(reverted.VirtualPath, reverted.AfterBytes);
                        }
                        else
                        {
                            workspace.DeleteAtomic(reverted.VirtualPath);
                        }
                    }
                    catch
                    {
                        // Best-effort rollback; preserve original exception.
                    }
                }

                throw;
            }

            lock (_gate)
            {
                LinkedListNode<TransactionRecord>? node = _undoStack.FindLast(record);
                if (node is not null)
                {
                    _undoStack.Remove(node);
                    _undoBytes = Math.Max(0, _undoBytes - EstimateRecordBytes(record));
                    _redoStack.AddLast(record);
                }
            }

            return record;
        }
        finally
        {
            MutationSemaphore.Release();
        }
    }

    public TransactionRecord Redo(EditorWorkspace workspace)
    {
        workspace.EnsureWritesAllowed();
        MutationSemaphore.Wait();
        try
        {
            TransactionRecord record;
            lock (_gate)
            {
                if (_redoStack.Last is null)
                {
                    throw new EditorException(EditorErrorCodes.NotFound, "Nothing to redo.");
                }

                record = _redoStack.Last.Value;
            }

            var applied = new List<FileChangeRecord>(record.Changes.Count);
            try
            {
                foreach (FileChangeRecord change in record.Changes)
                {
                    if (change.AfterBytes is not null)
                    {
                        workspace.WriteAtomic(change.VirtualPath, change.AfterBytes);
                    }
                    else
                    {
                        workspace.DeleteAtomic(change.VirtualPath);
                    }

                    applied.Add(change);
                }
            }
            catch
            {
                for (int i = applied.Count - 1; i >= 0; i--)
                {
                    FileChangeRecord redone = applied[i];
                    try
                    {
                        if (redone.ExistedBefore && redone.BeforeBytes is not null)
                        {
                            workspace.WriteAtomic(redone.VirtualPath, redone.BeforeBytes);
                        }
                        else
                        {
                            workspace.DeleteAtomic(redone.VirtualPath);
                        }
                    }
                    catch
                    {
                        // Best-effort rollback; preserve original exception.
                    }
                }

                throw;
            }

            lock (_gate)
            {
                LinkedListNode<TransactionRecord>? node = _redoStack.FindLast(record);
                if (node is not null)
                {
                    _redoStack.Remove(node);
                    _undoStack.AddLast(record);
                    _undoBytes += EstimateRecordBytes(record);
                    TrimUndoHistoryLocked();
                }
            }

            return record;
        }
        finally
        {
            MutationSemaphore.Release();
        }
    }

    public IReadOnlyList<TransactionSummary> GetHistory()
    {
        lock (_gate)
        {
            var result = new List<TransactionSummary>(_undoStack.Count);
            for (LinkedListNode<TransactionRecord>? n = _undoStack.Last; n is not null; n = n.Previous)
            {
                TransactionRecord r = n.Value;
                result.Add(new TransactionSummary(
                    r.Id,
                    r.Description,
                    r.TimestampUtc,
                    r.Changes.Select(static c => c.VirtualPath).ToList(),
                    r.Diff.Summary));
            }

            return result;
        }
    }

    private void TrimUndoHistoryLocked()
    {
        while (_undoStack.Count > 1 && (_undoStack.Count > _maxHistoryCount || _undoBytes > _maxHistoryBytes))
        {
            TransactionRecord oldest = _undoStack.First!.Value;
            _undoStack.RemoveFirst();
            _undoBytes = Math.Max(0, _undoBytes - EstimateRecordBytes(oldest));
        }
    }

    private static long EstimateRecordBytes(TransactionRecord record)
    {
        long total = 0;
        foreach (FileChangeRecord c in record.Changes)
        {
            total += c.BeforeBytes?.LongLength ?? 0;
            total += c.AfterBytes?.LongLength ?? 0;
        }

        return total;
    }
}

/// <summary>Coordinates workspace mutations with validation gating, dry-run support, atomic writes, and undo/redo.</summary>
public sealed class DocumentSession : IDisposable
{
    public EditorWorkspace Workspace { get; }
    public TransactionLog Transactions { get; } = new();
    public WorkspaceTransactionLog WorkspaceLog { get; }
    public RevisionHistoryService Revisions { get; }

    public DocumentSession(EditorWorkspace workspace)
        : this(workspace, revisions: null)
    {
    }

    public DocumentSession(EditorWorkspace workspace, RevisionHistoryService? revisions)
    {
        Workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        Revisions = revisions ?? new RevisionHistoryService(Workspace);
        WorkspaceLog = new WorkspaceTransactionLog(Workspace, Transactions, Revisions);
    }

    public AssetOperationResult<T> CommitSingleFile<T>(
        string virtualPath,
        byte[] newBytes,
        string description,
        SemanticDiff diff,
        IReadOnlyList<EditorDiagnostic> diagnostics,
        T data,
        bool dryRun)
    {
        string canonical = Workspace.NormalizeVirtualPath(virtualPath);
        if (diagnostics.Any(static d => d.Severity == "error"))
        {
            return AssetOperationResult<T>.Failure(
                EditorErrorCodes.ValidationFailed,
                $"Validation failed for '{canonical}' with {diagnostics.Count(static d => d.Severity == "error")} error(s).",
                diagnostics,
                dryRun: dryRun,
                diff: diff);
        }

        IReadOnlyList<EditorDiagnostic> roundTripErrors = CodecRoundTripGate.Verify(canonical, newBytes);
        if (roundTripErrors.Count > 0)
        {
            var merged = new List<EditorDiagnostic>(diagnostics.Count + roundTripErrors.Count);
            merged.AddRange(diagnostics);
            merged.AddRange(roundTripErrors);
            return AssetOperationResult<T>.Failure(
                EditorErrorCodes.ValidationFailed,
                $"Round-trip serialization gate failed for '{canonical}': {roundTripErrors[0].Message}",
                merged,
                dryRun: dryRun,
                diff: diff);
        }

        if (dryRun)
        {
            return AssetOperationResult<T>.Success(
                data,
                transactionId: null,
                dryRun: true,
                mutated: [canonical],
                diff: diff,
                diagnostics: diagnostics);
        }

        Workspace.EnsureWritesAllowed();
        string txId;
        Transactions.MutationSemaphore.Wait();
        try
        {
            bool existedInWorkspace = Workspace.WorkspaceFileExists(canonical);
            byte[]? beforeBytes = existedInWorkspace ? File.ReadAllBytes(Workspace.ResolveWorkspaceFullPath(canonical)) : null;

            Workspace.WriteAtomic(canonical, newBytes);
            Revisions.RecordAutomaticSave(canonical, beforeBytes, newBytes, description);
            txId = Transactions.NextId();
            var record = new TransactionRecord(
                txId,
                description,
                DateTimeOffset.UtcNow,
                [new FileChangeRecord(canonical, beforeBytes, newBytes, existedInWorkspace)],
                diff);
            Transactions.Push(record);
            Revisions.RecordTransactionMetadata(new TransactionSummary(
                record.Id,
                record.Description,
                record.TimestampUtc,
                [canonical],
                diff.Summary));
        }
        finally
        {
            Transactions.MutationSemaphore.Release();
        }

        return AssetOperationResult<T>.Success(
            data,
            transactionId: txId,
            dryRun: false,
            mutated: [canonical],
            diff: diff,
            diagnostics: diagnostics);
    }

    public TransactionRecord? SquashSince(int startUndoCount, string description, SemanticDiff diff)
    {
        TransactionRecord? atomic = Transactions.SquashSince(startUndoCount, description, diff, out IReadOnlyList<string> squashedIds);
        if (atomic is not null)
        {
            Revisions.ReplaceTransactionMetadata(
                squashedIds,
                new TransactionSummary(
                    atomic.Id,
                    atomic.Description,
                    atomic.TimestampUtc,
                    atomic.Changes.Select(static c => c.VirtualPath).ToList(),
                    atomic.Diff.Summary));
        }

        return atomic;
    }

    public void Dispose()
    {
        Workspace.Dispose();
    }
}
