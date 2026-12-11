using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private static readonly Lazy<PageRenderer> SheetFontMetrics = new(() => CreateWorksheetFontMetrics(useNativeCompatibleFonts: true));
    private static readonly Lazy<PageRenderer> FallbackSheetFontMetrics = new(() => CreateWorksheetFontMetrics(useNativeCompatibleFonts: false));
    private static readonly ConcurrentDictionary<WorkbookGridFont, int> GridDigitWidths = new();
    private static readonly ConditionalWeakTable<WorkbookCalculation, ConcurrentDictionary<Guid, IReadOnlyDictionary<int, double>>> RowHeightCache = new();

    private static PageRenderer CreateWorksheetFontMetrics(bool useNativeCompatibleFonts)
    {
        var renderer = new PageRenderer(new(0, new TextDocument(Guid.Empty, [], new PageSetup())), CancellationToken.None);
        if (useNativeCompatibleFonts) renderer.InitializeWorksheetFontMetrics();
        return renderer;
    }

    internal static WorksheetTextPlan ArrangeWorksheetCell(WorksheetNumberPresentation text, FormulaValueKind kind, CellStyle? style,
        float width, float height, WorksheetRichTextInput? rich = null) =>
        WorksheetCellTextLayout.Arrange(text, style, kind, width, height, MeasureWorksheetText, rich: rich, measureRich: MeasureRichWorksheetText);

    internal static WorksheetRichTextInput? WorksheetRichInput(Worksheet sheet, WorkbookCalculation calculation, CellAddress address)
        => sheet.Cells.GetValueOrDefault(address)?.RichText is { } text
            ? new(text, calculation.SourceWorkbook.FontTheme, calculation.SourceWorkbook.CellPalette) : null;

    internal static (WorksheetTextPlan Plan, System.Collections.Immutable.ImmutableArray<FixedPageFontUse> Fonts, bool Complete)
        InspectWorksheetTypeface(WorksheetNumberPresentation text, FormulaValueKind kind, CellStyle? style, float width, float height)
    {
        try { return Read(SheetFontMetrics.Value); }
        catch (ManagedWordFontUnavailableException) { return Read(FallbackSheetFontMetrics.Value); }

        (WorksheetTextPlan, System.Collections.Immutable.ImmutableArray<FixedPageFontUse>, bool) Read(PageRenderer renderer)
        {
            lock (renderer)
            {
                var collector = new FixedPageFontCollector();
                var prior = renderer.FontUsage;
                renderer.FontUsage = collector;
                try
                {
                    var plan = WorksheetCellTextLayout.Arrange(text, style, kind, width, height, renderer.MeasureWorksheetLines);
                    return (plan, collector.Snapshot(), collector.IsComplete);
                }
                finally { renderer.FontUsage = prior; }
            }
        }
    }

    internal static CellStyle? ResolveWorksheetFont(CellStyle? style, WorkbookGridFont? font) => font is null ? style :
        (style ?? new CellStyle()) with { FontFamily = style?.FontFamily ?? font.Family, PointSize = style?.PointSize ?? font.Points };

    internal static WorksheetGridLayout CreateWorksheetGeometry(Worksheet sheet, WorkbookCalculation? calculation,
        WorksheetRowVisibility rows, WorksheetColumnVisibility columns, CancellationToken token = default,
        FixedPageFontCollector? pngFonts = null, CultureInfo? culture = null)
    {
        // The shared digit-width cache stores the metric without its measuring fonts.
        if (!sheet.ColumnWidths.IsEmpty && calculation?.GridFont is not null)
            pngFonts?.Merge([], isComplete: false);
        int digitWidth = sheet.ColumnWidths.IsEmpty ? 7 : WorksheetDigitWidth(calculation);
        var raw = new WorksheetGridLayout(sheet, rows, columns, null, digitWidth);
        if (calculation is null) return raw;
        var sheets = RowHeightCache.GetValue(calculation, _ => new());
        if (!sheets.TryGetValue(sheet.Id, out var heights))
        {
            heights = CalculateRowHeights(sheet, calculation, raw, rows, columns, digitWidth, token, pngFonts, culture ?? CultureInfo.CurrentCulture);
            sheets.TryAdd(sheet.Id, heights);
        }
        return heights.Count == 0 ? raw : new WorksheetGridLayout(sheet, rows, columns, heights, digitWidth);
    }

    internal static int WorksheetDigitWidth(WorkbookCalculation? calculation) =>
        calculation?.GridFont is { } font ? GridDigitWidths.GetOrAdd(font, MeasureGridDigits) : 7;

    internal static ImmutableDictionary<int, double?> AutoFitWorksheetColumns(Worksheet sheet, WorkbookCalculation calculation,
        WorksheetSelection selection, CancellationToken token = default)
    {
        int digitWidth = WorksheetDigitWidth(calculation);
        var layout = new WorksheetGridLayout(sheet, null, null, null, digitWidth);
        var contentWidths = new Dictionary<int, double>();
        var font = calculation.GridFont;
        var culture = CultureInfo.CurrentCulture;
        var addresses = sheet.Cells.Keys.Concat(calculation.CalculatedDestinations(sheet.Id)
            .Where(address => !sheet.Cells.ContainsKey(address)));
        foreach (var address in addresses)
        {
            token.ThrowIfCancellationRequested();
            if (!selection.HasSelectedColumn(address.Column) || sheet.MergeAt(address) is not null) continue;
            var value = calculation.Inspect(sheet.Id, address).DisplayValue;
            var appearance = calculation.GetCellAppearance(sheet.Id, address);
            var display = value.Present(appearance.Style, culture, calculation.DateSystem);
            if (display.Text.Length == 0) continue;
            float width = (float)((layout.ColumnPosition(address.Column + 1) - layout.ColumnPosition(address.Column)) * WorksheetGridLayout.PointsPerPixel);
            var style = ResolveWorksheetFont(appearance.Style, font);
            var text = WorksheetCellTextLayout.Arrange(display, style, value.Kind, width, 0,
                MeasureWorksheetText, preview: true, naturalWidth: true, rich: WorksheetRichInput(sheet, calculation, address),
                measureRich: MeasureRichWorksheetText);
            double pixels = text.RequiredWidth / WorksheetGridLayout.PointsPerPixel;
            contentWidths[address.Column] = Math.Max(contentWidths.GetValueOrDefault(address.Column), pixels);
        }
        return contentWidths.ToImmutableDictionary(item => item.Key,
            item => (double?)WorksheetGridLayout.WidthFromPixels(item.Value, digitWidth));
    }

    private static int MeasureGridDigits(WorkbookGridFont font)
    {
        var style = new CellStyle { FontFamily = font.Family };
        float maximum = 0;
        for (char digit = '0'; digit <= '9'; digit++)
            maximum = Math.Max(maximum, MeasureWorksheetText(digit.ToString(), float.PositiveInfinity, (float)font.Points, style).First().Width);
        return Math.Clamp((int)Math.Round(maximum / WorksheetGridLayout.PointsPerPixel, MidpointRounding.AwayFromZero), 1, 512);
    }

    private static IReadOnlyDictionary<int, double> CalculateRowHeights(Worksheet sheet, WorkbookCalculation calculation,
        WorksheetGridLayout layout, WorksheetRowVisibility rows, WorksheetColumnVisibility columns, int digitWidth, CancellationToken token,
        FixedPageFontCollector? pngFonts, CultureInfo culture)
    {
        var heights = new Dictionary<int, double>();
        var merged = new List<(int Start, int End, double Height)>();
        double baseHeight = sheet.DefaultRowHeight ?? WorksheetGridLayout.DefaultRowHeightPoints;
        foreach (var (address, cell) in sheet.Cells)
        {
            token.ThrowIfCancellationRequested();
            if (!rows.IsVisible(address.Row) || cell.RichText is null && cell.Style is null) continue;
            bool fixedRow = sheet.RowHeights.ContainsKey(address.Row);
            if (fixedRow && sheet.Merges.IsEmpty) continue;
            var style = calculation.BaseCellStyle(sheet.Id, address);
            if (cell.RichText is null && !WorksheetCellTextLayout.NeedsAutoHeight(style)) continue;
            var merge = sheet.MergeAt(address);
            if (merge is { } joined && joined.Anchor != address) continue;
            bool spansRows = merge is { } range && range.Range.Bottom > address.Row;
            if (spansRows ? !columns.IsVisible(address.Column) : fixedRow) continue;
            int lastColumn = merge?.Range.Right ?? address.Column;
            float width = (float)((layout.ColumnPosition(lastColumn + 1) - layout.ColumnPosition(address.Column)) *
                WorksheetGridLayout.PointsPerPixel);
            if (width <= 0) continue;
            var value = calculation.Inspect(sheet.Id, address).DisplayValue;
            var display = value.Present(style, culture, calculation.DateSystem);
            if (display.Text.Length == 0) continue;
            // Automatic row height uses shared text metrics outside the renderer's font collector.
            if (pngFonts is { IsComplete: true }) pngFonts.Merge([], isComplete: false);
            var text = WorksheetCellTextLayout.Arrange(display, ResolveWorksheetFont(style, calculation.GridFont), value.Kind,
                width, 0, MeasureWorksheetText, preview: true, rich: WorksheetRichInput(sheet, calculation, address),
                measureRich: MeasureRichWorksheetText);
            double required = Math.Ceiling(text.RequiredHeight / WorksheetGridLayout.PointsPerPixel) * WorksheetGridLayout.PointsPerPixel;
            if (spansRows && merge is { } vertical)
            {
                merged.Add((layout.RowRank(address.Row), layout.RowRank(vertical.Range.Bottom + 1), required));
                continue;
            }
            required = Math.Clamp(required, baseHeight, 409);
            double imported = cell.IsFormula ? 0 : sheet.AutomaticRowHeights?.GetValueOrDefault(address.Row) ?? 0;
            heights[address.Row] = Math.Max(heights.GetValueOrDefault(address.Row), Math.Max(required, imported));
        }

        if (merged.Count > 0)
        {
            var baseline = heights.Count == 0 ? layout :
                new WorksheetGridLayout(sheet, rows, columns, heights, digitWidth);
            FitMergedRowHeights(sheet, rows, baseline, heights, merged, token);
        }
        return heights;
    }

    private static void FitMergedRowHeights(Worksheet sheet, WorksheetRowVisibility rows, WorksheetGridLayout baseline,
        Dictionary<int, double> heights, List<(int Start, int End, double Height)> merged, CancellationToken token)
    {
        const double tolerance = 1e-7;
        const double maxHeight = 409;
        var growth = new Dictionary<int, double>();
        var previousAvailable = new Dictionary<int, int>();

        // Satisfy earlier-ending spans first and grow from the bottom so overlapping spans can share the added height.
        foreach (var (start, end, required) in merged.OrderBy(span => span.End).ThenByDescending(span => span.Start).ThenByDescending(span => span.Height))
        {
            token.ThrowIfCancellationRequested();
            double baselineHeight = (baseline.VisibleRowPosition(end) - baseline.VisibleRowPosition(start)) * WorksheetGridLayout.PointsPerPixel;
            double deficit = required - baselineHeight - (AddedBefore(end) - AddedBefore(start));
            for (int rank = FindAvailable(end - 1); rank >= start && deficit > tolerance; rank = previousAvailable[rank])
            {
                token.ThrowIfCancellationRequested();
                int row = rows.RowAt(rank);
                if (!sheet.RowHeights.ContainsKey(row))
                {
                    if (!heights.TryGetValue(row, out double height))
                        height = (baseline.VisibleRowPosition(rank + 1) - baseline.VisibleRowPosition(rank)) * WorksheetGridLayout.PointsPerPixel;
                    double added = Math.Min(deficit, maxHeight - height);
                    if (added > tolerance)
                    {
                        heights[row] = height + added;
                        deficit -= added;
                        for (int index = rank + 1; index <= baseline.VisibleRows; index += index & -index)
                            growth[index] = growth.GetValueOrDefault(index) + added;
                        if (heights[row] < maxHeight - tolerance) break;
                    }
                }
                previousAvailable[rank] = FindAvailable(rank - 1);
            }
        }

        // Sparse prefix sums keep large merged ranges from allocating or visiting every covered row.
        double AddedBefore(int rank)
        {
            double added = 0;
            for (int index = rank; index > 0; index -= index & -index)
                added += growth.GetValueOrDefault(index);
            return added;
        }

        int FindAvailable(int rank)
        {
            while (previousAvailable.TryGetValue(rank, out int previous))
            {
                if (previousAvailable.TryGetValue(previous, out int earlier))
                    previousAvailable[rank] = earlier;
                rank = previousAvailable[rank];
            }
            return rank;
        }
    }

    private static IEnumerable<WorksheetMeasuredLine> MeasureWorksheetText(string text, float width, float points, CellStyle style)
    {
        try { return Read(SheetFontMetrics.Value); }
        catch (ManagedWordFontUnavailableException) { return Read(FallbackSheetFontMetrics.Value); }

        WorksheetMeasuredLine[] Read(PageRenderer renderer)
        {
            lock (renderer)
                return renderer.MeasureWorksheetLines(text, width, points, style).Take(512).ToArray();
        }
    }

    private sealed partial class PageRenderer
    {
        internal void InitializeWorksheetFontMetrics() =>
            ManagedWordFonts.TryCreate(CancellationToken.None, default, out _managedWordFonts, allowUnnamedLinuxFallback: true, culture: culture);

        internal IEnumerable<WorksheetMeasuredLine> MeasureWorksheetLines(string text, float width, float points, CellStyle style)
        {
            var piece = WorksheetFont(style, points, FixedPageColor.Black);
            int offset = 0;
            foreach (var line in Lines([piece with { Text = text, SourceStart = 0 }], width, points, worksheetWrap: true))
            {
                int end = Math.Clamp(line.SourceEnd, offset, text.Length);
                string content = text[offset..end].TrimEnd('\n');
                float ascent = points * .87f, descent = points * .23f;
                foreach (var span in line.Spans)
                {
                    if (span.Font is not { } font) continue;
                    var metrics = font.Metrics;
                    ascent = Math.Max(ascent, -metrics.Ascent);
                    descent = Math.Max(descent, metrics.Descent + Math.Max(0, metrics.Leading));
                }
                yield return new(content, line.Width, ascent, ascent + descent + .5f);
                offset = end;
            }
        }

        private static TextPiece WorksheetFont(CellStyle? style, float points, uint color) =>
            new("", style?.FontFamily, points, color, style?.Bold ?? false, style?.Italic ?? false);
    }
}
