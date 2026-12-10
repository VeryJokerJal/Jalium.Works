using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

internal static class WorksheetMergedRowHeightExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var anchor = new CellAddress(0, 0);
        var last = new CellAddress(3, 0);
        var span = new CellRange(anchor, last);
        var style = new CellStyle { FontFamily = "Arial", WrapText = true, VerticalAlignment = CellVerticalAlignment.Top };
        var sheet = new Worksheet(Guid.NewGuid(), "Merged rows", ImmutableDictionary<CellAddress, Cell>.Empty
            .Add(anchor, new("FIRST\n项目 Quarter\nhttps://example.test/quarterly/operations/region/report\nLASTLINE", Style: style)))
        {
            Merges = [new(Guid.NewGuid(), span)],
            ColumnWidths = ImmutableDictionary<int, double>.Empty.Add(0, 13),
            RowHeights = ImmutableDictionary<int, double>.Empty.Add(0, 18).Add(1, 24).Add(3, 21),
            ManuallyHiddenRows = [2],
            PrintSettings = new()
            {
                Paper = WorksheetPaperSize.Letter,
                Margins = new(.5, .5, .5, .5),
                PrintArea = span
            }
        };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var selected = WorksheetSelection.Single(new(last, last));
        if (!ExcelSdk.AutoFitRows(session, sheet.Id, selected).Changed)
            throw new InvalidDataException("The selected worksheet row did not return to automatic height.");

        double[] heights = Measure(session, sheet.Id);
        double required = ExcelSdk.GetCellFontReport(session, sheet.Id, anchor).RequiredHeightPoints;
        if (heights[0] != 18 || heights[1] != 24 || heights[2] != 0 || heights[3] <= 21 ||
            heights.Sum() + .001 < required || !heights.SequenceEqual(Measure(session, sheet.Id)))
            throw new InvalidDataException("The visible rows did not fit the merged cell while preserving manual row heights.");

        foreach (var format in new[] { DocumentFormat.Xlsx, DocumentFormat.Works })
        {
            using var bytes = new MemoryStream();
            await session.SaveCopyAsync(bytes, format, cancellationToken: token);
            bytes.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(bytes, new("merged" + DocumentStore.Extension(format)), token);
            var restored = ExcelSdk.GetDocument(reopened).Sheets[0];
            if (restored.Merges.Single().Range != span || restored.RowHeights.Count != 2 ||
                !heights.SequenceEqual(Measure(reopened, restored.Id)))
                throw new InvalidDataException("The reopened worksheet changed the automatic merged row height.");

            using var output = new MemoryStream();
            var artifact = await reopened.ExportAsync(output, "Merged rows", cancellationToken: token);
            string text = await DocumentOutput.ReadPdfTextAsync(artifact.Bytes.ToImmutableArray(), 1, token);
            if (artifact.PageCount != 1 || !text.Contains("LASTLINE", StringComparison.Ordinal))
                throw new InvalidDataException("The last line of the merged cell did not fit on the fixed page.");
        }
        Console.WriteLine("Reopened automatic merged row heights in XLSX and JWORK and verified the last line in PDF.");

        static double[] Measure(WorksSession work, Guid id) =>
            Enumerable.Range(0, 4).Select(row => ExcelSdk.GetEffectiveRowHeight(work, id, row)).ToArray();
    }
}
