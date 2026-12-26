using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal readonly record struct NativeWordGlyphGeometry(string Value, double X, double Baseline, double Advance);
internal sealed record NativeWordPageGeometry(double Width, double Height)
{
    internal List<NativeWordGlyphGeometry> Glyphs { get; } = [];
}

public static partial class DocumentOutput
{
    internal const string NativeWordPdfVersion = "works-positioned-word-pdf-1";
    internal const string NativeWordManagedPdfVersion = "works-managed-word-pdf-1";

    private static PdfArtifact? TryRenderManagedWordPdf(DocumentSnapshot snapshot, TextDocument document, string title,
        FixedPageFontCollector? fonts, ImmutableArray<FixedPageFontAsset> assets, CultureInfo? culture, CancellationToken token,
        bool archival = false)
    {
        var usage = fonts is null ? null : new FixedPageFontCollector();
        using var renderer = new PageRenderer(snapshot, token, culture: culture) { FontUsage = usage };
        var artifact = renderer.CreateManagedWordPdf(document, title, assets, archival);
        if (artifact is not null && usage is not null) fonts!.Merge(usage.Snapshot(), usage.IsComplete);
        return artifact;
    }

    private sealed partial class PageRenderer
    {
        private const int NativeWordCharacterLimit = 96_000;
        private const float WordTableBorderWidth = .45f;
        private const uint WordTableBorder = 0xffc7d6cb;

        internal PdfArtifact? CreateManagedWordPdf(TextDocument document, string title, ImmutableArray<FixedPageFontAsset> assets,
            bool archival = false)
        {
            if (!ManagedWordFonts.TryCreate(token, assets, out _managedWordFonts, culture: culture)) return null;
            try { return TryCreateNativeWordPdf(document, title, archival); }
            catch (ManagedWordFontUnavailableException) { return null; }
        }

        private PdfArtifact? TryCreateNativeWordPdf(TextDocument document, string title, bool archival = false)
        {
            bool managed = _managedWordFonts is not null;
            if (!TryGetNativeWordLayout(document, out var sections, out int remainingCharacters, managed))
                return null;
            int total = CountPagesForRunningText(document, sections);
            bool hasPictures = !document.PagePictures.IsEmpty || !document.Assets.IsEmpty || TextNavigation.Story(document)
                .Any(paragraph => paragraph.Runs.Any(run => (run.Picture ?? run.ContentControl?.Picture) is
                    { LinkTarget: not null } or { Svg: not null }));
            var pictures = managed && hasPictures ? new NativeWordPdfPictures(token) : null;
            var sink = new NativeTextPdfSink(title, $"Document {document.Id:D}, revision {snapshot.Revision}", managed, remainingCharacters,
                _managedWordFonts?.UsesRegisteredAssets ?? false, pictures, allowShapedText: managed);
            var navigation = WordPdfNavigation.Create(document);
            int pages = LayoutText(null, document, sections, total, nativeOutput: sink, navigation: navigation);
            if (sink.Failed) return null;
            using var output = new MemoryStream();
            if (!sink.TryWrite(output, token, archival, navigation)) return null;
            return new(snapshot.Revision, pages, output.ToArray())
            {
                RendererVersion = managed ? NativeWordManagedPdfVersion : NativeWordPdfVersion,
                WordGeometry = sink.Geometry
            };
        }

