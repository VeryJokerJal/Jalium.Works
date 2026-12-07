using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorkbookDataModelTests
{
    [Theory]
    [InlineData(Format.Xlsx)]
    [InlineData(Format.Works)]
    public async Task TypedModelSurvivesWithoutUsingGridRows(Format format)
    {
        int count = CellAddress.RowCount + 17;
        var keys = WorkbookModelColumn.Create("Id", WorkbookModelType.WholeNumber,
            Enumerable.Range(1, count).Select(value => WorkbookModelValue.FromInteger(value)), isKey: true);
        var amounts = WorkbookModelColumn.Create("Amount", WorkbookModelType.Currency,
            Enumerable.Repeat(WorkbookModelValue.FromCurrency(1.125m), count));
        var table = new WorkbookModelTable(Guid.NewGuid(), "Ledger", [keys, amounts]);
        var measure = new WorkbookModelMeasure(Guid.NewGuid(), table.Id, "Total", "SUM(Ledger[Amount])", "0.0000");
        var model = new WorkbookDataModel([table], [], [measure], []);
        await using var session = ExcelSdk.Create();
        ExcelSdk.SetDataModel(session, model);
        Assert.Empty(Assert.Single(ExcelSdk.GetDocument(session).Sheets).Cells);
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, format);
        output.Position = 0;
        await using var read = await ExcelSdk.OpenAsync(output, new WorksOpenOptions("Ledger" + DocumentStore.Extension(format)));
        var restored = Assert.Single(ExcelSdk.GetDataModel(read).Tables);
        Assert.DoesNotContain(read.Compatibility, notice => notice.Code == "OOXML-EMBEDDED" ||
            notice.Code == "OOXML-PART" && notice.Location.StartsWith("customXml/", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(table.Id, restored.Id);
        Assert.Equal(count, restored.RowCount);
        Assert.Equal(count, restored.Columns[0].GetValue(count - 1).GetInteger());
        Assert.Equal(1.125m, restored.Columns[1].GetValue(count - 1).GetCurrency());
        Assert.Empty(Assert.Single(ExcelSdk.GetDocument(read).Sheets).Cells);
        var result = ExcelSdk.QueryDataModel(read, new(restored.Id, [], [measure.Id],
            [new(restored.Field("Id"), [WorkbookModelValue.FromInteger(count)])]));
        Assert.Equal(1, result.MatchingRows);
        Assert.Equal(1.125m, Assert.Single(result.Totals).GetCurrency());
    }

    [Fact]
    public async Task CrossTableCalculationsAndHierarchyRespectFilteredContext()
    {
        var (model, sales, products, categories, net, units, rate) = Fixture();
        await using var session = ExcelSdk.Create();
        ExcelSdk.SetDataModel(session, model);
        var active = ExcelSdk.GetDataModel(session);
        Assert.Equal(new decimal[] { 20m, 60m, 10m, 250m },
            active.Table("Sales").Columns[^1].Data.Take(4).Select(value => value / 10_000m));
        Assert.True(active.Table("Sales").Columns[^1].GetValue(4).IsBlank);
        var result = ExcelSdk.QueryDataModel(session, new(sales.Id, [categories.Field("Name")], [net.Id, units.Id, rate.Id]));
        Assert.Equal(["Hardware", "Services", null], result.Rows.Select(row => row.Key[0].Text));
        Assert.Equal(90m, result.Rows[0].Values[0].GetCurrency());
        Assert.Equal(250m, result.Rows[1].Values[0].GetCurrency());
        Assert.True(result.Rows[2].Values[0].IsBlank);
        Assert.Equal(4, result.Rows[2].Values[1].GetInteger());
        Assert.Equal(340m, result.Totals[0].GetCurrency());
        Assert.Equal(15L, result.Totals[1].GetInteger());
        Assert.Equal(340d / 15, result.Totals[2].GetNumber(), 10);

        var levels = WorkbookModels.ExpandHierarchy(active, active.Hierarchies[0].Id);
        Assert.Equal(new[] { products.Field("CategoryId"), products.Field("Name") }, levels.ToArray());
        var filtered = ExcelSdk.QueryDataModel(session, new(sales.Id, levels, [net.Id],
            [new(categories.Field("Name"), [WorkbookModelValue.FromText("hardware")])], MaximumGroups: 1));
        Assert.Equal(3, filtered.MatchingRows);
        Assert.True(filtered.Truncated);
        Assert.Equal(90m, filtered.Totals[0].GetCurrency());
        Assert.Equal("Keyboard", Assert.Single(filtered.Rows).Key[1].Text);
    }

    [Fact]
    public async Task AmbiguityAndInvalidKeysRejectAnAtomicEdit()
    {
        var (model, sales, products, categories, _, _, _) = Fixture();
        await using var session = ExcelSdk.Create();
        ExcelSdk.SetDataModel(session, model);
        long revision = session.GetSnapshot().Revision;
        var baseline = ExcelSdk.GetDataModel(session);
        var direct = new WorkbookModelRelationship(Guid.NewGuid(), "Direct", categories.Field("Id"), sales.Field("ProductId"),
            WorkbookModelCardinality.OneToMany, WorkbookModelFilterDirection.FromTo);
        var invalid = baseline with { Relationships = baseline.Relationships.Add(direct) };
        var audit = WorkbookModels.Validate(invalid);
        var issue = Assert.Single(audit.Issues.Where(item => item.Code == WorkbookModelIssueCode.AmbiguousRelationship));
        Assert.Contains("Product", issue.Message);
        Assert.Throws<WorkbookModelException>(() => WorkbookModels.Prepare(invalid));
        var prepared = WorkbookModels.Prepare(invalid with { Relationships = invalid.Relationships.Replace(direct, direct with { Active = false }) });
        Assert.True(WorkbookModels.Validate(prepared).IsValid);
        Assert.Contains(WorkbookModels.Validate(prepared).Issues, issue => issue.Code == WorkbookModelIssueCode.UnmatchedForeignKey && !issue.IsError);
        Assert.Equal(revision, session.GetSnapshot().Revision);
        Assert.Same(baseline, ExcelSdk.GetDataModel(session));

        var duplicate = Integers("Id", 1, 1, 3) with { Id = products.Columns[0].Id, IsKey = true };
        var duplicateModel = baseline with
        {
            Tables = baseline.Tables.Replace(products, products with { Columns = products.Columns.SetItem(0, duplicate) })
        };
        Assert.Contains(WorkbookModels.Validate(duplicateModel).Issues, issue =>
            issue.Code == WorkbookModelIssueCode.DuplicateKey && issue.RowNumber == 2);
        Assert.True(session.Undo());
        Assert.True(ExcelSdk.GetDataModel(session).IsEmpty);
        Assert.True(session.Redo());
        Assert.Same(baseline, ExcelSdk.GetDataModel(session));
    }

    [Fact]
    public void BidirectionalRelationshipAndMeasureContextTransition()
    {
        var (model, sales, products, _, _, _, _) = Fixture();
        var count = new WorkbookModelMeasure(Guid.NewGuid(), products.Id, "Product count", "COUNTROWS(Products)");
        var baseMeasure = new WorkbookModelMeasure(Guid.NewGuid(), sales.Id, "Rows", "COUNTROWS(Sales)");
        var sum = new WorkbookModelMeasure(Guid.NewGuid(), sales.Id, "Iterated", "SUMX(Products, [Rows])");
        var single = WorkbookModels.Prepare(model with { Measures = model.Measures.AddRange(ImmutableArray.Create(count, baseMeasure, sum)) });
        var query = new WorkbookModelQuery(sales.Id, [], [count.Id, sum.Id],
            [new(sales.Field("ProductId"), [WorkbookModelValue.FromInteger(1)])]);
        Assert.Equal(3, WorkbookModels.Query(single, query).Totals[0].GetInteger());
        Assert.Equal(2, WorkbookModels.Query(single, query).Totals[1].GetInteger());
        var both = single with
        {
            Relationships = single.Relationships.SetItem(0, single.Relationships[0] with { Direction = WorkbookModelFilterDirection.Both })
        };
        var filtered = WorkbookModels.Query(both, query);
        Assert.Equal(1, filtered.Totals[0].GetInteger());
        Assert.Equal(2, filtered.Totals[1].GetInteger());
    }

    [Fact]
    public void DelimitedImportPreservesTypesAndRejectsUnsupportedCalculations()
    {
        var table = WorkbookModels.ImportDelimited("Journal",
            "Account,Amount,When,Settled,Note\r\n001,2.125,2026-05-01,TRUE,\"a,b\"\r\n002,,2026-05-02,FALSE,");
        Assert.Equal(2, table.RowCount);
        Assert.Equal([WorkbookModelType.Text, WorkbookModelType.DecimalNumber, WorkbookModelType.DateTime, WorkbookModelType.Boolean, WorkbookModelType.Text],
            table.Columns.Select(column => column.Type));
        Assert.Equal("001", table.Columns[0].GetValue(0).Text);
        Assert.Equal(new DateTime(2026, 5, 2), table.Columns[2].GetValue(1).GetDateTime());
        Assert.True(table.Columns[1].GetValue(1).IsBlank);
        Assert.Equal("a,b", table.Columns[4].GetValue(0).Text);
        var lookup = WorkbookModelColumn.Create("Other", WorkbookModelType.WholeNumber, []) with { Expression = "[Cycle]" };
        var cycle = WorkbookModelColumn.Create("Cycle", WorkbookModelType.WholeNumber, []) with { Expression = "[Other]" };
        var invalid = new WorkbookDataModel([table with { Columns = table.Columns.AddRange(ImmutableArray.Create(lookup, cycle)) }], [], [], []);
        Assert.Equal(WorkbookModelIssueCode.CircularCalculation, Assert.Throws<WorkbookModelException>(() => WorkbookModels.Prepare(invalid)).Issue.Code);
        var unsupported = invalid with
        {
            Tables = [table],
            Measures = [new(Guid.NewGuid(), table.Id, "Formula", "A1 + 1")]
        };
        Assert.Equal(WorkbookModelIssueCode.InvalidExpression, Assert.Throws<WorkbookModelException>(() => WorkbookModels.Prepare(unsupported)).Issue.Code);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.Throws<OperationCanceledException>(() => WorkbookModels.ImportDelimited("Journal", "A\n1", cancellationToken: canceled.Token));
    }

    [Fact]
    public void ImportRangePreservesCalendarAndCurrencyAndLeavesGridIntact()
    {
        var grid = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        grid.Add(new(0, 0), new("Date", CellValueKind.Text));
        grid.Add(new(0, 1), new("Amount", CellValueKind.Text));
        grid.Add(new(1, 0), new("0.5", CellValueKind.Number, new(NumberFormat: CellNumberFormat.DateTime)));
        grid.Add(new(1, 1), new("12.125", CellValueKind.Number, new(NumberFormat: CellNumberFormat.Currency)));
        var sheet = Worksheet.Create("Ledger") with { Cells = grid.ToImmutable() };
        var workbook = new WorkbookDocument(Guid.NewGuid(), [sheet]) { DateSystem = WorkbookDateSystem.Excel1904 };
        var imported = WorkbookModels.ImportRange(workbook, sheet.Id, new(new(0, 0), new(1, 1)), "Ledger");
        Assert.Equal(new DateTime(1904, 1, 1, 12, 0, 0), imported.Columns[0].GetValue(0).GetDateTime());
        Assert.Equal(12.125m, imported.Columns[1].GetValue(0).GetCurrency());
        Assert.Equal(4, workbook.Sheets[0].Cells.Count);
    }

    [Fact]
    public async Task ExistingWorkbookModelChangesPatchTheCustomXmlPart()
    {
        var (model, _, _, _, _, _, _) = Fixture();
        byte[] original;
        using (var output = new MemoryStream())
        {
            await using var created = ExcelSdk.Create();
            await created.SaveCopyAsync(output, Format.Xlsx);
            original = output.ToArray();
        }
        var label = new WorksOpenOptions("Source.xlsx");
        using var source = new MemoryStream(original);
        await using var working = await ExcelSdk.OpenAsync(source, label);
        ExcelSdk.SetDataModel(working, model);
        using var result = new MemoryStream();
        await working.SaveCopyAsync(result, Format.Xlsx, allowLoss: true);
        result.Position = 0;
        using (var zip = new ZipArchive(result, ZipArchiveMode.Read, leaveOpen: true))
        {
            using var relationships = zip.GetEntry("xl/_rels/workbook.xml.rels")!.Open();
            var xml = XDocument.Load(relationships);
            Assert.Single(xml.Root!.Elements(), link => ((string?)link.Attribute("Type"))?.EndsWith("/customXml") == true);
        }
        result.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(result, label);
        Assert.Equal(3, ExcelSdk.GetDataModel(reopened).Tables.Length);
        ExcelSdk.SetDataModel(reopened, null);
        using var removed = new MemoryStream();
        await reopened.SaveCopyAsync(removed, Format.Xlsx, allowLoss: true);
        removed.Position = 0;
        await using var empty = await ExcelSdk.OpenAsync(removed, label);
        Assert.True(ExcelSdk.GetDataModel(empty).IsEmpty);
    }

    private static (WorkbookDataModel Model, WorkbookModelTable Sales, WorkbookModelTable Products, WorkbookModelTable Categories,
        WorkbookModelMeasure Net, WorkbookModelMeasure Units, WorkbookModelMeasure Rate) Fixture()
    {
        var products = new WorkbookModelTable(Guid.NewGuid(), "Products",
            [Integers("Id", 1, 2, 3) with { IsKey = true }, Text("Name", "Keyboard", "Mouse", "Setup"), Integers("CategoryId", 10, 10, 20),
                WorkbookModelColumn.Create("Price", WorkbookModelType.Currency, new[] { 10m, 20m, 50m }.Select(WorkbookModelValue.FromCurrency))]);
        var sales = new WorkbookModelTable(Guid.NewGuid(), "Sales",
            [Integers("ProductId", 1, 2, 1, 3, 9), Integers("Units", 2, 3, 1, 5, 4),
                WorkbookModelColumn.Create("Gross", WorkbookModelType.Currency, []) with { Expression = "[Units] * RELATED(Products[Price])" }]);
        var categories = new WorkbookModelTable(Guid.NewGuid(), "Categories", [Integers("Id", 10, 20), Text("Name", "Hardware", "Services")]);
        var productRelation = new WorkbookModelRelationship(Guid.NewGuid(), "Product", products.Field("Id"), sales.Field("ProductId"),
            WorkbookModelCardinality.OneToMany, WorkbookModelFilterDirection.FromTo);
        var categoryRelation = new WorkbookModelRelationship(Guid.NewGuid(), "Category", categories.Field("Id"), products.Field("CategoryId"),
            WorkbookModelCardinality.OneToMany, WorkbookModelFilterDirection.FromTo);
        var net = new WorkbookModelMeasure(Guid.NewGuid(), sales.Id, "Net", "SUM(Sales[Gross])", "#,##0.00");
        var units = new WorkbookModelMeasure(Guid.NewGuid(), sales.Id, "Units sold", "SUM(Sales[Units])");
        var rate = new WorkbookModelMeasure(Guid.NewGuid(), sales.Id, "Price per unit", "DIVIDE([Net], [Units sold])");
        var hierarchy = new WorkbookModelHierarchy(Guid.NewGuid(), products.Id, "Catalogue",
            [products.Field("CategoryId").ColumnId, products.Field("Name").ColumnId]);
        return (new([sales, products, categories], [productRelation, categoryRelation], [net, units, rate], [hierarchy]),
            sales, products, categories, net, units, rate);
    }

    private static WorkbookModelColumn Integers(string name, params long[] values) =>
        WorkbookModelColumn.Create(name, WorkbookModelType.WholeNumber, values.Select(WorkbookModelValue.FromInteger));

    private static WorkbookModelColumn Text(string name, params string[] values) =>
        WorkbookModelColumn.Create(name, WorkbookModelType.Text, values.Select(WorkbookModelValue.FromText));
}
