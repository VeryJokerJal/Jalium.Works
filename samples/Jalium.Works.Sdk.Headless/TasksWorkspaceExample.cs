using System.Text;
using Jalium.Works.Mail;

internal static class TasksWorkspaceExample
{
    internal static async Task<int> RunAsync(string directory, CancellationToken token)
    {
        string root = Path.GetFullPath(directory);
        Directory.CreateDirectory(root);
        string mailboxPath = Path.Combine(root, "profile", "Mail");
        var mailbox = await MailSdk.OpenWorkspaceAsync(mailboxPath, token);
        byte[] bytes = Encoding.UTF8.GetBytes("From: review@example.test\r\nTo: outbox@example.test\r\nSubject: Review the file plan\r\n\r\nPlease review the attached plan.\r\n");
        await File.WriteAllBytesAsync(Path.Combine(root, "review.eml"), bytes, token);
        using var eml = new MemoryStream(bytes);
        var message = await mailbox.ImportEmlAsync(eml, cancellationToken: token);
        await mailbox.UpdateMessagesAsync([message.Item.Id], isFlagged: true, cancellationToken: token);
        var tasks = await TasksSdk.OpenAsync(mailboxPath, token);
        var linked = await tasks.EnsureMailTaskAsync((await mailbox.GetFlaggedAsync(token)).Single(), token);
        var reused = await tasks.EnsureMailTaskAsync(message, token);
        if (reused.Id != linked.Id) throw new InvalidDataException("One flagged message generated duplicate tasks.");
        var clock = CalendarWallTime.Resolve(new(2026, 3, 7, 9, 0, 0), "America/New_York");
        var subtask = new TaskSubtask(Guid.NewGuid(), "Review source estimates");
        linked = await tasks.UpdateAsync(linked.Id, linked.Revision, linked.Definition with
        {
            Start = clock, Repeat = new(CalendarFrequency.Daily, Count: 3), ReminderMinutes = 20, Subtasks = [subtask]
        }, token);
        linked = await tasks.SetSubtaskCompletedAsync(linked.Key, linked.Revision, subtask.Id, true, token);
        linked = await tasks.SetMyDayAsync(linked.Id, linked.Revision, new(2026, 3, 7), token);
        if (TasksSdk.Query(await tasks.SnapshotAsync(token), TaskListKind.MyDay, clock.Instant, "UTC").Single().Id != linked.Id)
            throw new InvalidDataException("My Day failed to retain the task.");
        var firstReminder = (await tasks.RefreshRemindersAsync(clock.Instant.AddMinutes(-20), token)).Single();
        if (firstReminder.Occurrence != linked.Key || !await tasks.DismissReminderAsync(linked.Key, token))
            throw new InvalidDataException("The reminder could not be dismissed.");

        var reopened = await TasksSdk.OpenAsync(mailboxPath, token);
        if (!(await reopened.RefreshRemindersAsync(clock.Instant, token)).IsEmpty)
            throw new InvalidDataException("A dismissed reminder returned after reopening the store.");
        var first = (await reopened.FindByMailAsync(message.Item.Id, token))!;
        var next = await reopened.SetCompletedAsync(first.Key, first.Revision, true, token);
        var shared = (await tasks.FindByMailAsync(message.Item.Id, token))!;
        if (next.Key != shared.Key || shared.IsCompleted || shared.Due?.Instant != new DateTimeOffset(2026, 3, 8, 13, 0, 0, TimeSpan.Zero)
            || shared.History.Single().CompletedSubtasks.Single() != subtask.Id || !shared.CompletedSubtasks.IsEmpty)
            throw new InvalidDataException("Completing the linked task did not advance the same series through daylight saving time.");
        using var exported = new MemoryStream();
        await mailbox.ExportEmlAsync(message.Item.Id, exported, token);
        if (!bytes.AsSpan().SequenceEqual(exported.ToArray())) throw new InvalidDataException("The source EML changed.");
        Console.WriteLine("TASKS_WORKSPACE_OK");
        return 0;
    }
}
