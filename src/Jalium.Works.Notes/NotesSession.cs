using System.Collections.Immutable;

namespace Jalium.Works.Notes;

public sealed class NotesConflictException(string message) : InvalidOperationException(message);

public abstract record NotesEdit
{
    internal abstract NotesSnapshot Apply(NotesSnapshot snapshot);
}

public sealed record SetNotesNode(NotesNode Node) : NotesEdit
{
    internal override NotesSnapshot Apply(NotesSnapshot snapshot)
    {
        int index = NotesEdits.Find(snapshot.Nodes, node => node.Id == Node.Id);
        if (index < 0) return snapshot with { Nodes = snapshot.Nodes.Add(Node) };
        if (snapshot.Nodes[index].Kind != Node.Kind) throw new InvalidOperationException("笔记节点类型不能更改。");
        return snapshot.Nodes[index] == Node ? snapshot : snapshot with { Nodes = snapshot.Nodes.SetItem(index, Node) };
    }
}

/// <summary>Moves a node while preserving its identity and all descendants. Sibling order is zero-based.</summary>
public sealed record MoveNotesNode(Guid NodeId, Guid? ParentId, int? SiblingIndex = null) : NotesEdit
{
    internal override NotesSnapshot Apply(NotesSnapshot snapshot)
    {
        int oldIndex = NotesEdits.Find(snapshot.Nodes, node => node.Id == NodeId);
        if (oldIndex < 0) throw new ArgumentException("笔记节点不存在。", nameof(NodeId));
        var original = snapshot.Nodes[oldIndex];
        if (original.ParentId == ParentId && SiblingIndex is null) return snapshot;
        var remaining = snapshot.Nodes.RemoveAt(oldIndex);
        var siblings = remaining.Select((node, index) => (node, index)).Where(item => item.node.ParentId == ParentId)
            .Select(item => item.index).ToArray();
        int target = SiblingIndex ?? siblings.Length;
        if (target < 0 || target > siblings.Length) throw new ArgumentOutOfRangeException(nameof(SiblingIndex));
        int position = target < siblings.Length ? siblings[target] : siblings.Length == 0 ? remaining.Length : siblings[^1] + 1;
        var updated = remaining.Insert(position, original with { ParentId = ParentId });
        return snapshot.Nodes.SequenceEqual(updated) ? snapshot : snapshot with { Nodes = updated };
    }
}

public sealed record SetNotesObject(NotesObject Object) : NotesEdit
{
    internal override NotesSnapshot Apply(NotesSnapshot snapshot)
    {
        int index = NotesEdits.Find(snapshot.Objects, item => item.Id == Object.Id);
        if (index < 0) return snapshot with { Objects = snapshot.Objects.Add(Object) };
        return snapshot.Objects[index] == Object ? snapshot : snapshot with { Objects = snapshot.Objects.SetItem(index, Object) };
    }
}

public sealed record MoveNotesObject(Guid ObjectId, NotesBounds Bounds, Guid? PageId = null) : NotesEdit
{
    internal override NotesSnapshot Apply(NotesSnapshot snapshot)
    {
        var item = NotesEdits.Object(snapshot, ObjectId);
        return new SetNotesObject(item with { PageId = PageId ?? item.PageId, Bounds = Bounds }).Apply(snapshot);
    }
}

public sealed record SetNotesObjectLayer(Guid ObjectId, bool Front) : NotesEdit
{
    internal override NotesSnapshot Apply(NotesSnapshot snapshot)
    {
        var item = NotesEdits.Object(snapshot, ObjectId);
        var remaining = snapshot.Objects.Remove(item);
        var reordered = Front ? remaining.Add(item) : remaining.Insert(0, item);
        return snapshot.Objects.SequenceEqual(reordered) ? snapshot : snapshot with { Objects = reordered };
    }
}

public sealed record SetNotesAsset(NotesAsset Asset) : NotesEdit
{
    internal override NotesSnapshot Apply(NotesSnapshot snapshot)
    {
        var previous = snapshot.Assets.FirstOrDefault(item => item.Id == Asset.Id);
        if (previous is null) return snapshot with { Assets = snapshot.Assets.Add(Asset) };
        if (previous == Asset) return snapshot;
        throw new InvalidOperationException("附件标识与现有附件重复。");
    }
}

