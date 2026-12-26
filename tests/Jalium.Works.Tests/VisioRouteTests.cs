using Jalium.Works.Visio;

namespace Jalium.Works.Tests;

public sealed class VisioRouteTests
{
    [Fact]
    public void OrthogonalBranchesPreferOneElbowWhenPortsArePerpendicular()
    {
        var document = VisioSdk.Create("审批", DiagramTemplate.Flowchart);
        var scene = VisioSdk.GetScene(document, document.Pages[0].Id);
        var branch = scene.Routes.Single(route => route.Connector.Label == "是");
        Assert.Equal(3, branch.Points.Length);
        Assert.Equal(branch.Points[0].X, branch.Points[1].X);
        Assert.Equal(branch.Points[1].Y, branch.Points[2].Y);
        Assert.True(branch.Points[2].X - branch.Points[1].X > 60);
    }

    [Fact]
    public async Task RoutesGoAroundAlternatingObstaclesAndRemainGluedAfterMoveAndUndo()
    {
        var (doc, p, a, b, edge) = Drawing();
        var first = a with { Id = Guid.NewGuid(), X = 240, Y = 0, Height = 325 };
        var second = a with { Id = Guid.NewGuid(), X = 500, Y = 142, Height = 374 };
        p = p with { Shapes = [a, b, first, second] };
        doc = doc with { Pages = [p] };
        var session = VisioSdk.FromDocument(doc);
        var initial = VisioSdk.GetScene(doc, p.Id);
        Assert.Empty(initial.Issues);
        var path = Assert.Single(initial.Routes);
        Assert.Equal(new DiagramPoint(136, 250), path.Points[0]);
        Assert.Equal(new DiagramPoint(790, 250), path.Points[^1]);
        Assert.Contains(path.Points, p => p.Y >= 331);
        Assert.Contains(path.Points, p => p.Y <= 136);
        CheckOrthogonal(path);
        for (int i = 1; i < path.Points.Length; i++)
        {
            var u = path.Points[i - 1];
            var v = path.Points[i];
            if (u.X == v.X) continue;
            if (Math.Min(u.X, v.X) < 356 && Math.Max(u.X, v.X) > 240) Assert.True(u.Y >= 331);
            if (Math.Min(u.X, v.X) < 616 && Math.Max(u.X, v.X) > 500) Assert.True(u.Y <= 136);
        }

        var next = await session.ApplyAsync(doc with { Pages = [p with { Shapes = p.Shapes.SetItem(1, b with { Y = 24 }) }] });
        var moved = Assert.Single(VisioSdk.GetScene(next, p.Id).Routes);
        Assert.Equal(edge, moved.Connector);
        Assert.Equal(new DiagramPoint(790, 54), moved.Points[^1]);
        CheckOrthogonal(moved);
        var undo = await session.UndoAsync(next.Revision);
        Assert.Equal(path.Points.ToArray(), Assert.Single(VisioSdk.GetScene(undo, p.Id).Routes).Points.ToArray());
    }

    [Fact]
    public void UserBendsStayOnTheirSegmentsAndObstructedHandlesAreReported()
    {
        var (doc, p, a, _, edge) = Drawing();
        var fixedPoint = new DiagramPoint(375, 153);
        var connection = edge with { Waypoints = [fixedPoint] };
        p = p with { Connectors = [connection] };
        var scene = VisioSdk.GetScene(doc with { Pages = [p] }, p.Id);
        var route = Assert.Single(scene.Routes);
        Assert.Empty(scene.Issues);
        CheckOrthogonal(route);
        Assert.True(route.Points.Zip(route.Points.Skip(1)).Any(pair =>
            pair.First.X == pair.Second.X && pair.First.X == fixedPoint.X &&
            (pair.First.Y - fixedPoint.Y) * (pair.Second.Y - fixedPoint.Y) <= 0 ||
            pair.First.Y == pair.Second.Y && pair.First.Y == fixedPoint.Y &&
            (pair.First.X - fixedPoint.X) * (pair.Second.X - fixedPoint.X) <= 0));

        var blocker = a with { Id = Guid.NewGuid(), X = 320, Y = 120 };
        var blocked = VisioSdk.GetScene(doc with { Pages = [p with { Shapes = p.Shapes.Add(blocker) }] }, p.Id);
        CheckOrthogonal(Assert.Single(blocked.Routes));
        Assert.Contains(blocked.Issues, item => item.TargetId == edge.Id && item.Code == "ROUTE_OBSTRUCTED");
        Assert.Equal(fixedPoint, Assert.Single(blocked.Routes.Single().Connector.Waypoints));
    }

