using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;

internal static class ExcelRichValueExample
{
    internal static async Task RunAsync(CancellationToken token)
    {
        CellAddress a1 = new(0, 0), b1 = new(0, 1);
        var sheet = Worksheet.Create("区域") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(new(1, 0), new("名称")).Add(new(1, 1), new("单价"))
                .Add(new(2, 0), new("春茶")).Add(new(2, 1), new("98"))
        };
        var doc = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        var card = ExcelSdk.CaptureDataCard(doc, sheet.Id, new(new(1, 0), new(2, 1)), "茶品")
            with { Source = new("demo", "t-2", "v1") };
        await using var session = ExcelSdk.FromDocument(doc);
        ExcelSdk.SetRichValue(session, sheet.Id, a1, card);
        ExcelSdk.InsertRichValueField(session, sheet.Id, a1, "单价", b1);
        var preview = await ExcelSdk.PrepareRichValueRefreshAsync(session, sheet.Id, a1, new LocalProvider(card),
            cancellationToken: token);
        if (preview.Cached.Source?.Version != "v1" || !preview.HasChanges) throw new InvalidDataException("Refresh not staged.");
        ExcelSdk.ApplyRichValueRefresh(session, preview);
        if (!session.Undo() || !session.Redo() || !session.PreviewSave(DocumentFormat.Csv).Notices.Any(n => n.Code == "XLS-RICHVALUE-FIELDS"))
            throw new InvalidDataException("Rich value history or loss notice missing.");
        foreach (var format in new[] { DocumentFormat.Xlsx, DocumentFormat.Works })
        {
            using var package = new MemoryStream();
            await session.SaveCopyAsync(package, format, cancellationToken: token);
            package.Position = 0;
            await using var loaded = await ExcelSdk.OpenAsync(package, new("demo" + DocumentStore.Extension(format)), token);
            var book = ExcelSdk.GetDocument(loaded);
            var first = book.Sheets[0];
            if (ExcelSdk.GetDataCard(loaded, first.Id, a1)?.Source?.Version != "v2" ||
                new WorkbookCalculation(book).Value(first.Id, b1) != FormulaValue.Numeric(112) ||
                !loaded.SourceAccess.GetHistory().IsEmpty)
                throw new InvalidDataException("Offline rich value or formula round-trip failed.");
        }
        Console.WriteLine("WORKS_EXCEL_RICH_VALUES_OK");
    }

    private sealed class LocalProvider(WorksheetRichValue value) : IExcelRichValueProvider
    {
        public string Provider => "demo";

        public Task<WorksheetRichValue?> FetchAsync(WorksheetValueSource source, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<WorksheetRichValue?>(value with
            {
                Fields = value.Fields.SetItem(1, new("单价", FormulaValue.Numeric(112))),
                Source = source with { Version = "v2" }
            });
        }
    }
}
