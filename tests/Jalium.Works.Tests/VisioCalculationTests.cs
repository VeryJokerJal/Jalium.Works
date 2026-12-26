using Jalium.Works.Visio;

namespace Jalium.Works.Tests;

public sealed class VisioCalculationTests
{
    [Fact]
    public async Task FieldsDriveDimensionsAcrossShapesInOneRevisionWithObservableDependencies()
    {
        var doc = VisioSdk.Create("数据", DiagramTemplate.Flowchart);
        var p = doc.Pages[0];
        var a = p.Shapes[0] with { Fields = [new("数量", "3"), new("单价", "12.5"), new("金额", "0", "=Prop.数量 * Prop.单价.Value")] };
        var b = p.Shapes[1] with
        {
            WidthFormula = $"=MAX(1 in, 80+Sheet.{a.SheetId}!Prop.金额)",
            HeightFormula = "=ROUND(Width/2, 1)"
        };
        doc = VisioSdk.WithShape(VisioSdk.WithShape(doc, p.Id, a), p.Id, b);
        var evaluated = VisioSdk.Recalculate(doc);
        Assert.Empty(evaluated.Issues);
        Assert.Equal(3, evaluated.Changed.Length);
        Assert.Contains(new DiagramDependency(new(a.Id, "Prop.金额"), new(b.Id, "Width")), evaluated.Dependencies);
        Assert.Contains(new DiagramDependency(new(b.Id, "Width"), new(b.Id, "Height")), evaluated.Dependencies);
        Assert.Equal("37.5", evaluated.Draft.Pages[0].Shapes[0].Fields[2].Value);
        Assert.Equal(117.5, evaluated.Draft.Pages[0].Shapes[1].Width);
        Assert.Equal(58.8, evaluated.Draft.Pages[0].Shapes[1].Height);
        Assert.Same(evaluated.Draft, VisioSdk.Recalculate(evaluated.Draft).Draft);

        var session = VisioSdk.FromDocument(evaluated.Draft);
        var old = session.Current.Pages[0].Shapes[0];
        var draft = VisioSdk.WithShape(session.Current, p.Id, old with { Fields = old.Fields.SetItem(0, new("数量", "4")) });
        var changed = await session.ApplyAsync(draft);
        Assert.Equal(130, changed.Pages[0].Shapes[1].Width);
        Assert.Equal(65, changed.Pages[0].Shapes[1].Height);
        Assert.Equal(1, changed.Revision);
        Assert.Equal(117.5, (await session.UndoAsync(changed.Revision)).Pages[0].Shapes[1].Width);
        Assert.False(session.CanUndo);
    }

    [Fact]
    public void InvalidReferencesCyclesAndUnrecognizedFunctionsRetainCachesAcrossRoundTrips()
    {
        var doc = VisioSdk.Create("保留", DiagramTemplate.Organization);
        var p = doc.Pages[0];
        var a = p.Shapes[0] with
        {
            Width = 140, WidthFormula = "=Height", HeightFormula = "=Width",
            Fields = [new("报表", "暂存", "=IMPORT(7)"), new("旧值", "18", "=Sheet.999!Width"),
                new("零", "5", "=1/0"), new("绝对", "0", "=ABS(-3)+SQRT(16) + 2^3")]
        };
        doc = VisioSdk.WithShape(doc, p.Id, a);
        var result = VisioSdk.Recalculate(doc);
        Assert.Equal(2, result.Issues.Count(i => i.Code == "FORMULA_CYCLE"));
        Assert.Contains(result.Issues, i => i.Code == "FORMULA_REFERENCE" && i.TargetId == a.Id);
        Assert.Equal(2, result.Issues.Count(i => i.Code == "FORMULA_UNSUPPORTED"));
        var copy = VisioSdk.Deserialize(VisioSdk.Serialize(result.Draft));
        var shape = copy.Pages[0].Shapes[0];
        Assert.Equal(140, shape.Width);
        Assert.Null(shape.Height);
        Assert.Equal("=Height", shape.WidthFormula);
        Assert.Equal(a.Fields[0], shape.Fields[0]);
        Assert.Equal(a.Fields[1], shape.Fields[1]);
        Assert.Equal(a.Fields[2], shape.Fields[2]);
        Assert.Equal("15", shape.Fields[3].Value);
    }

    [Fact]
    public void DeletedReferencesDoNotBindToNewNodesAndFieldsCannotEscapeThePage()
    {
        var doc = VisioSdk.Create("编号", DiagramTemplate.Flowchart);
        var p = doc.Pages[0];
        var item = p.Shapes[^1];
        var first = p.Shapes[0] with { WidthFormula = $"=Sheet.{item.SheetId}!Width", HeightFormula = "=2000 mm" };
        var removed = VisioSdk.Remove(VisioSdk.WithShape(doc, p.Id, first), p.Id, item.Id);
        var replacement = item with { Id = Guid.NewGuid(), SheetId = 0 };
        var next = VisioSdk.WithShape(removed, p.Id, replacement);
        Assert.True(next.Pages[0].Shapes[^1].SheetId > item.SheetId);
        var calc = VisioSdk.Recalculate(next);
        Assert.Same(next, calc.Draft);
        Assert.Contains(calc.Issues, i => i.Code == "FORMULA_REFERENCE");
        Assert.Contains(calc.Issues, i => i.Code == "FORMULA_BOUNDS");
        Assert.Throws<InvalidOperationException>(() => VisioSdk.WithShape(removed, p.Id, replacement with { SheetId = item.SheetId }));
        Assert.Throws<OperationCanceledException>(() => VisioSdk.Recalculate(next, new(true)));
    }

    [Fact]
    public async Task IndirectFormulaChangesCannotOverwriteLockedInstances()
    {
        var doc = VisioSdk.Create("锁定", DiagramTemplate.Flowchart);
        var p = doc.Pages[0];
        var a = p.Shapes[0] with { Fields = [new("宽", "115")] };
        var layer = new DiagramLayer(Guid.NewGuid(), "固定");
        var b = p.Shapes[1] with { WidthFormula = "=Sheet.1!Prop.宽", LayerId = layer.Id };
        var draft = VisioSdk.WithShape(VisioSdk.WithShape(VisioSdk.WithLayer(doc, p.Id, layer), p.Id, a), p.Id, b);
        var session = VisioSdk.FromDocument(VisioSdk.WithLayer(VisioSdk.Recalculate(draft).Draft, p.Id, layer with { Locked = true }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ApplyAsync(
            VisioSdk.WithShape(session.Current, p.Id, a with { Fields = [new("宽", "150")] })));
        Assert.False(session.CanUndo);
        Assert.Equal(115, session.Current.Pages[0].Shapes[1].Width);
    }
}