        private static bool TryGetNativeWordLayout(TextDocument document, out ImmutableArray<TextSectionLayout> sections,
            out int remainingCharacters, bool managed)
        {
            sections = default;
            remainingCharacters = 0;
            if (document.FontTable is not null || !document.Notes.IsEmpty || !document.Figures.IsEmpty ||
                !managed && (!document.PagePictures.IsEmpty || !document.Tables.IsEmpty || !document.Assets.IsEmpty))
                return false;
            int characterCount = 0;
            if (!EligibleParagraphs(document.Paragraphs, permitAnchors: true) ||
                !EligibleParagraphs(document.Tables.SelectMany(table => table.Rows).SelectMany(row => row.Cells)
                    .SelectMany(cell => cell.Paragraphs), permitAnchors: false))
                return false;

            sections = document.GetSectionLayouts();
            remainingCharacters = NativeWordCharacterLimit - characterCount;
            return !sections.Any(section => section.Decorations is not null ||
                section.LineNumbering is not null || section.Columns.Separator);

            bool EligibleParagraphs(IEnumerable<TextParagraph> paragraphs, bool permitAnchors)
            {
                foreach (var paragraph in paragraphs)
                {
                    if (!managed && paragraph.Numbering is not null || !paragraph.Fields.IsEmpty)
                        return false;
                    foreach (var run in paragraph.Runs)
                    {
                        if (run.Text.Length > NativeWordCharacterLimit - characterCount ||
                            run.Picture is { } picture && (!managed || !permitAnchors && picture.Anchor is not null) ||
                            run.Equation is not null || run.ContentControl is not null || !managed && NeedsComplexTextLayout(run.Text))
                            return false;
                        characterCount += run.Text.Length;
                    }
                }
                return true;
            }
        }

        private int CountPagesForRunningText(TextDocument document, ImmutableArray<TextSectionLayout> sections)
        {
            if (!sections.Any(section => section.HeaderFooter?.NeedsPageCount == true)) return 0;
            int count = LayoutText(null, document, sections, 0);
            if (!sections.Any(section => section.HeaderFooter?.Bands().Any(band =>
                band.HasFormattedParagraphs && band.GetParts().Any(part => part.Kind == RunningField.PageCount)) == true))
                return count;
            var seen = new HashSet<int>();
            while (seen.Count < 8 && seen.Add(count))
            {
                int actual = LayoutText(null, document, sections, count);
                if (actual == count) return count;
                count = actual;
            }
            throw new InvalidDataException("页眉页脚的总页数字段与页面布局无法稳定。请为该字段留出更多宽度。");
        }

        private static bool HasWordColorGlyphs(ManagedOpenTypeFace face) =>
            !face.GetTable(0x434F4C52).IsEmpty || !face.GetTable(0x43424454).IsEmpty ||
            !face.GetTable(0x73626978).IsEmpty || !face.GetTable(0x53564720).IsEmpty;

        private static FixedPathSegment[] WordTableCellPath(float x, float y, float width, float height) =>
        [
            new(FixedPathVerb.Move, new(x, y)), new(FixedPathVerb.Line, new(x + width, y)),
            new(FixedPathVerb.Line, new(x + width, y + height)), new(FixedPathVerb.Line, new(x, y + height)),
            new(FixedPathVerb.Close, new(x, y))
        ];

        private static FixedPathSegment[] WordTableBorderPath(float x, float y, float width, float height, bool top, bool bottom)
        {
            if (top && bottom) return WordTableCellPath(x, y, width, height);
            float right = x + width, low = y + height;
            if (top || bottom)
            {
                float edge = top ? y : low, open = top ? low : y;
                return [new(FixedPathVerb.Move, new(x, open)), new(FixedPathVerb.Line, new(x, edge)),
                    new(FixedPathVerb.Line, new(right, edge)), new(FixedPathVerb.Line, new(right, open))];
            }
            return [new(FixedPathVerb.Move, new(x, y)), new(FixedPathVerb.Line, new(x, low)),
                new(FixedPathVerb.Move, new(right, y)), new(FixedPathVerb.Line, new(right, low))];
        }

        private interface IWordPageOutput
        {
            int? LastPage => null;
            bool Failed { get; }
            bool TryReserveText(string text);
            void BeginPage(int number, double width, double height, uint background);
            void DrawTableCell(WordTableCellPaint paint);
            void BeginTableHeaderRepeat() { }
            void EndTableHeaderRepeat() { }
            void DrawFloatingPictures(FloatingWordPage floating);
            void DrawTabBar(float x, float top, float bottom);
            void DrawLine(TextLine line, float x, float y, float width, ParagraphAlignment alignment,
                float clipLeft, float clipTop, float clipWidth, float clipBottom);
        }

