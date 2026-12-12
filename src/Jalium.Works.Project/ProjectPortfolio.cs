using System.Collections.Immutable;

namespace Jalium.Works.Project;

public enum PortfolioAccess { None, Dates, Full }
public sealed record PortfolioProject(Guid ProjectId, int Priority = 500);
public sealed record PortfolioLink(Guid FromProject, Guid FromTask, Guid ToProject, Guid ToTask,
    LinkType Type = LinkType.FinishStart, int Lag = 0);
public sealed record PortfolioSummary(Guid ProjectId, string Name, DateOnly Start, DateOnly Finish, int Priority,
    decimal? Budget, decimal? EarnedValue, decimal? ActualCost);
public sealed record PortfolioDemand(Guid ProjectId, decimal Requested, decimal Available);
public sealed record PortfolioDay(Guid ResourceId, string ResourceName, DateOnly Date, decimal Capacity,
    ImmutableArray<PortfolioDemand> Projects)
{
    public decimal Shortfall => Projects.Sum(p => p.Requested - p.Available);
}

public sealed record PortfolioReport(ImmutableArray<PortfolioSummary> Projects, ImmutableArray<PortfolioDay> Workload)
{
    public decimal VisibleBudget => Projects.Sum(p => p.Budget ?? 0);
    public decimal VisibleActualCost => Projects.Sum(p => p.ActualCost ?? 0);
    public bool HasRestrictedDetails => Projects.Any(p => p.Budget is null);
}

public static partial class ProjectSdk
{
    private readonly record struct ExternalBound(Guid TaskId, DateOnly Boundary, int Lag, bool ToFinish);

