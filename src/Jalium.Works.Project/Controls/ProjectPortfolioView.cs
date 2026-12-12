using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Sdk.UI;
using static Jalium.Works.Sdk.UI.UiState;

namespace Jalium.Works.Project;

public sealed partial class ProjectWorkspace
{
    /// <summary>Read-only simulation of the open plan and snapshots explicitly added by the host.</summary>
    public PortfolioReport? CurrentPortfolio => view.Report;
    public Task IncludeInPortfolioAsync(string path, int priority = 500, CancellationToken token = default) =>
        view.AddToPortfolioAsync(path, priority, token);

    private sealed record ProjectLine(string Name, string Dates, string Priority, string Cost, string RaiseName,
        string LowerName, string RemoveName, Visibility Removable, WorksCommand Raise, WorksCommand Lower, WorksCommand Remove);
    private sealed record HandoffLine(string Title, string Detail, WorksCommand Remove);
    private sealed record ShortageLine(string Title, string Detail, string Gap);
    private sealed record Member(ProjectPlan Plan, int Priority, Dictionary<string, Guid> Outlines)
    {
        public static Member Snapshot(ProjectSchedule schedule, int priority) => new(schedule.Plan, priority,
            schedule.Rows.Where(r => !r.Summary).ToDictionary(r => r.Outline, r => r.Task.Id));
    }

    private sealed partial class View
    {
        private ImmutableArray<Member> members = [];
        private ImmutableArray<PortfolioLink> handoffs = [];
        private int shortageLimit = 60;
        public PortfolioReport? Report { get; private set; }
        public bool PortfolioCurrent => mode == 4;
        public Visibility PortfolioPanel => Visible(PortfolioCurrent);
        public Visibility SinglePlan => Visible(!PortfolioCurrent);
        public Visibility NoShortages => Visible(Shortages.Length == 0);
        public Visibility MoreShortages { get; private set; } = Visibility.Collapsed;
        public string PortfolioTotal { get; private set; } = "";
        public string ShortageTitle { get; private set; } = "";
        public string FromTask { get; set; } = "";
        public string ToTask { get; set; } = "";
        public int Relation { get; set; }
        public string LagDays { get; set; } = "0";
        public ProjectLine[] ProjectLines { get; private set; } = [];
        public HandoffLine[] Handoffs { get; private set; } = [];
        public ShortageLine[] Shortages { get; private set; } = [];
        public WorksCommand ShowPortfolio => new(() => Switch(4));
        public WorksCommand IncludeProject => new(PickProject);
        public WorksCommand AddHandoff => new(() => Simulate(CreateHandoff));
        public WorksCommand MoreGaps => new(() => { shortageLimit += 60; PresentShortages(); });

        private void ResetPortfolio()
        {
            ClearReport();
            members = [];
            handoffs = [];
            FromTask = ToTask = "";
            LagDays = "0";
            Relation = 0;
            NotifyMany(nameof(FromTask), nameof(ToTask), nameof(LagDays), nameof(Relation));
        }

        private void UpdatePortfolio()
        {
            NotifyMany(nameof(PortfolioCurrent), nameof(PortfolioPanel), nameof(SinglePlan));
            if (!PortfolioCurrent || !Ready || !members.IsEmpty && ReferenceEquals(members[0].Plan, Plan)) return;
            // A changed main schedule may invalidate the old WBS references. Never reuse stale results.
            ImmutableArray<Member> next = members.IsEmpty ? [Member.Snapshot(Schedule, 500)] :
                members.SetItem(0, Member.Snapshot(Schedule, members[0].Priority));
            var ids = next[0].Outlines.Values.ToHashSet();
            var links = handoffs.Where(l => (l.FromProject != Plan.Id || ids.Contains(l.FromTask)) &&
                (l.ToProject != Plan.Id || ids.Contains(l.ToTask))).ToImmutableArray();
            if (Report is not null)
            {
                ClearReport();
                Message = "正在重新计算组合…";
            }
            Simulate(() => (next, links), links.Length != handoffs.Length ? "部分任务已删除，已移除相应的组合依赖。" : "");
        }

        private void ClearReport()
        {
            Report = null;
            ProjectLines = [];
            Shortages = [];
            Handoffs = [];
            PortfolioTotal = ShortageTitle = "";
            NotifyMany(nameof(ProjectLines), nameof(Shortages), nameof(Handoffs), nameof(PortfolioTotal), nameof(ShortageTitle));
        }

