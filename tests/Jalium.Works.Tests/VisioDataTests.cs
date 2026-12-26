using System.Text;
using Jalium.Works.Visio;

namespace Jalium.Works.Tests;

public sealed class VisioDataTests
{
    private static readonly DateTimeOffset At = new(2026, 1, 2, 9, 0, 0, TimeSpan.FromHours(8));

    [Fact]
    public async Task MappingUsesNamedColumnsAndExactIdentifiersAcrossRowAndColumnReordering()
    {
        var source = DiagramTable.Parse("采购.csv", "\uFEFF编号,数量,备注\r\n001,4,\"华北,一组\"\r\n002,8,\"二组\"\"计划\"\"\"\r\n");
        Assert.True(source.TryGetValue("002", "备注", out string quoted));
        Assert.Equal("二组\"计划\"", quoted);
        Assert.False(source.TryGetValue("1", "数量", out _));
        var doc = VisioSdk.Create("采购", DiagramTemplate.Flowchart);
        var p = doc.Pages[0];
        var f = p.Shapes[1] with { WidthFormula = "=Prop.件数 * 20", Indicator = new("件数", 5, 7) };
        var linked = VisioSdk.BindField(VisioSdk.WithShape(doc, p.Id, f), p.Id, f.Id, "件数", source, "001", "数量", At);
        var session = VisioSdk.FromDocument(doc);
        var first = await session.ApplyAsync(linked);
        Assert.Equal(80, first.Pages[0].Shapes[1].Width);
        Assert.Equal("#FDE9E5", VisioSdk.GetScene(first, p.Id).Figures.Single(item => item.Shape.Id == f.Id).Fill);
        Assert.Throws<InvalidOperationException>(() => VisioSdk.BindField(first, p.Id, f.Id, "件数", source, "002", "数量", At));
        var updated = DiagramTable.Parse("采购.csv", "数量,编号,备注\n3,002,二组\n7,001,一组", keyColumn: "编号");
        var changes = VisioSdk.RefreshData(first, source.Source, updated, At.AddHours(2));
        Assert.Equal(1, changes.Refreshed);
        Assert.Empty(changes.Issues);
        var second = await session.ApplyAsync(changes.Draft);
        Assert.Equal(140, second.Pages[0].Shapes[1].Width);
        var item = second.Pages[0].Shapes[1].Fields.Single();
        Assert.Equal("7", item.Value);
        Assert.Equal(At.AddHours(2), item.Link!.RefreshedUtc);
        Assert.Equal(TimeSpan.Zero, item.Link.RefreshedUtc.Offset);
        Assert.Equal("#DDF4ED", VisioSdk.GetScene(second, p.Id, DiagramTarget.Print).Figures.Single(x => x.Shape.Id == f.Id).Fill);
        string svg = Encoding.UTF8.GetString(VisioSdk.RenderSvg(second, p.Id));
        Assert.Contains("#DDF4ED", svg);
        Assert.DoesNotContain("采购.csv", svg);
        Assert.DoesNotContain("件数", svg);
        Assert.Throws<InvalidOperationException>(() => VisioSdk.RefreshData(second, source.Source, source, At));
        var before = await session.UndoAsync(second.Revision);
        Assert.Equal(80, before.Pages[0].Shapes[1].Width);
        Assert.Equal("4", before.Pages[0].Shapes[1].Fields.Single().Value);
    }

