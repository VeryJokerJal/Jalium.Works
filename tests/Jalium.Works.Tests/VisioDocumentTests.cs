using System.Text;
using Jalium.Works.Visio;

namespace Jalium.Works.Tests;

public sealed class VisioDocumentTests
{
    [Theory]
    [InlineData(DiagramTemplate.Blank)]
    [InlineData(DiagramTemplate.Flowchart)]
    [InlineData(DiagramTemplate.Organization)]
    [InlineData(DiagramTemplate.Swimlane)]
    [InlineData(DiagramTemplate.ClassDiagram)]
    [InlineData(DiagramTemplate.Network)]
    [InlineData(DiagramTemplate.FloorPlan)]
    public void BuiltInDrawingsArePortableDocuments(DiagramTemplate kind)
    {
        var doc = VisioSdk.Create("工作图", kind);
        var bytes = VisioSdk.Serialize(doc);
        var copy = VisioSdk.Deserialize(bytes);
        Assert.Equal(bytes, VisioSdk.Serialize(copy));
        Assert.Equal(doc.Id, copy.Id);
        var page = Assert.Single(copy.Pages);
        if (kind != DiagramTemplate.Blank) Assert.NotEmpty(page.Shapes);
        var scene = VisioSdk.GetScene(copy, page.Id);
        Assert.Empty(scene.Issues);
        Assert.Equal(page.Connectors.Length, scene.Routes.Length);
        Assert.All(scene.Routes, route => Assert.True(route.Points.Length >= 2));
        Assert.Equal(kind == DiagramTemplate.FloorPlan ? 1270 : 25.4, page.Millimeters(72), 6);
        Assert.All(page.Connectors, edge =>
        {
            Assert.Contains(page.Shapes, node => node.Id == edge.From.ShapeId);
            Assert.Contains(page.Shapes, node => node.Id == edge.To.ShapeId);
        });
    }

    [Fact]
    public async Task MastersRefreshInstancesAcrossPagesExceptOverriddenProperties()
    {
        var basis = VisioSdk.Create("采购", DiagramTemplate.Flowchart);
        var first = basis.Pages[0];
        var second = VisioSdk.CreatePage("分支", basis.Masters, DiagramTemplate.Flowchart);
        var index = first.Shapes.IndexOf(first.Shapes.Single(shape => shape.Label == "核对预算"));
        var original = first.Shapes[index];
        var changed = original with { Width = 142, Fill = "#EEEEFF" };
        var doc = basis with { Pages = [first with { Shapes = first.Shapes.SetItem(index, changed) }, second] };
        var session = VisioSdk.FromDocument(doc);
        var master = doc.Masters.Single(item => item.Id == original.MasterId);
        var replacement = master with { Fill = "#FFEEDD", Width = 136, Ink = "#3F2019" };
        var next = await session.ApplyAsync(doc with { Masters = doc.Masters.Replace(master, replacement) });
        var local = VisioSdk.Resolve(next.Pages[0].Shapes[index], replacement);
        var inherited = VisioSdk.Resolve(next.Pages[1].Shapes[index], replacement);
        Assert.Equal(142, local.Bounds.Width);
        Assert.Equal("#EEEEFF", local.Fill);
        Assert.Equal("#3F2019", local.Ink);
        Assert.Equal(136, inherited.Bounds.Width);
        Assert.Equal("#FFEEDD", inherited.Fill);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ApplyAsync(doc));
        Assert.Equal(1, session.Current.Revision);
        var undo = await session.UndoAsync(next.Revision);
        Assert.Equal(master, undo.Masters.Single(item => item.Id == master.Id));
        Assert.Equal(2, undo.Revision);
        Assert.Equal(3, (await session.RedoAsync(undo.Revision)).Revision);
    }

    [Fact]
    public async Task LockedLayersGuardAgainstIndirectAndPartialWrites()
    {
        var doc = VisioSdk.Create("泳道", DiagramTemplate.Swimlane);
        var session = VisioSdk.FromDocument(doc);
        var page = doc.Pages[0];
        var item = page.Shapes[0];
        var master = doc.Masters.Single(m => m.Id == item.MasterId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ApplyAsync(doc with
        {
            Name = "更名",
            Pages = [page with
            {
                Shapes = page.Shapes.SetItem(0, item with { Label = "变化" }),
                Layers = page.Layers.SetItem(0, page.Layers[0] with { Locked = false })
            }]
        }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ApplyAsync(doc with
            { Masters = doc.Masters.Replace(master, master with { Stroke = "#CC3300" }) }));
        await Assert.ThrowsAsync<InvalidDataException>(() => session.ApplyAsync(doc with
            { Pages = [page with { Shapes = page.Shapes.RemoveAt(page.Shapes.Length - 1) }] }));
        Assert.Same(doc, session.Current);
        Assert.False(session.CanUndo);
    }

    [Fact]
    public async Task SaveConflictAndCancellationDoNotAdvanceHistoryOrLeaveStagingFiles()
    {
        string folder = Path.Combine(Path.GetTempPath(), $"works-diagram-{Guid.NewGuid():N}");
        string path = Path.Combine(folder, "采购.jdiagram");
        try
        {
            var one = await VisioSdk.OpenOrCreateAsync(path, "采购", DiagramTemplate.Flowchart);
            var first = await one.ApplyAsync(one.Current with { Name = "复核" });
            var two = await VisioSdk.OpenAsync(path);
            var next = await one.ApplyAsync(first with { Name = "签发" });
            await Assert.ThrowsAsync<IOException>(() => two.ApplyAsync(two.Current with { Name = "过期" }));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => one.UndoAsync(next.Revision, new CancellationToken(true)));
            Assert.False(two.CanUndo);
            Assert.Equal("复核", two.Current.Name);
            Assert.Equal("签发", (await VisioSdk.OpenAsync(path)).Current.Name);
            Assert.Equal("复核", (await one.UndoAsync(next.Revision)).Name);
            Assert.Equal("复核", (await VisioSdk.OpenAsync(path)).Current.Name);
            Assert.Single(Directory.GetFiles(folder));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(folder)) Directory.Delete(folder);
        }
    }

    [Fact]
    public void DamagedReferencesNonFinitePositionsAndUnknownFieldsAreRejected()
    {
        var doc = VisioSdk.Create("网络", DiagramTemplate.Network);
        var page = doc.Pages[0];
        var first = page.Shapes[0];
        foreach (var invalid in new[] { first with { X = double.NaN }, first with { Y = -1 },
            first with { MasterId = Guid.NewGuid() }, first with { Fill = "url(example)" }, first with { Label = "\u0001" } })
            Assert.Throws<InvalidDataException>(() => VisioSdk.Validate(doc with
                { Pages = [page with { Shapes = page.Shapes.SetItem(0, invalid) }] }));
        var raw = Encoding.UTF8.GetString(VisioSdk.Serialize(doc));
        Assert.Throws<InvalidDataException>(() => VisioSdk.Deserialize(Encoding.UTF8.GetBytes("{\"future\":1," + raw[1..])));
    }
}
