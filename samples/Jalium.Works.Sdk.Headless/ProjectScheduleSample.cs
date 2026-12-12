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
        }
        finally { File.Delete(path); }
        Console.WriteLine("WORKS_PROJECT_SCHEDULE_OK");
        return 0;
    }
}
