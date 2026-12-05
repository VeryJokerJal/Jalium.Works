using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private readonly record struct WordParagraphFlow(TextParagraph Paragraph, TextParagraphLayout Layout, TextParagraphPagination Pagination,
            float Points, bool Bold, float Above, float Below, ImmutableArray<WordFlowFragment> Fragments);

        private readonly record struct WordBodyArea(float Left, float Width, float Top, float Bottom, float PictureHeight,
            TextDocumentGrid? Grid);

        private readonly record struct WordBodyLine(ParagraphLine Line, WordLineRegion Region);

        private readonly record struct WordBodyRow(WordBodyLine[] Lines, float Start, float Top, float Height, float Ascent, float End)
        {
            internal IEnumerable<Guid> Notes => Lines.SelectMany(part => part.Line.Body.Spans).Select(span => span.NoteId).OfType<Guid>();
        }

        // Equal-width regions retain measured lines through a page break, including any lines read ahead for widow control.
        private sealed class WordBodyLineBuffer : IDisposable
        {
            private readonly List<ParagraphLine> _buffer = [];
            private IEnumerator<ParagraphLine>? _source;
            private bool _finished;

            internal IEnumerable<ParagraphLine> Read(Func<IEnumerable<ParagraphLine>> source)
            {
                for (int index = 0; index < _buffer.Count; index++) yield return _buffer[index];
                if (_finished) yield break;
                _source ??= source().GetEnumerator();
                while (_source.MoveNext())
                {
                    var line = _source.Current;
                    _buffer.Add(line);
                    yield return line;
                }
                _finished = true;
                Dispose();
            }

            internal void Advance(int count) => _buffer.RemoveRange(0, count);

            public void Dispose()
            {
                _source?.Dispose();
                _source = null;
            }
        }

        private static WordParagraphFlow PrepareWordParagraph(WordParagraphContext context, TextParagraph paragraph)
        {
            (float Points, bool Bold, float Above, float Below) appearance = paragraph.Role switch
            {
                ParagraphRole.Title => (29, true, 0, 15),
                ParagraphRole.Heading => (18, true, 9, 7),
                ParagraphRole.Subheading => (14, true, 6, 5),
                ParagraphRole.Caption => (10, false, 2, 6.5f),
                _ => (11.5f, false, 0, 6)
            };
            var style = context.Styles.ForParagraph(paragraph);
            var layout = TextStyleResolver.Layout(paragraph, style, context.Numbering.GetValueOrDefault(paragraph.Id));
            var pagination = TextStyleResolver.Pagination(paragraph, style);
            float points = (float?)style.PointSize ?? appearance.Points;
            bool bold = style.Bold ?? appearance.Bold;
            var fragments = WordFlowFragments(ParagraphPieces(paragraph, context.Document.Assets, points,
                bold, style, context.Styles, measureFloating: true, notes: context.Notes[paragraph.Id], marks: context.Markup?.For(paragraph.Id)));
            return new(paragraph, layout, pagination, points, bold, (float?)layout.SpaceBefore ?? appearance.Above,
                (float?)layout.SpaceAfter ?? appearance.Below, [.. fragments]);
        }

        private IEnumerable<ParagraphLine> WordBodyLines(WordParagraphContext context, WordParagraphFlow flow, WordBodyArea area,
            IEnumerable<TextPiece> pieces, bool firstFragment, Func<float>? lineWidth = null) =>
            LayoutWordParagraph(context, flow.Paragraph, area.Width, flow.Points, flow.Bold, area.PictureHeight,
                area.Grid, lineWidth, pieces, firstFragment);

        private IEnumerable<WordBodyRow> MeasureWordBodyRows(WordParagraphContext context, WordParagraphFlow flow, WordBodyArea area,
            IEnumerable<TextPiece> pieces, float position, bool firstFragment, FloatingWordPage? page, bool atFullColumnStart,
            IEnumerable<ParagraphLine>? measured = null)
        {
            if (page is not { HasWrap: true })
            {
                var region = new WordLineRegion(area.Left, area.Width);
                foreach (var line in measured ?? WordBodyLines(context, flow, area, pieces, firstFragment))
                {
                    var row = Place([new(line, region)], line.Height, line.Ascent);
                    yield return row;
                    position = row.End;
                    atFullColumnStart = false;
                }
                yield break;
            }

            float largestFont = flow.Points, tallestPicture = 0;
            foreach (var piece in pieces)
            {
                largestFont = Math.Max(largestFont, piece.Points);
                if (piece.Picture?.Model is { Anchor: null } picture)
                    tallestPicture = Math.Max(tallestPicture, (float)picture.Layout(area.Width, area.PictureHeight).Height);
            }
            float estimate = Math.Max(largestFont * 1.55f + 1, tallestPicture + largestFont * .55f + 1);
            var regions = new List<WordLineRegion>(2);
            var parts = new List<WordBodyLine>(2);
            foreach (var line in WordBodyLines(context, flow, area, pieces, firstFragment, NextFragmentWidth))
            {
                parts.Add(new(line, regions[parts.Count]));
                if (parts.Count < regions.Count && !line.Body.EndsParagraph) continue;

                float ascent = parts.Max(part => part.Line.Ascent);
                float height = ascent + parts.Max(part => part.Line.Height - part.Line.Ascent);
                var row = Place(parts.ToArray(), height, ascent);
                yield return row;
                position = row.End;
                atFullColumnStart = false;
                parts.Clear();
            }

            float NextFragmentWidth()
            {
                if (parts.Count == 0)
                {
                    float start = position;
                    position = page.FindRegions(area.Left, area.Width, position, area.Bottom, estimate, regions);
                    if (position > start) atFullColumnStart = false;
                }
                return regions[parts.Count].Width;
            }

            WordBodyRow Place(WordBodyLine[] lines, float height, float ascent)
            {
                var grid = lines[0].Line.Leading?.Rule == TextLineSpacingRule.Exact ? null : area.Grid;
                var placement = GetWordLinePlacement(grid, flow.Paragraph.Typography, area.Top, position, height, ascent);
                if (atFullColumnStart && placement.Top > position && placement.Top + height > area.Bottom)
                    placement = new(position, height);
                return new(lines, position, placement.Top, height, ascent, position + placement.Advance);
            }
        }
    }
}
