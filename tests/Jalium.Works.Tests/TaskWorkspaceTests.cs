using System.Text;
using Jalium.Works.Mail;

namespace Jalium.Works.Tests;

public sealed class TaskWorkspaceTests
{
    [Fact]
    public async Task FlaggedMailKeepsOneSharedTaskAcrossEntryPointsAndRestarts()
    {
        using var storage = new Sandbox();
        var mailbox = await MailSdk.OpenWorkspaceAsync(storage.Path);
        byte[] bytes = Encoding.UTF8.GetBytes("From: work@example.test\r\nTo: inbox@example.test\r\nSubject: Review the draft\r\n\r\nReady for review.\r\n");
        using var source = new MemoryStream(bytes);
        var message = await mailbox.ImportEmlAsync(source);
        await mailbox.UpdateMessagesAsync([message.Item.Id], isFlagged: true);
        var first = await TasksSdk.OpenAsync(storage.Path);
        var second = await TasksSdk.OpenAsync(storage.Path);
        var flagged = Assert.Single(await mailbox.GetFlaggedAsync());
        var linked = await Task.WhenAll(first.EnsureMailTaskAsync(flagged), second.EnsureMailTaskAsync(message));
        Assert.Equal(linked[0].Id, linked[1].Id);
        Assert.Equal("Review the draft", linked[0].Definition.Title);
        await second.SetCompletedAsync(linked[1].Key, linked[1].Revision, true);
        var reopened = await TasksSdk.OpenAsync(storage.Path);
        var fromMail = await reopened.FindByMailAsync(message.Item.Id);
        Assert.NotNull(fromMail);
        Assert.True(fromMail.IsCompleted);
        var snapshot = await first.SnapshotAsync();
        Assert.Empty(TasksSdk.Query(snapshot, TaskListKind.Open, DateTimeOffset.UtcNow, "UTC"));
        Assert.Equal(fromMail.Id, Assert.Single(TasksSdk.Query(snapshot, TaskListKind.Completed, DateTimeOffset.UtcNow, "UTC")).Id);
        var restored = await first.SetCompletedAsync(fromMail.Key, fromMail.Revision, false);
        Assert.False(restored.IsCompleted);
        Assert.Empty(restored.History);
        using var exported = new MemoryStream();
        await mailbox.ExportEmlAsync(message.Item.Id, exported);
        Assert.Equal(bytes, exported.ToArray());
        await mailbox.UpdateMessagesAsync([message.Item.Id], MailFolder.Trash);
        Assert.Empty(await mailbox.GetFlaggedAsync());
        Assert.Equal(message.Item.Id, (await reopened.FindByMailAsync(message.Item.Id))?.SourceMessageId);
    }

    [Fact]
    public async Task RepeatingDeadlineAndSubtasksAdvanceExactlyOnceAcrossDaylightSaving()
    {
        using var storage = new Sandbox();
        var first = await TasksSdk.OpenAsync(storage.Path);
        var second = await TasksSdk.OpenAsync(storage.Path);
        var start = CalendarWallTime.Resolve(new(2026, 3, 7, 9, 0, 0), "America/New_York");
        var subtask = new TaskSubtask(Guid.NewGuid(), "核对数据");
        var work = await first.CreateAsync(new("Review", start, new(CalendarFrequency.Daily, Count: 3)) { Subtasks = [subtask] });
        work = await first.SetSubtaskCompletedAsync(work.Key, work.Revision, subtask.Id, true);
        work = await first.SetMyDayAsync(work.Id, work.Revision, new(2026, 3, 7));
        var viewerNow = new DateTimeOffset(2026, 3, 7, 14, 0, 0, TimeSpan.Zero);
        Assert.Single(TasksSdk.Query(await first.SnapshotAsync(), TaskListKind.MyDay, viewerNow, "UTC"));
        Assert.Single((await first.SnapshotAsync()).Tasks);

        var submitted = await Task.WhenAll(Complete(first, work), Complete(second, work));
        Assert.Single(submitted, item => item is not null);
        var advanced = Assert.Single((await second.SnapshotAsync()).Tasks);
        Assert.Equal(new DateTimeOffset(2026, 3, 8, 13, 0, 0, TimeSpan.Zero), advanced.Due?.Instant);
        Assert.Empty(advanced.CompletedSubtasks);
        Assert.Null(advanced.MyDay);
        Assert.Equal(work.Key, Assert.Single(advanced.History).Occurrence);
        Assert.Equal(subtask.Id, Assert.Single(advanced.History[0].CompletedSubtasks));
        Assert.Empty(TasksSdk.Query(await first.SnapshotAsync(), TaskListKind.MyDay, viewerNow, "Asia/Tokyo"));
        var edited = await second.UpdateAsync(advanced.Id, advanced.Revision, advanced.Definition with { Notes = "revise without resetting" });
        Assert.Equal(advanced.Key, edited.Key);
        Assert.Equal(advanced.Due, edited.Due);
        var finalDue = await first.SetCompletedAsync(edited.Key, edited.Revision, true);
        Assert.Equal(new DateOnly(2026, 3, 9), DateOnly.FromDateTime(finalDue.Due!.Local));
        var finished = await second.SetCompletedAsync(finalDue.Key, finalDue.Revision, true);
        Assert.True(finished.IsCompleted);
        Assert.Equal(3, finished.History.Length);
    }

