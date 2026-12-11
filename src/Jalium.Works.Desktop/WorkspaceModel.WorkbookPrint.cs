using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Pdf;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

internal sealed partial class WorkspaceModel
{
    private void PreviewWorkbook(DocumentTab tab, DocumentSnapshot snapshot, WorkbookDocument workbook)
    {
        var sourcePath = tab.Session.Path;
        var title = tab.Title;
        var environment = FixedPageSettings.Capture() with { WorksheetSource = PrintSource(snapshot, sourcePath, title) };
        var reader = new PdfReader { IsPageOrganizationEnabled = false, IsPrintPreview = true, Report = Inform };
        reader.SetResourceReference(PdfReader.StyleProperty, "Works.PdfPrintPage");
        var setup = new WorksheetPrintSetup();
        var planning = new LatestUiRequest();
        WorksheetPrintJob? job = null;
        var window = new PrintPreviewWindow(_window, title, reader, () => reader.CurrentPageNumber,
            (owner, page, token) =>
            {
                var prepared = RequireJob();
                return PrintPreparedPagesAsync(owner, title, prepared.PageCount, page, index =>
                {
                    var paper = prepared.Pages[index];
                    return PrintPageSize(paper.Width, paper.Height);
                }, prepared.RenderPrintPageAsync, token);
            }, Inform,
            (owner, page, token) =>
            {
                var prepared = RequireJob();
                var paper = prepared.Pages[page - 1];
                return ExportPreviewPngAsync(sourcePath, owner, prepared.Revision, new(page, setup.Dpi), paper.Width, paper.Height,
                    prepared.PreflightPagePngAsync,
                    (output, plan, cancellation) => prepared.ExportPagePngWithPreflightAsync(output, plan, overwrite: true, cancellation), token);
            },
            (owner, token) =>
            {
                var prepared = RequireJob();
                return SavePrintPdfAsync(sourcePath, owner, cancellation => prepared.RenderPdfAsync(title, cancellation), token);
            }, layoutSettings: setup, layoutSettingsOpen: true);
        window.SetOutputAvailable(false);
        window.Closed += (_, _) => planning.Dispose();
        var selection = ((ExcelEditor)tab.Editor).CapturePrintView(workbook);
        setup.Configure(workbook, selection.ActiveSheetId, selection.SheetIds, selection.Areas, StartPlanning,
            () => UpdateDetails(reader.CurrentPageNumber));
        window.Show();
        StartPlanning(setup.Options);

        void StartPlanning(WorksheetPrintOptions options) => _ = PlanAsync(options);

        async Task PlanAsync(WorksheetPrintOptions options)
        {
            using var request = planning.Begin();
            if (request is null) return;
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, request.Token);
            var token = operation.Token;
            job = null;
            window.SetOutputAvailable(false);
            window.SetOutputDetails(null);
            setup.ShowStatus("正在分页…");
            try
            {
                var prepared = await ExcelSdk.PreparePrintAsync(snapshot, options, environment, token);
                if (!request.IsCurrent || token.IsCancellationRequested) return;
                PrintPreviewWindow.ShowPreparedPages(reader, prepared.PageCount, index =>
                {
                    var paper = prepared.Pages[index];
                    return (paper.Width, paper.Height);
                }, prepared.RenderPrintPageAsync, UpdateDetails);
                job = prepared;
                UpdateDetails(reader.CurrentPageNumber);
                setup.ShowStatus("");
                window.SetOutputAvailable(true);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (!request.IsCurrent || token.IsCancellationRequested) return;
                reader.ClearPrintedPages();
                setup.ShowStatus(error.Message, isError: true);
            }
        }

        void UpdateDetails(int page)
        {
            if (job is not { } prepared || page < 1 || page > prepared.PageCount) return;
            var paper = prepared.Pages[page - 1];
            const double millimetersPerPoint = 25.4 / 72;
            string size = $"{paper.Width * millimetersPerPoint:0.##} × {paper.Height * millimetersPerPoint:0.##} mm";
            window.SetOutputDetails($"修订 {prepared.Revision:N0} · {paper.SheetName} · {size} · {prepared.PageCount:N0} 页 · PNG {setup.Dpi:0} DPI");
        }

        WorksheetPrintJob RequireJob() =>
            job ?? throw new InvalidOperationException("请先为选定的工作簿范围生成预览。");
    }
}
