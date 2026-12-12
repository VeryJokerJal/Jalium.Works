using System.Collections.Immutable;
using Jalium.Works.Project;

namespace Jalium.Works.Tests;

public class ProjectTests
{
    private static readonly DateOnly Monday = new(2026, 11, 2);
    private static ProjectPlan Plan(params ProjectTask[] tasks) => ProjectSdk.Create("排程", Monday) with { Tasks = [.. tasks] };
    private static ProjectTask Item(string name, int duration = 1) => new(Guid.NewGuid(), name, duration);

    [Theory]
    [InlineData(LinkType.FinishStart, 0, 3)]
    [InlineData(LinkType.FinishStart, -1, 2)]
    [InlineData(LinkType.FinishStart, 2, 7)]
    [InlineData(LinkType.StartStart, 2, 2)]
    [InlineData(LinkType.FinishFinish, 1, 2)]
    [InlineData(LinkType.StartFinish, 3, 1)]
    public void Four_link_types_use_working_boundaries(LinkType type, int lag, int offset)
    {
        var a = Item("起草", 3);
        var b = Item("校对", 2);
        var result = ProjectSdk.Schedule(Plan(b, a) with { Links = [new(a.Id, b.Id, type, lag)] });
        Assert.Equal(Monday.AddDays(offset), result.Rows[0].Start);
        Assert.All(result.Rows, row => Assert.True(row.Critical));
    }

    [Fact]
    public void Overlapping_children_roll_up_without_charging_parent_twice()
    {
        var a = Item("总览", 100);
        var b = Item("一", 4) with { ParentId = a.Id, FixedCost = 240, Progress = 50 };
        var c = Item("二", 3) with { ParentId = a.Id, FixedCost = 60, Progress = 100 };
        var d = Item("子阶段", 20) with { ParentId = a.Id };
        var result = ProjectSdk.Schedule(Plan(c, a, d, b with { ParentId = d.Id }));
        Assert.Equal(["1", "1.1", "1.2", "1.2.1"], result.Rows.Select(row => row.Outline));
        Assert.Equal(4, result.Rows[0].Duration);
        Assert.Equal(60, result.Rows[0].Progress);
        Assert.Equal(300, result.Budget);
        Assert.Equal(180, result.EarnedValue);
        Assert.Equal(1, result.Rows[1].FreeFloat);
    }

    [Fact]
    public void Calendars_intersect_and_overrides_take_precedence_over_the_week()
    {
        WorkCalendar Off(int offset, decimal hours) => WorkCalendar.Standard with
            { Exceptions = ImmutableDictionary<DateOnly, decimal>.Empty.Add(Monday.AddDays(offset), hours) };
        var r = new ProjectResource(Guid.NewGuid(), "设备", Rate: 10, Kind: ResourceKind.Equipment, Calendar: Off(1, 0));
        var task = Item("验证", 3) with { Assignments = [new(r.Id)], Calendar = Off(2, 4) };
        var release = Item("发布", 0);
        var plan = Plan(task, release) with { Calendar = Off(0, 0), Resources = [r], Links = [new(task.Id, release.Id)] };
        var result = ProjectSdk.Schedule(plan);
        Assert.Equal(Monday.AddDays(2), result.Rows[0].Start);
        Assert.Equal(20, result.Rows[0].WorkHours);
        Assert.Equal(Monday.AddDays(7), result.Finish);
        Assert.Equal(200, result.Budget);
        Assert.Equal(0, result.PlannedValue);
        var reset = ProjectSdk.Schedule(plan with { Calendar = Off(5, 8), Tasks = [Item("加班", 6)], Links = [] });
        Assert.Equal(Monday.AddDays(5), reset.Finish);
    }