        private sealed class NativeTextPdfSink(string title, string subject, bool capturesGeometry, int remainingCharacters,
            bool requireFontSubsets = false, NativeWordPdfPictures? wordPictures = null, bool allowShapedText = true,
            bool trimClippedGlyphs = false) : IWordPageOutput
        {
            private const int FontByteBudget = 8 * 1024 * 1024;
            private const int MaximumTableCellFragments = 8_192;
            private readonly NativePdfWriter _writer = new(title, subject);
            private readonly Dictionary<ManagedOpenTypeFace, NativePdfFont> _managedFonts = [];
            private Action<InlinePicture, float, float>? _drawWordPicture;
            private int _tableCells, _bodyStart;
            private bool _repeatedHeader;
            private PdfArtifactGlyphs? _artifactGlyphs;
            internal List<NativeWordPageGeometry>? Geometry { get; } = capturesGeometry ? [] : null;
            private NativePdfPage? _page;
            internal NativePdfPage Page => _page ?? throw new InvalidOperationException("The output page has not started.");

            public bool Failed { get; private set; }

            bool IWordPageOutput.TryReserveText(string text) => TryReserveText(text);

            internal bool TryReserveText(string text)
            {
                if (Failed) return false;
                if (_repeatedHeader) return true;
                if (text.Length > remainingCharacters || !allowShapedText && NeedsComplexTextLayout(text))
                {
                    Failed = true;
                    return false;
                }
                remainingCharacters -= text.Length;
                return true;
            }

            public void BeginPage(int number, double width, double height, uint background)
            {
                if (Failed) return;
                _page = _writer.AddPage(width, height);
                _page.FillRectangle(new(0, 0, width, height), FixedPageColor.Pdf(background));
                _bodyStart = _page.CommandOffset;
                Geometry?.Add(new(PdfNumber(width), PdfNumber(height)));
            }

            public void DrawFloatingPictures(FloatingWordPage floating)
            {
                if (Failed || wordPictures is null) return;
                var page = Page;
                int behindStart = page.CommandOffset;
                Draw(behind: true);
                page.MoveTrailingLayer(behindStart, _bodyStart);
                Draw(behind: false);

                void Draw(bool behind)
                {
                    foreach (var item in floating.InPaintOrder(behind))
                        if (item.Picture is { } picture) wordPictures.Draw(page, picture, item.Bounds.Left, item.Bounds.Top);
                }
            }

            public void DrawTableCell(WordTableCellPaint paint)
            {
                var bounds = paint.Bounds;
                if (Failed || bounds.Width <= 0 || bounds.Height <= 0) return;
                if (++_tableCells > MaximumTableCellFragments)
                {
                    Failed = true;
                    return;
                }
                Page.FillRectangle(new(bounds.Left, bounds.Top, bounds.Width, bounds.Height), FixedPageColor.Pdf(paint.Fill));
                if (paint.Borders is not { } borders)
                {
                    Page.Stroke(NativePdfPath.FromSegments(WordTableBorderPath(bounds.Left, bounds.Top, bounds.Width, bounds.Height,
                        paint.TopEdge, paint.BottomEdge)), FixedPageColor.Pdf(WordTableBorder), WordTableBorderWidth);
                    return;
                }

                foreach (var mark in borders)
                {
                    if (mark.Clip is { } clip)
                    {
                        Page.Save();
                        Page.Clip(NativePdfPath.FromSegments(WordTableCellPath(clip.Left, clip.Top, clip.Width, clip.Height)));
                    }
                    Page.Stroke(NativePdfPath.FromSegments(mark.Path), FixedPageColor.Pdf(mark.Stroke.Argb), mark.Stroke.Width,
                        (int)mark.Stroke.Cap, (int)mark.Stroke.Join, mark.Stroke.Miter);
                    if (mark.Clip is not null) Page.Restore();
                }
            }

            public void BeginTableHeaderRepeat() => _repeatedHeader = true;
            public void EndTableHeaderRepeat() => _repeatedHeader = false;

            public void DrawTabBar(float x, float top, float bottom)
            {
                if (!Failed && bottom > top)
                    Page.FillRectangle(new(x - .3f, top, .6f, bottom - top), FixedPageColor.Pdf(0xff4d5f55));
            }

            public void DrawLine(TextLine line, float x, float y, float width, ParagraphAlignment alignment,
                float clipLeft, float clipTop, float clipWidth, float clipBottom) =>
                DrawLine(line, x, y, width, alignment, clipLeft, clipTop, clipWidth, clipBottom,
                    wordPictures is null ? null : _drawWordPicture ??= DrawWordPicture);

            private void DrawWordPicture(InlinePicture picture, float x, float y) => wordPictures!.Draw(Page, picture, x, y);

            internal void DrawLine(TextLine line, float x, float y, float width, ParagraphAlignment alignment,
                float clipLeft, float clipTop, float clipWidth, float clipBottom, Action<InlinePicture, float, float>? drawPicture)
            {
                if (Failed || _page is not { } page || clipBottom <= clipTop || clipWidth <= 0) return;
                var complex = line.Complex;
                if (complex is not null && !allowShapedText)
                {
                    Failed = true;
                    return;
                }
                (float left, float baseline, float expansion) = LineOrigin(line, x, y, width, alignment);
                float origin = left;
                var offsets = complex?.Offsets(expansion);
                var clip = new GlyphClip(clipLeft, clipTop, clipLeft + clipWidth, clipBottom);
                var spans = new List<PositionedSpan>(line.Spans.Count);
                bool hasVisibleInk = false;
                for (int index = 0; index < line.Spans.Count; index++)
                {
                    var span = line.Spans[index];
                    float spanLeft = offsets is null ? left : left + offsets[index];
                    if (span.Equation is not null || span.NoteId is not null || span.Picture is not null && drawPicture is null)
                    {
                        Failed = true;
                        return;
                    }
                    if (span.Picture is not null || span.Text == "\t")
                        spans.Add(new(span, null, 0, spanLeft, [], false, false, null));
                    else if (span.Text.Length != 0)
                    {
                        if (PlaceSpan(span, spanLeft + span.ReadingInset, baseline + span.BaselineShift, clip, complex?.Clusters[index].Glyphs) is not { } positioned)
                        {
                            Failed = true;
                            return;
                        }
                        spans.Add(positioned);
                        hasVisibleInk |= positioned.VisibleInk;
                    }
                    if (offsets is null) left += span.Advance(expansion);
                }
                page.Save();
                try
                {
                    page.Clip(new NativePdfPath().MoveTo(clip.Left, clip.Top).LineTo(clip.Right, clip.Top)
                        .LineTo(clip.Right, clip.Bottom).LineTo(clip.Left, clip.Bottom).Close());
                    foreach (var mark in WordHighlights(line, origin, baseline, expansion))
                        page.FillRectangle(new(mark.Bounds.Left, mark.Bounds.Top, mark.Bounds.Width, mark.Bounds.Height), FixedPageColor.Pdf(mark.Color));
                    foreach (var mark in WordEmphasis(line, origin, baseline, expansion))
                        page.Fill(NativePdfPath.FromSegments(mark.Path), FixedPageColor.Pdf(mark.Color));
                    foreach (var (letter, at, readingBaseline) in WordReadings(line, origin, baseline, expansion))
                    {
                        if (letter.Font?.Managed is not { } readingFont ||
                            PlaceManaged(readingFont, letter.Text, at, readingBaseline) is not { } glyphs)
                        {
                            Failed = true;
                            return;
                        }
                        (_artifactGlyphs ??= new()).Draw(page, readingFont, glyphs, letter.Color);
                    }
                    bool includeSpaces = hasVisibleInk || baseline >= clip.Top && baseline <= clip.Bottom;
                    foreach (var span in spans)
                    {
                        if (span.Span.Picture is { } picture)
                            drawPicture!(picture, span.Left, baseline - (float)picture.Frame.Height);
                        else if (span.Span.Text == "\t")
                            foreach (var mark in WordTabMarks(span.Span, span.Left, baseline))
                                page.FillRectangle(new(mark.Left, mark.Top, mark.Width, mark.Height), FixedPageColor.Pdf(span.Span.Color));
                        else DrawSpan(page, span, baseline + span.Span.BaselineShift, includeSpaces);
                    }
                }
                finally { page.Restore(); }
            }

            private PositionedSpan? PlaceSpan(GlyphPiece span, float left, float baseline, GlyphClip clip,
                PositionedGlyph[]? shaped)
            {
                if (span.Font?.Managed is not { } managed || ResolveFont(managed.Face) is not { } native)
                    return null;
                NativePdfGlyph[]? glyphs;
                string? actualText = null;
                if (shaped is null) glyphs = PlaceManaged(managed, span.Text, left, baseline);
                else
                {
                    if (span.Text.Length > 128 || shaped.Length == 0) return null;
                    glyphs = PlaceShaped(shaped, span.Text, left, baseline);
                    if (glyphs.Length > 1 || glyphs[0].Y != baseline) actualText = span.Text;
                }
                if (glyphs is null || glyphs.Any(glyph => glyph.Id == 0) || !TryMeasureVisibility(ref glyphs, native, managed.Points, clip,
                    trimClippedGlyphs && actualText is null, out bool ink, out bool space))
                    return null;
                return new(span, native, managed.Points, left, glyphs, ink, space, actualText);
            }

            internal static NativePdfGlyph[] PlaceShaped(PositionedGlyph[] shaped, string text, float left, float baseline)
            {
                // Give the logical cluster to its base glyph so text selection starts on the letter.
                int primary = Math.Max(0, Array.FindIndex(shaped, static glyph => glyph.Advance > 0));
                var glyphs = new NativePdfGlyph[shaped.Length];
                var baseGlyph = shaped[primary];
                glyphs[0] = new(baseGlyph.Id, left + baseGlyph.Position.X, baseline + baseGlyph.Position.Y, text);
                for (int index = 0, next = 1; index < shaped.Length; index++)
                {
                    if (index == primary) continue;
                    var glyph = shaped[index];
                    glyphs[next++] = new(glyph.Id, left + glyph.Position.X, baseline + glyph.Position.Y, null);
                }
                return glyphs;
            }

            private void DrawSpan(NativePdfPage page, PositionedSpan positioned, float baseline, bool includeSpaces)
            {
                var (span, font, points, left, glyphs, ink, space, actualText) = positioned;
                var color = FixedPageColor.Pdf(span.Color);
                if (_repeatedHeader)
                {
                    if (ink && span.Font?.Managed is { } managed)
                        (_artifactGlyphs ??= new()).Draw(page, managed, glyphs, span.Color);
                }
                else if (ink || space && includeSpaces)
                {
                    page.DrawGlyphRun(font!, points, glyphs, color, actualText, actualText is null ? null : baseline);
                    if (Geometry is { } geometry)
                    {
                        var current = geometry[^1];
                        double size = PdfNumber(points);
                        foreach (var glyph in glyphs)
                        {
                            if (glyph.LogicalText is not { } text) continue;
                            double y = actualText is null ? glyph.Y : baseline;
                            current.Glyphs.Add(new(text, PdfNumber(glyph.X), current.Height - PdfNumber(y),
                                PdfNumber(font!.Width(glyph.Id)) * size / 1000));
                        }
                    }
                }
                if (span.Underline)
                {
                    float edge = baseline + 1.5f;
                    page.Stroke(new NativePdfPath().MoveTo(left, edge).LineTo(left + span.Width, edge), color, 0);
                }
            }

            private static bool TryMeasureVisibility(ref NativePdfGlyph[] glyphs, NativePdfFont font, float points,
                GlyphClip clip, bool trim, out bool visibleInk, out bool space)
            {
                visibleInk = space = false;
                bool hiddenInk = false;
                double scale = (double)points / font.UnitsPerEm;
                foreach (var glyph in glyphs)
                {
                    var (hasInk, visible) = GlyphVisibility(glyph);
                    if (hasInk)
                    {
                        visibleInk |= visible;
                        hiddenInk |= !visible;
                        if (visibleInk && hiddenInk && !trim) return false;
                    }
                    else space |= visible;
                }
                space &= !hiddenInk && !visibleInk;
                if (visibleInk && hiddenInk)
                    glyphs = Array.FindAll(glyphs, glyph => GlyphVisibility(glyph).Visible);
                return true;

                (bool HasInk, bool Visible) GlyphVisibility(NativePdfGlyph glyph)
                {
                    if (font.InkBounds(glyph.Id) is not { } ink || ink.XMax == ink.XMin || ink.YMax == ink.YMin)
                        return (false, glyph.X >= clip.Left && glyph.X < clip.Right);
                    return (true, glyph.X + ink.XMax * scale > clip.Left && glyph.X + ink.XMin * scale < clip.Right &&
                        glyph.Y - ink.YMin * scale > clip.Top && glyph.Y - ink.YMax * scale < clip.Bottom);
                }
            }

            private readonly record struct GlyphClip(double Left, double Top, double Right, double Bottom);
            private readonly record struct PositionedSpan(GlyphPiece Span, NativePdfFont? Font, float Points, float Left,
                NativePdfGlyph[] Glyphs, bool VisibleInk, bool Space, string? ActualText);

            private static NativePdfGlyph[]? PlaceManaged(ManagedOpenTypeFont font, string text, float left, float baseline)
            {
                if (!font.TryPlace(text, out var run)) return null;
                var placed = new NativePdfGlyph[run.Glyphs.Length];
                for (int index = 0; index < placed.Length; index++)
                {
                    var glyph = run.Glyphs[index];
                    placed[index] = new(glyph.Id, left + glyph.X, baseline, text.Substring(glyph.OffsetUtf16, glyph.LengthUtf16));
                }
                return placed;
            }

            private NativePdfFont? ResolveFont(ManagedOpenTypeFace face)
            {
                if (_managedFonts.TryGetValue(face, out var font)) return font;
                if (HasWordColorGlyphs(face)) return null;
                try { font = new NativePdfFont(face, requireFontSubsets); }
                catch (NotSupportedException) { return null; }
                _managedFonts.Add(face, font);
                return font;
            }

            private static double PdfNumber(double points) => double.Parse(NativePdfSyntax.Number(points), CultureInfo.InvariantCulture);
            internal bool TryWrite(Stream output, CancellationToken cancellationToken, bool archival = false, WordPdfNavigation? navigation = null)
            {
                navigation?.WriteTo(_writer);
                return _writer.TryWrite(output, FontByteBudget, cancellationToken, archival);
            }
        }

