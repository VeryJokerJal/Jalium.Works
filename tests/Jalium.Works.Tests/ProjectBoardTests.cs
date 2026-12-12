using System.Collections.Immutable;
using Jalium.Works.Project;

namespace Jalium.Works.Tests;

public sealed class ProjectBoardTests
{
    private static readonly DateOnly Monday = new(2026, 11, 2);
    private static ProjectPlan Sample()
    {
        var owner = new ProjectResource(Guid.NewGuid(), "李欣", Rate: 80);
        var group = new ProjectTask(Guid.NewGuid(), "发布");
        var sprint = new ProjectSprint(Guid.NewGuid(), "第 1 轮", Monday, Monday.AddDays(2));
        var a = new ProjectTask(Guid.NewGuid(), "验证", 2, group.Id, Progress: 20)
        {
            Assignments = [new(owner.Id, 0.5m)],
            Card = new()
            {
                SprintId = sprint.Id, Labels = ["体验", "审查"], Notes = "离线核对",
                Checklist = [new(Guid.NewGuid(), "交付", true)],
                Attachments = [ProjectAttachment.Create("摘要.txt", "计划正文"u8)]
            }
        };
        var b = new ProjectTask(Guid.NewGuid(), "交付", 0, group.Id, Progress: 100);
        var c = new ProjectTask(Guid.NewGuid(), "验收", 2) { Card = new() { SprintId = sprint.Id } };
        return ProjectSdk.Create("交付", Monday) with
        {
            Resources = [owner], Tasks = [group, a, b, c], Links = [new(a.Id, b.Id), new(a.Id, c.Id)],
            Buckets = [new(Guid.NewGuid(), "本周"), new(Guid.NewGuid(), "复核")], Sprints = [sprint]
        };
    }

    [Fact]
    public void Existing_schedules_project_leaf_cards_and_derive_progress_and_sprint_overflow()
    {
        var plan = Sample();
        var board = ProjectSdk.Board(ProjectSdk.Schedule(plan));
        Assert.Equal(3, board.Length);
        Assert.Equal([CardStatus.InProgress, CardStatus.Completed, CardStatus.NotStarted], board[0].Items.Select(i => i.Status));
        Assert.False(board[0].Items[0].OutsideSprint);
        Assert.True(board[0].Items[2].OutsideSprint);
        Assert.Equal("李欣", Assert.Single(board[0].Items[0].Assignees).Name);
        Assert.DoesNotContain(ProjectView.Workload, ProjectSdk.AvailableViews(false));
        Assert.Contains(ProjectView.Portfolio, ProjectSdk.AvailableViews(true));
    }