    [Fact]
    public void Free_and_total_float_diverge_then_recompute_against_each_baseline()
    {
        var a = Item("长任务", 5);
        var b = Item("并行");
        var c = Item("完成");
        var plan = Plan(a, b, c) with { Links = [new(b.Id, c.Id)] };
        var first = ProjectSdk.Schedule(plan);
        Assert.Equal(3, first.Rows[1].TotalFloat);
        Assert.Equal(0, first.Rows[1].FreeFloat);
        var changed = ProjectSdk.CaptureBaseline(first, "原始") with { Links = [new(a.Id, b.Id), new(b.Id, c.Id)] };
        changed = ProjectSdk.CaptureBaseline(ProjectSdk.Schedule(changed), "调整");
        var result = ProjectSdk.Schedule(changed, "原始");
        Assert.All(result.Rows, row => Assert.True(row.Critical));
        Assert.Equal(7, result.Rows[1].FinishVariance);
        Assert.Equal(0, ProjectSdk.Schedule(changed).Rows[1].FinishVariance);
        Assert.Throws<InvalidDataException>(() => ProjectSdk.CaptureBaseline(result, "调整"));
    }

    [Fact]
    public void Cycle_message_names_the_actual_cycle_and_invalid_edits_do_not_publish()
    {
        var a = Item("设计");
        var b = Item("开发");
        var c = Item("交付");
        var plan = Plan(c, b, a);
        var error = Assert.Throws<InvalidDataException>(() => ProjectSdk.Schedule(plan with
            { Links = [new(a.Id, b.Id), new(b.Id, a.Id), new(b.Id, c.Id)] }));
        Assert.Contains("设计", error.Message);
        Assert.Contains("开发", error.Message);
        Assert.DoesNotContain("交付", error.Message);
        Assert.Throws<InvalidDataException>(() => ProjectSdk.Schedule(Plan(a with { ParentId = b.Id }, b with { ParentId = a.Id })));
        Assert.Throws<InvalidDataException>(() => ProjectSdk.Schedule(Plan(a with { Assignments = [new(Guid.NewGuid())] })));
        Assert.Throws<InvalidDataException>(() => ProjectSdk.Schedule(plan with { Links = [new(a.Id, c.Id), new(a.Id, c.Id)] }));
    }

    [Fact]
    public void Fixed_finish_is_inclusive_and_impossible_constraints_are_identified()
    {
        var a = Item("审批", 2) with { Rule = StartRule.FixedFinish, Constraint = Monday.AddDays(7), Deadline = Monday.AddDays(4) };
        var b = Item("签约") with { Rule = StartRule.FixedStart, Constraint = Monday.AddDays(7) };
        var result = ProjectSdk.Schedule(Plan(a));
        Assert.Equal(Monday.AddDays(4), result.Rows[0].Start);
        Assert.True(result.Rows[0].MissedDeadline);
        Assert.Contains("签约", Assert.Throws<InvalidDataException>(() => ProjectSdk.Schedule(
            Plan(a, b) with { Links = [new(a.Id, b.Id)] })).Message);
        Assert.Throws<InvalidDataException>(() => ProjectSdk.Schedule(Plan(b with { Constraint = Monday.AddDays(6) })));
    }

    [Fact]
    public void Daily_usage_reports_people_material_cost_and_earned_value_at_status()
    {
        var person = new ProjectResource(Guid.NewGuid(), "预算员", 1, 50);
        var stock = new ProjectResource(Guid.NewGuid(), "备件", 2, 10, ResourceKind.Material);
        var task = Item("检查", 3) with { Progress = 50, ActualHours = 10, ActualCost = 700,
            Assignments = [new(person.Id, 1, WorkProfile.FrontLoaded), new(stock.Id, 2)] };
        var plan = Plan(task) with { Resources = [person, stock] };
        var result = ProjectSdk.Schedule(plan);
        Assert.Equal(task.Id, Assert.Single(Assert.Single(result.Conflicts).Allocations).TaskId);
        Assert.Equal(24, result.Rows[0].WorkHours);
        Assert.Equal(10, result.Rows[0].ActualHours);
        Assert.Equal(2, result.Rows[0].RemainingDays);
        Assert.Equal(1260, result.Budget);
        Assert.Equal(620, result.PlannedValue);
        Assert.Equal(630, result.EarnedValue);
        Assert.Equal(0.9m, result.CostIndex);
        Assert.Equal(0.5m, ProjectSdk.Schedule(plan with { StatusDate = Monday.AddDays(2) }).ScheduleIndex);
    }

