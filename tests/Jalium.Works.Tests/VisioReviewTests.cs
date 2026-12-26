using System.Text;
using System.Text.Json.Nodes;
using Jalium.Works.Visio;

namespace Jalium.Works.Tests;

public sealed class VisioReviewTests
{
    private static readonly DateTimeOffset At = new(2026, 8, 9, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ThreadsAreStableAcrossSaveResolveDeleteAndUndo()
    {
        var doc = VisioSdk.Create("评审", DiagramTemplate.Flowchart);
        var p = doc.Pages[0];
        var item = p.Connectors[0];
        doc = VisioSdk.AddComment(doc, p.Id, item.Id, "张颖", "请核对这一步", At);
        var root = doc.Pages[0].Comments.Single();
        doc = VisioSdk.AddComment(doc, p.Id, item.Id, "张伟", "已核对", At.AddMinutes(2), root.Id);
        var copy = RoundTrip(doc);
        Assert.Empty(VisioSdk.ComparePage(doc, copy, p.Id));
        Assert.Equal(root.Id, copy.Pages[0].Comments[1].ReplyTo);
        var session = VisioSdk.FromDocument(copy);
        var resolved = await session.ApplyAsync(VisioSdk.SetCommentResolved(copy, p.Id, root.Id, true));
        Assert.Throws<InvalidOperationException>(() => VisioSdk.AddComment(resolved, p.Id, item.Id, "林", "回复", At, root.Id));
        Assert.Throws<InvalidOperationException>(() => VisioSdk.AddComment(doc, p.Id, item.From.ShapeId, "林", "错位", At, root.Id));
        var deleted = await session.ApplyAsync(VisioSdk.Remove(resolved, p.Id, item.From.ShapeId));
        Assert.All(deleted.Pages[0].Comments, c => Assert.Equal(p.Id, c.TargetId));
        var back = await session.UndoAsync(deleted.Revision);
        Assert.All(back.Pages[0].Comments, c => Assert.Equal(item.Id, c.TargetId));
        Assert.True(back.Pages[0].Comments[0].Resolved);
        Assert.DoesNotContain("已核对", Encoding.UTF8.GetString(VisioSdk.RenderSvg(back, p.Id)));
    }

    [Fact]
    public void AReviewCopyIncludesOnlyTheChosenPrintablePageAndItsRenderedStyles()
    {
        var doc = VisioSdk.AddPage(VisioSdk.Create("internal title", DiagramTemplate.Flowchart), "other page", DiagramTemplate.Network);
        var p = doc.Pages[0];
        var internalLayer = new DiagramLayer(Guid.NewGuid(), "private layer", Printable: false);
        var visible = p.Shapes[0] with { Fields = [new("internal metric", "83")], Indicator = new("internal metric", 50, 80),
            WidthFormula = "=80+10", Width = 90 };
        var hidden = p.Shapes[1] with { Label = "never displayed", LayerId = internalLayer.Id };
        doc = VisioSdk.WithLayer(doc, p.Id, internalLayer);
        doc = VisioSdk.WithShape(VisioSdk.WithShape(doc, p.Id, visible), p.Id, hidden);
        doc = VisioSdk.AddComment(doc, p.Id, visible.Id, "internal author", "confidential", At);
        var snapshot = RoundTrip(VisioSdk.CreateReviewCopy(doc, p.Id));
        var page = Assert.Single(snapshot.Pages);
        Assert.Empty(page.Comments);
        Assert.DoesNotContain(page.Shapes, s => s.Id == hidden.Id);
        Assert.DoesNotContain(page.Connectors, line => line.From.ShapeId == hidden.Id || line.To.ShapeId == hidden.Id);
        var item = page.Shapes.Single(s => s.Id == visible.Id);
        Assert.Empty(item.Fields);
        Assert.Null(item.Indicator);
        Assert.Null(item.WidthFormula);
        Assert.Equal(90, item.Width);
        Assert.Equal("#DDF4ED", item.Fill);
        string content = Encoding.UTF8.GetString(VisioSdk.Serialize(snapshot));
        foreach (string excluded in new[] { "internal", "other page", "private layer", "never displayed", "confidential" })
            Assert.DoesNotContain(excluded, content);
    }

    [Fact]
    public async Task MovingSeparateEndsOfAConnectorConvergesWithoutCopyingComputedPaths()
    {
        var doc = VisioSdk.Create("流程", DiagramTemplate.Flowchart);
        var p = doc.Pages[0];
        var edge = p.Connectors[0];
        var baseline = VisioSdk.CreateReviewCopy(doc, p.Id);
        var a = VisioSdk.Move(doc, p.Id, edge.From.ShapeId, new(35, 154));
        var b = VisioSdk.Move(baseline, p.Id, edge.To.ShapeId, new(240, 284));
        b = VisioSdk.AddComment(b, p.Id, edge.Id, "陈", "请看新路线", At);
        var denied = VisioSdk.PlanReview(baseline, a, RoundTrip(b));
        Assert.False(denied.CanApply);
        Assert.Same(a, denied.Draft);
        Assert.Contains(denied.Conflicts, x => x.Code == "REVIEW_PERMISSION");

        var plan = VisioSdk.PlanReview(baseline, a, RoundTrip(b), DiagramReviewAccess.CommentsAndPositions);
        Assert.True(plan.CanApply);
        Assert.Contains(plan.Changes, x => x.TargetId == edge.To.ShapeId && x.Kind == DiagramChangeKind.Moved);
        var session = VisioSdk.FromDocument(a);
        var both = await session.ApplyAsync(plan.Draft);
        var combined = both.Pages[0];
        Assert.Equal(35, combined.Shapes[0].X);
        Assert.Equal(284, combined.Shapes[1].Y);
        Assert.Equal(edge, combined.Connectors[0]);
        Assert.Single(combined.Comments);
        var diff = VisioSdk.ComparePage(doc, both, p.Id);
        Assert.Contains(diff, d => d.Kind == DiagramChangeKind.Modified && d.TargetId == edge.Id);
        Assert.Equal(2, diff.Count(d => d.Kind == DiagramChangeKind.Moved));
        var repeated = VisioSdk.PlanReview(baseline, both, RoundTrip(b), DiagramReviewAccess.CommentsAndPositions);
        Assert.False(repeated.CanApply);
        Assert.Empty(repeated.Conflicts);
        var reverse = VisioSdk.PlanReview(baseline, VisioSdk.Move(doc, p.Id, edge.To.ShapeId, new(240, 284)),
            VisioSdk.Move(baseline, p.Id, edge.From.ShapeId, new(35, 154)), DiagramReviewAccess.CommentsAndPositions);
        Assert.Equal(VisioSdk.GetScene(both, p.Id).Routes[0].Points.ToArray(),
            VisioSdk.GetScene(reverse.Draft, p.Id).Routes[0].Points.ToArray());
        Assert.Equal(a.Pages[0], (await session.UndoAsync(both.Revision)).Pages[0]);
    }

    [Fact]
    public void ConcurrentMovesAndUnauthorizedChangesNeverPartiallyApply()
    {
        var doc = VisioSdk.Create("冲突", DiagramTemplate.Flowchart);
        var p = doc.Pages[0];
        var shape = p.Shapes[0];
        var copy = VisioSdk.CreateReviewCopy(doc, p.Id);
        var moved = VisioSdk.AddComment(VisioSdk.Move(copy, p.Id, shape.Id, new(10, 100)), p.Id, shape.Id, "评审", "请注意", At);
        var local = VisioSdk.Move(doc, p.Id, shape.Id, new(40, 105));
        var denied = VisioSdk.PlanReview(copy, local, moved, DiagramReviewAccess.CommentsAndPositions);
        Assert.False(denied.CanApply);
        Assert.Same(local, denied.Draft);
        Assert.Equal("REVIEW_CONCURRENT_MOVE", Assert.Single(denied.Conflicts).Code);
        var hidden = VisioSdk.WithLayer(doc, p.Id, p.Layers[0] with { Visible = false });
        var locked = VisioSdk.WithLayer(doc, p.Id, p.Layers[0] with { Locked = true });
        Assert.False(VisioSdk.PlanReview(copy, hidden, moved, DiagramReviewAccess.CommentsAndPositions).CanApply);
        Assert.False(VisioSdk.PlanReview(copy, locked, moved, DiagramReviewAccess.CommentsAndPositions).CanApply);
        var changed = VisioSdk.WithShape(moved, p.Id, moved.Pages[0].Shapes[0] with { Label = "篡改标题" });
        Assert.Equal("REVIEW_UNSUPPORTED", Assert.Single(VisioSdk.PlanReview(copy, doc, changed,
            DiagramReviewAccess.CommentsAndPositions).Conflicts).Code);
        var noteOnly = VisioSdk.AddComment(copy, p.Id, p.Id, "评审", "通过", At);
        Assert.True(VisioSdk.PlanReview(copy, doc, noteOnly).CanApply);
        Assert.Throws<InvalidOperationException>(() => VisioSdk.PlanReview(copy, doc, noteOnly with { Id = Guid.NewGuid() }));
        Assert.Throws<OperationCanceledException>(() => VisioSdk.PlanReview(copy, local, moved, token: new(true)));
    }

    [Fact]
    public void PreviouslySavedDrawingsHaveEmptyThreads()
    {
        var json = JsonNode.Parse(VisioSdk.Serialize(VisioSdk.Create("旧版", DiagramTemplate.Flowchart)))!;
        Assert.True(json["pages"]![0]!.AsObject().Remove("comments"));
        var previous = VisioSdk.Deserialize(Encoding.UTF8.GetBytes(json.ToJsonString()));
        Assert.True(previous.Pages[0].Comments.IsEmpty);
        Assert.NotEmpty(VisioSdk.Serialize(previous));
    }

    private static DiagramDocument RoundTrip(DiagramDocument doc) => VisioSdk.Deserialize(VisioSdk.Serialize(doc));
}
