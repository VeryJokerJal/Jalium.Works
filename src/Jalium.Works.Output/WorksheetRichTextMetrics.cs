using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal readonly record struct WorksheetMeasurableRun(string Text, CellStyle Style);
internal readonly record struct WorksheetMeasuredFragment(string Text, float Width, float Offset, float BaselineShift,
    float Points, CellStyle Style, bool JustifyAfter);

internal static class WorksheetRichTextFormatting
{
    internal static ImmutableArray<WorksheetMeasurableRun> Resolve(WorksheetRichText text, CellStyle basis, bool wrap, bool stacked,
        WorkbookFontTheme? theme, WorkbookCellPalette? palette)
    {
        var result = ImmutableArray.CreateBuilder<WorksheetMeasurableRun>(text.Runs.Length);
        bool endsWithCarriageReturn = false;
        foreach (var run in text.Runs)
        {
            bool continuesBreak = endsWithCarriageReturn && run.Text.StartsWith('\n');
            endsWithCarriageReturn = run.Text.EndsWith('\r');
            var value = (continuesBreak ? run.Text[1..] : run.Text).ReplaceLineEndings(wrap && !stacked ? "\n" : "")
                .Replace("\t", "    ", StringComparison.Ordinal);
            if (value.Length == 0) continue;
            var format = Apply(run.Style, basis, theme, palette);
            if (!stacked) result.Add(new(value, format));
            else
            {
                var graphemes = StringInfo.GetTextElementEnumerator(value);
                while (graphemes.MoveNext())
                {
                    if (result.Count > 0) result.Add(new("\n", format));
                    result.Add(new(graphemes.GetTextElement(), format));
                }
            }
        }
        return result.ToImmutable();
    }

    private static CellStyle Apply(WorksheetCharacterStyle? format, CellStyle basis, WorkbookFontTheme? theme,
        WorkbookCellPalette? palette)
    {
        if (format is null) return basis;
        var details = basis.FontDetails ?? new();
        string? family = format.Theme is { } role && role != WorksheetThemeFontRole.None
            ? (theme ?? WorkbookFontTheme.Default).Resolve(role) : null;
        return basis with
        {
            FontFamily = family ?? format.FontFamily ?? basis.FontFamily, PointSize = format.PointSize ?? basis.PointSize,
            Bold = format.Bold ?? basis.Bold, Italic = format.Italic ?? basis.Italic,
            Color = format.Color is { } ink ? (palette ?? WorkbookCellPalette.Default).Resolve(ink) : basis.Color,
            FontDetails = details with
            {
                StrikeThrough = format.StrikeThrough ?? details.StrikeThrough,
                Underline = format.Underline ?? details.Underline, Baseline = format.Baseline ?? details.Baseline
            }
        };
    }

    internal static (float Points, float BaselineShift) Script(CellStyle style, float scale, float fallback)
    {
        float nominal = Math.Max(1, (float)(style.PointSize ?? fallback) * scale);
        return style.FontDetails?.Baseline switch
        {
            WorksheetFontBaseline.Superscript => (nominal * .7f, -.26f * nominal),
            WorksheetFontBaseline.Subscript => (nominal * .7f, .15f * nominal),
            _ => (nominal, 0)
        };
    }
}

public static partial class DocumentOutput
{
    private static IEnumerable<WorksheetMeasuredLine> MeasureRichWorksheetText(ImmutableArray<WorksheetMeasurableRun> runs,
        float width, float scale, float fallbackPoints)
    {
        try { return Read(SheetFontMetrics.Value); }
        catch (ManagedWordFontUnavailableException) { return Read(FallbackSheetFontMetrics.Value); }

        WorksheetMeasuredLine[] Read(PageRenderer renderer)
        {
            lock (renderer)
                return renderer.MeasureRichWorksheetLines(runs, width, scale, fallbackPoints).Take(512).ToArray();
        }
    }

    private sealed partial class PageRenderer
    {
        internal IEnumerable<WorksheetMeasuredLine> MeasureRichWorksheetLines(ImmutableArray<WorksheetMeasurableRun> runs,
            float limit, float scale, float fallbackPoints)
        {
            var start = 0;
            var pieces = runs.Select(run =>
            {
                var (points, _) = WorksheetRichTextFormatting.Script(run.Style, scale, fallbackPoints);
                var piece = WorksheetFont(run.Style, points, FixedPageColor.Parse(run.Style.Color, FixedPageColor.Black)) with
                { Text = run.Text, SourceStart = start, WorksheetFormat = run.Style };
                start += run.Text.Length;
                return piece;
            }).ToArray();
            foreach (var line in Lines(pieces, limit, Math.Max(1, fallbackPoints * scale), worksheetWrap: true))
            {
                var fragments = ImmutableArray.CreateBuilder<WorksheetMeasuredFragment>(line.Spans.Count);
                float ascent = fallbackPoints * scale * .87f, descent = fallbackPoints * scale * .23f, left = 0;
                var visualOffsets = line.Complex?.Offsets(0);
                for (int index = 0; index < line.Spans.Count; index++)
                {
                    var span = line.Spans[index];
                    if (span.WorksheetFormat is not { } style || span.Font is not { } font) continue;
                    var (points, shift) = WorksheetRichTextFormatting.Script(style, scale, fallbackPoints);
                    var metrics = font.Metrics;
                    ascent = Math.Max(ascent, -metrics.Ascent - shift);
                    descent = Math.Max(descent, metrics.Descent + Math.Max(0, metrics.Leading) + shift);
                    descent = Math.Max(descent, shift + WorksheetCellTextLayout.DecorationDescent(style.FontDetails?.Underline, points));
                    fragments.Add(new(span.Text, span.Width, visualOffsets is null ? left : visualOffsets[index],
                        shift, points, style, span.JustifyAfter));
                    left += span.Advance(0);
                }
                var result = fragments.ToImmutable();
                yield return new(string.Concat(result.Select(run => run.Text)), line.Width, ascent, ascent + descent + .5f, result);
            }
        }
    }
}
