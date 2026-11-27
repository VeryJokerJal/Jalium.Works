using System.Collections.Immutable;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    internal static ImmutableArray<double> MeasureWordTableColumns(TextDocument document, TextTable table,
        double? availableWidth = null, FixedPageSettings? settings = null, CancellationToken cancellationToken = default)
    {
        if (availableWidth is { } width && (!double.IsFinite(width) || width <= 0 || width > 14_400))
            throw new ArgumentOutOfRangeException(nameof(availableWidth));
        cancellationToken.ThrowIfCancellationRequested();
        var layouts = document.GetSectionLayouts();
        int sectionIndex = 0;
        if (table.AfterParagraphId is { } anchor)
            foreach (var paragraph in document.Paragraphs)
            {
                if (sectionIndex < document.SectionBreaks.Length && document.SectionBreaks[sectionIndex].AfterParagraphId == paragraph.Id)
                    sectionIndex++;
                if (paragraph.Id == anchor) break;
            }
        var section = layouts[sectionIndex];
        double limit = availableWidth ?? section.Columns.GetColumns(section.Page).Min(column => column.Width);
        float height = (float)(section.Page.Height - section.Page.Top - section.Page.Bottom);
        settings ??= FixedPageSettings.Capture();
        using var renderer = new PageRenderer(new(0, document), cancellationToken, settings.CalculationTime, culture: settings.GetCulture())
        {
            FontAssets = settings.FontAssets
        };
        return renderer.MeasureWordTableColumns(document, table, limit, height);
    }

    private sealed partial class PageRenderer
    {
        private Dictionary<(Guid Table, double Width, float Height), ImmutableArray<double>>? _measuredTableColumns;

        internal ImmutableArray<double> MeasureWordTableColumns(TextDocument document, TextTable table, double available, float bodyHeight)
        {
            if (table.Layout == TextTableLayout.Fixed) return ResolveFixedTableColumns(table, available);
            var context = new WordParagraphContext(document, TextNotes.Resolve(document).ToLookup(entry => entry.Note.ParagraphId));
            var grid = new TextTableGrid(table);
            if (ManagedWordFonts.TryCreate(token, FontAssets, out _managedWordFonts, culture: culture))
            {
                try { return ResolveWordTableColumns(context, table, grid, available, bodyHeight); }
                catch (ManagedWordFontUnavailableException) { _managedWordFonts = null; }
            }
            RegisterFontAssets();
            return ResolveWordTableColumns(context, table, grid, available, bodyHeight);
        }

        private ImmutableArray<double> ResolveWordTableColumns(WordParagraphContext context, TextTable table, TextTableGrid grid,
            double available, float bodyHeight)
        {
            if (table.Layout == TextTableLayout.Fixed) return ResolveFixedTableColumns(table, available);
            var cache = _measuredTableColumns ??= [];
            var key = (table.Id, available, bodyHeight);
            if (!cache.TryGetValue(key, out var widths))
            {
                widths = MeasureFittedTableColumns(context, table, grid, available, bodyHeight);
                cache.Add(key, widths);
            }
            return widths;
        }

        private ImmutableArray<double> MeasureFittedTableColumns(WordParagraphContext context, TextTable table, TextTableGrid grid,
            double available, float bodyHeight)
        {
            int columns = table.ColumnWidths.Length;
            double? requested = table.PreferredWidth?.InPoints(available);
            double preferredReference = Math.Min(available, requested ?? available);
            var constraints = new TableColumnDemand[columns, columns];
            foreach (var slot in grid.Owners())
            {
                token.ThrowIfCancellationRequested();
                var row = table.Rows[slot.Row];
                var margins = TextTableMargins.Resolve(slot.Cell.Margins, row.CellMargins, table.CellMargins);
                double padding = Math.Min(available, margins.Left.GetValueOrDefault() + margins.Right.GetValueOrDefault());
                float pictureHeight = Math.Max(1, bodyHeight - (float)(margins.Top.GetValueOrDefault() + margins.Bottom.GetValueOrDefault()) - 24);
                double narrow = 1, natural = 1, atomic = 1;
                foreach (var paragraph in slot.Cell.Paragraphs)
                    foreach (var line in LayoutWordParagraph(context, paragraph, float.PositiveInfinity, 10.75f, row.Header, pictureHeight))
                    {
                        double label = line.Label is { } marker ? line.MarkerX + marker.Width : 0;
                        narrow = Math.Max(narrow, Math.Max(label, line.Indent + MeasureWordTableUnbroken(line.Body)));
                        natural = Math.Max(natural, Math.Max(label, line.Indent + line.Body.Width));
                        foreach (var piece in line.Body.Spans)
                            atomic = Math.Max(atomic, Math.Min(piece.Width, (piece.Font?.Size ?? 12) * 1.4));
                    }
                int first = slot.Range.Left, last = slot.Range.Right;
                double hint = slot.Cell.PreferredWidth?.InPoints(preferredReference) ?? 0;
                var measured = new TableColumnDemand(AtMostAvailable(atomic + padding), AtMostAvailable(narrow + padding),
                    Math.Max(AtMostAvailable(natural + padding), Math.Min(available, hint)));
                var previous = constraints[first, last];
                constraints[first, last] = new(Math.Max(measured.Floor, previous.Floor), Math.Max(measured.Minimum, previous.Minimum),
                    Math.Max(measured.Preferred, previous.Preferred));
            }

            var floors = Enumerable.Repeat(Math.Min(1, available / columns), columns).ToArray();
            var minimum = (double[])floors.Clone();
            var preferred = (double[])floors.Clone();
            // Establish the individual columns before applying the constraints of spanning cells.
            for (int span = 1; span <= columns; span++)
                for (int first = 0; first <= columns - span; first++)
                {
                    var demand = constraints[first, first + span - 1];
                    ExpandSpan(floors, first, span, demand.Floor, table.ColumnWidths);
                    ExpandSpan(minimum, first, span, demand.Minimum, table.ColumnWidths);
                    ExpandSpan(preferred, first, span, demand.Preferred, table.ColumnWidths);
                }
            for (int index = 0; index < columns; index++)
            {
                minimum[index] = Math.Max(minimum[index], floors[index]);
                preferred[index] = Math.Max(preferred[index], minimum[index]);
            }

            double least = minimum.Sum(), ideal = preferred.Sum();
            double target = Math.Min(available, Math.Max(least, requested ?? ideal));
            if (target < least)
            {
                if (floors.Sum() > target) return ScaleToWidth(floors, target);
                return Between(floors, minimum, target);
            }
            if (target <= ideal) return Between(minimum, preferred, target);
            ExpandSpan(preferred, 0, columns, target, table.ColumnWidths);
            return [.. preferred];

            double AtMostAvailable(double points) => Math.Min(available, Math.Ceiling(points * 20 + 1) / 20);
        }

        private static ImmutableArray<double> ResolveFixedTableColumns(TextTable table, double available)
        {
            double? requested = table.PreferredWidth?.InPoints(available);
            var source = table.ColumnWidths;
            var first = table.Rows[0].Cells;
            double referenceWidth = Math.Min(available, requested ?? source.Sum());
            if (first.Any(cell => cell.PreferredWidth?.InPoints(referenceWidth) is > 0))
            {
                var weights = source.ToArray();
                int column = 0;
                foreach (var cell in first)
                {
                    if (cell.PreferredWidth?.InPoints(referenceWidth) is > 0 and var spanWidth)
                    {
                        var span = weights.AsSpan(column, cell.ColumnSpan);
                        ScaleToWidth(span.ToArray(), spanWidth).AsSpan().CopyTo(span);
                    }
                    column += cell.ColumnSpan;
                }
                source = [.. weights];
            }
            double total = source.Sum();
            double target = Math.Clamp(requested ?? total, Math.Min(available, source.Length), available);
            return target == total ? source : ScaleToWidth(source, target);
        }

        private static void ExpandSpan(double[] widths, int start, int length, double width, ImmutableArray<double> weights)
        {
            double assigned = 0, weight = 0;
            for (int index = start; index < start + length; index++)
            {
                assigned += widths[index];
                weight += weights[index];
            }
            if (assigned >= width) return;
            double addition = (width - assigned) / weight;
            for (int index = start; index < start + length; index++) widths[index] += addition * weights[index];
        }

        private static ImmutableArray<double> Between(double[] minimum, double[] desired, double width)
        {
            double lower = minimum.Sum(), upper = desired.Sum();
            if (upper <= lower) return [.. minimum];
            double portion = (width - lower) / (upper - lower);
            return [.. minimum.Select((value, index) => value + portion * (desired[index] - value))];
        }

        private static ImmutableArray<double> ScaleToWidth(IReadOnlyList<double> weights, double width)
        {
            double ratio = width / weights.Sum();
            double floor = Math.Min(1, width / weights.Count);
            if (weights.All(value => value * ratio >= floor)) return [.. weights.Select(value => value * ratio)];
            double surplus = (width - weights.Count * floor) / weights.Sum();
            return [.. weights.Select(value => floor + value * surplus)];
        }

        private static float MeasureWordTableUnbroken(TextLine line)
        {
            float maximum = 0, word = 0;
            foreach (var span in line.Spans)
            {
                if (span.Picture is not null || span.Equation is not null)
                {
                    EndWord();
                    maximum = Math.Max(maximum, span.Width);
                    continue;
                }

                int start = 0, at = 0;
                foreach (var rune in span.Text.EnumerateRunes())
                {
                    int next = at + rune.Utf16SequenceLength;
                    if (Rune.IsWhiteSpace(rune) && rune.Value is not (0x00a0 or 0x2007 or 0x202f))
                    {
                        Add(at);
                        EndWord();
                        start = next;
                    }
                    else if (rune.Value is '-' or '/' || IsEastAsian(rune.Value))
                    {
                        Add(next);
                        EndWord();
                        start = next;
                    }
                    at = next;
                }
                Add(at);
                if (word > 0) word += span.GapAfter;

                void Add(int end)
                {
                    if (end <= start) return;
                    word += start == 0 && end == span.Text.Length ? span.Width : line.Complex is not null
                        ? span.Width * (end - start) / span.Text.Length : span.Font?.MeasureText(span.Text[start..end]) ?? 0;
                }
            }
            return Math.Max(maximum, word);

            void EndWord()
            {
                maximum = Math.Max(maximum, word);
                word = 0;
            }
        }

        private readonly record struct TableColumnDemand(double Floor, double Minimum, double Preferred);
    }
}
