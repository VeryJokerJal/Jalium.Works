using System.Collections.Immutable;

namespace Jalium.Works.Visio;

public sealed record DiagramComment(Guid Id, Guid TargetId, string Author, string Text, DateTimeOffset CreatedUtc,
    Guid? ReplyTo = null, bool Resolved = false);

public enum DiagramReviewAccess { CommentsOnly, CommentsAndPositions }
public enum DiagramChangeKind { Added, Removed, Moved, Modified, Comment }
public sealed record DiagramDifference(Guid PageId, Guid TargetId, DiagramChangeKind Kind, Guid? CommentId = null);
public sealed record DiagramReviewPlan(DiagramDocument Draft, ImmutableArray<DiagramDifference> Changes,
    ImmutableArray<DiagramIssue> Conflicts)
{
    public bool CanApply => Conflicts.IsEmpty && !Changes.IsEmpty;
}

public static partial class VisioSdk
{
    public static DiagramDocument AddComment(DiagramDocument document, Guid pageId, Guid targetId, string author,
        string text, DateTimeOffset createdAt, Guid? replyTo = null)
    {
        var page = Page(document, pageId);
        if (replyTo is not null && !page.Comments.Any(c => c.Id == replyTo && c.TargetId == targetId && c.ReplyTo is null && !c.Resolved))
            throw new InvalidOperationException("批注已解决或不属于此对象。");
        var item = new DiagramComment(Guid.NewGuid(), targetId, author, text, createdAt.ToUniversalTime(), replyTo);
        return WithPage(document, page with { Comments = page.Comments.Add(item) });
    }

    public static DiagramDocument SetCommentResolved(DiagramDocument document, Guid pageId, Guid threadId, bool resolved)
    {
        var page = Page(document, pageId);
        var root = page.Comments.FirstOrDefault(c => c.Id == threadId && c.ReplyTo is null) ??
            throw new ArgumentException("找不到此批注。", nameof(threadId));
        if (root.Resolved == resolved) return document;
        return WithPage(document, page with { Comments = page.Comments.Replace(root, root with { Resolved = resolved }) });
    }

    /// <summary>Compares visible objects by stable identity, including inherited styles, routed geometry and comment threads.</summary>
    public static ImmutableArray<DiagramDifference> ComparePage(DiagramDocument before, DiagramDocument after, Guid pageId,
        CancellationToken token = default)
    {
        if (before.Id != after.Id) throw new InvalidOperationException("只能比较同一图示的不同版本。");
        var a = GetScene(before, pageId, token: token);
        var b = GetScene(after, pageId, token: token);
        var changes = ImmutableArray.CreateBuilder<DiagramDifference>();
        var oldShapes = a.Figures.ToDictionary(x => x.Shape.Id);
        var oldLines = a.Routes.ToDictionary(x => x.Connector.Id);
        foreach (var figure in b.Figures)
        {
            token.ThrowIfCancellationRequested();
            var item = figure.Shape;
            if (!oldShapes.Remove(item.Id, out var prior))
                Add(item.Id, DiagramChangeKind.Added);
            else
            {
                var old = prior.Shape;
                if (old.X != item.X || old.Y != item.Y) Add(item.Id, DiagramChangeKind.Moved);
                if (old with { X = item.X, Y = item.Y, Fields = item.Fields, SourceFormulas = item.SourceFormulas } != item ||
                    !old.Fields.SequenceEqual(item.Fields) || !old.SourceFormulas.SequenceEqual(item.SourceFormulas) ||
                    prior.Bounds.Width != figure.Bounds.Width || prior.Bounds.Height != figure.Bounds.Height ||
                    prior.Master.Symbol != figure.Master.Symbol || prior.Fill != figure.Fill || prior.Stroke != figure.Stroke ||
                    prior.Ink != figure.Ink) Add(item.Id, DiagramChangeKind.Modified);
            }
        }
        foreach (var edge in b.Routes)
        {
            token.ThrowIfCancellationRequested();
            var item = edge.Connector;
            if (!oldLines.Remove(item.Id, out var prior)) Add(item.Id, DiagramChangeKind.Added);
            else if (prior.Connector with { Waypoints = item.Waypoints } != item ||
                     !prior.Connector.Waypoints.SequenceEqual(item.Waypoints) || !edge.Points.SequenceEqual(prior.Points) ||
                     !edge.Crossings.SequenceEqual(prior.Crossings)) Add(item.Id, DiagramChangeKind.Modified);
        }
        foreach (var id in oldShapes.Keys.Concat(oldLines.Keys)) Add(id, DiagramChangeKind.Removed);
        var previous = a.Page.Comments.ToDictionary(c => c.Id);
        var seen = new HashSet<Guid>();
        foreach (var item in b.Page.Comments)
            if ((!previous.Remove(item.Id, out var prior) || item != prior) && seen.Add(item.TargetId))
                Add(item.TargetId, DiagramChangeKind.Comment);
        foreach (var item in previous.Values)
            if (seen.Add(item.TargetId)) Add(item.TargetId, DiagramChangeKind.Comment);
        return changes.ToImmutable();

        void Add(Guid id, DiagramChangeKind kind) => changes.Add(new(pageId, id, kind));
    }