        private async void PickProject()
        {
            if (!Ready || Window.GetWindow(owner) is not { } window) return;
            try
            {
                var picker = new Microsoft.Win32.OpenFileDialog { Title = "添加计划快照", Filter = "项目计划|*.jplan" };
                if (picker.ShowDialog(window) == true) await AddToPortfolioAsync(picker.FileName, 500, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (IsPlanError(error)) { Message = error.Message; }
        }

        public async Task AddToPortfolioAsync(string path, int priority, CancellationToken cancellation)
        {
            if (!Ready || !PortfolioCurrent || Report is null) throw new InvalidOperationException("请先打开项目组合并等待当前计算完成。");
            if (members.Length >= 12) throw new InvalidDataException("桌面组合每次最多比较 12 个计划。");
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, token);
            var expected = Report;
            var other = await ProjectSdk.OpenAsync(path, linked.Token);
            if (!Ready || !PortfolioCurrent || !ReferenceEquals(Report, expected)) throw new InvalidOperationException("组合已变化，请重新选择。");
            if (members.Any(m => m.Plan.Id == other.Current.Plan.Id)) throw new InvalidOperationException("该项目已经在组合中。");
            await Recalculate(members.Add(Member.Snapshot(other.Current, priority)), handoffs, linked.Token);
        }

        private async void Simulate(Func<(ImmutableArray<Member> Members, ImmutableArray<PortfolioLink> Links)> edit,
            string message = "")
        {
            if (!Ready || !PortfolioCurrent) return;
            try
            {
                var (next, links) = edit();
                await Recalculate(next, links, token);
                if (message.Length > 0) Message = message;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (IsPlanError(error)) { Message = error.Message; }
        }

        private async Task Recalculate(ImmutableArray<Member> next, ImmutableArray<PortfolioLink> links, CancellationToken cancellation)
        {
            Busy = true;
            Notify(nameof(Ready));
            try
            {
                var plans = next.ToDictionary(m => m.Plan.Id, m => m.Plan);
                var result = await Task.Run(() => ProjectSdk.Portfolio(
                    [.. next.Select(m => new PortfolioProject(m.Plan.Id, m.Priority))], links,
                    _ => PortfolioAccess.Full, id => plans[id], cancellation), cancellation);
                cancellation.ThrowIfCancellationRequested();
                members = next;
                handoffs = links;
                Report = result;
                shortageLimit = 60;
                var summaries = result.Projects.ToDictionary(p => p.ProjectId);
                ProjectLines = [.. next.Select((m, index) =>
                {
                    var p = summaries[m.Plan.Id];
                    void Adjust(int delta) => Simulate(() => (members.SetItem(index,
                        m with { Priority = Math.Clamp(m.Priority + delta, 0, 1000) }), handoffs));
                    return new ProjectLine($"{index + 1}   {p.Name}", $"{p.Start:yyyy.MM.dd} — {p.Finish:yyyy.MM.dd}",
                        m.Priority.ToString(), $"{p.Budget:N0}", $"提高优先级 {p.Name}", $"降低优先级 {p.Name}", $"移除计划 {p.Name}",
                        Visible(index > 0), new(() => Adjust(100)), new(() => Adjust(-100)), new(() => Simulate(() =>
                            (members.RemoveAt(index), handoffs.RemoveAll(l => l.FromProject == p.ProjectId || l.ToProject == p.ProjectId)))));
                })];
                string Address(Guid project, Guid task)
                {
                    var m = members.First(p => p.Plan.Id == project);
                    return $"{members.IndexOf(m) + 1}/{m.Outlines.First(pair => pair.Value == task).Key}";
                }
                Handoffs = [.. handoffs.Select(link => new HandoffLine(
                    $"{Address(link.FromProject, link.FromTask)}  →  {Address(link.ToProject, link.ToTask)}",
                    $"{LinkCodes[(int)link.Type]}  {link.Lag:+0;-0;0} 天", new(() => Simulate(() => (members, handoffs.Remove(link))))))];
                PortfolioTotal = $"{members.Length} 个计划     预算 {result.VisibleBudget:N0}     实际 {result.VisibleActualCost:N0}";
                PresentShortages();
                NotifyMany(nameof(PortfolioTotal), nameof(ProjectLines), nameof(Handoffs));
                Message = "组合为本次会话的模拟结果，来源文件保持原样。";
            }
            finally { Busy = false; Notify(nameof(Ready)); }
        }

        private void PresentShortages()
        {
            if (Report is null) return;
            var names = Report.Projects.ToDictionary(p => p.ProjectId, p => p.Name);
            var gaps = Report.Workload.Where(d => d.Shortfall > 0).ToArray();
            ShortageTitle = $"容量缺口   {gaps.Length}";
            Shortages = [.. gaps.Take(shortageLimit).Select(day => new ShortageLine(
                $"{day.Date:yyyy.MM.dd}    {day.ResourceName}",
                string.Join("   ·   ", day.Projects.Select(d => $"{names[d.ProjectId]}  {d.Available:0.##}/{d.Requested:0.##}")),
                $"缺 {day.Shortfall:0.##}"))];
            MoreShortages = Visible(gaps.Length > shortageLimit);
            NotifyMany(nameof(ShortageTitle), nameof(Shortages), nameof(NoShortages), nameof(MoreShortages));
        }

        private (ImmutableArray<Member>, ImmutableArray<PortfolioLink>) CreateHandoff()
        {
            (Guid Project, Guid Task) FindTask(string address)
            {
                var parts = address.Trim().Split('/');
                if (parts.Length == 2 && int.TryParse(parts[0], out int number) && number > 0 && number <= members.Length &&
                    members[number - 1].Outlines.TryGetValue(parts[1].Trim(), out var id))
                    return (members[number - 1].Plan.Id, id);
                throw new InvalidDataException("请输入计划序号和叶子任务编号，例如 1/1.2。");
            }
            var from = FindTask(FromTask);
            var to = FindTask(ToTask);
            if (!int.TryParse(LagDays, out int lag) || Relation is < 0 or > 3)
                throw new InvalidDataException("请填写有效的关系和工作日延迟量。");
            return (members, handoffs.Add(new(from.Project, from.Task, to.Project, to.Task, (LinkType)Relation, lag)));
        }
    }
}
