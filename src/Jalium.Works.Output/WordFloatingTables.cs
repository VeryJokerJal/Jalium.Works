using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    internal static ImmutableArray<(double Height, bool TextFitsWidth)> MeasurePageRelativeWordTables(TextDocument document, CancellationToken token)
    {
        using var renderer = new PageRenderer(new(0, document), token);
        return renderer.MeasurePageRelativeWordTables(document);
    }

    private sealed partial class PageRenderer
    {
        private sealed record WordFloatingTableFlow(TextTableFloatingPosition Position, TextPictureAnchor Wrap,
            WordNestedTable Content, float Width);

        private sealed record WordFloatingTableCursor(WordFloatingTableFlow Flow, int Column, WordNestedCursor? Cursor = null);

        internal ImmutableArray<(double Height, bool TextFitsWidth)> MeasurePageRelativeWordTables(TextDocument document)
        {
            // These tables are generated against one paper size and positioned relative to the page.
            var context = new WordParagraphContext(document, TextNotes.Resolve(document).ToLookup(entry => entry.Note.ParagraphId));
            var result = ImmutableArray.CreateBuilder<(double Height, bool TextFitsWidth)>(document.Tables.Length);
            foreach (var table in document.Tables)
            {
                token.ThrowIfCancellationRequested();
                var flow = PrepareFloatingWordTable(context, table, (float)document.Page.Width, (float)document.Page.Height);
                bool fitsWidth = flow.Content.Groups.SelectMany(group => group.Rows).SelectMany(row => row.Cells).All(cell =>
                    cell.Items.All(item => item.Line is not { } line ||
                        line.Indent + line.Body.Width + line.RightIndent <= cell.TextWidth + .01));
                result.Add((flow.Content.TailHeights[0], fitsWidth));
            }
            return result.MoveToImmutable();
        }

        private WordFloatingTableFlow PrepareFloatingWordTable(WordParagraphContext context, TextTable table,
            float availableWidth, float bodyHeight)
        {
            var grid = new TextTableGrid(table);
            var edges = WordTableEdges(context, table, grid, availableWidth, bodyHeight);
            int headerRows = RepeatableWordTableRows(table, grid);
            var content = new WordNestedTable(table.Id, headerRows,
                MeasureWordTableGroups(context, table, grid, edges, bodyHeight, headerRows).ToArray());
            var position = table.FloatingPosition!;
            var wrap = new TextPictureAnchor(Wrap: TextPictureWrap.Square, DistanceLeft: position.DistanceLeft,
                DistanceTop: position.DistanceTop, DistanceRight: position.DistanceRight, DistanceBottom: position.DistanceBottom,
                AllowOverlap: position.AllowOverlap);
            return new(position, wrap, content, edges[^1]);
        }

        private static float WordTableCoordinate((float Start, float Length) reference, float size, double offset,
            TextTablePositionAlignment alignment, int page) => alignment switch
        {
            TextTablePositionAlignment.Start => reference.Start,
            TextTablePositionAlignment.Center => reference.Start + (reference.Length - size) / 2,
            TextTablePositionAlignment.End => reference.Start + reference.Length - size,
            TextTablePositionAlignment.Inside when (page & 1) == 0 => reference.Start + reference.Length - size,
            TextTablePositionAlignment.Outside when (page & 1) != 0 => reference.Start + reference.Length - size,
            TextTablePositionAlignment.Inside or TextTablePositionAlignment.Outside => reference.Start,
            _ => reference.Start + (float)offset
        };

        private static IEnumerable<Guid> FloatingWordTableNotes(IEnumerable<WordFloatingObject> objects) => objects
            .Where(item => item.Table is not null)
            .SelectMany(item => item.Table!.Rows)
            .SelectMany(row => WordTableNotes(row.Cells));
    }
}