    /// <summary>Exports only the printable scene of one page, omitting data fields, formulas, notes and unused stencils.</summary>
    public static DiagramDocument CreateReviewCopy(DiagramDocument document, Guid pageId, CancellationToken token = default)
    {
        var scene = GetScene(document, pageId, DiagramTarget.Print, token);
        var page = scene.Page;
        var masters = scene.Figures.Select(x => x.Master).DistinctBy(x => x.Id).ToList();
        if (masters.Count == 0) masters.Add(document.Masters[0]);
        var sanitizedMasters = masters.Select((master, i) => new DiagramMaster(master.Id, $"形状 {i + 1}",
            master.Symbol, 100, 50, "#F1F5FA", "#57687F", "#304562", "评审")).ToImmutableArray();
        var layers = page.Layers.Where(layer => layer.Visible && layer.Printable)
            .Select((layer, i) => layer with { Name = $"图层 {i + 1}" }).ToImmutableArray();
        if (layers.IsEmpty) layers = [new(page.Layers[0].Id, "图层 1")];
        var shapes = scene.Figures.Select((figure, i) => new DiagramShape(figure.Shape.Id, figure.Shape.LayerId, figure.Master.Id,
            figure.Bounds.X, figure.Bounds.Y, figure.Shape.Label)
        {
            IsContainer = figure.Shape.IsContainer, Fill = figure.Fill, Stroke = figure.Stroke, Ink = figure.Ink,
            SheetId = i + 1, Width = figure.Bounds.Width, Height = figure.Bounds.Height
        }).ToImmutableArray();
        var approved = new DiagramPage(page.Id, "评审页", page.Width, page.Height, layers, shapes,
            [.. scene.Routes.Select(r => r.Connector)]) { Scale = page.Scale, Paper = page.Paper, LastSheetId = shapes.Length };
        var copy = new DiagramDocument(document.Id, "图示评审", sanitizedMasters, [approved], document.Revision);
        Validate(copy, token);
        return copy;
    }

