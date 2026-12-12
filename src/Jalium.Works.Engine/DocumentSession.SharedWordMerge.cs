using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public sealed partial class DocumentSession
{
    private long _sharedMergeRevision = -1;

    internal bool IsSharedMerge(long revision)
    {
        lock (_gate) return _sharedMergeRevision == revision;
    }

    internal bool RequiresPresentationWriteLease(DocumentSnapshot snapshot)
    {
        OfficeDocument? saved;
        lock (_gate) saved = _savedDocument;
        return snapshot.Document is PresentationDocument draft &&
            (saved is not PresentationDocument baseline || PresentationReconciliation.RequiresWriteLease(baseline, draft));
    }

    internal bool TryAdoptSharedMerge(DocumentSnapshot expected, OfficeDocument predecessor, OfficeDocument accepted,
        OfficeDocument working, bool mergedLocalChanges)
    {
        DocumentSnapshot updated;
        lock (_gate)
        {
            EnsureWritable();
            if (!ReferenceEquals(_snapshot, expected)) return false;
            if (accepted is not (TextDocument or WorkbookDocument or PresentationDocument) || expected.Document.Kind != accepted.Kind ||
                working.Kind != accepted.Kind || predecessor.Kind != accepted.Kind || expected.Document.Id != accepted.Id ||
                working.Id != accepted.Id || predecessor.Id != accepted.Id)
                throw new ArgumentException("合并的编辑副本不属于此文档会话。", nameof(accepted));

            // Older history contains whole model snapshots from the earlier baseline.
            // Each new undo entry retains the other collaborators' accepted content.
            _undo.Clear();
            _redo.Clear();
            _lastUndoGroup = null;
            if (mergedLocalChanges)
                _undo.Add(new(predecessor, accepted, ImmutableDictionary<Guid, WorksheetSplitView>.Empty));
            if (!ReferenceEquals(working, accepted))
                _undo.Add(new(accepted, working, ImmutableDictionary<Guid, WorksheetSplitView>.Empty));
            ReconcileWorksheetViews(expected.Document, working);
            _savedDocument = accepted;
            updated = _snapshot = new(_snapshot.Revision + 1, working);
            _sharedMergeRevision = updated.Revision;
        }
        NotifyChange(updated, "SharedMerge", []);
        return true;
    }
}
