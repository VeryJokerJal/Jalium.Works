using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

internal static class ExcelAnalysisExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        // NIST/SEMATECH e-Handbook, one-way analysis of variance example, section 7.4.3.3.
        double[,] input = { { 6.9, 8.3, 8 }, { 5.4, 6.8, 10.5 }, { 5.8, 7.8, 8.1 }, { 4.6, 9.2, 6.9 }, { 4, 6.5, 9.3 } };
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        for (int column = 0; column < 3; column++)
        {
            cells[new(0, column)] = new($"Group {column + 1}", CellValueKind.Text);
            for (int i = 0; i < 5; i++)
                cells[new(i + 1, column)] = WorkbookGoalSeek.CreateInput(input[i, column], null);
        }
        var sheet = Worksheet.Create("Yield") with { Cells = cells.ToImmutable() };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var request = new ExcelAnalysisRequest(sheet.Id, new(new(0, 0), new(5, 2)), ExcelAnalysisTools.OneWayAnova, new(Labels: true));
        var preview = await ExcelSdk.PreviewAnalysisAsync(session, request, cancellationToken: token);
        var row = preview.Report.Output.Sections[0].Rows[0];
        if (!preview.CanApply || session.GetSnapshot().Revision != 0 ||
            row.Values[3] is not double f || Math.Abs(f - 9.59110703644281) > 1e-10 ||
            row.Values[4] is not double p || Math.Abs(p - .00324822260085931) > 1e-12)
            throw new InvalidDataException("Unexpected ANOVA result.");

        ExcelSdk.ApplyAnalysis(session, preview);
        using var copy = new MemoryStream();
        await session.SaveCopyAsync(copy, Format.Xlsx, cancellationToken: token);
        copy.Position = 0;
        await using var restored = await ExcelSdk.OpenAsync(copy, new WorksOpenOptions("Analysis.xlsx"), token);
        var book = ExcelSdk.GetDocument(restored);
        var report = book.Sheets[1];
        var result = new WorkbookCalculation(book).Value(report.Id, new(8, 5));
        if (result.Kind != FormulaValueKind.Number || Math.Abs(result.Number - p) > 1e-12 ||
            !report.Cells[new(1, 0)].Input.Contains("'Yield'!A1:C6", StringComparison.Ordinal) ||
            !session.Undo() || session.Undo() || ExcelSdk.GetDocument(session).Sheets.Length != 1)
            throw new InvalidDataException("ANOVA report or undo failed.");

        var ranges = new ExcelAnalysisTool("demo.range", "Range", "Compute the difference between extremes.",
            static (data, _) => new("Ranges by group", "Ignore blanks",
                [new("range", "Extremes", ["Range"], [.. data.Series.Select(s =>
                    new ExcelAnalysisRow(s.Label, [s.Values.Max() - s.Values.Min()]))])]));
        var custom = await ExcelSdk.PreviewAnalysisAsync(session, request with { Tool = ranges }, cancellationToken: token);
        if (custom.Report.Output.Sections[0].Rows[0].Values[0] is not double delta || Math.Abs(delta - 2.9) > 1e-10 || !custom.Cancel())
            throw new InvalidDataException("Custom analysis tool failed.");
        Console.WriteLine("Verified Excel analysis tools, NIST ANOVA, custom calculation, XLSX report and one-step undo.");
    }
}