    /// <summary>
    /// Compare a returned drawing to a trusted issued copy, then merge only granted changes into the current local revision.
    /// Grants and the baseline come from the host, never from the submitted file. Any conflict blocks the entire draft.
    /// </summary>
    public static DiagramReviewPlan PlanReview(DiagramDocument issued, DiagramDocument current, DiagramDocument submitted,
        DiagramReviewAccess access = DiagramReviewAccess.CommentsOnly, CancellationToken token = default)
    {
        if (!Enum.IsDefined(access)) throw new ArgumentOutOfRangeException(nameof(access));
        Validate(issued, token);
        Validate(current, token);
        Validate(submitted, token);
        if (issued.Id != current.Id || submitted.Id != current.Id || issued.Pages.Length != 1 || submitted.Pages.Length != 1 ||
            issued.Pages[0].Id != submitted.Pages[0].Id || !issued.Pages[0].Comments.IsEmpty || current.Revision < issued.Revision ||
            submitted.Revision < issued.Revision)
            throw new InvalidOperationException("请使用同一份已发出的评审页和对应的返回文件。");
        var original = issued.Pages[0];
        var received = submitted.Pages[0];
        var local = Page(current, original.Id);
        var conflicts = ImmutableArray.CreateBuilder<DiagramIssue>();
        var planned = ImmutableArray.CreateBuilder<DiagramDifference>();
        if (original.Shapes.Length != received.Shapes.Length) return Denied();

        var edits = local.Shapes.ToBuilder();
        var normalized = received.Shapes.ToBuilder();
        var indices = local.Shapes.Select((item, index) => (item.Id, index)).ToDictionary(x => x.Id, x => x.index);
        var locked = local.Layers.Where(x => x.Locked).Select(x => x.Id).ToHashSet();
        var printable = GetScene(current, local.Id, DiagramTarget.Print, token);
        var visible = printable.Figures.Select(x => x.Shape.Id).Concat(printable.Routes.Select(r => r.Connector.Id)).Append(local.Id).ToHashSet();
        var masters = current.Masters.ToDictionary(x => x.Id);
        var area = LaneArea(current, local);
        for (int i = 0; i < original.Shapes.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var start = original.Shapes[i];
            var next = received.Shapes[i];
            if (next.Id != start.Id) return Denied();
            if (next.X == start.X && next.Y == start.Y) continue;
            normalized[i] = next with { X = start.X, Y = start.Y };
            if (access != DiagramReviewAccess.CommentsAndPositions)
            {
                conflicts.Add(new("REVIEW_PERMISSION", next.Id, "只允许新增批注，返回文件中包含形状移动。"));
                continue;
            }
            if (!indices.TryGetValue(next.Id, out int position) || !visible.Contains(next.Id))
            {
                conflicts.Add(new("REVIEW_REMOVED", next.Id, "本地已删除或隐藏该形状。"));
                continue;
            }
            var own = edits[position];
            if (own.X == next.X && own.Y == next.Y) continue;
            if (locked.Contains(own.LayerId) || own.IsContainer)
                conflicts.Add(new("REVIEW_LOCKED", own.Id, "不能通过评审移动锁定形状或泳道。"));
            else if (own.X != start.X || own.Y != start.Y)
                conflicts.Add(new("REVIEW_CONCURRENT_MOVE", own.Id, "双方移动了同一个形状，请确认保留的位置。"));
            else
            {
                var geometry = Resolve(own, masters[own.MasterId]).Bounds;
                var moved = MoveBounds(geometry, area(geometry), new(next.X, next.Y), 0);
                if (moved.X != next.X || moved.Y != next.Y)
                    conflicts.Add(new("REVIEW_OUTSIDE", own.Id, "形状移动超出了当前泳道或页面。"));
                else
                {
                    edits[position] = own with { X = next.X, Y = next.Y };
                    planned.Add(new(local.Id, own.Id, DiagramChangeKind.Moved));
                }
            }
        }
        // Compare the full serialization with just the allowed properties projected away.
        // This also catches changes to fields introduced in later schema revisions.
        var unedited = submitted with
        {
            Revision = issued.Revision,
            Pages = [received with { Comments = [], Shapes = normalized.ToImmutable() }]
        };
        if (!Serialize(issued, token).AsSpan().SequenceEqual(Serialize(unedited, token))) return Denied();
        var comments = local.Comments.ToBuilder();
        var existing = local.Comments.ToDictionary(c => c.Id);
        foreach (var comment in received.Comments)
        {
            token.ThrowIfCancellationRequested();
            if (existing.TryGetValue(comment.Id, out var old))
            {
                if (comment != old) conflicts.Add(new("REVIEW_COMMENT", comment.TargetId, "双方的同一条批注内容不一致。"));
                continue;
            }
            if (!visible.Contains(comment.TargetId))
            {
                conflicts.Add(new("REVIEW_REMOVED", comment.TargetId, "批注对应的对象已删除或隐藏。"));
                continue;
            }
            comments.Add(comment);
            planned.Add(new(local.Id, comment.TargetId, DiagramChangeKind.Comment, comment.Id));
        }
        if (conflicts.Count != 0 || planned.Count == 0) return new(current, [], conflicts.ToImmutable());
        var draft = WithPage(current, local with
        {
            Shapes = edits.ToImmutable(),
            Comments = [.. comments.OrderBy(c => c.CreatedUtc).ThenBy(c => c.Id)]
        });
        return new(draft, planned.ToImmutable(), []);

        DiagramReviewPlan Denied() => new(current, [],
            [new("REVIEW_UNSUPPORTED", local.Id, "返回文件包含新增、删除、样式或结构变化，未合并任何更改。")]);
    }
}
