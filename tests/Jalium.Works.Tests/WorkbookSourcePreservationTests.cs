using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorkbookSourcePreservationTests
{
    private const string ExtensionPart = "customXml/retained.bin";
    private const string Chain = "xl/calcChain.xml";
    private const string RootRelationships = "_rels/.rels";
    private const string WorkbookRelationships = "xl/_rels/workbook.xml.rels";
    private const string Inputs = "xl/worksheets/sheet1.xml";
    private const string Totals = "xl/worksheets/sheet2.xml";
    private static readonly XNamespace Sheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Relationships = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace Extension = "urn:example:retained-workbook-data";
    private static readonly byte[] OpaqueBytes = [0, 7, 255, 116, 31, 22];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeChartPasteAddsEditableDataAndPreservesExistingPartsAcrossSaves(bool withDrawing)
    {
        var prior = new WorksheetChart(Guid.NewGuid(), "Original", WorksheetChartKind.Column,
            new(new(At("H12"))), [new(Guid.NewGuid(), "Original series", new(null) { Cache = [FormulaValue.Numeric(4)] })]);
        var target = Worksheet.Create("Target") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(At("D4"), new("Keep me")),
            Charts = withDrawing ? [prior] : []
        };
        var neighbor = Worksheet.Create("Neighbor") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(At("A1"), new("Unchanged"))
        };
        await using var authored = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [target, neighbor]));
        var chart = new SlideChart(WorksheetChartKind.Line, "Quarterly delivery", ["=2+3", "001"],
            [new("=Actual", [19, null], "#7355C6")], ShowDataLabels: true, CategoryAxisTitle: "Batch", ValueAxisTitle: "Units");
        var source = new WorksChartClipboard(chart, 360, 216, "Delivery trend", []);
        string path = Path.Combine(Path.GetTempPath(), $"native-chart-paste-{Guid.NewGuid():N}.xlsx");
        try
        {
            var original = await Save(authored);
            var originalParts = Entries(original);
            await File.WriteAllBytesAsync(path, original);
            await using var workbook = await ExcelSdk.OpenAsync(path);
            var paste = ExcelSdk.PreviewPasteChart(workbook, target.Id, At("D4"), source);
            Assert.True(ExcelSdk.PasteChart(workbook, paste, WorksPasteFormatting.KeepSource).Changed);
            var workbookAfter = ExcelSdk.GetDocument(workbook);
            Assert.Equal(new[] { target.Id, neighbor.Id, paste.DataSheetId }, workbookAfter.Sheets.Select(item => item.Id));
            Assert.Equal("Keep me", workbookAfter.Sheets[0].Cells[At("D4")].Input);
            var pasted = workbookAfter.Sheets[0].Charts[^1];
            Assert.Equal(At("D4"), pasted.Anchor.From.Cell);
            var data = workbookAfter.Sheets[2];
            Assert.Equal(new Cell("=Actual", CellValueKind.Text), data.Cells[At("B1")]);
            Assert.Equal(new Cell("=2+3", CellValueKind.Text), data.Cells[At("A2")]);
            Assert.Equal(new Cell("001", CellValueKind.Text), data.Cells[At("A3")]);
            Assert.False(data.Cells.ContainsKey(At("B3")));
            Assert.Equal(FormulaValue.Blank, ExcelSdk.CalculateChart(workbook, target.Id, paste.ChartId).Series[0].Values.Points[1].Value);

            Assert.True(workbook.Undo());
            Assert.Equal(2, ExcelSdk.GetDocument(workbook).Sheets.Length);
            Assert.DoesNotContain(ExcelSdk.GetDocument(workbook).Sheets[0].Charts, item => item.Id == paste.ChartId);
            Assert.True(workbook.Redo());
            Set(workbook, new SetCells(data.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(At("B2"), new("31", CellValueKind.Number))));
            var preflight = workbook.PreviewSave(WorksFormat.Xlsx);
            Assert.Contains(preflight.Notices, notice => notice.Code == "XLS-PACKAGE-CHART-APPEND" && notice.Impact == CompatibilityImpact.Information);
            await workbook.SaveAsync(path);
            var savedParts = Entries(await File.ReadAllBytesAsync(path));
            Assert.Equal(originalParts[Totals], savedParts[Totals]);
            if (withDrawing) Assert.Equal(originalParts["xl/charts/chart1.xml"], savedParts["xl/charts/chart1.xml"]);
            string addedPart = Assert.Single(savedParts.Keys, key => key.Contains($"works-sheet-chart-{paste.ChartId:N}", StringComparison.Ordinal));
            var savedChart = Xml(savedParts[addedPart]);
            Assert.Contains(savedChart.Descendants(), item => item.Name.LocalName == "f" && item.Value == $"'{data.Name}'!$B$2:$B$3");
            Assert.Contains(savedChart.Descendants(), item => item.Name.LocalName == "v" && item.Value == "31");

            var second = ExcelSdk.PreviewPasteChart(workbook, target.Id, At("G4"), source);
            Assert.NotEqual(paste.DataSheetName, second.DataSheetName);
            ExcelSdk.PasteChart(workbook, second, WorksPasteFormatting.MatchDestination);
            Assert.Contains(workbook.PreviewSave(WorksFormat.Xlsx).Notices, notice => notice.Code == "XLS-PACKAGE-CHART-APPEND");
            await workbook.SaveAsync(path);
            var secondSave = Entries(await File.ReadAllBytesAsync(path));
            Assert.Equal(savedParts[addedPart], secondSave[addedPart]);
            Set(workbook, new SetCells(data.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(At("B2"), new("47", CellValueKind.Number))));
            await workbook.SaveAsync(path);
            var refreshedParts = Entries(await File.ReadAllBytesAsync(path));
            var refreshedChart = Xml(refreshedParts[addedPart]);
            Assert.Contains(refreshedChart.Descendants(), item => item.Name.LocalName == "v" && item.Value == "47");
            if (withDrawing) Assert.Equal(originalParts["xl/charts/chart1.xml"], refreshedParts["xl/charts/chart1.xml"]);
            await using var reopened = await ExcelSdk.OpenAsync(path);
            var reopenedChart = ExcelSdk.CalculateChart(reopened, target.Id, paste.ChartId);
            Assert.Equal("Delivery trend", reopenedChart.Chart.Formatting?.Description);
            Assert.Equal("#7355C6", reopenedChart.Chart.Series[0].Formatting?.Color);
            Assert.Equal(FormulaValue.Numeric(47), reopenedChart.Series[0].Values.Points[0].Value);
            Assert.Null(ExcelSdk.CalculateChart(reopened, target.Id, second.ChartId).Chart.Series[0].Formatting?.Color);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task NativeShapeAndChartAppendsShareDrawingOrderAndSurviveAnotherSave()
    {
        var originalChart = new WorksheetChart(Guid.NewGuid(), "Existing", WorksheetChartKind.Column,
            new(new(At("H12"))), [new(Guid.NewGuid(), "Initial", new(null) { Cache = [FormulaValue.Numeric(4)] })]);
        var target = Worksheet.Create("Target") with { Charts = [originalChart] };
        var neighbor = Worksheet.Create("Neighbor") with { Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(At("A1"), new("18")) };
        var original = new WorkbookDocument(Guid.NewGuid(), [target, neighbor]);
        await using var authored = ExcelSdk.FromDocument(original);
        var payload = new WorksShapeClipboard(new(Guid.NewGuid(), TextFigureKind.Ellipse, new(0, 0, 80, 55),
            "Review", Fill: "#7759BD", Stroke: "#4B367E", Text: "Milestone") { AlternateText = "Delivery milestone" }, []);
        var chartPayload = new WorksChartClipboard(new(WorksheetChartKind.Column, "Pasted chart", ["A", "B"], [new("Value", [1, 2])]),
            300, 180, "", []);
        string path = Path.Combine(Path.GetTempPath(), $"native-shape-append-{Guid.NewGuid():N}.xlsx");
        try
        {
            var originalBytes = await Save(authored);
            var originalParts = Entries(originalBytes);
            await File.WriteAllBytesAsync(path, originalBytes);
            await using var workbook = await ExcelSdk.OpenAsync(path);
            var first = ExcelSdk.PreviewPasteShape(workbook, target.Id, At("D4"), payload);
            Assert.True(ExcelSdk.PasteShape(workbook, first, WorksPasteFormatting.KeepSource).Changed);
            var chart = ExcelSdk.PreviewPasteChart(workbook, target.Id, At("A7"), chartPayload);
            Assert.True(ExcelSdk.PasteChart(workbook, chart, WorksPasteFormatting.KeepSource).Changed);
            var preview = workbook.PreviewSave(WorksFormat.Xlsx);
            Assert.Contains(preview.Notices, item => item.Code == "XLS-PACKAGE-SHAPE-APPEND" && item.Impact == CompatibilityImpact.Information);
            Assert.Contains(preview.Notices, item => item.Code == "XLS-PACKAGE-CHART-APPEND");
            await workbook.SaveAsync(path);

            var second = ExcelSdk.PreviewPasteShape(workbook, target.Id, At("D7"), payload);
            Assert.True(ExcelSdk.PasteShape(workbook, second, WorksPasteFormatting.MatchDestination).Changed);
            await workbook.SaveAsync(path);
            var after = Entries(await File.ReadAllBytesAsync(path));
            Assert.Equal(originalParts[Totals], after[Totals]);
            Assert.Equal(originalParts["xl/charts/chart1.xml"], after["xl/charts/chart1.xml"]);
            await using var reopened = await ExcelSdk.OpenAsync(path);
            var sheet = ExcelSdk.GetDocument(reopened).Sheets[0];
            Assert.Equal([0, 2], sheet.Charts.Select(item => item.DrawingOrder).ToArray());
            Assert.Equal([1, 3], sheet.Drawings.Select(item => item.DrawingOrder).ToArray());
            Assert.Equal([first.DrawingIds[0], second.DrawingIds[0]], sheet.Drawings.Select(item => item.Id).ToArray());
            Assert.Equal(At("D4"), sheet.Drawings[0].Anchor.From.Cell);
            Assert.Equal("Delivery milestone", sheet.Drawings[0].AlternateText);
            Assert.Equal((uint)0xFF7759BD, sheet.Drawings[0].Fill);
            Assert.NotEqual(sheet.Drawings[0].Fill, sheet.Drawings[1].Fill);
            Assert.Equal(FormulaValue.Numeric(2), ExcelSdk.CalculateChart(reopened, target.Id, chart.ChartId).Series[0].Values.Points[1].Value);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task NativeWorksheetDeletionRewritesReferencesAndRemovesExclusivePartsAcrossSaves()
    {
        var left = Worksheet.Create("Left") with { Cells = Values(("B2", "10")) };
        var obsolete = Worksheet.Create("Old Q'4");
        var right = Worksheet.Create("Right") with
        {
            Cells = Values(("B2", "15")),
            PrintSettings = new WorksheetPrintSettings { PrintArea = new(At("A1"), At("D12")), RepeatRows = new(0, 0) }
        };
        var summary = Worksheet.Create("Summary");
        var data = new CellRange(At("A1"), At("B3"));
        var table = new WorkbookTable(Guid.NewGuid(), "OldOrders", data, [new("Team"), new("Amount")]);
        obsolete = obsolete with
        {
            Cells = Values(("A1", "Team"), ("B1", "Amount"), ("A2", "North"), ("B2", "42"), ("A3", "South"), ("B3", "18")),
            Tables = [table]
        };
        var chart = new WorksheetChart(Guid.NewGuid(), "Snapshot", WorksheetChartKind.Line, new(new(At("H5"))),
            [new(Guid.NewGuid(), "Amount", new("='Old Q''4'!$B$2:$B$3"))]);
        summary = summary with
        {
            Cells = Values(("A1", "=SUM('Old Q''4'!B2:B3)"), ("A2", "=SUM('Old Q''4:Right'!B2)"),
                ("A3", "=SUM('Left:Old Q''4'!B2)"), ("A4", "=SUM(Left:Right!B2)"),
                ("A5", "=SUM(OldOrders[Amount])"), ("A6", "=\"Old Q'4!B2\""), ("A7", "=LET(OldOrders,3,OldOrders)")),
            Charts = [chart]
        };
        var obsoleteName = new WorkbookDefinedName(Guid.NewGuid(), "ObsoleteValue", obsolete.Id, "='Old Q''4'!$B$2");
        var retainedName = new WorkbookDefinedName(Guid.NewGuid(), "RetainedValue", right.Id, "=Right!$B$2");
        var global = new WorkbookDefinedName(Guid.NewGuid(), "ReportValue", null, "='Old Q''4'!$B$2");
        await using var authored = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [left, obsolete, right, summary])
        {
            DefinedNames = [obsoleteName, retainedName, global]
        });
        ExcelSdk.SetPivot(authored, obsolete.Id, new WorkbookPivotDefinition(Guid.NewGuid(), "ObsoletePivot", new(obsolete.Id, data),
            At("F7"), [0], [], [new(1, WorkbookPivotAggregate.Sum)]));
        ExcelSdk.SelectWorksheetTabs(authored, obsolete.Id, [obsolete.Id]);

        const string sharedPart = "customXml/shared.bin", ownedPart = "customXml/owned.bin";
        const string removedSheet = "xl/worksheets/sheet2.xml", survivingSheet = "xl/worksheets/sheet3.xml";
        const string removedRelationships = "xl/worksheets/_rels/sheet2.xml.rels", survivingRelationships = "xl/worksheets/_rels/sheet3.xml.rels";
        using var source = Rewrite(await Save(authored), archive =>
        {
            Mutate(archive, removedRelationships, xml => xml.Add(
                Relation("rIdPrivate", "urn:example:custom", "../../" + ownedPart),
                Relation("rIdShared", "urn:example:custom", "../../" + sharedPart)));
            Add(archive, survivingRelationships, new XElement(Relationships + "Relationships",
                Relation("rIdShared", "urn:example:custom", "../../" + sharedPart)));
            Mutate(archive, WorkbookRelationships, xml => xml.Add(Relation("rIdChain",
                "http://schemas.openxmlformats.org/officeDocument/2006/relationships/calcChain", "calcChain.xml")));
            Mutate(archive, "[Content_Types].xml", xml => xml.Add(
                new XElement(xml.Name.Namespace + "Override", new XAttribute("PartName", "/" + ownedPart),
                    new XAttribute("ContentType", "application/octet-stream")),
                new XElement(xml.Name.Namespace + "Override", new XAttribute("PartName", "/" + sharedPart),
                    new XAttribute("ContentType", "application/octet-stream")),
                new XElement(xml.Name.Namespace + "Override", new XAttribute("PartName", "/" + Chain),
                    new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.calcChain+xml"))));
            Add(archive, Chain, new XElement(Sheet + "calcChain", new XElement(Sheet + "c", new XAttribute("r", "A1"), new XAttribute("i", 4))));
            using (var stream = archive.CreateEntry(ownedPart).Open()) stream.Write(OpaqueBytes);
            using (var stream = archive.CreateEntry(sharedPart).Open()) stream.Write(OpaqueBytes);
            Mutate(archive, survivingSheet, xml => xml.Element(Sheet + "sheetData")!.AddAfterSelf(
                new XElement(Sheet + "hyperlinks", new XElement(Sheet + "hyperlink", new XAttribute("ref", "D3"),
                    new XAttribute("location", "'Old Q''4'!B2")))));
        });
        string path = Path.Combine(Path.GetTempPath(), $"native-delete-{Guid.NewGuid():N}.xlsx");
        try
        {
            var first = Entries(source.ToArray());
            await File.WriteAllBytesAsync(path, source.ToArray());
            await using var session = await ExcelSdk.OpenAsync(path);
            ExcelSdk.DeleteWorksheet(session, obsolete.Id);
            Set(session, new SetCells(right.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(At("B2"), new("19"))));
            ExcelSdk.MoveWorksheet(session, summary.Id, beforeSheetId: left.Id);
            var preview = session.PreviewSave(WorksFormat.Xlsx);
            Assert.False(preview.RequiresConfirmation, string.Join(Environment.NewLine, preview.Notices));
            Assert.Contains(preview.Notices, notice => notice.Code == "XLS-PACKAGE-WORKSHEET-DELETE");
            await session.SaveAsync(path);
            var parts = Entries(await File.ReadAllBytesAsync(path));
            Assert.DoesNotContain(removedSheet, parts.Keys);
            Assert.DoesNotContain(removedRelationships, parts.Keys);
            Assert.DoesNotContain(ownedPart, parts.Keys);
            Assert.DoesNotContain(Chain, parts.Keys);
            Assert.DoesNotContain(parts.Keys, key => key.StartsWith("xl/pivot", StringComparison.Ordinal) || key.StartsWith("xl/tables/", StringComparison.Ordinal));
            Assert.Equal(first[sharedPart], parts[sharedPart]);
            Assert.Equal(first[survivingRelationships], parts[survivingRelationships]);
            Assert.Equal(first["xl/styles.xml"], parts["xl/styles.xml"]);
            var book = Xml(parts["xl/workbook.xml"]);
            Assert.Equal(new[] { "Summary", "Left", "Right" }, book.Descendants(Sheet + "sheet").Select(item => Attr(item, "name")));
            Assert.Equal(new[] { "4", "1", "3" }, book.Descendants(Sheet + "sheet").Select(item => Attr(item, "sheetId")));
            Assert.DoesNotContain(book.Descendants(Sheet + "definedName"), item => Attr(item, "name") == "ObsoleteValue");
            Assert.Equal("2", Attr(Assert.Single(book.Descendants(Sheet + "definedName"), item => Attr(item, "name") == "RetainedValue"), "localSheetId"));
            Assert.Equal("#REF!", Attr(Assert.Single(Xml(parts[survivingSheet]).Descendants(Sheet + "hyperlink")), "location"));

            await using var reopened = await ExcelSdk.OpenAsync(path);
            var restored = ExcelSdk.GetDocument(reopened);
            Assert.Equal(new[] { summary.Id, left.Id, right.Id }, restored.Sheets.Select(sheet => sheet.Id));
            var formula = restored.Sheets[0].Cells;
            Assert.Equal("=SUM(#REF!)", formula[At("A1")].Input);
            Assert.Equal("=SUM('Right'!B2)", formula[At("A2")].Input);
            Assert.Equal("=SUM('Left'!B2)", formula[At("A3")].Input);
            Assert.Equal("=SUM(Left:Right!B2)", formula[At("A4")].Input);
            Assert.Equal("=SUM(#REF!)", formula[At("A5")].Input);
            Assert.Equal("=\"Old Q'4!B2\"", formula[At("A6")].Input);
            Assert.Equal("=LET(OldOrders,3,OldOrders)", formula[At("A7")].Input);
            var calculation = new WorkbookCalculation(restored);
            Assert.Equal(19, calculation.Value(summary.Id, At("A2")).Number);
            Assert.Equal(29, calculation.Value(summary.Id, At("A4")).Number);
            Assert.Equal(retainedName.Id, Assert.Single(restored.DefinedNames, item => item.WorksheetId == right.Id).Id);
            Assert.Equal(global.Id, Assert.Single(restored.DefinedNames, item => item.Name == global.Name).Id);
            Assert.Equal(right.PrintSettings.PrintArea, restored.Sheets[2].PrintSettings?.PrintArea);
            var projection = ExcelSdk.CalculateChart(reopened, summary.Id, chart.Id);
            Assert.True(projection.Series[0].Values.UsesCache);
            Assert.Equal(new[] { 42d, 18d }, projection.Series[0].Values.Points.Select(point => point.Value.Number));

            ExcelSdk.DeleteWorksheet(session, left.Id);
            var again = session.PreviewSave(WorksFormat.Xlsx);
            Assert.False(again.RequiresConfirmation, string.Join(Environment.NewLine, again.Notices));
            await session.SaveAsync(path);
            await using var final = await ExcelSdk.OpenAsync(path);
            Assert.Equal(new[] { summary.Id, right.Id }, ExcelSdk.GetDocument(final).Sheets.Select(sheet => sheet.Id));
            Assert.Equal(19, new WorkbookCalculation(ExcelSdk.GetDocument(final)).Value(summary.Id, At("A4")).Number);
        }
        finally { File.Delete(path); }

        static ImmutableDictionary<CellAddress, Cell> Values(params (string Address, string Value)[] cells) =>
            cells.ToImmutableDictionary(item => At(item.Address), item => new Cell(item.Value));
    }

    [Fact]
    public async Task RemovingAChartSheetComposesWithRenamingAndAppending()
    {
        var data = Worksheet.Create("Data") with { Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(At("A1"), new("10")) };
        var notes = Worksheet.Create("Notes") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(At("A1"), new("=Data!A1"))
        };
        await using var authored = ExcelSdk.FromDocument(new(Guid.NewGuid(), [data, notes]));
        var chart = ExcelSdk.CreateChart(authored, data.Id, new(At("A1"), At("A1")), WorksheetChartKind.Column, "Published",
            firstRowIsHeader: false);
        Guid removed = Guid.NewGuid();
        ExcelSdk.AddChartSheet(authored, removed, "Review", chart);
        await using var work = await Open(await Save(authored));
        ExcelSdk.DeleteWorksheet(work, removed);
        ExcelSdk.RenameWorksheet(work, data.Id, "Review");
        var fresh = Worksheet.Create("Fresh");
        ExcelSdk.AddWorksheet(work, fresh);
        var preview = work.PreviewSave(WorksFormat.Xlsx);
        Assert.False(preview.RequiresConfirmation, string.Join(Environment.NewLine, preview.Notices));
        Assert.Contains(preview.Notices, item => item.Code == "XLS-PACKAGE-WORKSHEET-DELETE");
        Assert.Contains(preview.Notices, item => item.Code == "XLS-PACKAGE-WORKSHEET-RENAME");
        byte[] bytes = await Save(work);
        Assert.DoesNotContain(Entries(bytes).Keys, part => part.StartsWith("xl/charts", StringComparison.Ordinal));
        await using var reopened = await Open(bytes);
        var saved = ExcelSdk.GetDocument(reopened);
        Assert.Equal(new[] { data.Id, notes.Id, fresh.Id }, saved.Sheets.Select(sheet => sheet.Id));
        Assert.Equal("Review", saved.Sheets[0].Name);
        Assert.Equal("='Review'!A1", saved.Sheets[1].Cells[At("A1")].Input);
    }

    [Fact]
    public async Task NativeDeletionReportsADependencyFromASurvivingPart()
    {
        const string relations = "xl/worksheets/_rels/sheet2.xml.rels";
        using var source = Rewrite(await Source(), archive => Mutate(archive, relations, xml =>
            xml.Add(Relation("rIdSampleDependency", "urn:example:worksheetSource", "sheet1.xml"))));
        await using var work = await Open(source.ToArray());
        ExcelSdk.DeleteWorksheet(work, ExcelSdk.GetDocument(work).Sheets[0].Id);
        var preview = work.PreviewSave(WorksFormat.Xlsx);
        Assert.True(preview.RequiresConfirmation);
        Assert.Contains(preview.Notices, item => item.Code == "XLS-PACKAGE-WORKSHEET-DELETE-DEPENDENCY" && item.Location == Totals);
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<WorksSdkException>(() => work.SaveCopyAsync(output, WorksFormat.Xlsx));
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public async Task CopyOfNativeWorksheetKeepsPrintSettingsAndRebindsTablesNamesAndChartParts()
    {
        const string sheetName = "Plan";
        var plan = Worksheet.Create(sheetName);
        var rates = Worksheet.Create("Rates");
        var area = new CellRange(At("A1"), At("B3"));
        var table = new WorkbookTable(Guid.NewGuid(), "Orders", area, [new("Region"), new("Units")]);
        var chart = new WorksheetChart(Guid.NewGuid(), "Units", WorksheetChartKind.Column, new(new(At("D8"))),
            [new(Guid.NewGuid(), "Units", new("=Plan!$B$2:$B$3"), new("=Plan!$A$2:$A$3", WorksheetChartDataKind.Labels))]);
        var printing = new WorksheetPrintSettings
        {
            PrintArea = new(At("A1"), At("H20")), RepeatRows = new(0, 0), Orientation = WorksheetPageOrientation.Landscape
        };
        plan = plan with
        {
            Cells = new Dictionary<CellAddress, Cell>
            {
                [At("A1")] = new("Region"), [At("B1")] = new("Units"), [At("A2")] = new("North"), [At("B2")] = new("30"),
                [At("A3")] = new("South"), [At("B3")] = new("7"), [At("D1")] = new("=SUM(Orders[Units])+LocalUnits"),
                [At("D2")] = new("=GlobalUnits")
            }.ToImmutableDictionary(),
            Tables = [table], Charts = [chart], PrintSettings = printing
        };
        var names = new WorkbookDefinedName[]
        {
            new(Guid.NewGuid(), "LocalUnits", plan.Id, "=Plan!$B$2"),
            new(Guid.NewGuid(), "GlobalUnits", null, "=Plan!$B$3"),
            new(Guid.NewGuid(), "Orders_2", null, "=1")
        };
        await using var authored = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [plan, rates]) { DefinedNames = [.. names] });
        XNamespace chartNs = "http://schemas.openxmlformats.org/drawingml/2006/chart";
        using var source = Rewrite(await Save(authored), archive =>
        {
            Mutate(archive, "xl/charts/chart1.xml", xml => xml.Add(new XElement(chartNs + "extLst",
                new XElement(chartNs + "ext", new XAttribute("uri", Extension.NamespaceName), new XElement(Extension + "payload", "preserve chart")))));
            Mutate(archive, Inputs, xml => xml.Element(Sheet + "pageSetup")!.SetAttributeValue(
                XName.Get("id", "http://schemas.openxmlformats.org/officeDocument/2006/relationships"), "rIdDevice"));
            Mutate(archive, "xl/worksheets/_rels/sheet1.xml.rels", xml => xml.Add(Relation("rIdDevice",
                "http://schemas.openxmlformats.org/officeDocument/2006/relationships/printerSettings", "../printerSettings/printer.bin")));
            Mutate(archive, "[Content_Types].xml", xml => xml.Add(new XElement(xml.Name.Namespace + "Override",
                new XAttribute("PartName", "/xl/printerSettings/printer.bin"),
                new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.printerSettings"))));
            using var printer = archive.CreateEntry("xl/printerSettings/printer.bin").Open();
            printer.Write(OpaqueBytes);
        });

        string path = Path.Combine(Path.GetTempPath(), $"native-copy-{Guid.NewGuid():N}.xlsx");
        try
        {
            var original = Entries(source.ToArray());
            await File.WriteAllBytesAsync(path, source.ToArray());
            await using var work = await ExcelSdk.OpenAsync(path);
            Set(work, new SetCells(plan.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(At("B2"), new("41"))));
            ExcelSdk.SetWorksheetTabColor(work, plan.Id, "#627AD1");
            var preview = ExcelSdk.PreviewCopyWorksheet(work, plan.Id, sheetName, beforeSheetId: plan.Id);
            var copyId = preview.Result.SheetId;
            Assert.Equal("Orders_3", Assert.Single(preview.Result.NameChanges, item => item.Kind == WorksheetCopyNameKind.Table).Copy);
            ExcelSdk.ApplyWorksheetCopy(work, preview);
            Set(work, new SetCells(plan.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(At("B2"), new("90"))));
            ExcelSdk.SetWorksheetTabColor(work, plan.Id, "#C05F69");
            var decision = work.PreviewSave(WorksFormat.Xlsx);
            Assert.False(decision.RequiresConfirmation, string.Join("; ", decision.Notices));
            Assert.Contains(decision.Notices, notice => notice.Code == "XLS-PACKAGE-WORKSHEET-COPY");
            await work.SaveAsync(path);

            var parts = Entries(await File.ReadAllBytesAsync(path));
            Assert.Equal(original["xl/charts/chart1.xml"], parts["xl/charts/chart1.xml"]);
            Assert.Equal(original["xl/tables/table1.xml"], parts["xl/tables/table1.xml"]);
            Assert.Equal(original["xl/styles.xml"], parts["xl/styles.xml"]);
            var workbook = Xml(parts["xl/workbook.xml"]);
            var copiedDefinition = workbook.Descendants(Sheet + "sheet").First();
            Assert.Equal("Plan (2)", Attr(copiedDefinition, "name"));
            string copyEdge = copiedDefinition.Attributes().Single(attribute => attribute.Name.LocalName == "id").Value;
            string copyPart = RelatedPart(parts, "xl/workbook.xml", "worksheet", copyEdge);
            string drawingPart = RelatedPart(parts, copyPart, "drawing");
            string chartPart = RelatedPart(parts, drawingPart, "chart");
            string tablePart = RelatedPart(parts, copyPart, "table");
            string printerPart = RelatedPart(parts, copyPart, "printerSettings");
            Assert.NotEqual("xl/charts/chart1.xml", chartPart);
            Assert.NotEqual("xl/tables/table1.xml", tablePart);
            Assert.NotEqual("xl/printerSettings/printer.bin", printerPart);
            Assert.Equal(OpaqueBytes, parts[printerPart]);
            Assert.Equal("preserve chart", Xml(parts[chartPart]).Descendants(Extension + "payload").Single().Value);
            Assert.Contains(Xml(parts[chartPart]).Descendants(chartNs + "f"), f => f.Value == "'Plan (2)'!$B$2:$B$3");
            var copiedTable = Xml(parts[tablePart]);
            Assert.Equal("Orders_3", Attr(copiedTable, "displayName"));
            Assert.NotEqual(Attr(Xml(parts["xl/tables/table1.xml"]), "id"), Attr(copiedTable, "id"));
            Assert.Contains(workbook.Descendants(Sheet + "definedName"),
                name => Attr(name, "localSheetId") == "0" && Attr(name, "name") == "_xlnm.Print_Area" &&
                        name.Value == "'Plan (2)'!$A$1:$H$20");

            await using var reopened = await ExcelSdk.OpenAsync(path);
            var restored = ExcelSdk.GetDocument(reopened);
            var copy = restored.Sheets[0];
            Assert.Equal(copyId, copy.Id);
            Assert.Equal("#627AD1", copy.TabColor);
            Assert.Equal("#C05F69", restored.Sheets.Single(sheet => sheet.Id == plan.Id).TabColor);
            Assert.NotEqual(chart.Id, copy.Charts[0].Id);
            Assert.Equal(41, ExcelSdk.CalculateChart(reopened, copy.Id, copy.Charts[0].Id).Series[0].Values.Points[0].Value.Number);
            Assert.Equal(90, ExcelSdk.CalculateChart(reopened, plan.Id, chart.Id).Series[0].Values.Points[0].Value.Number);
            Assert.Equal(89, new WorkbookCalculation(restored).Value(copy.Id, At("D1")).Number);
            Assert.Equal(7, new WorkbookCalculation(restored).Value(copy.Id, At("D2")).Number);
            Assert.Equal(printing.PrintArea, copy.PrintSettings?.PrintArea);
            Assert.Equal(printing.RepeatRows, copy.PrintSettings?.RepeatRows);
            Assert.Equal(printing.Orientation, copy.PrintSettings?.Orientation);

            var second = ExcelSdk.PreviewCopyWorksheet(work, copyId, "Second copy");
            ExcelSdk.ApplyWorksheetCopy(work, second);
            var secondSave = work.PreviewSave(WorksFormat.Xlsx);
            Assert.False(secondSave.RequiresConfirmation, string.Join(Environment.NewLine, secondSave.Notices));
            await work.SaveAsync(path);
            await using var afterSecond = await ExcelSdk.OpenAsync(path);
            var savedAgain = ExcelSdk.GetDocument(afterSecond).Sheets.Single(sheet => sheet.Id == second.Result.SheetId);
            Assert.Equal(41, ExcelSdk.CalculateChart(afterSecond, savedAgain.Id, savedAgain.Charts[0].Id).Series[0].Values.Points[0].Value.Number);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task NativeCopiesKeepIndependentChartSheetsAndPivotCaches()
    {
        var data = Worksheet.Create("Data") with
        {
            Cells = new Dictionary<CellAddress, Cell>
            {
                [At("A1")] = new("Region"), [At("B1")] = new("Sales"),
                [At("A2")] = new("West"), [At("B2")] = new("11")
            }.ToImmutableDictionary()
        };
        await using var authored = ExcelSdk.FromDocument(new(Guid.NewGuid(), [data]));
        var pivot = new WorkbookPivotDefinition(Guid.NewGuid(), "SalesPivot", new(data.Id, new(At("A1"), At("B2"))), At("E3"),
            [0], [], [new(1, WorkbookPivotAggregate.Sum)]);
        ExcelSdk.SetPivot(authored, data.Id, pivot);
        var chart = ExcelSdk.CreateChart(authored, data.Id, new(At("A1"), At("B2")), WorksheetChartKind.Column, "Sales");
        Guid chartSheet = Guid.NewGuid();
        ExcelSdk.AddChartSheet(authored, chartSheet, "Sales chart", chart);
        byte[] native = await Save(authored);
        await using var work = await Open(native);
        var duplicate = ExcelSdk.PreviewCopyWorksheet(work, data.Id, "Data copy");
        ExcelSdk.ApplyWorksheetCopy(work, duplicate);
        var chartCopy = ExcelSdk.PreviewCopyWorksheet(work, chartSheet, "Chart copy");
        ExcelSdk.ApplyWorksheetCopy(work, chartCopy);
        Assert.False(work.PreviewSave(WorksFormat.Xlsx).RequiresConfirmation);
        byte[] saved = await Save(work);
        var parts = Entries(saved);
        var original = Entries(native);
        Assert.Equal(original["xl/pivotCache/pivotCacheDefinition1.xml"], parts["xl/pivotCache/pivotCacheDefinition1.xml"]);
        Assert.Equal(original["xl/charts/chart1.xml"], parts["xl/charts/chart1.xml"]);
        Assert.Equal(2, Xml(parts["xl/workbook.xml"]).Descendants(Sheet + "pivotCache").Select(item => Attr(item, "cacheId")).Distinct().Count());
        await using var reopened = await Open(saved);
        var model = ExcelSdk.GetDocument(reopened);
        var report = Assert.Single(model.Sheets.Single(sheet => sheet.Id == duplicate.Result.SheetId).PivotTables);
        Assert.Equal(duplicate.Result.SheetId, report.Definition.Source.SheetId);
        Assert.Equal("SalesPivot_2", report.Definition.Name);
        Assert.NotEqual(pivot.Id, report.Definition.Id);
        var alternate = model.Sheets.Single(sheet => sheet.Id == chartCopy.Result.SheetId);
        Assert.True(alternate.IsChartSheet);
        var alternateChart = Assert.Single(alternate.Charts);
        Assert.NotEqual(chart.Id, alternateChart.Id);
        Assert.Equal(11, ExcelSdk.CalculateChart(reopened, alternate.Id, alternateChart.Id).Series[0].Values.Points[0].Value.Number);
    }

    [Fact]
    public async Task CopyOfAnUnmappedOwnedPartUsesTheExistingCompatibilityConfirmation()
    {
        byte[] original = await Source();
        await using var work = await Open(original);
        var totals = ExcelSdk.GetDocument(work).Sheets[1];
        var duplicate = ExcelSdk.PreviewCopyWorksheet(work, totals.Id, "Copy");
        ExcelSdk.ApplyWorksheetCopy(work, duplicate);
        Assert.Contains(work.PreviewSave(WorksFormat.Xlsx).Notices,
            notice => notice.Code == "XLS-PACKAGE-WORKSHEET-COPY-DEPENDENCY" && notice.Impact == CompatibilityImpact.PotentialLoss);
        using var result = new MemoryStream();
        await Assert.ThrowsAsync<WorksSdkException>(() => work.SaveCopyAsync(result, WorksFormat.Xlsx));
        Assert.Equal(0, result.Length);
    }

    [Fact]
    public async Task NativeWorksheetRenameKeepsSharedFormulasScopesHyperlinksAndUnrelatedParts()
    {
        const string renamed = "Sales Q'1";
        const string qualifier = "'Sales Q''1'";
        const string totalsRelationships = "xl/worksheets/_rels/sheet2.xml.rels";
        using var source = Rewrite(await Source(shared: true), archive =>
        {
            Mutate(archive, "xl/workbook.xml", book => book.Element(Sheet + "sheets")!.AddAfterSelf(
                new XElement(Sheet + "definedNames",
                    new XElement(Sheet + "definedName", new XAttribute("name", "LocalValue"),
                        new XAttribute("localSheetId", 0), "Inputs!$A$1"),
                    new XElement(Sheet + "definedName", new XAttribute("name", "_xlnm.Print_Area"),
                        new XAttribute("localSheetId", 0), "Inputs!$A$1:$B$2"),
                    new XElement(Sheet + "definedName", new XAttribute("name", "AcrossSheets"), "SUM(Inputs:Totals!$A$1)"))));
            Mutate(archive, Inputs, sheet => sheet.Descendants(Sheet + "f").First().Value = "Inputs!A1*3");
            Mutate(archive, Totals, sheet => sheet.Element(Sheet + "sheetData")!.AddAfterSelf(
                new XElement(Sheet + "conditionalFormatting", new XAttribute("sqref", "D2"),
                    new XElement(Sheet + "cfRule", new XAttribute("type", "expression"), new XAttribute("priority", 1),
                        new XElement(Sheet + "formula", "Inputs!A1>0"))),
                new XElement(Sheet + "conditionalFormatting", new XAttribute("sqref", "G2:G5"),
                    new XElement(Sheet + "cfRule", new XAttribute("type", "colorScale"), new XAttribute("priority", 2),
                        new XElement(Sheet + "colorScale",
                            new XElement(Sheet + "cfvo", new XAttribute("type", "formula"), new XAttribute("val", "Inputs!$A$1")),
                            new XElement(Sheet + "cfvo", new XAttribute("type", "max")),
                            new XElement(Sheet + "color", new XAttribute("rgb", "FFE2A6A6")),
                            new XElement(Sheet + "color", new XAttribute("rgb", "FF86CAAC"))))),
                new XElement(Sheet + "dataValidations", new XAttribute("count", 1),
                    new XElement(Sheet + "dataValidation", new XAttribute("type", "custom"), new XAttribute("sqref", "E2"),
                        new XElement(Sheet + "formula1", "Inputs!A1>0"))),
                new XElement(Sheet + "hyperlinks",
                    new XElement(Sheet + "hyperlink", new XAttribute("ref", "A1"), new XAttribute("location", "Inputs!A1")),
                    new XElement(Sheet + "hyperlink", new XAttribute("ref", "B1"), new XAttribute("location", "Inputs!A1"),
                        new XAttribute(XName.Get("id", "http://schemas.openxmlformats.org/officeDocument/2006/relationships"), "rIdExternal"))),
                new XElement(Sheet + "extLst", new XElement(Sheet + "ext", new XAttribute("uri", Extension.NamespaceName),
                    new XElement(Extension + "caption", "Inputs!A1")))));
            Mutate(archive, totalsRelationships, root =>
            {
                var link = Relation("rIdExternal",
                    "http://schemas.openxmlformats.org/officeDocument/2006/relationships/hyperlink", "https://example.com/other.xlsx");
                link.SetAttributeValue("TargetMode", "External");
                root.Add(link);
            });
        });
        var original = Entries(source.ToArray());
        await using var work = await Open(source.ToArray());
        var originalBook = ExcelSdk.GetDocument(work);
        Guid inputId = originalBook.Sheets[0].Id, totalsId = originalBook.Sheets[1].Id;
        Assert.True(ExcelSdk.RenameWorksheet(work, inputId, renamed).Changed);
        var preview = work.PreviewSave(WorksFormat.Xlsx);
        Assert.False(preview.RequiresConfirmation);
        Assert.Contains(preview.Notices, notice => notice.Code == "XLS-PACKAGE-WORKSHEET-RENAME");
        byte[] contents = await Save(work);
        var saved = Entries(contents);
        Assert.Equal(original[Chain], saved[Chain]);
        Assert.Equal(original[ExtensionPart], saved[ExtensionPart]);
        Assert.Equal(original[totalsRelationships], saved[totalsRelationships]);
        Assert.Equal(original["xl/styles.xml"], saved["xl/styles.xml"]);

        var input = Xml(saved[Inputs]);
        var shared = input.Descendants(Sheet + "f").ToArray();
        Assert.Equal(2, shared.Length);
        Assert.All(shared, formula => Assert.Equal("shared", Attr(formula, "t")));
        Assert.Equal(qualifier + "!A1*3", shared[0].Value);
        Assert.Equal("", shared[1].Value);

        var book = Xml(saved["xl/workbook.xml"]);
        Assert.Equal(renamed, Attr(book.Descendants(Sheet + "sheet").First(), "name"));
        var names = book.Descendants(Sheet + "definedName").ToDictionary(name => Attr(name, "name")!);
        Assert.Equal("0", Attr(names["LocalValue"], "localSheetId"));
        Assert.Equal(qualifier + "!$A$1", names["LocalValue"].Value);
        Assert.Equal(qualifier + "!$A$1:$B$2", names["_xlnm.Print_Area"].Value);
        Assert.Equal("SUM('Sales Q''1:Totals'!$A$1)", names["AcrossSheets"].Value);
        var totals = Xml(saved[Totals]);
        Assert.Equal(qualifier + "!B1+1", totals.Descendants(Sheet + "f").Single().Value);
        Assert.Equal(qualifier + "!A1>0", totals.Descendants(Sheet + "formula").Single().Value);
        Assert.Equal(qualifier + "!$A$1", Attr(Assert.Single(totals.Descendants(Sheet + "cfvo"), node => Attr(node, "type") == "formula"), "val"));
        Assert.Equal(qualifier + "!A1>0", totals.Descendants(Sheet + "formula1").Single().Value);
        Assert.Equal([qualifier + "!A1", "Inputs!A1"], totals.Descendants(Sheet + "hyperlink").Select(link => Attr(link, "location")));
        Assert.Equal("Inputs!A1", totals.Descendants(Extension + "caption").Single().Value);

        await using var reopened = await Open(contents);
        var result = ExcelSdk.GetDocument(reopened);
        Assert.Equal(new[] { inputId, totalsId }, result.Sheets.Select(sheet => sheet.Id));
        Assert.Equal(inputId, result.DefinedNames.Single(name => name.Name == "LocalValue").WorksheetId);
        Assert.Equal(FormulaValue.Numeric(13), new WorkbookCalculation(result).Value(totalsId, At("A1")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RenamingAndMovingRowsCanShareANativeSave(bool renameFirst)
    {
        var first = Worksheet.Create("Inputs") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(At("A2"), new("8")).Add(At("B2"), new("=Inputs!A2*2"))
        };
        var summary = Worksheet.Create("Overview") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(At("A1"), new("=Inputs!B2+1"))
        };
        await using var seed = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [first, summary]));
        await using var work = await Open(await Save(seed));
        if (renameFirst) Assert.True(ExcelSdk.RenameWorksheet(work, first.Id, "Sales plan").Changed);
        Set(work, new DeleteWorksheetAxis(first.Id, WorksheetAxis.Row, 0, 1));
        if (!renameFirst) Assert.True(ExcelSdk.RenameWorksheet(work, first.Id, "Sales plan").Changed);
        Set(work, new SetCells(summary.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(At("B3"), new("Edited"))));
        var preview = work.PreviewSave(WorksFormat.Xlsx);
        Assert.False(preview.RequiresConfirmation);
        Assert.Contains(preview.Notices, notice => notice.Code == "XLS-PACKAGE-STRUCTURE-PRESERVED");
        Assert.Contains(preview.Notices, notice => notice.Code == "XLS-PACKAGE-WORKSHEET-RENAME");
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".xlsx");
        try
        {
            await work.SaveAsync(path);
            await using var reopened = await ExcelSdk.OpenAsync(path);
            var result = ExcelSdk.GetDocument(reopened);
            Assert.Equal("Sales plan", result.Sheets[0].Name);
            Assert.Equal("='Sales plan'!A1*2", result.Sheets[0].Cells[At("B1")].Input);
            Assert.Equal("='Sales plan'!B1+1", result.Sheets[1].Cells[At("A1")].Input);
            Assert.Equal("Edited", result.Sheets[1].Cells[At("B3")].Input);
            Assert.Equal(FormulaValue.Numeric(17), new WorkbookCalculation(result).Value(summary.Id, At("A1")));

            Assert.True(ExcelSdk.RenameWorksheet(work, first.Id, "Budget").Changed);
            Assert.False(work.PreviewSave(WorksFormat.Xlsx).RequiresConfirmation);
            await work.SaveAsync(path);
            await using var renamed = await ExcelSdk.OpenAsync(path);
            Assert.Equal("='Budget'!B1+1", ExcelSdk.GetDocument(renamed).Sheets[1].Cells[At("A1")].Input);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ADataSheetRenameUpdatesAChartSheetSourceAndKeepsItsCache()
    {
        var input = Worksheet.Create("Inputs") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(At("A1"), new("15", CellValueKind.Number))
        };
        var chart = new WorksheetChart(Guid.NewGuid(), "Sales", WorksheetChartKind.Column, new(new(At("A1"))),
            [new(Guid.NewGuid(), "Total", new("=Inputs!$A$1"))]);
        var chartSheet = Guid.NewGuid();
        await using var seed = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [input]));
        ExcelSdk.AddChartSheet(seed, chartSheet, "Revenue", chart);
        byte[] initial = await Save(seed);
        var original = Entries(initial);
        await using var work = await Open(initial);
        Assert.True(ExcelSdk.RenameWorksheet(work, input.Id, "Revenue source").Changed);
        Assert.False(work.PreviewSave(WorksFormat.Xlsx).RequiresConfirmation);

        byte[] exported = await Save(work);
        var saved = Entries(exported);
        var chartPart = Assert.Single(original.Keys, name =>
            name.StartsWith("xl/charts/", StringComparison.Ordinal) && name.EndsWith(".xml", StringComparison.Ordinal));
        var native = Xml(saved[chartPart]);
        var ns = native.Name.Namespace;
        Assert.Equal("'Revenue source'!$A$1", Assert.Single(native.Descendants(ns + "f")).Value);
        Assert.True(XNode.DeepEquals(Assert.Single(Xml(original[chartPart]).Descendants(ns + "numCache")),
            Assert.Single(native.Descendants(ns + "numCache"))));
        foreach (var part in original.Keys.Where(name => name.StartsWith("xl/drawings/", StringComparison.Ordinal)))
            Assert.Equal(original[part], saved[part]);

        await using var reopened = await Open(exported);
        var result = ExcelSdk.GetDocument(reopened);
        Assert.Equal(new[] { input.Id, chartSheet }, result.Sheets.Select(sheet => sheet.Id));
        Assert.Equal(chart.Id, Assert.Single(result.Sheets[1].Charts).Id);
        Assert.Equal("='Revenue source'!$A$1", Assert.Single(result.Sheets[1].Charts[0].Series).Values.Formula);
    }

    [Fact]
    public async Task LaterRenamesRetainTheImpactOfAnEarlierUnreplayableRowEdit()
    {
        await using var work = await Open(await Source());
        var input = ExcelSdk.GetDocument(work).Sheets[0];
        Set(work, new DeleteWorksheetAxis(input.Id, WorksheetAxis.Row, 1, 1));
        for (int version = 0; version < 33; version++)
            Assert.True(ExcelSdk.RenameWorksheet(work, input.Id, $"Sales {version + 1}").Changed);

        var preview = work.PreviewSave(WorksFormat.Xlsx);
        Assert.True(preview.RequiresConfirmation);
        Assert.Contains(preview.Notices, notice => notice.Code == "XLS-PACKAGE-STRUCTURE-GRID");
    }

    [Fact]
    public void RenamingQualifiersPreservesExternalLinksAndStringLiterals()
    {
        const string formula = "=SUM(123:Other!A1,'[0]123:Other'!B1,[1]123:Other!C1,'[report.xlsx]123'!D1)+123!A2+N(\"123!A1\")";
        const string expected = "=SUM('Quarter Q''1:Other'!A1,'[0]Quarter Q''1:Other'!B1,[1]123:Other!C1,'[report.xlsx]123'!D1)+'Quarter Q''1'!A2+N(\"123!A1\")";
        Assert.Equal(expected, WorkbookReferences.Rename(formula, "123", "Quarter Q'1"));
        Assert.Equal("=SUM(Inputs!A1:'Report'!A1)", WorkbookReferences.Rename("=SUM(Inputs!A1:Totals!A1)", "Totals", "Report"));
    }

    [Fact]
    public async Task NativeWorksheetTabsKeepLocalScopesStableIdsAndOpaquePartsAcrossSuccessiveSaves()
    {
        using var source = new MemoryStream();
        source.Write(await Source());
        using (var package = new ZipArchive(source, ZipArchiveMode.Update, leaveOpen: true))
        {
            Mutate(package, "xl/workbook.xml", book =>
            {
                var views = book.Element(Sheet + "bookViews");
                if (views is null)
                {
                    views = new XElement(Sheet + "bookViews");
                    book.Element(Sheet + "sheets")!.AddBeforeSelf(views);
                }
                views.ReplaceNodes(new XElement(Sheet + "workbookView",
                    new XAttribute("activeTab", 0), new XAttribute("firstSheet", 0)));
                book.Element(Sheet + "sheets")!.AddAfterSelf(new XElement(Sheet + "definedNames",
                    new XElement(Sheet + "definedName", new XAttribute("name", "InputValue"),
                        new XAttribute("localSheetId", 0), "Inputs!$A$1"),
                    new XElement(Sheet + "definedName", new XAttribute("name", "ResultValue"),
                        new XAttribute("localSheetId", 1), "Totals!$A$1")));
            });
            Mutate(package, Inputs, sheet =>
            {
                sheet.AddFirst(new XElement(Sheet + "sheetPr", new XAttribute(Extension + "retained", "yes"),
                    new XElement(Sheet + "tabColor", new XAttribute("theme", 4))));
                sheet.Element(Sheet + "sheetData")!.AddAfterSelf(new XElement(Sheet + "scenarios",
                    new XAttribute("current", 0), new XElement(Sheet + "scenario", new XAttribute("name", "Growth"),
                        new XAttribute("count", 1), new XElement(Sheet + "inputCells",
                            new XAttribute("r", "A1"), new XAttribute("val", 9)))),
                    new XElement(Sheet + "mergeCells", new XAttribute("count", 1),
                        new XElement(Sheet + "mergeCell", new XAttribute("ref", "C1:D1"))));
            });
        }
        var original = Entries(source.ToArray());
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".xlsx");
        try
        {
            await File.WriteAllBytesAsync(path, source.ToArray());
            await using var work = await ExcelSdk.OpenAsync(path);
            var model = ExcelSdk.GetDocument(work);
            Guid inputs = model.Sheets[0].Id, totals = model.Sheets[1].Id;
            Guid mergeId = Assert.Single(model.Sheets[0].Merges).Id;
            Guid scenarioId = Assert.Single(ExcelSdk.GetScenarios(work, inputs)).Id;
            Assert.False(model.DefinedNames.IsEmpty);
            ExcelSdk.MoveWorksheet(work, totals, inputs);
            ExcelSdk.SetWorksheetVisibility(work, inputs, WorksheetVisibility.VeryHidden);
            ExcelSdk.SetWorksheetTabColor(work, inputs, "#6652A8");
            var preview = work.PreviewSave(WorksFormat.Xlsx);
            Assert.False(preview.RequiresConfirmation);
            Assert.Contains(preview.Notices, notice => notice.Code == "XLS-PACKAGE-WORKSHEET-TABS");
            await work.SaveAsync(path);

            var first = Entries(await File.ReadAllBytesAsync(path));
            Assert.Equal(original[Chain], first[Chain]);
            Assert.Equal(original[ExtensionPart], first[ExtensionPart]);
            Assert.Equal(original["xl/styles.xml"], first["xl/styles.xml"]);
            Assert.Equal(original[WorkbookRelationships], first[WorkbookRelationships]);
            var inputXml = Xml(first[Inputs]);
            Assert.True(XNode.DeepEquals(Xml(original[Inputs]).Element(Sheet + "sheetData"), inputXml.Element(Sheet + "sheetData")));
            Assert.Equal("yes", (string?)inputXml.Element(Sheet + "sheetPr")!.Attribute(Extension + "retained"));
            Assert.Equal("FF6652A8", Attr(inputXml.Descendants(Sheet + "tabColor").Single(), "rgb"));
            var book = Xml(first["xl/workbook.xml"]);
            var defs = book.Descendants(Sheet + "sheet").ToArray();
            Assert.Equal(new[] { "Totals", "Inputs" }, defs.Select(item => Attr(item, "name")));
            Assert.Equal("2", Attr(defs[0], "sheetId"));
            Assert.Equal("veryHidden", Attr(defs[1], "state"));
            var view = book.Descendants(Sheet + "workbookView").Single();
            Assert.Equal("0", Attr(view, "activeTab"));
            Assert.Equal("0", Attr(view, "firstSheet"));
            Assert.Equal(new[] { "1", "0" }, book.Descendants(Sheet + "definedName").Select(item => Attr(item, "localSheetId")));
            await using (var reopened = await ExcelSdk.OpenAsync(path))
            {
                var reopenedBook = ExcelSdk.GetDocument(reopened);
                Assert.Equal(new[] { totals, inputs }, reopenedBook.Sheets.Select(sheet => sheet.Id));
                Assert.Equal(inputs, reopenedBook.DefinedNames.Single(name => name.Name == "InputValue").WorksheetId);
                Assert.Equal(totals, reopenedBook.DefinedNames.Single(name => name.Name == "ResultValue").WorksheetId);
                Assert.Equal(mergeId, Assert.Single(reopenedBook.Sheets[1].Merges).Id);
                Assert.Equal(scenarioId, Assert.Single(ExcelSdk.GetScenarios(reopened, inputs)).Id);
                Assert.Equal(totals, ExcelSdk.GetWorksheetTabSelection(reopened).ActiveSheetId);
            }

            ExcelSdk.SetWorksheetVisibility(work, inputs, WorksheetVisibility.Visible);
            ExcelSdk.MoveWorksheet(work, inputs, totals);
            ExcelSdk.SetWorksheetTabColor(work, inputs, null);
            Assert.False(work.PreviewSave(WorksFormat.Xlsx).RequiresConfirmation);
            await work.SaveAsync(path);
            await using var restored = await ExcelSdk.OpenAsync(path);
            var result = ExcelSdk.GetDocument(restored);
            Assert.Equal(new[] { inputs, totals }, result.Sheets.Select(sheet => sheet.Id));
            Assert.Null(result.Sheets[0].TabColor);
            Assert.Equal(mergeId, Assert.Single(result.Sheets[0].Merges).Id);
            Assert.Equal(scenarioId, Assert.Single(ExcelSdk.GetScenarios(restored, inputs)).Id);
            Assert.Equal(FormulaValue.Numeric(13), new WorkbookCalculation(result).Value(totals, At("A1")));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task NativeDefinedNameRenameKeepsOpaquePartsAndCanBeSavedInPlaceAgain()
    {
        using var source = Rewrite(await Source(), package =>
        {
            Mutate(package, "xl/workbook.xml", book =>
                book.Element(Sheet + "sheets")!.AddAfterSelf(new XElement(Sheet + "definedNames",
                    new XElement(Sheet + "definedName", new XAttribute("name", "Factor"),
                        new XAttribute("comment", "Source value"), "Inputs!$A$1"),
                    new XElement(Sheet + "definedName", new XAttribute("name", "Factor"),
                        new XAttribute("localSheetId", 1), "9"),
                    new XElement(Sheet + "definedName", new XAttribute("name", "NetFactor"), "Factor+2"),
                    new XElement(Sheet + "definedName", new XAttribute("name", "_xlnm.Print_Area"),
                        new XAttribute("localSheetId", 0), "Inputs!$A$1:$C$2"))));
            Mutate(package, Inputs, sheet => sheet.Descendants(Sheet + "f").Single().Value = "Factor*3");
            Mutate(package, Totals, sheet => sheet.Descendants(Sheet + "f").Single().Value = "[0]!Factor+Factor+NetFactor");
        });
        var original = Entries(source.ToArray());
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".xlsx");
        try
        {
            await File.WriteAllBytesAsync(path, source.ToArray());
            await using var work = await ExcelSdk.OpenAsync(path);
            var model = ExcelSdk.GetDocument(work);
            var global = Assert.Single(model.DefinedNames, name => name.Name == "Factor" && name.WorksheetId is null);
            var local = Assert.Single(model.DefinedNames, name => name.Name == "Factor" && name.WorksheetId == model.Sheets[1].Id);
            foreach (string name in new[] { "SharedFactor", "FinalFactor" })
            {
                Assert.True(ExcelSdk.RenameDefinedName(work, global.Id, name).Changed);
                Assert.False(work.PreviewSave(WorksFormat.Xlsx).RequiresConfirmation);
                await work.SaveAsync(path);

                var saved = Entries(await File.ReadAllBytesAsync(path));
                Assert.Equal(original[ExtensionPart], saved[ExtensionPart]);
                Assert.Equal(original["xl/styles.xml"], saved["xl/styles.xml"]);
                Assert.Equal(original["xl/worksheets/_rels/sheet2.xml.rels"], saved["xl/worksheets/_rels/sheet2.xml.rels"]);
                Assert.True(XNode.DeepEquals(Xml(original[Inputs]).Element(Sheet + "extLst"), Xml(saved[Inputs]).Element(Sheet + "extLst")));
                var definitions = Xml(saved["xl/workbook.xml"]).Descendants(Sheet + "definedName").ToArray();
                var target = Assert.Single(definitions, item => Attr(item, "name") == name && Attr(item, "localSheetId") is null);
                Assert.Equal("Source value", Attr(target, "comment"));
                Assert.Equal("Inputs!$A$1", target.Value);
                Assert.Equal(name + "+2", Assert.Single(definitions, item => Attr(item, "name") == "NetFactor").Value);
                Assert.Equal("Inputs!$A$1:$C$2", Assert.Single(definitions, item => Attr(item, "name") == "_xlnm.Print_Area").Value);
                Assert.Equal(name + "*3", Xml(saved[Inputs]).Descendants(Sheet + "f").Single().Value);
                Assert.Equal("[0]!" + name + "+Factor+NetFactor", Xml(saved[Totals]).Descendants(Sheet + "f").Single().Value);

                await using var reopened = await ExcelSdk.OpenAsync(path);
                var current = ExcelSdk.GetDocument(reopened);
                Assert.Equal(global with { Name = name }, Assert.Single(current.DefinedNames, item => item.Id == global.Id));
                Assert.Equal(local, Assert.Single(current.DefinedNames, item => item.Id == local.Id));
                var calculation = new WorkbookCalculation(current);
                Assert.Equal(FormulaValue.Numeric(12), calculation.Value(current.Sheets[0].Id, At("B1")));
                Assert.Equal(FormulaValue.Numeric(19), calculation.Value(current.Sheets[1].Id, At("A1")));
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ANewSheetCanBeMovedBeforeAnExistingChartSheetBeforeNativeSave()
    {
        var input = Worksheet.Create("Inputs") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(At("A1"), new("15", CellValueKind.Number))
        };
        var chart = new WorksheetChart(Guid.NewGuid(), "Sales", WorksheetChartKind.Column, new(new(At("A1"))),
            [new(Guid.NewGuid(), "Total", new("=Inputs!$A$1"))]);
        var chartSheet = Guid.NewGuid();
        await using var seed = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [input]));
        ExcelSdk.AddChartSheet(seed, chartSheet, "Revenue", chart);
        var original = await Save(seed);
        await using var work = await Open(original);
        var appended = Worksheet.Create("Summary") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(At("B2"), new("=Inputs!A1*2", Style: new(Bold: true)))
        };
        ExcelSdk.AddWorksheet(work, appended);
        Assert.True(ExcelSdk.RenameWorksheet(work, chartSheet, "Revenue report").Changed);
        ExcelSdk.MoveWorksheet(work, appended.Id, input.Id);
        ExcelSdk.MoveWorksheet(work, chartSheet, input.Id);
        ExcelSdk.SetWorksheetTabColor(work, chartSheet, "#17935E");
        ExcelSdk.SelectWorksheetTabs(work, chartSheet, [chartSheet]);
        var preview = work.PreviewSave(WorksFormat.Xlsx);
        Assert.False(preview.RequiresConfirmation);
        Assert.Contains(preview.Notices, notice => notice.Code == "XLS-PACKAGE-WORKSHEET-APPEND");
        Assert.Contains(preview.Notices, notice => notice.Code == "XLS-PACKAGE-WORKSHEET-TABS");

        var exported = await Save(work);
        var before = Entries(original);
        var after = Entries(exported);
        foreach (string part in before.Keys.Where(name => name.StartsWith("xl/charts/", StringComparison.Ordinal) ||
            name.StartsWith("xl/drawings/", StringComparison.Ordinal)))
            Assert.Equal(before[part], after[part]);
        await using var reopened = await Open(exported);
        var actual = ExcelSdk.GetDocument(reopened);
        Assert.Equal(new[] { appended.Id, chartSheet, input.Id }, actual.Sheets.Select(sheet => sheet.Id));
        Assert.True(actual.Sheets[1].IsChartSheet);
        Assert.Equal("Revenue report", actual.Sheets[1].Name);
        Assert.Equal("#17935E", actual.Sheets[1].TabColor);
        Assert.Equal(chart.Id, Assert.Single(actual.Sheets[1].Charts).Id);
        Assert.Equal(chart.Series[0].Id, Assert.Single(actual.Sheets[1].Charts[0].Series).Id);
        Assert.Equal(chartSheet, ExcelSdk.GetWorksheetTabSelection(reopened).ActiveSheetId);
        Assert.Equal(FormulaValue.Numeric(30), new WorkbookCalculation(actual).Value(appended.Id, At("B2")));
    }

    [Fact]
    public async Task AppendingAScenarioSummaryKeepsOpaqueStylesAndCanBeSavedAgainInPlace()
    {
        using var decorated = new MemoryStream();
        decorated.Write(await Source());
        using (var archive = new ZipArchive(decorated, ZipArchiveMode.Update, leaveOpen: true))
            Mutate(archive, "xl/styles.xml", styles => styles.Add(new XElement(Sheet + "extLst",
                new XElement(Sheet + "ext", new XAttribute("uri", Extension.NamespaceName),
                    new XElement(Extension + "styleData", "original style extension")))));
        var original = Entries(decorated.ToArray());
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".xlsx");
        try
        {
            await File.WriteAllBytesAsync(path, decorated.ToArray());
            await using var work = await ExcelSdk.OpenAsync(path);
            var model = ExcelSdk.GetDocument(work);
            Guid inputs = model.Sheets[0].Id, totals = model.Sheets[1].Id;
            var scenario = new WorksheetScenario(Guid.NewGuid(), "Growth", [new(At("A1"), FormulaValue.Numeric(6))]);
            ExcelSdk.SetScenario(work, inputs, scenario);
            var preview = await ExcelSdk.PreviewScenarioSummaryAsync(work, inputs, [scenario.Id], [new(totals, At("A1"))]);
            ExcelSdk.InsertScenarioSummary(work, preview);
            var report = ExcelSdk.GetDocument(work).Sheets[^1];
            ExcelSdk.SelectWorksheetTabs(work, report.Id, [report.Id]);
            var save = work.PreviewSave(WorksFormat.Xlsx);
            Assert.False(save.RequiresConfirmation);
            Assert.Contains(save.Notices, notice => notice.Code == "XLS-PACKAGE-WORKSHEET-APPEND");
            await work.SaveAsync(path);

            var added = Entries(await File.ReadAllBytesAsync(path));
            Assert.Equal(OpaqueBytes, added[ExtensionPart]);
            Assert.Equal(original[Chain], added[Chain]);
            Assert.Equal(original[Totals], added[Totals]);
            Assert.True(XNode.DeepEquals(Xml(original[Inputs]).Element(Sheet + "sheetData"), Xml(added[Inputs]).Element(Sheet + "sheetData")));
            Assert.True(XNode.DeepEquals(Xml(original["xl/styles.xml"]).Element(Sheet + "extLst"),
                Xml(added["xl/styles.xml"]).Element(Sheet + "extLst")));
            Assert.Single(Xml(added[Inputs]).Descendants(Sheet + "scenario"));
            Assert.Equal("2", Attr(Xml(added["xl/workbook.xml"]).Descendants(Sheet + "workbookView").First(), "activeTab"));

            string nativeReport = added.Keys.Single(name => name.StartsWith("xl/works-sheet-", StringComparison.Ordinal) && name.EndsWith(".xml"));
            Assert.Equal("19", StoredCell(added, nativeReport, "C8").Element(Sheet + "v")!.Value);
            Set(work, new SetCells(report.Id, ImmutableDictionary<CellAddress, Cell?>.Empty
                .Add(At("B10"), new("=Inputs!B1+1", Style: new(Bold: true, NumberFormat: CellNumberFormat.Currency)))));
            Assert.False(work.PreviewSave(WorksFormat.Xlsx).RequiresConfirmation);
            await work.SaveAsync(path);

            var updated = Entries(await File.ReadAllBytesAsync(path));
            Assert.Equal(added[Inputs], updated[Inputs]);
            Assert.Equal(added[Totals], updated[Totals]);
            Assert.Equal("13", StoredCell(updated, nativeReport, "B10").Element(Sheet + "v")!.Value);
            await using var reopened = await ExcelSdk.OpenAsync(path);
            var result = ExcelSdk.GetDocument(reopened);
            Assert.Equal(report.Id, result.Sheets[^1].Id);
            Assert.Equal(FormulaValue.Numeric(19), new WorkbookCalculation(result).Value(report.Id, At("C8")));
            Assert.Equal(report.Id, ExcelSdk.GetWorksheetTabSelection(reopened).ActiveSheetId);
            Assert.Equal(CellNumberFormat.Currency, result.Sheets[^1].Cells[At("B10")].Style?.NumberFormat);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task EmptyAndPopulatedAppendedSheetsUseDistinctPartsAndKeepMetadata()
    {
        var empty = Worksheet.Create("New Sheet");
        var populated = Worksheet.Create("Hidden Analysis") with
        {
            Visibility = WorksheetVisibility.VeryHidden,
            TabColor = "#6652A8",
            RightToLeft = true,
            DefaultRowHeight = 20,
            ColumnWidths = ImmutableDictionary<int, double>.Empty.Add(0, 31),
            Merges = [new(Guid.NewGuid(), new(At("A1"), At("B1")))],
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(At("A1"), new("Analysis", CellValueKind.Text, new(Bold: true)))
                .Add(At("A2"), new("=Inputs!B1+5"))
        };
        string collision = $"xl/works-sheet-{empty.Id:N}.xml";
        using var source = new MemoryStream();
        source.Write(await Source());
        using (var archive = new ZipArchive(source, ZipArchiveMode.Update, leaveOpen: true))
            Add(archive, collision, new XElement(Extension + "reserved", "opaque source entry"));
        var original = Entries(source.ToArray());
        await using var work = await Open(source.ToArray());
        ExcelSdk.AddWorksheet(work, empty);
        var blank = Entries(await Save(work));
        Assert.Equal(original[collision], blank[collision]);
        Assert.Contains($"xl/works-sheet-{empty.Id:N}-1.xml", blank.Keys);
        ExcelSdk.AddWorksheet(work, populated);
        var saved = await Save(work);
        var edited = Entries(saved);
        Assert.Equal(original[collision], edited[collision]);
        Assert.Equal(original[Inputs], edited[Inputs]);
        var book = Xml(edited["xl/workbook.xml"]);
        var defs = book.Descendants(Sheet + "sheet").ToArray();
        Assert.Equal(new[] { "Inputs", "Totals", "New Sheet", "Hidden Analysis" }, defs.Select(item => Attr(item, "name")));
        Assert.Equal(defs.Length, defs.Select(item => Attr(item, "sheetId")).Distinct().Count());
        Assert.Equal("veryHidden", Attr(defs[^1], "state"));

        await using var reopened = await Open(saved);
        var actual = ExcelSdk.GetDocument(reopened);
        Assert.Equal(populated.Id, actual.Sheets[^1].Id);
        Assert.Equal(empty.Id, actual.Sheets[^2].Id);
        var imported = actual.Sheets[^1];
        Assert.Equal(WorksheetVisibility.VeryHidden, imported.Visibility);
        Assert.True(imported.RightToLeft);
        Assert.Equal(populated.TabColor, imported.TabColor, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(20d, imported.DefaultRowHeight);
        Assert.Equal(31d, imported.ColumnWidths[0]);
        Assert.Equal(populated.Merges[0].Id, Assert.Single(imported.Merges).Id);
        Assert.Equal(FormulaValue.Numeric(17), new WorkbookCalculation(actual).Value(populated.Id, At("A2")));
    }

    [Fact]
    public async Task AppendedWorksheetsUseTheOriginalStrictDialect()
    {
        const string transitionalRelationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        const string strictRelationships = "http://purl.oclc.org/ooxml/officeDocument/relationships";
        XNamespace strict = "http://purl.oclc.org/ooxml/spreadsheetml/main";
        using var source = new MemoryStream();
        source.Write(await Source());
        using (var archive = new ZipArchive(source, ZipArchiveMode.Update, leaveOpen: true))
        {
            foreach (var entry in archive.Entries.Where(entry => entry.Name.EndsWith(".xml", StringComparison.Ordinal) ||
                entry.Name.EndsWith(".rels", StringComparison.Ordinal)))
            {
                using var part = entry.Open();
                using var reader = new StreamReader(part, leaveOpen: true);
                string xml = reader.ReadToEnd().Replace(Sheet.NamespaceName, strict.NamespaceName, StringComparison.Ordinal)
                    .Replace(transitionalRelationships, strictRelationships, StringComparison.Ordinal);
                part.SetLength(0);
                part.Position = 0;
                part.Write(System.Text.Encoding.UTF8.GetBytes(xml));
            }
        }
        var original = Entries(source.ToArray());
        await using var work = await Open(source.ToArray());
        var report = Worksheet.Create("Strict Report") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(At("A1"), new("=Inputs!B1+1", Style: new(Bold: true))),
            Merges = [new(Guid.NewGuid(), new(At("A1"), At("B1")))]
        };
        ExcelSdk.AddWorksheet(work, report);
        var exported = await Save(work);
        var edited = Entries(exported);
        Assert.Equal(original[Inputs], edited[Inputs]);
        var definition = Xml(edited["xl/workbook.xml"]).Descendants(strict + "sheet").Last();
        string relation = (string)definition.Attribute(XName.Get("id", strictRelationships))!;
        var target = Xml(edited[WorkbookRelationships]).Elements(Relationships + "Relationship")
            .Single(item => Attr(item, "Id") == relation);
        Assert.Equal(strictRelationships + "/worksheet", Attr(target, "Type"));
        var sheet = Xml(edited["xl/" + Attr(target, "Target")]);
        Assert.All(sheet.DescendantsAndSelf(), item => Assert.Equal(strict, item.Name.Namespace));
        await using var reopened = await Open(exported);
        var model = ExcelSdk.GetDocument(reopened);
        Assert.Equal(report.Merges[0].Id, Assert.Single(model.Sheets[^1].Merges).Id);
        Assert.Equal(FormulaValue.Numeric(13), new WorkbookCalculation(model).Value(report.Id, At("A1")));
    }

    [Fact]
    public async Task AWorksheetCanBeAppendedAfterNativeAxisEditsInTheSameSave()
    {
        var removed = new WorksheetScenario(Guid.NewGuid(), "Old", [new(At("A1"), FormulaValue.Numeric(3))]);
        var remaining = new WorksheetScenario(Guid.NewGuid(), "Revised", [new(At("A2"), FormulaValue.Numeric(10))]);
        var first = Worksheet.Create("Inputs") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(At("A2"), new("8")).Add(At("B2"), new("=A2*2")),
            ScenarioSet = new([removed, remaining], remaining.Id)
        };
        await using var seed = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [first]));
        await using var work = await Open(await Save(seed));
        Set(work, new DeleteWorksheetAxis(first.Id, WorksheetAxis.Row, 0, 1));
        var reports = Worksheet.Create("Report") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(At("C2"), new("=Inputs!B1+1"))
        };
        ExcelSdk.AddWorksheet(work, reports);
        ExcelSdk.MoveWorksheet(work, reports.Id, first.Id);
        var preview = work.PreviewSave(WorksFormat.Xlsx);
        Assert.False(preview.RequiresConfirmation);
        Assert.Contains(preview.Notices, notice => notice.Code == "XLS-PACKAGE-STRUCTURE-PRESERVED");
        Assert.Contains(preview.Notices, notice => notice.Code == "XLS-PACKAGE-WORKSHEET-APPEND");
        await using var reopened = await Open(await Save(work));
        var actual = ExcelSdk.GetDocument(reopened);
        Assert.Equal("=A1*2", actual.Sheets[1].Cells[At("B1")].Input);
        var scenario = Assert.Single(actual.Sheets[1].ScenarioSet!.Items);
        Assert.Equal(remaining.Id, scenario.Id);
        Assert.Equal(At("A1"), Assert.Single(scenario.Inputs).Address);
        Assert.Equal(reports.Id, actual.Sheets[0].Id);
        Assert.Equal(FormulaValue.Numeric(17), new WorkbookCalculation(actual).Value(reports.Id, At("C2")));
    }

    [Fact]
    public async Task TableRenamesAndAutoGrowthCanFollowAnAxisEditInOneNativeSave()
    {
        var source = Worksheet.Create("Inputs");
        var target = Worksheet.Create("Totals");
        var table = new WorkbookTable(Guid.NewGuid(), "Orders", new(At("A1"), At("B2")),
            [new("Quantity"), new("Net", "=Orders[@Quantity]*2")]);
        var chart = new WorksheetChart(Guid.NewGuid(), "Net", WorksheetChartKind.Column, new(new(At("E1"))),
            [new(Guid.NewGuid(), "Net", new("=Orders[Net]"))]);
        var name = new WorkbookDefinedName(Guid.NewGuid(), "NetOrders", null, "=SUM(Orders[Net])");
        byte[] original;
        await using (var seed = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [source, target with { Charts = [chart] }])
        {
            DefinedNames = [name]
        }))
        {
            Set(seed, new EditBatch([
                new SetCells(source.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(At("A2"), new("4", CellValueKind.Number))),
                new SetWorkbookTable(source.Id, table),
                new SetCells(target.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(At("A1"), new("=NetOrders")))]));
            original = await Save(seed);
        }

        await using var work = await Open(original);
        Set(work, new InsertWorksheetAxis(source.Id, WorksheetAxis.Row, 0, 1));
        var moved = Assert.Single(ExcelSdk.GetDocument(work).Sheets[0].Tables);
        Set(work, new SetWorkbookTable(source.Id, moved with { Name = "Ledger" }));
        Set(work, new SetCells(source.Id, ImmutableDictionary<CellAddress, Cell?>.Empty
            .Add(At("A2"), new("Units", CellValueKind.Text)).Add(At("A4"), new("5", CellValueKind.Number))));

        var preview = work.PreviewSave(WorksFormat.Xlsx);
        Assert.False(preview.RequiresConfirmation);
        Assert.Contains(preview.Notices, notice => notice.Code == "XLS-PACKAGE-STRUCTURE-PRESERVED");
        byte[] edited = await Save(work);
        var before = Entries(original);
        var after = Entries(edited);
        Assert.Equal(before["xl/styles.xml"], after["xl/styles.xml"]);
        Assert.Equal(before["xl/worksheets/_rels/sheet1.xml.rels"], after["xl/worksheets/_rels/sheet1.xml.rels"]);
        var native = Xml(after["xl/tables/table1.xml"]);
        Assert.Equal("Ledger", Attr(native, "displayName"));
        Assert.Equal("A2:B4", Attr(native, "ref"));
        Assert.Equal("Units", Attr(native.Descendants(Sheet + "tableColumn").First(), "name"));
        Assert.Equal("Ledger[[#This Row],[Units]]*2", native.Descendants(Sheet + "calculatedColumnFormula").Single().Value);
        Assert.Equal("Ledger[[#This Row],[Units]]*2", StoredCell(after, Inputs, "B4").Element(Sheet + "f")!.Value);
        Assert.Equal("10", StoredCell(after, Inputs, "B4").Element(Sheet + "v")!.Value);
        Assert.Equal("Ledger[Net]", Xml(after["xl/charts/chart1.xml"]).Descendants().Single(element => element.Name.LocalName == "f").Value);
        Assert.Equal("SUM(Ledger[Net])", Xml(after["xl/workbook.xml"]).Descendants(Sheet + "definedName").Single().Value);
        await using var reopened = await Open(edited);
        var book = ExcelSdk.GetDocument(reopened);
        Assert.Equal(table.Id, Assert.Single(book.Sheets[0].Tables).Id);
        Assert.Equal(FormulaValue.Numeric(18), new WorkbookCalculation(book).Value(target.Id, At("A1")));
    }

    [Fact]
    public async Task NativeTableMovesAcrossSheetsAndInsertsCalculatedCellsOnTheNextSave()
    {
        var source = Worksheet.Create("Inputs") with { ManuallyHiddenRows = [3] };
        var target = Worksheet.Create("Totals");
        var table = new WorkbookTable(Guid.NewGuid(), "Orders", new(At("A1"), At("C4")),
            [new("Units"), new("Region"), new("Net", "=A2*2", WorkbookTableTotalsFunction.Sum)], HasTotalsRow: true)
        {
            FilterColumns = [new(1, new WorksheetValueFilter(["East"]))],
            SortState = new(new(At("A2"), At("C3")), [new(0)], new(TextOrder: WorksheetSortTextOrder.Regional))
        };
        var chart = new WorksheetChart(Guid.NewGuid(), "Totals by row", WorksheetChartKind.Column, new(new(At("I1"))),
            [new(Guid.NewGuid(), "Net", new("=Inputs!$C$2:$C$3"))]);
        var other = new WorkbookTable(Guid.NewGuid(), "StatusLog", Single("D1"), [new("Status")]);
        byte[] original;
        await using (var seed = ExcelSdk.FromDocument(new(Guid.NewGuid(), [source, target with { Charts = [chart] }])))
        {
            Set(seed, new EditBatch([
                new SetCells(source.Id, ImmutableDictionary<CellAddress, Cell?>.Empty
                    .Add(At("A2"), new("4", CellValueKind.Number)).Add(At("B2"), new("East", CellValueKind.Text))
                    .Add(At("A3"), new("7", CellValueKind.Number)).Add(At("B3"), new("West", CellValueKind.Text))),
                new SetWorkbookTable(source.Id, table),
                new SetWorkbookTable(target.Id, other),
                new SetCells(target.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(At("A1"), new("=SUM(Orders[Net])")))]));
            original = await Save(seed);
        }

        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".xlsx");
        try
        {
            await File.WriteAllBytesAsync(path, original);
            await using var work = await ExcelSdk.OpenAsync(path);
            Assert.Throws<WorksSdkException>(() => ExcelSdk.MoveCells(work,
                new(source.Id, Single("A1"), target.Id, At("E8"), Guid.NewGuid())));
            Assert.True(ExcelSdk.MoveCells(work, new(source.Id, table.Range, target.Id, At("E8"), Guid.NewGuid())).Changed);
            Assert.True(work.Undo());
            Assert.Equal(table.Id, Assert.Single(ExcelSdk.GetDocument(work).Sheets[0].Tables).Id);
            Assert.True(work.Redo());
            Assert.False(work.PreviewSave(WorksFormat.Xlsx).RequiresConfirmation);
            await work.SaveAsync(path);

            Set(work, new InsertWorksheetAxis(target.Id, WorksheetAxis.Row, 9, 1));
            Assert.True(ExcelSdk.MoveColumns(work, target.Id, 6, 1, 4).Changed);
            var preview = work.PreviewSave(WorksFormat.Xlsx);
            Assert.Contains(preview.Notices, notice => notice.Code == "XLS-PACKAGE-STRUCTURE-PRESERVED");
            await work.SaveAsync(path);

            var parts = Entries(await File.ReadAllBytesAsync(path));
            Assert.Equal(Entries(original)["xl/tables/table2.xml"], parts["xl/tables/table2.xml"]);
            var node = Xml(parts["xl/tables/table1.xml"]);
            Assert.Equal("E8:G12", Attr(node, "ref"));
            Assert.Equal("2", Attr(node.Descendants(Sheet + "filterColumn").Single(), "colId"));
            Assert.Equal("F9*2", node.Descendants(Sheet + "calculatedColumnFormula").Single().Value);
            Assert.Equal("F9:F11", Attr(node.Descendants(Sheet + "sortCondition").Single(), "ref"));
            Assert.Equal("F10*2", StoredCell(parts, Totals, "E10").Element(Sheet + "f")!.Value);
            Assert.Equal("8", StoredCell(parts, Totals, "E12").Element(Sheet + "v")!.Value);
            Assert.Equal("22", StoredCell(parts, Totals, "A1").Element(Sheet + "v")!.Value);
            Assert.Equal("Totals!$E$9:$E$11", Xml(parts["xl/charts/chart1.xml"]).Descendants()
                .Single(element => element.Name.LocalName == "f").Value);
            await using var reopened = await ExcelSdk.OpenAsync(path);
            var saved = ExcelSdk.GetDocument(reopened);
            Assert.Empty(saved.Sheets[0].Tables);
            Assert.Equal(3, Assert.Single(saved.Sheets[0].ManuallyHiddenRows));
            Assert.Equal(new[] { other.Id, table.Id }, saved.Sheets[1].Tables.Select(item => item.Id));
            Assert.Equal(new[] { 9, 10 }, new WorkbookCalculation(saved).GetRowVisibility(target.Id).FilteredRows.ToArray());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task StructuralBatchAndFollowingCellEditSaveInTheOriginalPackage()
    {
        using var source = Rewrite(await Source(), archive =>
        {
            Mutate(archive, Inputs, sheet =>
            {
                sheet.Element(Sheet + "extLst")!.Remove();
                var data = sheet.Element(Sheet + "sheetData")!;
                var rich = data.Descendants(Sheet + "c").Single(cell => Attr(cell, "r") == "A2");
                rich.SetAttributeValue("t", "inlineStr");
                rich.ReplaceNodes(new XElement(Sheet + "is",
                    new XElement(Sheet + "r", new XElement(Sheet + "rPr", new XElement(Sheet + "b")), new XElement(Sheet + "t", "富文本")),
                    new XElement(Sheet + "r", new XElement(Sheet + "t", "保留"))));
                data.Add(new XElement(Sheet + "row", new XAttribute("r", 3), new XAttribute("ht", 25), new XAttribute("customHeight", 1),
                    new XElement(Sheet + "c", new XAttribute("r", "A3"), new XElement(Sheet + "v", 9))));
                data.AddAfterSelf(new XElement(Sheet + "mergeCells", new XAttribute("count", 1),
                        new XElement(Sheet + "mergeCell", new XAttribute("ref", "D4:E4"))),
                    new XElement(Sheet + "conditionalFormatting", new XAttribute("sqref", "A1:A3"),
                        new XElement(Sheet + "cfRule", new XAttribute("type", "expression"), new XAttribute("priority", 1),
                            new XElement(Sheet + "formula", "A1>0"))),
                    new XElement(Sheet + "dataValidations", new XAttribute("count", 1),
                        new XElement(Sheet + "dataValidation", new XAttribute("type", "whole"), new XAttribute("sqref", "C2:C4"),
                            new XElement(Sheet + "formula1", 1), new XElement(Sheet + "formula2", 9))));
            });
            Mutate(archive, Totals, sheet => sheet.Element(Sheet + "sheetData")!.Add(
                new XElement(Sheet + "row", new XAttribute("r", 2), new XElement(Sheet + "c", new XAttribute("r", "A2"),
                    new XElement(Sheet + "f", "Inputs!A3+1"), new XElement(Sheet + "v", 10)))));
        });
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".xlsx");
        try
        {
            await File.WriteAllBytesAsync(path, source.ToArray());
            await using var work = await ExcelSdk.OpenAsync(path);
            var workbook = ExcelSdk.GetDocument(work);
            Guid id = workbook.Sheets[0].Id;
            Set(work, new EditBatch([
                new InsertWorksheetAxis(id, WorksheetAxis.Row, 0, 1),
                new DeleteWorksheetAxis(id, WorksheetAxis.Row, 3, 1),
                new MoveWorksheetAxis(id, WorksheetAxis.Column, 0, 1, 2),
                new SetCells(id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(At("B2"), new("10", CellValueKind.Number)))]));
            var preview = work.PreviewSave(WorksFormat.Xlsx);
            Assert.False(preview.RequiresConfirmation);
            Assert.Contains(preview.Notices, notice => notice.Code == "XLS-PACKAGE-STRUCTURE-PRESERVED");
            await work.SaveAsync(path);

            var original = Entries(source.ToArray());
            var result = Entries(await File.ReadAllBytesAsync(path));
            foreach (string part in new[] { ExtensionPart, "xl/styles.xml", "xl/worksheets/_rels/sheet2.xml.rels" })
                Assert.Equal(original[part], result[part]);
            Assert.DoesNotContain(Chain, result.Keys);
            Assert.Equal("B2*3", StoredCell(result, Inputs, "A2").Element(Sheet + "f")!.Value);
            Assert.Equal("30", StoredCell(result, Inputs, "A2").Element(Sheet + "v")!.Value);
            Assert.Equal("31", StoredCell(result, Totals, "A1").Element(Sheet + "v")!.Value);
            Assert.Equal("#REF!+1", StoredCell(result, Totals, "A2").Element(Sheet + "f")!.Value);
            Assert.Equal("#REF!", StoredCell(result, Totals, "A2").Element(Sheet + "v")!.Value);
            Assert.True(XNode.DeepEquals(StoredCell(original, Inputs, "A2").Element(Sheet + "is"),
                StoredCell(result, Inputs, "B3").Element(Sheet + "is")));
            var transformed = Xml(result[Inputs]);
            Assert.Equal("D4:E4", Attr(transformed.Descendants(Sheet + "mergeCell").Single(), "ref"));
            Assert.Equal("B2:B3", Attr(transformed.Element(Sheet + "conditionalFormatting")!, "sqref"));
            Assert.Equal("B2>0", transformed.Descendants(Sheet + "formula").Single().Value);
            Assert.Equal("C3:C4", Attr(transformed.Descendants(Sheet + "dataValidation").Single(), "sqref"));

            Set(work, new SetCells(id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(At("G1"), new("随后的普通编辑"))));
            Assert.Contains(work.PreviewSave(WorksFormat.Xlsx).Notices, notice => notice.Code == "XLS-PACKAGE-PRESERVED");
            await work.SaveAsync(path);
            Set(work, new InsertWorksheetAxis(id, WorksheetAxis.Row, 1, 1));
            await work.SaveAsync(path);
            var after = Entries(await File.ReadAllBytesAsync(path));
            Assert.True(XNode.DeepEquals(StoredCell(original, Inputs, "A2").Element(Sheet + "is"),
                StoredCell(after, Inputs, "B4").Element(Sheet + "is")));
            Assert.Equal("B3*3", StoredCell(after, Inputs, "A3").Element(Sheet + "f")!.Value);
            await using var reopened = await ExcelSdk.OpenAsync(path);
            Assert.Equal(workbook.Id, ExcelSdk.GetDocument(reopened).Id);
            Assert.Equal(id, ExcelSdk.GetDocument(reopened).Sheets[0].Id);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task NativeStructureConflictRequiresACopyAndKeepsSourceBytes()
    {
        byte[] source = await Source(shared: true, orphan: true);
        await using var work = await Open(source);
        Set(work, new InsertWorksheetAxis(ExcelSdk.GetDocument(work).Sheets[0].Id, WorksheetAxis.Row, 0, 1));
        var preview = work.PreviewSave(WorksFormat.Xlsx);
        Assert.True(preview.RequiresConfirmation);
        Assert.Contains(preview.Notices, notice => notice.Code == "XLS-PACKAGE-STRUCTURE-REFERENCES" &&
            notice.Location == Inputs);
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<WorksSdkException>(() => work.SaveCopyAsync(output, WorksFormat.Xlsx));
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public async Task UpdatesNativeCellsViewsAndCachesAndKeepsUntouchedPartsAndIdentities()
    {
        byte[] original = await Source();
        await using var work = await Open(original);
        var book = ExcelSdk.GetDocument(work);
        Guid inputs = book.Sheets[0].Id;
        const string text = "  中文 < & _x0041_\r\n🚀\u0001  ";
        Set(work, new SetCells(inputs, ImmutableDictionary<CellAddress, Cell?>.Empty
            .Add(At("A1"), new("10", CellValueKind.Number, book.Sheets[0].Cells[At("A1")].Style))
            .Add(At("A2"), null)
            .Add(At("D10"), new(text, CellValueKind.Text))
            .Add(At("F10"), new("=B1+2"))
            .Add(At("B2"), new("TRUE", CellValueKind.Boolean))));
        Set(work, new SetFrozenPane(inputs, new(1, 0)));

        var preview = work.PreviewSave(WorksFormat.Xlsx);
        Assert.False(preview.RequiresConfirmation);
        Assert.Contains(preview.Notices, notice => notice.Code == "XLS-PACKAGE-PRESERVED");
        byte[] result = await Save(work);
        var before = Entries(original);
        var after = Entries(result);
        Assert.Equal(before[ExtensionPart], after[ExtensionPart]);
        Assert.Equal(before["xl/worksheets/_rels/sheet2.xml.rels"], after["xl/worksheets/_rels/sheet2.xml.rels"]);
        Assert.Equal("third-party rule", Xml(after[Inputs]).Descendants(Extension + "payload").Single().Value);
        Assert.DoesNotContain(Chain, after.Keys);
        Assert.DoesNotContain(Xml(after[WorkbookRelationships]).Elements(),
            relation => ((string?)relation.Attribute("Type"))?.EndsWith("/calcChain") == true);
        Assert.Equal("30", StoredCell(after, Inputs, "B1").Element(Sheet + "v")!.Value);
        Assert.Equal("32", StoredCell(after, Inputs, "F10").Element(Sheet + "v")!.Value);
        Assert.Equal("31", StoredCell(after, Totals, "A1").Element(Sheet + "v")!.Value);
        Assert.Equal(before["xl/styles.xml"], after["xl/styles.xml"]);

        await using var reopened = await Open(result);
        var saved = ExcelSdk.GetDocument(reopened);
        Assert.Equal(book.Id, saved.Id);
        Assert.Equal(book.Sheets.Select(item => item.Id), saved.Sheets.Select(item => item.Id));
        Assert.Equal(text, saved.Sheets[0].Cells[At("D10")].Input);
        Assert.Equal(CellValueKind.Boolean, saved.Sheets[0].Cells[At("B2")].ValueKind);
        Assert.False(saved.Sheets[0].Cells.ContainsKey(At("A2")));
        Assert.Equal(new FrozenWorksheetPane(1, 0), saved.Sheets[0].FrozenPane);
        Assert.Equal(result, await Save(reopened));
    }

    [Fact]
    public async Task ValueEditKeepsCalculationChainAndManualCalculationSettings()
    {
        byte[] original = await Source(manual: true);
        await using var work = await Open(original);
        var sheet = ExcelSdk.GetDocument(work).Sheets[0];
        Set(work, new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty
            .Add(At("A1"), new("14", CellValueKind.Number, sheet.Cells[At("A1")].Style))));
        var preview = work.PreviewSave(WorksFormat.Xlsx);
        Assert.Contains(preview.Notices, notice => notice.Code == "XLS-PACKAGE-RECALC" && notice.Impact == CompatibilityImpact.Limited);
        Assert.False(preview.RequiresConfirmation);
        var before = Entries(original);
        var after = Entries(await Save(work));
        Assert.Equal(before[Chain], after[Chain]);
        using var originalWorkbook = new MemoryStream(before["xl/workbook.xml"]);
        using var savedWorkbook = new MemoryStream(after["xl/workbook.xml"]);
        var originalSettings = XElement.Load(originalWorkbook).Element(Sheet + "calcPr")!;
        var savedSettings = XElement.Load(savedWorkbook).Element(Sheet + "calcPr")!;
        Assert.Equal("0", Attr(savedSettings, "calcCompleted"));
        savedSettings.Attribute("calcCompleted")!.Remove();
        Assert.True(XNode.DeepEquals(originalSettings, savedSettings));
        Assert.Equal(before[Totals], after[Totals]);
        Assert.Equal("12", StoredCell(after, Inputs, "B1").Element(Sheet + "v")!.Value);

        await using var pending = await Open(await Save(work));
        var pendingBook = ExcelSdk.GetDocument(pending);
        var pendingResult = new WorkbookCalculation(pendingBook).Inspect(sheet.Id, At("B1"));
        Assert.Equal(12, pendingResult.Value.Number);
        Assert.True(pendingResult.NeedsRecalculation);
        Assert.Equal(WorkbookFormulaResultOrigin.Imported, pendingResult.ResultOrigin);

        Assert.True((await ExcelSdk.RecalculateAsync(pending)).Changed);
        var recalculated = await Save(pending);
        var entries = Entries(recalculated);
        Assert.Equal(before[Chain], entries[Chain]);
        Assert.Equal(before[ExtensionPart], entries[ExtensionPart]);
        Assert.True(XNode.DeepEquals(StoredCell(before, Inputs, "B1").Element(Sheet + "f"), StoredCell(entries, Inputs, "B1").Element(Sheet + "f")));
        Assert.Equal("42", StoredCell(entries, Inputs, "B1").Element(Sheet + "v")!.Value);
        Assert.Equal("43", StoredCell(entries, Totals, "A1").Element(Sheet + "v")!.Value);
        await using var restored = await Open(recalculated);
        var cleanBook = ExcelSdk.GetDocument(restored);
        Assert.False(new WorkbookCalculation(cleanBook).Inspect(sheet.Id, At("B1")).NeedsRecalculation);
    }

    [Fact]
    public async Task UnrelatedEditKeepsAnOrphanedSharedFormulaAndTargetedEditReportsItsLocation()
    {
        byte[] source = await Source(shared: true, orphan: true);
        await using var work = await Open(source);
        var sheet = ExcelSdk.GetDocument(work).Sheets[0];
        var before = Entries(source);
        Set(work, new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(At("D1"), new("Independent"))));
        Assert.False(work.PreviewSave(WorksFormat.Xlsx).RequiresConfirmation);
        var after = Entries(await Save(work));
        Assert.True(XNode.DeepEquals(StoredCell(before, Inputs, "B1"), StoredCell(after, Inputs, "B1")));
        Assert.True(XNode.DeepEquals(StoredCell(before, Inputs, "B2"), StoredCell(after, Inputs, "B2")));

        Set(work, new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty
            .Add(At("B2"), new("5", CellValueKind.Number, sheet.Cells[At("B2")].Style))));
        var preview = work.PreviewSave(WorksFormat.Xlsx);
        Assert.Contains(preview.Notices, notice => notice.Code == "XLS-PACKAGE-CELL-EXTENSION" && notice.Location == "Inputs!B2");
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<WorksSdkException>(() => work.SaveCopyAsync(output, WorksFormat.Xlsx));
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public async Task SharedFormulaCanRecalculateOverrideAndRemasterBeforeAStructuralSave()
    {
        using var source = Rewrite(await Source(shared: true), archive => Mutate(archive, Inputs, sheet =>
        {
            sheet.Element(Sheet + "extLst")!.Remove();
            var data = sheet.Element(Sheet + "sheetData")!;
            data.Descendants(Sheet + "f").First().SetAttributeValue("ref", "B1:B4");
            data.Add(Row(3, Number("A3", 2), Shared("B3", 0, 6)), Row(4, Number("A4", 8), Shared("B4", 0, 24)),
                Row(10, Number("A10", 5), Shared("D10", 1, 17, "D10:D11", "$B$1+A10")),
                Row(11, Number("A11", 6), Shared("D11", 1, 18)));
        }));
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".xlsx");
        try
        {
            await File.WriteAllBytesAsync(path, source.ToArray());
            await using var work = await ExcelSdk.OpenAsync(path);
            var before = ExcelSdk.GetDocument(work);
            Guid id = before.Sheets[0].Id;
            Assert.Equal("=A4*3", before.Sheets[0].Cells[At("B4")].Input);
            Assert.Equal(FormulaValue.Numeric(24), new WorkbookCalculation(before).Value(id, At("B4")));

            Set(work, Edit("A4", "9"));
            await work.SaveAsync(path);
            var recalculated = Entries(await File.ReadAllBytesAsync(path));
            Assert.Equal("27", StoredCell(recalculated, Inputs, "B4").Element(Sheet + "v")!.Value);
            Assert.Equal("shared", Attr(StoredCell(recalculated, Inputs, "B4").Element(Sheet + "f")!, "t"));

            Set(work, Edit("B2", "99"));
            Set(work, Edit("B1", "10"));
            await work.SaveAsync(path);
            var rebased = Entries(await File.ReadAllBytesAsync(path));
            Assert.Null(StoredCell(rebased, Inputs, "B2").Element(Sheet + "f"));
            Assert.Equal("11", StoredCell(rebased, Totals, "A1").Element(Sheet + "v")!.Value);
            var promoted = StoredCell(rebased, Inputs, "B3").Element(Sheet + "f")!;
            Assert.Equal("B3:B4", Attr(promoted, "ref"));
            Assert.Equal("A3*3", promoted.Value);
            Assert.DoesNotContain(Chain, rebased.Keys);

            Set(work, new InsertWorksheetAxis(id, WorksheetAxis.Row, 3, 1));
            Assert.False(work.PreviewSave(WorksFormat.Xlsx).RequiresConfirmation);
            await work.SaveAsync(path);
            var output = Entries(await File.ReadAllBytesAsync(path));
            var expanded = StoredCell(output, Inputs, "B5").Element(Sheet + "f")!;
            Assert.False(expanded.HasAttributes);
            Assert.Equal("A5*3", expanded.Value);
            var shifted = StoredCell(output, Inputs, "D11").Element(Sheet + "f")!;
            Assert.Equal("D11:D12", Attr(shifted, "ref"));
            Assert.Equal("$B$1+A11", shifted.Value);
            Assert.Equal("shared", Attr(StoredCell(output, Inputs, "D12").Element(Sheet + "f")!, "t"));
            Assert.Equal(OpaqueBytes, output[ExtensionPart]);
            await using var reopened = await ExcelSdk.OpenAsync(path);
            var saved = ExcelSdk.GetDocument(reopened);
            Assert.Equal("=$B$1+A12", saved.Sheets[0].Cells[At("D12")].Input);
            Assert.Equal(FormulaValue.Numeric(16), new WorkbookCalculation(saved).Value(id, At("D12")));

            SetCells Edit(string address, string value) =>
                new(id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(At(address), new(value, CellValueKind.Number)));
        }
        finally { File.Delete(path); }

        static XElement Row(int number, params XElement[] cells) => new(Sheet + "row", new XAttribute("r", number), cells);
        static XElement Number(string address, int value) => new(Sheet + "c", new XAttribute("r", address), new XElement(Sheet + "v", value));
        static XElement Shared(string address, int index, int value, string? range = null, string? expression = null) =>
            new(Sheet + "c", new XAttribute("r", address), new XElement(Sheet + "f", new XAttribute("t", "shared"),
                new XAttribute("si", index), range is null ? null : new XAttribute("ref", range), expression), new XElement(Sheet + "v", value));
    }

    [Fact]
    public async Task SignedPackageStillRequiresCompatibilityConfirmationBeforeWriting()
    {
        byte[] source = await Source(signed: true);
        await using var work = await Open(source);
        Assert.Equal(source, await Save(work));
        var sheet = ExcelSdk.GetDocument(work).Sheets[0];
        Set(work, new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty
            .Add(At("A1"), new("6", CellValueKind.Number, sheet.Cells[At("A1")].Style))));
        var preview = work.PreviewSave(WorksFormat.Xlsx);
        Assert.True(preview.RequiresConfirmation);
        Assert.Contains(preview.Notices, notice => notice.Code == "OOXML-SIGNATURE");
        Assert.DoesNotContain(preview.Notices, notice => notice.Code == "XLS-PACKAGE-PRESERVED");
    }

    [Fact]
    public async Task StylingRichTextAndSharedFormulasPreservesTheirNativePayloads()
    {
        var source = await Source(shared: true);
        using var zip = Rewrite(source, archive =>
        {
            Mutate(archive, Inputs, sheet =>
            {
                var rich = sheet.Descendants(Sheet + "c").Single(cell => (string?)cell.Attribute("r") == "A2");
                rich.SetAttributeValue("t", "inlineStr");
                rich.ReplaceNodes(new XElement(Sheet + "is",
                    new XElement(Sheet + "r", new XElement(Sheet + "rPr", new XElement(Sheet + "b")), new XElement(Sheet + "t", "两段")),
                    new XElement(Sheet + "r", new XElement(Sheet + "t", "字符"))));
            });
            Mutate(archive, "xl/styles.xml", sheet =>
            {
                sheet.Element(Sheet + "fonts")!.Elements().First().AddFirst(new XElement(Sheet + "outline"));
                sheet.Element(Sheet + "cellXfs")!.Elements().First().SetAttributeValue("quotePrefix", 1);
            });
        });
        source = zip.ToArray();
        await using var work = await Open(source);
        var sheet = ExcelSdk.GetDocument(work).Sheets[0];
        Assert.True(ExcelSdk.SetCellFont(work, sheet.Id, Single("A2"), new(Bold: true)).Changed);
        Assert.True(ExcelSdk.SetCellAlignment(work, sheet.Id, Single("A2"), new(WrapText: true)).Changed);
        Assert.True(ExcelSdk.SetNumberFormat(work, sheet.Id, Single("B1"), "0.000").Changed);

        var preview = work.PreviewSave(WorksFormat.Xlsx);
        Assert.False(preview.RequiresConfirmation);
        Assert.Contains(preview.Notices, notice => notice.Code == "XLS-PACKAGE-PRESERVED");
        Assert.DoesNotContain(preview.Notices, notice => notice.Code == "XLS-PACKAGE-RECALC");
        var original = Entries(source);
        var result = await Save(work);
        var saved = Entries(result);
        foreach (var path in new[] { Chain, WorkbookRelationships, ExtensionPart, Totals, "xl/workbook.xml" })
            Assert.Equal(original[path], saved[path]);
        foreach (var address in new[] { "A2", "B1", "B2" })
        {
            var before = StoredCell(original, Inputs, address);
            var after = StoredCell(saved, Inputs, address);
            after.SetAttributeValue("s", before.Attribute("s")?.Value);
            Assert.True(XNode.DeepEquals(before, after));
        }
        var table = Xml(saved["xl/styles.xml"]);
        var formatted = Format(table, StoredCell(saved, Inputs, "A2"));
        var font = table.Element(Sheet + "fonts")!.Elements().ElementAt((int)formatted.Attribute("fontId")!);
        Assert.NotNull(font.Element(Sheet + "outline"));
        Assert.NotNull(font.Element(Sheet + "b"));
        Assert.Equal(Sheet + "b", font.Elements().First().Name);
        Assert.Equal("1", Attr(formatted, "quotePrefix"));
        Assert.Equal("1", Attr(formatted.Element(Sheet + "alignment")!, "wrapText"));
        await using var reopened = await Open(result);
        Assert.Equal("两段字符", ExcelSdk.GetDocument(reopened).Sheets[0].Cells[At("A2")].Input);
    }

    [Fact]
    public async Task FirstStylePartIsAttachedOnceAndReusedForSubsequentSaves()
    {
        using var source = Rewrite(await Source(), archive =>
        {
            archive.GetEntry("xl/styles.xml")!.Delete();
            Mutate(archive, WorkbookRelationships, root =>
                root.Elements().Where(item => Attr(item, "Type")?.EndsWith("/styles") == true).Remove());
            Mutate(archive, "[Content_Types].xml", root =>
                root.Elements().Where(item => Attr(item, "PartName") == "/xl/styles.xml").Remove());
        });
        string target = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".xlsx");
        try
        {
            await File.WriteAllBytesAsync(target, source.ToArray());
            await using var work = await ExcelSdk.OpenAsync(target);
            var sheet = ExcelSdk.GetDocument(work).Sheets[0];
            Assert.True(ExcelSdk.SetNumberFormat(work, sheet.Id, Single("F1"), "0.00000").Changed);
            await work.SaveAsync(target);
            var first = Entries(await File.ReadAllBytesAsync(target));

            Assert.True(ExcelSdk.SetNumberFormat(work, sheet.Id, Single("F2"), "0.00000").Changed);
            await work.SaveAsync(target);
            var second = Entries(await File.ReadAllBytesAsync(target));
            Assert.Equal(first["xl/styles.xml"], second["xl/styles.xml"]);
            Assert.Equal(first[WorkbookRelationships], second[WorkbookRelationships]);
            Assert.Single(Xml(second[WorkbookRelationships]).Elements(),
                relation => Attr(relation, "Type")?.EndsWith("/styles") == true);
            Assert.Equal(Attr(StoredCell(second, Inputs, "F1"), "s"), Attr(StoredCell(second, Inputs, "F2"), "s"));
            Assert.Equal("0.00000", Xml(second["xl/styles.xml"]).Descendants(Sheet + "numFmt").Single().Attribute("formatCode")!.Value);
        }
        finally { File.Delete(target); }
    }

    [Fact]
    public async Task ApplyingExistingNamedStyleKeepsNativeBaseAndDirectOverrides()
    {
        var data = Worksheet.Create("Budget") with { Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(At("A1"), new("125")) };
        var definition = new WorksheetNamedStyle("Local budget", new CellStyle(Bold: true) { NumberFormatCode = "0.000", Locked = false });
        await using var seed = ExcelSdk.FromDocument(new(Guid.NewGuid(), [data]) { NamedCellStyles = [definition] });
        await using var work = await Open(await Save(seed));
        Assert.True(ExcelSdk.ApplyNamedCellStyle(work, data.Id, Single("A1"), definition.Name).Changed);
        Assert.True(ExcelSdk.SetCellFont(work, data.Id, Single("A1"), new(Bold: false, Italic: true)).Changed);
        var original = ExcelSdk.GetDocument(work).Sheets[0].Cells[At("A1")];
        Set(work, new SetCells(data.Id, ImmutableDictionary<CellAddress, Cell?>.Empty
            .Add(At("A1"), original with { Style = original.Style! with { Locked = null } })));
        byte[] result = await Save(work);
        var parts = Entries(result);
        var styles = Xml(parts["xl/styles.xml"]);
        var applied = Format(styles, StoredCell(parts, Inputs, "A1"));
        var named = styles.Element(Sheet + "cellStyles")!.Elements().Single(item => Attr(item, "name") == definition.Name);
        Assert.Equal(Attr(named, "xfId"), Attr(applied, "xfId"));
        Assert.Equal("1", Attr(applied, "applyFont"));
        Assert.Equal("0", Attr(applied, "applyNumberFormat"));
        Assert.Equal("1", Attr(applied, "applyProtection"));
        Assert.NotNull(applied.Element(Sheet + "protection"));
        await using var reopened = await Open(result);
        var style = ExcelSdk.GetDocument(reopened).Sheets[0].Cells[At("A1")].Style!;
        Assert.Equal(definition.Name, style.NamedStyle!.Name);
        Assert.False(style.Bold);
        Assert.True(style.Italic);
        Assert.Equal("0.000", style.NumberFormatCode);
        Assert.Null(style.Locked);
        Assert.True(style.NamedStyle.Inherited.HasFlag(WorksheetStyleParts.Number));
        Assert.False(style.NamedStyle.Inherited.HasFlag(WorksheetStyleParts.Font));
    }

    [Fact]
    public async Task RebuildingAfterRowInsertionReportsOriginalRichTextAndOpaqueCellProperties()
    {
        using var source = Rewrite(await Source(), archive =>
        {
            Mutate(archive, Inputs, sheet =>
            {
                var cell = sheet.Descendants(Sheet + "c").First();
                cell.SetAttributeValue(Extension + "controlState", "unchanged source-only attribute");
                cell.SetAttributeValue("t", "inlineStr");
                cell.ReplaceNodes(new XElement(Sheet + "is",
                    new XElement(Sheet + "r", new XElement(Sheet + "rPr", new XElement(Sheet + "b")),
                        new XElement(Sheet + "t", "Original rich text")),
                    new XElement(Sheet + "rPh", new XAttribute("sb", 0), new XAttribute("eb", 8),
                        new XElement(Sheet + "t", "Original"))));
            });
            Mutate(archive, "xl/styles.xml", styles =>
                styles.Element(Sheet + "cellXfs")!.Elements().First().SetAttributeValue(Extension + "externalStyle", "source-only"));
        });
        await using var work = await Open(source.ToArray());
        var sheet = ExcelSdk.GetDocument(work).Sheets[0];
        Set(work, new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Row, 0, 1));
        var preview = work.PreviewSave(WorksFormat.Xlsx);
        Assert.True(preview.RequiresConfirmation);
        Assert.Contains(preview.Notices, notice => notice.Code == "XLS-PACKAGE-REBUILD-RICH-TEXT" && notice.Location == "Inputs");
        Assert.Contains(preview.Notices, notice => notice.Code == "XLS-PACKAGE-REBUILD-CELL-EXTENSIONS" && notice.Location == "Inputs");
        Assert.Contains(preview.Notices, notice => notice.Code == "XLS-PACKAGE-REBUILD-STYLE-EXTENSIONS" && notice.Location == "xl/styles.xml");
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<WorksSdkException>(() => work.SaveCopyAsync(output, WorksFormat.Xlsx));
        Assert.Equal(0, output.Length);
        await work.SaveCopyAsync(output, WorksFormat.Xlsx, allowLoss: true);
        await using var reopened = await Open(output.ToArray());
        var saved = ExcelSdk.GetDocument(reopened).Sheets[0].Cells[new(1, 0)];
        Assert.Equal("Original rich text", saved.Input);
        Assert.True(Assert.Single(saved.RichText!.Runs).Style!.Bold);
    }

    [Fact]
    public async Task NativeGridSizingSplitsColumnBandsAndKeepsSparseRowsAndSourceMetadata()
    {
        using var source = Rewrite(await Source(), archive => Mutate(archive, Inputs, sheet =>
        {
            sheet.Element(Sheet + "sheetData")!.AddBeforeSelf(new XElement(Sheet + "cols",
                new XElement(Sheet + "col", new XAttribute("min", 5), new XAttribute("max", 7), new XAttribute("width", 14),
                    new XAttribute("style", 0), new XAttribute("bestFit", 1), new XAttribute(Extension + "role", "preserve"))));
            var row = sheet.Descendants(Sheet + "row").Last();
            row.SetAttributeValue("ht", 32);
            row.SetAttributeValue("customHeight", 1);
            row.SetAttributeValue(Extension + "role", "row metadata");
        }));
        var original = Entries(source.ToArray());
        await using var work = await Open(source.ToArray());
        var sheet = ExcelSdk.GetDocument(work).Sheets[0];
        Assert.True(ExcelSdk.SetColumnWidth(work, sheet.Id, WorksheetSelection.Single(Single("F2")), 31).Changed);
        Assert.True(ExcelSdk.AutoFitRows(work, sheet.Id, WorksheetSelection.Single(Single("A2"))).Changed);
        Set(work, new SetWorksheetRowHeight(sheet.Id, 900_000, 45));

        Assert.False(work.PreviewSave(WorksFormat.Xlsx).RequiresConfirmation);
        byte[] bytes = await Save(work);
        var result = Entries(bytes);
        foreach (var part in new[] { Chain, WorkbookRelationships, ExtensionPart, Totals, "xl/styles.xml", "xl/workbook.xml" })
            Assert.Equal(original[part], result[part]);
        var formatted = Xml(result[Inputs]);
        var ranges = formatted.Descendants(Sheet + "col").ToArray();
        Assert.Equal(["5", "6", "7"], ranges.Select(column => Attr(column, "min")));
        Assert.Equal(["5", "6", "7"], ranges.Select(column => Attr(column, "max")));
        Assert.Equal(["14", "31", "14"], ranges.Select(column => Attr(column, "width")));
        Assert.Equal(["1", null, "1"], ranges.Select(column => Attr(column, "bestFit")));
        Assert.All(ranges, column =>
        {
            Assert.Equal("0", Attr(column, "style"));
            Assert.Equal("preserve", column.Attribute(Extension + "role")?.Value);
        });
        var rows = formatted.Descendants(Sheet + "row").ToArray();
        Assert.Equal(["1", "2", "900001"], rows.Select(row => Attr(row, "r")));
        Assert.Null(rows[1].Attribute("ht"));
        Assert.Equal("row metadata", rows[1].Attribute(Extension + "role")?.Value);
        Assert.Equal("45", Attr(rows[2], "ht"));
        Assert.Empty(rows[2].Elements());
        await using var reopened = await Open(bytes);
        var savedSheet = ExcelSdk.GetDocument(reopened).Sheets[0];
        Assert.Equal(31, savedSheet.ColumnWidths[5]);
        Assert.Equal(45, savedSheet.RowHeights[900_000]);
        Assert.False(savedSheet.RowHeights.ContainsKey(1));
    }

    [Fact]
    public async Task ManualVisibilityTracksFilterAndOutlineOverlapAcrossNativeSavesAndUndo()
    {
        var sheet = Worksheet.Create("Filtered") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(At("A1"), new("状态")).Add(At("B1"), new("金额"))
                .Add(At("A2"), new("保留")).Add(At("B2"), new("22", CellValueKind.Number))
                .Add(At("A3"), new("排除")).Add(At("B3"), new("50", CellValueKind.Number))
                .Add(At("A4"), new("保留")).Add(At("B4"), new("18", CellValueKind.Number))
                .Add(At("D1"), new("=SUBTOTAL(109,B2:B4)")),
            AutoFilter = new(new(At("A1"), At("B4")), [new(0, new WorksheetValueFilter(["保留"]))]),
            Outline = new([new(WorksheetAxis.Column, 5, 6, 1, Collapsed: true)])
        };
        await using var seed = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var original = await Save(seed);
        await using var work = await Open(original);
        var rows = WorksheetSelection.Single(new(At("A2"), At("A3")));
        var column = WorksheetSelection.Single(Single("F1"));
        Assert.True(ExcelSdk.SetAxisVisibility(work, sheet.Id, WorksheetAxis.Row, rows, hidden: true).Changed);
        Assert.True(ExcelSdk.SetAxisVisibility(work, sheet.Id, WorksheetAxis.Column, column, hidden: true).Changed);
        Assert.True(work.Undo());
        Assert.Empty(ExcelSdk.GetDocument(work).Sheets[0].ManuallyHiddenColumns);
        Assert.True(work.Redo());
        Assert.False(work.PreviewSave(WorksFormat.Xlsx).RequiresConfirmation);

        byte[] first = await Save(work);
        var parts = Entries(first);
        Assert.Equal("18", StoredCell(parts, Inputs, "D1").Element(Sheet + "v")!.Value);
        Assert.True(XNode.DeepEquals(Xml(Entries(original)[Inputs]).Element(Sheet + "autoFilter"), Xml(parts[Inputs]).Element(Sheet + "autoFilter")));
        await using var reopened = await Open(first);
        var loaded = ExcelSdk.GetDocument(reopened);
        Assert.Equal([1, 2], loaded.Sheets[0].ManuallyHiddenRows.ToArray());
        Assert.Equal([5], loaded.Sheets[0].ManuallyHiddenColumns.ToArray());
        Assert.True(ExcelSdk.SetAxisVisibility(reopened, sheet.Id, WorksheetAxis.Row, rows, hidden: false).Changed);
        Assert.True(ExcelSdk.SetAxisVisibility(reopened, sheet.Id, WorksheetAxis.Column, column, hidden: false).Changed);
        byte[] second = await Save(reopened);
        var savedParts = Entries(second);
        Assert.Equal("40", StoredCell(savedParts, Inputs, "D1").Element(Sheet + "v")!.Value);
        var revised = Xml(savedParts[Inputs]);
        Assert.Equal(["3"], revised.Descendants(Sheet + "row").Where(row => Attr(row, "hidden") == "1").Select(row => Attr(row, "r")));
        await using var restored = await Open(second);
        var restoredBook = ExcelSdk.GetDocument(restored);
        Assert.Empty(restoredBook.Sheets[0].ManuallyHiddenRows);
        Assert.Empty(restoredBook.Sheets[0].ManuallyHiddenColumns);
        Assert.False(new WorkbookCalculation(restoredBook).GetColumnVisibility(sheet.Id).IsVisible(5));
    }

    [Fact]
    public async Task ShowingRowsWithAnOpaqueSourceFilterRequiresAnExplicitCopy()
    {
        using var source = Rewrite(await Source(), archive => Mutate(archive, Inputs, sheet =>
        {
            sheet.Descendants(Sheet + "row").Last().SetAttributeValue("hidden", 1);
            sheet.Element(Sheet + "sheetData")!.AddAfterSelf(new XElement(Sheet + "autoFilter", new XAttribute("ref", "A1:A2"),
                new XElement(Sheet + "filterColumn", new XAttribute("colId", 0), new XElement(Extension + "unsupportedFilter"))));
        }));
        await using var work = await Open(source.ToArray());
        var sheet = ExcelSdk.GetDocument(work).Sheets[0];
        Assert.True(ExcelSdk.SetAxisVisibility(work, sheet.Id, WorksheetAxis.Row, WorksheetSelection.Single(Single("A2")), hidden: false).Changed);
        var preview = work.PreviewSave(WorksFormat.Xlsx);
        Assert.True(preview.RequiresConfirmation);
        Assert.Contains(preview.Notices, notice => notice.Code == "XLS-PACKAGE-ROW-VISIBILITY");
        using var rejected = new MemoryStream();
        await Assert.ThrowsAsync<WorksSdkException>(() => work.SaveCopyAsync(rejected, WorksFormat.Xlsx));
        Assert.Equal(0, rejected.Length);
    }

    private static XElement Format(XElement styles, XElement cell) =>
        styles.Element(Sheet + "cellXfs")!.Elements().ElementAt((int)cell.Attribute("s")!);

    private static CellRange Single(string address) => new(At(address), At(address));

    private static string? Attr(XElement element, string name) => (string?)element.Attribute(name);

    private static MemoryStream Rewrite(byte[] source, Action<ZipArchive> edit)
    {
        var stream = new MemoryStream();
        stream.Write(source);
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true)) edit(zip);
        return stream;
    }

    private static async Task<byte[]> Source(bool manual = false, bool shared = false, bool signed = false, bool orphan = false)
    {
        var inputs = Worksheet.Create("Inputs") with { Cells = ImmutableDictionary<CellAddress, Cell>.Empty
            .Add(At("A1"), new("4", CellValueKind.Number)).Add(At("A2"), new("Clear this"))
            .Add(At("B1"), new("=A1*3")) };
        var totals = Worksheet.Create("Totals") with { Cells = ImmutableDictionary<CellAddress, Cell>.Empty
            .Add(At("A1"), new("=Inputs!B1+1")) };
        await using var seed = ExcelSdk.FromDocument(new(Guid.NewGuid(), [inputs, totals]));
        using var stream = new MemoryStream();
        await seed.SaveCopyAsync(stream, WorksFormat.Xlsx);
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
        {
            Mutate(archive, RootRelationships, root => root.Elements().Where(edge =>
                ((string?)edge.Attribute("Type"))?.EndsWith("/relationships/identity") == true).Remove());
            archive.GetEntry("jalium/identities.xml")!.Delete();
            Mutate(archive, "[Content_Types].xml", root => root.Add(
                new XElement(root.Name.Namespace + "Override", new XAttribute("PartName", "/" + ExtensionPart),
                    new XAttribute("ContentType", "application/octet-stream")),
                new XElement(root.Name.Namespace + "Override", new XAttribute("PartName", "/" + Chain),
                    new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.calcChain+xml"))));
            using (var bytes = archive.CreateEntry(ExtensionPart).Open()) bytes.Write(OpaqueBytes);
            Add(archive, "xl/worksheets/_rels/sheet2.xml.rels", new XElement(Relationships + "Relationships",
                Relation("rIdExample", "urn:example:retained", "../../" + ExtensionPart)));
            Mutate(archive, WorkbookRelationships, root => root.Add(Relation("rIdCalc",
                "http://schemas.openxmlformats.org/officeDocument/2006/relationships/calcChain", "calcChain.xml")));
            Add(archive, Chain, new XElement(Sheet + "calcChain",
                new XElement(Sheet + "c", new XAttribute("r", "B1"), new XAttribute("i", 1)),
                new XElement(Sheet + "c", new XAttribute("r", "A1"), new XAttribute("i", 2))));
            if (manual) Mutate(archive, "xl/workbook.xml", root =>
            {
                root.Element(Sheet + "calcPr")!.SetAttributeValue("calcMode", "manual");
                root.Element(Sheet + "calcPr")!.SetAttributeValue("fullCalcOnLoad", "0");
            });
            Mutate(archive, Inputs, root =>
            {
                root.Add(new XElement(Sheet + "extLst", new XElement(Sheet + "ext", new XAttribute("uri", "urn:example:retained"),
                    new XElement(Extension + "payload", "third-party rule"))));
                if (!shared) return;
                var f = root.Descendants(Sheet + "f").Single();
                f.Add(new XAttribute("t", "shared"), new XAttribute("si", 0), new XAttribute("ref", "B1:B2"));
                root.Descendants(Sheet + "row").Last().Add(new XElement(Sheet + "c", new XAttribute("r", "B2"),
                    new XElement(Sheet + "f", new XAttribute("t", "shared"), new XAttribute("si", orphan ? 1 : 0)), new XElement(Sheet + "v", 0)));
            });
            if (signed)
            {
                Mutate(archive, RootRelationships, root => root.Add(Relation("rIdPackageSignature",
                    "http://schemas.openxmlformats.org/package/2006/relationships/digital-signature/origin", "other/signature-origin.sigs")));
                using var marker = archive.CreateEntry("other/signature-origin.sigs").Open();
                marker.Write("<signature/>"u8);
            }
        }
        return stream.ToArray();
    }

    private static XElement Relation(string id, string type, string target) => new(Relationships + "Relationship",
        new XAttribute("Id", id), new XAttribute("Type", type), new XAttribute("Target", target));

    private static void Add(ZipArchive archive, string path, XElement tree)
    {
        using var output = archive.CreateEntry(path).Open();
        tree.Save(output);
    }

    private static void Mutate(ZipArchive archive, string path, Action<XElement> edit)
    {
        using var part = archive.GetEntry(path)!.Open();
        var root = XElement.Load(part);
        edit(root);
        part.SetLength(0);
        part.Position = 0;
        root.Save(part);
    }

    private static Dictionary<string, byte[]> Entries(byte[] payload)
    {
        using var zip = new ZipArchive(new MemoryStream(payload), ZipArchiveMode.Read);
        return zip.Entries.ToDictionary(entry => entry.FullName, entry =>
        {
            using var stream = entry.Open();
            using var contents = new MemoryStream();
            stream.CopyTo(contents);
            return contents.ToArray();
        });
    }

    private static string RelatedPart(Dictionary<string, byte[]> parts, string from, string type, string? id = null)
    {
        int split = from.LastIndexOf('/') + 1;
        string relationships = from[..split] + "_rels/" + from[split..] + ".rels";
        var edge = Assert.Single(Xml(parts[relationships]).Elements(Relationships + "Relationship"), item =>
            Attr(item, "Type")!.EndsWith("/" + type, StringComparison.Ordinal) && (id is null || Attr(item, "Id") == id));
        return Uri.UnescapeDataString(new Uri(new Uri("https://package.example/" + from), Attr(edge, "Target")!).AbsolutePath.TrimStart('/'));
    }

    private static XElement Xml(byte[] bytes) => XElement.Load(new MemoryStream(bytes));
    private static XElement StoredCell(Dictionary<string, byte[]> parts, string path, string address) =>
        Xml(parts[path]).Descendants(Sheet + "c").Single(cell => (string?)cell.Attribute("r") == address);
    private static CellAddress At(string location) => CellAddress.TryParse(location, out var result) ? result : throw new ArgumentException(nameof(location));
    private static Task<WorksSession> Open(byte[] package) => ExcelSdk.OpenAsync(new MemoryStream(package), new("Workbook.xlsx"));
    private static async Task<byte[]> Save(WorksSession workbook)
    {
        using var output = new MemoryStream();
        await workbook.SaveCopyAsync(output, WorksFormat.Xlsx);
        return output.ToArray();
    }

    private static void Set(WorksSession session, DocumentEdit command) =>
        Assert.True(session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(),
            "source-package-test", [command])).Changed);
}
