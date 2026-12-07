using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

internal static class ExcelChartExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        await using var session = ExcelSdk.Create();
        var sheet = ExcelSdk.GetDocument(session).Sheets[0];
        CellAddress firstValue = new(1, 1);
        var cells = ImmutableDictionary<CellAddress, Cell?>.Empty
            .Add(new CellAddress(0, 0), new Cell("Month"))
            .Add(new CellAddress(0, 1), new Cell("Orders"))
            .Add(new CellAddress(1, 0), new Cell("January"))
            .Add(new CellAddress(2, 0), new Cell("February"))
            .Add(firstValue, new Cell("24"))
            .Add(new CellAddress(2, 1), new Cell("36"));
        Apply(session, new SetCells(sheet.Id, cells));
        var chart = ExcelSdk.CreateChart(session, sheet.Id, new CellRange(new CellAddress(0, 0), new CellAddress(2, 1)),
            WorksheetChartKind.Line, "Monthly orders");
        Apply(session, new SetWorksheetChart(sheet.Id, chart.Id, chart));
        Check(session, 24);
        Apply(session, new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(firstValue, new Cell("52"))));
        Check(session, 52);

        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, DocumentFormat.Xlsx, cancellationToken: token);
        bytes.Position = 0;
        using (var package = new ZipArchive(bytes, ZipArchiveMode.Read, leaveOpen: true))
        using (var stream = package.GetEntry("xl/charts/chart1.xml")?.Open() ?? throw new InvalidDataException("Native chart part is missing."))
        {
            XNamespace native = "http://schemas.openxmlformats.org/drawingml/2006/chart";
            var content = XElement.Load(stream);
            var values = content.Descendants(native + "val").Single();
            if (values.Descendants(native + "f").Single().Value != chart.Series[0].Values.Formula![1..] ||
                values.Descendants(native + "pt").First().Element(native + "v")?.Value != "52")
                throw new InvalidDataException("The native reference and recalculated chart cache did not round-trip.");
        }

        bytes.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("orders.xlsx"), token);
        Check(reopened, 52);
        Apply(reopened, new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(firstValue, new Cell("71"))));
        Check(reopened, 71);

        ExcelSdk.RenameWorksheet(reopened, sheet.Id, "Monthly orders");
        var preview = reopened.PreviewSave(DocumentFormat.Xlsx);
        if (preview.RequiresConfirmation || !preview.Notices.Any(notice => notice.Code == "XLS-PACKAGE-WORKSHEET-RENAME"))
            throw new InvalidDataException("The chart source worksheet requires a native rename.");
        using var renamedBytes = new MemoryStream();
        await reopened.SaveCopyAsync(renamedBytes, DocumentFormat.Xlsx, cancellationToken: token);
        renamedBytes.Position = 0;
        await using var renamed = await ExcelSdk.OpenAsync(renamedBytes, new WorksOpenOptions("orders-renamed.xlsx"), token);
        var renamedSheet = ExcelSdk.GetDocument(renamed).Sheets.Single();
        if (renamedSheet.Id != sheet.Id || renamedSheet.Name != "Monthly orders")
            throw new InvalidDataException("The native rename did not preserve the worksheet ID and new name.");
        Check(renamed, 71);
        Console.WriteLine("Reopened a native XLSX chart after editing and renaming its source worksheet.");

        var copy = ExcelSdk.PreviewCopyWorksheet(renamed, sheet.Id, requestedName: "Orders archive");
        ExcelSdk.ApplyWorksheetCopy(renamed, copy);
        Apply(renamed, new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(firstValue, new Cell("83"))));
        var copySave = renamed.PreviewSave(DocumentFormat.Xlsx);
        if (copySave.RequiresConfirmation || !copySave.Notices.Any(notice => notice.Code == "XLS-PACKAGE-WORKSHEET-COPY"))
            throw new InvalidDataException("The duplicate worksheet did not use the native package copy." +
                Environment.NewLine + string.Join(Environment.NewLine, copySave.Notices));
        using var copiedBytes = new MemoryStream();
        await renamed.SaveCopyAsync(copiedBytes, DocumentFormat.Xlsx, cancellationToken: token);
        copiedBytes.Position = 0;
        await using var copied = await ExcelSdk.OpenAsync(copiedBytes, new WorksOpenOptions("orders-copied.xlsx"), token);
        var archive = ExcelSdk.GetDocument(copied).Sheets.Single(item => item.Id == copy.Result.SheetId);
        var archiveChart = archive.Charts.Single();
        if (archive.Name != "Orders archive" || archiveChart.Id == chart.Id)
            throw new InvalidDataException("The duplicate worksheet or chart lost its independent identity.");
        Check(copied, 83);
        Check(copied, 71, archive.Id, archiveChart.Id);
        Console.WriteLine("Reopened an independent native XLSX worksheet copy with a live chart.");

        var dependent = new CellAddress(0, 4);
        Apply(copied, new SetCells(archive.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(dependent, new Cell("='Monthly orders'!B2"))));
        ExcelSdk.DeleteWorksheet(copied, sheet.Id);
        var deleteSave = copied.PreviewSave(DocumentFormat.Xlsx);
        if (deleteSave.RequiresConfirmation || !deleteSave.Notices.Any(notice => notice.Code == "XLS-PACKAGE-WORKSHEET-DELETE"))
            throw new InvalidDataException("The worksheet deletion did not use the native package." +
                Environment.NewLine + string.Join(Environment.NewLine, deleteSave.Notices));
        using var deletedBytes = new MemoryStream();
        await copied.SaveCopyAsync(deletedBytes, DocumentFormat.Xlsx, cancellationToken: token);
        deletedBytes.Position = 0;
        await using var deleted = await ExcelSdk.OpenAsync(deletedBytes, new WorksOpenOptions("orders-deleted.xlsx"), token);
        var remaining = ExcelSdk.GetDocument(deleted).Sheets.Single();
        if (remaining.Id != archive.Id || remaining.Cells[dependent].Input != "=#REF!")
            throw new InvalidDataException("The survivor or its invalidated reference changed when reopening the workbook.");
        Check(deleted, 71, archive.Id, archiveChart.Id);
        Console.WriteLine("Deleted an XLSX worksheet in its original package and verified surviving formulas and charts.");

        void Check(WorksSession current, double expected, Guid? worksheetId = null, Guid? chartId = null)
        {
            var projection = ExcelSdk.CalculateChart(current, worksheetId ?? sheet.Id, chartId ?? chart.Id);
            if (projection.HasWarnings || projection.Series[0].Values.UsesCache ||
                projection.Series[0].Values.Points[0].Value.Number != expected)
                throw new InvalidDataException("The chart did not read its live worksheet values.");
        }

        static void Apply(WorksSession current, DocumentEdit edit)
            => current.ApplyCommands(new ApplyRequest(current.DocumentId, current.GetSnapshot().Revision, Guid.NewGuid(), "sdk-sample", [edit]));
    }
}