        private sealed class NativeWordPdfPictures(CancellationToken token)
        {
            private readonly Dictionary<(Guid Asset, ImageWindow Window, PictureColorAdjustments Colors), NativePdfImage> _images = [];
            private long _pixels;

            internal void Draw(NativePdfPage page, InlinePicture picture, float x, float y)
            {
                token.ThrowIfCancellationRequested();
                byte opacity = picture.Model.Alpha;
                if (opacity == 0) return;
                var frame = picture.Frame;
                float width = (float)frame.ImageWidth, height = (float)frame.ImageHeight;
                float centerX = x + (float)frame.Width / 2, centerY = y + (float)frame.Height / 2;
                double left = centerX - width / 2, top = centerY - height / 2;
                double rotation = picture.Model.Rotation % 360;
                var colors = picture.Model.ColorAdjustments.GetValueOrDefault();
                if (picture.Model.Svg is { } svg &&
                    PicturePaths(svg.Drawing, new(left, top, width, height), picture.Model.Crop, colors) is { } paths)
                {
                    page.Save();
                    try
                    {
                        Rotate();
                        ClipFrame();
                        GraphicsSlidePdf.DrawPaths(page, paths, new(left, top, width, height), opacity);
                    }
                    finally { page.Restore(); }
                    return;
                }
                if (picture.Asset is not { } asset)
                {
                    var interior = WordPicturePlaceholderInterior(FixedPageRect.Create((float)left, (float)top, width, height));
                    page.Save();
                    try
                    {
                        Rotate();
                        page.FillRectangle(new(left, top, width, height), FixedPageColor.Pdf(WordPicturePlaceholderEdge));
                        page.FillRectangle(new(interior.Left, interior.Top, interior.Width, interior.Height), FixedPageColor.Pdf(WordPicturePlaceholderFill));
                    }
                    finally { page.Restore(); }
                    return;
                }
                var crop = picture.Model.Crop;
                double sourceLeft = (float)((crop?.Left ?? 0) * asset.PixelWidth);
                double sourceTop = (float)((crop?.Top ?? 0) * asset.PixelHeight);
                double sourceRight = (float)((1 - (crop?.Right ?? 0)) * asset.PixelWidth);
                double sourceBottom = (float)((1 - (crop?.Bottom ?? 0)) * asset.PixelHeight);
                if (!(sourceRight > sourceLeft && sourceBottom > sourceTop))
                    throw new ManagedWordFontUnavailableException();

                // Keep only source pixels that can contribute to the cropped picture.
                int firstColumn = (int)Math.Floor(sourceLeft), firstRow = (int)Math.Floor(sourceTop);
                var window = new ImageWindow(firstColumn, firstRow,
                    (int)Math.Ceiling(sourceRight) - firstColumn, (int)Math.Ceiling(sourceBottom) - firstRow);
                double scaleX = width / (sourceRight - sourceLeft), scaleY = height / (sourceBottom - sourceTop);
                var bounds = new NativePdfRect(left - (sourceLeft - window.Left) * scaleX, top - (sourceTop - window.Top) * scaleY,
                    window.Width * scaleX, window.Height * scaleY);
                try { NativePdfSyntax.ValidateRectangle(bounds); }
                catch (ArgumentOutOfRangeException) { throw new ManagedWordFontUnavailableException(); }
                var image = ReadImage(asset, window, colors);
                page.Save();
                try
                {
                    Rotate();
                    if (crop is not null) ClipFrame();
                    page.DrawImage(image, bounds, opacity);
                }
                finally { page.Restore(); }

                void ClipFrame() => page.Clip(new NativePdfPath().MoveTo(left, top).LineTo(left + width, top)
                    .LineTo(left + width, top + height).LineTo(left, top + height).Close());

                void Rotate()
                {
                    if (rotation != 0)
                        page.Transform(Matrix3x2.CreateRotation((float)(rotation * Math.PI / 180), new(centerX, centerY)));
                }
            }

