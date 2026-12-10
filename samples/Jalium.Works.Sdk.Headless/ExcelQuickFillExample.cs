using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

internal static class ExcelQuickFillExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var examples = Worksheet.Create("登记编号") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(new(0, 0), Text("北/001")).Add(new(0, 1), Text("001"))
                .Add(new(1, 0), Text("东区/0029")).Add(new(1, 1), Text("0029"))
                .Add(new(2, 0), Text("南部/00217"))
                .Add(new(3, 0), Text("西/=确认"))
        };
        var workbook = new WorkbookDocument(Guid.NewGuid(), [examples]);
        await using var session = ExcelSdk.FromDocument(workbook);
        var preview = ExcelSdk.PreviewQuickFill(session, examples.Id, new(new(0, 1), new(3, 1)), [0],
            cancellationToken: token);
        if (preview.Status != WorksheetQuickFillStatus.Ready || preview.Candidates.Length != 1 ||
            session.GetSnapshot().Revision != 0 || !ExcelSdk.ApplyQuickFill(session, preview, 0).Changed)
            throw new InvalidDataException("Quick Fill did not resolve and apply the example pattern.");
        Verify(ExcelSdk.GetDocument(session));
        if (!session.Undo() || !ReferenceEquals(session.GetSnapshot().Document, workbook) || !session.Redo())
            throw new InvalidDataException("Quick Fill did not undo and redo as a single edit.");

        foreach (var format in new[] { DocumentFormat.Xlsx, DocumentFormat.Works })
        {
            using var copy = new MemoryStream();
            await session.SaveCopyAsync(copy, format, cancellationToken: token);
            copy.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(copy,
                new WorksOpenOptions("registration" + DocumentStore.Extension(format)), token);
            Verify(ExcelSdk.GetDocument(reopened));
        }

        Console.WriteLine("EXCEL_QUICK_FILL_OK: Example-based text survives undo, XLSX and JWORK.");

        static Cell Text(string value) => new(value, CellValueKind.Text);

        static void Verify(WorkbookDocument document)
        {
            var cells = document.Sheets[0].Cells;
            if (cells[new(0, 1)] != Text("001") || cells[new(1, 1)] != Text("0029") ||
                cells[new(2, 1)] != Text("00217") || cells[new(3, 1)] != Text("=确认"))
                throw new InvalidDataException("Quick Fill changed an example or interpreted literal text as another cell type.");
        }
    }
}
