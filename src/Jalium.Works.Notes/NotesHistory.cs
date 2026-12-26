using System.Collections.Immutable;

namespace Jalium.Works.Notes;

/// <summary>A named checkpoint preserves object identities, stacking order, cards, ink and source anchors.</summary>
public sealed record NotesPageVersion(Guid Id, Guid PageId, string Title, string Label, long Revision,
    DateTimeOffset CapturedUtc, ImmutableArray<NotesObject> Objects);

public sealed record SaveNotesPageVersion(Guid PageId, string Label) : NotesEdit
{
    internal override NotesSnapshot Apply(NotesSnapshot snapshot)
    {
        var page = NotesSdk.RequirePage(snapshot, PageId);
        if (string.IsNullOrWhiteSpace(Label) || Label.Length > 100 || Label.Any(char.IsControl))
            throw new ArgumentException("请输入 1 至 100 个字符的版本名称。", nameof(Label));
        if (snapshot.History.Length >= 128 || snapshot.History.Count(v => v.PageId == PageId) >= 16)
            throw new InvalidOperationException("历史版本已达上限。请先删除一个不再需要的版本。");
        var version = new NotesPageVersion(Guid.NewGuid(), PageId, page.Title, Label.Trim(), snapshot.Revision,
            DateTimeOffset.UtcNow, [.. snapshot.Objects.Where(item => item.PageId == PageId)]);
        return snapshot with { History = snapshot.History.Add(version) };
    }
}

/// <summary>Restores the page in place. Its current state becomes a recoverable checkpoint in the same commit.</summary>
public sealed record RestoreNotesPageVersion(Guid VersionId) : NotesEdit
{
    internal override NotesSnapshot Apply(NotesSnapshot snapshot)
    {
        var version = NotesSdk.Version(snapshot, VersionId);
        var page = NotesSdk.RequirePage(snapshot, version.PageId);
        var previous = snapshot.Objects.Where(o => o.PageId == page.Id).ToArray();
        if (page.Title == version.Title && previous.SequenceEqual(version.Objects)) return snapshot;
        var otherIds = snapshot.Objects.Where(o => o.PageId != page.Id).Select(o => o.Id).ToHashSet();
        if (version.Objects.Any(item => otherIds.Contains(item.Id)))
            throw new NotesConflictException("版本中的对象已移到其他页面。请先将它移回。");
        var backup = new SaveNotesPageVersion(page.Id, "恢复前自动备份").Apply(snapshot);
        var restored = new SetNotesNode(page with { Title = version.Title }).Apply(backup);
        return restored with
        {
            Objects = [.. snapshot.Objects.Where(item => item.PageId != page.Id), .. version.Objects]
        };
    }
}

public sealed record DeleteNotesPageVersion(Guid VersionId) : NotesEdit
{
    internal override NotesSnapshot Apply(NotesSnapshot snapshot)
    {
        var version = NotesSdk.Version(snapshot, VersionId);
        NotesSdk.RequirePage(snapshot, version.PageId);
        return NotesSdk.DropUnusedAssets(snapshot, snapshot with { History = snapshot.History.Remove(version) });
    }
}

/// <summary>Moves one page and all of its descendants out of navigation and search. Their IDs remain stable.</summary>
public sealed record TrashNotesPage(Guid PageId) : NotesEdit
{
    internal override NotesSnapshot Apply(NotesSnapshot snapshot)
    {
        var page = NotesSdk.RequirePage(snapshot, PageId);
        return snapshot with { Nodes = snapshot.Nodes.Replace(page, page with { DeletedUtc = DateTimeOffset.UtcNow }) };
    }
}

public sealed record RestoreNotesPage(Guid PageId) : NotesEdit
{
    internal override NotesSnapshot Apply(NotesSnapshot snapshot)
    {
        var page = NotesSdk.TrashRoot(snapshot, PageId);
        return snapshot with { Nodes = snapshot.Nodes.Replace(page, page with { DeletedUtc = null }) };
    }
}

