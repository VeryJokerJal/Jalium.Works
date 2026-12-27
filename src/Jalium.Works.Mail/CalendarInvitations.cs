using System.Collections.Immutable;

namespace Jalium.Works.Mail;

public sealed partial class CalendarWorkspaceSession
{
    private static (CalendarStoreState, CalendarInvitationResult) ApplyInvitation(CalendarStoreState state, Guid calendarId,
        CalendarInvitation invitation)
    {
        RequireCalendar(state, calendarId);
        var series = state.Events.FirstOrDefault(value => value.CalendarId == calendarId && value.Uid == invitation.Uid);
        var version = state.Versions.FirstOrDefault(value => value.CalendarId == calendarId && value.Uid == invitation.Uid);
        string? owner = version?.Organizer ?? series?.Organizer;
        if (owner is not null && !string.Equals(owner, invitation.Organizer, StringComparison.OrdinalIgnoreCase)) return Ignored(CalendarInvitationDisposition.Unauthorized);
        if (series?.Meeting is not null && invitation.Method != CalendarInvitationMethod.Reply)
            return Ignored(CalendarInvitationDisposition.Unauthorized);
        if (invitation.Method == CalendarInvitationMethod.Reply)
        {
            if (version is null || version.Cancelled || series is null || invitation.Sequence != version.Sequence || series.Participants.IsDefaultOrEmpty)
                return Ignored(CalendarInvitationDisposition.DuplicateOrStale);
            var incoming = invitation.Reply!;
            var participant = series.Participants.FirstOrDefault(value => value.Address.Equals(incoming.Address, StringComparison.OrdinalIgnoreCase));
            if (participant is null) return Ignored(CalendarInvitationDisposition.Unauthorized);
            if (participant.RepliedAt is { } seen && invitation.Stamp <= seen) return Ignored(CalendarInvitationDisposition.DuplicateOrStale);
            var updated = participant with { Response = incoming.Response, RepliedAt = invitation.Stamp.ToUniversalTime() };
            var (replied, persisted) = Replace(state, series, series with { Participants = series.Participants.Replace(participant, updated) });
            return (replied, new(CalendarInvitationDisposition.Applied, persisted.Id, checked(state.Revision + 1)));
        }

        bool cancel = invitation.Method == CalendarInvitationMethod.Cancel;
        if (version is not null && (invitation.Sequence < version.Sequence || invitation.Sequence == version.Sequence &&
            (invitation.Stamp < version.Stamp || version.Cancelled && !cancel || invitation.Stamp == version.Stamp && (!cancel || version.Cancelled))))
            return Ignored(CalendarInvitationDisposition.DuplicateOrStale);

        var incomingVersion = new CalendarOrganizerVersion(calendarId, invitation.Uid, invitation.Organizer, invitation.Sequence,
            invitation.Stamp.ToUniversalTime(), cancel);
        var next = state with { Versions = version is null ? state.Versions.Add(incomingVersion) : state.Versions.Replace(version, incomingVersion) };
        if (cancel)
        {
            if (series is not null) (next, series) = Replace(next, series, series with { IsCancelled = true });
        }
        else if (series is null)
        {
            series = NewSeries(calendarId, invitation.Uid, invitation.Schedule!, invitation.Organizer, FreshParticipants(invitation.Participants));
            next = next with { Events = next.Events.Add(series) };
        }
        else
        {
            var participants = FreshParticipants(invitation.Participants);
            if (version?.Sequence == invitation.Sequence && !series.Participants.IsDefaultOrEmpty)
                participants = participants.Select(value => series.Participants.FirstOrDefault(old => old.Address.Equals(value.Address, StringComparison.OrdinalIgnoreCase))
                    is { RepliedAt: not null } former ? value with { Response = former.Response, RepliedAt = former.RepliedAt } : value).ToImmutableArray();
            (next, series) = Replace(next, series, series with { Organizer = invitation.Organizer, IsCancelled = false,
                Segments = [For(invitation.Schedule!)], Participants = participants });
        }
        return (next, new(CalendarInvitationDisposition.Applied, series?.Id, checked(state.Revision + 1)));

        (CalendarStoreState, CalendarInvitationResult) Ignored(CalendarInvitationDisposition disposition) =>
            (state, new(disposition, series?.Id, state.Revision));
    }

    private static ImmutableArray<CalendarParticipant> FreshParticipants(ImmutableArray<CalendarParticipant> values) => values.IsDefault
        ? [] : values.Select(value => value with { RepliedAt = null }).ToImmutableArray();

    private static void ValidateInvitation(CalendarInvitation value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!Enum.IsDefined(value.Method) || !ValidUid(value.Uid) || !ValidAddress(value.Organizer) || value.Sequence < 0 || value.Stamp == default)
            throw new InvalidDataException("邀请标识、组织者或版本无效。");
        if (value.Method == CalendarInvitationMethod.Request && value.Schedule is { } schedule && value.Reply is null)
        {
            CalendarValidation.Schedule(schedule);
            ValidateParticipants(value.Participants);
        }
        else if (value.Method == CalendarInvitationMethod.Reply && value.Reply is { } reply && value.Schedule is null && value.Participants.IsDefaultOrEmpty)
            ValidateParticipants([reply]);
        else if (value.Method != CalendarInvitationMethod.Cancel || value.Schedule is not null || value.Reply is not null || !value.Participants.IsDefaultOrEmpty)
            throw new InvalidDataException("邀请的内容与方法不匹配。");
    }
}
