using System.Collections.Immutable;
using Jalium.Works.Engine;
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
    public void CyclesAndRelativeNamesReturnStructuredFormulaErrors()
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
        Assert.Equal("#NAME?", calc.Value(sheet.Id, new(2, 0)).Text);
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