            private NativePdfImage ReadImage(RasterAsset asset, ImageWindow window, PictureColorAdjustments colors)
            {
                var key = (asset.Id, window, colors);
                if (_images.TryGetValue(key, out var existing)) return existing;
                long pixels = (long)asset.PixelWidth * asset.PixelHeight;
                if (pixels > RasterAsset.MaximumPixelCount - _pixels) throw new ManagedWordFontUnavailableException();
                int? jpegTransform = null;
                if (asset.Format == RasterFormat.Jpeg)
                {
                    if (!RasterAssetDecoder.TryGetJpegColorTransform(asset, out int transform))
                        throw new ManagedWordFontUnavailableException();
                    jpegTransform = transform;
                }
                else if (!RasterAssetDecoder.CanDecodePngAsSrgb(asset)) throw new ManagedWordFontUnavailableException();

                DecodedRaster decoded;
                try { decoded = RasterAssetDecoder.Decode(asset); }
                catch (Exception error) when (error is InvalidDataException or NotSupportedException)
                {
                    throw new ManagedWordFontUnavailableException();
                }
                token.ThrowIfCancellationRequested();
                bool fullImage = window.Width == decoded.Width && window.Height == decoded.Height;
                NativePdfImage image;
                if (fullImage && jpegTransform is { } mode && colors.IsIdentity)
                    image = new NativePdfImage(asset.PixelWidth, asset.PixelHeight, asset.Bytes.AsSpan(), mode);
                else
                {
                    byte[] pixelsForPdf = fullImage ? decoded.Pixels : CropPixels(decoded, window);
                    if (!colors.IsIdentity) new PictureColorTransform(colors).Apply(pixelsForPdf, cancellationToken: token);
                    image = new NativePdfImage(window.Width, window.Height, pixelsForPdf);
                }
                _images.Add(key, image);
                _pixels += pixels;
                return image;
            }

            private byte[] CropPixels(DecodedRaster image, ImageWindow window)
            {
                int rowBytes = window.Width * 4;
                byte[] pixels = GC.AllocateUninitializedArray<byte>(rowBytes * window.Height);
                for (int row = 0; row < window.Height; row++)
                {
                    if ((row & 255) == 0) token.ThrowIfCancellationRequested();
                    int source = ((window.Top + row) * image.Width + window.Left) * 4;
                    image.Pixels.AsSpan(source, rowBytes).CopyTo(pixels.AsSpan(row * rowBytes));
                }
                return pixels;
            }

            private readonly record struct ImageWindow(int Left, int Top, int Width, int Height);
        }
    }
}
