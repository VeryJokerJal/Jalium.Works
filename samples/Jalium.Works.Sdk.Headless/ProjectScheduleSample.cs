using Jalium.Works.Project;

internal static class ProjectScheduleSample
{
    internal static async Task<int> VerifyAsync(CancellationToken token)
    {
        var monday = new DateOnly(2026, 11, 2);
        var designer = new ProjectResource(Guid.NewGuid(), "设计", Rate: 150);
        var stage = new ProjectTask(Guid.NewGuid(), "交付");
        var work = new ProjectTask(Guid.NewGuid(), "验证", 2, stage.Id, Progress: 50)
            { Assignments = [new(designer.Id)] };
        var milestone = new ProjectTask(Guid.NewGuid(), "上线", 0, stage.Id);
        var plan = ProjectSdk.Create("交付计划", monday) with
        {
            Tasks = [stage, work, milestone], Resources = [designer],
            Calendar = WorkCalendar.Standard with { Exceptions = WorkCalendar.Standard.Exceptions.Add(monday.AddDays(1), 0) },
            Links = [new(work.Id, milestone.Id)]
        };
        string path = Path.Combine(Path.GetTempPath(), $"works-{Guid.NewGuid():N}.jplan");
        try
        {
            await ProjectSdk.SaveCopyAsync(ProjectSdk.CaptureBaseline(ProjectSdk.Schedule(plan), "签批"), path, token);
            var session = await ProjectSdk.OpenAsync(path, token);
            var first = session.Current;
            if (first.Finish != monday.AddDays(3) || first.Rows[0].Duration != 2 || first.Budget != 2400 ||
                first.EarnedValue != 1200 || first.PlannedValue != 1200 || !first.Rows[1].Critical)
                throw new InvalidDataException("Project calendar, roll-up or cost failed.");
            var changed = await session.ApplyAsync(first.Plan with { Links = [new(work.Id, milestone.Id, Lag: 1)] }, token);
            if (changed.Rows[2].FinishVariance != 1 || changed.Finish != monday.AddDays(4))
                throw new InvalidDataException("Baseline variance failed.");
            await session.UndoAsync(changed.Plan.Revision, token);
            var restored = await ProjectSdk.OpenAsync(path, token);
            if (restored.Current.Finish != first.Finish || restored.Current.Plan.Revision != 2)
                throw new InvalidDataException("Project undo failed.");
            var bucket = new ProjectBucket(Guid.NewGuid(), "待核对");
            var sprint = new ProjectSprint(Guid.NewGuid(), "首轮", monday, monday.AddDays(4));
            var card = new ProjectCard
            {
                SprintId = sprint.Id, Labels = ["核对"], Checklist = [new(Guid.NewGuid(), "终审", true)],
                Attachments = [ProjectAttachment.Create("核对.txt", "核对"u8)]
            };
            var draft = restored.Current.Plan;
            var prepared = await restored.ApplyAsync(draft with
            {
                Tasks = draft.Tasks.SetItem(1, draft.Tasks[1] with { Card = card }),
                Buckets = [bucket], Sprints = [sprint]
            }, token);
            await restored.ApplyAsAsync(ProjectSdk.MoveCard(prepared, work.Id, bucket.Id, 0), "项目负责人", token);
            var reopened = (await ProjectSdk.OpenAsync(path, token)).Current;
            var item = ProjectSdk.Board(reopened)[1].Items.Single();
            if (item.Assignees.Single().Id != designer.Id || item.Sprint?.Id != sprint.Id ||
                !item.Task.Card.Attachments.Single().GetBytes().AsSpan().SequenceEqual("核对"u8) ||
                !item.Task.Card.Checklist.Single().Completed || reopened.Plan.BoardHistory[^1].Change != BoardChange.Moved)
                throw new InvalidDataException("Board card metadata or movement history was lost.");
            var other = ProjectSdk.Create("后续", monday) with { Tasks = [new(Guid.NewGuid(), "后续任务")] };
            var portfolio = ProjectSdk.Portfolio([new(plan.Id), new(other.Id)],
                [new(plan.Id, work.Id, other.Id, other.Tasks[0].Id)],
                id => id == plan.Id ? PortfolioAccess.Dates : PortfolioAccess.Full,
                id => id == plan.Id ? reopened.Plan : other, token);
            if (portfolio.VisibleBudget != 0 || portfolio.Workload.Length != 0 ||
                portfolio.Projects.Single(p => p.ProjectId == other.Id).Start != monday.AddDays(3))
                throw new InvalidDataException("Portfolio visibility or dependency failed.");
            Console.WriteLine("WORKS_PROJECT_BOARD_OK");
        }
        finally { File.Delete(path); }
        Console.WriteLine("WORKS_PROJECT_SCHEDULE_OK");
        return 0;
    }
}
