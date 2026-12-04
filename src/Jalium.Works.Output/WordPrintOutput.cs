using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal readonly record struct WordPrintProjection(int Side, FixedPageRect Cell, float Left, float Top, float Scale)
{
    internal Matrix3x2 Transform => Matrix3x2.CreateScale(Scale) * Matrix3x2.CreateTranslation(Left, Top);

    internal FixedPageRect Place(FixedPageRect source) =>
        new(Left + source.Left * Scale, Top + source.Top * Scale,
            Left + source.Right * Scale, Top + source.Bottom * Scale);
}

public static partial class DocumentOutput
{
    internal static WordPreviewScene RecordWordPrintSide(DocumentSnapshot snapshot, CultureInfo culture,
        WordPrintProjection?[] projections, int side, double width, double height, PngBackground background, bool showRevisionMarks,
        CancellationToken token)
    {
        using var renderer = new PageRenderer(snapshot, token, culture: culture) { MarkWordRevisions = showRevisionMarks };
        var drawing = new FixedPageRecording(token);
        var paper = background == PngBackground.Transparent ? FixedPageColor.Transparent : FixedPageColor.White;
        renderer.DrawWordPrintSides(projections, number => number == side ? drawing : null, background);
        drawing.VerifyState();
        return new(drawing, width, height, paper);
    }

    internal static PdfArtifact RenderWordPrintPdf(DocumentSnapshot snapshot, CultureInfo culture, string title,
        WordPrintProjection?[] projections, ImmutableArray<LogicalBounds> paper, bool showRevisionMarks, CancellationToken token)
    {
        using var renderer = new PageRenderer(snapshot, token, culture: culture) { MarkWordRevisions = showRevisionMarks };
        return renderer.CreateWordPrintPdf(title, projections, paper);
    }

    private sealed partial class PageRenderer
    {
        internal bool MarkWordRevisions { private get; init; }

        internal PdfArtifact CreateWordPrintPdf(string title, WordPrintProjection?[] projections, ImmutableArray<LogicalBounds> paper)
        {
            using var stream = new MemoryStream();
            var writer = new NativePdfWriter(title, $"Document {snapshot.Document.Id:D}, revision {snapshot.Revision}");
            var fonts = new Dictionary<ManagedOpenTypeFace, NativePdfFont>();
            var images = new Dictionary<DecodedRaster, NativePdfImage>();
            var canvases = new PdfPageCanvas[paper.Length];
            for (int index = 0; index < paper.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var bounds = paper[index];
                var page = writer.AddPage(bounds.Width, bounds.Height);
                page.FillRectangle(new(0, 0, bounds.Width, bounds.Height), FixedPageColor.Pdf(FixedPageColor.White));
                canvases[index] = new(writer, page, index + 1, fonts, images, requireSubsets: false);
            }

            _wordPdfNavigation = WordPdfNavigation.Create((TextDocument)snapshot.Document);
            DrawWordPrintSides(projections, number => canvases[number - 1], PngBackground.Document);
            _wordPdfNavigation?.WriteTo(writer, printProjection: number => projections[number]);
            if (!writer.TryWrite(stream, 64 * 1024 * 1024, token))
                throw new InvalidDataException("固定版式 PDF 超出字体程序的支持范围。");
            return new(snapshot.Revision, paper.Length, stream.ToArray());
        }

        internal void DrawWordPrintSides(WordPrintProjection?[] projections,
            Func<int, FixedPageCanvas?> sideCanvas, PngBackground background)
        {
            int last = projections.Length - 1;
            while (last > 0 && (projections[last] is not { } placement || sideCanvas(placement.Side) is null)) last--;
            if (last == 0) return; // A padded booklet side can be entirely blank.

            FixedPageCanvas? current = null;
            var target = new PageTarget((source, width, height, color) =>
            {
                if (projections[source] is not { } placement || sideCanvas(placement.Side) is not { } canvas) return null;
                current = canvas;
                canvas.Save();
                canvas.ClipRect(placement.Cell);
                canvas.Transform(placement.Transform);
                var paper = FixedPageRect.Create((float)width, (float)height);
                canvas.ClipRect(paper);
                if (background == PngBackground.Document && color != FixedPageColor.White)
                    canvas.DrawRect(paper, new(color));
                return canvas;
            }, () =>
            {
                current!.Restore();
                current = null;
            }, _wordPdfNavigation is null ? last : null);

            // NUMPAGES and PAGE use the original document pagination, including omitted source pages.
            RenderText(target, (TextDocument)snapshot.Document, projections.Length - 1);
        }
    }
}
