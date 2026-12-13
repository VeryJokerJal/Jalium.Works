using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

internal static class ExcelExternalLinkExample
{
    internal static async Task<int> RunAsync(string directory, CancellationToken token)
    {
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        var quantity = new CellAddress(0, 0);
        var reportAddress = new CellAddress(1, 1);
        var inputs = Worksheet.Create("Source Data") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(quantity, new("17", CellValueKind.Number))
        };
        var source = new WorkbookDocument(Guid.NewGuid(), [inputs]);
        string sourcePath = Path.Combine(directory, "external-link-source.xlsx");
        await using (var sourceSession = ExcelSdk.FromDocument(source))
        await using (var output = File.Create(sourcePath))
            await sourceSession.SaveCopyAsync(output, DocumentFormat.Xlsx, cancellationToken: token);

        var link = new WorkbookExternalLink(Guid.NewGuid(), "external-link-source.xlsx",
            [new("Source Data", ImmutableDictionary<CellAddress, FormulaValue>.Empty.Add(quantity, FormulaValue.Numeric(13)))]);
        var reportSheet = Worksheet.Create("Report") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(new(0, 0), new("External workbook inventory"))
                .Add(new(1, 0), new("Twice the cached quantity"))
                .Add(reportAddress, new("='[1]Source Data'!A1*2"))
        };
        await using var report = ExcelSdk.FromDocument(new(Guid.NewGuid(), [reportSheet]) { ExternalLinks = [link] });
        string offlinePath = Path.Combine(directory, "external-link-offline.xlsx");
        await using (var output = File.Create(offlinePath))
            await report.SaveCopyAsync(output, DocumentFormat.Xlsx, cancellationToken: token);
        await using var offline = await ExcelSdk.OpenAsync(offlinePath, token);
        var declared = await ExcelSdk.InspectExternalLinksAsync(offline, cancellationToken: token);
        var cached = new WorkbookCalculation(ExcelSdk.GetDocument(offline)).Inspect(reportSheet.Id, reportAddress);
        if (declared.Dependencies is not [{ SourceSheet: "Source Data" }] || cached.Value.Number != 26 ||
            cached.ExternalSources is not [{ State: WorkbookExternalLinkState.Imported }])
            throw new InvalidDataException("The external workbook cache or the dependency changed on reopen.");

        ExcelSdk.ChangeExternalLinkTarget(offline, link.Id, new Uri(sourcePath).AbsoluteUri);
        offline.SourceAccess.AuthorizeAsync = (request, _) => ValueTask.FromResult(
            request.Record.Kind == WorksSourceKind.WorkbookLink && request.Record.ObjectId == link.Id &&
            request.Record.Scope == WorksSourceScope.File && request.Location == sourcePath);
        await ExcelSdk.RefreshExternalLinkAsync(offline, link.Id, async (request, cancellationToken) =>
        {
            if (request.Target != new Uri(sourcePath).AbsoluteUri)
                throw new InvalidDataException("The request does not identify the selected source.");
            await using var opened = await ExcelSdk.OpenAsync(sourcePath, cancellationToken);
            return ExcelSdk.CaptureExternalLinkSnapshot(ExcelSdk.GetDocument(opened), "inventory:2026-11-27",
                DateTimeOffset.UtcNow, cancellationToken);
        }, cancellationToken: token);
        if (offline.SourceAccess.GetHistory() is not [{ Status: WorksSourceStatus.Completed, ExplicitBinding: true }])
            throw new InvalidDataException("The selected workbook was not recorded as a one-time read.");
        Console.WriteLine("WORKS_SOURCE_POLICY_SDK_OK");
        foreach (var format in new[] { DocumentFormat.Xlsx, DocumentFormat.Works })
        {
            string refreshedPath = Path.Combine(directory, "external-link-refreshed" + DocumentStore.Extension(format));
            await using (var output = File.Create(refreshedPath))
                await offline.SaveCopyAsync(output, format, cancellationToken: token);
            await using var reopened = await ExcelSdk.OpenAsync(refreshedPath, token);
            var value = new WorkbookCalculation(ExcelSdk.GetDocument(reopened)).Inspect(reportSheet.Id, reportAddress);
            if (value.Value.Number != 34 || value.ExternalSources is not
                [{ State: WorkbookExternalLinkState.Verified, SourceVersion: "inventory:2026-11-27" }])
                throw new InvalidDataException("The explicitly refreshed workbook did not retain its version and result.");
        }
        ExcelSdk.BreakExternalLink(offline, link.Id);
        var disconnected = ExcelSdk.GetDocument(offline);
        if (!disconnected.ExternalLinks.IsEmpty || disconnected.Sheets[0].Cells[reportAddress] is not { Input: "34", IsFormula: false } ||
            !offline.Undo() || ExcelSdk.GetDocument(offline).ExternalLinks.Length != 1)
            throw new InvalidDataException("The link did not disconnect or undo as a single change.");
        Console.WriteLine("EXCEL_EXTERNAL_LINK_OK");
        return 0;
    }
}
