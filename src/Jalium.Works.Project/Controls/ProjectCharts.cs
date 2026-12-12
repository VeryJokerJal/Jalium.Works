using Jalium.UI;
using Jalium.Works.Sdk.UI;
using static Jalium.Works.Sdk.UI.UiState;

namespace Jalium.Works.Project;

public sealed partial class ProjectWorkspace
{
    private sealed record Tick(string Label);
    private sealed record UsageRow(string Name, string Day, string Units, string Tasks, string Cost, string Description, bool Selected,
        double LoadWidth, Visibility Over, WorksCommand Open);
    private sealed record ChartRow(string Outline, string Name, string Subtitle, string Progress, Thickness Indent,
        bool Selected, WorksCommand Open, string Description, string Predecessors, string Successors,
        Visibility Network, Visibility Gantt, Visibility Summary, Visibility Normal, Visibility Milestone,
        Visibility Critical, Visibility Complete, Visibility Baseline, Visibility Warning, Visibility Cursor,
        Thickness Start, double BarWidth, double CompletedWidth, Thickness BaseStart, double BaseWidth, Thickness Status);

    private sealed partial class View
    {
        private const int PageSize = 60;
        private int page;
        private double axisWidth = 420;
        public ChartRow[] Rows { get; private set; } = [];
        public Tick[] Ticks { get; private set; } = [];
        public UsageRow[] Loads { get; private set; } = [];
        private int Count => Session is null ? 0 : mode == 2 ? Schedule.Usage.Length : Schedule.Rows.Length;
        public Visibility Paging => Visible(!PortfolioCurrent && !BoardCurrent && Count > PageSize);
        public Visibility NoUsage => Visible(mode == 2 && Session is not null && Schedule.Usage.IsEmpty && !Plan.Tasks.IsEmpty);
        public string PageLabel => $"{page + 1} / {(Count + PageSize - 1) / PageSize}";
        public WorksCommand Previous => new(() => { page--; RebuildChart(); });
        public WorksCommand Next => new(() => { page++; RebuildChart(); });

        public void Resize(double width)
        {
            if (width < 10 || Math.Abs(axisWidth - width) < 1) return;
            axisWidth = width;
            if (mode == 0) RebuildChart();
        }

        private void RebuildChart()
        {
            if (Session is null) return;
            if (BoardCurrent || PortfolioCurrent) { NotifyMany(nameof(Paging), nameof(NoUsage)); return; }
            page = Math.Clamp(page, 0, Math.Max(0, (Count - 1) / PageSize));
            var rows = Schedule.Rows.ToDictionary(r => r.Task.Id);
            if (mode == 2)
            {
                Loads = [.. Schedule.Usage.OrderByDescending(u => u.Overallocated).Skip(page * PageSize).Take(PageSize)
                    .Select(u => new UsageRow(u.Resource.Name, u.Date.ToString("yyyy/MM/dd"),
                        $"{u.Units:0.##} / {u.Resource.Capacity:0.##}",
                        string.Join(" · ", u.Allocations.Select(a => rows[a.TaskId].Task.Name)),
                        u.Allocations.Sum(a => a.Cost).ToString("N0"),
                        $"编辑资源 {u.Resource.Name} {u.Date:yyyy-MM-dd}", resourceId == u.Resource.Id,
                        Math.Min(1, (double)u.Units / (double)u.Resource.Capacity) * 68,
                        Visible(u.Overallocated), new(() => SelectResource(u.Resource.Id))))];
                Notify(nameof(Loads));
            }
            else
            {
                var first = Plan.Start;
                var last = Schedule.Finish;
                foreach (var row in Schedule.Rows)
                {
                    if (row.Baseline is not { } baseline) continue;
                    if (baseline.Start < first) first = baseline.Start;
                    if (baseline.Finish > last) last = baseline.Finish;
                }
                int step = Math.Max(1, (last.DayNumber - first.DayNumber + 6) / 6);
                double unit = axisWidth / (6 * step);
                double Offset(DateOnly date) => (date.DayNumber - first.DayNumber) * unit;
                Thickness At(double x) => new(Math.Clamp(x, 0, axisWidth - 1), 0, 0, 0);
                string TickLabel(int i) => first.DayNumber + i * step > DateOnly.MaxValue.DayNumber ? "" :
                    first.AddDays(i * step).ToString(step > 60 ? "yy/MM" : "MM/dd");
                Ticks = [.. Enumerable.Range(0, 6).Select(i => new Tick(TickLabel(i)))];
                var inputs = Plan.Links.ToLookup(link => link.Successor);
                var outputs = Plan.Links.ToLookup(link => link.Predecessor);
                string Related(IEnumerable<TaskLink> links, bool input) => string.Join(", ", links.Select(link =>
                    rows[input ? link.Predecessor : link.Successor].Outline + " " + LinkCodes[(int)link.Type] +
                    (link.Lag == 0 ? "" : link.Lag.ToString("+0;-0"))));
                Rows = [.. Schedule.Rows.Skip(page * PageSize).Take(PageSize).Select(r =>
                {
                    bool milestone = !r.Summary && r.Duration == 0;
                    string duration = milestone ? "里程碑" : r.Duration + " 天";
                    string subtitle = $"{r.Start:MM/dd} — {r.Finish:MM/dd}   ·   {duration}";
                    double start = Math.Min(axisWidth - 10, Offset(r.Start));
                    double width = Math.Min(axisWidth - start, Math.Max(6, Offset(r.Finish) - start + unit - 2));
                    double baselineStart = r.Baseline is { } b ? Offset(b.Start) : 0;
                    double baselineWidth = r.Baseline is { } entry ? Math.Max(3, Offset(entry.Finish) - baselineStart + unit - 2) : 0;
                    double cursor = Offset(Plan.StatusDate);
                    return new ChartRow(r.Outline, r.Task.Name, subtitle, $"{r.Progress:0}%",
                        new(Math.Min(30, 10 * r.Depth), 0, 0, 0), selected == r.Task.Id, new(() => Select(r.Task.Id)),
                        $"{r.Outline}  {r.Task.Name}  {subtitle}  {r.Progress:0}%" + (r.MissedDeadline ? "  已逾期" : ""),
                        Related(inputs[r.Task.Id], true), Related(outputs[r.Task.Id], false), Network, Gantt,
                        Visible(r.Summary), Visible(!r.Summary && !milestone), Visible(milestone),
                        Visible(r.Critical), Visible(r.Progress >= 100), Visible(r.Baseline is not null),
                        Visible(r.MissedDeadline), Visible(cursor >= 0 && cursor < axisWidth),
                        At(start), width, width * (double)r.Progress / 100, At(baselineStart), baselineWidth, At(cursor));
                })];
                NotifyMany(nameof(Rows), nameof(Ticks));
            }
            NotifyMany(nameof(Paging), nameof(PageLabel), nameof(NoUsage));
        }
    }
}
