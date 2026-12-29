using LocalExile.Editor.Core.Diagnostics;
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
    private readonly Stack<TransactionRecord> _undoStack = new();
    private readonly Stack<TransactionRecord> _redoStack = new();
    private readonly object _gate = new();
    private int _sequence;

    public int UndoCount { get { lock (_gate) return _undoStack.Count; } }
    public int RedoCount { get { lock (_gate) return _redoStack.Count; } }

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
            _undoStack.Push(record);
            _redoStack.Clear();
        }
    }

    public TransactionRecord Undo(EditorWorkspace workspace)
    {
        workspace.EnsureWritesAllowed();
        TransactionRecord record;
        lock (_gate)
        {
            if (_undoStack.Count == 0)
            {
                throw new EditorException(EditorErrorCodes.NotFound, "Nothing to undo.");
            }

            record = _undoStack.Pop();
        }

        // Apply inverse in reverse order.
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
        }

        lock (_gate)
        {
            _redoStack.Push(record);
        }

        return record;
    }

    public TransactionRecord Redo(EditorWorkspace workspace)
    {
        workspace.EnsureWritesAllowed();
        TransactionRecord record;
        lock (_gate)
        {
            if (_redoStack.Count == 0)
            {
                throw new EditorException(EditorErrorCodes.NotFound, "Nothing to redo.");
            }

            record = _redoStack.Pop();
        }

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
        }

        lock (_gate)
        {
            _undoStack.Push(record);
        }

        return record;
    }

    public IReadOnlyList<TransactionSummary> GetHistory()
    {
        lock (_gate)
        {
            return _undoStack
                .Select(static r => new TransactionSummary(
                    r.Id,
                    r.Description,
                    r.TimestampUtc,
                    r.Changes.Select(static c => c.VirtualPath).ToList(),
                    r.Diff.Summary))
                .ToList();
        }
    }
}

/// <summary>Coordinates workspace mutations with validation gating, dry-run support, atomic writes, and undo/redo.</summary>
public sealed class DocumentSession : IDisposable
{
    public EditorWorkspace Workspace { get; }
    public TransactionLog Transactions { get; } = new();
    public WorkspaceTransactionLog WorkspaceLog { get; }

    public DocumentSession(EditorWorkspace workspace)
    {
        Workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        WorkspaceLog = new WorkspaceTransactionLog(Workspace, Transactions);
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
        bool existedInWorkspace = Workspace.WorkspaceFileExists(canonical);
        byte[]? beforeBytes = existedInWorkspace ? File.ReadAllBytes(Workspace.ResolveWorkspaceFullPath(canonical)) : null;

        Workspace.WriteAtomic(canonical, newBytes);
        string txId = Transactions.NextId();
        var record = new TransactionRecord(
            txId,
            description,
            DateTimeOffset.UtcNow,
            [new FileChangeRecord(canonical, beforeBytes, newBytes, existedInWorkspace)],
            diff);
        Transactions.Push(record);

        return AssetOperationResult<T>.Success(
            data,
            transactionId: txId,
            dryRun: false,
            mutated: [canonical],
            diff: diff,
            diagnostics: diagnostics);
    }

    public void Dispose()
    {
        Workspace.Dispose();
    }
}
