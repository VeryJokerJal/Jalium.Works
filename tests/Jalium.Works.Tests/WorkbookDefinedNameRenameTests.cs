using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorkbookDefinedNameRenameTests
{
    [Fact]
    public async Task WorkbookRenameKeepsWorksheetAndFormulaBindingsAcrossSaveAndUndo()
    {
        var input = Sheet("Inputs", "=Rate", "=LET(Basis,5,Rate+Basis)", "=LET(Rate,5,Rate+1)",
            "=LAMBDA(Basis,Rate+Basis)(2)", "='O''Brien Review'!Rate", "=\"Rate\"");
        var review = Sheet("O'Brien Review", "=Rate", "=Basis", "=[0]!Rate", "=NetRate", "=[0]!Rate+Basis");
        var workbookName = new WorkbookDefinedName(Guid.NewGuid(), "Rate", null, "=11", Hidden: true, Comment: "Shared rate");
        var localRate = new WorkbookDefinedName(Guid.NewGuid(), "Rate", review.Id, "=29");
        var localBasis = new WorkbookDefinedName(Guid.NewGuid(), "Basis", review.Id, "=17");
        var nested = new WorkbookDefinedName(Guid.NewGuid(), "NetRate", null, "=Rate+1");
        var workbook = new WorkbookDocument(Guid.NewGuid(), [input, review]) { DefinedNames = [workbookName, localRate, localBasis, nested] };
        await using var session = ExcelSdk.FromDocument(workbook);

        Assert.True(ExcelSdk.RenameDefinedName(session, workbookName.Id, "Basis", expectedRevision: 0).Changed);
        var renamed = ExcelSdk.GetDocument(session);
        Assert.Equal(workbookName with { Name = "Basis" }, renamed.DefinedNames[0]);
        Assert.Equal(localRate, renamed.DefinedNames[1]);
        Assert.Equal(localBasis, renamed.DefinedNames[2]);
        Assert.Equal(nested with { Formula = "=Basis+1" }, renamed.DefinedNames[3]);
        Assert.Equal("=Basis", renamed.Sheets[0].Cells[new(0, 0)].Input);
        Assert.Equal("=LET(Basis,5,[0]!Basis+Basis)", renamed.Sheets[0].Cells[new(1, 0)].Input);
        Assert.Equal("=LET(Rate,5,Rate+1)", renamed.Sheets[0].Cells[new(2, 0)].Input);
        Assert.Equal("=LAMBDA(Basis,[0]!Basis+Basis)(2)", renamed.Sheets[0].Cells[new(3, 0)].Input);
        Assert.Equal("='O''Brien Review'!Rate", renamed.Sheets[0].Cells[new(4, 0)].Input);
        Assert.Equal("=\"Rate\"", renamed.Sheets[0].Cells[new(5, 0)].Input);
        Assert.Equal("=[0]!Basis+Basis", renamed.Sheets[1].Cells[new(4, 0)].Input);
        AssertCalculations(renamed);

        Assert.True(session.Undo());
        Assert.Equal(workbook.DefinedNames, ExcelSdk.GetDocument(session).DefinedNames);
        Assert.Equal("=Rate", ExcelSdk.GetDocument(session).Sheets[0].Cells[new(0, 0)].Input);
        Assert.True(session.Redo());
        AssertCalculations(ExcelSdk.GetDocument(session));

        foreach (var format in new[] { EngineFormat.Xlsx, EngineFormat.Works })
        {
            using var bytes = new MemoryStream();
            await session.SaveCopyAsync(bytes, format);
            bytes.Position = 0;
            await using var opened = await ExcelSdk.OpenAsync(bytes, new("renamed" + DocumentStore.Extension(format)));
            var saved = ExcelSdk.GetDocument(opened);
            Assert.Equal(renamed.DefinedNames.ToArray(), saved.DefinedNames.ToArray());
            AssertCalculations(saved);
        }

        static void AssertCalculations(WorkbookDocument current)
        {
            var calculation = new WorkbookCalculation(current);
            Assert.Equal(new double[] { 11, 16, 6, 13, 29 }, Values(calculation, current.Sheets[0], 5));
            Assert.Equal(FormulaValue.String("Rate"), calculation.Value(current.Sheets[0].Id, new(5, 0)));
            Assert.Equal(new double[] { 29, 17, 11, 12, 28 }, Values(calculation, current.Sheets[1], 5));
        }
    }

    [Fact]
    public async Task LocalRenamePreventsCaptureOfAnExistingWorkbookName()
    {
        var review = Sheet("Review Draft", "=Rate", "=Basis", "=LET(Basis,5,Rate+Basis)", "=[0]!Rate");
        var report = Sheet("Report", "='Review Draft'!Rate", "=Rate+Basis");
        var globalRate = new WorkbookDefinedName(Guid.NewGuid(), "Rate", null, "=11");
        var globalBasis = new WorkbookDefinedName(Guid.NewGuid(), "Basis", null, "=17");
        var local = new WorkbookDefinedName(Guid.NewGuid(), "Rate", review.Id, "=29");
        var nested = new WorkbookDefinedName(Guid.NewGuid(), "LocalTotal", review.Id, "=Rate+Basis");
        var taken = new WorkbookDefinedName(Guid.NewGuid(), "Taken", review.Id, "=0");
        var workbook = new WorkbookDocument(Guid.NewGuid(), [review, report])
        {
            DefinedNames = [globalRate, globalBasis, local, nested, taken]
        };
        await using var session = ExcelSdk.FromDocument(workbook);

        var before = session.GetSnapshot();
        Assert.Throws<WorksSdkException>(() => ExcelSdk.RenameDefinedName(session, local.Id, "Taken", before.Revision));
        Assert.Same(before, session.GetSnapshot());
        var result = ExcelSdk.RenameDefinedName(session, local.Id, "Basis", before.Revision);
        Assert.True(result.Changed);
        Assert.Equal(before.Revision + 1, result.Revision);
        var committed = session.GetSnapshot();
        Assert.Throws<WorksSdkException>(() => ExcelSdk.RenameDefinedName(session, local.Id, "Later", before.Revision));
        Assert.Same(committed, session.GetSnapshot());
        var renamed = ExcelSdk.GetDocument(session);
        Assert.Equal(local with { Name = "Basis" }, renamed.DefinedNames[2]);
        Assert.Equal(nested with { Formula = "=Basis+[0]!Basis" }, renamed.DefinedNames[3]);
        Assert.Equal("=[0]!Basis", renamed.Sheets[0].Cells[new(1, 0)].Input);
        Assert.Equal("='Review Draft'!Basis", renamed.Sheets[1].Cells[new(0, 0)].Input);
        Assert.Equal("=Rate+Basis", renamed.Sheets[1].Cells[new(1, 0)].Input);
        var calc = new WorkbookCalculation(renamed);
        Assert.Equal(new double[] { 29, 17, 34, 11 }, Values(calc, renamed.Sheets[0], 4));
        Assert.Equal(new double[] { 29, 28 }, Values(calc, renamed.Sheets[1], 2));
        Assert.Equal(46, calc.InspectDefinedName(nested.Id, review.Id, default).Value.Number);
    }

    [Fact]
    public async Task RenameUpdatesNamedLambdaCallsChartSourcesAndWorksheetRules()
    {
        var sheet = Sheet("Inputs", "2", "7", "=MakeTotal(3)", "=SUM(Band)");
        var area = new CellRange(new(0, 2), new(2, 2));
        var condition = new WorksheetConditionalFormat(Guid.NewGuid(), [area], new FormulaCondition("=SUM(Band)>5"),
            new(Fill: "#DDEBEC"));
        var rule = new WorksheetValidation(Guid.NewGuid(), area, WorksheetValidationKind.List) { FirstFormula = "=Band" };
        var series = new WorksheetChartSeries(Guid.NewGuid(), "Inputs", new("=Band"));
        var chart = new WorksheetChart(Guid.NewGuid(), "By period", WorksheetChartKind.Column, new(new(new CellAddress(0, 4))), [series]);
        sheet = sheet with { ConditionalFormats = [condition], Validations = [rule], Charts = [chart] };
        var band = new WorkbookDefinedName(Guid.NewGuid(), "Band", null, "=Inputs!$A$1:$A$2");
        var callable = new WorkbookDefinedName(Guid.NewGuid(), "MakeTotal", null, "=LAMBDA(qty,qty+SUM(Band))");
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]) { DefinedNames = [band, callable] });

        Assert.True(ExcelSdk.RenameDefinedName(session, band.Id, "InputValues").Changed);
        Assert.True(ExcelSdk.RenameDefinedName(session, callable.Id, "SUM").Changed);
        var renamed = ExcelSdk.GetDocument(session);
        var current = Assert.Single(renamed.Sheets);
        Assert.Equal("=LAMBDA(qty,qty+SUM(InputValues))", renamed.DefinedNames[1].Formula);
        Assert.Equal("=[0]!SUM(3)", current.Cells[new(2, 0)].Input);
        Assert.Equal("=SUM(InputValues)", current.Cells[new(3, 0)].Input);
        Assert.Equal("=SUM(InputValues)>5", Assert.IsType<FormulaCondition>(Assert.Single(current.ConditionalFormats).Condition).Formula);
        Assert.Equal("=InputValues", Assert.Single(current.Validations).FirstFormula);
        var currentChart = Assert.Single(current.Charts);
        Assert.Equal("=InputValues", Assert.Single(currentChart.Series).Values.Formula);
        var calc = new WorkbookCalculation(renamed);
        Assert.Equal(new double[] { 2, 7, 12, 9 }, Values(calc, current, 4));
        Assert.Equal("#DDEBEC", calc.DisplayStyle(current.Id, area.Start)?.Fill);
        var expected = new[] { FormulaValue.Numeric(2), FormulaValue.Numeric(7) };
        Assert.Equal(expected, calc.GetValidationList(current.Id, area.Start).Values.ToArray());
        Assert.Equal(expected, Assert.Single(calc.CalculateChart(current.Id, currentChart).Series).Values.Points.Select(point => point.Value));

        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, EngineFormat.Xlsx);
        bytes.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(bytes, new("renamed-callable.xlsx"));
        var saved = ExcelSdk.GetDocument(reopened);
        Assert.Equal("=[0]!SUM(3)", Assert.Single(saved.Sheets).Cells[new(2, 0)].Input);
        Assert.Equal(new double[] { 2, 7, 12, 9 }, Values(new WorkbookCalculation(saved), saved.Sheets[0], 4));
        Assert.Equal("[0]!FILTER(2)", WorkbookReferences.FutureFunctions("[0]!FILTER(2)", toOpenXml: true));
        Assert.Equal("_xlfn._xlws.FILTER(A1:A2,A1:A2>0)", WorkbookReferences.FutureFunctions("FILTER(A1:A2,A1:A2>0)", toOpenXml: true));
    }

    [Fact]
    public async Task RenamingToAColumnLabelPreservesComputedAndWholeColumnRanges()
    {
        var inputs = Sheet("Inputs", "2", "7");
        inputs = inputs with
        {
            Cells = inputs.Cells.Add(new(0, 1), new("5"))
                .Add(new(0, 3), new("=SUM(StartValue:EndValue)"))
                .Add(new(1, 3), new("=SUM(A:B)"))
        };
        var start = new WorkbookDefinedName(Guid.NewGuid(), "StartValue", null, "=Inputs!$A$1");
        var end = new WorkbookDefinedName(Guid.NewGuid(), "EndValue", null, "=Inputs!$A$2");
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [inputs]) { DefinedNames = [start, end] });

        Assert.True(ExcelSdk.RenameDefinedName(session, start.Id, "A").Changed);
        var workbook = ExcelSdk.GetDocument(session);
        var sheet = Assert.Single(workbook.Sheets);
        Assert.Equal("=SUM((A):EndValue)", sheet.Cells[new(0, 3)].Input);
        Assert.Equal("=SUM(A:B)", sheet.Cells[new(1, 3)].Input);
        var calc = new WorkbookCalculation(workbook);
        Assert.Equal(FormulaValue.Numeric(9), calc.Value(sheet.Id, new(0, 3)));
        Assert.Equal(FormulaValue.Numeric(14), calc.Value(sheet.Id, new(1, 3)));
    }

    private static Worksheet Sheet(string name, params string[] cells) => Worksheet.Create(name) with
    {
        Cells = cells.Select((input, row) => KeyValuePair.Create(new CellAddress(row, 0), new Cell(input))).ToImmutableDictionary()
    };

    private static double[] Values(WorkbookCalculation calc, Worksheet sheet, int count) =>
        Enumerable.Range(0, count).Select(row =>
        {
            var value = calc.Value(sheet.Id, new(row, 0));
            Assert.True(value.Kind == FormulaValueKind.Number, value.Text);
            return value.Number;
        }).ToArray();
}
