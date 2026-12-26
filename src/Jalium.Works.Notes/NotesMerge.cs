using System.Collections.Immutable;

namespace Jalium.Works.Notes;

public enum NotesSyncOrigin { Local, Incoming, Both, Conflict }

/// <summary>One changed page. A conflict records where the independent, editable copy will be placed.</summary>
public sealed record NotesSyncPage(Guid PageId, string Title, NotesSyncOrigin Origin,
    Guid? CopyPageId = null, string? CopyTitle = null);

internal sealed record NotesMergeResult(NotesSnapshot Next, ImmutableArray<NotesSyncPage> Pages);

internal static class NotesMerge
{
    private sealed record Page(NotesNode Node, bool Trashed, ImmutableArray<NotesObject> Items,
        ImmutableArray<NotesPageVersion> History);

    internal static NotesMergeResult Compare(NotesSnapshot basis, NotesSnapshot local, NotesSnapshot incoming,
        CancellationToken token)
    {
        if (basis.Id != local.Id || basis.Id != incoming.Id || incoming.Revision <= basis.Revision)
            throw new NotesConflictException("来源不是同一本笔记的较新版本。请分别保存并核对。");
        NotesEquality.RequireSameProtection(basis, local);
        NotesEquality.RequireSameProtection(basis, incoming);
        NotesProtection.CheckTransition(basis, incoming);
        if (Math.Max(local.Revision, incoming.Revision) == long.MaxValue)
            throw new NotesConflictException("工作区的修订号已达上限。");
        token.ThrowIfCancellationRequested();

        var original = Pages(basis);
        var mine = Pages(local);
        var theirs = Pages(incoming);
        var localSections = NotesProtection.PageSections(local);
        var otherSections = NotesProtection.PageSections(incoming);
        var merged = new Dictionary<Guid, Page>();
        var reports = ImmutableArray.CreateBuilder<NotesSyncPage>();
        var copies = new List<Page>();
        foreach (var id in original.Keys.Union(theirs.Keys).Union(mine.Keys))
        {
            token.ThrowIfCancellationRequested();
            var old = original.GetValueOrDefault(id);
            var left = mine.GetValueOrDefault(id);
            var right = theirs.GetValueOrDefault(id);
            bool localEdit = !Equal(old, left, SamePage);
            bool incomingEdit = !Equal(old, right, SamePage);
            bool conflict = false;
            Page? current;
            if (!localEdit || !incomingEdit || Equal(left, right, SamePage))
                current = incomingEdit ? right : left;
            else if (old is not null && left is not null && right is not null && TryMerge(old, left, right, out var combined))
                current = combined;
            else
            {
                // A removal stays a removal. The opposing edited content gets a visible independent page.
                conflict = true;
                bool copyLocal = left is not null && (right is null || !left.Trashed || right.Trashed);
                var source = (copyLocal ? left : right)!;
                current = copyLocal ? right : left;
                var section = (copyLocal ? localSections : otherSections)[id];
                var copy = Duplicate(source, current, section, copyLocal);
                copies.Add(copy);
                reports.Add(new(id, source.Node.Title, NotesSyncOrigin.Conflict, copy.Node.Id, copy.Node.Title));
            }
            if (current is not null) merged.Add(id, current);
            if (!(localEdit || incomingEdit) || conflict) continue;
            reports.Add(new(id, (current ?? old)!.Node.Title,
                localEdit && incomingEdit ? NotesSyncOrigin.Both : localEdit ? NotesSyncOrigin.Local : NotesSyncOrigin.Incoming));
        }
        if (ReferenceEquals(local, basis)) return new(incoming, reports.ToImmutable());

        var nonPages = static (NotesSnapshot s) => s.Nodes.Where(n => n.Kind != NotesNodeKind.Page).ToImmutableArray();
        if (!TryCombine(nonPages(basis), nonPages(local), nonPages(incoming), node => node.Id, NotesEquality.Same, out var roots))
            throw new NotesConflictException("两个版本都调整了同一笔记本或分区。请另存副本后手动核对。");
        var nodes = roots.Concat(merged.Values.Select(p => p.Node)).ToDictionary(node => node.Id);
        if (!TryOrder(basis.Nodes.Select(n => n.Id), local.Nodes.Select(n => n.Id), incoming.Nodes.Select(n => n.Id),
            nodes.Keys.ToHashSet(), out var order))
            throw new NotesConflictException("两个版本的页面排序冲突。请另存副本后手动核对。");
        var orderedPages = order.Where(merged.ContainsKey).Select(id => merged[id]).Concat(copies).ToArray();
        var next = basis with
        {
            Revision = checked(Math.Max(local.Revision, incoming.Revision) + 1),
            Nodes = [.. order.Select(id => nodes[id]), .. copies.Select(copy => copy.Node)],
            Objects = [.. orderedPages.SelectMany(page => page.Items)],
            History = [.. orderedPages.SelectMany(page => page.History)]
        };
        next = next with { Assets = Assets(basis, local, incoming, next) };
        token.ThrowIfCancellationRequested();
        NotesValidation.Validate(next);
        NotesProtection.CheckTransition(local, next);
        NotesProtection.CheckTransition(incoming, next);
        return new(next, reports.ToImmutable());
    }

