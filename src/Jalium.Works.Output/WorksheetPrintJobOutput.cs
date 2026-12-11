using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private const string WorksheetPrintPngRenderer = "works-png-worksheet-print-1";

    internal static Task<WorksheetPrintJob> PrepareWorksheetPrintAsync(DocumentSnapshot snapshot, WorksheetPrintOptions options,
        FixedPageSettings environment, CancellationToken token) =>
        Task.Run(() =>
        {
            if (snapshot.Document is not WorkbookDocument workbook)
                throw new ArgumentException("工作表打印需要工作簿快照。", nameof(snapshot));

            var scope = ResolveWorksheetPrintScope(workbook, options);
            using var renderer = new PageRenderer(snapshot, token, environment.CalculationTime, culture: environment.GetCulture())
            {
                WorksheetSource = environment.WorksheetSource
            };
            var pages = renderer.MeasureWorksheetPrint(workbook, scope);
            if (pages.IsEmpty)
                throw new InvalidOperationException("所选范围没有可打印的可见页面。");
            return new WorksheetPrintJob(snapshot, scope, environment, pages);
        }, token);

    private static WorksheetPrintOptions ResolveWorksheetPrintScope(WorkbookDocument workbook, WorksheetPrintOptions options)
    {
        if (options.Scope == WorksheetPrintScope.Workbook)
        {
            if (!options.SheetIds.IsDefaultOrEmpty || !options.Selection.IsDefaultOrEmpty)
                throw new ArgumentException("整本工作簿范围不需要工作表或单元格选区。", nameof(options));
            return options with { SheetIds = [], Selection = [] };
        }

        if (options.Scope is not (WorksheetPrintScope.Worksheets or WorksheetPrintScope.Selection) ||
            options.SheetIds.IsDefaultOrEmpty || options.SheetIds.Distinct().Count() != options.SheetIds.Length)
            throw new ArgumentException("请选择有效且不重复的工作表。", nameof(options));

        var ids = options.SheetIds.ToHashSet();
        var sheets = workbook.Sheets.Where(sheet => sheet.IsVisible && ids.Contains(sheet.Id)).ToImmutableArray();
        if (sheets.Length != ids.Count)
            throw new ArgumentException("打印范围内包含隐藏或不存在的工作表。", nameof(options));

        if (options.Scope == WorksheetPrintScope.Worksheets)
        {
            if (!options.Selection.IsDefaultOrEmpty)
                throw new ArgumentException("打印指定工作表时无需提供单元格选区。", nameof(options));
            return options with { SheetIds = sheets.Select(sheet => sheet.Id).ToImmutableArray(), Selection = [] };
        }

        if (sheets.Length != 1 || sheets[0].IsChartSheet || options.Selection.IsDefaultOrEmpty)
            throw new ArgumentException("请从一个可见网格工作表选择要打印的单元格。", nameof(options));
        return options with { Selection = WorksheetSelection.Create(options.Selection).DisjointAreas().ToImmutableArray() };
    }

    internal static Task<PdfArtifact> RenderWorksheetPrintPdfAsync(WorksheetPrintJob job, string title, CancellationToken token) =>
        Task.Run(() =>
        {
            using var renderer = CreateWorksheetPrintRenderer(job, token);
            return renderer.CreateFixedPagePdf(title, archival: false);
        }, token);

    internal static Task<PngPagePreflight> PreflightWorksheetPrintPngAsync(WorksheetPrintJob job, PngPageOptions options,
        CancellationToken token) =>
        Task.Run(() =>
        {
            using var renderer = CreateWorksheetPrintRenderer(job, token);
            var (page, resources, _) = renderer.PrepareRecordedPngPage(options);
            using (resources)
            {
                token.ThrowIfCancellationRequested();
                return CreatePngPreflight(job.Snapshot, options, page.Receipt, page.Width, page.Height,
                    WorksheetPrintPngRenderer, job);
            }
        }, token);

    internal static Task<PngPageReceipt> RenderWorksheetPrintPngAsync(WorksheetPrintJob job, PngPageOptions options,
        Stream? output, (string Path, bool Overwrite)? destination, PngPagePreflight? preflight, CancellationToken token) =>
        Task.Run(async () =>
        {
            if (output is { CanWrite: false }) throw new ArgumentException("输出流需要可写。", nameof(output));
            using var renderer = CreateWorksheetPrintRenderer(job, token);
            var (page, resources, _) = renderer.PrepareRecordedPngPage(options);
            using (resources)
            {
                ValidatePngPreflightRender(preflight, page.Receipt, page.Width, page.Height, WorksheetPrintPngRenderer);
                token.ThrowIfCancellationRequested();
                return destination is { } file
                    ? await AtomicFile.WriteAsync(file.Path, file.Overwrite, WriteAsync, token).ConfigureAwait(false)
                    : await WriteAsync(output!, token).ConfigureAwait(false);
            }

            async Task<PngPageReceipt> WriteAsync(Stream stream, CancellationToken cancellation)
            {
                await PngPageWriter.WriteManagedAsync(stream, page.Receipt, page.DrawTile, cancellation).ConfigureAwait(false);
                return page.Receipt;
            }
        }, token);

    internal static Task<DecodedRaster> RenderWorksheetPrintRasterAsync(WorksheetPrintJob job, int pageNumber, double dpi,
        CancellationToken token) =>
        Task.Run(() =>
        {
            using var renderer = CreateWorksheetPrintRenderer(job, token);
            var (page, resources, _) = renderer.PrepareRecordedPngPage(new(pageNumber, dpi));
            using (resources)
                return new DecodedRaster(page.Receipt.PixelWidth, page.Receipt.PixelHeight,
                    PngPageWriter.RenderManagedPixels(page.Receipt, page.DrawTile, token), false);
        }, token);

    private static PageRenderer CreateWorksheetPrintRenderer(WorksheetPrintJob job, CancellationToken token)
    {
        var settings = job.Environment;
        var renderer = new PageRenderer(job.Snapshot, token, settings.CalculationTime, culture: settings.GetCulture())
        {
            WorksheetPrint = job,
            WorksheetSource = settings.WorksheetSource ?? new WorksheetPrintSource(""),
            FontAssets = settings.FontAssets
        };
        try
        {
            if (!settings.FontAssets.IsDefaultOrEmpty)
                renderer.RegisterFontAssets();
            return renderer;
        }
        catch
        {
            renderer.Dispose();
            throw;
        }
    }

    private sealed partial class PageRenderer
    {
        internal WorksheetPrintJob? WorksheetPrint { get; init; }

        internal ImmutableArray<WorksheetPrintPage> MeasureWorksheetPrint(WorkbookDocument workbook, WorksheetPrintOptions options)
        {
            var pages = ImmutableArray.CreateBuilder<WorksheetPrintPage>();
            Worksheet? sheet = null;
            var target = new WorksheetPageTarget((number, width, height) =>
            {
                pages.Add(new(number, sheet!.Id, sheet.Name, width, height));
                return null;
            }, static () => { }, Sheet: source => sheet = source);
            RenderWorkbook(target, workbook, options, plannedPageCount: 0);
            return pages.ToImmutable();
        }

        private void RenderWorksheetPrint(WorksheetPageTarget target, WorkbookDocument workbook, WorksheetPrintJob job)
        {
            Worksheet? sheet = null;
            var checkedTarget = target with
            {
                Begin = (number, width, height) =>
                {
                    if (number > job.PageCount || job.Pages[number - 1] is not { } expected ||
                        expected.SheetId != sheet?.Id || expected.Width != width || expected.Height != height)
                        throw new EditConflictException("工作表打印分页已变化，请重新打开打印预览。");
                    return target.Begin(number, width, height);
                },
                Sheet = source => sheet = source
            };
            RenderWorkbook(checkedTarget, workbook, job.Options, job.PageCount);
            if (_pageCount != (target.LastPage ?? job.PageCount))
                throw new EditConflictException("工作表打印分页已变化，请重新打开打印预览。");
        }
    }
}
