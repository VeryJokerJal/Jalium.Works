using System.Collections.Immutable;
using System.Globalization;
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

    internal static Task<PngPageReceipt> RenderPagePngAsync(DocumentSnapshot snapshot, Stream output,
        PngPageOptions options, PresentationPageCache? presentationPages, CancellationToken token)
        => Task.Run(async () =>
        {
            ArgumentNullException.ThrowIfNull(output);
            ArgumentNullException.ThrowIfNull(options);
            if (!output.CanWrite)
                throw new ArgumentException("输出流需要可写。", nameof(output));
            var culture = options.CultureName is { } name ? CultureInfo.GetCultureInfo(name) : null;
            PngPageWriter.ValidateOptions(options);
            if (snapshot.Document is PresentationDocument deck)
            {
                if (GraphicsSlidePng.Prepare(snapshot, deck, options, presentationPages, token) is { } graphics)
                {
                    await PngPageWriter.WriteAsync(output, graphics, token).ConfigureAwait(false);
                    return graphics.Receipt;
                }
                if (PrepareManagedPresentationPng(snapshot, deck, options, token, presentationPages) is { } presentation)
                {
                    await PngPageWriter.WriteManagedAsync(output, presentation.Receipt, presentation.DrawTile, token).ConfigureAwait(false);
                    return presentation.Receipt;
                }
            }
            if (snapshot.Document is TextDocument text &&
                PrepareManagedWordPng(snapshot, text, options, culture, token) is { } word)
            {
                await PngPageWriter.WriteManagedAsync(output, word.Receipt, word.DrawTile, token).ConfigureAwait(false);
                return word.Receipt;
            }
            if (snapshot.Document is WorkbookDocument workbook &&
                PrepareManagedWorksheetPng(snapshot, workbook, options, culture, token) is { } worksheet)
            {
                await PngPageWriter.WriteManagedAsync(output, worksheet.Receipt, worksheet.DrawTile, token).ConfigureAwait(false);
                return worksheet.Receipt;
            }
            return await RenderFixedPagePngAsync(snapshot, output, options, presentationPages, culture, token).ConfigureAwait(false);
        }, token);

    private static async Task<PngPageReceipt> RenderFixedPagePngAsync(DocumentSnapshot snapshot, Stream output, PngPageOptions options,
        PresentationPageCache? presentationPages, CultureInfo? culture, CancellationToken token)
    {
        using var renderer = new PageRenderer(snapshot, token, options.CalculationTime, presentationPages, culture)
            { WorksheetSource = options.WorksheetSource };
        return await renderer.WritePngPageAsync(output, options).ConfigureAwait(false);
    }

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
    private sealed record RecordedPngPage(FixedPageRecording Drawing, PngPageReceipt Receipt, uint Background, double Width, double Height);

    private sealed partial class PageRenderer(DocumentSnapshot snapshot, CancellationToken token,
        DateTimeOffset? calculationTime = null, PresentationPageCache? presentationPages = null,
        CultureInfo? culture = null) : IDisposable
    {
        private const int PageLimit = 1_000;
        private FixedPagePaint _paint;
        private Dictionary<(Guid Id, bool Monochrome), DecodedRaster>? _decodedImages;
        private int _pageCount;
        private CancellationToken Cancellation => token;
        internal PdfWordTagPlan? WordTags { private get; init; }

        internal PdfArtifact CreatePdf(string title, bool archival)
        {
            if (!archival && WordTags is null && FontAssets.IsDefaultOrEmpty && snapshot.Document is TextDocument text &&
                TryCreateNativeWordPdf(text, title) is { } positioned)
                return positioned;
            using var stream = new MemoryStream();
            var output = new NativePdfWriter(title, $"Document {snapshot.Document.Id:D}, revision {snapshot.Revision}");
            var fonts = new Dictionary<ManagedOpenTypeFace, NativePdfFont>();
            var images = new Dictionary<DecodedRaster, NativePdfImage>();
            if (snapshot.Document is WorkbookDocument && WorksheetSource is null && !string.IsNullOrEmpty(title))
                WorksheetSource = new WorksheetPrintSource(WorksheetPrintSource.FromPath(title).FileName);
            Render(new PageTarget((number, width, height, background) =>
            {
                var page = output.AddPage(width, height);
                page.FillRectangle(new(0, 0, width, height), FixedPageColor.Pdf(background));
                return new PdfPageCanvas(output, page, number, fonts, images, requireSubsets: !FontAssets.IsDefaultOrEmpty);
            }, static () => { }));
            if (!output.TryWrite(stream, 64 * 1024 * 1024, token, archival))
                throw new InvalidDataException("固定版式 PDF 超出字体程序或归档元数据的支持范围。");
            return new PdfArtifact(snapshot.Revision, _pageCount, stream.ToArray());
        }

        private RecordedPngPage RecordPngPage(PngPageOptions options)
        {
            if (presentationPages is not null && snapshot.Document is PresentationDocument deck)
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
            }, static () => { }, options.PageNumber));
            return page ?? throw new ArgumentOutOfRangeException(nameof(options), "指定的页面不存在。");
        }

        internal async Task<PngPageReceipt> WritePngPageAsync(Stream output, PngPageOptions options)
        {
            var page = RecordPngPage(options);
            using var raster = new ManagedPageRaster(page.Receipt, page.Width, page.Height, page.Background, token);
            page.Drawing.Replay(new RasterPageCanvas(raster), token);
            raster.VerifyState();
            await PngPageWriter.WriteManagedAsync(output, page.Receipt, raster.DrawTile, token).ConfigureAwait(false);
            return page.Receipt;
        }

        private static uint PageBackground(PngPageOptions options, uint document) => options.Background switch
        {
            PngBackground.White => FixedPageColor.White,
            PngBackground.Transparent => FixedPageColor.Transparent,
            _ => document
        };

        private void Render(PageTarget target)
        {
            switch (snapshot.Document)
            {
                case TextDocument text: RenderText(target, text); break;
                case WorkbookDocument workbook: RenderWorkbook(target, workbook); break;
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

        private void RenderText(PageTarget target, TextDocument document)
        {
            var layouts = document.GetSectionLayouts();
            var drawing = new FixedWordDrawing(this, target);
            LayoutText(drawing, document, layouts, CountPagesForRunningText(document, layouts));
        }

        private int LayoutText(IWordCompatibilityDrawing? drawing, TextDocument document, ImmutableArray<TextSectionLayout> layouts, int total,
            WordAnchorLocator? anchors = null, ICollection<WordFigurePlacement>? figureLocations = null, IWordPageOutput? nativeOutput = null)
        {
            int sectionIndex = 0;
            var setup = layouts[0].Page;
            float pageWidth = (float)(setup.Width - setup.Left - setup.Right);
            float pageLeft = (float)setup.Left, top = (float)setup.Top, bottom = (float)(setup.Height - setup.Bottom);
            var columns = layouts[0].Columns.GetColumns(setup);
            int columnIndex = 0;
            float width = (float)columns[0].Width, left = pageLeft;
            float columnTop = top, bandEnd = top, occupiedEnd = top;
            var floating = !document.Figures.IsEmpty || document.Paragraphs.Any(paragraph => paragraph.Runs.Any(run => run.Picture?.Anchor is not null))
                ? new FloatingWordPage() : null;
            var pageBands = layouts[0].HeaderFooter;
            int pageNumber = 1;
            int displayedNumber = layouts[0].PageNumberStart ?? 1;
            int nextLineNumber = layouts[0].LineNumbering?.Start ?? 1;
            bool firstInSection = true;
            var noteEntries = TextNotes.Resolve(document);
            var paragraphLayout = new WordParagraphContext(document, noteEntries.ToLookup(entry => entry.Note.ParagraphId));
            var paragraphNotes = paragraphLayout.Notes;
            var pageNotes = noteEntries.Any(entry => entry.Note.Kind == TextNoteKind.Footnote)
                ? new FootnotePages(this, document, noteEntries.ToDictionary(entry => entry.Note.Id)) : null;
            BeginTextPage();
            float position = top;
            var tables = document.Tables.ToLookup(table => table.AfterParagraphId);
            var figures = document.Figures.ToLookup(figure => figure.AnchorParagraphId);
            var styles = paragraphLayout.Styles;
            foreach (var table in tables[null])
                if (!RenderTable(table))
                    return pageNumber;
            foreach (var paragraph in document.Paragraphs)
            {
                token.ThrowIfCancellationRequested();
                (float Size, bool Bold, float Above, float Below) appearance = paragraph.Role switch
                {
                    ParagraphRole.Title => (29f, true, 0f, 15f),
                    ParagraphRole.Heading => (18f, true, 9f, 7f),
                    ParagraphRole.Subheading => (14f, true, 6f, 5f),
                    ParagraphRole.Caption => (10f, false, 2f, 6.5f),
                    _ => (11.5f, false, 0f, 6f)
                };
                var style = styles.ForParagraph(paragraph);
                appearance.Size = (float?)style.PointSize ?? appearance.Size;
                appearance.Bold = style.Bold ?? appearance.Bold;
                appearance.Above = (float?)style.SpaceBefore ?? appearance.Above;
                appearance.Below = (float?)style.SpaceAfter ?? appearance.Below;
                bool firstFragment = true;
                foreach (var fragment in WordColumnFragments(ParagraphPieces(paragraph, document.Assets, appearance.Size,
                    appearance.Bold, style, measureFloating: true, notes: paragraphNotes[paragraph.Id])))
                {
                    float above = firstFragment ? appearance.Above : 0;
                    if (!RenderFragment(paragraph, fragment, appearance.Size, appearance.Bold, above, firstFragment)) return pageNumber;
                    if (nativeOutput?.Failed == true) return pageNumber;
                    if (fragment.BreakAfter && !NextBodyColumn()) return pageNumber;
                    if (!fragment.Pieces.IsEmpty) firstFragment = false;
                }
                position += appearance.Below;
                if (sectionIndex < document.SectionBreaks.Length && document.SectionBreaks[sectionIndex].AfterParagraphId == paragraph.Id && !StartSection())
                    return pageNumber;
                foreach (var table in tables[paragraph.Id])
                    if (!RenderTable(table))
                        return pageNumber;
            }
            if (!FinishAndDrain()) return pageNumber;
            RenderEndnotes();
            return pageNumber;

            bool RenderFragment(TextParagraph paragraph, WordColumnFragment fragment, float size, bool bold, float above, bool firstFragment)
            {
                if (fragment.BreakAfter && fragment.Pieces.IsEmpty) return true;
                position += above;
                bool placeFigures = firstFragment && figures.Contains(paragraph.Id);
                if (floating is not null && (placeFigures || fragment.Pieces.Any(piece => piece.Picture?.Model.Anchor is not null)))
                {
                    if (position + size * 1.5f > BodyBottom() && position > columnTop + above && !NextBodyColumn()) return false;
                    PlaceWordPictures(floating, document, paragraph, setup, left, width, position, size, fragment.Pieces,
                        layouts[sectionIndex].DocumentGrid, columnTop);
                    if (placeFigures) PlaceWordFigures(floating, figures[paragraph.Id], setup, pageNumber, left, width, position);
                }
                if (floating is { HasWrap: true })
                    return RenderWrappedParagraph(floating, paragraph, size, bold, above, fragment, firstFragment);

                if (columns.Any(column => column.Width != columns[0].Width))
                    return RenderUnequalColumns(paragraph, fragment, size, bold, above, firstFragment);

                foreach (var line in LayoutParagraph(paragraph, width, size, bold, Math.Max(1, bottom - top - 32),
                    pieces: fragment.Pieces, firstFragment: firstFragment))
                {
                    if (!FitLine([line], paragraph, line.Height, line.Ascent, above, out var placement)) return false;
                    DrawBodyLineNumber(paragraph, placement.Top + line.Ascent);
                    DrawBodyLine(line, left, width, placement.Top);
                    position += placement.Advance;
                    RecordBodyEnd();
                }
                return true;
            }

            bool RenderUnequalColumns(TextParagraph paragraph, WordColumnFragment fragment, float size, bool bold, float above, bool firstFragment)
            {
                var cursor = new WordColumnCursor(fragment.Pieces.Where(piece => piece.Picture?.Model.Anchor is null));
                float pictureHeight = Math.Max(1, bottom - top - 32);
                while (true)
                {
                    bool reflow = false;
                    using var lines = LayoutParagraph(paragraph, width, size, bold, pictureHeight, pieces: cursor.Remaining(),
                        firstFragment: firstFragment).GetEnumerator();
                    while (lines.MoveNext())
                    {
                        var line = lines.Current;
                        float measured = width;
                        if (!FitLine([line], paragraph, line.Height, line.Ascent, above, out var placement, commitNotes: false)) return false;
                        if (width != measured)
                        {
                            // Keep the entire unconsumed line when the target column offers a different measure.
                            reflow = true;
                            break;
                        }
                        if (!Reserve(References(line), placement.Advance, position <= columnTop + above))
                            throw new InvalidDataException("无法保留正文的脚注位置。");
                        DrawBodyLineNumber(paragraph, placement.Top + line.Ascent);
                        DrawBodyLine(line with { Body = line.Body with { SourceEnd = cursor.SourceOffset(line.Body.SourceEnd) } }, left, width, placement.Top);
                        cursor.Advance(line.Body.SourceEnd);
                        firstFragment = false;
                        position += placement.Advance;
                        RecordBodyEnd();
                    }
                    if (!reflow) return true;
                }
            }

            IEnumerable<ParagraphLine> LayoutParagraph(TextParagraph paragraph, float available, float size, bool bold, float pictureHeight,
                Func<float>? lineWidth = null, IEnumerable<TextPiece>? pieces = null, bool firstFragment = true, bool gridEnabled = true) =>
                LayoutWordParagraph(paragraphLayout, paragraph, available, size, bold, pictureHeight,
                    gridEnabled ? layouts[sectionIndex].DocumentGrid : null, lineWidth, pieces, firstFragment);

            bool RenderWrappedParagraph(FloatingWordPage page, TextParagraph paragraph, float points, bool bold, float above,
                WordColumnFragment fragment, bool firstFragment)
            {
                float pictureHeight = Math.Max(1, bottom - top - 32);
                float largestFont = points;
                float tallestPicture = 0;
                foreach (var piece in fragment.Pieces)
                {
                    largestFont = Math.Max(largestFont, piece.Points);
                    if (piece.Picture?.Model is { Anchor: null } picture)
                        tallestPicture = Math.Max(tallestPicture, (float)picture.Layout(width, pictureHeight).Height);
                }
                float lineHeight = Math.Max(largestFont * 1.55f + 1, tallestPicture + largestFont * .55f + 1);
                var regions = new List<WordLineRegion>(2);
                var parts = new List<(ParagraphLine Line, WordLineRegion Region)>(2);
                var cursor = columns.Length > 1
                    ? new WordColumnCursor(fragment.Pieces.Where(piece => piece.Picture?.Model.Anchor is null)) : null;
                while (true)
                {
                    bool reflow = false;
                    foreach (var line in LayoutParagraph(paragraph, width, points, bold, pictureHeight, NextFragmentWidth,
                        cursor?.Remaining() ?? fragment.Pieces, firstFragment))
                    {
                        parts.Add((line, regions[parts.Count]));
                        if (parts.Count < regions.Count && !line.Body.EndsParagraph) continue;

                        float ascent = parts.Max(part => part.Line.Ascent);
                        float height = ascent + parts.Max(part => part.Line.Height - part.Line.Ascent);
                        var previousRegion = (pageNumber, columnIndex);
                        if (!FitLine(parts.Select(part => part.Line), paragraph, height, ascent, above, out var placement,
                            commitNotes: cursor is null)) return false;
                        if (cursor is not null)
                        {
                            if (previousRegion != (pageNumber, columnIndex))
                            {
                                reflow = true;
                                parts.Clear();
                                break;
                            }
                            if (!Reserve(parts.SelectMany(part => References(part.Line)), placement.Advance, position <= columnTop + above))
                                throw new InvalidDataException("无法保留正文的脚注位置。");
                        }
                        DrawBodyLineNumber(paragraph, placement.Top + ascent);
                        if (previousRegion != (pageNumber, columnIndex)) DrawBodyLine(JoinFragments(parts), left, width, placement.Top);
                        else
                            foreach (var (part, region) in parts)
                            {
                                var positioned = cursor is null ? part : part with { Body = part.Body with { SourceEnd = cursor.SourceOffset(part.Body.SourceEnd) } };
                                DrawBodyLine(positioned, region.Left, region.Width, placement.Top, ascent);
                            }
                        cursor?.Advance(parts.Max(part => part.Line.Body.SourceEnd));
                        firstFragment = false;
                        position += placement.Advance;
                        RecordBodyEnd();
                        parts.Clear();
                    }
                    if (!reflow) return true;
                }

                float NextFragmentWidth()
                {
                    if (parts.Count == 0) position = page.FindRegions(left, width, position, BodyBottom(), lineHeight, regions);
                    return regions[parts.Count].Width;
                }

                ParagraphLine JoinFragments(List<(ParagraphLine Line, WordLineRegion Region)> fragments)
                {
                    if (fragments.Count == 1) return fragments[0].Line;
                    var bodies = fragments.Select(fragment => fragment.Line.Body).ToArray();
                    if (bodies.All(body => body.Complex is not null))
                        return fragments[0].Line with { Body = JoinComplexLines(bodies, points) };
                    var glyphs = fragments.SelectMany(fragment => fragment.Line.Body.Spans);
                    return fragments[0].Line with { Body = BuildLine(glyphs, points, fragments[^1].Line.Body.EndsParagraph) };
                }
            }

            void DrawBodyLine(ParagraphLine line, float x, float available, float y, float? ascent = null)
            {
                LocateLine(line, y);
                if (nativeOutput is not null)
                    DrawNativeParagraphLine(line, x, y, available, ascent ?? line.Ascent, new(x, columnTop, x + available, BodyBottom()));
                if (drawing?.IsDrawing != true) return;
                drawing.BeginClip(x, columnTop, x + available, BodyBottom());
                drawing.DrawParagraphLine(line, x, y, available, ascent);
                drawing.EndClip();
            }

            void DrawNativeParagraphLine(ParagraphLine line, float x, float y, float width, float ascent, FixedPageRect clip)
            {
                if (nativeOutput is null) return;
                if (line.Label is { } marker)
                {
                    foreach (var span in marker.Spans)
                        if (!nativeOutput.TryReserveText(span.Text)) return;
                    nativeOutput.DrawLine(marker, x + line.MarkerX, y + ascent - marker.Ascent, marker.Width,
                        ParagraphAlignment.Left, clip.Left, clip.Top, clip.Width, clip.Bottom);
                    if (line.SeparateMarker && marker.Spans.LastOrDefault() is { Font: not null } style &&
                        nativeOutput.TryReserveText(" "))
                    {
                        // Keep the suffix in the exported text without adding to the list indentation.
                        var space = new GlyphPiece(" ", 0, style.Font, style.Color, false);
                        var separator = new TextLine([space], 0, marker.Ascent, marker.Height, 0, true);
                        nativeOutput.DrawLine(separator, x + line.MarkerX + marker.Width, y + ascent - marker.Ascent, 1,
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

            void LocateLine(ParagraphLine line, float y)
            {
                if (anchors is null) return;
                anchors.AddLine(line.ParagraphId, line.Body.SourceEnd, pageNumber, displayedNumber, y);
                foreach (var id in References(line))
                    anchors.AddPoint(new WordLayoutAnchor(id, 0, WordAnchorKind.NoteReference), pageNumber, displayedNumber, y);
            }

            static IEnumerable<Guid> References(ParagraphLine line) => line.Body.Spans.Select(span => span.NoteId).OfType<Guid>();

            float BodyBottom() => bottom - (pageNotes?.Height ?? 0);

            bool Reserve(IEnumerable<Guid> ids, float height, bool first, bool commit = true) =>
                pageNotes?.Reserve(ids, Math.Max(position + height, occupiedEnd), top, bottom, pageWidth, first, commit) != false;

            void RecordBodyEnd()
            {
                bandEnd = Math.Max(bandEnd, position);
                occupiedEnd = Math.Max(occupiedEnd, position);
            }

            bool FitLine(IEnumerable<ParagraphLine> lines, TextParagraph paragraph, float height, float ascent,
                float above, out WordLinePlacement placement, bool commitNotes = true)
            {
                var ids = pageNotes is null ? [] : lines.SelectMany(References).ToArray();
                while (true)
                {
                    placement = GetWordLinePlacement(layouts[sectionIndex].DocumentGrid, paragraph.Typography, columnTop, position, height, ascent);
                    bool first = position <= columnTop + above;
                    bool atFullColumnTop = first && columnTop == top;
                    float limit = BodyBottom();
                    if (atFullColumnTop && placement.Top > position && placement.Top + height > limit)
                        placement = new(position, height);
                    if ((atFullColumnTop || placement.Top + height <= limit) && Reserve(ids, placement.Advance, first, commitNotes)) return true;
                    if (atFullColumnTop && columnIndex == 0 && pageNotes?.OnPage != true)
                        throw new InvalidDataException("本页正文与对应脚注无法同时排下；请增大可印区域或缩短同一行的注释引用。");
                    if (!NextBodyColumn()) return false;
                }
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
                bool samePage = next.Page == setup && next.PageNumberStart is null;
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
                    return true;
                }
                if (next.Start == TextSectionStart.NextColumn && sameColumns && columnIndex + 1 < columns.Length)
                {
                    sectionIndex++;
                    BeginSectionNumbering(previousNumbering);
                    return NextBodyColumn();
                }

                if (!FinishAndDrain()) return false;
                bool needsBlank = next.Start == TextSectionStart.OddPage && pageNumber % 2 == 1 ||
                    next.Start == TextSectionStart.EvenPage && pageNumber % 2 == 0;
                if (needsBlank)
                {
                    if (!OpenPage(false, showDecorations: false)) return false;
                    FinishPage(showBands: false);
                }

                sectionIndex++;
                BeginSectionNumbering(previousNumbering);
                setup = next.Page;
                pageLeft = (float)setup.Left;
                top = (float)setup.Top;
                pageWidth = (float)(setup.Width - setup.Left - setup.Right);
                bottom = (float)(setup.Height - setup.Bottom);
                columns = next.Columns.GetColumns(setup);
                return OpenPage(true, next.PageNumberStart);
            }

            void BeginSectionNumbering(TextLineNumbering? previous)
            {
                if (layouts[sectionIndex].LineNumbering is { } next && (previous is null || next.Restart == TextLineNumberRestart.Section))
                    nextLineNumber = next.Start;
            }

            bool OpenPage(bool first, int? restart = null, bool showDecorations = true, bool continuationOnly = false)
            {
                if (drawing?.LastPage == pageNumber || nativeOutput?.LastPage == pageNumber) return false;
                if (++pageNumber > PageLimit) throw new InvalidDataException("当前一次输出最多支持 1,000 页。");
                pageBands = layouts[sectionIndex].HeaderFooter;
                displayedNumber = restart ?? displayedNumber + 1;
                firstInSection = first;
                BeginTextPage(showDecorations, continuationOnly);
                position = top;
                return true;
            }

            void BeginTextPage(bool showDecorations = true, bool continuationOnly = false)
            {
                floating?.Clear();
                pageNotes?.Start(bottom - top, continuationOnly);
                columnIndex = 0;
                left = pageLeft;
                width = (float)columns[0].Width;
                columnTop = bandEnd = occupiedEnd = top;
                if (layouts[sectionIndex].LineNumbering is { Restart: TextLineNumberRestart.Page } lineNumbers)
                    nextLineNumber = lineNumbers.Start;
                uint background = showDecorations
                    ? FixedPageColor.Parse(document.PageBackgroundColor, FixedPageColor.White) : FixedPageColor.White;
                nativeOutput?.BeginPage(pageNumber, setup.Width, setup.Height, background);
                drawing?.Begin(setup, background, floating is not null, showDecorations ? layouts[sectionIndex].Decorations : null,
                    pageBands, displayedNumber, firstInSection, document.Assets);
            }

            void FinishPage(bool showBands = true)
            {
                if (showBands) DrawColumnRules(Math.Min(BodyBottom(), bandEnd));
                if (pageNotes is not null)
                {
                    if (drawing is not null) drawing.DrawFootnotes(pageNotes, anchors, pageLeft, bottom, pageWidth, pageNumber, displayedNumber);
                    else LocateFootnotes(pageNotes, anchors, pageLeft, bottom, pageWidth, pageNumber, displayedNumber);
                }
                if (figureLocations is not null && floating is not null)
                    foreach (var item in floating.Objects)
                        if (item.Figure is { } figure) figureLocations.Add(figure);
                if (showBands && pageBands is { } content && (drawing?.IsDrawing == true || nativeOutput is { Failed: false }))
                {
                    DrawRunningText(drawing, nativeOutput, content.ForPage(true, displayedNumber, firstInSection), pageLeft, pageWidth,
                        (float)content.HeaderDistance, top, true, displayedNumber, total, document.PunctuationCompression);
                    DrawRunningText(drawing, nativeOutput, content.ForPage(false, displayedNumber, firstInSection), pageLeft, pageWidth, bottom,
                        (float)(setup.Height - content.FooterDistance), false, displayedNumber, total, document.PunctuationCompression);
                }
                if (nativeOutput is { Failed: false } && floating is { Objects.Count: > 0 })
                    nativeOutput.DrawFloatingPictures(floating);
                drawing?.End(floating);
            }

            bool FinishAndDrain()
            {
                FinishPage();
                while (pageNotes?.HasContinuation == true)
                {
                    if (!OpenPage(false, continuationOnly: true)) return false;
                    FinishPage();
                }
                return true;
            }

            void RenderEndnotes()
            {
                bool started = false;
                foreach (var entry in noteEntries.Where(entry => entry.Note.Kind == TextNoteKind.Endnote))
                {
                    token.ThrowIfCancellationRequested();
                    if (!started)
                    {
                        if (!OpenPage(false)) return;
                        var heading = Lines([new TextPiece("尾注", null, 14, NoteInk, Bold: true)], pageWidth, 14).First();
                        drawing?.DrawTextLine(heading, pageLeft, position, pageWidth, ParagraphAlignment.Left);
                        position += heading.Height + 8;
                        started = true;
                    }
                    bool first = true;
                    foreach (var line in NoteContent(entry, pageWidth, document.PunctuationCompression))
                    {
                        if (position + line.Height > bottom && position > top && !NextPage()) return;
                        var note = new NoteLine(entry.Note.Id, line, first);
                        if (drawing is not null) drawing.DrawEndnote(anchors, note, pageLeft, position, pageWidth, pageNumber, displayedNumber);
                        else LocateEndnote(anchors, note, pageLeft, position, pageWidth, pageNumber, displayedNumber);
                        position += line.Height;
                        first = false;
                    }
                    position += 6;
                }
                if (started) FinishPage();
            }

            bool RenderTable(TextTable table)
            {
                const float fitTolerance = .01f;
                var grid = new TextTableGrid(table);
                double tableWidth = columns.Min(column => column.Width);
                var columnWidths = ResolveWordTableColumns(paragraphLayout, table, grid, tableWidth, bottom - top);
                var edges = new float[table.ColumnWidths.Length + 1];
                for (int column = 0; column < table.ColumnWidths.Length; column++)
                    edges[column + 1] = edges[column] + (float)columnWidths[column];
                int headerRows = table.RepeatingHeaderRowCount;
                bool captureHeader = headerRows > 0 && headerRows < table.Rows.Length &&
                    !table.VerticalMerges.Any(range => range.Top < headerRows && range.Bottom >= headerRows);
                var header = new List<(float Height, WordTableCellSlice[] Cells)>();
                int headerPage = 0, headerColumn = 0;
                float headerHeight = 0, pendingHeader = 0;
                int groupStart = 0;
                WordTableRowFlow[] group = [];
                bool leadingGap = position <= columnTop;
                position += 6;
                for (int rowIndex = 0; rowIndex < table.Rows.Length; rowIndex++)
                {
                    token.ThrowIfCancellationRequested();
                    if (rowIndex >= groupStart + group.Length)
                    {
                        groupStart = rowIndex;
                        group = MeasureRows(rowIndex);
                    }
                    var row = group[rowIndex - groupStart];
                    var parts = row.Cells;
                    var slices = new WordTableCellSlice[parts.Length];
                    float remaining = row.Height;
                    bool? keep = table.Rows[rowIndex].KeepTogether;
                    float wholeRow = Math.Max(remaining, parts.Where(cell => cell.Range.Bottom == rowIndex)
                        .Select(cell => cell.RemainingHeight + cell.LeadingSpace + cell.TopPadding + cell.BottomPadding).DefaultIfEmpty().Max());
                    if (!AtColumnStart() && wholeRow > BodyBottom() - position + fitTolerance &&
                        (keep == true || keep is null && wholeRow <= bottom - top))
                    {
                        if (!MoveColumn(keep == true && wholeRow <= bottom - top ? wholeRow : MinimumStart())) return false;
                    }
                    if (rowIndex == groupStart && group.Length > 1)
                    {
                        float groupHeight = group.Sum(part => part.Height);
                        if (position + groupHeight <= BodyBottom() + fitTolerance && (pageNotes is null ||
                            Reserve(group.SelectMany(part => part.Cells).Distinct().SelectMany(cell => cell.Lines).SelectMany(References),
                                groupHeight, AtColumnStart())))
                        {
                            if (!DrawWholeGroup()) return false;
                            rowIndex += group.Length - 1;
                            leadingGap = false;
                            RecordBodyEnd();
                            continue;
                        }
                    }

                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        float available = BodyBottom() - position;
                        var (height, spills, progresses) = Plan(available);
                        if (!progresses)
                        {
                            if (DropPendingHeader()) continue;
                            if (leadingGap)
                            {
                                position -= 6;
                                leadingGap = false;
                                continue;
                            }
                            if (AtColumnStart() && columnTop == top && columnIndex == 0 && pageNotes?.OnPage != true)
                                throw new InvalidDataException("单元格的一行内容超出当前页的可印高度。");
                            if (!MoveColumn(MinimumStart())) return false;
                            continue;
                        }
                        if (pageNotes is not null && !Reserve(TableReferences(), height, AtColumnStart()))
                        {
                            if (!AtColumnStart() && keep != false)
                            {
                                if (!MoveColumn(keep == true && wholeRow <= bottom - top ? wholeRow : MinimumStart())) return false;
                                continue;
                            }
                            // Reduce the physical slice until the first line of every note fits on its reference page.
                            float trial = height;
                            do
                            {
                                trial *= .8f;
                                (height, spills, progresses) = Plan(trial);
                            } while (progresses && !Reserve(TableReferences(), height, AtColumnStart()));
                            if (!progresses)
                            {
                                if (DropPendingHeader()) continue;
                                if (AtColumnStart() && columnTop == top && columnIndex == 0 && !pageNotes.OnPage)
                                    throw new InvalidDataException("表格行及脚注无法在当前页同时排下。");
                                if (!MoveColumn(MinimumStart())) return false;
                                continue;
                            }
                        }
                        if (!DrawPendingHeader() || !DrawSlice(slices, position, height, repeated: false)) return false;
                        CaptureHeaderRow(rowIndex, height, slices, spills);
                        foreach (var slice in slices)
                            slice.Cell.Advance(slice.End, slice.LeadingSpace, pageNumber, columnIndex);
                        position += height;
                        leadingGap = false;
                        RecordBodyEnd();
                        if (!spills) break;
                        remaining = Math.Max(0, remaining - height);
                        if (!MoveColumn(MinimumStart())) return false;
                    }

                    bool AtColumnStart() => position <= columnTop + pendingHeader + (leadingGap ? 6 : 0) + fitTolerance;

                    bool MoveColumn(float minimumBody)
                    {
                        int previous = pageNumber;
                        if (!NextBodyColumn()) return false;
                        leadingGap = false;
                        pendingHeader = pageNumber != previous && rowIndex >= headerRows && header.Count == headerRows &&
                            headerHeight + minimumBody <= BodyBottom() - position + fitTolerance ? headerHeight : 0;
                        position += pendingHeader;
                        return true;
                    }

                    float MinimumStart() => Math.Max(Math.Min(remaining, 18), parts.Where(cell =>
                        cell.Range.Bottom == rowIndex && cell.Offset < cell.Lines.Length).Select(cell =>
                        cell.TopPadding + cell.BottomPadding + cell.Lines[cell.Offset].Height).DefaultIfEmpty().Max());

                    IEnumerable<Guid> TableReferences() => slices.SelectMany(slice =>
                        slice.Cell.Lines.Skip(slice.Start).Take(slice.End - slice.Start).SelectMany(References));

                    (float Height, bool Spills, bool Progresses) Plan(float available)
                    {
                        if (available < 1) return default;
                        float nominal = Math.Min(available, remaining);
                        float height = nominal;
                        bool spills = nominal + fitTolerance < remaining, progress = false, waitingForLine = false;
                        for (int i = 0; i < parts.Length; i++)
                        {
                            var cell = parts[i];
                            bool topEdge = cell.Page != pageNumber || cell.Column != columnIndex;
                            bool last = cell.Range.Bottom == rowIndex;
                            float topPad = topEdge ? cell.TopPadding : 0;
                            float bottomPad = last ? cell.BottomPadding : 0;
                            float capacity = Math.Max(0, (last ? available : nominal) - topPad - bottomPad);
                            float gap = Math.Min(cell.LeadingSpace, capacity);
                            float used = gap;
                            int end = cell.Offset;
                            while (end < cell.Lines.Length && used + cell.Lines[end].Height <= capacity + fitTolerance)
                                used += cell.Lines[end++].Height;
                            waitingForLine |= last && end < cell.Lines.Length;
                            progress |= end > cell.Offset || gap > fitTolerance;
                            height = Math.Max(height, topPad + used + bottomPad);
                            slices[i] = new(cell, cell.Offset, end, topPad + gap, gap, topEdge, last);
                        }
                        spills |= waitingForLine;
                        if (spills)
                            for (int i = 0; i < slices.Length; i++) slices[i] = slices[i] with { BottomEdge = true };
                        return (Math.Min(available, height), spills, progress || !waitingForLine && nominal > fitTolerance);
                    }
                }
                position += 9;
                return true;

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
                    header.Add((height, (WordTableCellSlice[])slices.Clone()));
                    headerHeight += height;
                }

                bool DrawWholeGroup()
                {
                    if (!DrawPendingHeader()) return false;
                    var offsets = new float[group.Length + 1];
                    for (int index = 0; index < group.Length; index++) offsets[index + 1] = offsets[index] + group[index].Height;
                    for (int index = 0; index < group.Length; index++)
                    {
                        int row = groupStart + index;
                        var slices = group[index].Cells.Where(cell => cell.Range.Top == row).Select(cell => new WordTableCellSlice(cell,
                            0, cell.Lines.Length, cell.TopPadding + cell.LeadingSpace, cell.LeadingSpace, true, true,
                            offsets[cell.Range.Bottom - groupStart + 1] - offsets[index])).ToArray();
                        float height = group[index].Height;
                        if (!DrawSlice(slices, position + offsets[index], height, repeated: false)) return false;
                        CaptureHeaderRow(row, height, slices, spills: false);
                    }
                    position += offsets[^1];
                    return true;
                }

                bool DropPendingHeader()
                {
                    if (pendingHeader <= 0) return false;
                    position -= pendingHeader;
                    pendingHeader = 0;
                    return true;
                }

                bool DrawPendingHeader()
                {
                    if (pendingHeader <= 0) return true;
                    float y = position - pendingHeader;
                    pendingHeader = 0;
                    drawing?.BeginTableHeaderRepeat();
                    nativeOutput?.BeginTableHeaderRepeat();
                    try
                    {
                        foreach (var (height, cells) in header)
                        {
                            if (!DrawSlice(cells, y, height, repeated: true)) return false;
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

                bool DrawSlice(WordTableCellSlice[] slices, float y, float height, bool repeated)
                {
                    if (anchors is null && drawing?.IsDrawing != true && nativeOutput is null) return true;
                    foreach (var slice in slices)
                    {
                        var cell = slice.Cell;
                        float x = left + cell.X;
                        float cellHeight = slice.Height ?? height;
                        nativeOutput?.DrawTableCell(x, y, cell.Width, cellHeight, cell.Fill, slice.TopEdge, slice.BottomEdge);
                        if (nativeOutput?.Failed == true) return false;
                        drawing?.BeginTableCell(x, y, cell.Width, cellHeight, cell.Fill, slice.TopEdge, slice.BottomEdge);
                        try
                        {
                            float textY = y + slice.TextOffset;
                            float textX = x + cell.LeftPadding;
                            for (int index = slice.Start; index < slice.End; index++)
                            {
                                var line = cell.Lines[index];
                                if (!repeated) LocateLine(line, textY);
                                if (nativeOutput is not null)
                                {
                                    DrawNativeParagraphLine(line, textX, textY, cell.TextWidth, line.Ascent,
                                        FixedPageRect.Create(x, y, cell.Width, cellHeight));
                                    if (nativeOutput.Failed) return false;
                                }
                                drawing?.DrawParagraphLine(line, textX, textY, cell.TextWidth);
                                textY += line.Height;
                            }
                        }
                        finally { drawing?.EndClip(); }
                    }
                    return true;
                }

                WordTableRowFlow[] MeasureRows(int first)
                {
                    // A row-spanning cell shares the measured space of every row it covers.
                    var groupRows = new List<WordTableRowFlow>();
                    var owners = new Dictionary<(int Row, int Column), WordTableCellFlow>();
                    int last = first;
                    for (int index = first; index <= last; index++)
                    {
                        token.ThrowIfCancellationRequested();
                        var model = table.Rows[index];
                        var row = new WordTableRowFlow(grid.Row(index).Select(slot =>
                        {
                            var key = (slot.Range.Top, slot.Range.Left);
                            if (!slot.IsOwner) return owners[key];
                            last = Math.Max(last, slot.Range.Bottom);
                            float x = edges[slot.Range.Left], span = edges[slot.Range.Right + 1] - x;
                            var margins = TextTableMargins.Resolve(slot.Cell.Margins, model.CellMargins, table.CellMargins);
                            var (insetLeft, insetRight) = FitPadding(margins.Left!.Value, margins.Right!.Value, span - 1);
                            var (insetTop, insetBottom) = FitPadding(margins.Top!.Value, margins.Bottom!.Value, bottom - top - 34);
                            var lines = slot.Cell.Paragraphs.SelectMany(paragraph => LayoutParagraph(paragraph,
                                Math.Max(1, span - insetLeft - insetRight), 10.75f, model.Header,
                                Math.Max(1, bottom - top - insetTop - insetBottom - 24), gridEnabled: false)).ToArray();
                            var cell = new WordTableCellFlow(slot.Range, x, span, FixedPageColor.Parse(slot.Cell.Fill,
                                model.Header ? 0xffe6efe7 : FixedPageColor.White), lines, insetLeft, insetRight, insetTop, insetBottom,
                                slot.Cell.VerticalAlignment);
                            owners.Add(key, cell);
                            return cell;
                        }).ToArray());
                        row.Height = Math.Max(row.Cells.Any(cell => cell.Range.Bottom > cell.Range.Top) ? 18 : 10,
                            row.Cells.Where(cell => cell.Range.Top == cell.Range.Bottom).Select(cell => cell.NaturalHeight).DefaultIfEmpty().Max());
                        groupRows.Add(row);
                    }
                    foreach (var cell in owners.Values.Where(cell => cell.Range.Bottom > cell.Range.Top))
                    {
                        float shortfall = cell.NaturalHeight - CellBand(cell);
                        if (shortfall <= 0) continue;
                        float share = shortfall / (cell.Range.Bottom - cell.Range.Top + 1);
                        for (int row = cell.Range.Top; row <= cell.Range.Bottom; row++) groupRows[row - first].Height += share;
                    }
                    foreach (var cell in owners.Values.Where(cell => cell.Alignment != TextTableVerticalAlignment.Top))
                        cell.LeadingSpace = Math.Max(0, CellBand(cell) - cell.NaturalHeight) *
                            (cell.Alignment == TextTableVerticalAlignment.Center ? .5f : 1);
                    return groupRows.ToArray();

                    float CellBand(WordTableCellFlow cell)
                    {
                        float height = 0;
                        for (int row = cell.Range.Top; row <= cell.Range.Bottom; row++) height += groupRows[row - first].Height;
                        return height;
                    }
                }

                static (float Before, float After) FitPadding(double before, double after, float available)
                {
                    double total = before + after;
                    double factor = total == 0 ? 1 : Math.Min(1, Math.Max(0, available) / total);
                    return ((float)(before * factor), (float)(after * factor));
                }
            }
        }

        private sealed class WordParagraphContext(TextDocument document, ILookup<Guid, TextNoteEntry> notes)
        {
            internal TextDocument Document { get; } = document;
            internal TextStyleResolver Styles { get; } = new(document.Styles);
            internal ImmutableDictionary<Guid, TextListMarker> Numbering { get; } = TextNumbering.Resolve(document);
            internal ILookup<Guid, TextNoteEntry> Notes { get; } = notes;
        }

        private IEnumerable<ParagraphLine> LayoutWordParagraph(WordParagraphContext context, TextParagraph paragraph,
            float available, float size, bool bold, float pictureHeight, TextDocumentGrid? characterGrid = null,
            Func<float>? lineWidth = null, IEnumerable<TextPiece>? pieces = null, bool firstFragment = true)
        {
            var style = context.Styles.ForParagraph(paragraph);
            size = (float?)style.PointSize ?? size;
            bold = style.Bold ?? bold;
            var alignment = TextStyleResolver.Alignment(paragraph, style);
            if (paragraph.Runs.Length == 1 && paragraph.Runs[0].Equation?.Display == true &&
                alignment == ParagraphAlignment.Left && !paragraph.ExplicitAlignment)
                alignment = ParagraphAlignment.Center;
            TextLine? label = null;
            bool separateMarker = false;
            float indent = 0, markerX = 0;
            if (context.Numbering.TryGetValue(paragraph.Id, out var marker))
            {
                indent = (float)marker.TextIndent;
                markerX = Math.Max(0, indent - (float)marker.HangingIndent);
                if (firstFragment && marker.Text.Length > 0)
                {
                    label = Lines([new TextPiece(marker.Text, marker.Font, size, 0xff2d3e36, bold)],
                        float.PositiveInfinity, size).First();
                    separateMarker = marker.Suffix != TextListSuffix.None;
                    markerX = Math.Max(0, markerX - (marker.Alignment switch
                    {
                        TextListAlignment.Center => label.Width / 2, TextListAlignment.Right => label.Width, _ => 0
                    }));
                    float gap = marker.Suffix == TextListSuffix.None ? 0 : size * .32f;
                    indent = marker.Suffix == TextListSuffix.Tab
                        ? Math.Max(indent, markerX + label.Width + gap) : markerX + label.Width + gap;
                }
                indent = Math.Clamp(indent, 0, Math.Max(0, available - 1));
            }
            foreach (var body in WordLines(pieces?.Where(piece => piece.Picture?.Model.Anchor is null) ??
                ParagraphPieces(paragraph, context.Document.Assets, size, bold, style, notes: context.Notes[paragraph.Id]),
                Math.Max(1, available - indent), size, pictureHeight,
                lineWidth is null ? null : () => Math.Max(1, lineWidth() - indent), alignment: alignment,
                typography: paragraph.Typography, punctuationCompression: context.Document.PunctuationCompression,
                characterGrid: characterGrid))
            {
                yield return new(body, alignment, indent, label, markerX, paragraph.Id, separateMarker);
                label = null;
            }
        }

        private sealed class WordTableRowFlow(WordTableCellFlow[] cells)
        {
            internal WordTableCellFlow[] Cells { get; } = cells;
            internal float Height { get; set; }
        }

        private readonly record struct WordTableCellSlice(WordTableCellFlow Cell, int Start, int End, float TextOffset,
            float LeadingSpace, bool TopEdge, bool BottomEdge, float? Height = null);

        private sealed class WordTableCellFlow(CellRange range, float x, float width, uint fill, ParagraphLine[] lines,
            float leftPadding, float rightPadding, float topPadding, float bottomPadding, TextTableVerticalAlignment alignment)
        {
            internal CellRange Range { get; } = range;
            internal float X { get; } = x;
            internal float Width { get; } = width;
            internal uint Fill { get; } = fill;
            internal ParagraphLine[] Lines { get; } = lines;
            internal float LeftPadding { get; } = leftPadding;
            internal float TopPadding { get; } = topPadding;
            internal float BottomPadding { get; } = bottomPadding;
            internal float TextWidth { get; } = Math.Max(1, width - leftPadding - rightPadding);
            internal TextTableVerticalAlignment Alignment { get; } = alignment;
            internal float LeadingSpace { get; set; }
            internal int Offset { get; private set; }
            internal int Page { get; private set; }
            internal int Column { get; private set; }
            internal float RemainingHeight { get; private set; } = lines.Sum(line => line.Height);
            internal float NaturalHeight => RemainingHeight + TopPadding + BottomPadding;

            internal float HeightThrough(int end)
            {
                float height = 0;
                for (int index = Offset; index < end; index++) height += Lines[index].Height;
                return height;
            }

            internal void Advance(int end, float usedLeadingSpace, int page, int column)
            {
                RemainingHeight = Math.Max(0, RemainingHeight - HeightThrough(end));
                LeadingSpace = Math.Max(0, LeadingSpace - usedLeadingSpace);
                Offset = end;
                Page = page;
                Column = column;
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

        private void RenderWorkbook(PageTarget target, WorkbookDocument workbook) =>
            RenderWorkbook(new WorksheetPageTarget((number, width, height) =>
                target.Begin(number, width, height, FixedPageColor.White) is { } canvas ? new FixedWorksheetPageDrawing(this, canvas) : null,
                target.End, target.LastPage), workbook);

        private void RenderWorkbook(WorksheetPageTarget target, WorkbookDocument workbook)
        {
            bool hasBands = workbook.Sheets.Any(sheet => sheet.PrintSettings?.PageBands is not null);
            WorksheetInstant = calculationTime ?? DateTimeOffset.Now;
            var calculator = new WorkbookCalculation(workbook,
                hasBands || calculationTime.HasValue ? new FixedClock(WorksheetInstant) : TimeProvider.System);
            if (workbook.Sheets.Any(sheet => sheet.PrintSettings?.PageBands?.RequiresPageTotal == true))
            {
                RenderWorkbookPages(new WorksheetPageTarget(static (_, _, _) => null, static () => { }), workbook, calculator);
                WorksheetPageTotal = _pageCount;
                _pageCount = 0;
            }
            RenderWorkbookPages(target, workbook, calculator);
        }

        private void RenderWorkbookPages(WorksheetPageTarget target, WorkbookDocument workbook, WorkbookCalculation calculator)
        {
            const int rowsPerPage = 24, columnsPerPage = 8;
            const double pageWidth = 841.89, pageHeight = 595.28;
            const float width = (float)pageWidth, x = 35, y = 77, rowHeight = 19.25f, cellWidth = 91.5f;
            foreach (var sheet in workbook.Sheets)
            {
                var visibility = calculator.GetRowVisibility(sheet.Id);
                if (!visibility.IsComplete) throw new InvalidDataException($"工作表「{sheet.Name}」的筛选超出计算预算。");
                var columns = calculator.GetColumnVisibility(sheet.Id);
                if (!sheet.Charts.IsEmpty || !sheet.Drawings.IsEmpty || !sheet.RowHeights.IsEmpty || sheet.DefaultRowHeight.HasValue || !columns.Hidden.IsEmpty)
                {
                    RenderAnchoredWorksheet(target, sheet, calculator, visibility, columns, sheet.PrintSettings ?? DefaultObjectPrint);
                    if (target.LastPage == _pageCount) return;
                    continue;
                }
                if (sheet.PrintSettings is { } settings)
                {
                    RenderConfiguredWorksheet(target, sheet, calculator, visibility, settings);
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
                    var drawing = BeginWorksheet(target, pageWidth, pageHeight);
                    if (drawing is null)
                        continue;
                    var ink = FixedPageColor.Rgb(28, 46, 38);
                    var muted = FixedPageColor.Rgb(83, 105, 94);
                    var line = FixedPageColor.Rgb(210, 222, 214);
                    var baseRank = tileRow * rowsPerPage;
                    int rowCount = Math.Min(visibleRows - baseRank, rowsPerPage);
                    int firstRow = rowCount == 0 ? 0 : visibility.RowAt(baseRank);
                    int lastRow = rowCount == 0 ? 0 : visibility.RowAt(baseRank + rowCount - 1);
                    var baseColumn = tileColumn * columnsPerPage;
                    var tile = new CellRange(new(firstRow, baseColumn),
                        new(lastRow,
                            Math.Min(baseColumn + columnsPerPage, CellAddress.ColumnCount) - 1));
                    var acrossValues = new List<(CellAddress Address, CellStyle? Style, FixedPageRect Bounds)>();
                    var overflow = new WorksheetPrintOverflow(sheet, calculator, Enumerable.Range(tile.Left, tile.Right - tile.Left + 1).ToArray(),
                        column => x + 34 + (column + 1) * cellWidth);
                    drawing.DrawSingle(sheet.Name, x, 26, width - 70, new TextPiece("", null, 19, ink, true));
                    string overview = $"{CellAddress.ColumnLabel(baseColumn)}{firstRow + 1}    /    {visibleCellCount:N0}";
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
                                string label = row == -1 ? column < 0 ? "" : CellAddress.ColumnLabel(baseColumn + column)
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
                        DrawWorksheetPrintValue(drawing, calculator, sheet.Id, address, style, bounds, FixedPageColor.Parse(style?.Color, ink), overflow, column);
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

        private void RenderSlide(FixedPageCanvas canvas, PresentationDocument deck, Slide slide, bool includeImages = true)
        {
            foreach (var item in slide.Objects)
            {
                token.ThrowIfCancellationRequested();
                var bounds = FixedPageRect.Create((float)item.Bounds.X, (float)item.Bounds.Y, (float)item.Bounds.Width, (float)item.Bounds.Height);
                canvas.Save();
                if (Math.Abs(item.Rotation) > 0.001)
                    canvas.Rotate((float)item.Rotation, bounds.MidX, bounds.MidY);
                if (item.Kind == SlideObjectKind.Image)
                    DrawSlideVisual(canvas, deck, item, bounds, includeImages);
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
                    DrawSlideTable(canvas, table, item.Bounds);
                else if (item.Chart is { } chart)
                {
                    double width = Math.Max(180, item.Bounds.Width), height = Math.Max(180, item.Bounds.Height);
                    canvas.Translate(bounds.Left, bounds.Top);
                    canvas.Scale((float)(item.Bounds.Width / width), (float)(item.Bounds.Height / height));
                    SetPaint(FixedPageColor.White);
                    canvas.DrawRect(FixedPageRect.Create((float)width, (float)height), _paint);
                    chart.Draw(new FixedChartDrawing(new FixedWorksheetPageDrawing(this, canvas), new ChartRect(0, 0, width, height), monochrome: false),
                        width, height, CultureInfo.InvariantCulture);
                }
                else if (item.Kind == SlideObjectKind.Line)
                {
                    SetPaint(Color(item.Stroke ?? item.Color, FixedPageColor.Black), 1.25f);
                    canvas.DrawLine(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom, _paint);
                }
                else
                {
                    if (item.Fill is { } fill)
                        Shape(fill, null);
                    if (item.Stroke is { } stroke)
                        Shape(stroke, 1);
                }
                if (item.Kind is not (SlideObjectKind.Image or SlideObjectKind.Table or SlideObjectKind.Chart or SlideObjectKind.Media) &&
                    (item.Text.Length != 0 || item.RichText is not null))
                    DrawSlideText(canvas, item);
                canvas.Restore();

                void Shape(string color, float? width)
                {
                    SetPaint(Color(color, FixedPageColor.Black), width);
                    if (item.Kind == SlideObjectKind.Ellipse)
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

        private void DrawSlideTable(FixedPageCanvas canvas, SlideTable table, LogicalBounds bounds)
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
                float points = (float)cell.Cell.PointSize;
                var lines = Lines([new TextPiece(cell.Cell.Text, cell.Cell.Font, points, FixedPageColor.Parse(cell.Cell.Color, FixedPageColor.Black),
                    cell.Cell.Bold, cell.Cell.Italic)], content.Width, points).ToArray();
                float free = Math.Max(0, content.Height - lines.Sum(line => line.Height));
                float top = content.Top + (cell.Cell.Anchor == SlideCellAnchor.Center ? free / 2 : cell.Cell.Anchor == SlideCellAnchor.Bottom ? free : 0);
                canvas.Save();
                canvas.ClipRect(rect);
                if (cell.TextRotation != 0)
                    canvas.Rotate((float)cell.TextRotation, rect.MidX, rect.MidY);
                canvas.ClipRect(content);
                foreach (var line in lines)
                {
                    if (top >= content.Bottom)
                        break;
                    DrawLine(canvas, line, content.Left, top, content.Width, cell.Cell.Alignment);
                    top += line.Height;
                }
                canvas.Restore();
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
            bool monochrome = false, byte opacity = 255)
        {
            var images = _decodedImages ??= [];
            var key = (asset.Id, monochrome);
            if (!images.TryGetValue(key, out var image))
            {
                if (images.Count >= 8) images.Remove(images.First().Key);
                image = DecodeFixedPageRaster(asset, monochrome, token);
                images.Add(key, image);
            }
            canvas.DrawCroppedImage(image, bounds, crop, opacity);
        }

        private static IEnumerable<TextPiece> ParagraphPieces(TextParagraph paragraph, ImmutableDictionary<Guid, RasterAsset> assets,
            float defaultSize, bool bold, TextStyleProperties style, bool measureFloating = false, IEnumerable<TextNoteEntry>? notes = null)
        {
            var noteOffsets = notes?.ToLookup(item => item.Note.Offset);
            if (!paragraph.Links.IsEmpty || noteOffsets?.Count > 0)
            {
                int last = -1, end = 0;
                foreach (var segment in TextNavigation.Segments(paragraph, noteOffsets?.Select(group => group.Key) ?? []))
                {
                    if (segment.Offset != last)
                    {
                        foreach (var part in NotePieces(segment.Offset)) yield return part;
                        last = segment.Offset;
                    }
                    if (Include(segment.Run)) yield return Piece(segment.Run, segment.Link is not null, segment.Offset);
                    end = segment.Offset + segment.Run.Text.Length;
                }
                if (end != last)
                    foreach (var part in NotePieces(end)) yield return part;
                yield break;
            }
            int source = 0;
            foreach (var run in paragraph.Runs)
            {
                if (Include(run)) yield return Piece(run, false, source);
                source += run.Text.Length;
            }

            bool Include(TextRun run) => measureFloating || run.Picture?.Anchor is null;

            IEnumerable<TextPiece> NotePieces(int at)
            {
                if (noteOffsets is null) yield break;
                foreach (var entry in noteOffsets[at])
                    yield return new TextPiece(entry.Label, null, Math.Max(6, defaultSize * .65f), NoteInk, SourceStart: at, NoteId: entry.Note.Id);
            }

            TextPiece Piece(TextRun run, bool linked, int offset) => new(run.Text, run.Format.Font ?? style.Font, (float?)run.Format.PointSize ?? defaultSize,
                FixedPageColor.Parse(run.Format.Color ?? (linked ? null : style.Color), linked ? 0xff315f9d : 0xff1b2823),
                TextStyleResolver.Flag(run.Format.Bold, run.Format, TextFormatOverride.Bold, bold),
                TextStyleResolver.Flag(run.Format.Italic, run.Format, TextFormatOverride.Italic, style.Italic == true),
                TextStyleResolver.Flag(run.Format.Underline, run.Format, TextFormatOverride.Underline, linked || style.Underline == true),
                (run.Picture ?? run.ContentControl?.Picture) is { } picture ? new InlinePicture(picture, assets[picture.AssetId]) : null, offset,
                SnapToGrid: run.Format.SnapToGrid, Equation: run.Equation, ContentControl: run.ContentControl);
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

        private void DrawLine(FixedPageCanvas canvas, TextLine line, float x, float y, float width, ParagraphAlignment alignment)
        {
            (x, float baseline, float expansion) = LineOrigin(line, x, y, width, alignment);
            if (line.Complex is { } complex)
            {
                DrawComplexLine(canvas, complex, x, baseline, expansion);
                return;
            }
            foreach (var span in line.Spans)
            {
                if (span.Picture is { } picture)
                {
                    DrawTextPicture(canvas, x, baseline - (float)picture.Frame.Height, picture);
                }
                else if (span.Equation is { } equation) DrawEquation(canvas, equation, x, baseline);
                else
                {
                    SetPaint(span.Color);
                    if (span.NoteId is { } note) DrawNoteReference(canvas, note, span, x, baseline);
                    else canvas.DrawText(span.Text, span.Font!, x, baseline, span.Color);
                    if (span.Underline)
                        canvas.DrawLine(x, baseline + 1.5f, x + span.Width, baseline + 1.5f, _paint);
                }
                x += span.Advance(expansion);
            }
        }

        private IEnumerable<TextLine> Lines(IEnumerable<TextPiece> input, float limit, float defaultPoints,
            float pictureHeight = float.PositiveInfinity, Func<float>? lineWidth = null, bool measureFloating = false,
            TextDocumentGrid? characterGrid = null)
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
                        SourceEnd: piece.SourceStart < 0 ? -1 : piece.SourceStart + 1, Equation: equation));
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
                        SourceEnd: piece.ContentControl is not null && piece.SourceStart >= 0 ? piece.SourceStart + 1 : piece.SourceStart));
                    width += (float)frame.Width;
                    breakIndex = line.Count;
                    continue;
                }
                foreach (var (value, sourceEnd) in SourceElements(piece))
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
                        SourceEnd: sourceEnd, NoteId: piece.NoteId, SnapToGrid: piece.SnapToGrid), characterGrid);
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
                    if (char.IsWhiteSpace(element[0]) || IsEastAsian(element.EnumerateRunes().First().Value) || element is "-" or "/")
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
                    old.GapAfter != 0 || old.JustifyAfter || !wordTypography && glyph.Text == " "))
                    Flush();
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
                float measured = font.MeasureText(text);
                spans.Add(span with { Text = text, Width = measured });
                width += measured + span.GapAfter;
                var metrics = font.Metrics;
                ascent = Math.Max(ascent, -metrics.Ascent);
                descent = Math.Max(descent, metrics.Descent + Math.Max(0, metrics.Leading));
                buffer.Clear();
            }
        }

        private void SetPaint(uint color, float? width = null) => _paint = new(color, width);
        private static void Fill(FixedPageCanvas canvas, FixedPageRect rect, uint color) => canvas.DrawRect(rect, new(color));
        private static void Stroke(FixedPageCanvas canvas, FixedPageRect rect, uint color, float width) => canvas.DrawRect(rect, new(color, width));
        private static uint Color(string? value, uint fallback) => FixedPageColor.Parse(value, fallback);

        private record TextPiece(string Text, string? Family, float Points, uint Color, bool Bold = false, bool Italic = false, bool Underline = false,
            InlinePicture? Picture = null, int SourceStart = -1, Guid? NoteId = null, bool? SnapToGrid = null, TextEquation? Equation = null,
            TextContentControl? ContentControl = null);
        private record GlyphPiece(string Text, float Width, PageTextFont? Font, uint Color, bool Underline, InlinePicture? Picture = null,
            float GapAfter = 0, bool JustifyAfter = false, int SourceEnd = -1, Guid? NoteId = null, bool? SnapToGrid = null, InlineEquation? Equation = null)
        {
            public float Advance(float expansion) => Width + GapAfter + (JustifyAfter ? expansion : 0);
        }
        private record InlinePicture(TextPicture Model, RasterAsset Asset, TextPictureLayout Frame = default);
        private record TextLine(List<GlyphPiece> Spans, float Width, float Ascent, float Height, int JustificationSlots, bool EndsParagraph,
            ComplexLine? Complex = null, int SourceEnd = -1)
        {
            public float Expansion(ParagraphAlignment alignment, float free) =>
                alignment == ParagraphAlignment.Justify && !EndsParagraph && JustificationSlots > 0 ? free / JustificationSlots : 0;
        }
        private readonly record struct ParagraphLine(TextLine Body, ParagraphAlignment Alignment, float Indent, TextLine? Label,
            float MarkerX, Guid ParagraphId, bool SeparateMarker = false)
        {
            internal float Ascent => Math.Max(Body.Ascent, Label?.Ascent ?? 0);
            internal float Height => Label is { } label
                ? Ascent + Math.Max(Body.Height - Body.Ascent, label.Height - label.Ascent)
                : Body.Height;
            internal (float Left, float Top, float Width) PlaceBody(float x, float y, float width, float ascent) =>
                (x + Indent, y + ascent - Body.Ascent, Math.Max(1, width - Indent));
        }
    }
}
