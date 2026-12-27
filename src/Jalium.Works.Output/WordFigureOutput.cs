using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public sealed record WordFigurePlacement(TextFigure Figure, int Page, double X, double Y, LogicalBounds PageClip)
{
    public LogicalBounds Bounds => TextFigureGeometry.Bounds(Figure.Root, X, Y);
    public Guid? HitTest(double x, double y) => TextFigureGeometry.HitTest(Figure.Root, X, Y, x, y, PageClip);
}

public sealed record WordFigureHit(Guid FigureId, Guid ShapeId);

public sealed record WordFigureLayout(long Revision, int PageCount, ImmutableArray<WordFigurePlacement> Placements)
{
    public WordFigureHit? HitTest(int page, double x, double y)
    {
        foreach (var placed in Placements.Reverse().Where(item => item.Page == page)
            .OrderBy(item => item.Figure.Anchor.Wrap == TextPictureWrap.BehindText).ThenByDescending(item => item.Figure.Anchor.ZOrder))
            if (placed.HitTest(x, y) is { } child) return new(placed.Figure.Root.Id, child);
        return null;
    }
}

public static partial class DocumentOutput
{
    public static async Task<WordFigureLayout> LocateWordFiguresAsync(DocumentSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        if (snapshot.Document is not TextDocument text) throw new ArgumentException("仅文字文档支持图形定位。", nameof(snapshot));
        return await Task.Run(() =>
        {
            using var renderer = new PageRenderer(snapshot, cancellationToken);
            return renderer.LocateWordFigures(text);
        }, cancellationToken).ConfigureAwait(false);
    }

    private sealed partial class PageRenderer
    {
        internal WordFigureLayout LocateWordFigures(TextDocument text)
        {
            var figures = ImmutableArray.CreateBuilder<WordFigurePlacement>();
            var sections = text.GetSectionLayouts();
            int pages = LayoutText(null, text, sections, CountPagesForRunningText(text, sections), figureLocations: figures);
            return new(snapshot.Revision, pages, figures.ToImmutable());
        }

        private void PlaceWordFigures(FloatingWordPage page, IEnumerable<TextFigure> figures, PageSetup setup, int number,
            float columnLeft, float columnWidth, float paragraphTop, TextParagraphLayout layout)
        {
            var clip = new LogicalBounds(0, 0, setup.Width, setup.Height);
            foreach (var figure in figures)
            {
                token.ThrowIfCancellationRequested();
                var anchor = figure.Anchor;
                var horizontal = anchor.Horizontal switch
                {
                    TextPictureHorizontalReference.Page => (0d, setup.Width),
                    TextPictureHorizontalReference.Margin => (setup.Left, setup.Width - setup.Left - setup.Right),
                    TextPictureHorizontalReference.ParagraphContent => ParagraphPictureArea(layout, columnLeft, columnWidth),
                    _ => ((double)columnLeft, (double)columnWidth)
                };
                var vertical = anchor.Vertical switch
                {
                    TextPictureVerticalReference.Page => (0d, setup.Height),
                    TextPictureVerticalReference.Margin => (setup.Top, setup.Height - setup.Top - setup.Bottom),
                    _ => ((double)paragraphTop, 0d)
                };
                var frame = figure.Root.Frame;
                float x = Coordinate(horizontal, frame.Width, anchor.X, anchor.HorizontalAlignment);
                float y = Coordinate(vertical, frame.Height, anchor.Y, anchor.VerticalAlignment);
                var placed = new WordFigurePlacement(figure, number, x, y, clip);
                var bounds = placed.Bounds;
                page.Add(new(anchor, WordObjectBounds.FromSize((float)bounds.X, (float)bounds.Y,
                    (float)bounds.Width, (float)bounds.Height), Figure: placed, Owner: figure.AnchorParagraphId));
            }
        }

        private void DrawWordFigure(FixedPageCanvas canvas, WordFigurePlacement figure)
        {
            canvas.Save();
            canvas.ClipRect(FixedPageRect.Create((float)figure.PageClip.Width, (float)figure.PageClip.Height));
            foreach (var leaf in TextFigureGeometry.Flatten(figure.Figure.Root, figure.X, figure.Y))
            {
                token.ThrowIfCancellationRequested();
                var node = leaf.Node;
                canvas.Save();
                canvas.Transform(leaf.Transform);
                var frame = FixedPageRect.Create((float)node.Frame.Width, (float)node.Frame.Height);
                if (node.Ink is not null)
                {
                    var path = TextInk.Outline(node);
                    var outline = new FixedPathSegment[path.Length + 1];
                    for (int i = 0; i < path.Length; i++)
                        outline[i] = new(i == 0 ? FixedPathVerb.Move : FixedPathVerb.Line, path[i]);
                    outline[^1] = new(FixedPathVerb.Close, default);
                    canvas.DrawPath(outline, Color(node.Stroke!, FixedPageColor.Black), null);
                    canvas.Restore();
                    continue;
                }
                if (node.Chart is { } chart)
                {
                    canvas.ClipRect(frame);
                    Fill(canvas, frame, FixedPageColor.White);
                    chart.Draw(new FixedChartDrawing(new FixedWorksheetPageDrawing(this, canvas), new(0, 0, frame.Width, frame.Height), monochrome: false), frame.Width, frame.Height);
                    canvas.Restore();
                    continue;
                }
                if (node.Fill is { } fill) Paint(fill, null);
                if (node.Stroke is { } stroke) Paint(stroke, (float)node.StrokeWidth);
                if (node.Text.Length != 0)
                {
                    canvas.ClipRect(frame);
                    float x = Math.Min(7.2f, frame.Width * .15f), y = Math.Min(3.6f, frame.Height * .15f);
                    float width = Math.Max(1, frame.Width - 2 * x), points = (float)node.TextSize;
                    foreach (var line in Lines([new TextPiece(node.Text, null, points, FixedPageColor.Parse(node.TextColor, FixedPageColor.Black))], width, points))
                    {
                        if (y >= frame.Height) break;
                        DrawLine(canvas, line, x, y, width, node.TextAlignment);
                        y += line.Height;
                    }
                }
                canvas.Restore();

                void Paint(string color, float? width)
                {
                    var paint = new FixedPagePaint(Color(color, FixedPageColor.Black),
                        node.Kind == TextFigureKind.Connector ? width ?? (float)node.StrokeWidth : width, SlideSvgLineCap.Round);
                    if (node.Kind == TextFigureKind.Connector) canvas.DrawLine(0, 0, frame.Right, frame.Bottom, paint);
                    else if (node.Kind == TextFigureKind.Ellipse) canvas.DrawOval(frame, paint);
                    else canvas.DrawRect(frame, paint);
                }
            }
            canvas.Restore();
        }
    }
}