    [Fact]
    public async Task Leveling_respects_priority_and_deadline_and_undo_restores_overallocation()
    {
        var resource = new ProjectResource(Guid.NewGuid(), "主持人");
        var a = Item("访谈") with { Assignments = [new(resource.Id)] };
        var b = Item("周会") with { Priority = 900, Assignments = [new(resource.Id)], Deadline = Monday };
        var plan = Plan(a, b) with { Resources = [resource] };
        var session = ProjectSdk.FromPlan(plan);
        var leveled = await session.ApplyAsync(ProjectSdk.SuggestLeveling(plan));
        Assert.Empty(leveled.Conflicts);
        Assert.Equal(Monday.AddDays(1), leveled.Rows[0].Start);
        Assert.Equal(Monday, leveled.Rows[1].Start);
        Assert.Single((await session.UndoAsync(1)).Conflicts);
        Assert.Empty((await session.RedoAsync(2)).Conflicts);
        var pinned = plan with { Tasks = [a with { Deadline = Monday }, b] };
        Assert.Same(pinned, ProjectSdk.SuggestLeveling(pinned));
    }

    [Fact]
    public void Leveling_cannot_move_a_successor_with_actuals_even_indirectly()
    {
        var r = new ProjectResource(Guid.NewGuid(), "测试组");
        var a = Item("验证") with { Assignments = [new(r.Id)] };
        var b = Item("回归") with { Assignments = [new(r.Id)], ActualHours = 1 };
        var c = Item("归档") with { ActualCost = 100 };
        var plan = Plan(a, b, c) with { Resources = [r], Links = [new(a.Id, c.Id)] };
        Assert.Same(plan, ProjectSdk.SuggestLeveling(plan));
    }

    [Fact]
    public async Task File_edits_are_atomic_conflicts_and_failed_validation_preserve_history()
    {
        var path = Path.Combine(Path.GetTempPath(), $"project-{Guid.NewGuid():N}.jplan");
        try
        {
            var session = await ProjectSdk.OpenOrCreateAsync(path);
            Assert.False(File.Exists(path));
            var a = Item("提交");
            var initial = await session.ApplyAsync(session.Current.Plan with { Tasks = [a] });
            var stale = await ProjectSdk.OpenAsync(path);
            await Assert.ThrowsAsync<InvalidDataException>(() => session.ApplyAsync(initial.Plan with { Tasks = [a, a] }));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.ApplyAsync(initial.Plan, new(true)));
            Assert.Same(initial, session.Current);
            await session.UndoAsync(1);
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.ApplyAsync(initial.Plan));
            await Assert.ThrowsAsync<IOException>(() => stale.ApplyAsync(stale.Current.Plan));
            await Assert.ThrowsAsync<IOException>(() => ProjectSdk.SaveCopyAsync(initial.Plan, path));
            Assert.False(stale.CanUndo);
            Assert.Empty((await ProjectSdk.OpenAsync(path)).Current.Rows);
            await session.RedoAsync(2);
            Assert.Equal(a.Id, Assert.Single((await ProjectSdk.OpenAsync(path)).Current.Rows).Task.Id);
            Assert.False(File.Exists(path + ".lock"));
            await File.WriteAllTextAsync(path, "{\"format\":99}");
            await Assert.ThrowsAsync<InvalidDataException>(() => ProjectSdk.OpenAsync(path));
        }
        finally { File.Delete(path); }
    }
}