    private static Dictionary<Guid, Page> Pages(NotesSnapshot snapshot)
    {
        var trashed = NotesSdk.TrashedPages(snapshot);
        var items = snapshot.Objects.ToLookup(item => item.PageId);
        var history = snapshot.History.ToLookup(version => version.PageId);
        return snapshot.Nodes.Where(node => node.Kind == NotesNodeKind.Page)
            .ToDictionary(node => node.Id, node => new Page(node, trashed.Contains(node.Id), [.. items[node.Id]], [.. history[node.Id]]));
    }

    private static bool SamePage(Page a, Page b) => a.Node == b.Node && a.Trashed == b.Trashed &&
        a.Items.Length == b.Items.Length && a.History.Length == b.History.Length &&
        a.Items.Zip(b.Items).All(pair => NotesEquality.Same(pair.First, pair.Second)) &&
        a.History.Zip(b.History).All(pair => NotesEquality.Same(pair.First, pair.Second));

    private static bool TryMerge(Page basis, Page left, Page right, out Page? page)
    {
        page = null;
        if (left.Trashed != right.Trashed ||
            !Choose(basis.Node, left.Node, right.Node, NotesEquality.Same, out var node) ||
            !TryCombine(basis.Items, left.Items, right.Items, item => item.Id, NotesEquality.Same, out var objects) ||
            !TryCombine(basis.History, left.History, right.History, item => item.Id, NotesEquality.Same, out var history))
            return false;
        page = new(node!, left.Trashed, objects, history);
        return true;
    }

    private static bool Equal<T>(T? first, T? second, Func<T, T, bool> same) where T : class =>
        ReferenceEquals(first, second) || first is not null && second is not null && same(first, second);

    private static bool Choose<T>(T? before, T? left, T? right, Func<T, T, bool> same, out T? current) where T : class
    {
        current = left;
        if (Equal(left, right, same) || Equal(before, right, same)) return true;
        if (!Equal(before, left, same)) return false;
        current = right;
        return true;
    }

    private static bool TryCombine<T>(ImmutableArray<T> basis, ImmutableArray<T> local, ImmutableArray<T> incoming,
        Func<T, Guid> id, Func<T, T, bool> same, out ImmutableArray<T> result) where T : class
    {
        result = [];
        var original = basis.ToDictionary(id);
        var mine = local.ToDictionary(id);
        var theirs = incoming.ToDictionary(id);
        var values = new Dictionary<Guid, T>();
        foreach (var key in original.Keys.Union(mine.Keys).Union(theirs.Keys))
        {
            if (!Choose(original.GetValueOrDefault(key), mine.GetValueOrDefault(key), theirs.GetValueOrDefault(key),
                same, out var current)) return false;
            if (current is not null) values.Add(key, current);
        }
        if (!TryOrder(basis.Select(id), local.Select(id), incoming.Select(id), values.Keys.ToHashSet(), out var order)) return false;
        result = [.. order.Select(key => values[key])];
        return true;
    }

