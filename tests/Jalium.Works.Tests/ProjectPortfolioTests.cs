using Jalium.Works.Project;

namespace Jalium.Works.Tests;

public sealed class ProjectPortfolioTests
{
    private static readonly DateOnly Monday = new(2026, 11, 2);
    private static ProjectPlan Plan(string name, int duration, ProjectResource resource)
    {
        var task = new ProjectTask(Guid.NewGuid(), name + "任务", duration)
            { Assignments = [new(resource.Id)] };
        return ProjectSdk.Create(name, Monday) with { Tasks = [task], Resources = [resource] };
    }

    [Theory]
    [InlineData(LinkType.FinishStart, 0, 3)]
    [InlineData(LinkType.FinishStart, -1, 2)]
    [InlineData(LinkType.StartStart, 1, 1)]
    [InlineData(LinkType.FinishFinish, 1, 2)]
    [InlineData(LinkType.StartFinish, 4, 2)]
    public void Cross_plan_handoffs_use_receiving_calendar_and_leave_snapshots_unmodified(LinkType type, int lag, int offset)
    {
        var person = new ProjectResource(Guid.NewGuid(), "林");
        var a = Plan("甲", 3, person);
        var b = Plan("乙", 2, person);
        var result = ProjectSdk.Portfolio([new(b.Id), new(a.Id)], [new(a.Id, a.Tasks[0].Id, b.Id, b.Tasks[0].Id, type, lag)],
            _ => PortfolioAccess.Full, id => id == a.Id ? a : b);
        Assert.Equal(Monday.AddDays(offset), result.Projects.Single(p => p.ProjectId == b.Id).Start);
        Assert.Equal(Monday, ProjectSdk.Schedule(b).Rows[0].Start);
    }

    [Fact]
    public void Capacity_follows_priority_and_restricted_projects_do_not_contribute_to_totals()
    {
        var person = new ProjectResource(Guid.NewGuid(), "林", Rate: 100);
        var a = Plan("甲", 1, person);
        var b = Plan("乙", 1, person);
        var c = Plan("丙", 2, person with { Name = "未公开", Rate = 9999 });
        var denied = Guid.NewGuid();
        var report = ProjectSdk.Portfolio([new(a.Id, 10), new(b.Id, 100), new(c.Id), new(denied)], [],
            id => id == denied ? PortfolioAccess.None : id == c.Id ? PortfolioAccess.Dates : PortfolioAccess.Full,
            id => id == a.Id ? a : id == b.Id ? b : id == c.Id ? c : throw new InvalidOperationException("unauthorized read"));
        Assert.Equal(3, report.Projects.Length);
        Assert.Null(report.Projects.Single(p => p.ProjectId == c.Id).Budget);
        Assert.True(report.HasRestrictedDetails);
        Assert.Equal(1600, report.VisibleBudget);
        var day = Assert.Single(report.Workload);
        Assert.Equal("林", day.ResourceName);
        Assert.Equal(1, day.Shortfall);
        Assert.Equal(1, day.Projects.Single(p => p.ProjectId == b.Id).Available);
        Assert.Equal(0, day.Projects.Single(p => p.ProjectId == a.Id).Available);
        Assert.DoesNotContain(day.Projects, p => p.ProjectId == c.Id);
    }

    [Fact]
    public void Invalid_graph_and_hidden_handoffs_are_rejected_before_loading_any_plan()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var edge = new PortfolioLink(a, Guid.NewGuid(), b, Guid.NewGuid());
        ProjectPlan Never(Guid _) => throw new InvalidOperationException("unexpected read");
        Assert.Throws<InvalidDataException>(() => ProjectSdk.Portfolio([new(a), new(b)],
            [edge, new(b, Guid.NewGuid(), a, Guid.NewGuid())], _ => PortfolioAccess.Full, Never));
        Assert.Throws<InvalidDataException>(() => ProjectSdk.Portfolio([new(a), new(b)], [edge],
            id => id == b ? PortfolioAccess.None : PortfolioAccess.Full, Never));
        var error = Assert.Throws<InvalidDataException>(() => ProjectSdk.Portfolio([new(a)], [],
            _ => PortfolioAccess.Dates, _ => throw new InvalidDataException("private rate")));
        Assert.DoesNotContain("private rate", error.ToString());
    }

    [Fact]
    public void Lag_can_expire_before_the_successor_project_begins()
    {
        var resource = new ProjectResource(Guid.NewGuid(), "共享");
        var a = Plan("甲", 1, resource);
        var b = Plan("乙", 1, resource) with { Start = Monday.AddDays(7) };
        var report = ProjectSdk.Portfolio([new(a.Id), new(b.Id)],
            [new(a.Id, a.Tasks[0].Id, b.Id, b.Tasks[0].Id, Lag: 2)],
            _ => PortfolioAccess.Full, id => id == a.Id ? a : b);
        Assert.Equal(b.Start, report.Projects.Single(s => s.ProjectId == b.Id).Start);
    }
}
