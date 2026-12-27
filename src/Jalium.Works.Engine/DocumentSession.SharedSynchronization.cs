using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal static class SharedDocumentReconciliation
{
    internal static OfficeDocument Merge(OfficeDocument basis, OfficeDocument draft, OfficeDocument head,
        CancellationToken token) => (basis, draft, head) switch
    {
        (TextDocument old, TextDocument source, TextDocument next) => WordBodyReconciliation.Merge(old, source, next, token),
        (WorkbookDocument old, WorkbookDocument source, WorkbookDocument next) => WorkbookCellReconciliation.Merge(old, source, next, token),
        (PresentationDocument old, PresentationDocument source, PresentationDocument next) =>
            PresentationReconciliation.Merge(old, source, next, token),
        _ => throw new InvalidDataException("共享编辑副本的文档类型不一致。")
    };

    internal static bool Equal(OfficeDocument first, OfficeDocument second) => ReferenceEquals(first, second) || ((first, second) switch
    {
        (TextDocument old, TextDocument next) => WordBodyReconciliation.EqualModel(old, next),
        (WorkbookDocument old, WorkbookDocument next) => WorkbookCellReconciliation.EqualModel(old, next),
        (PresentationDocument old, PresentationDocument next) => PresentationReconciliation.EqualModel(old, next),
        _ => false
    });
}

public sealed partial class DocumentSession
{
    /// <summary>Prepares a remote-only advance without holding the edit lock while rebasing local history.</summary>
    internal SharedHeadUpdate? PrepareSharedHeadUpdate(DocumentSnapshot expected, OfficeDocument accepted, CancellationToken token)
    {
        HistoryEntry[] undo, redo;
        lock (_gate)
        {
            EnsureWritable();
            if (!ReferenceEquals(_snapshot, expected) || !ReferenceEquals(_savedDocument, expected.Document)) return null;
            if (accepted is PresentationDocument { IsEditRestricted: true })
                throw new EditConflictException("演示文稿已限制编辑，请重新以只读方式打开。");
            if (accepted is not (TextDocument or WorkbookDocument or PresentationDocument) ||
                accepted.Kind != expected.Document.Kind || accepted.Id != expected.Document.Id)
                throw new InvalidDataException("共享修订不属于当前文档。");
            undo = [.. _undo];
            redo = [.. _redo];
        }

        var previous = RebaseHistory(undo, accepted, forward: false, token);
        var next = RebaseHistory(redo, accepted, forward: true, token);
        return new(Apply, previous.Count != undo.Length || next.Count != redo.Length);

        bool Apply()
        {
            token.ThrowIfCancellationRequested();
            DocumentSnapshot updated;
            lock (_gate)
            {
                EnsureWritable();
                if (!ReferenceEquals(_snapshot, expected) || !ReferenceEquals(_savedDocument, expected.Document)) return false;
                _lastUndoGroup = null;
                _undo.Clear();
                _undo.AddRange(previous);
                _redo.Clear();
                _redo.AddRange(next);
                ReconcileWorksheetViews(expected.Document, accepted);
                _savedDocument = accepted;
                updated = _snapshot = new(_snapshot.Revision + 1, accepted);
                _sharedMergeRevision = updated.Revision;
            }
            NotifyChange(updated, "SharedSync", []);
            return true;
        }
    }

    private static List<HistoryEntry> RebaseHistory(HistoryEntry[] history, OfficeDocument accepted, bool forward,
        CancellationToken token)
    {
        var result = new List<HistoryEntry>(history.Length);
        var current = accepted;
        for (int index = history.Length - 1; index >= 0; index--)
        {
            token.ThrowIfCancellationRequested();
            var item = history[index];
            OfficeDocument rebased;
            try
            {
                rebased = forward
                    ? SharedDocumentReconciliation.Merge(item.Before, item.After, current, token)
                    : SharedDocumentReconciliation.Merge(item.After, item.Before, current, token);
            }
            catch (EditConflictException)
            {
                // Earlier entries depend on the change that cannot be replayed.
                break;
            }

            if (SharedDocumentReconciliation.Equal(rebased, current)) continue;
            var views = ImmutableDictionary<Guid, WorksheetSplitView>.Empty;
            result.Add(forward ? new(current, rebased, views, Actor: item.Actor, OnlyCells: item.OnlyCells)
                               : new(rebased, current, views, Actor: item.Actor, OnlyCells: item.OnlyCells));
            current = rebased;
        }
        result.Reverse();
        return result;
    }

    internal sealed record SharedHeadUpdate(Func<bool> Apply, bool HistoryTrimmed);
}