    /// <summary>
    /// Evaluates a project DAG. The trusted host resolves access before opening each plan.
    /// Only Full projects contribute costs and resource details, including aggregate totals.
    /// </summary>
    public static PortfolioReport Portfolio(ImmutableArray<PortfolioProject> projects, ImmutableArray<PortfolioLink> links,
        Func<Guid, PortfolioAccess> authorize, Func<Guid, ProjectPlan> load, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(authorize);
        ArgumentNullException.ThrowIfNull(load);
        token.ThrowIfCancellationRequested();
        if (projects.IsDefault || projects.Length > 100 || links.IsDefault || links.Length > 5000)
            throw new InvalidDataException("组合最多支持 100 个项目和 5000 条跨项目依赖。");
        var scope = new Dictionary<Guid, PortfolioAccess>();
        foreach (var p in projects)
        {
            if (p is null || p.ProjectId == Guid.Empty || p.Priority is < 0 or > 1000 || scope.ContainsKey(p.ProjectId))
                throw new InvalidDataException("组合项目编号或优先级无效。");
            var access = authorize(p.ProjectId);
            scope.Add(p.ProjectId, Enum.IsDefined(access) ? access : PortfolioAccess.None);
        }
        var visible = projects.Where(p => scope[p.ProjectId] != PortfolioAccess.None)
            .OrderByDescending(p => p.Priority).ThenBy(p => p.ProjectId).ToArray();
        var pending = visible.ToDictionary(p => p.ProjectId, _ => 0);
        var seen = new HashSet<PortfolioLink>();
        foreach (var link in links)
        {
            if (link is null || !pending.ContainsKey(link.FromProject) || !pending.ContainsKey(link.ToProject))
                throw new InvalidDataException("组合依赖引用了不可用的项目。");
            if (link.FromProject == link.ToProject || !seen.Add(link) || !Enum.IsDefined(link.Type) ||
                Math.Abs((long)link.Lag) > 5000 || link.FromTask == Guid.Empty || link.ToTask == Guid.Empty)
                throw new InvalidDataException("跨项目依赖无效或重复。");
            pending[link.ToProject]++;
        }
        var outgoing = links.ToLookup(link => link.FromProject);
        var queue = new Queue<Guid>(pending.Where(kv => kv.Value == 0).Select(kv => kv.Key));
        var order = new List<Guid>();
        while (queue.TryDequeue(out var project))
        {
            order.Add(project);
            foreach (var link in outgoing[project])
                if (--pending[link.ToProject] == 0) queue.Enqueue(link.ToProject);
        }
        if (order.Count != visible.Length) throw new InvalidDataException("项目间存在循环依赖，请调整交付顺序。");

        var priorities = visible.ToDictionary(p => p.ProjectId, p => p.Priority);
        var summary = new Dictionary<Guid, PortfolioSummary>();
        var bounds = visible.ToDictionary(p => p.ProjectId, _ => new List<ExternalBound>());
        var use = new Dictionary<(Guid, DateOnly), List<(Guid Project, ResourceDay Load)>>();
        int remaining = 500000;
        foreach (var id in order)
        {
            token.ThrowIfCancellationRequested();
            bool full = scope[id] == PortfolioAccess.Full;
            ProjectSchedule result;
            try
            {
                var plan = load(id);
                if (plan is null || plan.Id != id) throw new InvalidDataException("宿主返回了错误的项目。");
                result = new Scheduler(plan, token, bounds[id]).Calculate(null);
            }
            catch (Exception error) when (!full && error is not OperationCanceledException)
            {
                throw new InvalidDataException("受限项目无法排程。");
            }
            var dates = result.Rows.ToDictionary(r => r.Task.Id);
            foreach (var link in outgoing[id])
            {
                if (!dates.TryGetValue(link.FromTask, out var row) || row.Summary)
                    throw new InvalidDataException("跨项目依赖需要可用的叶子任务。");
                bool finish = link.Type is LinkType.FinishStart or LinkType.FinishFinish;
                DateOnly anchor = finish && row.Duration > 0 ? row.Finish.AddDays(1) : row.Start;
                bounds[link.ToProject].Add(new(link.ToTask, anchor, link.Lag,
                    link.Type is LinkType.FinishFinish or LinkType.StartFinish));
            }
            var start = result.Rows.Length == 0 ? result.Plan.Start : result.Rows.Min(r => r.Start);
            summary[id] = new(id, result.Plan.Name, start, result.Finish, priorities[id], full ? result.Budget : null,
                full ? result.EarnedValue : null, full ? result.ActualCost : null);
            if (!full) continue;
            foreach (var r in result.Usage)
            {
                if ((remaining -= r.Allocations.Length) < 0) throw new InvalidDataException("组合资源分配超过 50 万个工作日。");
                var key = (r.Resource.Id, r.Date);
                if (!use.TryGetValue(key, out var items)) use[key] = items = [];
                items.Add((id, r));
            }
        }
        var days = ImmutableArray.CreateBuilder<PortfolioDay>();
        foreach (var pair in use.OrderBy(p => p.Key.Item2).ThenBy(p => p.Key.Item1))
        {
            token.ThrowIfCancellationRequested();
            var sorted = pair.Value.OrderByDescending(x => priorities[x.Project]).ThenBy(x => x.Project).ToArray();
            var resource = sorted[0].Load.Resource;
            if (sorted.Any(x => x.Load.Resource.Kind != resource.Kind))
                throw new InvalidDataException("同一共享资源在各项目中的类型不一致。");
            decimal capacity = sorted.Min(x => x.Load.Resource.Capacity), left = capacity;
            var demand = ImmutableArray.CreateBuilder<PortfolioDemand>(sorted.Length);
            foreach (var (projectId, loadDay) in sorted)
            {
                decimal units = loadDay.Units, available = Math.Min(units, left);
                demand.Add(new(projectId, units, available));
                left -= available;
            }
            days.Add(new(resource.Id, resource.Name, pair.Key.Item2, capacity, demand.MoveToImmutable()));
        }
        return new([.. visible.Select(p => summary[p.ProjectId])], days.ToImmutable());
    }
}