    [Fact]
    public void AProperIntersectionJumpsExactlyOnceAndHiddenEndpointsSuppressTheEdge()
    {
        var (doc, p, a, b, edge) = Drawing();
        var layer = new DiagramLayer(Guid.NewGuid(), "辅助", Printable: false);
        var c = a with { Id = Guid.NewGuid(), X = 442, Y = 42, LayerId = layer.Id };
        var d = a with { Id = Guid.NewGuid(), X = 442, Y = 372 };
        var cross = new DiagramConnector(Guid.NewGuid(), a.LayerId, new(c.Id), new(d.Id));
        p = p with { Shapes = [a, b, c, d], Connectors = [edge, cross], Layers = p.Layers.Add(layer) };
        doc = doc with { Pages = [p] };
        var scene = VisioSdk.GetScene(doc, p.Id);
        Assert.Empty(scene.Issues);
        Assert.Empty(scene.Routes[0].Crossings);
        Assert.Equal(new DiagramPoint(500, 250), Assert.Single(scene.Routes[1].Crossings));
        var print = VisioSdk.GetScene(doc, p.Id, DiagramTarget.Print);
        Assert.Equal(edge, Assert.Single(print.Routes).Connector);
        Assert.DoesNotContain(print.Figures, f => f.Shape.Id == c.Id);
        var hidden = VisioSdk.GetScene(doc with { Pages = [p with { Layers = p.Layers.SetItem(1, layer with { Visible = false }) }] }, p.Id);
        Assert.Equal(edge, Assert.Single(hidden.Routes).Connector);
        var plain = VisioSdk.GetScene(doc with { Pages = [p with { Connectors = [edge, cross with { Jump = false }] }] }, p.Id);
        Assert.All(plain.Routes, route => Assert.Empty(route.Crossings));
    }

    [Fact]
    public void EdgeOfPageNeverSendsAnElbowOutsidePaperAndCancellationIsHonored()
    {
        var (doc, p, a, b, edge) = Drawing();
        p = p with { Shapes = [a with { X = 0 }, b], Connectors = [edge with { From = new(a.Id, DiagramPort.Left) }] };
        doc = doc with { Pages = [p] };
        var scene = VisioSdk.GetScene(doc, p.Id);
        Assert.All(Assert.Single(scene.Routes).Points, point =>
        {
            Assert.InRange(point.X, 0, p.Width);
            Assert.InRange(point.Y, 0, p.Height);
        });
        Assert.Contains(scene.Issues, issue => issue.TargetId == edge.Id);
        Assert.Throws<OperationCanceledException>(() => VisioSdk.GetScene(doc, p.Id, token: new(true)));
    }

    private static (DiagramDocument, DiagramPage, DiagramShape, DiagramShape, DiagramConnector) Drawing()
    {
        var doc = VisioSdk.Create("交通");
        var p = doc.Pages[0];
        var a = new DiagramShape(Guid.NewGuid(), p.Layers[0].Id, doc.Masters[0].Id, 20, 220, "起点") { Width = 116, Height = 60 };
        var b = a with { Id = Guid.NewGuid(), X = 790, Label = "终点" };
        var edge = new DiagramConnector(Guid.NewGuid(), a.LayerId, new(a.Id, DiagramPort.Right), new(b.Id, DiagramPort.Left));
        p = p with { Shapes = [a, b], Connectors = [edge] };
        return (doc with { Pages = [p] }, p, a, b, edge);
    }

    private static void CheckOrthogonal(DiagramRoute route)
    {
        for (int i = 1; i < route.Points.Length; i++)
        {
            var a = route.Points[i - 1];
            var b = route.Points[i];
            Assert.True(a.X == b.X ^ a.Y == b.Y);
        }
    }
}
