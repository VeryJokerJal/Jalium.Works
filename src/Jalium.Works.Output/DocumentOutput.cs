using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public sealed record PdfArtifact(long Revision, int PageCount, byte[] Bytes)
{
    public FixedPageEnvironment? Environment { get; init; }
    internal string? RendererVersion { get; init; }
    internal (double Width, double Height)? GraphicsPageSize { get; init; }
    internal IReadOnlyList<NativeWordPageGeometry>? WordGeometry { get; init; }
}

public static partial class DocumentOutput
{
    private const string FixedPageDrawingVersion = "works-page-drawing-1";
    private const string FixedPngRendererVersion = "works-png-fixed-page-1";

    public static Task<PdfArtifact> RenderPdfAsync(DocumentSnapshot snapshot, string title, CancellationToken token = default)
        => RenderPdfAsync(snapshot, title, calculationTime: null, token);

    public static Task<PdfArtifact> RenderPdfAsync(DocumentSnapshot snapshot, string title, DateTimeOffset? calculationTime,
        CancellationToken token)
        => RenderPdfAsync(snapshot, title, calculationTime, null, token);

    internal static Task<PdfArtifact> RenderPdfAsync(DocumentSnapshot snapshot, string title, DateTimeOffset? calculationTime,
        PresentationPageCache? presentationPages, CancellationToken token, WorksheetPrintSource? worksheetSource = null)
        => RenderPdfCoreAsync(snapshot, title, calculationTime, null, null, default, presentationPages, token, worksheetSource);

    public static Task<PdfArtifact> RenderPdfWithEnvironmentAsync(DocumentSnapshot snapshot, string title,
        FixedPageSettings? settings = null, CancellationToken cancellationToken = default) =>
        RenderPdfWithEnvironmentAsync(snapshot, title, settings, null, cancellationToken);

    internal static async Task<PdfArtifact> RenderPdfWithEnvironmentAsync(DocumentSnapshot snapshot, string title,
        FixedPageSettings? settings, PresentationPageCache? presentationPages, CancellationToken token)
    {
        if (snapshot.Document is Engine.PdfDocument)
            return await RenderPdfAsync(snapshot, title, token).ConfigureAwait(false);
        settings ??= FixedPageSettings.Capture();
        var culture = settings.GetCulture();
        var fonts = new FixedPageFontCollector();
        var pdf = await RenderPdfCoreAsync(snapshot, title, settings.CalculationTime, culture, fonts, settings.FontAssets,
            settings.FontAssets.IsDefaultOrEmpty ? presentationPages : null, token, settings.WorksheetSource)
            .ConfigureAwait(false);
        return await Task.Run(() => pdf with { Environment = DescribePdf(pdf, settings, fonts, token) }, token)
            .ConfigureAwait(false);
    }

    private static async Task<PdfArtifact> RenderPdfCoreAsync(DocumentSnapshot snapshot, string title, DateTimeOffset? calculationTime,
        CultureInfo? culture, FixedPageFontCollector? fonts, ImmutableArray<FixedPageFontAsset> fontAssets,
        PresentationPageCache? presentationPages, CancellationToken token, WorksheetPrintSource? worksheetSource, bool archival = false,
        PdfWordTagPlan? wordTags = null)
    {
        if (snapshot.Document is Engine.PdfDocument source)
            return await Task.Run(() => ExistingPdfArtifact(snapshot.Revision, source, token), token).ConfigureAwait(false);

        if (!archival && wordTags is null)
        {
            var managed = await TryRenderNativePdfAsync(snapshot, title, calculationTime, culture, fonts, fontAssets,
                presentationPages, worksheetSource, token).ConfigureAwait(false);
            if (managed is not null) return managed;
        }

        return await Task.Run(() =>
        {
            using var renderer = new PageRenderer(snapshot, token, calculationTime, presentationPages, culture)
            {
                FontUsage = fonts, FontAssets = fontAssets, WorksheetSource = worksheetSource,
                WordTags = wordTags
            };
            if (!fontAssets.IsDefaultOrEmpty)
                renderer.RegisterFontAssets();
            return renderer.CreatePdf(title, archival);
        }, token).ConfigureAwait(false);
    }

    private static Task<PdfArtifact?> TryRenderNativePdfAsync(DocumentSnapshot snapshot, string title, DateTimeOffset? calculationTime,
        CultureInfo? culture, FixedPageFontCollector? fonts, ImmutableArray<FixedPageFontAsset> fontAssets,
        PresentationPageCache? presentationPages, WorksheetPrintSource? worksheetSource, CancellationToken token, bool archival = false)
        => Task.Run(() => snapshot.Document switch
        {
            PresentationDocument deck when fontAssets.IsDefaultOrEmpty =>
                GraphicsSlidePdf.TryRender(snapshot, deck, title, presentationPages, token, archival) ??
                TryRenderManagedPresentationPdf(snapshot, deck, title, presentationPages, fonts, token, archival),
            TextDocument text when fontAssets.IsDefaultOrEmpty || OperatingSystem.IsLinux() =>
                TryRenderManagedWordPdf(snapshot, text, title, fonts, fontAssets, culture, token, archival),
            WorkbookDocument workbook when fontAssets.IsDefaultOrEmpty =>
                TryRenderManagedWorksheetPdf(snapshot, workbook, title, calculationTime, culture, fonts, worksheetSource, token, archival),
            _ => null
        }, token);

    public static Task<PngPageReceipt> RenderPagePngAsync(DocumentSnapshot snapshot, Stream output,
        PngPageOptions options, CancellationToken token = default)
        => RenderPagePngAsync(snapshot, output, options, null, token);

    internal static async Task<PngPageReceipt> RenderPagePngAsync(DocumentSnapshot snapshot, Stream output,
        PngPageOptions options, PresentationPageCache? presentationPages, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(output);
        return (await RenderPagePngCoreAsync(snapshot, output, options, presentationPages, null, token).ConfigureAwait(false)).Image;
    }

    private static Task<RenderedPngPage> RenderPagePngCoreAsync(DocumentSnapshot snapshot, Stream? output, PngPageOptions options,
        PresentationPageCache? presentationPages, IncrementalHash? pixelHash, CancellationToken token,
        PngPagePreflight? preflight = null, (string Path, bool Overwrite)? destination = null)
        => Task.Run(async () =>
        {
            ArgumentNullException.ThrowIfNull(options);
            if (output is { CanWrite: false })
                throw new ArgumentException("输出流需要可写。", nameof(output));
            var culture = options.CultureName is { } name ? CultureInfo.GetCultureInfo(name) : null;
            PngPageWriter.ValidateOptions(options);
            // Worksheet layout also uses the culture from this render task for row height measurement.
            if (pixelHash is not null && culture is not null) CultureInfo.CurrentCulture = culture;
            if (snapshot.Document is PresentationDocument deck &&
                GraphicsSlidePng.Prepare(snapshot, deck, options, presentationPages, token) is { } graphics)
            {
                var page = new PreparedPngPage(graphics.Receipt, deck.Width, deck.Height, graphics.DrawTile);
                return await CompletePngPageAsync(page, "works-png-graphics-1", null).ConfigureAwait(false);
            }

            var fonts = pixelHash is null ? null : new FixedPageFontCollector();
            var (prepared, version) = snapshot.Document switch
            {
                PresentationDocument presentation => (PrepareManagedPresentationPng(snapshot, presentation, options, token,
                    presentationPages, fonts, pixelHash is null ? null : culture), "works-png-managed-presentation-1"),
                TextDocument text => (PrepareManagedWordPng(snapshot, text, options, culture, token, fonts), "works-png-managed-word-1"),
                WorkbookDocument workbook => (PrepareManagedWorksheetPng(snapshot, workbook, options, culture, token, fonts),
                    "works-png-managed-worksheet-1"),
                _ => (null, "")
            };
            if (prepared is not null)
                return await CompletePngPageAsync(prepared, version, fonts).ConfigureAwait(false);

            fonts = pixelHash is null ? null : new FixedPageFontCollector();
            using var renderer = new PageRenderer(snapshot, token, options.CalculationTime, presentationPages, culture)
            {
                WorksheetSource = options.WorksheetSource,
                FontUsage = fonts,
                TrackPngFontEvidence = fonts is not null
            };
            var (recorded, resources, binary) = renderer.PrepareRecordedPngPage(options);
            using (resources)
                return await CompletePngPageAsync(recorded, FixedPngRendererVersion, fonts, binary).ConfigureAwait(false);

            async Task<RenderedPngPage> CompletePngPageAsync(PreparedPngPage page, string rendererVersion,
                FixedPageFontCollector? fontUsage, bool binary = false)
            {
                ValidatePngPreflightRender(preflight, page.Receipt, page.Width, page.Height, rendererVersion);
                token.ThrowIfCancellationRequested();
                var result = new RenderedPngPage(page.Receipt, page.Width, page.Height, rendererVersion, fontUsage);
                if (output is not null)
                    await WriteAsync(output, token).ConfigureAwait(false);
                else if (destination is { } file)
                    return await AtomicFile.WriteAsync(file.Path, file.Overwrite, async (stream, cancellation) =>
                    {
                        await WriteAsync(stream, cancellation).ConfigureAwait(false);
                        return result;
                    }, token).ConfigureAwait(false);
                return result;

                Task WriteAsync(Stream stream, CancellationToken cancellation) =>
                    PngPageWriter.WriteManagedAsync(stream, page.Receipt, page.DrawTile, cancellation, binary, pixelHash);
            }
        }, token);

    public static Task<PngPageReceipt> ExportPagePngAsync(DocumentSnapshot snapshot, string path, PngPageOptions options,
        bool overwrite, CancellationToken token = default) =>
        ExportPagePngAsync(snapshot, path, options, overwrite, null, token);

    internal static Task<PngPageReceipt> ExportPagePngAsync(DocumentSnapshot snapshot, string path, PngPageOptions options,
        bool overwrite, PresentationPageCache? pages, CancellationToken token) =>
        AtomicFile.WriteAsync(path, overwrite, (output, cancellation) => RenderPagePngAsync(snapshot, output, options, pages, cancellation), token);

    public static Task<PdfArtifact> ExportPdfAsync(DocumentSnapshot snapshot, string title, string path, bool overwrite,
        CancellationToken token = default) => ExportPdfAsync(snapshot, title, path, overwrite, null, token);

    internal static async Task<PdfArtifact> ExportPdfAsync(DocumentSnapshot snapshot, string title, string path, bool overwrite,
        PresentationPageCache? pages, CancellationToken token, WorksheetPrintSource? worksheetSource = null)
    {
        var result = await RenderPdfAsync(snapshot, title, null, pages, token, worksheetSource).ConfigureAwait(false);
        await AtomicFile.WriteAsync(path, result.Bytes, overwrite, token).ConfigureAwait(false);
        return result;
    }

    public static async Task<PdfArtifact> ExportPdfWithEnvironmentAsync(DocumentSnapshot snapshot, string title, string path,
        bool overwrite, FixedPageSettings? settings = null, CancellationToken cancellationToken = default)
    {
        var result = await RenderPdfWithEnvironmentAsync(snapshot, title, settings, cancellationToken).ConfigureAwait(false);
        await AtomicFile.WriteAsync(path, result.Bytes, overwrite, cancellationToken).ConfigureAwait(false);
        return result;
    }

    public static Task<string> ReadPdfTextAsync(ImmutableArray<byte> bytes, int pageNumber, CancellationToken token = default)
        => ReadPdfTextCoreAsync(bytes, pageNumber, token);