/// <summary>Erases complete strokes from one ink object without modifying its other strokes.</summary>
public sealed record EraseNotesStrokes(Guid ObjectId, ImmutableArray<Guid> StrokeIds) : NotesEdit
{
    internal override NotesSnapshot Apply(NotesSnapshot snapshot)
    {
        var item = NotesEdits.Object(snapshot, ObjectId);
        if (item.Content is not NotesInk ink || StrokeIds.IsDefault) throw new InvalidOperationException("目标不是有效墨迹。");
        var removed = StrokeIds.ToHashSet();
        var remaining = ink.Strokes.Where(stroke => !removed.Contains(stroke.Id)).ToImmutableArray();
        if (remaining.Length == ink.Strokes.Length) return snapshot;
        if (remaining.IsEmpty && !snapshot.Objects.Any(other => other.Content is NotesText text &&
                text.Blocks.Any(block => block.Target?.ObjectId == ObjectId)))
            return snapshot with { Objects = snapshot.Objects.Remove(item) };
        return new SetNotesObject(item with { Content = new NotesInk(remaining) }).Apply(snapshot);
    }
}

public sealed class NotesSession
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private NotesSnapshot _snapshot;
    private NotesSnapshot? _saved;
    private string? _fingerprint;

    internal NotesSession(NotesSnapshot snapshot, string? path = null, string? fingerprint = null)
    {
        NotesValidation.Validate(snapshot);
        _snapshot = snapshot;
        Path = path;
        _fingerprint = fingerprint;
        _saved = fingerprint is null ? null : snapshot;
    }

    public string? Path { get; }
    public NotesSnapshot Snapshot { get { lock (_gate) return _snapshot; } }
    public bool HasPendingChanges { get { lock (_gate) return !ReferenceEquals(_snapshot, _saved); } }
    public event EventHandler<NotesSnapshot>? Changed;

    /// <summary>Validates all edits as a single commit. A stale expected revision cannot replace newer work.</summary>
    public NotesSnapshot Apply(long expectedRevision, params NotesEdit[] edits)
    {
        ArgumentNullException.ThrowIfNull(edits);
        if (edits.Length > 1024 || edits.Any(edit => edit is null)) throw new ArgumentException("编辑命令无效。", nameof(edits));
        NotesSnapshot committed;
        lock (_gate)
        {
            var previous = _snapshot;
            if (previous.Revision != expectedRevision) throw new NotesConflictException("笔记已更改，请重新读取当前版本。");
            committed = previous;
            foreach (var edit in edits) committed = edit.Apply(committed);
            if (ReferenceEquals(previous, committed)) return previous;
            committed = committed with { Revision = checked(previous.Revision + 1) };
            NotesValidation.Validate(committed);
            _snapshot = committed;
        }
        Changed?.Invoke(this, committed);
        return committed;
    }

    /// <summary>Writes the current snapshot atomically. Concurrent edits stay pending for the next save.</summary>
    public async Task SaveAsync(CancellationToken cancellationToken = default)
    {
        string path = Path ?? throw new InvalidOperationException("内存工作区需要通过 SDK 保存到文件。");
        await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snapshot = Snapshot;
            if (ReferenceEquals(snapshot, _saved)) return;
            string fingerprint = await NotesStore.WriteAsync(path, snapshot, _fingerprint, cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                _fingerprint = fingerprint;
                _saved = snapshot;
            }
        }
        finally { _saveGate.Release(); }
    }
}

internal static class NotesEdits
{
    internal static int Find<T>(ImmutableArray<T> items, Predicate<T> condition)
    {
        for (int index = 0; index < items.Length; index++)
            if (condition(items[index])) return index;
        return -1;
    }

    internal static NotesObject Object(NotesSnapshot snapshot, Guid id) =>
        snapshot.Objects.FirstOrDefault(item => item.Id == id) ?? throw new ArgumentException("画布对象不存在。", nameof(id));
}
