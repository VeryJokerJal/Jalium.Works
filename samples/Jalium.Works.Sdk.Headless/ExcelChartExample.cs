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

        void Check(WorksSession current, double expected)
        {
            var projection = ExcelSdk.CalculateChart(current, sheet.Id, chart.Id);
            if (projection.HasWarnings || projection.Series[0].Values.UsesCache ||
                projection.Series[0].Values.Points[0].Value.Number != expected)
                throw new InvalidDataException("The chart did not read its live worksheet values.");
        }

        static void Apply(WorksSession current, DocumentEdit edit)
            => current.ApplyCommands(new ApplyRequest(current.DocumentId, current.GetSnapshot().Revision, Guid.NewGuid(), "sdk-sample", [edit]));
    }
}
