using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetPivotHierarchyTests
{
    [Fact]
    public async Task RowAndColumnCollapseKeepWeightedTotalsAndDetailFromTheOriginalCache()
    {
        var (book, source, report, definition) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition);
        var expanded = Assert.Single(ExcelSdk.GetPivotTables(session, report.Id));
        Assert.Equal(new CellRange(A("A1"), A("M12")), expanded.Output);

        ExcelSdk.SetPivotMemberDetails(session, report.Id, definition.Id, 0, FormulaValue.String("north"), expanded: false);
        ExcelSdk.SetPivotMemberDetails(session, report.Id, definition.Id, 1, FormulaValue.String("Springfield"), expanded: false);
        ExcelSdk.SetPivotMemberDetails(session, report.Id, definition.Id, 3, FormulaValue.Numeric(2025), expanded: false);
        var folded = Assert.Single(ExcelSdk.GetPivotTables(session, report.Id));
        Assert.Same(expanded.Cache, folded.Cache);
        Assert.Same(source, ExcelSdk.GetDocument(session).Sheets[0]);
        Assert.Equal(new CellRange(A("A1"), A("K8")), folded.Output);
        Assert.Equal(14, Value(session, report.Id, "D4").Number);
        Assert.Equal(3, Value(session, report.Id, "E4").Number);
        Assert.Equal(36, Value(session, report.Id, "D8").Number);
        Assert.Equal(73, Value(session, report.Id, "J8").Number);
        Assert.Equal(22d / 9, Value(session, report.Id, "K8").Number);
        Assert.Equal(FormulaValueKind.Blank, Value(session, report.Id, "M12").Kind);

        var branches = ExcelSdk.GetPivotBranches(session, report.Id, definition.Id);
        Assert.Contains(branches, item => item.Axis == WorkbookPivotAxis.Row && item.Address == A("A4") && !item.IsExpanded);
        Assert.Contains(branches, item => item.Axis == WorkbookPivotAxis.Column && item.Address == A("D1") && !item.IsExpanded);
        Assert.DoesNotContain(branches, item => item.Path.Length > 1 && item.Path[0].Text == "North");
        Assert.Equal(new[] { 1, 2 }, ExcelSdk.DrillDownPivot(session, report.Id, definition.Id, A("D4")).Records.Select(row => row.Row));
        Assert.Equal(new[] { 1, 2, 5, 6 }, ExcelSdk.DrillDownPivot(session, report.Id, definition.Id, A("D8")).Records.Select(row => row.Row));

        Assert.False(ExcelSdk.SetPivotMemberDetails(session, report.Id, definition.Id, 0, FormulaValue.String("NORTH"), expanded: false).Changed);
        Assert.True(session.Undo());
        Assert.Equal("M8", Assert.Single(ExcelSdk.GetPivotTables(session, report.Id)).Output.End.ToString());
        Assert.True(session.Redo());

        foreach (var format in new[] { Format.Xlsx, Format.Works })
        {
            using var bytes = new MemoryStream();
            await session.SaveCopyAsync(bytes, format);
            if (format == Format.Xlsx)
            {
                using var xlsx = SpreadsheetDocument.Open(new MemoryStream(bytes.ToArray()), false);
                Assert.Empty(new OpenXmlValidator(DocumentFormat.OpenXml.FileFormatVersions.Microsoft365).Validate(xlsx));
                using var definitionPart = Assert.Single(xlsx.WorkbookPart!.WorksheetParts.SelectMany(part => part.PivotTableParts)).GetStream();
                var xml = XElement.Load(definitionPart);
                var ns = xml.Name.Namespace;
                Assert.Equal(3, xml.Descendants(ns + "item").Count(item => (string?)item.Attribute("sd") == "0"));
                Assert.Single(xml.Element(ns + "rowItems")!.Elements(ns + "i").First().Elements(ns + "x"));
            }
            bytes.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("Grouped" + DocumentStore.Extension(format)));
            var restored = Assert.Single(ExcelSdk.GetPivotTables(reopened, report.Id));
            Assert.Equal(folded.Output, restored.Output);
            Assert.Equal(folded.Definition.CollapsedMembers.ToArray(), restored.Definition.CollapsedMembers.ToArray());
            Assert.Equal(14, Value(reopened, report.Id, "D4").Number);
        }
    }

    [Fact]
    public async Task ExpansionChecksTheDestinationAtomicallyAndRefreshDropsMissingMembers()
    {
        var (book, source, report, definition) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition);
        ExcelSdk.SetPivotFieldDetails(session, report.Id, definition.Id, 0, expanded: false);
        var original = Assert.Single(ExcelSdk.GetPivotTables(session, report.Id));
        Assert.Equal(A("M6"), original.Output.End);
        Write(session, report.Id, "A8", new("existing value"));
        long before = session.GetSnapshot().Revision;
        var error = Assert.Throws<WorksSdkException>(() => ExcelSdk.SetPivotFieldDetails(session, report.Id, definition.Id, 0, expanded: true));
        Assert.Equal("PIVOT_EDIT_CONFLICT", error.Diagnostic.Code);
        Assert.Equal(before, session.GetSnapshot().Revision);
        Assert.Same(original, Assert.Single(ExcelSdk.GetPivotTables(session, report.Id)));
        Assert.Equal("existing value", Value(session, report.Id, "A8").Text);

        Write(session, report.Id, "A8", null);
        foreach (string address in new[] { "A2", "A3", "A4", "A5" }) Write(session, source.Id, address, new("East"));
        ExcelSdk.RefreshPivot(session, report.Id, definition.Id);
        var refreshed = Assert.Single(ExcelSdk.GetPivotTables(session, report.Id));
        Assert.Equal(new WorkbookPivotMember(0, FormulaValue.String("South")), Assert.Single(refreshed.Definition.CollapsedMembers));
        Assert.Contains(ExcelSdk.GetPivotBranches(session, report.Id, definition.Id),
            item => item.Member == new WorkbookPivotMember(0, FormulaValue.String("East")) && item.IsExpanded);
        Assert.True(session.Undo());
        Assert.Equal(original.Definition.CollapsedMembers, Assert.Single(ExcelSdk.GetPivotTables(session, report.Id)).Definition.CollapsedMembers);
    }

    [Fact]
    public async Task NativeTabularHeaderGeometryAndMemberOrderRemainEditableWithCompressedAxisItems()
    {
        var (book, _, report, draft) = Fixture();
        var definition = draft with
        {
            CollapsedMembers = [new(0, FormulaValue.String("North")), new(3, FormulaValue.Numeric(2025))]
        };
        var cache = WorkbookPivots.ReadSource(book, definition.Source);
        var original = WorkbookPivots.Project(definition, cache);
        var rowOrder = original.RowGroups.Skip(1).Reverse().Append(original.RowGroups[0]).Select(item => item.Key).ToImmutableArray();
        var columnOrder = original.ColumnGroups.Select(item => item.Key).ToImmutableArray();
        var layout = new WorkbookPivotNativeView(1, 4, rowOrder, columnOrder);
        var projected = WorkbookPivots.Project(definition, cache, layout);
        var pivot = new WorkbookPivotTable(definition, cache, projected.Projection.Range) { NativeView = layout };
        var cells = WorkbookPivots.Addresses(pivot.Output).Select(address => (address, cell: WorkbookPivots.Materialize(projected.Projection.ValueAt(address), null)))
            .Where(pair => pair.cell is not null).ToImmutableDictionary(pair => pair.address, pair => pair.cell!);
        var populated = book with { Sheets = book.Sheets.SetItem(1, report with { Cells = cells, PivotTables = [pivot] }) };
        await using var session = ExcelSdk.FromDocument(populated);
        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, Format.Xlsx);
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
        {
            var part = zip.GetEntry("xl/pivotTables/pivotTable1.xml")!;
            XElement xml;
            using (var body = part.Open()) xml = XElement.Load(body);
            part.Delete();
            var ns = xml.Name.Namespace;
            var second = xml.Element(ns + "rowItems")!.Elements(ns + "i").Skip(1).First();
            second.SetAttributeValue("r", 1);
            second.Elements(ns + "x").First().Remove();
            using var target = zip.CreateEntry("xl/pivotTables/pivotTable1.xml").Open();
            xml.Save(target);
        }

        stream.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(stream, new WorksOpenOptions("Native.xlsx"));
        var restored = Assert.Single(ExcelSdk.GetPivotTables(reopened, report.Id));
        Assert.Equal(4, restored.NativeView!.HeaderRows);
        Assert.Equal("South", restored.NativeView.Rows[0][0].Text);
        Assert.Equal("North", restored.NativeView.Rows[^1][0].Text);
        Assert.Equal(14, Value(reopened, report.Id, "D9").Number);
        Assert.Equal(new[] { 1, 2 }, ExcelSdk.DrillDownPivot(reopened, report.Id, definition.Id, A("D9")).Records.Select(row => row.Row));

        ExcelSdk.SetPivotMemberDetails(reopened, report.Id, definition.Id, 0, FormulaValue.String("North"), expanded: true);
        var changed = Assert.Single(ExcelSdk.GetPivotTables(reopened, report.Id));
        Assert.Equal(4, changed.NativeView!.HeaderRows);
        Assert.Equal("South", changed.NativeView.Rows[0][0].Text);
        Assert.Equal("North", changed.NativeView.Rows[^1][0].Text);
    }

    private static (WorkbookDocument Book, Worksheet Source, Worksheet Report, WorkbookPivotDefinition Definition) Fixture()
    {
        string[][] data =
        [
            ["Region", "City", "Product", "Year", "Quarter", "Sales", "Units"],
            ["North", "Springfield", "Desk", "2025", "Q1", "4", "2"],
            ["North", "Springfield", "Chair", "2025", "Q2", "10", "4"],
            ["North", "Brooklyn", "Desk", "2026", "Q1", "6", "1"],
            ["North", "Brooklyn", "Lamp", "2026", "Q2", "8", "3"],
            ["South", "Springfield", "Desk", "2025", "Q1", "7", "1"],
            ["South", "Springfield", "Lamp", "2025", "Q2", "15", "5"],
            ["South", "Franklin", "Chair", "2026", "Q1", "11", "2"],
            ["South", "Franklin", "Lamp", "2026", "Q2", "3", "3"],
            ["South", "Franklin", "Lamp", "2026", "Q2", "9", "1"]
        ];
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        for (int row = 0; row < data.Length; row++)
            for (int column = 0; column < data[row].Length; column++) cells.Add(new(row, column), new(data[row][column]));
        var source = Worksheet.Create("Sales") with { Cells = cells.ToImmutable() };
        var report = Worksheet.Create("Report");
        var pivot = new WorkbookPivotDefinition(Guid.NewGuid(), "RegionalSales", new(source.Id, new(A("A1"), A("G10"))), A("A1"),
            [0, 1, 2], [3, 4], [new(5, WorkbookPivotAggregate.Sum, "Revenue"), new(6, WorkbookPivotAggregate.Average, "Average Units")]);
        return (new(Guid.NewGuid(), [source, report]), source, report, pivot);
    }

    private static CellAddress A(string address) => CellAddress.TryParse(address, out var result) ? result : throw new ArgumentException(address);

    private static FormulaValue Value(WorksSession session, Guid id, string address) =>
        new WorkbookCalculation(ExcelSdk.GetDocument(session)).Value(id, A(address));

    private static void Write(WorksSession session, Guid id, string address, Cell? value) =>
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "tests.pivot",
            [new SetCells(id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A(address), value))]));
}