/// <summary>Permanently removes a trashed subtree. Surviving links and shared attachments are checked atomically.</summary>
public sealed record PurgeNotesPage(Guid PageId) : NotesEdit
{
    internal override NotesSnapshot Apply(NotesSnapshot snapshot)
    {
        var root = NotesSdk.TrashRoot(snapshot, PageId);
        if (!snapshot.LockedSections.IsEmpty)
            throw new InvalidOperationException("请先解锁其他分区，以便检查是否仍有链接指向此页。");
        var pages = NotesSdk.Descendants(snapshot, [root.Id]);
        return NotesSdk.DropUnusedAssets(snapshot, snapshot with
        {
            Nodes = [.. snapshot.Nodes.Where(n => !pages.Contains(n.Id))],
            Objects = [.. snapshot.Objects.Where(o => !pages.Contains(o.PageId))],
            History = [.. snapshot.History.Where(v => !pages.Contains(v.PageId))]
        });
    }
}

public static partial class NotesSdk
{
    internal static NotesPageVersion Version(NotesSnapshot snapshot, Guid id) =>
        snapshot.History.FirstOrDefault(v => v.Id == id) ?? throw new ArgumentException("历史版本不存在。", nameof(id));

    internal static NotesNode RequirePage(NotesSnapshot snapshot, Guid id)
    {
        if (TrashedPages(snapshot).Contains(id)) throw new InvalidOperationException("请先从回收站恢复该页。");
        return snapshot.Nodes.FirstOrDefault(n => n.Id == id && n.Kind == NotesNodeKind.Page)
            ?? throw new ArgumentException("笔记页面不存在或已锁定。", nameof(id));
    }

    public static ImmutableArray<NotesPageVersion> PageVersions(NotesSnapshot snapshot, Guid pageId)
    {
        RequirePage(snapshot, pageId);
        return [.. snapshot.History.Where(v => v.PageId == pageId).Reverse()];
    }

    public static ImmutableArray<NotesNode> RecycleBin(NotesSnapshot snapshot)
    {
        var trashed = TrashedPages(snapshot);
        return [.. snapshot.Nodes.Where(node => node.DeletedUtc is not null &&
            (node.ParentId is null || !trashed.Contains(node.ParentId.Value))).OrderByDescending(node => node.DeletedUtc)];
    }

    internal static NotesNode TrashRoot(NotesSnapshot snapshot, Guid pageId) =>
        RecycleBin(snapshot).FirstOrDefault(n => n.Id == pageId) ?? throw new InvalidOperationException("请先恢复上级页面或重新打开回收站。");

    internal static HashSet<Guid> TrashedPages(NotesSnapshot snapshot)
    {
        var roots = snapshot.Nodes.Where(node => node.DeletedUtc is not null).Select(node => node.Id).ToArray();
        return roots.Length == 0 ? [] : Descendants(snapshot, roots);
    }

    internal static HashSet<Guid> Descendants(NotesSnapshot snapshot, IEnumerable<Guid> roots)
    {
        var children = snapshot.Nodes.ToLookup(node => node.ParentId);
        var pending = new Queue<Guid>(roots);
        var result = new HashSet<Guid>();
        while (pending.TryDequeue(out var next))
        {
            if (!result.Add(next)) continue;
            foreach (var node in children[next]) pending.Enqueue(node.Id);
        }
        return result;
    }

    internal static IEnumerable<Guid> AssetIds(NotesContent content)
    {
        if (content is NotesImage image) yield return image.AssetId;
        if (content is NotesAttachment file)
        {
            yield return file.AssetId;
            if (file.PreviewAssetId is { } preview) yield return preview;
        }
    }

    internal static IEnumerable<NotesObject> WithVersions(NotesSnapshot snapshot) =>
        snapshot.Objects.Concat(snapshot.History.SelectMany(version => version.Objects));

    internal static NotesSnapshot DropUnusedAssets(NotesSnapshot before, NotesSnapshot after)
    {
        var lost = WithVersions(before).SelectMany(item => AssetIds(item.Content)).ToHashSet();
        lost.ExceptWith(WithVersions(after).SelectMany(item => AssetIds(item.Content)));
        return lost.Count == 0 ? after : after with { Assets = [.. after.Assets.Where(asset => !lost.Contains(asset.Id))] };
    }
}