    [Fact]
    public async Task Cross_column_move_keeps_outline_allocation_and_history_across_undo_redo_and_disk()
    {
        var plan = Sample();
        var card = plan.Tasks[1];
        string path = Path.Combine(Path.GetTempPath(), $"board-{Guid.NewGuid():N}.jplan");
        try
        {
            await ProjectSdk.SaveCopyAsync(plan, path);
            var session = await ProjectSdk.OpenAsync(path);
            var before = session.Current;
            var moved = ProjectSdk.MoveCard(before, card.Id, plan.Buckets[0].Id, 0);
            var next = await session.ApplyAsAsync(moved, "编辑者");
            Assert.Equal(before.Rows.Select(r => (r.Task.Id, r.Outline, r.Start, r.Finish, r.Budget)),
                next.Rows.Select(r => (r.Task.Id, r.Outline, r.Start, r.Finish, r.Budget)));
            var entry = Assert.Single(next.Plan.BoardHistory);
            Assert.Equal(BoardChange.Moved, entry.Change);
            Assert.Equal("编辑者", entry.Actor);
            Assert.Equal(plan.Resources[0].Id, Assert.Single(entry.Assignees));
            await session.UndoAsync(1);
            Assert.Equal(card.Id, ProjectSdk.Board(session.Current)[0].Items[0].Task.Id);
            await session.RedoAsync(2);
            var reopened = await ProjectSdk.OpenAsync(path);
            var restored = Assert.Single(ProjectSdk.Board(reopened.Current)[1].Items).Task;
            Assert.Equal(card.Assignments[0], Assert.Single(restored.Assignments));
            Assert.Equal(card.Card.Checklist[0], Assert.Single(restored.Card.Checklist));
            Assert.Equal("计划正文"u8.ToArray(), restored.Card.Attachments[0].GetBytes());
            Assert.Equal([BoardOperation.Apply, BoardOperation.Undo, BoardOperation.Redo],
                reopened.Current.Plan.BoardHistory.Select(e => e.Operation));
            var changed = await reopened.ApplyAsync(reopened.Current.Plan with { BoardHistory = [] });
            Assert.Equal(3, changed.Plan.BoardHistory.Length);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Within_column_slot_excludes_source_and_removing_bucket_appends_in_order()
    {
        var plan = Sample();
        var session = ProjectSdk.FromPlan(plan);
        var a = plan.Tasks[1].Id;
        var b = plan.Tasks[2].Id;
        var c = plan.Tasks[3].Id;
        var bucket = plan.Buckets[1].Id;
        Assert.Same(plan, ProjectSdk.MoveCard(session.Current, a, null, 0));
        var reordered = await session.ApplyAsync(ProjectSdk.MoveCard(session.Current, a, null, 2));
        Assert.Equal([b, c, a], ProjectSdk.Board(reordered)[0].Items.Select(t => t.Task.Id));
        Assert.Contains(reordered.Plan.BoardHistory, h => h.TaskId == a && h.FromIndex == 0 && h.ToIndex == 2);
        await session.ApplyAsync(ProjectSdk.MoveCard(session.Current, b, bucket, 0));
        await session.ApplyAsync(ProjectSdk.MoveCard(session.Current, a, bucket, 0));
        var removed = await session.ApplyAsync(ProjectSdk.RemoveBucket(session.Current, bucket));
        Assert.Equal([c, a, b], ProjectSdk.Board(removed)[0].Items.Select(t => t.Task.Id));
        var cleared = await session.ApplyAsync(ProjectSdk.RemoveSprint(removed.Plan, plan.Sprints[0].Id));
        Assert.All(cleared.Rows, r => Assert.Null(r.Task.Card.SprintId));
    }

    [Fact]
    public async Task Rejected_edits_cannot_publish_or_erase_history()
    {
        var session = ProjectSdk.FromPlan(Sample());
        var plan = session.Current.Plan;
        var a = plan.Tasks[1];
        Assert.Throws<InvalidDataException>(() => ProjectSdk.MoveCard(session.Current, plan.Tasks[0].Id, null, 0));
        Assert.Throws<InvalidDataException>(() => ProjectSdk.MoveCard(session.Current, a.Id, Guid.NewGuid(), 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ProjectSdk.MoveCard(session.Current, a.Id, null, 3));
        await Assert.ThrowsAsync<InvalidDataException>(() => session.ApplyAsAsync(plan, " "));
        await Assert.ThrowsAsync<InvalidDataException>(() => session.ApplyAsync(plan with { Buckets = [.. plan.Buckets, plan.Buckets[0]] }));
        await Assert.ThrowsAsync<InvalidDataException>(() => session.ApplyAsync(plan with { Sprints = [] }));
        var duplicate = a.Card.Checklist[0];
        var invalid = a with { Card = a.Card with { Checklist = [duplicate, duplicate] } };
        await Assert.ThrowsAsync<InvalidDataException>(() => session.ApplyAsync(plan with { Tasks = plan.Tasks.Replace(a, invalid) }));
        Assert.False(session.CanUndo);
        Assert.Empty(session.Current.Plan.BoardHistory);
        await session.ApplyAsync(ProjectSdk.MoveCard(session.Current, a.Id, null, 1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ApplyAsync(plan));
        Assert.Equal(1, session.Current.Plan.Revision);
    }

    [Fact]
    public async Task Attachments_are_bounded_integrity_checked_and_cannot_replace_existing_files()
    {
        Assert.Throws<InvalidDataException>(() => ProjectAttachment.Create("../file", [1]));
        Assert.Throws<InvalidDataException>(() => ProjectAttachment.Create("big", new byte[ProjectAttachment.MaxBytes + 1]));
        var file = ProjectAttachment.Create("item.bin", [1, 2, 3]);
        Assert.Throws<InvalidDataException>(() => (file with { Base64 = "AA==" }).GetBytes());
        string path = Path.Combine(Path.GetTempPath(), $"attachment-{Guid.NewGuid():N}.bin");
        try
        {
            await file.SaveCopyAsync(path);
            Assert.Equal(file.Sha256, (await ProjectAttachment.ReadAsync(path)).Sha256);
            await Assert.ThrowsAsync<IOException>(() => file.SaveCopyAsync(path));
            Assert.Equal(file.GetBytes(), await File.ReadAllBytesAsync(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Legacy_files_need_no_manual_upgrade()
    {
        string path = Path.Combine(Path.GetTempPath(), $"legacy-{Guid.NewGuid():N}.jplan");
        try
        {
            await File.WriteAllTextAsync(path, """
                {"format":1,"id":"763399a0-d40d-4218-89a3-3ba02e559424","name":"旧计划","start":"2026-11-01","statusDate":"2026-11-01",
                 "tasks":[{"id":"c5075d99-10f2-449e-80ab-51192ab7e64c","name":"旧任务"}]}
                """);
            var bytes = await File.ReadAllBytesAsync(path);
            var session = await ProjectSdk.OpenAsync(path);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
            Assert.Equal("旧任务", Assert.Single(Assert.Single(ProjectSdk.Board(session.Current)).Items).Task.Name);
            Assert.Empty(session.Current.Plan.BoardHistory);
            await session.ApplyAsync(session.Current.Plan with { Buckets = [new(Guid.NewGuid(), "队列")] });
            var reopened = await ProjectSdk.OpenAsync(path);
            Assert.Equal(2, reopened.Current.Plan.Format);
            Assert.Equal("队列", Assert.Single(reopened.Current.Plan.Buckets).Name);
            Assert.Equal("旧任务", Assert.Single(reopened.Current.Rows).Task.Name);
        }
        finally { File.Delete(path); }
    }
}
