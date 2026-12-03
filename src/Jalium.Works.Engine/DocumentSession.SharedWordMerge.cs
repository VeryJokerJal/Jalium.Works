using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public sealed partial class DocumentSession
{
    internal bool TryAdoptSharedWordMerge(DocumentSnapshot expected, TextDocument predecessor, TextDocument accepted,
        TextDocument working, bool mergedLocalChanges)
    {
        DocumentSnapshot updated;
        lock (_gate)
        {
            EnsureWritable();
            if (!ReferenceEquals(_snapshot, expected)) return false;
            if (expected.Document is not TextDocument || expected.Document.Id != accepted.Id ||
                working.Id != accepted.Id || predecessor.Id != accepted.Id)
                throw new ArgumentException("合并的编辑副本不属于此 Word 会话。", nameof(accepted));

            // Older history contains whole model snapshots from the earlier baseline.
            // Each new undo entry retains the other collaborators' accepted content.
            _undo.Clear();
            _redo.Clear();
            _lastUndoGroup = null;
            if (mergedLocalChanges)
                _undo.Add(new(predecessor, accepted, ImmutableDictionary<Guid, WorksheetSplitView>.Empty));
            if (!ReferenceEquals(working, accepted))
                _undo.Add(new(accepted, working, ImmutableDictionary<Guid, WorksheetSplitView>.Empty));
            _savedDocument = accepted;
            updated = _snapshot = new(_snapshot.Revision + 1, working);
        }
        Changed?.Invoke(this, updated);
        return true;
    }
}
