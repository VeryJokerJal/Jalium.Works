using Jalium.Works.Visio;

namespace Jalium.Works.Tests;

public sealed class VisioLayoutTests
{
    [Theory]
    [InlineData(DiagramTemplate.Organization, DiagramOrientation.TopToBottom)]
    [InlineData(DiagramTemplate.Flowchart, DiagramOrientation.LeftToRight)]
    [InlineData(DiagramTemplate.Network, DiagramOrientation.LeftToRight)]
    [InlineData(DiagramTemplate.Swimlane, DiagramOrientation.LeftToRight)]
    public async Task LayoutIsOneUndoableDraftWithUnchangedConnections(DiagramTemplate kind, DiagramOrientation direction)
    {
        var doc = VisioSdk.Create("布局", kind);
        var page = doc.Pages[0];
        var session = VisioSdk.FromDocument(doc);
        var plan = VisioSdk.PlanLayout(doc, page.Id, direction);
        Assert.True(plan.CanApply);
        Assert.Empty(plan.Issues);
        var next = await session.ApplyAsync(plan.Draft);
        Assert.Equal(1, next.Revision);
        Assert.Equal(page.Connectors, next.Pages[0].Connectors);
        Assert.DoesNotContain(VisioSdk.Inspect(next, page.Id), issue => issue.Code == "OVERLAP");
        Assert.Same(next, VisioSdk.PlanLayout(next, page.Id, direction).Draft);
        if (kind == DiagramTemplate.Swimlane)
        {
            foreach (var item in next.Pages[0].Shapes)
            {
                var old = page.Shapes.Single(s => s.Id == item.Id);
                if (item.LayerId == page.Layers[0].Id) Assert.Same(old, item);
                else
                {
                    Assert.True(item.X >= 134);
                    Assert.Equal((int)((old.Y - 45) / 142), (int)((item.Y - 45) / 142));
                }
            }
        }
        Assert.Equal(page, Assert.Single((await session.UndoAsync(next.Revision)).Pages));
        Assert.False(session.CanUndo);
    }

    [Fact]
    public void ARealCycleIsSelectedInsteadOfADownstreamLeafAndAnOversizedHierarchyDoesNotPartiallyApply()
    {
        var doc = VisioSdk.Create("组织", DiagramTemplate.Organization);
        var p = doc.Pages[0];
        var parent = p.Shapes[0];
        var child = p.Shapes[1];
        var cycle = new DiagramConnector(Guid.NewGuid(), child.LayerId, new(child.Id), new(parent.Id));
        var loop = VisioSdk.WithConnector(doc, p.Id, cycle);
        var plan = VisioSdk.PlanLayout(loop, p.Id);
        Assert.False(plan.CanApply);
        Assert.Same(loop, plan.Draft);
        Assert.Equal("LAYOUT_CYCLE", Assert.Single(plan.Issues).Code);
        Assert.Contains(plan.Issues.Single().TargetId, new[] { parent.Id, child.Id });

        var tall = VisioSdk.WithShape(doc, p.Id, parent with { Height = 365 });
        var blocked = VisioSdk.PlanLayout(tall, p.Id, DiagramOrientation.TopToBottom);
        Assert.False(blocked.CanApply);
        Assert.Equal("LAYOUT_SIZE", Assert.Single(blocked.Issues).Code);
        Assert.Same(tall, blocked.Draft);
    }

    [Fact]
    public void MotionRespectsGridLaneAndHeaderAndAlignmentWillNotSilentlyChangeLanes()
    {
        var doc = VisioSdk.Create("分区", DiagramTemplate.Swimlane);
        var p = doc.Pages[0];
        var first = p.Shapes.Single(s => s.Label == "收到订单");
        var next = VisioSdk.Move(doc, p.Id, first.Id, new(0, 900), 8);
        var moved = next.Pages[0].Shapes.Single(s => s.Id == first.Id);
        Assert.Equal(134, moved.X);
        Assert.Equal(133, moved.Y);
        var freed = VisioSdk.Move(next, p.Id, first.Id, new(191, 225), 8, keepInLane: false);
        var other = freed.Pages[0].Shapes.Single(s => s.Id == first.Id);
        Assert.Equal(192, other.X);
        Assert.Equal(224, other.Y);
        var box = p.Shapes.Single(s => s.Label == "备货");
        Assert.Throws<InvalidOperationException>(() => VisioSdk.Align(doc, p.Id, [box.Id, first.Id], DiagramAlignment.Top));
        var aligned = VisioSdk.Align(freed, p.Id, [box.Id, first.Id], DiagramAlignment.Top);
        Assert.Equal(box.Y, aligned.Pages[0].Shapes.Single(s => s.Id == first.Id).Y);
        Assert.Throws<ArgumentOutOfRangeException>(() => VisioSdk.Move(doc, p.Id, first.Id, new(double.NaN, 0)));
    }

    [Fact]
    public void LockedConnectionsBlockACascadeButMovingEndpointsKeepsTheirIdentity()
    {
        var doc = VisioSdk.Create("网络", DiagramTemplate.Network);
        var p = doc.Pages[0];
        var shape = p.Shapes[0];
        var edge = p.Connectors[0];
        var layer = new DiagramLayer(Guid.NewGuid(), "保护连线");
        var added = VisioSdk.WithLayer(doc, p.Id, layer);
        var changed = VisioSdk.WithConnector(added, p.Id, edge with { LayerId = layer.Id });
        var locked = VisioSdk.WithLayer(changed, p.Id, layer with { Locked = true });
        Assert.Throws<InvalidOperationException>(() => VisioSdk.Remove(locked, p.Id, shape.Id));
        Assert.Equal(edge.Id, VisioSdk.Move(locked, p.Id, shape.Id, new(100, 112)).Pages[0].Connectors[0].Id);
        var deleted = VisioSdk.Remove(changed, p.Id, shape.Id);
        Assert.DoesNotContain(deleted.Pages[0].Connectors, e => e.From.ShapeId == shape.Id || e.To.ShapeId == shape.Id);
        Assert.Equal(p.Shapes.Length - 1, deleted.Pages[0].Shapes.Length);
        Assert.Throws<ArgumentException>(() => VisioSdk.Remove(deleted, p.Id, shape.Id));
    }

    [Fact]
    public void CheckResultsLocateDuplicateConnectionsOverlapsAndIsolatedShapes()
    {
        var doc = VisioSdk.Create("验证", DiagramTemplate.Flowchart);
        var p = doc.Pages[0];
        var duplicate = p.Connectors[0] with { Id = Guid.NewGuid() };
        var extra = p.Shapes[0] with { Id = Guid.NewGuid(), SheetId = 0, Label = new string('形', 100) };
        var draft = VisioSdk.WithShape(VisioSdk.WithConnector(doc, p.Id, duplicate), p.Id, extra);
        var issues = VisioSdk.Inspect(draft, p.Id);
        Assert.Contains(issues, issue => issue.TargetId == duplicate.Id && issue.Code == "DUPLICATE_CONNECTION");
        Assert.Contains(issues, issue => issue.TargetId == extra.Id && issue.Code == "DISCONNECTED");
        Assert.Contains(issues, issue => issue.TargetId == extra.Id && issue.Code == "OVERLAP");
        Assert.Contains(issues, issue => issue.TargetId == extra.Id && issue.Code == "LABEL_CLIPPED");
    }
}
