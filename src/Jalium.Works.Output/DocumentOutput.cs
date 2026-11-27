using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Jalium.Works.Engine;
using SkiaSharp;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Exceptions;
using PigDocument = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Output;

public sealed record PdfArtifact(long Revision, int PageCount, byte[] Bytes)
{
    public FixedPageEnvironment? Environment { get; init; }
}

public static partial class DocumentOutput
{
    // Overlapping Skia operations on a system typeface can corrupt a PDF's glyph-to-Unicode maps.
    private static readonly SemaphoreSlim FixedLayoutRenderGate = new(1, 1);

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
        if (snapshot.Document is Engine.PdfDocument)
            return await RenderAsync().ConfigureAwait(false);

        await FixedLayoutRenderGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await RenderAsync().ConfigureAwait(false);
        }
        finally
        {
            FixedLayoutRenderGate.Release();
        }

        Task<PdfArtifact> RenderAsync() => Task.Run(() =>
        {
            using var renderer = new PageRenderer(snapshot, token, calculationTime, presentationPages, culture)
            {
                FontUsage = fonts, FontAssets = fontAssets, WorksheetSource = worksheetSource,
                ArchiveTextFonts = archival || wordTags is not null, WordTags = wordTags
            };
            if (!fontAssets.IsDefaultOrEmpty)
                renderer.RegisterFontAssets();
            return renderer.CreatePdf(title, archival);
        }, token);
    }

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
            (PictureLease Drawing, PngPageReceipt Receipt, SKColor Background) page;
            await FixedLayoutRenderGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                using var renderer = new PageRenderer(snapshot, token, options.CalculationTime, presentationPages,
                    options.CultureName is { } name ? CultureInfo.GetCultureInfo(name) : null)
                    { WorksheetSource = options.WorksheetSource };
                page = renderer.RecordPngPage(options);
            }
            finally
            {
                FixedLayoutRenderGate.Release();
            }
            try
            {
                await PngPageWriter.WriteAsync(output, page.Drawing.Picture, page.Receipt, page.Background, FixedLayoutRenderGate, token)
                    .ConfigureAwait(false);
                return page.Receipt;
            }
            finally
            {
                await FixedLayoutRenderGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try { page.Drawing.Dispose(); }
                finally { FixedLayoutRenderGate.Release(); }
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
        => ReadPdfTextCoreAsync(bytes, pageNumber, null, token);

    internal static Task<string> ReadPdfTextCoreAsync(ImmutableArray<byte> bytes, int pageNumber, string? authorizedPassword,
        CancellationToken token)
        => Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            using var input = OpenPdfForContent(bytes.ToArray(), authorizedPassword);
            if (pageNumber < 1 || pageNumber > input.NumberOfPages)
                throw new ArgumentOutOfRangeException(nameof(pageNumber));
            return ContentOrderTextExtractor.GetText(input.GetPage(pageNumber));
        }, token);

    public static Task<ImmutableArray<PdfSearchHit>> FindPdfAsync(ImmutableArray<byte> bytes, string query, CancellationToken token = default)
        => FindPdfCoreAsync(bytes, query, null, token);

    internal static async Task<ImmutableArray<PdfSearchHit>> FindPdfCoreAsync(ImmutableArray<byte> bytes, string query,
        string? authorizedPassword, CancellationToken token)
        => (await SearchPdfTextCoreAsync(bytes, query, authorizedPassword, token).ConfigureAwait(false)).Hits;

    private static PigDocument OpenPdfForContent(byte[] bytes, string? authorizedPassword)
    {
        PigDocument input;
        try
        {
            var options = new UglyToad.PdfPig.ParsingOptions { UseActualText = true };
            if (authorizedPassword is not null) options.Password = authorizedPassword;
            input = PigDocument.Open(bytes, options);
        }
        catch (PdfDocumentEncryptedException)
        {
            throw authorizedPassword is null ? PdfAccessException.RequiresPassword() : PdfAccessException.Unsupported();
        }
        if (!input.IsEncrypted || authorizedPassword is not null) return input;
        input.Dispose();
        throw PdfAccessException.RequiresPassword();
    }

    private delegate SKCanvas? BeginPage(int number, double width, double height, SKColor background);
    private sealed record PageTarget(BeginPage Begin, Action End, int? LastPage = null);

    private sealed partial class PageRenderer(DocumentSnapshot snapshot, CancellationToken token,
        DateTimeOffset? calculationTime = null, PresentationPageCache? presentationPages = null,
        CultureInfo? culture = null) : IDisposable
    {
        private const int PageLimit = 1_000;
        private readonly Dictionary<Guid, SKImage> _images = [];
        private readonly SKPaint _paint = new() { IsAntialias = true };
        private SKPaint? _tagLayerPaint;
        private int _pageCount;
        internal PdfWordTagPlan? WordTags { private get; init; }

        internal PdfArtifact CreatePdf(string title, bool archival)
        {
            if (snapshot.Document is Engine.PdfDocument source)
            {
                var bytes = source.Bytes.ToArray();
                using var pdf = OpenPdfForContent(bytes, null);
                return new PdfArtifact(snapshot.Revision, pdf.NumberOfPages, bytes);
            }
            using var stream = new MemoryStream();
            using var output = SKDocument.CreatePdf(stream, new SKDocumentPdfMetadata
            {
                Title = title, Creator = "Jalium Works", Producer = "Jalium Works",
                Subject = $"Document {snapshot.Document.Id:D}, revision {snapshot.Revision}", PdfA = archival
            }) ?? throw new InvalidOperationException("无法初始化 PDF 输出。");
            if (snapshot.Document is WorkbookDocument && WorksheetSource is null && !string.IsNullOrEmpty(title))
                WorksheetSource = new WorksheetPrintSource(WorksheetPrintSource.FromPath(title).FileName);
            Render(new PageTarget((_, width, height, background) =>
            {
                var canvas = output.BeginPage((float)width, (float)height);
                canvas.Clear(background);
                return canvas;
            }, output.EndPage));
            output.Close();
            token.ThrowIfCancellationRequested();
            return new PdfArtifact(snapshot.Revision, _pageCount, stream.ToArray());
        }

        internal (PictureLease Drawing, PngPageReceipt Receipt, SKColor Background) RecordPngPage(PngPageOptions options)
        {
            if (options.PageNumber is < 1 or > PageLimit)
                throw new ArgumentOutOfRangeException(nameof(options), "页码必须在 1 到 1,000 之间。");
            if (!double.IsFinite(options.Dpi) || options.Dpi is < 36 or > 600 || !Enum.IsDefined(options.Background))
                throw new ArgumentException("PNG 分辨率必须在 36 到 600 DPI 之间，并选择受支持的背景。", nameof(options));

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
                return (drawing, selected, PageBackground(options, Color(slide.Background, SKColors.White)));
            }

            using var recorder = new SKPictureRecorder();
            SKPicture? picture = null;
            PngPageReceipt? receipt = null;
            SKColor fill = default;
            try
            {
                Render(new PageTarget((number, width, height, background) =>
                {
                    if (number != options.PageNumber)
                        return null;
                    receipt = PngPageWriter.Prepare(snapshot.Revision, options, width, height);
                    fill = PageBackground(options, background);
                    return recorder.BeginRecording(SKRect.Create((float)width, (float)height));
                }, () => picture = recorder.EndRecording(), options.PageNumber));
                if (picture is null || receipt is null)
                    throw new ArgumentOutOfRangeException(nameof(options), "指定的页面不存在。");
                return (new SharedPicture(picture).Acquire(), receipt, fill);
            }
            catch
            {
                picture?.Dispose();
                throw;
            }
        }

        private static SKColor PageBackground(PngPageOptions options, SKColor document) => options.Background switch
        {
            PngBackground.White => SKColors.White,
            PngBackground.Transparent => SKColors.Transparent,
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

        public void Dispose()
        {
            _paint.Dispose();
            _tagLayerPaint?.Dispose();
            DisposeShapingFonts();
            DisposeFonts();
            foreach (var image in _images.Values)
                image.Dispose();
        }

        private SKCanvas? Begin(PageTarget target, double width, double height, SKColor background)
        {
            token.ThrowIfCancellationRequested();
            if (++_pageCount > PageLimit)
                throw new InvalidDataException("当前一次输出最多支持 1,000 页。");
            return target.Begin(_pageCount, width, height, background);
        }

        private void RenderText(PageTarget target, TextDocument document)
        {
            var layouts = document.GetSectionLayouts();
            int total = layouts.Any(section => section.HeaderFooter?.NeedsPageCount == true) ? LayoutText(null, document, layouts, 0) : 0;
            LayoutText(target, document, layouts, total);
        }

        private int LayoutText(PageTarget? target, TextDocument document, ImmutableArray<TextSectionLayout> layouts, int total,
            WordAnchorLocator? anchors = null, ICollection<WordFigurePlacement>? figureLocations = null)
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
            using var recorder = floating is not null && target is not null ? new SKPictureRecorder() : null;
            SKCanvas? outputCanvas = null, canvas = null;
            var pageBands = layouts[0].HeaderFooter;
            int pageNumber = 1;
            int displayedNumber = layouts[0].PageNumberStart ?? 1;
            int nextLineNumber = layouts[0].LineNumbering?.Start ?? 1;
            bool firstInSection = true;
            var noteEntries = TextNotes.Resolve(document);
            var paragraphNotes = noteEntries.ToLookup(entry => entry.Note.ParagraphId);
            var pageNotes = noteEntries.Any(entry => entry.Note.Kind == TextNoteKind.Footnote)
                ? new FootnotePages(this, document, noteEntries.ToDictionary(entry => entry.Note.Id)) : null;
            BeginTextPage();
            float position = top;
            var tables = document.Tables.ToLookup(table => table.AfterParagraphId);
            var figures = document.Figures.ToLookup(figure => figure.AnchorParagraphId);
            var numbering = TextNumbering.Resolve(document);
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
                bool firstFragment = true;
                foreach (var fragment in WordColumnFragments(ParagraphPieces(paragraph, document.Assets, appearance.Size,
                    appearance.Bold, measureFloating: true, notes: paragraphNotes[paragraph.Id])))
                {
                    float above = firstFragment ? appearance.Above : 0;
                    if (!RenderFragment(paragraph, fragment, appearance.Size, appearance.Bold, above, firstFragment)) return pageNumber;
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
                Func<float>? lineWidth = null, IEnumerable<TextPiece>? pieces = null, bool firstFragment = true, bool gridEnabled = true)
            {
                var alignment = paragraph.Runs.Length == 1 && paragraph.Runs[0].Equation?.Display == true &&
                    paragraph.Alignment == ParagraphAlignment.Left ? ParagraphAlignment.Center : paragraph.Alignment;
                TextLine? label = null;
                float indent = 0, markerX = 0;
                if (numbering.TryGetValue(paragraph.Id, out var marker))
                {
                    indent = (float)marker.TextIndent;
                    markerX = Math.Max(0, indent - (float)marker.HangingIndent);
                    if (firstFragment && marker.Text.Length > 0)
                    {
                        label = Lines([new TextPiece(marker.Text, marker.Font, size, new SKColor(45, 62, 54), bold)],
                            float.PositiveInfinity, size).First();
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
                    ParagraphPieces(paragraph, document.Assets, size, bold, notes: paragraphNotes[paragraph.Id]),
                    Math.Max(1, available - indent), size, pictureHeight,
                    lineWidth is null ? null : () => Math.Max(1, lineWidth() - indent), alignment: alignment,
                    typography: paragraph.Typography, punctuationCompression: document.PunctuationCompression,
                    characterGrid: gridEnabled ? layouts[sectionIndex].DocumentGrid : null))
                {
                    yield return new(body, alignment, indent, label, markerX, paragraph.Id);
                    label = null;
                }
            }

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
                if (canvas is null) return;
                canvas.Save();
                canvas.ClipRect(new SKRect(x, columnTop, x + available, BodyBottom()));
                DrawParagraphLine(canvas, line, x, y, available, ascent);
                canvas.Restore();
            }

            void DrawBodyLineNumber(TextParagraph paragraph, float baseline)
            {
                if (paragraph.SuppressLineNumbering || layouts[sectionIndex].LineNumbering is not { } settings) return;
                int line = nextLineNumber++;
                if (canvas is null || line % settings.CountBy != 0) return;
                var label = new TextPiece(line.ToString(CultureInfo.InvariantCulture), null, 8.5f, new SKColor(90, 104, 97));
                var textLine = Lines([label], float.PositiveInfinity, label.Points).First();
                float edge = left - (float)(settings.Distance is > 0 ? settings.Distance.Value : 8);
                DrawLine(canvas, textLine, edge - textLine.Width, baseline - textLine.Ascent, textLine.Width, ParagraphAlignment.Left);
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

            void DrawParagraphLine(SKCanvas targetCanvas, ParagraphLine line, float x, float y, float available, float? sharedAscent = null)
            {
                float ascent = sharedAscent ?? line.Ascent;
                if (line.Label is { } marker)
                    DrawFragment(marker, x + line.MarkerX, y + ascent - marker.Ascent, marker.Width, ParagraphAlignment.Left, label: true);
                DrawFragment(line.Body, x + line.Indent, y + ascent - line.Body.Ascent, Math.Max(1, available - line.Indent), line.Alignment, label: false);

                void DrawFragment(TextLine fragment, float leftEdge, float topEdge, float measure, ParagraphAlignment alignment, bool label)
                {
                    if (WordTags is not { } tags || !fragment.Spans.Any(span => span.Picture is not null || !string.IsNullOrWhiteSpace(span.Text)))
                    {
                        DrawLine(targetCanvas, fragment, leftEdge, topEdge, measure, alignment);
                        return;
                    }
                    tags.Record(_pageCount, line.ParagraphId, label);
                    int layer = targetCanvas.SaveLayer(_tagLayerPaint ??= new SKPaint());
                    try { DrawLine(targetCanvas, fragment, leftEdge, topEdge, measure, alignment); }
                    finally { targetCanvas.RestoreToCount(layer); }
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
                if (canvas is null || columns.Length < 2 || !layouts[sectionIndex].Columns.Separator || end <= columnTop) return;
                SetPaint(new SKColor(132, 144, 140));
                _paint.StrokeWidth = .65f;
                float x = pageLeft;
                for (int index = 0; index < columns.Length - 1; index++)
                {
                    var column = columns[index];
                    x += (float)(column.Width + column.GapAfter / 2);
                    canvas.DrawLine(x, columnTop, x, end, _paint);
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
                if (target?.LastPage == pageNumber) return false;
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
                outputCanvas = target is null ? null : Begin(target, setup.Width, setup.Height,
                    showDecorations ? Color(document.PageBackgroundColor, SKColors.White) : SKColors.White);
                if (outputCanvas is not null && showDecorations && layouts[sectionIndex].Decorations is { } decoration)
                    DrawWordPageDecorations(outputCanvas, setup, decoration, pageBands, displayedNumber, firstInSection, document.Assets);
                canvas = outputCanvas is not null && recorder is not null
                    ? recorder.BeginRecording(SKRect.Create((float)setup.Width, (float)setup.Height)) : outputCanvas;
            }

            void FinishPage(bool showBands = true)
            {
                if (showBands) DrawColumnRules(Math.Min(BodyBottom(), bandEnd));
                pageNotes?.Draw(canvas, anchors, pageLeft, bottom, pageWidth, pageNumber, displayedNumber);
                if (figureLocations is not null && floating is not null)
                    foreach (var item in floating.Objects)
                        if (item.Figure is { } figure) figureLocations.Add(figure);
                if (canvas is null || target is null) return;
                if (showBands && pageBands is { } content)
                {
                    DrawRunningText(canvas, content.ForPage(true, displayedNumber, firstInSection), pageLeft, pageWidth,
                        (float)content.HeaderDistance, top, true, displayedNumber, total, document.PunctuationCompression);
                    DrawRunningText(canvas, content.ForPage(false, displayedNumber, firstInSection), pageLeft, pageWidth, bottom,
                        (float)(setup.Height - content.FooterDistance), false, displayedNumber, total, document.PunctuationCompression);
                }
                if (recorder is not null)
                {
                    using var bodyPicture = recorder.EndRecording();
                    DrawFloatingWordObjects(outputCanvas!, floating!, behind: true);
                    outputCanvas!.DrawPicture(bodyPicture);
                    DrawFloatingWordObjects(outputCanvas, floating!, behind: false);
                }
                target.End();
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
                        if (canvas is not null) DrawLine(canvas, heading, pageLeft, position, pageWidth, ParagraphAlignment.Left);
                        position += heading.Height + 8;
                        started = true;
                    }
                    bool first = true;
                    foreach (var line in NoteContent(entry, pageWidth, document.PunctuationCompression))
                    {
                        if (position + line.Height > bottom && position > top && !NextPage()) return;
                        DrawNoteBody(canvas, anchors, new NoteLine(entry.Note.Id, line, first), pageLeft, position, pageWidth, pageNumber, displayedNumber);
                        position += line.Height;
                        first = false;
                    }
                    position += 6;
                }
                if (started) FinishPage();
            }

            bool RenderTable(TextTable table)
            {
                const float padding = 5;
                float tableWidth = (float)columns.Min(column => column.Width);
                float scale = Math.Min(1, tableWidth / (float)table.ColumnWidths.Sum());
                float[] widths = table.ColumnWidths.Select(value => Math.Max(1, (float)value * scale)).ToArray();
                position += 6;
                foreach (var row in table.Rows)
                {
                    token.ThrowIfCancellationRequested();
                    var parts = new List<(float X, float Width, SKColor Fill, ParagraphLine[] Lines)>();
                    int column = 0;
                    float x = 0;
                    foreach (var model in row.Cells)
                    {
                        float span = widths.AsSpan(column, model.ColumnSpan).ToArray().Sum();
                        column += model.ColumnSpan;
                        var lines = model.Paragraphs.SelectMany(paragraph => LayoutParagraph(paragraph,
                            Math.Max(1, span - padding * 2), 10.75f, row.Header, Math.Max(1, bottom - top - 34), gridEnabled: false)).ToArray();
                        parts.Add((x, span, Color(model.Fill, row.Header ? new SKColor(230, 239, 231) : SKColors.White), lines));
                        x += span;
                    }
                    float needed = parts.Max(cell => cell.Lines.Sum(item => item.Height)) + padding * 2;
                    if (needed <= bottom - columnTop && position + needed > BodyBottom() && position > columnTop && !NextBodyColumn())
                        return false;
                    var offsets = new int[parts.Count];
                    while (parts.Where((cell, index) => cell.Lines.Length > offsets[index]).Any())
                    {
                        if (BodyBottom() - position < 28 && position > columnTop && !NextBodyColumn())
                            return false;
                        float space = Math.Max(1, BodyBottom() - position - padding * 2);
                        float rowHeight = 0;
                        var end = new int[parts.Count];
                        for (int cellIndex = 0; cellIndex < parts.Count; cellIndex++)
                        {
                            var lines = parts[cellIndex].Lines;
                            int start = offsets[cellIndex];
                            int count = start;
                            float height = 0;
                            while (count < lines.Length && (count == start || height + lines[count].Height <= space))
                                height += lines[count++].Height;
                            end[cellIndex] = count;
                            rowHeight = Math.Max(rowHeight, height);
                        }
                        rowHeight = Math.Min(BodyBottom() - position, rowHeight + padding * 2);
                        if (pageNotes is not null && !Reserve(TableReferences(), rowHeight, position <= columnTop))
                        {
                            if (position > columnTop || pageNotes.OnPage || columnIndex > 0 || columnTop > top)
                            {
                                if (!NextBodyColumn()) return false;
                                continue;
                            }
                            while (true)
                            {
                                bool adjusted = false;
                                rowHeight = 0;
                                for (int cell = 0; cell < parts.Count; cell++)
                                {
                                    int count = end[cell] - offsets[cell];
                                    if (count > 1) { end[cell] = offsets[cell] + Math.Max(1, count / 2); adjusted = true; }
                                    rowHeight = Math.Max(rowHeight, parts[cell].Lines[offsets[cell]..end[cell]].Sum(line => line.Height));
                                }
                                rowHeight += padding * 2;
                                if (Reserve(TableReferences(), rowHeight, true)) break;
                                if (!adjusted) throw new InvalidDataException("表格行及脚注无法在当前页同时排下。");
                            }
                        }
                        for (int cellIndex = 0; cellIndex < parts.Count; cellIndex++)
                        {
                            if (anchors is not null)
                            {
                                var lines = parts[cellIndex].Lines;
                                float rowTop = position + padding;
                                for (int lineIndex = offsets[cellIndex]; lineIndex < end[cellIndex]; lineIndex++)
                                {
                                    var line = lines[lineIndex];
                                    LocateLine(line, rowTop);
                                    rowTop += line.Height;
                                }
                            }
                            if (canvas is not null)
                            {
                                var (cellX, cellWidth, fill, lines) = parts[cellIndex];
                                cellX += left;
                                var bounds = SKRect.Create(cellX, position, cellWidth, rowHeight);
                                Fill(canvas, bounds, fill);
                                Stroke(canvas, bounds, new SKColor(199, 214, 203), 0.45f);
                                canvas.Save();
                                canvas.ClipRect(bounds);
                                float y = position + padding;
                                for (int lineIndex = offsets[cellIndex]; lineIndex < end[cellIndex]; lineIndex++)
                                {
                                    var line = lines[lineIndex];
                                    DrawParagraphLine(canvas, line, cellX + padding, y, Math.Max(1, cellWidth - padding * 2));
                                    y += line.Height;
                                }
                                canvas.Restore();
                            }
                            offsets[cellIndex] = end[cellIndex];
                        }
                        position += rowHeight;
                        RecordBodyEnd();
                        if (parts.Where((cell, index) => cell.Lines.Length > offsets[index]).Any() && !NextBodyColumn())
                            return false;

                        IEnumerable<Guid> TableReferences() => parts.SelectMany((cell, index) =>
                            cell.Lines.Skip(offsets[index]).Take(end[index] - offsets[index]).SelectMany(References));
                    }
                }
                position += 9;
                return true;
            }
        }

        private void DrawRunningText(SKCanvas canvas, RunningPageText? band, float left, float width, float top,
            float bottom, bool atTop, int pageNumber, int pageCount, TextPunctuationCompression? compression)
        {
            if (band is null || bottom <= top || band.Template.Length == 0) return;
            const float size = 11.5f;
            var piece = new TextPiece(band.Resolve(pageNumber, pageCount), null, size, new SKColor(52, 66, 59));
            var lines = WordLines([piece], width, size, alignment: band.Alignment, punctuationCompression: compression).ToArray();
            var y = atTop ? top : Math.Max(top, bottom - lines.Sum(line => line.Height));
            canvas.Save();
            canvas.ClipRect(SKRect.Create(left, top, width, bottom - top));
            foreach (var line in lines)
            {
                if (y >= bottom) break;
                DrawLine(canvas, line, left, y, width, band.Alignment);
                y += line.Height;
            }
            canvas.Restore();
        }

        private void RenderWorkbook(PageTarget target, WorkbookDocument workbook)
        {
            bool hasBands = workbook.Sheets.Any(sheet => sheet.PrintSettings?.PageBands is not null);
            WorksheetInstant = calculationTime ?? DateTimeOffset.Now;
            var calculator = new WorkbookCalculation(workbook,
                hasBands || calculationTime.HasValue ? new FixedClock(WorksheetInstant) : TimeProvider.System);
            if (workbook.Sheets.Any(sheet => sheet.PrintSettings?.PageBands?.RequiresPageTotal == true))
            {
                RenderWorkbookPages(new PageTarget(static (_, _, _, _) => null, static () => { }), workbook, calculator);
                WorksheetPageTotal = _pageCount;
                _pageCount = 0;
            }
            RenderWorkbookPages(target, workbook, calculator);
        }

        private void RenderWorkbookPages(PageTarget target, WorkbookDocument workbook, WorkbookCalculation calculator)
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
                    var canvas = Begin(target, pageWidth, pageHeight, SKColors.White);
                    if (canvas is null)
                        continue;
                    var ink = new SKColor(28, 46, 38);
                    var muted = new SKColor(83, 105, 94);
                    var line = new SKColor(210, 222, 214);
                    var baseRank = tileRow * rowsPerPage;
                    int rowCount = Math.Min(visibleRows - baseRank, rowsPerPage);
                    int firstRow = rowCount == 0 ? 0 : visibility.RowAt(baseRank);
                    int lastRow = rowCount == 0 ? 0 : visibility.RowAt(baseRank + rowCount - 1);
                    var baseColumn = tileColumn * columnsPerPage;
                    var tile = new CellRange(new(firstRow, baseColumn),
                        new(lastRow,
                            Math.Min(baseColumn + columnsPerPage, CellAddress.ColumnCount) - 1));
                    var acrossValues = new List<(CellAddress Address, CellStyle? Style, SKRect Bounds)>();
                    DrawSingle(canvas, sheet.Name, x, 26, width - 70, new TextPiece("", null, 19, ink, true));
                    string overview = $"{CellAddress.ColumnLabel(baseColumn)}{firstRow + 1}    /    {visibleCellCount:N0}";
                    DrawSingle(canvas, overview, x, 52, width - 70, new TextPiece("", null, 9, muted));
                    for (int row = -1; row < rowCount; row++)
                    {
                        int physicalRow = row < 0 ? 0 : visibility.RowAt(baseRank + row);
                        for (int column = -1; column < columnsPerPage; column++)
                        {
                            float left = column < 0 ? x : x + 34 + column * cellWidth;
                            float top = y + (row + 1) * rowHeight;
                            float cellSpan = column < 0 ? 34 : cellWidth;
                            var bounds = SKRect.Create(left, top, cellSpan, rowHeight);
                            if (row == -1 || column == -1)
                            {
                                Fill(canvas, bounds, new SKColor(232, 241, 234));
                                string label = row == -1 ? column < 0 ? "" : CellAddress.ColumnLabel(baseColumn + column)
                                    : (physicalRow + 1).ToString(CultureInfo.InvariantCulture);
                                DrawSingle(canvas, label, left + 4, top + 3, cellSpan - 8, new TextPiece("", null, 9, muted), ParagraphAlignment.Center);
                            }
                            else
                            {
                                var address = new CellAddress(physicalRow, baseColumn + column);
                                if (tile.Contains(address) && sheet.MergeAt(address) is null)
                                {
                                    var appearance = calculator.GetCellAppearance(sheet.Id, address);
                                    var style = appearance.Style;
                                    if (style?.Fill is { } fill)
                                        Fill(canvas, bounds, Color(fill, SKColors.White));
                                    DrawPrintedSparkline(canvas, calculator.CalculateSparkline(sheet.Id, address), bounds);
                                    if (sheet.Cells.ContainsKey(address) || calculator.IsCalculatedDestination(sheet.Id, address))
                                    {
                                        float inset = DrawWorksheetDecorations(canvas, bounds, appearance);
                                        if (appearance.ShowValue)
                                        {
                                            if (style?.HorizontalAlignment == CellHorizontalAlignment.CenterAcross &&
                                                sheet.CenteredAcrossRange(address) is { Count: > 1 } centered)
                                                acrossValues.Add((address, style, SKRect.Create(left + inset, top,
                                                    (Math.Min(tile.Right, centered.Right) - address.Column + 1) * cellWidth - inset, rowHeight)));
                                            else
                                                DrawCell(address, style, new SKRect(bounds.Left + inset, bounds.Top, bounds.Right, bounds.Bottom));
                                        }
                                    }
                                }
                            }
                            Stroke(canvas, bounds, line, .45f);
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
                        var bounds = SKRect.Create(x + 34 + (left - baseColumn) * cellWidth, y + (top - baseRank + 1) * rowHeight,
                            (right - left + 1) * cellWidth, (bottom - top) * rowHeight);
                        var appearance = calculator.GetCellAppearance(sheet.Id, merge.Anchor);
                        var style = appearance.Style;
                        Fill(canvas, bounds, Color(style?.Fill, SKColors.White));
                        if (tile.Contains(merge.Anchor) && visibility.IsVisible(merge.Anchor.Row))
                            DrawPrintedSparkline(canvas, calculator.CalculateSparkline(sheet.Id, merge.Anchor), bounds);
                        if (tile.Contains(merge.Anchor) && visibility.IsVisible(merge.Anchor.Row) && sheet.Cells.ContainsKey(merge.Anchor))
                        {
                            float inset = DrawWorksheetDecorations(canvas, bounds, appearance);
                            if (appearance.ShowValue)
                                DrawCell(merge.Anchor, style, new SKRect(bounds.Left + inset, bounds.Top, bounds.Right, bounds.Bottom));
                        }
                        Stroke(canvas, bounds, line, .45f);
                    }
                    foreach (var (address, style, bounds) in acrossValues)
                        DrawCell(address, style, bounds);
                    target.End();
                    if (target.LastPage == _pageCount)
                        return;

                    void DrawCell(CellAddress address, CellStyle? style, SKRect bounds)
                    {
                        var value = calculator.Value(sheet.Id, address);
                        var alignment = style?.HorizontalAlignment switch
                        {
                            CellHorizontalAlignment.Left => ParagraphAlignment.Left,
                            CellHorizontalAlignment.Center or CellHorizontalAlignment.CenterAcross => ParagraphAlignment.Center,
                            CellHorizontalAlignment.Right => ParagraphAlignment.Right,
                            _ => value.Kind == FormulaValueKind.Number ? ParagraphAlignment.Right : ParagraphAlignment.Left
                        };
                        DrawSingle(canvas, value.Display(style, culture, calculator.DateSystem), bounds.Left + 4, bounds.Top + 3, bounds.Width - 8,
                            new TextPiece("", null, 9.5f, Color(style?.Color, ink), style?.Bold ?? false, style?.Italic ?? false), alignment);
                    }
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
                var canvas = Begin(target, deck.Width, deck.Height, Color(slide.Background, SKColors.White));
                if (canvas is null)
                    continue;
                if (presentationPages is null)
                    RenderSlide(canvas, deck, slide);
                else
                {
                    using var drawing = presentationPages.Acquire(deck, slide, () => RecordSlide(deck, slide));
                    canvas.DrawPicture(drawing.Picture);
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
            using var recorder = new SKPictureRecorder();
            try
            {
                var canvas = recorder.BeginRecording(SKRect.Create((float)deck.Width, (float)deck.Height));
                RenderSlide(canvas, deck, slide, includeImages);
                var observations = fonts.Snapshot();
                return new(recorder.EndRecording(), observations, fonts.IsComplete);
            }
            finally { FontUsage = previous; }
        }

        private void RenderSlide(SKCanvas canvas, PresentationDocument deck, Slide slide, bool includeImages = true)
        {
            foreach (var item in slide.Objects)
            {
                token.ThrowIfCancellationRequested();
                var bounds = SKRect.Create((float)item.Bounds.X, (float)item.Bounds.Y, (float)item.Bounds.Width, (float)item.Bounds.Height);
                canvas.Save();
                if (Math.Abs(item.Rotation) > 0.001)
                    canvas.RotateDegrees((float)item.Rotation, bounds.MidX, bounds.MidY);
                if (item.Kind == SlideObjectKind.Image)
                    DrawSlideVisual(canvas, deck, item, bounds, includeImages);
                else if (item.Kind == SlideObjectKind.Media && item.AssetId is { } assetId)
                {
                    if (includeImages) DrawRaster(canvas, bounds, deck.Assets[assetId], item.Crop);
                }
                else if (item.Media is { } media)
                {
                    Fill(canvas, bounds, Color("#EDF4F0", SKColors.White));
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
                    SetPaint(SKColors.White, SKPaintStyle.Fill, 0);
                    canvas.DrawRect(SKRect.Create((float)width, (float)height), _paint);
                    chart.Draw(new FixedChartDrawing(this, canvas, new ChartRect(0, 0, width, height), monochrome: false),
                        width, height, CultureInfo.InvariantCulture);
                }
                else if (item.Kind == SlideObjectKind.Line)
                {
                    SetPaint(Color(item.Stroke ?? item.Color, SKColors.Black), SKPaintStyle.Stroke, 1.25f);
                    canvas.DrawLine(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom, _paint);
                }
                else
                {
                    if (item.Fill is { } fill)
                        Shape(SKPaintStyle.Fill, fill);
                    if (item.Stroke is { } stroke)
                        Shape(SKPaintStyle.Stroke, stroke);
                }
                if (item.Kind is not (SlideObjectKind.Image or SlideObjectKind.Table or SlideObjectKind.Chart or SlideObjectKind.Media) &&
                    (item.Text.Length != 0 || item.RichText is not null))
                    DrawSlideText(canvas, item);
                canvas.Restore();

                void Shape(SKPaintStyle style, string color)
                {
                    SetPaint(Color(color, SKColors.Black), style, 1);
                    if (item.Kind == SlideObjectKind.Ellipse)
                        canvas.DrawOval(bounds, _paint);
                    else
                        canvas.DrawRect(bounds, _paint);
                }
            }
        }

        private void DrawSlideText(SKCanvas canvas, SlideObject item)
        {
            var box = item.TextBox ?? SlideTextBox.DefaultFor(item.Kind);
            if (item.RichText is { } rich)
            {
                DrawRichSlideText(canvas, item, box, rich);
                return;
            }
            if (box.Columns > 1)
            {
                DrawRichSlideText(canvas, item, box, SlideRichText.FromPlainText(item.Text));
                return;
            }
            var bounds = box.ContentBounds(item.Bounds);
            bool grows = box.Fit == SlideTextFit.GrowShape;
            if ((!grows || box.Wrap) && bounds.Width <= 0 || !grows && bounds.Height <= 0)
                return;

            float points = (float)(item.PointSize * box.FontScale);
            var style = new TextPiece("", box.LatinFont ?? SlideTextBox.DefaultLatinFont, points, Color(item.Color, SKColors.Black), item.Bold);
            var metrics = Font(style, "A").Metrics;
            var (ascent, naturalHeight) = box.LineMetrics(points, -metrics.Ascent,
                -metrics.Ascent + metrics.Descent + Math.Max(0, metrics.Leading));
            float advance = (float)box.LineAdvance(naturalHeight);
            float top = (float)bounds.Y, width = (float)bounds.Width, height = (float)bounds.Height;
            var lines = Lines(SlideTextPieces(item.Text, style, box.EastAsianFont ?? SlideTextBox.DefaultEastAsianFont),
                box.Wrap ? width : float.PositiveInfinity, points);
            if (!grows && advance > 0)
                lines = lines.Take((int)Math.Min(int.MaxValue, Math.Ceiling(height / advance)));
            var measured = lines.ToArray();
            if (measured.Length == 0)
                return;

            float blockHeight = (float)naturalHeight + (measured.Length - 1) * advance;
            if (grows)
            {
                height = Math.Max(height, blockHeight);
                if (!box.Wrap)
                    width = Math.Max(width, measured.Max(line => line.Width));
            }

            float left = (float)bounds.X;
            canvas.ClipRect(SKRect.Create(left, top, width, height));
            top += (float)box.Offset(height, blockHeight);
            foreach (var line in measured)
            {
                DrawLine(canvas, line with { Ascent = (float)ascent }, left, top, width, item.Alignment);
                top += advance;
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

        private void DrawSlideTable(SKCanvas canvas, SlideTable table, LogicalBounds bounds)
        {
            var cells = table.Layout(bounds).ToArray();
            foreach (var cell in cells)
                if (cell.Cell.Fill is { } fill)
                {
                    SetPaint(Color(fill, SKColors.White));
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
                var lines = Lines([new TextPiece(cell.Cell.Text, cell.Cell.Font, points, Color(cell.Cell.Color, SKColors.Black),
                    cell.Cell.Bold, cell.Cell.Italic)], content.Width, points).ToArray();
                float free = Math.Max(0, content.Height - lines.Sum(line => line.Height));
                float top = content.Top + (cell.Cell.Anchor == SlideCellAnchor.Center ? free / 2 : cell.Cell.Anchor == SlideCellAnchor.Bottom ? free : 0);
                canvas.Save();
                canvas.ClipRect(rect);
                if (cell.TextRotation != 0)
                    canvas.RotateDegrees((float)cell.TextRotation, rect.MidX, rect.MidY);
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

            static SKRect Rectangle(LogicalBounds value) => SKRect.Create((float)value.X, (float)value.Y, (float)value.Width, (float)value.Height);

            void Edge(SlideTableBorder? edge, float x1, float y1, float x2, float y2)
            {
                if (edge is null)
                    return;
                SetPaint(Color(edge.Color, SKColors.Black), SKPaintStyle.Stroke, (float)edge.Width);
                canvas.DrawLine(x1, y1, x2, y2, _paint);
            }
        }

        private void DrawRaster(SKCanvas canvas, SKRect bounds, RasterAsset asset, ImageCrop? crop, SKPaint? paint = null)
        {
            if (!_images.TryGetValue(asset.Id, out var image))
            {
                if (_images.Count >= 8)
                {
                    var oldest = _images.First();
                    _images.Remove(oldest.Key);
                    oldest.Value.Dispose();
                }
                image = SKImage.FromEncodedData(asset.Bytes.ToArray()) ?? throw new InvalidDataException("无法解码图片资源。");
                _images.Add(asset.Id, image);
            }

            var source = crop is null ? new SKRect(0, 0, image.Width, image.Height) : new SKRect(
                (float)(crop.Left * image.Width), (float)(crop.Top * image.Height),
                (float)((1 - crop.Right) * image.Width), (float)((1 - crop.Bottom) * image.Height));
            canvas.DrawImage(image, source, bounds, new SKSamplingOptions(SKFilterMode.Linear), paint);
        }

        private static IEnumerable<TextPiece> ParagraphPieces(TextParagraph paragraph, ImmutableDictionary<Guid, RasterAsset> assets,
            float defaultSize, bool bold, bool measureFloating = false, IEnumerable<TextNoteEntry>? notes = null)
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

            TextPiece Piece(TextRun run, bool linked, int offset) => new(run.Text, run.Format.Font, (float?)run.Format.PointSize ?? defaultSize,
                Color(run.Format.Color, linked ? new SKColor(49, 95, 157) : new SKColor(27, 40, 35)),
                run.Format.Bold || bold, run.Format.Italic, run.Format.Underline || linked,
                (run.Picture ?? run.ContentControl?.Picture) is { } picture ? new InlinePicture(picture, assets[picture.AssetId]) : null, offset,
                SnapToGrid: run.Format.SnapToGrid, Equation: run.Equation, ContentControl: run.ContentControl);
        }

        private void DrawSingle(SKCanvas canvas, string text, float left, float top, float width, TextPiece style, ParagraphAlignment alignment = ParagraphAlignment.Left)
        {
            var first = Lines([style with { Text = text }], float.PositiveInfinity, style.Points).First();
            canvas.Save();
            canvas.ClipRect(SKRect.Create(left, top, width, first.Height));
            DrawLine(canvas, first, left, top, width, alignment);
            canvas.Restore();
        }

        private void DrawLine(SKCanvas canvas, TextLine line, float x, float y, float width, ParagraphAlignment alignment)
        {
            float free = Math.Max(0, width - line.Width);
            x += alignment == ParagraphAlignment.Center ? free / 2 : alignment == ParagraphAlignment.Right ? free : 0;
            float baseline = y + line.Ascent;
            float expansion = line.Expansion(alignment, free);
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
                    else canvas.DrawText(span.Text, x, baseline, SKTextAlign.Left, span.Font!, _paint);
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
                    line.Add(new GlyphPiece("", (float)frame.Width, null, SKColors.Transparent, false, picture with { Frame = frame },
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

        private void SetPaint(SKColor color, SKPaintStyle style = SKPaintStyle.Fill, float width = 0)
        {
            _paint.Color = color;
            _paint.Style = style;
            _paint.StrokeWidth = width;
        }
        private void Fill(SKCanvas canvas, SKRect rect, SKColor color) { SetPaint(color); canvas.DrawRect(rect, _paint); }
        private void Stroke(SKCanvas canvas, SKRect rect, SKColor color, float width) { SetPaint(color, SKPaintStyle.Stroke, width); canvas.DrawRect(rect, _paint); }
        private static SKColor Color(string? value, SKColor fallback) => value is not null && SKColor.TryParse(value, out var color) ? color : fallback;

        private record TextPiece(string Text, string? Family, float Points, SKColor Color, bool Bold = false, bool Italic = false, bool Underline = false,
            InlinePicture? Picture = null, int SourceStart = -1, Guid? NoteId = null, bool? SnapToGrid = null, TextEquation? Equation = null,
            TextContentControl? ContentControl = null);
        private record GlyphPiece(string Text, float Width, SKFont? Font, SKColor Color, bool Underline, InlinePicture? Picture = null,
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
        private readonly record struct ParagraphLine(TextLine Body, ParagraphAlignment Alignment, float Indent, TextLine? Label, float MarkerX, Guid ParagraphId)
        {
            internal float Ascent => Math.Max(Body.Ascent, Label?.Ascent ?? 0);
            internal float Height => Label is { } label
                ? Ascent + Math.Max(Body.Height - Body.Ascent, label.Height - label.Ascent)
                : Body.Height;
        }
    }
}
