using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public sealed partial class DocumentSession
{
    private static long _nextSessionOrder;
    private readonly long _sessionOrder = Interlocked.Increment(ref _nextSessionOrder);
    private bool _workbookMovesEnded;
    private Dictionary<Guid, WorkbookMoveReceipt>? _workbookMoves;
    [ThreadStatic] private static RevisionNotification? _notification;

    internal static WorksheetRangeMovePreview PreviewWorkbookMove(DocumentSession source, DocumentSession destination,
        MoveWorkbookRange move, long sourceRevision, long destinationRevision)
        => InWorkbookPair(source, destination, () =>
        {
            source.CheckWorkbookMove(sourceRevision);
            destination.CheckWorkbookMove(destinationRevision);
            return move.Prepare((WorkbookDocument)source._snapshot.Document, (WorkbookDocument)destination._snapshot.Document).Preview;
        });

    internal static WorkbookRangeMoveResult ExecuteWorkbookMove(DocumentSession source, DocumentSession destination,
        MoveWorkbookRange move, long sourceRevision, long destinationRevision)
    {
        DocumentSnapshot? sourceChange = null, destinationChange = null;
        var result = InWorkbookPair(source, destination, () =>
        {
            source.EnsureActive();
            destination.EnsureActive();
            var request = new WorkbookMoveRequest(source._sessionOrder, destination._sessionOrder, move, sourceRevision, destinationRevision);
            if (source._workbookMoves?.GetValueOrDefault(move.MoveId) is { } prior && prior.Request == request)
                return prior.Result;
            if (source.HasCommand(move.MoveId) || destination.HasCommand(move.MoveId))
                throw new EditConflictException("同一命令标识不可用于不同操作。");

            source.CheckWorkbookMove(sourceRevision);
            destination.CheckWorkbookMove(destinationRevision);
            var beforeSource = (WorkbookDocument)source._snapshot.Document;
            var beforeDestination = (WorkbookDocument)destination._snapshot.Document;
            var plan = move.Prepare(beforeSource, beforeDestination);
            var (afterSource, afterDestination) = plan.Apply(source._path, destination._path);
            afterSource = WorkbookCalculationEdits.AfterEdit(beforeSource, afterSource);
            afterDestination = WorkbookCalculationEdits.AfterEdit(beforeDestination, afterDestination);
            bool changed = !ReferenceEquals(beforeSource, afterSource) || !ReferenceEquals(beforeDestination, afterDestination);
            if (changed)
            {
                DocumentValidation.Validate(afterSource);
                DocumentValidation.Validate(afterDestination);
                var pair = new PairedWorkbookHistory(new(source), new(destination));
                sourceChange = source.CommitWorkbookMove(afterSource, pair);
                destinationChange = destination.CommitWorkbookMove(afterDestination, pair);
            }

            var outcome = new WorkbookRangeMoveResult(source._snapshot.Revision, destination._snapshot.Revision, changed, plan.Preview);
            var receipt = new WorkbookMoveReceipt(request, outcome);
            source.RememberWorkbookMove(move.MoveId, receipt);
            destination.RememberWorkbookMove(move.MoveId, receipt);
            return outcome;
        });
        if (sourceChange is not null)
            NotifyPair(source, sourceChange, [move.SourceSheetId], destination, destinationChange!, [move.DestinationSheetId], "Excel.Range.Move");
        return result;
    }

    internal void EndWorkbookMoves()
    {
        lock (_gate) _workbookMovesEnded = true;
    }

    private bool HasCommand(Guid id) => _processed.ContainsKey(id) || _workbookMoves?.ContainsKey(id) == true;

    private void RememberWorkbookMove(Guid id, WorkbookMoveReceipt receipt)
    {
        (_workbookMoves ??= [])[id] = receipt;
        RememberCommand(id);
    }

    private void CheckWorkbookMove(long expectedRevision)
    {
        EnsureWritable();
        if (_workbookMovesEnded) throw new EditConflictException("移动涉及的工作簿已关闭。");
        if (_snapshot.Revision != expectedRevision)
            throw new EditConflictException("移动涉及的工作簿版本已变化，请重新选择来源和目标。");
        if (_snapshot.Document is not WorkbookDocument)
            throw new InvalidOperationException("当前文档不是工作簿。");
    }

    private DocumentSnapshot CommitWorkbookMove(WorkbookDocument document, PairedWorkbookHistory pair)
    {
        var before = _snapshot.Document;
        _undo.Add(new(before, document, _splitViewOverrides, Pair: pair));
        if (_undo.Count > HistoryLimit) _undo.RemoveAt(0);
        _redo.Clear();
        _lastUndoGroup = null;
        ReconcileWorksheetViews(before, document);
        return _snapshot = new(_snapshot.Revision + 1, document);
    }

    private static bool TraverseWorkbookMove(PairedWorkbookHistory pair, bool forward)
    {
        if (!pair.Source.TryGetTarget(out var source) || !pair.Destination.TryGetTarget(out var destination))
            return false;
        DocumentSnapshot? sourceChange = null, destinationChange = null;
        bool applied = InWorkbookPair(source, destination, () =>
        {
            if (source._workbookMovesEnded || destination._workbookMovesEnded) return false;
            var sourceFrom = forward ? source._redo : source._undo;
            var destinationFrom = forward ? destination._redo : destination._undo;
            if (sourceFrom.Count == 0 || destinationFrom.Count == 0 ||
                !ReferenceEquals(sourceFrom[^1].Pair, pair) || !ReferenceEquals(destinationFrom[^1].Pair, pair))
                return false;

            sourceChange = source.TraverseLocked(sourceFrom, forward ? source._undo : source._redo, forward);
            destinationChange = destination.TraverseLocked(destinationFrom, forward ? destination._undo : destination._redo, forward);
            return true;
        });
        if (applied)
            NotifyPair(source, sourceChange!, [], destination, destinationChange!, [], forward ? "Redo" : "Undo");
        return applied;
    }

    private static T InWorkbookPair<T>(DocumentSession source, DocumentSession destination, Func<T> operation)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        if (ReferenceEquals(source, destination))
            throw new ArgumentException("同一工作簿中的移动应使用 MoveWorksheetRange。", nameof(destination));
        var (first, second) = source._sessionOrder < destination._sessionOrder ? (source, destination) : (destination, source);
        lock (first._gate)
        lock (second._gate)
            return operation();
    }

    private static void NotifyPair(DocumentSession source, DocumentSnapshot sourceChange, ImmutableArray<Guid> sourceTargets,
        DocumentSession destination, DocumentSnapshot destinationChange, ImmutableArray<Guid> destinationTargets, string origin)
    {
        try { source.NotifyChange(sourceChange, origin, sourceTargets); }
        finally { destination.NotifyChange(destinationChange, origin, destinationTargets); }
    }

    private void NotifyChange(DocumentSnapshot snapshot, string origin, ImmutableArray<Guid> targets)
    {
        var previous = _notification;
        _notification = new(snapshot, origin, targets);
        try { Changed?.Invoke(this, snapshot); }
        finally { _notification = previous; }
    }

    internal static (string Origin, ImmutableArray<Guid> Targets)? GetNotification(DocumentSnapshot snapshot)
        => _notification is { } notification && ReferenceEquals(snapshot, notification.Snapshot)
            ? (notification.Origin, notification.Targets) : null;

    private sealed record RevisionNotification(DocumentSnapshot Snapshot, string Origin, ImmutableArray<Guid> Targets);
    private sealed record PairedWorkbookHistory(WeakReference<DocumentSession> Source, WeakReference<DocumentSession> Destination);
    private sealed record WorkbookMoveRequest(long SourceSession, long DestinationSession, MoveWorkbookRange Move,
        long SourceRevision, long DestinationRevision);
    private sealed record WorkbookMoveReceipt(WorkbookMoveRequest Request, WorkbookRangeMoveResult Result);
}