    internal static Task<string> ReadPdfTextCoreAsync(ImmutableArray<byte> bytes, int pageNumber,
        CancellationToken token, ReadOnlyMemory<char>? protectedPassword = null)
        => Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            if (protectedPassword is { } password)
            {
                if (NativePdfStructure.TryReadAuthorizedPageText(bytes.AsMemory(), password, pageNumber, out var native, token))
                    return native;
                throw PdfAccessException.Unsupported();
            }
            if (NativePdfStructure.TryReadPageText(bytes.AsMemory(), pageNumber, out var text, token)) return text;
            ReadUnprotectedPdfPageCount(bytes.AsMemory(), token);
            throw UnreadablePdfText();
        }, token);

    public static Task<ImmutableArray<PdfSearchHit>> FindPdfAsync(ImmutableArray<byte> bytes, string query, CancellationToken token = default)
        => FindPdfCoreAsync(bytes, query, token);

    internal static async Task<ImmutableArray<PdfSearchHit>> FindPdfCoreAsync(ImmutableArray<byte> bytes, string query,
        CancellationToken token, ReadOnlyMemory<char>? protectedPassword = null)
        => (await SearchPdfTextCoreAsync(bytes, query, token, protectedPassword).ConfigureAwait(false)).Hits;

    private static int ReadUnprotectedPdfPageCount(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        if (NativePdfStructure.TryReadPageCount(bytes, out int count, out bool encrypted, out _, token)) return count;
        if (encrypted) throw PdfAccessException.RequiresPassword();
        throw new InvalidDataException("PDF 结构无效或超出页数读取支持范围。");
    }

    private static InvalidDataException UnreadablePdfText() => new("无法读取此 PDF 的文字编码或内容流。");

    private static PdfArtifact ExistingPdfArtifact(long revision, Engine.PdfDocument source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int count = ReadUnprotectedPdfPageCount(source.Bytes.AsMemory(), token);
        return new(revision, count, source.Bytes.ToArray());
    }

    private delegate FixedPageCanvas? BeginPage(int number, double width, double height, uint background);
    private sealed record PageTarget(BeginPage Begin, Action End, int? LastPage = null);
    internal sealed record PreparedPngPage(PngPageReceipt Receipt, double Width, double Height,
        Action<FixedRasterSurface, Matrix3x2, CancellationToken> DrawTile);
    private sealed record RenderedPngPage(PngPageReceipt Image, double Width, double Height, string RendererVersion,
        FixedPageFontCollector? FontUsage);
    private sealed record RecordedPngPage(FixedPageRecording Drawing, PngPageReceipt Receipt, uint Background, double Width, double Height);

    private sealed partial class PageRenderer(DocumentSnapshot? sourceSnapshot, CancellationToken token,
        DateTimeOffset? calculationTime = null, PresentationPageCache? presentationPages = null,
        CultureInfo? culture = null) : IDisposable
    {
        // A vector-only rendering pass has no source OfficeDocument.
        private DocumentSnapshot snapshot => sourceSnapshot ?? throw new InvalidOperationException("此页面没有源办公文档。");
        private const int PageLimit = DocumentValidation.MaximumFixedPages;
        private FixedPagePaint _paint;
        private Dictionary<(Guid Id, bool Monochrome, PictureColorAdjustments Colors), DecodedRaster>? _decodedImages;
        private int _pageCount;
        private WordPdfNavigation? _wordPdfNavigation;
        private CancellationToken Cancellation => token;
        internal PdfWordTagPlan? WordTags { private get; init; }
        internal bool TrackPngFontEvidence { private get; init; }

        internal PdfArtifact CreatePdf(string title, bool archival)
        {
            if (!archival && WordTags is null && FontAssets.IsDefaultOrEmpty && snapshot.Document is TextDocument text &&
                TryCreateNativeWordPdf(text, title) is { } positioned)
                return positioned;
            return CreateFixedPagePdf(title, archival);
        }

        internal PdfArtifact CreateFixedPagePdf(string title, bool archival, int? wordPageCount = null, PdfPressJob? press = null)
        {
            using var stream = new MemoryStream();
            var output = new NativePdfWriter(title, $"Document {snapshot.Document.Id:D}, revision {snapshot.Revision}", press);
            var printColors = press?.Options.Grayscale == true
                ? new PresentationPrintColorConversion(PresentationPrintColor.Grayscale, token) : PrintColors();
            if (snapshot.Document is TextDocument word)
                _wordPdfNavigation = WordPdfNavigation.Create(word);
            var fonts = new Dictionary<ManagedOpenTypeFace, NativePdfFont>();
            var images = new Dictionary<DecodedRaster, NativePdfImage>();
            if (snapshot.Document is WorkbookDocument && WorksheetSource is null && !string.IsNullOrEmpty(title))
                WorksheetSource = new WorksheetPrintSource(WorksheetPrintSource.FromPath(title).FileName);
            Render(new PageTarget((number, width, height, background) =>
            {
                var page = output.AddPage(width, height);
                page.FillRectangle(new(0, 0, width, height), FixedPageColor.Pdf(background));
                return new PdfPageCanvas(output, page, number, fonts, images, requireSubsets: !FontAssets.IsDefaultOrEmpty,
                    printColors: printColors);
            }, static () => { }), wordPageCount: wordPageCount);
            _wordPdfNavigation?.WriteTo(output, WordTags);
            if (!output.TryWrite(stream, 64 * 1024 * 1024, token, archival))
                throw new InvalidDataException("固定版式 PDF 超出字体程序或归档元数据的支持范围。");
            return new PdfArtifact(snapshot.Revision, _pageCount, stream.ToArray());
        }

        private RecordedPngPage RecordPngPage(PngPageOptions options)
        {
            if (PresentationPrint is null && presentationPages is not null && snapshot.Document is PresentationDocument deck)
            {
                var visible = deck.Slides.Where(slide => !slide.Hidden).ToArray();
                if (visible.Length == 0)
                    throw new InvalidOperationException("演示文稿没有可导出的可见幻灯片。");
                if (options.PageNumber > visible.Length)
                    throw new ArgumentOutOfRangeException(nameof(options), "指定的页面不存在。");
                token.ThrowIfCancellationRequested();
                var slide = visible[options.PageNumber - 1];
                var selected = PngPageWriter.Prepare(snapshot.Revision, options, deck.Width, deck.Height);
                var drawing = presentationPages.Acquire(deck, slide, () => RecordSlide(deck, slide));
                FontUsage?.Merge(drawing.Fonts, drawing.FontManifestComplete);
                RecordPngSlideMetricEvidence(slide, FontUsage);
                return new(drawing.Drawing, selected, PageBackground(options, Color(slide.Background, FixedPageColor.White)),
                    deck.Width, deck.Height);
            }

            RecordedPngPage? page = null;
            Render(new PageTarget((number, width, height, background) =>
            {
                if (number != options.PageNumber) return null;
                page = new(new(token), PngPageWriter.Prepare(snapshot.Revision, options, width, height),
                    PageBackground(options, background), width, height);
                return page.Drawing;
            }, static () => { }, options.PageNumber), options.Background);
            return page ?? throw new ArgumentOutOfRangeException(nameof(options), "指定的页面不存在。");
        }

        internal async Task<PngPageReceipt> WritePngPageAsync(Stream output, PngPageOptions options) =>
            (await WritePngPageWithGeometryAsync(output, options, null).ConfigureAwait(false)).Receipt;

        internal async Task<(PngPageReceipt Receipt, double Width, double Height)> WritePngPageWithGeometryAsync(
            Stream? output, PngPageOptions options, IncrementalHash? pixelHash, Action<PngPageReceipt, double, double>? verify = null)
        {
            var (page, resources, binary) = PrepareRecordedPngPage(options);
            using (resources)
            {
                verify?.Invoke(page.Receipt, page.Width, page.Height);
                token.ThrowIfCancellationRequested();
                if (output is not null)
                    await PngPageWriter.WriteManagedAsync(output, page.Receipt, page.DrawTile, token, binary, pixelHash)
                        .ConfigureAwait(false);
                return (page.Receipt, page.Width, page.Height);
            }
        }

        internal (PreparedPngPage Page, IDisposable Resources, bool Binary) PrepareRecordedPngPage(PngPageOptions options)
        {
            var page = RecordPngPage(options);
            var printColors = PrintColors();
            var raster = ReplayPageRaster(page, token, printColors);
            return (new(page.Receipt, page.Width, page.Height, raster.DrawTile), raster, printColors?.IsBinary == true);
        }

        private static ManagedPageRaster ReplayPageRaster(RecordedPngPage page, CancellationToken token,
            PresentationPrintColorConversion? printColors = null, PreviewGlyphCache.Frame? glyphCache = null)
        {
            var raster = new ManagedPageRaster(page.Receipt, page.Width, page.Height, page.Background, token, glyphCache);
            try
            {
                page.Drawing.Replay(new RasterPageCanvas(raster, printColors), token);
                raster.VerifyState();
                return raster;
            }
            catch
            {
                raster.Dispose();
                throw;
            }
        }

        private static uint PageBackground(PngPageOptions options, uint document) => options.Background switch
        {
            PngBackground.White => FixedPageColor.White,
            PngBackground.Transparent => FixedPageColor.Transparent,
            _ => document
        };

        private void Render(PageTarget target, PngBackground background = PngBackground.Document, int? wordPageCount = null)
        {
            switch (snapshot.Document)
            {
                case TextDocument text: RenderText(target, text, wordPageCount); break;
                case WorkbookDocument workbook: RenderWorkbook(target, workbook); break;
                case PresentationDocument deck when PresentationPrint is { } print: RenderPrintDeck(target, deck, print, background); break;
                case PresentationDocument deck: RenderDeck(target, deck); break;
                default: throw new NotSupportedException("此固定页面输出仅支持文字文档、工作簿和演示文稿。");
            }
        }

        public void Dispose() => DisposeShapingFonts();

        private FixedPageCanvas? Begin(PageTarget target, double width, double height, uint background) =>
            target.Begin(NextPageNumber(), width, height, background);

        private int NextPageNumber()
        {
            token.ThrowIfCancellationRequested();
            if (++_pageCount > PageLimit)
                throw new InvalidDataException("当前一次输出最多支持 1,000 页。");
            return _pageCount;
        }

        private void RenderText(PageTarget target, TextDocument document, int? pageCount)
        {
            var layouts = document.GetSectionLayouts();
            var drawing = new FixedWordDrawing(this, target);
            LayoutText(drawing, document, layouts, pageCount ?? CountPagesForRunningText(document, layouts), navigation: _wordPdfNavigation);
        }

        private int LayoutTextCore(IWordCompatibilityDrawing? drawing, TextDocument document, ImmutableArray<TextSectionLayout> layouts, int total,
            WordBeforeAnchorPlan? earlyPlan, WordWrapSurvey? wrapSurvey, WordAnchorLocator? anchors = null,
            ICollection<WordFigurePlacement>? figureLocations = null, IWordPageOutput? nativeOutput = null,
            WordPdfNavigation? navigation = null, WordTextPageLocator? textPage = null)
        {
            int sectionIndex = 0;
            int displayedNumber = layouts[0].PageNumberStart ?? 1;
            bool firstInSection = true;
            var pageBands = layouts[0].HeaderFooter;
            var noteEntries = TextNotes.Resolve(document);
            var paragraphLayout = new WordParagraphContext(document, noteEntries.ToLookup(entry => entry.Note.ParagraphId),
                MarkWordRevisions ? new WordPrintMarkup(document.Revisions) : null);
            ImmutableArray<ParagraphLine> headerLines = default, footerLines = default;
            var (setup, pageWidth, pageLeft, top, bottom, columns) = PageGeometry();
            int columnIndex = 0;
            float width = (float)columns[0].Width, left = pageLeft;
            float columnTop = top, bandEnd = top, occupiedEnd = top;
            var pagePictures = document.PagePictures.ToLookup(placement => placement.PageNumber);
            int lastPicturePage = pagePictures.Select(page => page.Key).DefaultIfEmpty(1).Max();
            var floatingTables = TextTableFloatingPosition.AlignAnchors(document.Tables, document.Paragraphs)
                .Where(table => table is { ParentCellId: null, FloatingPosition: not null })
                .ToLookup(table => table.FloatingPosition!.AnchorParagraphId);
            var measuredFloats = new Dictionary<(Guid Table, float Width, float Height), WordFloatingTableFlow>();
            WordFloatingTableCursor[] continuingTables = [];
            var floating = pagePictures.Count != 0 || floatingTables.Count != 0 || !document.Figures.IsEmpty || document.Paragraphs.Any(paragraph => paragraph.Runs.Any(run =>
                (run.Picture ?? run.ContentControl?.Picture)?.Anchor is not null)) ? new FloatingWordPage() : null;
            bool alternatingPages = pageBands?.DifferentEvenPages == true || document.PageBinding == TextPageBinding.Mirrored;
            int pageNumber = 1;
            int? nextDisplayedNumber = null;
            int nextLineNumber = layouts[0].LineNumbering?.Start ?? 1;
            var paragraphNotes = paragraphLayout.Notes;
            var pageNotes = noteEntries.Any(entry => entry.Note.Kind == TextNoteKind.Footnote)
                ? new FootnotePages(this, document, noteEntries.ToDictionary(entry => entry.Note.Id)) : null;
            float position = top;
            var tables = paragraphLayout.Tables;
            var figures = document.Figures.ToLookup(figure => figure.AnchorParagraphId);
            var sectionEnds = document.SectionBreaks.Select(section => section.AfterParagraphId).ToHashSet();
            int keepGroupEnd = -1;
            float pendingSpace = 0;
            if (!BeginTextPage()) return pageNumber;
            if (document.Paragraphs.IsEmpty && !RenderTrailingFloats()) return pageNumber;
            foreach (var table in InlineTables(null))
                if (!RenderTable(table)) return pageNumber;
            for (int index = 0; index < document.Paragraphs.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var paragraph = document.Paragraphs[index];
                var flow = PrepareWordParagraph(paragraphLayout, paragraph);
                if (flow.Pagination.PageBreakBefore == true &&
                    (columnIndex > 0 || columnTop > top || position > top || occupiedEnd > top))
                {
                    pendingSpace = 0;
                    if (!NextPage()) return pageNumber;
                }

                if (!RespectFloatAnchorFloor(paragraph.Id)) return pageNumber;
                bool firstFragment = true;
                foreach (var fragment in flow.Fragments)
                {
                    float above = firstFragment ? Math.Max(pendingSpace, flow.Above) : 0;
                    if (fragment.BreakAfter == WordFlowBreak.None && flow.Pagination.KeepWithNext == true && index >= keepGroupEnd &&
                        !KeepWithFollowing(index, flow, fragment, firstFragment, above))
                        return pageNumber;
                    if (!RenderFragment(flow, fragment, firstFragment, above) || nativeOutput?.Failed == true)
                        return pageNumber;
                    if (!(fragment.BreakAfter switch
                    {
                        WordFlowBreak.Column => NextBodyColumn(),
                        WordFlowBreak.Page => NextPage(),
                        _ => true
                    })) return pageNumber;
                    if (!fragment.Pieces.IsEmpty) firstFragment = false;
                }
                pendingSpace = flow.Below;
                bool sectionEnd = sectionIndex < document.SectionBreaks.Length && document.SectionBreaks[sectionIndex].AfterParagraphId == paragraph.Id;
                var followingTables = InlineTables(paragraph.Id);
                if (sectionEnd || followingTables.Any())
                {
                    position += pendingSpace;
                    pendingSpace = 0;
                }
                if (sectionEnd && !StartSection()) return pageNumber;
                foreach (var table in followingTables)
                    if (!RenderTable(table))
                        return pageNumber;
            }
            if (!document.Paragraphs.IsEmpty && !RenderTrailingFloats()) return pageNumber;
            if (!FinishAndDrain() || !RenderEndnotes()) return pageNumber;
            while (pageNumber < lastPicturePage)
            {
                token.ThrowIfCancellationRequested();
                if (!OpenPage(false)) break;
                FinishPage();
            }
            return pageNumber;

            WordBodyArea CurrentBodyArea() => new(left, width, columnTop, BodyBottom(), Math.Max(1, bottom - top - 32),
                layouts[sectionIndex].DocumentGrid);

            bool RespectFloatAnchorFloor(Guid owner)
            {
                if (earlyPlan?.MinimumSites.TryGetValue(owner, out var floor) != true) return true;
                while (pageNumber < floor.Page || pageNumber == floor.Page && columnIndex < floor.Column)
                {
                    token.ThrowIfCancellationRequested();
                    if (!NextBodyColumn()) return false;
                }
                if (floor.IsOn(pageNumber, columnIndex)) position = Math.Max(position, floor.Top);
                return true;
            }

            FloatingWordPage? StartAnchorBlock(FloatingWordPage? page, Guid owner)
            {
                if (page is null || !page.HasEarlyWrap(owner) && earlyPlan?.PlaceBelowBody != true) return page;
                var prepared = page.Copy();
                prepared.RemoveEarlyWrap(owner);
                if (earlyPlan?.PlaceBelowBody == true) prepared.MinimumWrapTop = Math.Max(position, occupiedEnd);
                return prepared;
            }

            IEnumerable<TextTable> InlineTables(Guid? paragraph) =>
                tables.At(null, paragraph).Where(table => table.FloatingPosition is null);

            WordFloatingTableCursor PrepareFloatingTable(TextTable table)
            {
                float available = table.FloatingPosition!.Horizontal switch
                {
                    TextTablePositionReference.Page => (float)setup.Width,
                    TextTablePositionReference.Margin => pageWidth,
                    _ => width
                };
                var key = (table.Id, available, bottom - top);
                if (!measuredFloats.TryGetValue(key, out var flow))
                    measuredFloats[key] = flow = PrepareFloatingWordTable(paragraphLayout, table, available, bottom - top);
                return new(flow, columnIndex);
            }

            void PlanFloatingTable(FloatingWordPage page, WordFloatingTableCursor pending, float anchorTop,
                bool continuation, bool first, Guid? owner = null)
            {
                token.ThrowIfCancellationRequested();
                var flow = pending.Flow;
                var settings = flow.Position;
                int column = Math.Min(pending.Column, columns.Length - 1);
                float columnLeft = pageLeft;
                for (int index = 0; index < column; index++) columnLeft += (float)(columns[index].Width + columns[index].GapAfter);
                var horizontal = settings.Horizontal switch
                {
                    TextTablePositionReference.Page => (0, (float)setup.Width),
                    TextTablePositionReference.Margin => (pageLeft, pageWidth),
                    _ => (columnLeft, (float)columns[column].Width)
                };
                float x = WordTableCoordinate(horizontal, flow.Width, settings.X, settings.HorizontalAlignment, displayedNumber);
                float full = bottom - top;
                float end = BodyBottom();
                float height = pending.Cursor?.HeightLeft ?? flow.Content.TailHeights[0];
                var vertical = settings.Vertical switch
                {
                    TextTablePositionReference.Page => (0, (float)setup.Height),
                    TextTablePositionReference.Margin => (top, full),
                    _ => (anchorTop, Math.Max(0, end - anchorTop))
                };
                float y = continuation ? top : settings.VerticalAlignment == TextTablePositionAlignment.Inline ? anchorTop :
                    WordTableCoordinate(vertical, Math.Min(height, full), settings.Y, settings.VerticalAlignment, displayedNumber);
                y = Math.Clamp(y, 0, end);
                bool keepWhole = document.KeepFloatingTablesOnPage && pending.Cursor is null && height <= full + TableFitTolerance;
                if (keepWhole && height > end - y) y = Math.Max(0, end - height);

                var part = At(y);
                if (part.Band is null && first && y > top)
                    part = At(top);
                if (part.Band is { } band)
                {
                    page.Add(new(flow.Wrap, WordObjectBounds.FromSize(x, y, flow.Width, band.Height), Table: band, Owner: owner));
                    if (part.Next is { } next) page.TableContinuations.Add(pending with { Cursor = next });
                }
                else page.TableContinuations.Add(pending);

                WordNestedPage At(float preferredY)
                {
                    if (owner is not null) preferredY = Math.Max(preferredY, page.MinimumWrapTop + (float)settings.DistanceTop);
                    var check = WordObjectBounds.FromSize(x, preferredY, flow.Width, Math.Min(height, Math.Max(0, end - preferredY)));
                    y = page.AvoidOverlap(flow.Wrap, check).Top;
                    float available = end - y;
                    var part = Fit(available);
                    if (part.Band is not { } current || pageNotes is null) return part;
                    var priorNotes = FloatingWordTableNotes(NewFloatingObjects(page));
                    while (true)
                    {
                        var notes = priorNotes.Concat(current.Rows.SelectMany(row => WordTableNotes(row.Cells)));
                        float bodyEnd = Math.Max(Math.Max(occupiedEnd, page.TableBottom), y + current.Height);
                        if (pageNotes.Reserve(notes, bodyEnd, top, bottom, pageWidth, first, out float limit, commit: false))
                            return part;
                        float nextRoom = limit - y;
                        if (Math.Max(occupiedEnd, page.TableBottom) > limit || nextRoom >= available - TableFitTolerance)
                            return default;
                        available = nextRoom;
                        part = Fit(available);
                        if (part.Band is not { } retry) return default;
                        current = retry;
                    }
                }

                WordNestedPage Fit(float available)
                {
                    if (keepWhole)
                    {
                        if (height <= available + TableFitTolerance) return new(flow.Content.Complete(), null, false);
                        if (!first || y > top) return default;
                    }
                    if (available < 1) return default;
                    return PlanNestedWordTable(flow.Content, pending.Cursor,
                        new WordTableRoom(available, full, pageNumber, column, first && y <= top, HeaderSpace: 0));
                }
            }

            IEnumerable<WordFloatingObject> NewFloatingObjects(FloatingWordPage? planned) =>
                planned is null || ReferenceEquals(planned, floating) ? [] : planned.Objects.Skip(floating?.Objects.Count ?? 0);

            bool CommitFloatingPage(FloatingWordPage? planned, IEnumerable<Guid> references, float end, bool first, Guid? anchor = null)
            {
                var added = NewFloatingObjects(planned);
                wrapSurvey?.Observe(anchor, new(pageNumber, columnIndex, position), top, occupiedEnd, added);
                float tableBottom = planned?.TableBottom ?? 0;
                if (!ReserveBodyNotes(references.Concat(FloatingWordTableNotes(added)), Math.Max(end, tableBottom), first, commit: true))
                    throw new InvalidDataException("无法保留浮动表格和正文的脚注位置。");
                foreach (var item in added)
                {
                    if (item.Table is not { } band) continue;
                    var bounds = item.Bounds;
                    var clip = new FixedPageRect(Math.Max(0, bounds.Left), Math.Max(0, bounds.Top),
                        Math.Min((float)setup.Width, bounds.Right), Math.Min(BodyBottom(), bounds.Bottom));
                    if (!DrawBand(band, bounds.Left, bounds.Top, repeated: false, clip)) return false;
                }
                occupiedEnd = Math.Max(occupiedEnd, tableBottom);
                floating = planned;
                return true;
            }

            bool RenderTrailingFloats()
            {
                if (floating is null || !floatingTables.Contains(null)) return true;
                if (!RespectFloatAnchorFloor(Guid.Empty)) return false;
                var planned = StartAnchorBlock(floating, Guid.Empty);
                if (ReferenceEquals(planned, floating)) planned = floating!.Copy();
                foreach (var table in floatingTables[null])
                    PlanFloatingTable(planned!, PrepareFloatingTable(table), position + pendingSpace, continuation: false,
                        first: position <= top, owner: Guid.Empty);
                return CommitFloatingPage(planned, [], position, position <= top, anchor: Guid.Empty);
            }

            FloatingWordPage? PlanParagraphFloats(FloatingWordPage? page, WordParagraphFlow flow, WordFlowFragment fragment,
                WordBodyArea area, bool firstFragment, float start)
            {
                var owner = flow.Paragraph.Id;
                bool placeFigures = firstFragment && figures.Contains(owner);
                bool placeTables = firstFragment && floatingTables.Contains(owner);
                var planned = StartAnchorBlock(page, owner);
                if (planned is null || !placeFigures && !placeTables && !fragment.Pieces.Any(piece =>
                        piece.Picture?.Model.Anchor is { } anchor && !FollowsWordCharacter(anchor)))
                    return planned;
                if (ReferenceEquals(planned, page)) planned = planned.Copy();
                PlaceParagraphPictures(planned, document, flow, fragment, setup, area, start);
                if (placeFigures) PlaceWordFigures(planned, figures[flow.Paragraph.Id], setup, pageNumber, area.Left, area.Width, start, flow.Layout);
                if (placeTables)
                    foreach (var table in floatingTables[owner])
                        PlanFloatingTable(planned, PrepareFloatingTable(table), start, continuation: false,
                            first: position <= top && columnIndex == 0, owner: owner);
                return planned;
            }

            (List<WordBodyRow> Rows, bool Complete, FloatingWordPage? Page, int NextPicture) PlanFragmentRows(
                WordColumnCursor cursor, WordParagraphFlow flow, WordBodyArea area, FloatingWordPage? page, float start,
                bool firstFragment, bool freshColumn, bool startsFragment, int nextPicture,
                WordBodyLineBuffer? measured = null, HashSet<Guid>? inheritedNotes = null)
            {
                IEnumerable<TextPiece> pieces = cursor.Remaining();
                var pictures = cursor.CharacterPictures;
                if (nextPicture < pictures.Count && measured is null) pieces = pieces.ToArray();
                var cached = page is not { HasWrap: true }
                    ? measured?.Read(() => WordBodyLines(paragraphLayout, flow, area, pieces.ToArray(), firstFragment)) : null;
                var (rows, complete) = Measure(page, cached);
                if (page is null) return (rows, complete, page, nextPicture);

                FloatingWordPage? adjusted = null;
                while (nextPicture < pictures.Count)
                {
                    token.ThrowIfCancellationRequested();
                    int position = pictures[nextPicture].Position;
                    if (LocateWordCharacter(rows, position, complete && position == cursor.Length) is not { } site) break;
                    adjusted ??= page.Copy();
                    float paragraphHeight = Math.Max(site.Height, rows[^1].End - start);
                    bool wraps = false;
                    // Pictures at the same character share its position before any of them can reflow the text.
                    do
                    {
                        var attachment = pictures[nextPicture++];
                        PlaceWordPicture(adjusted, attachment.Picture, flow.Layout, setup, area, start, paragraphHeight, site, flow.Paragraph.Id);
                        wraps |= attachment.Wraps;
                    }
                    while (nextPicture < pictures.Count && pictures[nextPicture].Position == position);

                    // Later anchors resolve against the wrapping already introduced on this page.
                    if (wraps) (rows, complete) = Measure(adjusted);
                }
                return (rows, complete, adjusted ?? page, nextPicture);

                (List<WordBodyRow> Rows, bool Complete) Measure(FloatingWordPage? obstacles, IEnumerable<ParagraphLine>? source = null)
                {
                    var layout = MeasureWordBodyRows(paragraphLayout, flow, area, pieces, start, firstFragment, obstacles,
                        freshColumn, source);
                    return PlanBodyRows(layout, flow.Pagination, start, freshColumn, startsFragment, obstacles, inheritedNotes);
                }
            }

            bool RenderFragment(WordParagraphFlow flow, WordFlowFragment fragment, bool firstFragment, float above)
            {
                if (fragment.BreakAfter != WordFlowBreak.None && fragment.Pieces.IsEmpty) return true;
                var cursor = new WordColumnCursor(fragment.Pieces);
                int nextPicture = 0;
                Func<int, bool, int>? sourceOffset = textPage is not null || anchors?.ObserveSource is not null ||
                    navigation?.NeedsOffsets(flow.Paragraph.Id) == true || WordTags?.HasInlineTags(flow.Paragraph.Id) == true
                    ? cursor.SourceOffset : null;
                bool started = false, anchorsPending = true;
                bool sameWidth = columns.All(column => column.Width == columns[0].Width);
                using var measured = sameWidth && !cursor.CharacterPictures.Any(attachment => attachment.Wraps) ? new WordBodyLineBuffer() : null;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var area = CurrentBodyArea();
                    float start = position + (started ? 0 : above);
                    bool freshColumn = position <= columnTop && columnTop == top;
                    var paragraphFloats = anchorsPending ? PlanParagraphFloats(floating, flow, fragment, area, firstFragment, start) :
                        StartAnchorBlock(floating, flow.Paragraph.Id);
                    var (rows, complete, planned, placedPictures) = PlanFragmentRows(cursor, flow, area, paragraphFloats, start,
                        firstFragment, freshColumn, !started, nextPicture, measured);
                    if (rows.Count == 0)
                    {
                        if (freshColumn && columnIndex == 0 && pageNotes?.OnPage != true)
                        {
                            if (planned is not { HasWrap: true })
                                throw new InvalidDataException("本页正文与对应脚注无法同时排下；请增大可印区域或缩短同一行的注释引用。");
                            // A wrapping object can occupy a whole column. Keep its anchor on that page and advance.
                            if (!CommitFloatingPage(planned, [], start, first: true, anchor: flow.Paragraph.Id)) return false;
                            anchorsPending = false;
                            nextPicture = placedPictures;
                        }
                        if (!NextBodyColumn()) return false;
                        continue;
                    }

                    if (!CommitFloatingPage(planned, rows.SelectMany(row => row.Notes), rows[^1].End, freshColumn, flow.Paragraph.Id))
                        return false;
                    if (firstFragment && anchorsPending && textPage?.PageNumber == pageNumber &&
                        textPage.InkAnchor is null && TextFigures.CanAnchor(flow.Paragraph))
                        textPage.InkAnchor = flow.Paragraph.Id;
                    anchorsPending = false;
                    nextPicture = placedPictures;
                    foreach (var row in rows)
                    {
                        DrawBodyLineNumber(flow.Paragraph, row.Top + row.Ascent);
                        foreach (var part in row.Lines)
                        {
                            var line = part.Line;
                            line = line with { Body = line.Body with { SourceEnd = cursor.SourceOffset(line.Body.SourceEnd) } };
                            DrawBodyLine(line, part.Region.Left, part.Region.Width, row.Top, row.Ascent, sourceOffset);
                        }
                        cursor.Advance(row.Lines.Max(part => part.Line.Body.SourceEnd));
                        position = row.End;
                        RecordBodyEnd();
                    }
                    if (complete) return true;
                    if (planned is not { HasWrap: true }) measured?.Advance(rows.Count);
                    firstFragment = false;
                    started = true;
                    if (!NextBodyColumn()) return false;
                }
            }

            (List<WordBodyRow> Rows, bool Complete) PlanBodyRows(IEnumerable<WordBodyRow> layout, TextParagraphPagination rules,
                float start, bool freshColumn, bool startsFragment, FloatingWordPage? planned, HashSet<Guid>? inheritedNotes)
            {
                var rows = new List<WordBodyRow>();
                HashSet<Guid>? notes = pageNotes is null ? null : inheritedNotes is null ? [] : [.. inheritedNotes];
                notes?.UnionWith(FloatingWordTableNotes(NewFloatingObjects(planned)));
                using var remaining = layout.GetEnumerator();
                while (remaining.MoveNext())
                {
                    token.ThrowIfCancellationRequested();
                    var row = remaining.Current;
                    bool tooTall = freshColumn && rows.Count == 0 && row.Start == start && pageNotes?.OnPage != true &&
                        row.Height > bottom - start;
                    if (notes is not null) notes.UnionWith(row.Notes);
                    if ((row.Top + row.Height <= BodyBottom() || tooTall) &&
                        (notes is null || ReserveBodyNotes(notes, Math.Max(row.End, planned?.TableBottom ?? 0), freshColumn, commit: false)))
                    {
                        rows.Add(row);
                        continue;
                    }

                    if (!freshColumn && startsFragment && rules.KeepTogether == true) rows.Clear();
                    if (rules.WidowControl != false && rows.Count > 0)
                    {
                        if (!freshColumn && rows.Count == 1) rows.Clear();
                        else if (!remaining.MoveNext())
                        {
                            if (rows.Count >= 3) rows.RemoveAt(rows.Count - 1);
                            else if (!freshColumn) rows.Clear();
                        }
                    }
                    return (rows, false);
                }
                return (rows, true);
            }

            bool ReserveBodyNotes(IEnumerable<Guid> references, float end, bool first, bool commit) =>
                pageNotes?.Reserve(references, Math.Max(end, occupiedEnd), top, bottom, pageWidth, first, commit) != false;

            bool KeepWithFollowing(int index, WordParagraphFlow first, WordFlowFragment fragment, bool firstFragment, float above)
            {
                bool hasTable = !sectionEnds.Contains(first.Paragraph.Id) && InlineTables(first.Paragraph.Id).Any();
                int end = index;
                while (end + 1 < document.Paragraphs.Length && !sectionEnds.Contains(document.Paragraphs[end].Id) &&
                    !InlineTables(document.Paragraphs[end].Id).Any())
                {
                    token.ThrowIfCancellationRequested();
                    var next = document.Paragraphs[end + 1];
                    var rules = TextStyleResolver.Pagination(next, paragraphLayout.Styles.ForParagraph(next));
                    string? firstText = next.Runs.FirstOrDefault(run => run.Text.Length > 0)?.Text;
                    if (rules.PageBreakBefore == true || firstText is { Length: > 0 } &&
                        firstText[0] is TextColumnLayout.Break or TextParagraphPagination.PageBreak)
                        break;
                    end++;
                    if (rules.KeepWithNext != true || next.Runs.Any(run => run.Text.IndexOfAny(WordFlowBreaks) >= 0)) break;
                }
                keepGroupEnd = end;
                if (end == index && !hasTable || position <= columnTop && columnTop == top)
                    return true;
                return FitsGroup() || NextBodyColumn();

                bool FitsGroup()
                {
                    var preview = floating;
                    var notes = new HashSet<Guid>();
                    var area = CurrentBodyArea();
                    float y = position;
                    float previousSpace = 0;
                    for (int slot = index; slot <= end; slot++)
                    {
                        var flow = slot == index ? first : PrepareWordParagraph(paragraphLayout, document.Paragraphs[slot]);
                        var part = slot == index ? fragment : flow.Fragments[0];
                        bool firstPart = slot != index || firstFragment;
                        if (earlyPlan?.MinimumSites.TryGetValue(flow.Paragraph.Id, out var floor) == true)
                        {
                            if (floor.IsOn(pageNumber, columnIndex)) y = Math.Max(y, floor.Top);
                            else if (floor.IsAfter(new(pageNumber, columnIndex, y))) return false;
                        }
                        y += slot == index ? above : Math.Max(previousSpace, flow.Above);
                        preview = PlanParagraphFloats(preview, flow, part, area, firstPart, y);
                        var (rows, complete, page, _) = PlanFragmentRows(new WordColumnCursor(part.Pieces), flow, area, preview,
                            y, firstPart, freshColumn: false, startsFragment: true, nextPicture: 0, inheritedNotes: notes);
                        preview = page;
                        var table = slot == end && !sectionEnds.Contains(flow.Paragraph.Id) && part.BreakAfter == WordFlowBreak.None &&
                            flow.Pagination.KeepWithNext == true ? InlineTables(flow.Paragraph.Id).FirstOrDefault() : null;
                        if (rows.Count == 0 || !complete && (slot < end || table is not null)) return false;
                        notes.UnionWith(rows.SelectMany(row => row.Notes));
                        y = rows[^1].End;
                        previousSpace = flow.Below;
                        if (table is not null)
                        {
                            notes.UnionWith(FloatingWordTableNotes(NewFloatingObjects(preview)));
                            return FitsTableStart(table, y + previousSpace, notes, preview);
                        }
                    }
                    return true;
                }
            }

            bool FitsTableStart(TextTable table, float y, HashSet<Guid> notes, FloatingWordPage? preview)
            {
                var grid = new TextTableGrid(table);
                var appearance = paragraphLayout.TableStyles.ForTable(table);
                var firstRowRules = TextParagraphPagination.ForTableRow(paragraphLayout.Styles, appearance, grid.Row(0).First());
                if (firstRowRules.PageBreakBefore == true) return true;
                var edges = WordTableEdges(paragraphLayout, table, grid, columns.Min(column => column.Width), bottom - top);
                int headers = RepeatableWordTableRows(table, grid);
                var group = MeasureGroup(0);
                y += 6;
                float limit = BodyBottom();
                (y, limit) = preview?.FindTableBand(left, edges[^1], y, limit) ?? (y, limit);
                float available = limit - y;
                bool keepHeaders = WholeWordTableHeaderFits(group, headers, bottom - top);
                int keepThrough = firstRowRules.KeepWithNext == true ? ResolveWordTablePagination(paragraphLayout, table, grid)[0].KeepThrough : 0;
                if (keepThrough > 0)
                {
                    int end = keepHeaders ? Math.Max(keepThrough, group.Rows.Length - 1) : keepThrough;
                    return MeasureWordRowRun(table.Id, group, 0, end, available, MeasureGroup, notes) is { } height &&
                        ReserveBodyNotes(notes, y + height, first: false, commit: false);
                }
                if (keepHeaders)
                {
                    if (group.Height > available + TableFitTolerance) return false;
                    notes.UnionWith(CompleteTableBand(table.Id, group).Rows.SelectMany(row => WordTableNotes(row.Cells)));
                    return ReserveBodyNotes(notes, y + group.Height, first: false, commit: false);
                }

                var row = group.Rows[0];
                var room = new WordTableRoom(available, bottom - top, pageNumber, columnIndex, AtStart: false, HeaderSpace: 0);
                var plan = PlanWordTableRow(row, null, row.Height, false, room, out _);
                if (plan is null) return false;
                notes.UnionWith(WordTableNotes(plan.Cells));
                return ReserveBodyNotes(notes, y + plan.Height, first: false, commit: false);

                WordTableGroup MeasureGroup(int first) =>
                    new(first, MeasureWordTableGroup(paragraphLayout, table, grid, edges, first, bottom - top, headers));
            }

            void DrawBodyLine(ParagraphLine line, float x, float available, float y, float ascent, Func<int, bool, int>? sourceOffset)
            {
                LocateLine(line, y, sourceOffset);
                float clipLeft = Math.Max(0, x + Math.Min(0, line.Indent));
                float clipRight = Math.Min((float)setup.Width, x + available - Math.Min(0, line.RightIndent));
                var clip = new FixedPageRect(clipLeft, columnTop, clipRight, BodyBottom());
                navigation?.AddLine(pageNumber, line, x, y, available, ascent, clip, sourceOffset: sourceOffset);
                if (textPage?.PageNumber == pageNumber) textPage.AddLine(line, x, y, available, ascent, clip, sourceOffset);
                if (nativeOutput is not null)
                    DrawNativeParagraphLine(line, x, y, available, ascent, clip);
                if (drawing?.IsDrawing != true) return;
                drawing.BeginClip(clipLeft, columnTop, clipRight, BodyBottom());
                drawing.DrawParagraphLine(line, x, y, available, ascent, sourceOffset);
                drawing.EndClip();
            }

            void DrawNativeParagraphLine(ParagraphLine line, float x, float y, float width, float ascent, FixedPageRect clip)
            {
                if (nativeOutput is null) return;
                if (line.ClipLineBox)
                    clip = clip with { Top = Math.Max(clip.Top, y + line.Before), Bottom = Math.Min(clip.Bottom, y + line.Before + line.LineHeight) };
                foreach (var bar in line.BarPositions)
                {
                    float position = x + line.FromStart(bar, width);
                    if (position >= clip.Left && position <= clip.Right)
                        nativeOutput.DrawTabBar(position, Math.Max(clip.Top, y + line.Before), Math.Min(clip.Bottom, y + line.Height - line.After));
                }
                if (line.Label is { } marker)
                {
                    foreach (var span in marker.Spans)
                        if (!nativeOutput.TryReserveText(span.Text)) return;
                    nativeOutput.DrawLine(marker, x + line.FromStart(line.MarkerX, width, marker.Width), y + ascent - marker.Ascent, marker.Width,
                        ParagraphAlignment.Left, clip.Left, clip.Top, clip.Width, clip.Bottom);
                    if (line.SeparateMarker && marker.Spans.LastOrDefault() is { Font: not null } style &&
                        nativeOutput.TryReserveText(" "))
                    {
                        // Keep the suffix in the exported text without adding to the list indentation.
                        var space = new GlyphPiece(" ", 0, style.Font, style.Color, false);
                        var separator = new TextLine([space], 0, marker.Ascent, marker.Height, 0, true);
                        nativeOutput.DrawLine(separator, x + line.FromStart(line.MarkerX + marker.Width, width), y + ascent - marker.Ascent, 1,
                            ParagraphAlignment.Left, clip.Left, clip.Top, clip.Width, clip.Bottom);
                    }
                }
                var body = line.PlaceBody(x, y, width, ascent);
                nativeOutput.DrawLine(line.Body, body.Left, body.Top, body.Width, line.Alignment,
                    clip.Left, clip.Top, clip.Width, clip.Bottom);
            }

            void DrawBodyLineNumber(TextParagraph paragraph, float baseline)
            {
                if (paragraph.SuppressLineNumbering || layouts[sectionIndex].LineNumbering is not { } settings) return;
                int line = nextLineNumber++;
                if (drawing?.IsDrawing != true || line % settings.CountBy != 0) return;
                var label = new TextPiece(line.ToString(CultureInfo.InvariantCulture), null, 8.5f, 0xff5a6861);
                var textLine = Lines([label], float.PositiveInfinity, label.Points).First();
                float edge = left - (float)(settings.Distance is > 0 ? settings.Distance.Value : 8);
                drawing.DrawTextLine(textLine, edge - textLine.Width, baseline - textLine.Ascent, textLine.Width, ParagraphAlignment.Left);
            }

            void LocateLine(ParagraphLine line, float y, Func<int, bool, int>? sourceOffset = null)
            {
                if (anchors is null) return;
                anchors.AddLine(line.ParagraphId, line.Body.SourceEnd, pageNumber, displayedNumber, y);
                foreach (var id in References(line))
                    anchors.AddPoint(new WordLayoutAnchor(id, 0, WordAnchorKind.NoteReference), pageNumber, displayedNumber, y);
                if (anchors.ObserveSource is not { } observe) return;

                bool hasText = false;
                foreach (var span in line.Body.Spans)
                {
                    if (span.SourceStart < 0 || span.SourceEnd <= span.SourceStart || span.NoteId.HasValue) continue;
                    int start = sourceOffset is null ? span.SourceStart : sourceOffset(span.SourceStart, true);
                    int end = sourceOffset is null ? span.SourceEnd : sourceOffset(span.SourceEnd, false);
                    if (start < 0 || end <= start) continue;
                    observe(line.ParagraphId, start, end, pageNumber);
                    hasText = true;
                }
                if (!hasText)
                {
                    int offset = Math.Max(0, line.Body.SourceEnd);
                    observe(line.ParagraphId, offset, offset, pageNumber);
                }
            }

            static IEnumerable<Guid> References(ParagraphLine line) => line.Body.Spans.Select(span => span.NoteId).OfType<Guid>();

            float BodyBottom() => bottom - (pageNotes?.Height ?? 0);

            void RecordBodyEnd()
            {
                bandEnd = Math.Max(bandEnd, position);
                occupiedEnd = Math.Max(occupiedEnd, position);
            }


            bool NextPage()
            {
                FinishPage();
                return OpenPage(false);
            }

            bool NextBodyColumn()
            {
                if (columnIndex + 1 == columns.Length) return NextPage();
                left += width + (float)columns[columnIndex].GapAfter;
                width = (float)columns[++columnIndex].Width;
                position = columnTop;
                return true;
            }

            void DrawColumnRules(float end)
            {
                if (drawing?.IsDrawing != true || columns.Length < 2 || !layouts[sectionIndex].Columns.Separator || end <= columnTop) return;
                float x = pageLeft;
                for (int index = 0; index < columns.Length - 1; index++)
                {
                    var column = columns[index];
                    x += (float)(column.Width + column.GapAfter / 2);
                    drawing.DrawColumnRule(x, columnTop, end);
                    x += (float)(column.GapAfter / 2);
                }
            }

            bool StartSection()
            {
                var previousNumbering = layouts[sectionIndex].LineNumbering;
                var next = layouts[sectionIndex + 1];
                bool samePage = next.ResolvePage(displayedNumber) == setup;
                bool sameColumns = samePage && layouts[sectionIndex].Columns.HasSameGeometry(next.Columns, setup);
                if (next.Start == TextSectionStart.Continuous && samePage && (sameColumns || Math.Max(position, bandEnd) + 18 <= BodyBottom()))
                {
                    if (!sameColumns)
                    {
                        DrawColumnRules(bandEnd);
                        position = columnTop = bandEnd = Math.Max(position, bandEnd);
                        columns = next.Columns.GetColumns(setup);
                        columnIndex = 0;
                        left = pageLeft;
                        width = (float)columns[0].Width;
                    }
                    sectionIndex++;
                    BeginSectionNumbering(previousNumbering);
                    ScheduleNextPageNumber(next.PageNumberStart);
                    return true;
                }
                if (next.Start == TextSectionStart.NextColumn && sameColumns && columnIndex + 1 < columns.Length)
                {
                    sectionIndex++;
                    BeginSectionNumbering(previousNumbering);
                    return NextBodyColumn();
                }

                if (!FinishAndDrain()) return false;
                int? restart = next.PageNumberStart;
                int? parity = next.Start switch
                {
                    TextSectionStart.OddPage => 1,
                    TextSectionStart.EvenPage => 0,
                    _ => alternatingPages ? restart % 2 : null
                };
                if (restart is { } number && parity is { } required && number % 2 != required)
                    restart = number + 1;
                if ((alternatingPages || restart is null) && parity == displayedNumber % 2)
                {
                    if (!OpenPage(false, showDecorations: false)) return false;
                    FinishPage(showBands: false);
                }

                sectionIndex++;
                BeginSectionNumbering(previousNumbering);
                return OpenPage(true, restart);
            }

            void ScheduleNextPageNumber(int? restart)
            {
                // The current page keeps its number when a section starts within it.
                if (restart is { } number)
                    nextDisplayedNumber = !alternatingPages || number % 2 == displayedNumber % 2 ? number + 1 : number;
            }

            void BeginSectionNumbering(TextLineNumbering? previous)
            {
                if (layouts[sectionIndex].LineNumbering is { } next && (previous is null || next.Restart == TextLineNumberRestart.Section))
                    nextLineNumber = next.Start;
            }

            bool OpenPage(bool first, int? restart = null, bool showDecorations = true, bool continuationOnly = false)
            {
                if (drawing?.LastPage == pageNumber || nativeOutput?.LastPage == pageNumber || textPage?.PageNumber == pageNumber) return false;
                if (++pageNumber > PageLimit) throw new InvalidDataException("当前一次输出最多支持 1,000 页。");
                pageBands = layouts[sectionIndex].HeaderFooter;
                displayedNumber = restart ?? nextDisplayedNumber ?? displayedNumber + 1;
                firstInSection = first;
                (setup, pageWidth, pageLeft, top, bottom, columns) = PageGeometry(showDecorations);
                nextDisplayedNumber = null;
                position = top;
                return BeginTextPage(showDecorations, continuationOnly);
            }

            (PageSetup Setup, float Width, float Left, float Top, float Bottom, ImmutableArray<TextColumn> Columns) PageGeometry(bool showBands = true)
            {
                var layout = layouts[sectionIndex];
                var page = layout.ResolvePage(displayedNumber);
                float bodyWidth = (float)(page.Width - page.Left - page.Right);
                float headerBottom = (float)page.Top, footerTop = (float)(page.Height - page.Bottom);
                headerLines = footerLines = default;
                if (showBands && pageBands is { } bands)
                {
                    headerLines = LayoutRunningBand(bands.ForPage(true, displayedNumber, firstInSection), paragraphLayout, bodyWidth, displayedNumber, total);
                    footerLines = LayoutRunningBand(bands.ForPage(false, displayedNumber, firstInSection), paragraphLayout, bodyWidth, displayedNumber, total);
                    float headerOverlap = headerLines.IsDefaultOrEmpty ? 0 :
                        Math.Max(0, (float)bands.HeaderDistance + headerLines.Sum(line => line.Height) - headerBottom);
                    float footerOverlap = footerLines.IsDefaultOrEmpty ? 0 :
                        Math.Max(0, footerTop - ((float)(page.Height - bands.FooterDistance) - footerLines.Sum(line => line.Height)));
                    float overlap = headerOverlap + footerOverlap;
                    if (overlap > 0)
                    {
                        float fraction = Math.Min(1, Math.Max(0, footerTop - headerBottom - 36) / overlap);
                        headerBottom += headerOverlap * fraction;
                        footerTop -= footerOverlap * fraction;
                    }
                }
                return (page, bodyWidth, (float)page.Left, headerBottom, footerTop, layout.Columns.GetColumns(page));
            }

            bool BeginTextPage(bool showDecorations = true, bool continuationOnly = false)
            {
                floating?.Clear();
                if (earlyPlan is not null && showDecorations) floating?.AddEarlyWraps(earlyPlan.Pages[pageNumber]);
                pageNotes?.Start(bottom - top, continuationOnly);
                columnIndex = 0;
                left = pageLeft;
                width = (float)columns[0].Width;
                columnTop = bandEnd = occupiedEnd = top;
                if (floating is not null && pagePictures.Contains(pageNumber))
                {
                    var area = CurrentBodyArea();
                    foreach (var placement in pagePictures[pageNumber])
                    {
                        token.ThrowIfCancellationRequested();
                        var picture = placement.Picture;
                        var source = new InlinePicture(picture, document.Assets.GetValueOrDefault(picture.AssetId), default);
                        PlaceWordPicture(floating, source, TextParagraphLayout.Empty, setup, area, top, bottom - top, new(left, top, 0));
                    }
                }
                if (layouts[sectionIndex].LineNumbering is { Restart: TextLineNumberRestart.Page } lineNumbers)
                    nextLineNumber = lineNumbers.Start;
                uint background = showDecorations
                    ? FixedPageColor.Parse(document.PageBackgroundColor, FixedPageColor.White) : FixedPageColor.White;
                if (textPage?.PageNumber == pageNumber) textPage.Begin(setup);
                nativeOutput?.BeginPage(pageNumber, setup.Width, setup.Height, background);
                drawing?.Begin(setup, background, floating is not null, showDecorations ? layouts[sectionIndex].Decorations : null,
                    pageBands, displayedNumber, firstInSection, document.Assets);
                if (continuingTables.Length == 0 || floating is null || !showDecorations) return true;
                var planned = floating.Copy();
                foreach (var table in continuingTables)
                    PlanFloatingTable(planned, table, top, continuation: true, first: true);
                continuingTables = [];
                return CommitFloatingPage(planned, [], top, first: true);
            }

            void FinishPage(bool showBands = true)
            {
                if (showBands)
                {
                    DrawColumnRules(Math.Min(BodyBottom(), bandEnd));
                    continuingTables = floating?.TableContinuations.ToArray() ?? [];
                }
                if (pageNotes is not null)
                {
                    if (drawing is not null) drawing.DrawFootnotes(pageNotes, anchors, pageLeft, bottom, pageWidth, pageNumber, displayedNumber);
                    else LocateFootnotes(pageNotes, anchors, pageLeft, bottom, pageWidth, pageNumber, displayedNumber);
                }
                if ((figureLocations is not null || textPage?.PageNumber == pageNumber) && floating is not null)
                    foreach (var item in floating.Objects)
                    {
                        if (item.Figure is not { } figure) continue;
                        figureLocations?.Add(figure);
                        if (figure.Figure.Root.Ink is not null && textPage?.PageNumber == pageNumber)
                            textPage.Ink.Add(figure);
                    }
                if (showBands && pageBands is { } content && (drawing?.IsDrawing == true || nativeOutput is { Failed: false }))
                {
                    PaintBand(content.ForPage(true, displayedNumber, firstInSection), headerLines, (float)content.HeaderDistance, top, header: true);
                    PaintBand(content.ForPage(false, displayedNumber, firstInSection), footerLines, bottom,
                        (float)(setup.Height - content.FooterDistance), header: false);
                }
                if (nativeOutput is { Failed: false } && floating is { Objects.Count: > 0 })
                    nativeOutput.DrawFloatingPictures(floating);
                drawing?.End(floating);
            }

            void PaintBand(RunningPageText? band, ImmutableArray<ParagraphLine> lines, float start, float end, bool header)
            {
                if (lines.IsDefault)
                {
                    DrawRunningText(drawing, nativeOutput, band, pageLeft, pageWidth, start, end, header, displayedNumber, total, document.PunctuationCompression);
                    return;
                }
                if (lines.IsEmpty || end <= start || nativeOutput is not null && !nativeOutput.TryReserveText(band!.Resolve(displayedNumber, total))) return;
                var clip = new FixedPageRect(pageLeft, start, pageLeft + pageWidth, end);
                float y = header ? start : Math.Max(start, end - lines.Sum(line => line.Height));
                drawing?.BeginClip(clip.Left, clip.Top, clip.Right, clip.Bottom);
                try
                {
                    foreach (var line in lines)
                    {
                        if (y >= end || nativeOutput?.Failed == true) break;
                        DrawNativeParagraphLine(line, pageLeft, y, pageWidth, line.Ascent, clip);
                        drawing?.DrawParagraphLine(line, pageLeft, y, pageWidth);
                        y += line.Height;
                    }
                }
                finally { drawing?.EndClip(); }
            }

            bool FinishAndDrain()
            {
                FinishPage();
                while (continuingTables.Length > 0 || pageNotes?.HasContinuation == true)
                {
                    if (!OpenPage(false, continuationOnly: continuingTables.Length == 0)) return false;
                    FinishPage();
                }
                return true;
            }

            bool RenderEndnotes()
            {
                bool started = false;
                foreach (var entry in noteEntries.Where(entry => entry.Note.Kind == TextNoteKind.Endnote))
                {
                    token.ThrowIfCancellationRequested();
                    if (!started)
                    {
                        if (!OpenPage(false)) return false;
                        var heading = Lines([new TextPiece("尾注", null, 14, NoteInk, Bold: true)], pageWidth, 14).First();
                        drawing?.DrawTextLine(heading, pageLeft, position, pageWidth, ParagraphAlignment.Left);
                        position += heading.Height + 8;
                        started = true;
                    }
                    bool first = true;
                    foreach (var line in NoteContent(entry, pageWidth, document.PunctuationCompression))
                    {
                        if (position + line.Height > bottom && position > top && !NextPage()) return false;
                        var note = new NoteLine(entry.Note.Id, line, first);
                        if (drawing is not null) drawing.DrawEndnote(anchors, note, pageLeft, position, pageWidth, pageNumber, displayedNumber);
                        else LocateEndnote(anchors, note, pageLeft, position, pageWidth, pageNumber, displayedNumber);
                        position += line.Height;
                        first = false;
                    }
                    position += 6;
                }
                if (started) FinishPage();
                return true;
            }

            bool RenderTable(TextTable table)
            {
                const float fitTolerance = TableFitTolerance;
                var grid = new TextTableGrid(table);
                var edges = WordTableEdges(paragraphLayout, table, grid, columns.Min(column => column.Width), bottom - top);
                int headerRows = RepeatableWordTableRows(table, grid);
                bool captureHeader = headerRows > 0;
                var pagination = ResolveWordTablePagination(paragraphLayout, table, grid);
                var measured = new Dictionary<int, WordTableGroup>();
                int keepThrough = -1;
                var header = new List<(float Height, WordTableCellSlice[] Cells)>();
                int headerPage = 0, headerColumn = 0;
                float headerHeight = 0, pendingHeader = 0;
                WordTableGroup? group = null;
                WordTableCellCursor[]? cursors = null;
                bool groupHasInternalBreak = false;
                bool leadingGap = position <= columnTop;
                position += 6;
                for (int rowIndex = 0; rowIndex < table.Rows.Length; rowIndex++)
                {
                    token.ThrowIfCancellationRequested();
                    if (group is null || rowIndex >= group.First + group.Rows.Length)
                    {
                        if (group is not null) measured.Remove(group.First);
                        group = MeasuredGroup(rowIndex);
                        groupHasInternalBreak = Array.FindIndex(pagination, group.First + 1, group.Rows.Length - 1, rule => rule.BreakBefore) >= 0;
                    }
                    var row = group.Rows[rowIndex - group.First];
                    int nextRow = rowIndex - group.First + 1;
                    float remaining = row.Height;
                    bool continued = false;
                    float tableLimit = BodyBottom();

                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!continued && pagination[rowIndex].BreakBefore &&
                            (columnIndex != 0 || columnTop > top + fitTolerance || !AtColumnStart()))
                        {
                            if (!MoveColumn(newPage: true)) return false;
                        }
                        float bodyLimit = BodyBottom();
                        var free = floating?.FindTableBand(left, edges[^1], position - pendingHeader, bodyLimit) ??
                            (Top: position - pendingHeader, Bottom: bodyLimit);
                        position = free.Top + pendingHeader;
                        tableLimit = free.Bottom;
                        float available = tableLimit - position;
                        bool firstInGroup = !continued && rowIndex == group.First && !groupHasInternalBreak;
                        bool keepHeader = firstInGroup && WholeWordTableHeaderFits(group, headerRows, bottom - top);
                        bool drawGroup = firstInGroup && (group.Rows.Length > 1 || keepHeader) &&
                            group.Height <= available + fitTolerance;
                        if (!continued)
                        {
                            int lastDrawn = drawGroup ? group.First + group.Rows.Length - 1 : rowIndex;
                            int tail = pagination[lastDrawn].KeepThrough;
                            int requested = tail > lastDrawn ? tail : pagination[rowIndex].KeepThrough;
                            if (requested > Math.Max(rowIndex, keepThrough))
                            {
                                if (!AtColumnStart() && !RowRunFits(group, rowIndex, requested, available))
                                {
                                    if (!MoveColumn()) return false;
                                    continue;
                                }
                                // An oversized run starts on a fresh column once, then may split normally.
                                keepThrough = requested;
                            }
                        }
                        if (firstInGroup)
                        {
                            if (drawGroup)
                            {
                                var band = CompleteTableBand(table.Id, group);
                                if (ReserveBodyNotes(band.Rows.SelectMany(bandRow => WordTableNotes(bandRow.Cells)),
                                    position + band.Height, AtColumnStart(), commit: true))
                                {
                                    if (!DrawWholeGroup(band, group.First)) return false;
                                    rowIndex += group.Rows.Length - 1;
                                    cursors = null;
                                    leadingGap = false;
                                    RecordBodyEnd();
                                    break;
                                }
                            }
                            if (keepHeader)
                            {
                                if (!AtColumnStart() || columnTop > top)
                                {
                                    if (!MoveColumn()) return false;
                                    continue;
                                }
                                if (DropOptionalSpace()) continue;
                            }
                        }
                        var plan = Plan(available);
                        bool noteConflict = false;
                        if (plan is not null && !ReserveRow(plan, out float maximumBodyEnd))
                        {
                            noteConflict = true;
                            var room = Room(available);
                            if (!continued && !room.AtStart && row.KeepTogether)
                            {
                                if (!MoveColumn()) return false;
                                continue;
                            }
                            // First reserve room for the matching note lines, then try a shorter fragment if references change.
                            do
                            {
                                float limit = maximumBodyEnd - position - fitTolerance;
                                float height = plan.Height;
                                float trial = limit >= 1 && limit < height - fitTolerance ? limit : height * .8f;
                                plan = Plan(trial);
                            } while (plan is not null && !ReserveRow(plan, out maximumBodyEnd));
                        }
                        if (plan is null)
                        {
                            if (DropOptionalSpace()) continue;
                            if (AtColumnStart() && columnTop == top && columnIndex == 0 && pageNotes?.OnPage != true)
                                throw new InvalidDataException(noteConflict ? "表格行及脚注无法在当前页同时排下。" : "单元格的一行内容超出当前页的可印高度。");
                            if (!MoveColumn()) return false;
                            continue;
                        }
                        if (!DrawPendingHeader(out var repeatedRows) ||
                            !DrawSlice(plan.Cells, left, position, plan.Height, repeated: false, repeatedHeaderRows: repeatedRows)) return false;
                        CaptureHeaderRow(rowIndex, plan.Height, plan.Cells, plan.Spills);
                        position += plan.Height;
                        leadingGap = false;
                        RecordBodyEnd();
                        if (!plan.Spills)
                        {
                            cursors = nextRow < group.Rows.Length ? ContinueWordTableCells(group.Rows[nextRow], plan.Cells) : null;
                            break;
                        }
                        cursors = plan.Cells.Select(slice => slice.Next).ToArray();
                        remaining = plan.Remaining;
                        continued = true;
                        if (!MoveColumn()) return false;
                    }

                    bool MoveColumn(bool newPage = false)
                    {
                        if (!newPage && tableLimit < BodyBottom())
                        {
                            position = tableLimit;
                            leadingGap = false;
                            pendingHeader = 0;
                            return true;
                        }
                        int previous = pageNumber;
                        if (!(newPage ? NextPage() : NextBodyColumn())) return false;
                        leadingGap = false;
                        pendingHeader = pageNumber != previous && rowIndex >= headerRows && header.Count == headerRows &&
                            headerHeight < BodyBottom() - position ? headerHeight : 0;
                        position += pendingHeader;
                        return true;
                    }

                    float OptionalSpace() => pendingHeader + (leadingGap ? 6 : 0);
                    bool AtColumnStart() => position <= columnTop + OptionalSpace() + fitTolerance && tableLimit >= BodyBottom();
                    WordTableRoom Room(float available) => new(available, bottom - top, pageNumber, columnIndex, AtColumnStart(), OptionalSpace());

                    WordTableRowPlan? Plan(float available) => PlanWordTableRow(row, cursors, remaining, continued, Room(available), out _);

                    bool ReserveRow(WordTableRowPlan plan, out float maximumBodyEnd)
                    {
                        maximumBodyEnd = bottom;
                        return pageNotes?.Reserve(WordTableNotes(plan.Cells), Math.Max(position + plan.Height, occupiedEnd),
                            top, bottom, pageWidth, AtColumnStart(), out maximumBodyEnd) != false;
                    }
                }
                position += 9;
                return true;

                WordTableGroup MeasuredGroup(int first)
                {
                    if (!measured.TryGetValue(first, out var result))
                    {
                        result = new(first, MeasureWordTableGroup(paragraphLayout, table, grid, edges, first, bottom - top, headerRows));
                        measured.Add(first, result);
                    }
                    return result;
                }

                bool RowRunFits(WordTableGroup current, int first, int last, float available)
                {
                    var notes = pageNotes is not null ? new HashSet<Guid>() : null;
                    return MeasureWordRowRun(table.Id, current, first, last, available, MeasuredGroup, notes) is { } height &&
                        (notes is null || ReserveBodyNotes(notes, position + height, first: false, commit: false));
                }

                void CaptureHeaderRow(int row, float height, WordTableCellSlice[] slices, bool spills)
                {
                    if (!captureHeader || row >= headerRows) return;
                    if (row == 0) (headerPage, headerColumn) = (pageNumber, columnIndex);
                    if (spills || headerPage != pageNumber || headerColumn != columnIndex)
                    {
                        captureHeader = false;
                        header.Clear();
                        headerHeight = 0;
                        return;
                    }
                    header.Add((height, slices));
                    headerHeight += height;
                }

                bool DrawWholeGroup(WordNestedBand band, int groupStart)
                {
                    if (!DrawPendingHeader(out var repeatedRows)) return false;
                    for (int index = 0; index < band.Rows.Length; index++)
                    {
                        var row = band.Rows[index];
                        if (!DrawSlice(row.Cells, left, position + row.Offset, row.Height, repeated: false,
                            repeatedHeaderRows: index == 0 ? repeatedRows : null)) return false;
                        CaptureHeaderRow(groupStart + index, row.Height, row.Cells, spills: false);
                    }
                    position += band.Height;
                    return true;
                }

                bool DropOptionalSpace()
                {
                    if (pendingHeader > 0)
                    {
                        position -= pendingHeader;
                        pendingHeader = 0;
                        return true;
                    }
                    if (!leadingGap) return false;
                    position -= 6;
                    leadingGap = false;
                    return true;
                }

                bool DrawPendingHeader(out int? repeatedRows)
                {
                    repeatedRows = null;
                    if (pendingHeader <= 0) return true;
                    float y = position - pendingHeader;
                    pendingHeader = 0;
                    repeatedRows = headerRows;
                    drawing?.BeginTableHeaderRepeat();
                    nativeOutput?.BeginTableHeaderRepeat();
                    try
                    {
                        foreach (var (height, cells) in header)
                        {
                            if (!DrawSlice(cells, left, y, height, repeated: true)) return false;
                            y += height;
                        }
                        return true;
                    }
                    finally
                    {
                        drawing?.EndTableHeaderRepeat();
                        nativeOutput?.EndTableHeaderRepeat();
                    }
                }

            }

            bool DrawSlice(WordTableCellSlice[] slices, float rowLeft, float y, float height, bool repeated,
                int? repeatedHeaderRows = null, FixedPageRect? containingClip = null)
            {
                bool locateText = textPage?.PageNumber == pageNumber;
                if (!locateText && anchors is null && drawing?.IsDrawing != true && nativeOutput is null) return true;
                foreach (var slice in slices)
                {
                    var cell = slice.Cell;
                    float x = rowLeft + cell.X;
                    float cellHeight = slice.Height ?? height;
                    var cellClip = FixedPageRect.Create(x, y, cell.Width, cellHeight);
                    var navigationClip = containingClip is { } parent ? Intersect(parent, cellClip) : cellClip;
                    var paint = nativeOutput is not null || drawing?.IsDrawing == true
                        ? WordTableCellPaint.Create(slice, x, y, cellHeight, repeatedHeaderRows) : default;
                    nativeOutput?.DrawTableCell(paint);
                    if (nativeOutput?.Failed == true) return false;
                    drawing?.BeginTableCell(paint);
                    try
                    {
                        float textY = y + slice.TextOffset;
                        float textX = x + cell.LeftPadding;
                        foreach (var item in slice.Items)
                        {
                            if (item.Band is { } band)
                            {
                                if (!DrawBand(band, textX, textY, repeated, navigationClip)) return false;
                            }
                            else if (item.Line is { } line)
                            {
                                if (!repeated) LocateLine(line, textY);
                                navigation?.AddLine(pageNumber, line, textX, textY, cell.TextWidth, line.Ascent, navigationClip, repeated);
                                if (locateText) textPage!.AddLine(line, textX, textY, cell.TextWidth, line.Ascent, navigationClip);
                                if (nativeOutput is not null)
                                {
                                    DrawNativeParagraphLine(line, textX, textY, cell.TextWidth, line.Ascent,
                                        cellClip);
                                    if (nativeOutput.Failed) return false;
                                }
                                drawing?.DrawParagraphLine(line, textX, textY, cell.TextWidth);
                            }
                            textY += item.Height;
                        }
                    }
                    finally { drawing?.EndClip(); }
                }
                return true;
            }

            bool DrawBand(WordNestedBand band, float x, float y, bool repeated, FixedPageRect clip)
            {
                int? repeatedRows = null;
                if (band.PageHeader is { } header)
                {
                    if (!DrawNestedHeader(header, x, y, repeated, clip)) return false;
                    y += header.Height;
                    repeatedRows = header.Rows.Length;
                }
                foreach (var row in band.Rows)
                {
                    if (!DrawSlice(row.Cells, x, y + row.Offset, row.Height, repeated, repeatedRows, clip)) return false;
                    repeatedRows = null;
                }
                return true;
            }

            bool DrawNestedHeader(WordNestedBand band, float x, float y, bool alreadyRepeated, FixedPageRect clip)
            {
                if (alreadyRepeated) return DrawBand(band, x, y, repeated: true, clip);
                drawing?.BeginTableHeaderRepeat();
                nativeOutput?.BeginTableHeaderRepeat();
                try { return DrawBand(band, x, y, repeated: true, clip); }
                finally
                {
                    drawing?.EndTableHeaderRepeat();
                    nativeOutput?.EndTableHeaderRepeat();
                }
            }
        }

        private sealed class WordParagraphContext(TextDocument document, ILookup<Guid, TextNoteEntry> notes, WordPrintMarkup? markup = null)
        {
            private readonly Dictionary<Guid, TextTableBorderGrid?> _borders = [];
            private readonly Dictionary<Guid, TextTableMargins> _margins = [];

            internal TextDocument Document { get; } = document;
            internal TextTableHierarchy Tables { get; } = new(document.Tables);
            internal TextStyleResolver Styles { get; } = new(document.Styles);
            internal TextTableStyleResolver TableStyles { get; } = new(document.TableStyles);

            internal TextTableBorderGrid? Borders(TextTable table, TextTableGrid grid, TextTableStyleResolver.TableAppearance style)
            {
                if (_borders.TryGetValue(table.Id, out var borders)) return borders;
                return _borders[table.Id] = TextTableBorderGrid.ForDrawing(table, grid, style);
            }

            internal TextTableMargins Margins(TextTable table, TextTableSlot slot, TextTableBorderGrid? borders)
            {
                if (borders is null) return ResolveWordCellMargins(table, slot, null);
                if (_margins.TryGetValue(slot.Cell.Id, out var margins)) return margins;
                return _margins[slot.Cell.Id] = ResolveWordCellMargins(table, slot, borders);
            }
            internal ImmutableDictionary<Guid, TextListMarker> Numbering { get; } = TextNumbering.Resolve(document);
            internal ILookup<Guid, TextNoteEntry> Notes { get; } = notes;
            internal WordPrintMarkup? Markup { get; } = markup;
        }

        private IEnumerable<ParagraphLine> LayoutWordParagraph(WordParagraphContext context, TextParagraph paragraph,
            float available, float size, bool bold, float pictureHeight, TextDocumentGrid? characterGrid = null,
            Func<float>? lineWidth = null, IEnumerable<TextPiece>? pieces = null, bool firstFragment = true, TextStyleProperties? tableStyle = null)
        {
            var style = context.Styles.ForParagraph(paragraph, tableStyle);
            size = (float?)style.PointSize ?? size;
            bold = style.Bold ?? bold;
            var marker = context.Numbering.GetValueOrDefault(paragraph.Id);
            var alignment = TextStyleResolver.Alignment(paragraph, style, marker);
            if (paragraph.Runs.Length == 1 && paragraph.Runs[0].Equation?.Display == true &&
                alignment == ParagraphAlignment.Left && !paragraph.ExplicitAlignment)
                alignment = ParagraphAlignment.Center;
            TextLine? label = null;
            bool separateMarker = false;
            var layout = TextStyleResolver.Layout(paragraph, style, marker);
            bool rtl = layout.RightToLeft == true;
            float subsequentIndent = (float)(layout.LeftIndent ?? 0);
            float firstIndent = subsequentIndent + (float)(layout.FirstLineIndent ?? 0);
            float right = (float)(layout.RightIndent ?? 0);
            float markerX = firstIndent;
            if (marker is not null)
            {
                if (firstFragment && (marker.Text.Length > 0 || marker.PictureBullet is not null))
                {
                    var piece = marker.PictureBullet is { } bullet && context.Document.Assets.TryGetValue(bullet.AssetId, out var raster)
                        ? new TextPiece("", null, size, FixedPageColor.Transparent, Picture: new(
                            new TextPicture(paragraph.Id, bullet.AssetId, bullet.Width, bullet.Height,
                                AlternateText: bullet.AlternateText ?? ""), raster))
                        : new TextPiece(marker.Text, marker.Font, size, 0xff2d3e36, bold);
                    label = Lines([piece], piece.Picture is null ? float.PositiveInfinity : Math.Max(1, available), size, pictureHeight).First();
                    separateMarker = marker.Suffix != TextListSuffix.None;
                    markerX -= marker.Alignment switch
                    {
                        TextListAlignment.Center => label.Width / 2, TextListAlignment.Right => label.Width, _ => 0
                    };
                    if (marker.Layout is null && paragraph.Layout is null && style.ParagraphLayout is null)
                        markerX = Math.Max(0, markerX);
                    float gap = marker.Suffix == TextListSuffix.None ? 0 : size * .32f;
                    float labelEnd = markerX + label.Width;
                    firstIndent = marker.Suffix == TextListSuffix.Tab
                        ? (float)layout.NumberTabAfter(labelEnd, context.Document.DefaultTabWidth, context.Document.IgnoreHangingIndentForNumberingTab)
                        : labelEnd + gap;
                }
                else
                    firstIndent = subsequentIndent;
            }
            float indent = firstFragment ? firstIndent : subsequentIndent;
            bool firstLine = firstFragment;
            var tabs = new WordTabLayout(layout.Tabs, (float)(context.Document.DefaultTabWidth ?? TextParagraphLayout.StandardTabWidth),
                WordDecimalSymbol(paragraph.Proofing?.Language ?? context.Document.Proofing?.DefaultLanguage), () => indent);
            var bars = layout.Tabs.Where(tab => tab.Alignment == TextTabAlignment.Bar).Select(tab => (float)tab.Position).ToImmutableArray();
            bool variableWidth = lineWidth is not null || firstFragment && firstIndent != subsequentIndent;
            foreach (var body in WordLines(pieces?.Where(piece => piece.Picture?.Model.Anchor is null) ??
                ParagraphPieces(paragraph, context.Document.Assets, size, bold, style, context.Styles,
                    notes: context.Notes[paragraph.Id], marks: context.Markup?.For(paragraph.Id)),
                Math.Max(1, available - indent - right), size, pictureHeight,
                variableWidth ? MeasureWidth : null, alignment: alignment,
                typography: paragraph.Typography, punctuationCompression: context.Document.PunctuationCompression,
                characterGrid: characterGrid, tabs: tabs, rightToLeft: layout.RightToLeft))
            {
                var lineAlignment = rtl && alignment == ParagraphAlignment.Justify && (body.EndsParagraph || body.JustificationSlots == 0)
                    ? ParagraphAlignment.Right : alignment;
                yield return new(body, lineAlignment, rtl ? right : indent, label, markerX, paragraph.Id, separateMarker,
                    rtl ? indent : right, layout.LineSpacing, Bars: bars, RightToLeft: rtl);
                label = null;
            }

            float MeasureWidth()
            {
                float full = lineWidth?.Invoke() ?? available;
                indent = firstLine ? firstIndent : subsequentIndent;
                firstLine = false;
                return Math.Max(1, full - indent - right);
            }
        }

        private void DrawRunningText(IWordCompatibilityDrawing? drawing, IWordPageOutput? nativeOutput, RunningPageText? band, float left, float width, float top,
            float bottom, bool atTop, int pageNumber, int pageCount, TextPunctuationCompression? compression)
        {
            if (band is null || bottom <= top || band.Template.Length == 0) return;
            string text = band.Resolve(pageNumber, pageCount);
            if (nativeOutput is not null && !nativeOutput.TryReserveText(text)) return;
            const float size = 11.5f;
            var piece = new TextPiece(text, null, size, 0xff34423b);
            var lines = WordLines([piece], width, size, alignment: band.Alignment, punctuationCompression: compression).ToArray();
            var y = atTop ? top : Math.Max(top, bottom - lines.Sum(line => line.Height));
            drawing?.BeginClip(left, top, left + width, top + (bottom - top));
            try
            {
                foreach (var line in lines)
                {
                    if (y >= bottom || nativeOutput?.Failed == true) break;
                    drawing?.DrawTextLine(line, left, y, width, band.Alignment);
                    nativeOutput?.DrawLine(line, left, y, width, band.Alignment, left, top, width, bottom);
                    y += line.Height;
                }
            }
            finally { drawing?.EndClip(); }
        }

        private ImmutableArray<ParagraphLine> LayoutRunningBand(RunningPageText? band, WordParagraphContext context,
            float width, int page, int pageCount)
        {
            if (band is not { HasFormattedParagraphs: true }) return default;
            if (band.Template.Length == 0) return [];
            var lines = ImmutableArray.CreateBuilder<ParagraphLine>();
            float previousAfter = 0;
            foreach (var paragraph in band.ParagraphsForEditing())
            {
                var content = new TextParagraph(Guid.Empty,
                    [.. paragraph.Parts.Select(part => new TextRun(RunningPageText.ResolvePart(part, page, pageCount), part.Format ?? new()))],
                    Alignment: paragraph.Alignment ?? ParagraphAlignment.Left)
                {
                    ExplicitAlignment = paragraph.Alignment is not null, StyleId = paragraph.StyleId, Layout = paragraph.Layout
                };
                var format = TextStyleResolver.Layout(content, context.Styles.ForParagraph(content));
                float before = Math.Max(previousAfter, (float)(format.SpaceBefore ?? 0));
                foreach (var line in LayoutWordParagraph(context, content, width, 11.5f, false, float.PositiveInfinity))
                {
                    lines.Add(line with { Before = before });
                    before = 0;
                }
                previousAfter = (float)(format.SpaceAfter ?? 0);
            }
            if (lines.Count > 0) lines[^1] = lines[^1] with { After = previousAfter };
            return lines.ToImmutable();
        }

        private void RenderWorkbook(PageTarget target, WorkbookDocument workbook)
        {
            var worksheetTarget = new WorksheetPageTarget((number, width, height) =>
                target.Begin(number, width, height, FixedPageColor.White) is { } canvas ? new FixedWorksheetPageDrawing(this, canvas) : null,
                target.End, target.LastPage);
            if (WorksheetPrint is { } print)
                RenderWorksheetPrint(worksheetTarget, workbook, print);
            else
                RenderWorkbook(worksheetTarget, workbook);
        }

        private CultureInfo? WorksheetLayoutCulture { get; set; }

        private void RenderWorkbook(WorksheetPageTarget target, WorkbookDocument workbook, WorksheetPrintOptions? options = null,
            int? plannedPageCount = null)
        {
            var sheetIds = options is { Scope: not WorksheetPrintScope.Workbook } ? options.SheetIds.ToHashSet() : null;
            var selection = options is { Scope: WorksheetPrintScope.Selection } ? options.Selection : [];
            bool fixedTime = options is not null || calculationTime.HasValue ||
                workbook.Sheets.Any(sheet => sheet.PrintSettings?.PageBands is not null);
            WorksheetInstant = calculationTime ?? DateTimeOffset.Now;
            var clock = fixedTime ? new FixedClock(WorksheetInstant) : TimeProvider.System;
            WorksheetLayoutCulture = options is null ? null : culture ?? CultureInfo.CurrentCulture;
            var calculator = WorksheetLayoutCulture is { } workbookCulture
                ? new WorkbookCalculation(workbook, clock, workbookCulture, token)
                : new WorkbookCalculation(workbook, clock);

            WorksheetPageTotal = plannedPageCount ?? 0;
            if (plannedPageCount is null && workbook.Sheets.Any(sheet =>
                (sheetIds is null || sheetIds.Contains(sheet.Id)) && sheet.PrintSettings?.PageBands?.RequiresPageTotal == true))
            {
                RenderWorkbookPages(new WorksheetPageTarget(static (_, _, _) => null, static () => { }), workbook, calculator,
                    sheetIds, selection);
                WorksheetPageTotal = _pageCount;
                _pageCount = 0;
            }
            RenderWorkbookPages(target, workbook, calculator, sheetIds, selection);
        }

        private void RenderWorkbookPages(WorksheetPageTarget target, WorkbookDocument workbook, WorkbookCalculation calculator,
            HashSet<Guid>? sheetIds = null, ImmutableArray<CellRange> selection = default)
        {
            const int rowsPerPage = 24, columnsPerPage = 8;
            const double pageWidth = 841.89, pageHeight = 595.28;
            const float width = (float)pageWidth, x = 35, y = 77, rowHeight = 19.25f, cellWidth = 91.5f;
            bool selectionOnly = !selection.IsDefaultOrEmpty;
            foreach (var sheet in workbook.Sheets)
            {
                if (!sheet.IsVisible || sheetIds is not null && !sheetIds.Contains(sheet.Id)) continue;
                token.ThrowIfCancellationRequested();
                target.Sheet?.Invoke(sheet);
                if (sheet.IsChartSheet)
                {
                    RenderChartSheet(target, sheet, calculator);
                    if (target.LastPage == _pageCount) return;
                    continue;
                }
                var visibility = calculator.GetRowVisibility(sheet.Id);
                if (!visibility.IsComplete) throw new InvalidDataException($"工作表「{sheet.Name}」的筛选超出计算预算。");
                var columns = calculator.GetColumnVisibility(sheet.Id);
                var settings = sheet.PrintSettings;
                if (selectionOnly)
                    settings = (settings ?? DefaultObjectPrint) with { PrintAreas = selection };
                if (!sheet.Charts.IsEmpty || !sheet.Drawings.IsEmpty || !WorksheetAdvancedCharts.Get(sheet).IsEmpty ||
                    sheet.EmbeddedObjects.Any(item => item.CanDisplay && item.PrintWithSheet) ||
                    !sheet.RowHeights.IsEmpty || sheet.DefaultRowHeight.HasValue ||
                    sheet.AutomaticRowHeights is { Count: > 0 } || !sheet.ColumnWidths.IsEmpty || !columns.Hidden.IsEmpty ||
                    sheet.Merges.Any(merge => merge.Range.Top != merge.Range.Bottom) ||
                    sheet.Cells.Values.Any(cell => cell.RichText is not null || WorksheetCellTextLayout.UsesLayout(cell.Style) ||
                        cell.Style?.PatternFill is not null || cell.Style?.Borders is { IsEmpty: false }))
                {
                    RenderAnchoredWorksheet(target, sheet, calculator, visibility, columns, settings ?? DefaultObjectPrint, selectionOnly);
                    if (target.LastPage == _pageCount) return;
                    continue;
                }
                if (settings is not null)
                {
                    RenderConfiguredWorksheet(target, sheet, calculator, visibility, settings, selectionOnly);
                    if (target.LastPage == _pageCount) return;
                    continue;
                }
                int visibleRows = visibility.CountBefore(CellAddress.RowCount);
                var visibleCells = sheet.Cells.Keys.Union(calculator.CalculatedDestinations(sheet.Id)).Union(WorkbookSparklines.Destinations(sheet))
                    .Where(address => visibility.IsVisible(address.Row)).ToArray();
                var tiles = visibleCells.Select(address => (Row: visibility.CountBefore(address.Row) / rowsPerPage,
                        Column: address.Column / columnsPerPage))
                    .Distinct().OrderBy(tile => tile.Row).ThenBy(tile => tile.Column).DefaultIfEmpty((0, 0));
                int visibleCellCount = visibleCells.Length;
                foreach (var (tileRow, tileColumn) in tiles)
                {
                    var baseRank = tileRow * rowsPerPage;
                    int rowCount = Math.Min(visibleRows - baseRank, rowsPerPage);
                    int firstRow = rowCount == 0 ? 0 : visibility.RowAt(baseRank);
                    int lastRow = rowCount == 0 ? 0 : visibility.RowAt(baseRank + rowCount - 1);
                    var baseColumn = tileColumn * columnsPerPage;
                    var tile = new CellRange(new(firstRow, baseColumn),
                        new(lastRow,
                            Math.Min(baseColumn + columnsPerPage, CellAddress.ColumnCount) - 1));
                    target.Region?.Invoke(new(tile, _pageCount + 1, WorksheetPageOrder.OverThenDown, [], []));
                    var drawing = BeginWorksheet(target, pageWidth, pageHeight);
                    if (drawing is null)
                        continue;
                    var ink = FixedPageColor.Rgb(28, 46, 38);
                    var muted = FixedPageColor.Rgb(83, 105, 94);
                    var line = FixedPageColor.Rgb(210, 222, 214);
                    var acrossValues = new List<(CellAddress Address, CellStyle? Style, FixedPageRect Bounds)>();
                    var overflow = new WorksheetPrintOverflow(sheet, calculator, Enumerable.Range(tile.Left, tile.Right - tile.Left + 1).ToArray(),
                        column => x + 34 + (column + 1) * cellWidth);
                    drawing.DrawSingle(sheet.Name, x, 26, width - 70, new TextPiece("", null, 19, ink, true));
                    var origin = new CellAddress(firstRow, baseColumn);
                    string originLabel = calculator.ReferenceStyle == WorkbookReferenceStyle.R1C1 ? WorkbookReferences.AbsoluteR1C1(origin) : origin.ToString();
                    string overview = originLabel + "    /    " + visibleCellCount.ToString("N0", WorksheetLayoutCulture);
                    drawing.DrawSingle(overview, x, 52, width - 70, new TextPiece("", null, 9, muted));
                    for (int row = -1; row < rowCount; row++)
                    {
                        int physicalRow = row < 0 ? 0 : visibility.RowAt(baseRank + row);
                        for (int column = -1; column < columnsPerPage; column++)
                        {
                            float left = column < 0 ? x : x + 34 + column * cellWidth;
                            float top = y + (row + 1) * rowHeight;
                            float cellSpan = column < 0 ? 34 : cellWidth;
                            var bounds = FixedPageRect.Create(left, top, cellSpan, rowHeight);
                            if (row == -1 || column == -1)
                            {
                                drawing.Fill(bounds, FixedPageColor.Rgb(232, 241, 234));
                                string label = row == -1 ? column < 0 ? "" : WorkbookReferences.FormatColumnLabel(baseColumn + column, calculator.ReferenceStyle)
                                    : (physicalRow + 1).ToString(CultureInfo.InvariantCulture);
                                drawing.DrawSingle(label, left + 4, top + 3, cellSpan - 8, new TextPiece("", null, 9, muted), ParagraphAlignment.Center);
                            }
                            else
                            {
                                var address = new CellAddress(physicalRow, baseColumn + column);
                                if (tile.Contains(address) && sheet.MergeAt(address) is null)
                                {
                                    var appearance = calculator.GetCellAppearance(sheet.Id, address);
                                    var style = appearance.Style;
                                    if (style?.Fill is { } fill)
                                        drawing.Fill(bounds, FixedPageColor.Parse(fill, FixedPageColor.White));
                                    DrawPrintedSparkline(drawing, calculator.CalculateSparkline(sheet.Id, address), bounds);
                                    if (sheet.Cells.ContainsKey(address) || calculator.IsCalculatedDestination(sheet.Id, address))
                                    {
                                        float inset = DrawWorksheetDecorations(drawing, bounds, appearance);
                                        if (appearance.ShowValue)
                                        {
                                            if (style?.HorizontalAlignment == CellHorizontalAlignment.CenterAcross &&
                                                sheet.CenteredAcrossRange(address) is { Count: > 1 } centered)
                                                acrossValues.Add((address, style, FixedPageRect.Create(left + inset, top,
                                                    (Math.Min(tile.Right, centered.Right) - address.Column + 1) * cellWidth - inset, rowHeight)));
                                            else
                                                DrawCell(address, style, new FixedPageRect(bounds.Left + inset, bounds.Top, bounds.Right, bounds.Bottom), column);
                                        }
                                    }
                                }
                            }
                            drawing.Stroke(bounds, line, .45f);
                        }
                    }
                    foreach (var merge in sheet.Merges)
                    {
                        var area = merge.Range;
                        if (!tile.Intersects(area)) continue;
                        int left = Math.Max(tile.Left, area.Left), right = Math.Min(tile.Right, area.Right);
                        int top = Math.Max(baseRank, visibility.CountBefore(area.Top));
                        int bottom = Math.Min(baseRank + rowCount, visibility.CountBefore(area.Bottom + 1));
                        if (bottom <= top) continue;
                        var bounds = FixedPageRect.Create(x + 34 + (left - baseColumn) * cellWidth, y + (top - baseRank + 1) * rowHeight,
                            (right - left + 1) * cellWidth, (bottom - top) * rowHeight);
                        var appearance = calculator.GetCellAppearance(sheet.Id, merge.Anchor);
                        var style = appearance.Style;
                        drawing.Fill(bounds, FixedPageColor.Parse(style?.Fill, FixedPageColor.White));
                        if (tile.Contains(merge.Anchor) && visibility.IsVisible(merge.Anchor.Row))
                            DrawPrintedSparkline(drawing, calculator.CalculateSparkline(sheet.Id, merge.Anchor), bounds);
                        if (tile.Contains(merge.Anchor) && visibility.IsVisible(merge.Anchor.Row) && sheet.Cells.ContainsKey(merge.Anchor))
                        {
                            float inset = DrawWorksheetDecorations(drawing, bounds, appearance);
                            if (appearance.ShowValue)
                                DrawCell(merge.Anchor, style, new FixedPageRect(bounds.Left + inset, bounds.Top, bounds.Right, bounds.Bottom));
                        }
                        drawing.Stroke(bounds, line, .45f);
                    }
                    foreach (var (address, style, bounds) in acrossValues)
                        DrawCell(address, style, bounds);
                    DrawWorksheetOverflow(drawing, overflow);
                    target.End();
                    if (target.LastPage == _pageCount)
                        return;

                    void DrawCell(CellAddress address, CellStyle? style, FixedPageRect bounds, int column = -1) =>
                        DrawWorksheetPrintValue(drawing, calculator, sheet, address, style, bounds, FixedPageColor.Parse(style?.Color, ink), overflow, column);
                }
            }
        }

        private void RenderDeck(PageTarget target, PresentationDocument deck)
        {
            var slides = deck.Slides.Where(slide => !slide.Hidden).ToList();
            if (slides.Count == 0)
                throw new InvalidOperationException("演示文稿没有可导出的可见幻灯片。");
            foreach (var slide in slides)
            {
                var canvas = Begin(target, deck.Width, deck.Height, Color(slide.Background, FixedPageColor.White));
                if (canvas is null)
                    continue;
                if (TrackPngFontEvidence) RecordPngSlideMetricEvidence(slide, FontUsage);
                if (presentationPages is null)
                    RenderSlide(canvas, deck, slide);
                else
                {
                    var drawing = presentationPages.Acquire(deck, slide, () => RecordSlide(deck, slide));
                    drawing.Drawing.Replay(canvas, token);
                    FontUsage?.Merge(drawing.Fonts, drawing.FontManifestComplete);
                }
                target.End();
                if (target.LastPage == _pageCount)
                    return;
            }
        }

        internal RecordedPresentationPage RecordSlide(PresentationDocument deck, Slide slide, bool includeImages = true)
        {
            var previous = FontUsage;
            var fonts = new FixedPageFontCollector();
            FontUsage = fonts;
            try
            {
                var canvas = new FixedPageRecording(token);
                RenderSlide(canvas, deck, slide, includeImages);
                canvas.VerifyState();
                return new(canvas, fonts.Snapshot(), fonts.IsComplete);
            }
            finally { FontUsage = previous; }
        }

        private void RenderSlide(FixedPageCanvas canvas, PresentationDocument deck, Slide slide, bool includeImages = true,
            VideoBuild? build = null)
        {
            foreach (var source in slide.DrawingObjects)
            {
                token.ThrowIfCancellationRequested();
                var item = FitSlideTextFrame(source);
                var bounds = FixedPageRect.Create((float)item.Bounds.X, (float)item.Bounds.Y, (float)item.Bounds.Width, (float)item.Bounds.Height);
                canvas.Save();
                if (Math.Abs(item.Rotation) > 0.001)
                    canvas.Rotate((float)item.Rotation, bounds.MidX, bounds.MidY);
                if (SlideObjectTree.ReflectArtwork(item))
                    canvas.Transform(System.Numerics.Matrix3x2.CreateScale(item.FlipHorizontal ? -1 : 1, item.FlipVertical ? -1 : 1,
                        new(bounds.MidX, bounds.MidY)));
                if (item.Kind == SlideObjectKind.Image)
                {
                    if (includeImages && item.PictureMask == SlidePictureMask.Ellipse) canvas.ClipEllipse(bounds);
                    else if (includeImages && item.HasPictureOutline)
                    {
                        canvas.ClipRect(bounds);
                        canvas.ClipOutline(SlidePictureGeometry.Outline(item, item.Bounds));
                    }
                    DrawSlideVisual(canvas, deck, item, bounds, includeImages);
                }
                else if (item.Kind == SlideObjectKind.Media && build?.Media is { } video)
                    canvas.DrawImage(video, bounds, 255);
                else if (item.Kind == SlideObjectKind.Media && item.AssetId is { } assetId)
                {
                    if (includeImages) DrawRaster(canvas, bounds, deck.Assets[assetId], item.Crop);
                }
                else if (item.Media is { } media)
                {
                    Fill(canvas, bounds, Color("#EDF4F0", FixedPageColor.White));
                    string label = media.Kind == SlideMediaKind.Audio ? "音频" : "视频";
                    canvas.ClipRect(bounds);
                    DrawSlideText(canvas, item with { Kind = SlideObjectKind.Text, Text = $"{label} · {media.Name}",
                        PointSize = Math.Clamp(item.Bounds.Height * .2, 9, 21), Bold = true, Color = "#214738", TextBox = null });
                }
                else if (item.Table is { } table)
                    DrawSlideTable(canvas, table, item.Bounds, includeImages);
                else if (item.Chart is { } chart)
                {
                    double width = Math.Max(180, item.Bounds.Width), height = Math.Max(180, item.Bounds.Height);
                    canvas.Translate(bounds.Left, bounds.Top);
                    canvas.Scale((float)(item.Bounds.Width / width), (float)(item.Bounds.Height / height));
                    using (build?.BeginChart(new(SlideAnimationPartKind.ChartBackground)))
                    {
                        SetPaint(FixedPageColor.White);
                        canvas.DrawRect(FixedPageRect.Create((float)width, (float)height), _paint);
                    }
                    chart.DrawBuild(new FixedChartDrawing(new FixedWorksheetPageDrawing(this, canvas), new ChartRect(0, 0, width, height), monochrome: false),
                        width, height, build is null ? null : build.BeginChart, CultureInfo.InvariantCulture);
                }
                else if (item.Kind == SlideObjectKind.Line)
                {
                    SetPaint(Color(item.Stroke ?? item.Color, FixedPageColor.Black), 1.25f);
                    canvas.DrawPath(GraphicsSlideReader.Line(item), _paint);
                }
                else
                {
                    using var background = build?.Begin(new(SlideAnimationPartKind.ShapeBackground));
                    bool feathered = false;
                    if (item.Effects?.Display is { } effects && SlideShapeEffects.SupportsSilhouette(item))
                    {
                        foreach (var layer in effects.Layers(item))
                        {
                            if (layer.Clip is { } clip) { canvas.Save(); canvas.ClipRect(Frame(clip)); }
                            SetPaint(layer.Color);
                            if (item.Kind == SlideObjectKind.Ellipse) canvas.DrawOval(Frame(layer.Bounds), _paint);
                            else canvas.DrawRect(Frame(layer.Bounds), _paint);
                            if (layer.Clip is not null) canvas.Restore();
                        }
                        feathered = effects.SoftEdge is not null;
                    }
                    if (!feathered && item.Fill is { } fill)
                        Shape(fill, null);
                    if (item.Stroke is { } stroke)
                        Shape(stroke, 1);
                }
                if (item.Kind is not (SlideObjectKind.Image or SlideObjectKind.Table or SlideObjectKind.Chart or SlideObjectKind.Media) &&
                    (item.Text.Length != 0 || item.RichText is not null))
                    DrawSlideText(canvas, item, includeImages: includeImages, build: build);
                canvas.Restore();

                static FixedPageRect Frame(LogicalBounds frame) => FixedPageRect.Create(
                    (float)frame.X, (float)frame.Y, (float)frame.Width, (float)frame.Height);

                void Shape(string color, float? width)
                {
                    SetPaint(Color(color, FixedPageColor.Black), width);
                    if (build?.Corner is { } radius)
                        canvas.DrawRoundRect(bounds, (float)(bounds.Width * radius / 2), (float)(bounds.Height * radius / 2), _paint);
                    else if (item.Kind == SlideObjectKind.Ellipse)
                        canvas.DrawOval(bounds, _paint);
                    else
                        canvas.DrawRect(bounds, _paint);
                }
            }
        }

        private static IEnumerable<TextPiece> SlideTextPieces(string text, TextPiece latin, string eastAsianFamily)
        {
            string? family = latin.Family;
            int start = 0;
            var graphemes = StringInfo.GetTextElementEnumerator(text);
            while (graphemes.MoveNext())
            {
                int offset = graphemes.ElementIndex;
                string? next = Rune.TryGetRuneAt(text, offset, out var rune) && SlideTextBox.UsesEastAsianFont(rune.Value)
                    ? eastAsianFamily : latin.Family;
                if (family != next)
                {
                    if (offset != start)
                        yield return latin with { Text = text[start..offset], Family = family };
                    family = next;
                    start = offset;
                }
            }
            if (text.Length != start)
                yield return latin with { Text = text[start..], Family = family };
        }

        private sealed class FixedClock(DateTimeOffset instant) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => instant.ToUniversalTime();
            public override TimeZoneInfo LocalTimeZone { get; } =
                TimeZoneInfo.CreateCustomTimeZone("Render time", instant.Offset, "Render time", "Render time");
        }

        private void DrawSlideTable(FixedPageCanvas canvas, SlideTable table, LogicalBounds bounds, bool includeImages)
        {
            var cells = table.Layout(bounds).ToArray();
            foreach (var cell in cells)
                if (cell.Cell.Fill is { } fill)
                {
                    SetPaint(Color(fill, FixedPageColor.White));
                    canvas.DrawRect(Rectangle(cell.Bounds), _paint);
                }
            foreach (var cell in cells)
            {
                var rect = Rectangle(cell.Bounds);
                if (cell.Cell.Borders is { } borders)
                {
                    Edge(borders.Left, rect.Left, rect.Top, rect.Left, rect.Bottom);
                    Edge(borders.Right, rect.Right, rect.Top, rect.Right, rect.Bottom);
                    Edge(borders.Top, rect.Left, rect.Top, rect.Right, rect.Top);
                    Edge(borders.Bottom, rect.Left, rect.Bottom, rect.Right, rect.Bottom);
                }
                var content = Rectangle(cell.TextBounds);
                if (cell.Cell.Text.Length == 0 || content.Width < 1 || content.Height < 1)
                    continue;
                canvas.Save();
                canvas.ClipRect(rect);
                if (cell.TextRotation != 0)
                    canvas.Rotate((float)cell.TextRotation, rect.MidX, rect.MidY);
                if (cell.Cell.RichText is not null)
                    DrawSlideText(canvas, cell.RichTextObject(), cell.Cell.Italic, showOverflow: false, includeImages: includeImages);
                else
                    DrawPlainCellText(cell.Cell, content);
                canvas.Restore();
            }

            void DrawPlainCellText(SlideTableCell cell, FixedPageRect content)
            {
                canvas.ClipRect(content);
                float points = (float)cell.PointSize;
                var lines = Lines([new TextPiece(cell.Text, cell.Font, points, FixedPageColor.Parse(cell.Color, FixedPageColor.Black),
                    cell.Bold, cell.Italic)], content.Width, points).ToArray();
                float free = Math.Max(0, content.Height - lines.Sum(line => line.Height));
                float top = content.Top + (cell.Anchor == SlideCellAnchor.Center ? free / 2 : cell.Anchor == SlideCellAnchor.Bottom ? free : 0);
                foreach (var line in lines)
                {
                    if (top >= content.Bottom) break;
                    DrawLine(canvas, line, content.Left, top, content.Width, cell.Alignment);
                    top += line.Height;
                }
            }

            static FixedPageRect Rectangle(LogicalBounds value) => FixedPageRect.Create((float)value.X, (float)value.Y, (float)value.Width, (float)value.Height);

            void Edge(SlideTableBorder? edge, float x1, float y1, float x2, float y2)
            {
                if (edge is null)
                    return;
                SetPaint(Color(edge.Color, FixedPageColor.Black), (float)edge.Width);
                canvas.DrawLine(x1, y1, x2, y2, _paint);
            }
        }

        private void DrawRaster(FixedPageCanvas canvas, FixedPageRect bounds, RasterAsset asset, ImageCrop? crop,
            bool monochrome = false, byte opacity = 255, PictureColorAdjustments colors = default)
        {
            var images = _decodedImages ??= [];
            var key = (asset.Id, monochrome, colors);
            if (!images.TryGetValue(key, out var image))
            {
                if (images.Count >= 8) images.Remove(images.First().Key);
                image = DecodeFixedPageRaster(asset, monochrome, token, colors);
                images.Add(key, image);
            }
            canvas.DrawCroppedImage(image, bounds, crop, opacity);
        }

        private IEnumerable<TextPiece> ParagraphPieces(TextParagraph paragraph, ImmutableDictionary<Guid, RasterAsset> assets,
            float defaultSize, bool bold, TextStyleProperties style, TextStyleResolver styles,
            bool measureFloating = false, IEnumerable<TextNoteEntry>? notes = null, WordParagraphMarks? marks = null)
        {
            var pieces = ParagraphContents(paragraph, assets, defaultSize, bold, style, styles, measureFloating, notes, marks);
            return paragraph.PhoneticGuides.IsEmpty ? pieces : AttachReadings(paragraph, pieces);
        }

        private IEnumerable<TextPiece> ParagraphContents(TextParagraph paragraph, ImmutableDictionary<Guid, RasterAsset> assets,
            float defaultSize, bool bold, TextStyleProperties style, TextStyleResolver styles,
            bool measureFloating, IEnumerable<TextNoteEntry>? notes, WordParagraphMarks? marks)
        {
            var baseline = style.Bold is null && bold ? style with { Bold = true } : style;
            var noteOffsets = notes?.ToLookup(item => item.Note.Offset);
            WordRevisionMark? active = null;
            if (!paragraph.Links.IsEmpty || !paragraph.PhoneticGuides.IsEmpty || noteOffsets?.Count > 0 || marks is not null)
            {
                int last = -1, end = 0;
                var cuts = noteOffsets?.Select(group => group.Key) ?? [];
                if (marks is not null) cuts = cuts.Concat(marks.Cuts);
                foreach (var segment in TextNavigation.Segments(paragraph, cuts))
                {
                    if (segment.Offset != last)
                    {
                        foreach (var part in BeforeText(segment.Offset)) yield return part;
                        last = segment.Offset;
                    }
                    if (Include(segment.Run))
                        foreach (var piece in Pieces(segment.Run, segment.Link, segment.Offset))
                            yield return active is not null && piece.Text.Length > 0 ? piece with { RevisionMark = active } : piece;
                    end = segment.Offset + segment.Run.Text.Length;
                }
                if (end != last)
                    foreach (var part in BeforeText(end)) yield return part;
                yield break;
            }
            int source = 0;
            foreach (var run in paragraph.Runs)
            {
                if (Include(run))
                    foreach (var piece in Pieces(run, null, source)) yield return piece;
                source += run.Text.Length;
            }

            bool Include(TextRun run) => measureFloating || run.Picture?.Anchor is null;

            IEnumerable<TextPiece> BeforeText(int at)
            {
                if (noteOffsets is not null)
                    foreach (var entry in noteOffsets[at])
                        yield return new TextPiece(entry.Label, null, Math.Max(6, defaultSize * .65f), NoteInk, SourceStart: at, NoteId: entry.Note.Id);

                if (marks is null) yield break;
                if (active is { Revision: var prior } && at >= prior.Start + prior.Length) active = null;
                foreach (var change in marks.At(at))
                {
                    yield return new TextPiece(change.Label, null, Math.Clamp(defaultSize * .7f, 7, 10), change.Ink,
                        Bold: true, AnnotationAt: at);
                    if (change.Revision.Length != 0)
                    {
                        active = change;
                        continue;
                    }
                    foreach (var run in change.Revision.PreviousRuns)
                    foreach (var piece in Pieces(run with { Text = RemovedText(run.Text) }, null, 0))
                        yield return piece with { SourceStart = -1, Color = change.Ink, RevisionMark = change, AnnotationAt = at };
                }
            }

            IEnumerable<TextPiece> Pieces(TextRun run, ParagraphLink? link, int offset)
            {
                var format = styles.EffectiveRun(run.Format, baseline, linked: link is not null);
                if (format.Hidden == true && !ShowHiddenWordText) yield break;
                float points = (float?)format.PointSize ?? defaultSize;
                float shift = format.Baseline switch
                {
                    TextBaseline.Superscript => -.34f * points,
                    TextBaseline.Subscript => .18f * points,
                    _ => 0
                };
                if (shift != 0) points *= .65f;
                var picture = run.Picture ?? run.ContentControl?.Picture;
                var image = picture is null ? null : new InlinePicture(picture, assets.GetValueOrDefault(picture.AssetId));
                foreach (var range in TextScriptFontLayout.Split(run.Text, format))
                    yield return new TextPiece(range.Text, range.Family, points,
                        FixedPageColor.Parse(format.Color, 0xff1b2823), format.Bold, format.Italic, format.Underline, image,
                        offset + range.Offset, SnapToGrid: format.SnapToGrid, Equation: run.Equation, ContentControl: run.ContentControl,
                        Link: link, Highlight: FixedPageColor.Parse(TextCharacterEffects.Color(format.Highlight), 0),
                        CharacterSpacing: (float?)format.CharacterSpacing ?? 0, BaselineShift: shift,
                        Emphasis: format.Emphasis ?? TextEmphasisMark.None);
            }
        }

        private void DrawSingle(FixedPageCanvas canvas, string text, float left, float top, float width, TextPiece style, ParagraphAlignment alignment = ParagraphAlignment.Left)
        {
            var first = Lines([style with { Text = text }], float.PositiveInfinity, style.Points).First();
            canvas.Save();
            canvas.ClipRect(FixedPageRect.Create(left, top, width, first.Height));
            DrawLine(canvas, first, left, top, width, alignment);
            canvas.Restore();
        }

        private static (float Left, float Baseline, float Expansion) LineOrigin(TextLine line, float x, float y, float width,
            ParagraphAlignment alignment)
        {
            float free = Math.Max(0, width - line.Width);
            float shift = alignment == ParagraphAlignment.Center ? free / 2 : alignment == ParagraphAlignment.Right ? free : 0;
            return (x + shift, y + line.Ascent, line.Expansion(alignment, free));
        }

        private void DrawLine(FixedPageCanvas canvas, TextLine line, float x, float y, float width, ParagraphAlignment alignment,
            Action<GlyphPiece>? beginSpan = null)
        {
            (x, float baseline, float expansion) = LineOrigin(line, x, y, width, alignment);
            foreach (var mark in WordHighlights(line, x, baseline, expansion)) Fill(canvas, mark.Bounds, mark.Color);
            foreach (var mark in WordEmphasis(line, x, baseline, expansion)) canvas.DrawPath(mark.Path, mark.Color, null);
            if (line.Spans.Any(span => span.Phonetic is not null))
            {
                canvas.BeginArtifact();
                try
                {
                    foreach (var (glyph, left, top) in WordReadings(line, x, baseline, expansion))
                        canvas.DrawText(glyph.Text, glyph.Font!, left, top, glyph.Color);
                }
                finally { canvas.EndArtifact(); }
            }
            if (line.Complex is { } complex)
            {
                DrawComplexLine(canvas, complex, x, baseline, expansion, beginSpan);
                return;
            }
            foreach (var span in line.Spans)
            {
                beginSpan?.Invoke(span);
                if (span.Picture is { } picture)
                {
                    DrawTextPicture(canvas, x, baseline - (float)picture.Frame.Height, picture);
                }
                else if (span.Equation is { } equation) DrawEquation(canvas, equation, x, baseline);
                else
                {
                    SetPaint(span.Color);
                    if (span.NoteId is { } note) DrawNoteReference(canvas, note, span, x, baseline);
                    else canvas.DrawText(span.Text, span.Font!, x + span.ReadingInset, baseline + span.BaselineShift, span.Color);
                    if (span.Underline)
                        canvas.DrawLine(x, baseline + span.BaselineShift + 1.5f, x + span.Width, baseline + span.BaselineShift + 1.5f, _paint);
                }
                DrawRevisionMark(canvas, span, x, baseline);
                x += span.Advance(expansion);
            }
        }

        private IEnumerable<TextLine> Lines(IEnumerable<TextPiece> input, float limit, float defaultPoints,
            float pictureHeight = float.PositiveInfinity, Func<float>? lineWidth = null, bool measureFloating = false,
            TextDocumentGrid? characterGrid = null, bool worksheetWrap = false)
        {
            var pieces = input as IReadOnlyList<TextPiece> ?? input.ToArray();
            if (UsesComplexLayout(pieces))
            {
                foreach (var shaped in ComplexLines(pieces, limit, defaultPoints, pictureHeight, lineWidth, measureFloating,
                    characterGrid: characterGrid)) yield return shaped;
                yield break;
            }
            var line = new List<GlyphPiece>();
            float width = 0;
            int breakIndex = 0, count = 0;
            if (lineWidth is not null) limit = lineWidth();
            foreach (var piece in pieces)
            {
                if (piece.Equation is not null || piece.ContentControl is { Picture: null })
                {
                    var original = EquationLayout(piece);
                    var equation = original.Fit(limit, pictureHeight);
                    if (line.Count > 0 && width + equation.Width > limit)
                    {
                        yield return BuildLine(line, defaultPoints, false);
                        line.Clear();
                        width = 0;
                        if (lineWidth is not null) limit = lineWidth();
                        equation = original.Fit(limit, pictureHeight);
                    }
                    line.Add(new GlyphPiece("", equation.Width, null, piece.Color, false,
                        SourceEnd: piece.SourceStart < 0 ? -1 : piece.SourceStart + 1, Equation: equation,
                        SourceStart: piece.SourceStart, Link: piece.Link));
                    width += equation.Width;
                    breakIndex = line.Count;
                    continue;
                }
                if (piece.Picture is { } picture)
                {
                    token.ThrowIfCancellationRequested();
                    var frame = measureFloating && picture.Model.Anchor is not null ? default : picture.Model.Layout(limit, pictureHeight);
                    if (line.Count > 0 && width + frame.Width > limit)
                    {
                        yield return BuildLine(line, defaultPoints, false);
                        line.Clear();
                        width = 0;
                        if (lineWidth is not null)
                        {
                            limit = lineWidth();
                            frame = picture.Model.Layout(limit, pictureHeight);
                        }
                    }
                    line.Add(new GlyphPiece("", (float)frame.Width, null, FixedPageColor.Transparent, false, picture with { Frame = frame },
                        SourceEnd: piece.ContentControl is not null && piece.SourceStart >= 0 ? piece.SourceStart + 1 : piece.SourceStart,
                        SourceStart: piece.SourceStart, Link: piece.Link));
                    width += (float)frame.Width;
                    breakIndex = line.Count;
                    continue;
                }
                foreach (var (value, sourceStart, sourceEnd) in SourceElements(piece))
                {
                    if ((++count & 4095) == 0)
                        token.ThrowIfCancellationRequested();
                    string element = value;
                    if (element == "\n")
                    {
                        yield return BuildLine(line, defaultPoints, true) with { SourceEnd = sourceEnd };
                        line.Clear();
                        width = 0;
                        breakIndex = 0;
                        if (lineWidth is not null) limit = lineWidth();
                        continue;
                    }
                    if (element == "\t")
                        element = "    ";
                    var font = Font(piece, element);
                    var next = ApplyCharacterGrid(new GlyphPiece(element, font.MeasureText(element), font, piece.Color, piece.Underline,
                        SourceEnd: sourceEnd, NoteId: piece.NoteId, SnapToGrid: piece.SnapToGrid, SourceStart: sourceStart, Link: piece.Link,
                        RevisionMark: piece.RevisionMark, PrintAnnotation: piece.AnnotationAt >= 0, WorksheetFormat: piece.WorksheetFormat,
                        Highlight: piece.Highlight, CharacterSpacing: piece.CharacterSpacing, BaselineShift: piece.BaselineShift, Emphasis: piece.Emphasis,
                        Phonetic: piece.Phonetic,
                        SourceDiscontinuity: piece.SourceDiscontinuity && sourceStart == piece.SourceStart), characterGrid);
                    next = ApplyCharacterSpacing(next, 1);
                    while (width + next.Advance(0) > limit && line.Count > 0)
                    {
                        int cutoff = breakIndex > 0 ? breakIndex : line.Count;
                        if (lineWidth is not null && width > limit)
                        {
                            float fitted = line[0].Advance(0);
                            for (cutoff = 1; cutoff < line.Count && fitted + line[cutoff].Advance(0) <= limit; cutoff++)
                                fitted += line[cutoff].Advance(0);
                        }
                        yield return BuildLine(line.Take(cutoff), defaultPoints, false);
                        line.RemoveRange(0, cutoff);
                        width = line.Sum(glyph => glyph.Advance(0));
                        breakIndex = 0;
                        if (lineWidth is null) break;
                        limit = lineWidth();
                    }
                    line.Add(next);
                    width += next.Advance(0);
                    if (char.IsWhiteSpace(element[0]) || IsEastAsian(element.EnumerateRunes().First().Value) ||
                        !worksheetWrap && element is "-" or "/")
                        breakIndex = line.Count;
                }
            }
            yield return BuildLine(line, defaultPoints, true);
        }

        private static bool IsEastAsian(int rune) => rune is >= 0x2E80 and <= 0xD7FF or >= 0xF900 and <= 0xFAFF or >= 0x20000 and <= 0x323AF;

        private static TextLine BuildLine(IEnumerable<GlyphPiece> glyphs, float defaultPoints, bool endsParagraph, bool wordTypography = false)
        {
            var spans = new List<GlyphPiece>();
            float width = 0, ascent = defaultPoints, descent = defaultPoints * .3f;
            int justificationSlots = 0;
            int sourceEnd = -1;
            var buffer = new StringBuilder();
            GlyphPiece? previous = null;
            int spanStart = -1;
            foreach (var source in glyphs)
            {
                sourceEnd = Math.Max(sourceEnd, source.SourceEnd);
                var glyph = !wordTypography && source.Text == " " ? source with { JustifyAfter = true } : source;
                if (glyph.JustifyAfter) justificationSlots++;
                if (glyph.Picture is { } picture)
                {
                    Flush();
                    spans.Add(glyph);
                    width += glyph.Advance(0);
                    ascent = Math.Max(ascent, (float)picture.Frame.Height);
                    previous = null;
                    continue;
                }
                if (glyph.Equation is { } equation)
                {
                    Flush();
                    spans.Add(glyph);
                    width += glyph.Advance(0);
                    ascent = Math.Max(ascent, equation.Above);
                    descent = Math.Max(descent, equation.Below);
                    previous = null;
                    continue;
                }
                if (previous is { } old && (old.Font != glyph.Font || old.Color != glyph.Color || old.Underline != glyph.Underline || old.NoteId != glyph.NoteId ||
                    !ReferenceEquals(old.Link, glyph.Link) || !ReferenceEquals(old.RevisionMark, glyph.RevisionMark) ||
                    old.PrintAnnotation != glyph.PrintAnnotation || old.WorksheetFormat != glyph.WorksheetFormat ||
                    old.Highlight != glyph.Highlight || old.BaselineShift != glyph.BaselineShift ||
                    old.Emphasis != TextEmphasisMark.None || glyph.Emphasis != TextEmphasisMark.None ||
                    old.Phonetic is not null || glyph.Phonetic is not null ||
                    glyph.SourceDiscontinuity || old.SourceEnd >= 0 && glyph.SourceStart >= 0 && old.SourceEnd != glyph.SourceStart ||
                    old.GapAfter != 0 || old.JustifyAfter || !wordTypography && glyph.Text == " "))
                    Flush();
                if (buffer.Length == 0) spanStart = glyph.SourceStart;
                previous = glyph;
                buffer.Append(glyph.Text);
            }
            Flush();
            return new TextLine(spans, width, ascent, ascent + descent + 1, justificationSlots, endsParagraph, SourceEnd: sourceEnd);

            void Flush()
            {
                if (previous is not { } span || buffer.Length == 0)
                    return;
                string text = buffer.ToString();
                var font = span.Font!;
                float measured = span.Phonetic is not null ? span.Width : font.MeasureText(text);
                spans.Add(span with { Text = text, Width = measured, SourceStart = spanStart });
                width += measured + span.GapAfter;
                IncludeTextMetrics(span, font, ref ascent, ref descent);
                buffer.Clear();
            }
        }

        private void SetPaint(uint color, float? width = null) => _paint = new(color, width);
        private static void Fill(FixedPageCanvas canvas, FixedPageRect rect, uint color) => canvas.DrawRect(rect, new(color));
        private static void Stroke(FixedPageCanvas canvas, FixedPageRect rect, uint color, float width) => canvas.DrawRect(rect, new(color, width));
        private static uint Color(string? value, uint fallback) => FixedPageColor.Parse(value, fallback);

        private record TextPiece(string Text, string? Family, float Points, uint Color, bool Bold = false, bool Italic = false, bool Underline = false,
            InlinePicture? Picture = null, int SourceStart = -1, Guid? NoteId = null, bool? SnapToGrid = null, TextEquation? Equation = null,
            TextContentControl? ContentControl = null, ParagraphLink? Link = null, WordRevisionMark? RevisionMark = null, int AnnotationAt = -1,
            CellStyle? WorksheetFormat = null, uint Highlight = 0, float CharacterSpacing = 0, float BaselineShift = 0,
            bool SourceDiscontinuity = false, TextEmphasisMark Emphasis = TextEmphasisMark.None, PhoneticLayout? Phonetic = null);
        private record GlyphPiece(string Text, float Width, PageTextFont? Font, uint Color, bool Underline, InlinePicture? Picture = null,
            float GapAfter = 0, bool JustifyAfter = false, int SourceEnd = -1, Guid? NoteId = null, bool? SnapToGrid = null,
            InlineEquation? Equation = null, TextTabLeader TabLeader = TextTabLeader.None, int SourceStart = -1, ParagraphLink? Link = null,
            WordRevisionMark? RevisionMark = null, bool PrintAnnotation = false, CellStyle? WorksheetFormat = null,
            uint Highlight = 0, float CharacterSpacing = 0, float BaselineShift = 0, bool SourceDiscontinuity = false,
            TextEmphasisMark Emphasis = TextEmphasisMark.None, PhoneticLayout? Phonetic = null, float ReadingInset = 0)
        {
            public float Advance(float expansion) => Width + GapAfter + (JustifyAfter ? expansion : 0);
        }
        private record InlinePicture(TextPicture Model, RasterAsset? Asset, TextPictureLayout Frame = default);
        private record TextLine(List<GlyphPiece> Spans, float Width, float Ascent, float Height, int JustificationSlots, bool EndsParagraph,
            ComplexLine? Complex = null, int SourceEnd = -1)
        {
            public float Expansion(ParagraphAlignment alignment, float free) =>
                alignment == ParagraphAlignment.Justify && !EndsParagraph && JustificationSlots > 0 ? free / JustificationSlots : 0;
        }
        private readonly record struct ParagraphLine(TextLine Body, ParagraphAlignment Alignment, float Indent, TextLine? Label,
            float MarkerX, Guid ParagraphId, bool SeparateMarker = false, float RightIndent = 0, TextLineSpacing? Leading = null,
            float Before = 0, float After = 0, ImmutableArray<float> Bars = default, bool RightToLeft = false)
        {
            private float NaturalAscent => Math.Max(Body.Ascent, Label?.Ascent ?? 0);
            private float NaturalHeight => Label is { } label
                ? NaturalAscent + Math.Max(Body.Height - Body.Ascent, label.Height - label.Ascent)
                : Body.Height;
            internal float LineHeight => Leading switch
            {
                { Rule: TextLineSpacingRule.Exact, Value: var points } => (float)points,
                { Rule: TextLineSpacingRule.AtLeast, Value: var points } => Math.Max(NaturalHeight, (float)points),
                { Rule: TextLineSpacingRule.Multiple, Value: var multiple } => NaturalHeight * (float)multiple,
                _ => NaturalHeight
            };
            internal bool ClipLineBox => Leading?.Rule == TextLineSpacingRule.Exact || LineHeight < NaturalHeight;
            internal float Ascent => Before + NaturalAscent * Math.Min(1, LineHeight / NaturalHeight) +
                Math.Max(0, (LineHeight - NaturalHeight) / 2);
            internal float Height => Before + LineHeight + After;
            internal ImmutableArray<float> BarPositions => Bars.IsDefault ? [] : Bars;
            internal float FromStart(float position, float width, float extent = 0) =>
                RightToLeft ? width - position - extent : position;
            internal (float Left, float Top, float Width) PlaceBody(float x, float y, float width, float ascent) =>
                (x + Indent, y + ascent - Body.Ascent, Math.Max(1, width - Indent - RightIndent));
        }
    }
}