    [Fact]
    public void MissingConnectionsRetainValuesTimestampsAndDiagnosticTargetsAfterReopen()
    {
        var doc = VisioSdk.Create("产线", DiagramTemplate.Flowchart);
        var p = doc.Pages[0];
        var f = p.Shapes[0];
        var table = DiagramTable.Parse("生产", "工单\t产量\nA\t29", '\t');
        var saved = VisioSdk.BindField(doc, p.Id, f.Id, "数量", table, "A", "产量", At);
        var connection = new (DiagramTable? Table, DiagramLinkStatus Status)[]
        {
            (null, DiagramLinkStatus.Unavailable),
            (DiagramTable.Parse("生产", "工单,产量\nB,25"), DiagramLinkStatus.MissingRow),
            (DiagramTable.Parse("生产", "工单,季度\nA,2"), DiagramLinkStatus.MissingColumn),
            (DiagramTable.Parse("生产", "其它列,产量\nA,21"), DiagramLinkStatus.MissingColumn)
        };
        foreach (var (snapshot, status) in connection)
        {
            var result = VisioSdk.RefreshData(saved, table.Source, snapshot, At.AddDays(1));
            Assert.Equal(0, result.Refreshed);
            Assert.Equal("DATA_STALE", Assert.Single(result.Issues).Code);
            var copy = VisioSdk.Deserialize(VisioSdk.Serialize(result.Draft));
            var field = copy.Pages[0].Shapes[0].Fields.Single();
            Assert.Equal("29", field.Value);
            Assert.Equal(At, field.Link!.RefreshedUtc);
            Assert.Equal(status, field.Link.Status);
            Assert.Contains(VisioSdk.Inspect(copy, p.Id), i => i.Code == "DATA_STALE" && i.TargetId == f.Id);
            var restored = VisioSdk.RefreshData(copy, table.Source, table, At.AddDays(3));
            Assert.Equal(1, restored.Refreshed);
            Assert.Empty(restored.Issues);
            Assert.Equal(DiagramLinkStatus.Current, restored.Draft.Pages[0].Shapes[0].Fields[0].Link!.Status);
            var unlinked = VisioSdk.UnlinkField(copy, p.Id, f.Id, "数量");
            Assert.Equal(new DiagramField("数量", "29"), unlinked.Pages[0].Shapes[0].Fields.Single());
        }
        Assert.Throws<ArgumentException>(() => VisioSdk.RefreshData(saved, "另一来源", table, At.AddHours(4)));
        Assert.Throws<OperationCanceledException>(() => VisioSdk.RefreshData(saved, table.Source, null, At, new(true)));
    }

    [Fact]
    public void ARefreshSkipsLockedFieldsAndNeverExecutesCellText()
    {
        var src = DiagramTable.FromRows("台账", new IReadOnlyList<string>[] { new[] { "编号", "描述" }, new[] { "Y", "=1+2" } });
        var document = VisioSdk.Create("计划", DiagramTemplate.Organization);
        var page = document.Pages[0];
        var shape = page.Shapes[0] with { Indicator = new("描述", 10, 20) };
        var draft = VisioSdk.BindField(VisioSdk.WithShape(document, page.Id, shape), page.Id, shape.Id, "描述", src, "Y", "描述", At);
        Assert.Equal("=1+2", draft.Pages[0].Shapes[0].Fields[0].Value);
        Assert.Contains(VisioSdk.Inspect(draft, page.Id), i => i.Code == "DATA_INDICATOR");
        var locked = VisioSdk.WithLayer(draft, page.Id, page.Layers[0] with { Locked = true });
        var reload = VisioSdk.RefreshData(locked, src.Source, src, At.AddHours(1));
        Assert.Same(locked, reload.Draft);
        Assert.Equal("DATA_LOCKED", Assert.Single(reload.Issues).Code);
        Assert.Throws<InvalidDataException>(() => VisioSdk.WithShape(document, page.Id, shape with { Indicator = new("描述", 20, 10) }));
    }

    [Theory]
    [InlineData("名称,数量\nA,4\nA,5")]
    [InlineData("id,ID\nA,4")]
    [InlineData("编号,数量\n,5")]
    [InlineData("编号,数量\nA")]
    [InlineData("编号,数量\nA,5,6")]
    [InlineData("编号,数量\nA,\"未闭合")]
    [InlineData("编号,数量\n A,5")]
    public void RejectsAmbiguousOrMalformedTables(string text) =>
        Assert.Throws<InvalidDataException>(() => DiagramTable.Parse("表.csv", text));

    [Fact]
    public async Task TableReadsHaveASizeBoundAndDoNotStoreAnExternalFilePath()
    {
        string file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".tsv");
        try
        {
            await File.WriteAllTextAsync(file, "编号\t说明\r\nAB\t\"一行\n二行\"");
            var table = await DiagramTable.ReadAsync(file);
            Assert.Equal(Path.GetFileName(file), table.Source);
            Assert.Equal("一行\n二行", table.Rows[0][1]);
            Assert.Throws<InvalidDataException>(() => DiagramTable.Parse(file, "编号,数量\nA,4"));
            Assert.Throws<InvalidDataException>(() => DiagramTable.Parse("表", "id,value\nA," + new string('a', 2049)));
            await File.WriteAllBytesAsync(file, [0xff, 0xff, 0xff]);
            await Assert.ThrowsAsync<InvalidDataException>(() => DiagramTable.ReadAsync(file));
            using (var big = File.Create(file)) big.SetLength(4 * 1024 * 1024 + 1);
            await Assert.ThrowsAsync<InvalidDataException>(() => DiagramTable.ReadAsync(file));
        }
        finally { File.Delete(file); }
    }
}
