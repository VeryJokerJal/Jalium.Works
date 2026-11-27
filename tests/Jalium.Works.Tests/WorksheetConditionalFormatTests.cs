using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetConditionalFormatTests
{
    [Fact]
    public void FirstPriorityWinsAndStopPreventsLaterProperties()
    {
        var range = new CellRange(default, new(3, 0));
        var first = Rule(range, new CellValueCondition(WorksheetValidationOperator.Greater, 10), new(Fill: "#FFE8D5", Bold: true), stop: true);
        var second = Rule(range, new CellValueCondition(WorksheetValidationOperator.Greater, 5), new(Fill: "#DDEBEC"));
        var duplicate = Rule(range, new DuplicateValueCondition(), new(Color: "#9B6536", Bold: false));
        var rank = Rule(range, new RankedValueCondition(2), new(Italic: true));
        var sheet = Worksheet.Create("格式") with
        {
            Cells = Numbers(12, 6, 6, 2),
            ConditionalFormats = [first, second, duplicate, rank]
        };
        var workbook = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        var calculation = new WorkbookCalculation(workbook);
        Assert.Equal(new CellStyle(Bold: true, Fill: "#FFE8D5"), calculation.DisplayStyle(sheet.Id, default));
        Assert.Equal(new CellStyle(Color: "#9B6536", Fill: "#DDEBEC", Italic: true), calculation.DisplayStyle(sheet.Id, new(1, 0)));
        Assert.Equal(calculation.DisplayStyle(sheet.Id, new(1, 0)), calculation.DisplayStyle(sheet.Id, new(2, 0)));
        Assert.Null(calculation.DisplayStyle(sheet.Id, new(3, 0)));
        Assert.Equal(12, calculation.Value(sheet.Id, default).Number);

        var ordered = sheet with { ConditionalFormats = [second, first, duplicate, rank] };
        Assert.Equal(new CellStyle(Bold: true, Fill: "#DDEBEC"), new WorkbookCalculation(workbook with { Sheets = [ordered] })
            .DisplayStyle(sheet.Id, default));
    }

    [Fact]
    public async Task ConditionalRulesRoundTripAndRecalculateAtRelativePositions()
    {
        var sheet = Worksheet.Create("审阅") with
        {
            Cells = Numbers(8, 3, 5).Add(new(1, 1), new Cell("待复核", CellValueKind.Text))
        };
        WorksheetConditionalFormat[] rules =
        [
            Rule(new(new(0, 1), new(2, 1)), new FormulaCondition("=A1>5"), new(Fill: "#E6F4DC")),
            Rule(new(new(0, 1), new(2, 1)), new CellTextCondition("复核"), new(Color: "#315F9D")),
            Rule(new(default, new(2, 0)), new AverageValueCondition(Below: true), new(Italic: true))
        ];
        await using var session = WorksSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        session.ApplyCommands(new(session.DocumentId, 0, Guid.NewGuid(), "test", [new SetWorksheetConditionalFormats(sheet.Id, [.. rules])]));
        foreach (var format in new[] { EngineFormat.Xlsx, EngineFormat.Works })
        {
            using var output = new MemoryStream();
            await session.SaveCopyAsync(output, format);
            output.Position = 0;
            await using var opened = await WorksSdk.OpenAsync(output, new WorksOpenOptions("rules" + DocumentStore.Extension(format)));
            var book = Assert.IsType<WorkbookDocument>(opened.GetSnapshot().Document);
            var current = Assert.Single(book.Sheets).ConditionalFormats;
            Assert.Empty(opened.Compatibility);
            Assert.Equal(rules.Select(rule => rule.Id), current.Select(rule => rule.Id));
            Assert.Equal(rules.Select(rule => rule.Condition), current.Select(rule => rule.Condition));
            Assert.Equal(rules.Select(rule => rule.Format), current.Select(rule => rule.Format));
            var result = await opened.CalculateAsync(sheet.Id, new(new(0, 1), new(2, 1)));
            Assert.Equal("#E6F4DC", result.Cells[0].DisplayStyle?.Fill);
            Assert.Equal(FormulaValueKind.Blank, result.Cells[0].Value.Kind);
            Assert.Equal("#315F9D", result.Cells[1].DisplayStyle?.Color);
            Assert.Null(result.Cells[2].DisplayStyle);
            Assert.True(new WorkbookCalculation(book).DisplayStyle(sheet.Id, new(1, 0))?.Italic);
        }
    }

    [Fact]
    public void FormulaReferencesAndApplicationRangesMoveWithStructure()
    {
        var thresholds = Worksheet.Create("Threshold Source") with { Cells = Numbers(6) };
        var data = Worksheet.Create("Review") with { Cells = Numbers(9, 2) };
        var rule = Rule(new(default, new(1, 0)), new FormulaCondition("=A1>'Threshold Source'!$A$1"), new(Bold: true));
        data = data with { ConditionalFormats = [rule] };
        var session = DocumentSession.FromDocument(new WorkbookDocument(Guid.NewGuid(), [thresholds, data]));
        session.Execute(new RenameWorksheet(thresholds.Id, "Limits"));
        session.Execute(new InsertWorksheetAxis(thresholds.Id, WorksheetAxis.Row, 0, 1));
        session.Execute(new InsertWorksheetAxis(data.Id, WorksheetAxis.Column, 0, 1));
        var book = Assert.IsType<WorkbookDocument>(session.Snapshot.Document);
        var shifted = Assert.Single(book.Sheets[1].ConditionalFormats);
        Assert.Equal(rule.Id, shifted.Id);
        Assert.Equal("B1:B2", Assert.Single(shifted.Areas).ToString());
        Assert.Equal("=B1>'Limits'!$A$2", Assert.IsType<FormulaCondition>(shifted.Condition).Formula);
        var calculation = new WorkbookCalculation(book);
        Assert.True(calculation.DisplayStyle(data.Id, new(0, 1))?.Bold);
        Assert.Null(calculation.DisplayStyle(data.Id, new(1, 1)));
    }

    private static WorksheetConditionalFormat Rule(CellRange range, WorksheetCondition condition, ConditionalCellFormat format, bool stop = false)
        => new(Guid.NewGuid(), [range], condition, format, stop);

    private static ImmutableDictionary<CellAddress, Cell> Numbers(params int[] numbers)
        => numbers.Select((number, row) => KeyValuePair.Create(new CellAddress(row, 0),
            new Cell(number.ToString(System.Globalization.CultureInfo.InvariantCulture), CellValueKind.Number))).ToImmutableDictionary();
}
