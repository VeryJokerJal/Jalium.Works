namespace Jalium.Works.Engine;

public sealed partial class DocumentSession
{
    private static bool OnlyWorkbookCells(DocumentEdit edit) => edit switch
    {
        SetCells or SetWorkbookCells => true,
        EditBatch batch => !batch.Edits.IsDefaultOrEmpty && batch.Edits.All(OnlyWorkbookCells),
        _ => false
    };

    /// <summary>
    /// Removes the actor's latest cell transaction without traversing another user's changes.
    /// Replays later cell edits over the earlier document and validates the resulting history before swapping it in.
    /// </summary>
    internal bool TraverseWorkbookCells(string actor, long expectedRevision, bool forward, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (actor.Length > 128) throw new ArgumentOutOfRangeException(nameof(actor));
        DocumentSnapshot snapshot;
        HistoryEntry[] tail;
        int index;
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            EnsureWritable();
            snapshot = _snapshot;
            if (snapshot.Revision != expectedRevision)
                throw new EditConflictException("工作簿已更改，请重新检查撤销记录。");
            if (snapshot.Document is not WorkbookDocument)
                throw new InvalidOperationException("当前文档不是工作簿。");
            var history = forward ? _redo : _undo;
            index = history.FindLastIndex(entry => entry.Actor == actor);
            if (index < 0) return false;
            tail = [.. history.Skip(index)];
            if (tail.Any(entry => !entry.OnlyCells || entry.Pair is not null))
                throw new EditConflictException("操作跨越工作表结构或其他非单元格修改，无法单独撤销或重做。");
        }

        // History is traversed from the end. Build each intermediate state without the selected transaction.
        var target = tail[0];
        var current = (WorkbookDocument)(forward ? target.After : target.Before);
        var replacements = new List<HistoryEntry>(tail.Length - 1);
        for (int i = 1; i < tail.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var entry = tail[i];
            var prior = (WorkbookDocument)(forward ? entry.After : entry.Before);
            var original = (WorkbookDocument)(forward ? entry.Before : entry.After);
            var next = WorkbookCellReconciliation.ReplayIndependent(prior, original, current, token);
            if (ReferenceEquals(next, current))
                throw new EditConflictException("其他人已修改相同单元格，请先核对当前值。");
            replacements.Add(forward ? entry with { Before = next, After = current } : entry with { Before = current, After = next });
            current = next;
        }

        if (tail.Length > 1)
        {
            var before = (WorkbookDocument)(forward ? target.Before : target.After);
            var after = (WorkbookDocument)(forward ? target.After : target.Before);
            var direct = WorkbookCellReconciliation.ReplayIndependent(before, after, (WorkbookDocument)snapshot.Document, token);
            if (!WorkbookCellReconciliation.EqualModel(direct, current))
                throw new EditConflictException("撤销会改变其他用户的结果，操作已取消。");
        }
        token.ThrowIfCancellationRequested();
        DocumentSnapshot updated;
        lock (_gate)
        {
            EnsureWritable();
            if (!ReferenceEquals(snapshot, _snapshot))
                throw new EditConflictException("工作簿已变化，未更新历史记录。");
            var source = forward ? _redo : _undo;
            var destination = forward ? _undo : _redo;
            if (source.Count != index + tail.Length || !ReferenceEquals(source[index], target))
                throw new EditConflictException("历史记录已变化，请重新核对。");
            source.RemoveRange(index, tail.Length);
            source.AddRange(replacements);
            // Move the selected transaction to the end so normal Undo/Redo also follows the new sequence.
            source.Add(forward ? target with { Before = snapshot.Document, After = current }
                               : target with { Before = current, After = snapshot.Document });
            updated = TraverseLocked(source, destination, forward);
        }
        NotifyChange(updated, forward ? "Redo" : "Undo", []);
        return true;
    }
}
