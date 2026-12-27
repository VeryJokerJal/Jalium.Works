namespace Jalium.Works.Mail;

public sealed partial class CalendarWorkspaceSession
{
    /// <summary>Explicitly creates or refreshes an organizer's meeting. A ready link needs no network requests.</summary>
    public Task<CalendarSeries> SyncOnlineMeetingAsync(Guid seriesId, long expectedRevision, ICalendarOnlineMeetingProvider provider,
        CancellationToken cancellationToken = default) =>
        RunOnlineMeetingAsync(seriesId, expectedRevision, provider, false, false, cancellationToken);

    /// <summary>Removes only the online link. A local cancellation retains this work until deletion succeeds.
    /// When creation was interrupted, resolving the external ID can create a meeting before removing it.
    /// That recovery requires separate explicit consent.</summary>
    public Task<CalendarSeries> DeleteOnlineMeetingAsync(Guid seriesId, long expectedRevision, ICalendarOnlineMeetingProvider provider,
        bool recoverUnconfirmed = false, CancellationToken cancellationToken = default) =>
        RunOnlineMeetingAsync(seriesId, expectedRevision, provider, true, recoverUnconfirmed, cancellationToken);

    private async Task<CalendarSeries> RunOnlineMeetingAsync(Guid id, long revision, ICalendarOnlineMeetingProvider provider,
        bool delete, bool allowRecovery, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(provider);
        string service = provider.ProviderId;
        if (!CalendarOnlineValidation.Identifier(service, 100)) throw new ArgumentException("会议服务标识无效。", nameof(provider));
        // Serialize calls for the same meeting across processes. Never hold calendar.lock during external I/O.
        await using var gate = await MailLocalFiles.AcquireAsync(Path.Combine(StoragePath, $"meeting-{id:N}.lock"), token).ConfigureAwait(false);
        var original = Find(await LoadAsync(token).ConfigureAwait(false), id, revision);
        if (original.Meeting is null || !delete && original.IsCancelled)
            throw new InvalidOperationException("只能为有效的本地排期创建线上会议。");
        var prior = original.OnlineMeeting;
        if (prior is not null && prior.ProviderId != service) throw new InvalidOperationException("请使用原线上会议服务。");
        if (delete && prior is null || !delete && prior?.State == CalendarOnlineMeetingState.Ready) return original;
        if (!delete && prior?.State == CalendarOnlineMeetingState.DeletePending)
            throw new InvalidOperationException("请先完成待处理的线上会议删除。");
        if (delete && prior?.RemoteId is null && !allowRecovery)
            throw new InvalidOperationException("上次创建结果未知。请确认是否按原标识找回或创建，再删除该线上会议。");

        var account = await provider.GetAccountAsync(token).ConfigureAwait(false);
        if (account is null || !CalendarOnlineValidation.Identifier(account.Id, 512) ||
            prior is not null && account.Id != prior.AccountId ||
            !string.Equals(original.Organizer, account.Address, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(original.Organizer, account.UserPrincipalName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("会议账号与原组织者不匹配。请检查账号和排期邮箱。");

        // Persist intent before any mutation, including the idempotency key for a lost create response.
        var intent = prior ?? new CalendarOnlineMeeting(service, account.Id, Guid.NewGuid(), CalendarOnlineMeetingState.Creating);
        if (delete) intent = intent with { State = CalendarOnlineMeetingState.DeletePending };
        var prepared = await ChangeAsync(state =>
        {
            var series = Find(state, id, revision);
            return Replace(state, series, series with { OnlineMeeting = intent });
        }, token).ConfigureAwait(false);

        var request = OnlineRequest(prepared, intent.ExternalId);
        if (delete)
        {
            if (intent.RemoteId is null)
            {
                var found = await provider.CreateOrGetAsync(request, token).ConfigureAwait(false);
                intent = (await RecordEndpointAsync(found, true).ConfigureAwait(false)).OnlineMeeting!;
            }
            await provider.DeleteAsync(intent.RemoteId!, intent.ExternalId, token).ConfigureAwait(false);
            return await ChangeAsync(state =>
            {
                var current = Current(state);
                return Replace(state, current, current with { OnlineMeeting = null });
            }, CancellationToken.None).ConfigureAwait(false);
        }

        var endpoint = intent.RemoteId is null
            ? await provider.CreateOrGetAsync(request, token).ConfigureAwait(false)
            : await provider.UpdateAsync(intent.RemoteId, request, token).ConfigureAwait(false);
        return await RecordEndpointAsync(endpoint, false).ConfigureAwait(false);

        CalendarSeries Current(CalendarStoreState state)
        {
            var current = state.Events.FirstOrDefault(item => item.Id == id);
            if (current?.OnlineMeeting is not { } link || link.ExternalId != intent.ExternalId ||
                link.AccountId != account.Id || link.ProviderId != service || link.RemoteId != intent.RemoteId)
                throw new InvalidOperationException("会议关联已变更，请重新加载日历。");
            return current;
        }

        Task<CalendarSeries> RecordEndpointAsync(CalendarMeetingEndpoint result, bool deleting)
        {
            if (result is null || !CalendarOnlineValidation.Identifier(result.RemoteId) ||
                intent.RemoteId is not null && result.RemoteId != intent.RemoteId ||
                !CalendarOnlineValidation.SafeLink(result.JoinUrl, service == MicrosoftGraphMeetingProvider.Id))
                throw new InvalidDataException("会议服务返回了无效的会议标识或加入链接。");
            // Re-read under the write lock and preserve replies, cancellations or a later reschedule.
            // Once the provider has responded, finish the small durable write even if the view was closed.
            return ChangeAsync(state =>
            {
                var current = Current(state);
                var status = deleting || current.IsCancelled ? CalendarOnlineMeetingState.DeletePending :
                    request == OnlineRequest(current, intent.ExternalId) ? CalendarOnlineMeetingState.Ready :
                    CalendarOnlineMeetingState.UpdatePending;
                var link = intent with { RemoteId = result.RemoteId, JoinUrl = result.JoinUrl, State = status };
                return Replace(state, current, current with { OnlineMeeting = link });
            }, CancellationToken.None);
        }
    }

    private static CalendarOnlineMeetingRequest OnlineRequest(CalendarSeries series, Guid key)
    {
        var schedule = series.Segments[0].Schedule;
        return new(key, schedule.Title, schedule.Timing.Start.Instant.ToUniversalTime(), schedule.Timing.End.Instant.ToUniversalTime());
    }

    private static CalendarOnlineMeeting? RescheduledOnlineMeeting(CalendarSeries series, CalendarSchedule schedule)
    {
        var previous = series.Segments[0].Schedule;
        if (series.OnlineMeeting is not { State: CalendarOnlineMeetingState.Ready } link ||
            previous.Title == schedule.Title && previous.Timing.Start.Instant == schedule.Timing.Start.Instant &&
            previous.Timing.End.Instant == schedule.Timing.End.Instant) return series.OnlineMeeting;
        return link with { State = CalendarOnlineMeetingState.UpdatePending };
    }
}