    [Fact]
    public async Task ReminderDismissalIsDurableAndTheNextOccurrenceHasItsOwnClaim()
    {
        using var storage = new Sandbox();
        var session = await TasksSdk.OpenAsync(storage.Path);
        var deadline = CalendarWallTime.Resolve(new(2026, 11, 1, 1, 30, 0), "America/New_York", preferLaterOverlap: true);
        var task = await session.CreateAsync(new("Daily review", deadline, new(CalendarFrequency.Daily), ReminderMinutes: 10));
        Assert.Empty(await session.RefreshRemindersAsync(deadline.Instant.AddMinutes(-11)));
        var start = deadline.Instant.AddMinutes(-10);
        var duplicates = await Task.WhenAll(session.RefreshRemindersAsync(start), session.RefreshRemindersAsync(start));
        Assert.All(duplicates, list => Assert.Equal(task.Key, Assert.Single(list).Occurrence));
        Assert.Equal(2, (await session.SnapshotAsync()).Revision);
        Assert.True(await session.DismissReminderAsync(task.Key));
        var restarted = await TasksSdk.OpenAsync(storage.Path);
        Assert.Empty(await restarted.RefreshRemindersAsync(start.AddMinutes(1)));
        var next = await restarted.SetCompletedAsync(task.Key, task.Revision, true);
        var pending = Assert.Single(await restarted.RefreshRemindersAsync(next.Due!.Instant.AddMinutes(-10)));
        Assert.Equal(next.Key, pending.Occurrence);
        Assert.NotEqual(task.Key, pending.Occurrence);
    }

    [Fact]
    public async Task InvalidSchedulingKeepsTheLastCommittedState()
    {
        using var storage = new Sandbox();
        var session = await TasksSdk.OpenAsync(storage.Path);
        await Assert.ThrowsAsync<InvalidDataException>(() => session.CreateAsync(new("Mismatched", Repeat: new(CalendarFrequency.Weekly))));
        Assert.Equal(0, (await session.SnapshotAsync()).Revision);
        var task = await session.CreateAsync(new("ＡＢＣ 复核"));
        await Assert.ThrowsAsync<InvalidDataException>(() => session.UpdateAsync(task.Id, task.Revision, new("", ReminderMinutes: 3)));
        var found = Assert.Single(TasksSdk.Query(await session.SnapshotAsync(), TaskListKind.Open, DateTimeOffset.UtcNow, "UTC", "abc 复核"));
        Assert.Equal(task.Revision, found.Revision);
        Assert.Equal(task.Id, found.Id);
    }

    private static async Task<WorkTask?> Complete(TaskWorkspaceSession session, WorkTask current)
    {
        try { return await session.SetCompletedAsync(current.Key, current.Revision, true); }
        catch (MailRevisionException) { return null; }
    }

    private sealed class Sandbox : IDisposable
    {
        internal string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "works-tasks-tests-" + Guid.NewGuid().ToString("N"));
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); }
    }
}
