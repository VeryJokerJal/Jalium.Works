using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal readonly record struct WordInlineTableCell(Guid TableId, Guid CellId, CellAddress Address, FixedPageRect Bounds)
{
    internal bool Contains(double x, double y) => x >= Bounds.Left && x < Bounds.Right && y >= Bounds.Top && y < Bounds.Bottom;
}

internal sealed record WordInlineTableBand(float Top, float Height, FixedPageRecording Drawing, ImmutableArray<WordInlineTableCell> Cells);

internal sealed record WordInlineTableLayout(Guid Id, Guid? AfterParagraphId, float Width, float Height, ImmutableArray<WordInlineTableBand> Bands)
{
    internal int FirstBand(double y)
    {
        int first = 0, last = Bands.Length;
        while (first < last)
        {
            int middle = first + (last - first) / 2;
            var band = Bands[middle];
            if (band.Top + band.Height <= y) first = middle + 1;
            else last = middle;
        }
        return first;
    }

    internal WordInlineTableCell? CellAt(double x, double y)
    {
        if (x < 0 || y < 0 || x >= Width || y >= Height) return null;
        int index = FirstBand(y);
        if (index == Bands.Length) return null;
        var band = Bands[index];
        // A nested cell is drawn after its containing cell and owns the hit inside its bounds.
        for (int cell = band.Cells.Length - 1; cell >= 0; cell--)
            if (band.Cells[cell].Contains(x, y - band.Top)) return band.Cells[cell];
        return null;
    }
}

public static partial class DocumentOutput
{
    internal static ImmutableArray<WordInlineTableLayout> LayoutWordInlineTables(TextDocument document, double width,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!double.IsFinite(width) || width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (document.Tables.IsEmpty) return [];
        using var renderer = new PageRenderer(new(0, document), token);
        return renderer.LayoutInlineTables(document, width);
    }

    private sealed partial class PageRenderer
    {
        internal ImmutableArray<WordInlineTableLayout> LayoutInlineTables(TextDocument document, double availableWidth)
        {
            var context = new WordParagraphContext(document, TextNotes.Resolve(document).ToLookup(entry => entry.Note.ParagraphId),
                continuousTables: true);
            var sections = document.GetSectionLayouts();
            var result = ImmutableArray.CreateBuilder<WordInlineTableLayout>();
            int section = 0;
            AddTables(null);
            foreach (var paragraph in document.Paragraphs)
            {
                token.ThrowIfCancellationRequested();
                if (section < document.SectionBreaks.Length && document.SectionBreaks[section].AfterParagraphId == paragraph.Id)
                    section++;
                AddTables(paragraph.Id);
            }
            return result.ToImmutable();

            void AddTables(Guid? anchor)
            {
                foreach (var table in context.Tables.At(null, anchor))
                {
                    token.ThrowIfCancellationRequested();
                    var layout = sections[section];
                    var page = layout.Page;
                    double width = Math.Min(availableWidth, layout.Columns.GetColumns(page).Min(column => column.Width));
                    float height = (float)(page.Height - page.Top - page.Bottom);
                    var grid = new TextTableGrid(table);
                    var edges = WordTableEdges(context, table, grid, width, height);
                    var bands = ImmutableArray.CreateBuilder<WordInlineTableBand>();
                    float top = 0;
                    foreach (var band in MeasureContinuousTable(context, table, grid, edges, height))
                    {
                        var drawing = new FixedPageRecording(token);
                        var cells = ImmutableArray.CreateBuilder<WordInlineTableCell>();
                        RecordBand(band, drawing, cells, 0, 0);
                        drawing.VerifyState();
                        bands.Add(new(top, band.Height, drawing, cells.ToImmutable()));
                        top += band.Height;
                    }
                    result.Add(new(table.Id, anchor, edges[^1], top, bands.ToImmutable()));
                }
            }
        }

        private void RecordBand(WordNestedBand band, FixedPageCanvas canvas, ImmutableArray<WordInlineTableCell>.Builder hits, float x, float y)
        {
            foreach (var row in band.Rows)
                foreach (var slice in row.Cells)
                {
                    token.ThrowIfCancellationRequested();
                    var cell = slice.Cell;
                    float left = x + cell.X, top = y + row.Offset;
                    float height = slice.Height ?? row.Height;
                    hits.Add(new(band.Table, cell.CellId, cell.Range.Start, FixedPageRect.Create(left, top, cell.Width, height)));
                    BeginWordTableCell(canvas, left, top, cell.Width, height, cell.Fill, slice.TopEdge, slice.BottomEdge);
                    try
                    {
                        float textX = left + cell.LeftPadding, textY = top + slice.TextOffset;
                        for (int index = slice.Start; index < slice.End; index++)
                        {
                            var item = cell.Items[index];
                            if (item.Band is { } child) RecordBand(child, canvas, hits, textX, textY);
                            else if (item.Line is { } line) DrawWordParagraphFragment(canvas, line, textX, textY, cell.TextWidth, line.Ascent);
                            textY += item.Height;
                        }
                    }
                    finally { canvas.Restore(); }
                }
        }
    }
}
