namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    internal static string CopyVerticalPdfText(IReadOnlyList<NativePdfTextGlyph> glyphs, CancellationToken token)
    {
        string text = ReadPdfGlyphText(OrderVerticalColumns(glyphs, token, out _), token, recoverParagraphs: false);
        return text.Length <= MaximumSearchPageCharacters ? text : throw NativePdfStructure.Invalid();
    }

    private static string ReadPdfGlyphText(IReadOnlyList<NativePdfTextGlyph> glyphs, CancellationToken token,
        bool recoverParagraphs)
    {
        var text = new RotatedPdfTextAccumulator(recoverParagraphs);
        foreach (var glyph in glyphs)
        {
            token.ThrowIfCancellationRequested();
            text.Add(glyph);
        }
        return text.Read();
    }

    private static IReadOnlyList<NativePdfTextGlyph> OrderVerticalColumns(IReadOnlyList<NativePdfTextGlyph> glyphs,
        CancellationToken token, out bool orderedByColumns)
    {
        orderedByColumns = false;
        if (glyphs.Count == 0) return glyphs;
        for (int i = 0; i < glyphs.Count; i++)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            var glyph = glyphs[i];
            double down = glyph.Start.Y - glyph.End.Y;
            double sideways = Math.Abs(glyph.End.X - glyph.Start.X);
            // Only infer a column order when the text direction agrees across the page.
            if (!glyph.IsVertical || down < -.01 || sideways > Math.Max(.01, down * .02))
                return glyphs;
        }
        orderedByColumns = true;
        if (glyphs.Count == 1) return glyphs;

        var order = Enumerable.Range(0, glyphs.Count).ToArray();
        Array.Sort(order, (left, right) => glyphs[right].Start.X.CompareTo(glyphs[left].Start.X));
        var byPosition = Comparer<int>.Create((left, right) =>
        {
            int topToBottom = glyphs[right].Start.Y.CompareTo(glyphs[left].Start.Y);
            return topToBottom != 0 ? topToBottom : left.CompareTo(right);
        });

        var result = new NativePdfTextGlyph[order.Length];
        int columnStart = 0;
        while (columnStart < order.Length)
        {
            token.ThrowIfCancellationRequested();
            var anchor = glyphs[order[columnStart]];
            int end = columnStart + 1;
            while (end < order.Length)
            {
                var glyph = glyphs[order[end]];
                double em = Math.Min(anchor.PointSize, glyph.PointSize);
                if (anchor.Start.X - glyph.Start.X > VerticalColumnTolerance(em)) break;
                end++;
            }
            Array.Sort(order, columnStart, end - columnStart, byPosition);
            for (int i = columnStart; i < end; i++)
                result[i] = glyphs[order[i]];
            columnStart = end;
        }
        return result;
    }

    private static double VerticalColumnTolerance(double em) => Math.Max(.25, em * .32);
}