    private static bool TryOrder(IEnumerable<Guid> basis, IEnumerable<Guid> local, IEnumerable<Guid> incoming,
        HashSet<Guid> surviving, out ImmutableArray<Guid> result)
    {
        result = [];
        var left = local.Where(surviving.Contains).ToArray();
        var right = incoming.Where(surviving.Contains).ToArray();
        var common = left.Intersect(right).ToHashSet();
        var old = basis.Where(common.Contains).ToArray();
        var mine = left.Where(common.Contains).ToArray();
        var theirs = right.Where(common.Contains).ToArray();
        if (!mine.SequenceEqual(theirs))
        {
            if (mine.SequenceEqual(old)) (left, right) = (right, left);
            else if (!theirs.SequenceEqual(old)) return false;
        }
        // Anchor each new entry at the closest preceding surviving entry on its side.
        var fromLeft = new LinkedList<Guid>(left);
        var index = new Dictionary<Guid, LinkedListNode<Guid>>();
        for (var entry = fromLeft.First; entry is not null; entry = entry.Next) index.Add(entry.Value, entry);
        LinkedListNode<Guid>? previous = null;
        foreach (var key in right)
        {
            if (index.TryGetValue(key, out var found)) previous = found;
            else previous = previous is null ? fromLeft.AddFirst(key) : fromLeft.AddAfter(previous, key);
        }
        result = [.. fromLeft];
        return result.Length == surviving.Count;
    }

    private static ImmutableArray<NotesAsset> Assets(NotesSnapshot basis, NotesSnapshot local, NotesSnapshot incoming, NotesSnapshot next)
    {
        var original = basis.Assets.ToDictionary(a => a.Id);
        var current = local.Assets.ToDictionary(a => a.Id);
        var other = incoming.Assets.ToDictionary(a => a.Id);
        var referenced = NotesSdk.WithVersions(next).SelectMany(item => NotesSdk.AssetIds(item.Content)).ToHashSet();
        var result = ImmutableArray.CreateBuilder<NotesAsset>();
        foreach (var id in original.Keys.Union(current.Keys).Union(other.Keys))
        {
            var first = original.GetValueOrDefault(id);
            var left = current.GetValueOrDefault(id);
            var right = other.GetValueOrDefault(id);
            var keep = left ?? right ?? first!;
            if (left is not null && !NotesEquality.Same(left, keep) ||
                right is not null && !NotesEquality.Same(right, keep) ||
                first is not null && !NotesEquality.Same(first, keep))
                throw new NotesConflictException("两个版本含有标识相同而内容不同的附件。请先另存副本。");
            if (first is null || left is not null && right is not null || referenced.Contains(id))
                result.Add(keep);
        }
        return result.ToImmutable();
    }

    private static Page Duplicate(Page source, Page? primary, Guid section, bool local)
    {
        string prefix = local ? "本机冲突副本 · " : "文件冲突副本 · ";
        int length = Math.Min(256 - prefix.Length, source.Node.Title.Length);
        if (char.IsHighSurrogate(source.Node.Title[length - 1])) length--;
        var copy = new NotesNode(Guid.NewGuid(), NotesNodeKind.Page, prefix + source.Node.Title[..length], section);
        var ids = new Dictionary<Guid, Guid>();
        var objects = source.Items.Select(item => item.Id).ToHashSet();
        Guid Remap(Guid id)
        {
            if (!ids.TryGetValue(id, out var mapped)) ids.Add(id, mapped = Guid.NewGuid());
            return mapped;
        }
        NotesObject Clone(NotesObject item)
        {
            NotesContent content = item.Content switch
            {
                NotesText text => new NotesText([.. text.Blocks.Select(block =>
                    block.Target is { } target && target.PageId == source.Node.Id &&
                    (target.ObjectId is null || objects.Contains(target.ObjectId.Value))
                        ? block with { Target = new NotesTarget(copy.Id, target.ObjectId is { } id ? Remap(id) : null) }
                        : block)]),
                NotesInk ink => new NotesInk([.. ink.Strokes.Select(stroke => stroke with { Id = Remap(stroke.Id) })]),
                _ => item.Content
            };
            return item with { Id = Remap(item.Id), PageId = copy.Id, Content = content };
        }

        // Shared checkpoints remain once on the primary page. Preserve all unique local checkpoints on the copy.
        var history = source.History.Where(version => primary is null ||
            !primary.History.Any(other => NotesEquality.Same(version, other)));
        return new(copy, false, [.. source.Items.Select(Clone)],
            [.. history.Select(version => version with
            {
                Id = Guid.NewGuid(), PageId = copy.Id, Objects = [.. version.Objects.Select(Clone)]
            })]);
    }
}
