namespace Jalium.Works.Mail;

public enum CalendarOnlineMeetingState { Creating, Ready, UpdatePending, DeletePending }

/// <summary>A durable link to one organizer's meeting. No credentials or provider error bodies are stored.</summary>
public sealed record CalendarOnlineMeeting(string ProviderId, string AccountId, Guid ExternalId,
    CalendarOnlineMeetingState State, string? RemoteId = null, string? JoinUrl = null);

public sealed record CalendarMeetingAccount(string Id, string Address, string? UserPrincipalName = null);

/// <summary>Only these fields are sent to the online service. Notes, participants and room bookings stay local.</summary>
public sealed record CalendarOnlineMeetingRequest(Guid ExternalId, string Subject, DateTimeOffset Start, DateTimeOffset End);

public sealed record CalendarMeetingEndpoint(string RemoteId, string JoinUrl);

/// <summary>Use one authenticated identity throughout an operation. Create must be idempotent for (account, external ID).
/// Update and delete must verify ownership of that external ID and never create a replacement.</summary>
public interface ICalendarOnlineMeetingProvider
{
    string ProviderId { get; }
    Task<CalendarMeetingAccount> GetAccountAsync(CancellationToken cancellationToken);
    Task<CalendarMeetingEndpoint> CreateOrGetAsync(CalendarOnlineMeetingRequest request, CancellationToken cancellationToken);
    Task<CalendarMeetingEndpoint> UpdateAsync(string remoteId, CalendarOnlineMeetingRequest request, CancellationToken cancellationToken);
    Task DeleteAsync(string remoteId, Guid externalId, CancellationToken cancellationToken);
}

internal static class CalendarOnlineValidation
{
    internal static bool Identifier([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? value, int limit = 2048) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= limit && !value.Any(char.IsControl) && value.Trim() == value;

    internal static bool SafeLink(string? value, bool teams)
    {
        if (!Identifier(value, 8192) || value.Any(char.IsWhiteSpace) || value.Contains('\\') ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length != 0 || !uri.IsDefaultPort || uri.HostNameType != UriHostNameType.Dns) return false;
        return !teams || uri.IdnHost is "teams.microsoft.com" or "teams.cloud.microsoft";
    }

    internal static void Validate(CalendarSeries series, HashSet<Guid> keys, HashSet<(string, string, string)> remotes)
    {
        if (series.OnlineMeeting is not { } link) return;
        if (series.Meeting is null || !Identifier(link.ProviderId, 100) || !Identifier(link.AccountId, 512) ||
            link.ExternalId == Guid.Empty || !keys.Add(link.ExternalId) || !Enum.IsDefined(link.State) ||
            series.IsCancelled && link.State != CalendarOnlineMeetingState.DeletePending ||
            (link.RemoteId is null
                ? link.JoinUrl is not null || link.State is CalendarOnlineMeetingState.Ready or CalendarOnlineMeetingState.UpdatePending
                : !Identifier(link.RemoteId) || link.State == CalendarOnlineMeetingState.Creating ||
                  !remotes.Add((link.ProviderId, link.AccountId, link.RemoteId)) ||
                  !SafeLink(link.JoinUrl, link.ProviderId == MicrosoftGraphMeetingProvider.Id)))
            throw new InvalidDataException("线上会议标识、链接或同步状态无效。");
    }
}
