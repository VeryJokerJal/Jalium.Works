using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorkbookDefinedNameTests
{
    [Fact]
    public void ResolvesWorksheetScopeConstantsAndRangesAcrossFunctions()
    {
        var data = Sheet("Source Data", "2", "9", "=Rate", "='Review Copy'!Rate", "=SUM(Numbers)");
        var review = Sheet("Review Copy", "=RATE", "=SUM(Numbers)+INDEX(Numbers,2)", "=SUM(INDIRECT(\"Numbers\"))",
            "=XLOOKUP(9,Numbers,Numbers)", "=Revenue", "=SUM(LocalValue)");
        WorkbookDefinedName[] definitions =
        [
            new(Guid.NewGuid(), "Rate", null, "=7"),
            new(Guid.NewGuid(), "Rate", review.Id, "=13"),
            new(Guid.NewGuid(), "Numbers", null, "='Source Data'!$A$1:$A$2"),
            new(Guid.NewGuid(), "LocalValue", review.Id, "=$A$1"),
            new(Guid.NewGuid(), "Revenue", null, "=SUM(Numbers) * 3")
        ];
        var calc = new WorkbookCalculation(new WorkbookDocument(Guid.NewGuid(), [data, review]) { DefinedNames = [.. definitions] });
        Assert.Equal(new double[] { 2, 9, 7, 13, 11 }, Values(calc, data, 5));
        Assert.Equal(new double[] { 13, 20, 11, 9, 33, 13 }, Values(calc, review, 6));
    }

    [Fact]
    public void CyclesInDefinedNamesAndTheirTargetCellsReturnStructuredErrors()
    {
        var sheet = Sheet("Sheet 1", "=OneName", "=CellLoop", "=Relative", "=INDIRECT(\"Missing\")");
        var workbook = new WorkbookDocument(Guid.NewGuid(), [sheet])
        {
            DefinedNames =
            [
                new(Guid.NewGuid(), "OneName", null, "=OtherName"),
                new(Guid.NewGuid(), "OtherName", null, "=SUM(OneName)"),
                new(Guid.NewGuid(), "CellLoop", null, "='Sheet 1'!$A$2"),
                new(Guid.NewGuid(), "Relative", null, "='Sheet 1'!A1")
            ]
        };
        var calc = new WorkbookCalculation(workbook);
        Assert.Equal("#CYCLE!", calc.Value(sheet.Id, new(0, 0)).Text);
        Assert.Equal("#CYCLE!", calc.Value(sheet.Id, new(1, 0)).Text);
        Assert.Equal("#CYCLE!", calc.Value(sheet.Id, new(2, 0)).Text);
        Assert.Equal("#REF!", calc.Value(sheet.Id, new(3, 0)).Text);
    }

    [Fact]
    public async Task WorkbookNamesRoundTripInXlsxAndWorksWithStableIdentifiers()
    {
        var data = Sheet("Data's Q1", "5", "8");
        var review = Sheet("Summary", "=SUM(Quarter)", "=QuarterLocal");
        var workbook = new WorkbookDocument(Guid.NewGuid(), [data, review]);
        var global = new WorkbookDefinedName(Guid.NewGuid(), "Quarter", null, "='Data''s Q1'!$A$1:$A$2", Comment: "First quarter");
        var local = new WorkbookDefinedName(Guid.NewGuid(), "QuarterLocal", review.Id, "=2", Hidden: true);
        await using var session = WorksSdk.FromDocument(workbook);
        var request = new ApplyRequest(workbook.Id, 0, Guid.NewGuid(), "test", [new SetWorkbookName(global), new SetWorkbookName(local)]);
        var result = session.ApplyCommands(request);
        Assert.Equal(result.Revision, session.ApplyCommands(request).Revision);
        foreach (var format in new[] { EngineFormat.Xlsx, EngineFormat.Works })
        {
            using var output = new MemoryStream();
            var receipt = await session.SaveCopyAsync(output, format);
            output.Position = 0;
            await using var reopened = await WorksSdk.OpenAsync(output, new WorksOpenOptions("test" + DocumentStore.Extension(format)));
            var imported = Assert.IsType<WorkbookDocument>(reopened.GetSnapshot().Document);
            Assert.Equal(new[] { global, local }, imported.DefinedNames);
            Assert.False(receipt.Preview.RequiresConfirmation);
            Assert.Equal(new double[] { 13, 2 }, Values(new WorkbookCalculation(imported), imported.Sheets[1], 2));
        }
    }

    [Fact]
    public void RenamingAndRemovingSheetsMaintainNameDefinitions()
    {
        var data = Sheet("Old Data", "6");
        var review = Sheet("Review", "=Quarter");
        var global = new WorkbookDefinedName(Guid.NewGuid(), "Quarter", null, "='Old Data'!$A$1");
        var local = new WorkbookDefinedName(Guid.NewGuid(), "LocalOnly", data.Id, "=1");
        var session = DocumentSession.FromDocument(new WorkbookDocument(Guid.NewGuid(), [data, review]) { DefinedNames = [global, local] });
        Assert.Throws<InvalidDataException>(() => session.Execute(new SetWorkbookName(global with { Id = Guid.NewGuid(), Name = "quarter" })));
        Assert.Throws<InvalidDataException>(() => session.Execute(new SetWorkbookName(global with { Id = Guid.NewGuid(), Name = "A1" })));
        session.Execute(new RenameWorksheet(data.Id, "New Data"));
        var renamed = Assert.IsType<WorkbookDocument>(session.Snapshot.Document);
        Assert.Equal("='New Data'!$A$1", renamed.DefinedNames[0].Formula);
        Assert.Equal(global.Id, renamed.DefinedNames[0].Id);
        session.Execute(new DeleteWorksheet(data.Id));
        var removed = Assert.IsType<WorkbookDocument>(session.Snapshot.Document);
        Assert.Equal("=#REF!", Assert.Single(removed.DefinedNames).Formula);
        Assert.Equal("#REF!", new WorkbookCalculation(removed).Value(review.Id, default).Text);
        Assert.True(session.Undo());
        Assert.Equal(renamed.DefinedNames, Assert.IsType<WorkbookDocument>(session.Snapshot.Document).DefinedNames);
    }

    [Fact]
    public void RelativeNamesUseTheFormulaCellAndNestedGlobalNamesKeepWorkbookScope()
    {
        var data = NamedSheet("Input Data", ("B1", "2"), ("B2", "7"), ("B3", "19"), ("J5", "211"), ("I5", "=NextItem"),
            ("A2", "=NextItem"), ("A3", "=NextItem"), ("C2", "=PriorItem"), ("A4", "=FixedRow"), ("D4", "=PreviousRow"),
            ("C1", "=INDEX(RowPair,1,2)"));
        var review = NamedSheet("Review", ("A1", "=Rate"), ("A2", "=ConfigRate"), ("A3", "=NextItem"), ("A4", "=[0]!Rate"),
            ("A5", "=Combine(3)"));
        var global = new WorkbookDefinedName(Guid.NewGuid(), "Rate", null, "=11");
        var local = new WorkbookDefinedName(Guid.NewGuid(), "Rate", review.Id, "=29");
        var book = new WorkbookDocument(Guid.NewGuid(), [data, review])
        {
            DefinedNames =
            [
                global, local, Definition("NextItem", "='Input Data'!B1"), Definition("PriorItem", "='Input Data'!XFD1"),
                Definition("FixedRow", "='Input Data'!B$1"), Definition("PreviousRow", "='Input Data'!$B1048576"),
                Definition("RowPair", "='Input Data'!1:2"), Definition("ConfigRate", "=Rate+1"),
                Definition("Combine", "=LAMBDA(qty,qty*Rate)")
            ]
        };
        var calc = new WorkbookCalculation(book);
        Assert.Equal(7, calc.Value(data.Id, Address("A2")).Number);
        Assert.Equal(19, calc.Value(data.Id, Address("A3")).Number);
        Assert.Equal(7, calc.Value(data.Id, Address("C2")).Number);
        Assert.Equal(2, calc.Value(data.Id, Address("A4")).Number);
        Assert.Equal(19, calc.Value(data.Id, Address("D4")).Number);
        Assert.Equal(2, calc.Value(data.Id, Address("C1")).Number);
        Assert.Equal(211, calc.Value(data.Id, Address("I5")).Number);
        Assert.Equal(new double[] { 29, 12, 19, 11, 33 }, Values(calc, review, 5));
        Assert.Equal(11, calc.InspectDefinedName(global.Id, review.Id, Address("A1")).Value.Number);
        var audit = calc.Audit(new(data.Id, Address("I5")));
        var input = Assert.Single(audit.Precedents);
        Assert.Equal(new CellRange(Address("J5"), Address("J5")), input.Range);
        Assert.Equal("='Input Data'!H5", WorkbookReferences.RebaseDefinedNameFormula("='Input Data'!XFD1", default, Address("I5")));
        Assert.Equal("='Input Data'!XFD1", WorkbookReferences.RebaseDefinedNameFormula("='Input Data'!H5", Address("I5"), default));
    }

    [Fact]
    public async Task DisjointNamesRemainReferencesForNavigationAggregationAndNativeRoundTrip()
    {
        var sheet = NamedSheet("Input Data", ("B1", "2"), ("B2", "7"), ("B3", "19"), ("D1", "41"), ("D2", "83"),
            ("A1", "=SUM(Band)"), ("A2", "=AREAS(Band)"), ("A3", "=INDEX(Band,2,1,2)"),
            ("A4", "=SUM(Overlap)"), ("A5", "=SUBTOTAL(9,Band)"), ("A6", "=SUM((B1:B2,D1:D2))"),
            ("A7", "=SUM(NestedBand)"), ("A8", "=SUM(CrossSheet)"), ("A9", "=INDEX(Band,1,1,3)"), ("A10", "=Band"));
        var other = NamedSheet("Review", ("B1", "99"));
        var band = Definition("Band", "='Input Data'!$B$1:$B$2,'Input Data'!$D$1:$D$2");
        var book = new WorkbookDocument(Guid.NewGuid(), [sheet, other])
        {
            DefinedNames = [band,
                Definition("Overlap", "='Input Data'!$B$1:$B$2,'Input Data'!$B$2:$B$3"),
                Definition("NestedBand", "=(Band,'Input Data'!$B$3)"),
                Definition("CrossSheet", "='Input Data'!$B$1,Review!$B$1"),
                Definition("NextItem", "='Input Data'!B1")]
        };
        await using var session = ExcelSdk.FromDocument(book);
        foreach (var format in new[] { EngineFormat.Xlsx, EngineFormat.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            stream.Position = 0;
            await using var opened = await ExcelSdk.OpenAsync(stream, new WorksOpenOptions("Names" + DocumentStore.Extension(format)));
            Assert.DoesNotContain(opened.Compatibility, item => item.Code is "XLS-NAME-RELATIVE" or "XLS-NAME-FORMULA");
            var saved = ExcelSdk.GetDocument(opened);
            Assert.Equal(band, saved.DefinedNames[0]);
            var calc = new WorkbookCalculation(saved);
            Assert.Equal(new double[] { 133, 2, 83, 35, 133, 133, 152 }, Values(calc, saved.Sheets[0], 7));
            Assert.Equal("#VALUE!", calc.Value(sheet.Id, Address("A8")).Text);
            Assert.Equal("#REF!", calc.Value(sheet.Id, Address("A9")).Text);
            Assert.Equal("#VALUE!", calc.Value(sheet.Id, Address("A10")).Text);
            var located = calc.LocateWorksheetSelection(other.Id, "Band");
            Assert.Equal(sheet.Id, located.SheetId);
            Assert.Equal(2, located.Selection.Areas.Length);
            Assert.Equal(Address("D2"), located.Selection.Areas[1].End);
            Assert.Equal(Address("C6"), calc.LocateWorksheetSelection(other.Id, "NextItem", Address("B6")).Selection.Areas[0].Start);
            Assert.Equal(2, calc.InspectDefinedName(band.Id, other.Id, default).Areas.Length);
        }
    }

    [Fact]
    public async Task ClipboardImportsOnlyReferencedNamesPreservesBindingAndCommitsOnce()
    {
        var input = NamedSheet("Source", ("A1", "=TotalRate"), ("B1", "=OffsetData"), ("C1", "=OtherRate"));
        var review = NamedSheet("Review", ("A1", "99"));
        var shared = Definition("Rate", "=11");
        var bySheet = new WorkbookDefinedName(Guid.NewGuid(), "Rate", review.Id, "=79");
        var sourceBook = new WorkbookDocument(Guid.NewGuid(), [input, review])
        {
            DefinedNames = [shared, bySheet, Definition("TotalRate", "=Rate+1"), Definition("OffsetData", "=Source!B1"),
                Definition("OtherRate", "=Review!$A$1"), Definition("PrivateUnused", "=333")]
        };
        await using var source = ExcelSdk.FromDocument(sourceBook);
        var packet = WorksheetCellClipboard.Decode(ExcelSdk.CopyCells(source, input.Id, new(Address("A1"), Address("B1"))).Encode());
        Assert.Equal(new[] { "OffsetData", "Rate", "TotalRate" }, packet.DefinedNames.Select(item => item.Definition.Name).Order());

        var destination = NamedSheet("Destination", ("C3", "41"), ("A2", "=Rate"));
        await using var target = ExcelSdk.FromDocument(new(Guid.NewGuid(), [destination, review]) { DefinedNames = [Definition("Rate", "=71")] });
        var preview = ExcelSdk.PreviewPasteCells(target, destination.Id, Address("A3"), packet);
        Assert.Equal(3, preview.ImportedNames.Length);
        Assert.Equal("Rate_2", preview.ImportedNames.Single(item => item.SourceName == "Rate").DestinationName);
        Assert.True(ExcelSdk.PasteCells(target, preview).Changed);
        var pasted = ExcelSdk.GetDocument(target);
        var calc = new WorkbookCalculation(pasted);
        Assert.Equal(71, calc.Value(destination.Id, Address("A2")).Number);
        Assert.Equal(12, calc.Value(destination.Id, Address("A3")).Number);
        Assert.Equal(41, calc.Value(destination.Id, Address("B3")).Number);
        Assert.Empty(ExcelSdk.PreviewPasteCells(target, destination.Id, Address("A3"), packet).ImportedNames);
        Assert.True(target.Undo());
        Assert.Single(ExcelSdk.GetDocument(target).DefinedNames);
        Assert.True(target.Redo());
        Assert.Equal(4, ExcelSdk.GetDocument(target).DefinedNames.Length);

        var unsafePacket = ExcelSdk.CopyCells(source, input.Id, new(Address("C1"), Address("C1")));
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.PreviewPasteCells(target, destination.Id, Address("A5"), unsafePacket));
        var value = ExcelSdk.PreviewPasteCells(target, destination.Id, Address("A5"), unsafePacket, new(WorksheetCellPasteMode.Values));
        Assert.True(ExcelSdk.PasteCells(target, value).Changed);
        Assert.Equal(99, new WorkbookCalculation(ExcelSdk.GetDocument(target)).Value(destination.Id, Address("A5")).Number);
    }

    [Fact]
    public async Task CopyInsideWorkbookUsesExplicitOriginalScopeWhenTargetHasANameWithTheSameSpelling()
    {
        var source = NamedSheet("Source", ("A1", "=Rate"), ("A2", "=LocalRate"));
        var target = Worksheet.Create("Review");
        var workbook = new WorkbookDocument(Guid.NewGuid(), [source, target])
        {
            DefinedNames = [Definition("Rate", "=11"), new(Guid.NewGuid(), "Rate", target.Id, "=29"),
                new(Guid.NewGuid(), "LocalRate", source.Id, "=17"), new(Guid.NewGuid(), "LocalRate", target.Id, "=31")]
        };
        await using var session = ExcelSdk.FromDocument(workbook);
        var copy = ExcelSdk.CopyCells(session, source.Id, new(Address("A1"), Address("A2")));
        var preview = ExcelSdk.PreviewPasteCells(session, target.Id, Address("A1"), copy);
        Assert.Empty(preview.ImportedNames);
        ExcelSdk.PasteCells(session, preview);
        var updated = ExcelSdk.GetDocument(session);
        Assert.Equal("=[0]!Rate", updated.Sheets[1].Cells[Address("A1")].Input);
        Assert.Equal("='Source'!LocalRate", updated.Sheets[1].Cells[Address("A2")].Input);
        Assert.Equal(new double[] { 11, 17 }, Values(new WorkbookCalculation(updated), updated.Sheets[1], 2));
    }

    [Fact]
    public void WorksheetCopyKeepsGlobalBindingInsideNamesThatMoveWithTheSheet()
    {
        var sheet = NamedSheet("Source", ("A1", "=ConfigRate"), ("A2", "=NamedTotal"), ("B1", "7"));
        var book = new WorkbookDocument(Guid.NewGuid(), [sheet])
        {
            DefinedNames = [Definition("Rate", "=11"), new(Guid.NewGuid(), "Rate", sheet.Id, "=29"),
                Definition("ConfigRate", "=Rate+1"), Definition("NamedTotal", "=Source!$B$1+Rate")]
        };
        var session = DocumentSession.FromDocument(book);
        Guid copy = Guid.NewGuid();
        session.Execute(new CopyWorksheet(sheet.Id, copy, "Copy"));
        var updated = Assert.IsType<WorkbookDocument>(session.Snapshot.Document);
        Assert.DoesNotContain(updated.DefinedNames, name => name.WorksheetId == copy && name.Name == "ConfigRate");
        Assert.Equal("='Copy'!$B$1+[0]!Rate", updated.DefinedNames.Single(name => name.WorksheetId == copy && name.Name == "NamedTotal").Formula);
        Assert.Equal(new double[] { 12, 18 }, Values(new WorkbookCalculation(updated), updated.Sheets[1], 2));
    }

    private static WorkbookDefinedName Definition(string name, string formula) => new(Guid.NewGuid(), name, null, formula);

    private static CellAddress Address(string address) => CellAddress.TryParse(address, out var parsed)
        ? parsed : throw new ArgumentException("Invalid test address.", nameof(address));

    private static Worksheet NamedSheet(string name, params (string Address, string Input)[] cells) => Worksheet.Create(name) with
    {
        Cells = cells.ToImmutableDictionary(item => Address(item.Address), item => new Cell(item.Input))
    };

    private static Worksheet Sheet(string name, params string[] values) => Worksheet.Create(name) with
    {
        Cells = values.Select((value, row) => KeyValuePair.Create(new CellAddress(row, 0), new Cell(value))).ToImmutableDictionary()
    };

    private static double[] Values(WorkbookCalculation calc, Worksheet sheet, int rows)
        => Enumerable.Range(0, rows).Select(row =>
        {
            var value = calc.Value(sheet.Id, new CellAddress(row, 0));
            Assert.True(value.Kind == FormulaValueKind.Number, value.Text);
            return value.Number;
        }).ToArray();
}
