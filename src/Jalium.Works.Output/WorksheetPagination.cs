using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

/// <summary>A zero-based worksheet boundary. ManualIndex identifies the original break when hidden rows or columns move its visible position.</summary>
public readonly record struct WorksheetPageBoundary(int Index, int? ManualIndex);

/// <summary>The ordered pages of one print area, excluding the repeated titles from its page boundaries.</summary>
public sealed record WorksheetPrintRegion(CellRange Area, int FirstPage, WorksheetPageOrder PageOrder,
    ImmutableArray<WorksheetPageBoundary> Rows, ImmutableArray<WorksheetPageBoundary> Columns)
{
    public int PageCount => (Rows.Length + 1) * (Columns.Length + 1);
}

public static partial class DocumentOutput
{
    /// <summary>Measures the selected worksheet through the same paginator used for fixed-page output.</summary>
    public static ImmutableArray<WorksheetPrintRegion> GetWorksheetPagination(DocumentSnapshot snapshot, Guid sheetId,
        DateTimeOffset? calculationTime = null, CancellationToken token = default)
    {
        if (snapshot.Document is not WorkbookDocument workbook ||
            !workbook.Sheets.Any(sheet => sheet.Id == sheetId && sheet.IsVisible && !sheet.IsChartSheet))
            throw new ArgumentException("分页预览需要一个可见的网格工作表。", nameof(sheetId));

        var regions = ImmutableArray.CreateBuilder<WorksheetPrintRegion>();
        using var renderer = new PageRenderer(snapshot, token, calculationTime);
        renderer.MeasureWorksheet(workbook, sheetId, regions.Add);
        return regions.ToImmutable();
    }

    private sealed partial class PageRenderer
    {
        internal void MeasureWorksheet(WorkbookDocument workbook, Guid sheetId, Action<WorksheetPrintRegion> collect)
        {
            WorksheetInstant = calculationTime ?? DateTimeOffset.Now;
            var calculator = new WorkbookCalculation(workbook, new FixedClock(WorksheetInstant));
            RenderWorkbookPages(new WorksheetPageTarget(static (_, _, _) => null, static () => { }, Region: collect),
                workbook, calculator, [sheetId]);
        }

        private readonly record struct PrintAxisBreak(int Index, int Rank);
        private readonly record struct PrintAxisSlice(int First, int Count);

        private static ImmutableArray<PrintAxisBreak> ProjectBreaks(WorksheetPrintSettings settings, bool rows, Func<int, int> rank) =>
            settings.FitToPages ? [] : (rows ? settings.ManualRowBreaks : settings.ManualColumnBreaks)
                .Select(index => new PrintAxisBreak(index, rank(index))).ToImmutableArray();

        /// <summary>Partitions visible ranks while projecting repeating titles independently of the page body.</summary>
        private readonly record struct PrintAxis(int First, int End, int RepeatFirst, int RepeatEnd)
        {
            internal int RepeatCount => RepeatEnd - RepeatFirst;
            internal int BeforeRepeat => RepeatCount == 0 ? End - First : Math.Clamp(RepeatFirst - First, 0, End - First);
            internal int AfterFirst => Math.Max(First, RepeatEnd);
            internal int BodyCount => BeforeRepeat + (RepeatCount == 0 ? 0 : Math.Max(0, End - AfterFirst));

            internal double FitSpan(int pages, float unit, float heading) =>
                heading + Math.Max(1, RepeatCount + (BodyCount + pages - 1) / pages) * unit;

            internal int Capacity(double measured, double scale, float unit, float heading)
            {
                int available = (int)Math.Floor((measured / scale - heading) / unit + 1e-7) - RepeatCount;
                return available >= (BodyCount > 0 ? 1 : 0) ? available : -1;
            }

            private int BodyRank(int index) => index < BeforeRepeat ? First + index : AfterFirst + index - BeforeRepeat;

            private int OffsetOf(int rank) => rank <= First ? 0 : rank >= End ? BodyCount :
                Math.Min(rank - First, BeforeRepeat) + (RepeatCount == 0 ? 0 : Math.Max(0, rank - AfterFirst));

            internal List<PrintAxisSlice>? Partition(int limit, ImmutableArray<PrintAxisBreak> breaks,
                Func<int, int, int> fit)
            {
                if (BodyCount == 0) return [new(0, 0)];
                var axis = this;
                int[] offsets = breaks.IsDefaultOrEmpty ? [] : breaks.Select(item => axis.OffsetOf(item.Rank)).ToArray();
                var result = new List<PrintAxisSlice>();
                int nextBreak = 0;
                for (int start = 0; start < BodyCount;)
                {
                    while (nextBreak < offsets.Length && offsets[nextBreak] <= start) nextBreak++;
                    int end = fit(start, nextBreak < offsets.Length ? offsets[nextBreak] : BodyCount);
                    if (end <= start || result.Count == limit) return null;
                    result.Add(new(start, end - start));
                    start = end;
                }
                return result;
            }

            internal int[] Indices(PrintAxisSlice page)
            {
                var indices = new int[RepeatCount + page.Count];
                for (int index = 0; index < RepeatCount; index++) indices[index] = RepeatFirst + index;
                for (int index = 0; index < page.Count; index++) indices[RepeatCount + index] = BodyRank(page.First + index);
                return indices;
            }

            internal ImmutableArray<WorksheetPageBoundary> Boundaries(List<PrintAxisSlice> pages, ImmutableArray<PrintAxisBreak> breaks,
                Func<int, int> coordinate)
            {
                var locations = ImmutableArray.CreateBuilder<WorksheetPageBoundary>(pages.Count - 1);
                int manual = 0;
                for (int page = 1; page < pages.Count; page++)
                {
                    int start = pages[page].First;
                    while (manual < breaks.Length && OffsetOf(breaks[manual].Rank) < start) manual++;
                    int? index = manual < breaks.Length && OffsetOf(breaks[manual].Rank) == start ? breaks[manual].Index : null;
                    locations.Add(new(coordinate(BodyRank(start)), index));
                }
                return locations.MoveToImmutable();
            }
        }
    }
}
