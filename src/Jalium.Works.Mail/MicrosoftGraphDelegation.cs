using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using MimeKit;
using static Jalium.Works.Mail.MicrosoftGraphConnection;

namespace Jalium.Works.Mail;

/// <summary>Live, non-caching view of another user's Inbox and default calendar in Microsoft Graph v1.0.
/// Owns no mailbox files. The caller is responsible for protecting returned data and disposing this session.</summary>
public sealed partial class MicrosoftGraphDelegation : IDisposable
{
    private const MailDelegationAccess All = MailDelegationAccess.ReadInbox | MailDelegationAccess.ReadCalendar |
        MailDelegationAccess.SendMail | MailDelegationAccess.CreateAppointment;
    private MicrosoftGraphConnection? _graph;
    private readonly string _path;
    private string Inbox => _path + "mailFolders/inbox/messages";

    private MicrosoftGraphDelegation(MicrosoftGraphConnection graph, string actor, string owner, MailDelegationAccess access)
    {
        _graph = graph;
        _path = "users/" + Uri.EscapeDataString(owner) + "/";
        Actor = actor;
        Owner = owner;
        Access = access;
    }

    public string Actor { get; }
    public string Owner { get; }
    public MailDelegationAccess Access { get; }

    /// <summary>Checks /me against the expected signed-in address. The owner is the target user's UPN.
    /// This account check does not imply that the server has granted any of the requested rights.</summary>
    public static Task<MicrosoftGraphDelegation> ConnectAsync(string accessToken, string actor, string owner,
        MailDelegationAccess access, CancellationToken cancellationToken = default) =>
        ConnectAsync(accessToken, actor, owner, access, null, cancellationToken);

    internal static async Task<MicrosoftGraphDelegation> ConnectAsync(string accessToken, string actor, string owner,
        MailDelegationAccess access, HttpClient? client, CancellationToken token)
    {
        if (access == MailDelegationAccess.None || (access & ~All) != 0)
            throw new ArgumentException("请至少选择一项有效的访问范围。", nameof(access));
        actor = Address(actor);
        owner = Address(owner);
        if (Same(actor, owner)) throw new ArgumentException("请填写另一位用户或共享邮箱的登录名。", nameof(owner));
        var graph = new MicrosoftGraphConnection(accessToken, client);
        var identity = await graph.AccountAsync(token).ConfigureAwait(false);
        if (!Same(actor, identity.Address) && !Same(actor, identity.UserPrincipalName))
            throw new InvalidOperationException("访问令牌对应的账号与填写的登录账号不一致。");
        if (Same(owner, identity.Address) || Same(owner, identity.UserPrincipalName))
            throw new InvalidOperationException("当前账号不能作为自己的委派对象。");
        return new(graph, Address(identity.Address), owner, access);
    }

    public void Dispose() => Interlocked.Exchange(ref _graph, null);

    public Task<DelegationPage<DelegatedMail>> ReadInboxAsync(CancellationToken cancellationToken = default) =>
        PageAsync(MailDelegationAccess.ReadInbox, Inbox,
            "?$select=id,subject,from,sender,receivedDateTime,isRead,hasAttachments&$orderby=receivedDateTime%20desc&$top=25",
            item => ReadMail(item, false), cancellationToken);

    public async Task<DelegatedMail> ReadMessageAsync(string id, CancellationToken cancellationToken = default)
    {
        var graph = Require(MailDelegationAccess.ReadInbox);
        if (!ValidId(id)) throw new ArgumentException("共享邮件标识无效。", nameof(id));
        var response = await graph.GetAsync(Inbox + "/" + Uri.EscapeDataString(id) +
            "?$select=id,subject,from,sender,receivedDateTime,isRead,hasAttachments,body", cancellationToken,
            "outlook.body-content-type=\"text\"").ConfigureAwait(false);
        Require(MailDelegationAccess.ReadInbox);
        if (Text(response, "id") != id) throw InvalidResponse();
        return ReadMail(response, true);
    }

    public Task<DelegationPage<DelegatedAppointment>> ReadCalendarAsync(DateTimeOffset start, DateTimeOffset end,
        CancellationToken cancellationToken = default)
    {
        if (end <= start || end - start > TimeSpan.FromDays(31))
            throw new ArgumentException("请选择不超过 31 天的日历范围。", nameof(end));
        static string Date(DateTimeOffset value) => Uri.EscapeDataString(value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        return PageAsync(MailDelegationAccess.ReadCalendar, _path + "calendar/calendarView",
            $"?startDateTime={Date(start)}&endDateTime={Date(end)}&$select=id,subject,start,end,sensitivity,isAllDay,isCancelled&$top=50",
            ReadEvent, cancellationToken);
    }

    private async Task<DelegationPage<T>> PageAsync<T>(MailDelegationAccess access, string path, string query,
        Func<JsonElement, T> convert, CancellationToken token)
    {
        var response = await Require(access).GetAsync(path + query, token,
            access == MailDelegationAccess.ReadCalendar ? "outlook.timezone=\"UTC\"" : null).ConfigureAwait(false);
        Require(access);
        if (!response.TryGetProperty("value", out var items) || items.ValueKind != JsonValueKind.Array ||
            items.GetArrayLength() > 100) throw InvalidResponse();
        var result = items.EnumerateArray().Select(convert).ToImmutableArray();
        if (!response.TryGetProperty("@odata.nextLink", out var link)) return new(result, null);
        // Keep the original origin, user, folder and operation. Only an opaque query may change.
        if (link.ValueKind != JsonValueKind.String || link.GetString() is not { Length: <= 16384 } raw ||
            !Uri.TryCreate(raw, UriKind.Absolute, out var next) || next.UserInfo.Length != 0 || next.Fragment.Length != 0 ||
            next.Query.Length < 2 || next.Query == query ||
            !Same(Uri.UnescapeDataString(next.GetLeftPart(UriPartial.Path)), Uri.UnescapeDataString(Origin + path)))
            throw InvalidResponse();
        return new(result, more => PageAsync(access, path, next.Query, convert, more));
    }

    private static DelegatedMail ReadMail(JsonElement item, bool includeBody)
    {
        if (item.ValueKind != JsonValueKind.Object) throw InvalidResponse();
        string? body = null;
        bool truncated = false;
        if (includeBody)
        {
            if (!item.TryGetProperty("body", out var part) || Text(part, "content") is not { } source) throw InvalidResponse();
            var text = Text(part, "contentType")?.ToLowerInvariant() switch
            {
                "text" => source, "html" => MailHtmlPreview.Convert(source), _ => throw InvalidResponse()
            };
            truncated = text.Length > MailMime.MaximumBodyCharacters;
            body = MailMime.SafeText(text, MailMime.MaximumBodyCharacters);
        }
        DateTimeOffset? received = item.TryGetProperty("receivedDateTime", out var time) &&
            time.ValueKind == JsonValueKind.String && time.TryGetDateTimeOffset(out var instant) ? instant : null;
        return new(Id(item), MailMime.SafeText(Text(item, "subject"), 4096, true), Person("from"), Person("sender"),
            received, Flag(item, "isRead"), Flag(item, "hasAttachments"), body, truncated);

        MailAddress? Person(string field)
        {
            if (!item.TryGetProperty(field, out var row) || row.ValueKind != JsonValueKind.Object ||
                !row.TryGetProperty("emailAddress", out var address) || Text(address, "address") is not { } email) return null;
            return new(MailMime.SafeText(Text(address, "name"), 256, true), MailMime.SafeText(email, 320, true));
        }
    }

    private static DelegatedAppointment ReadEvent(JsonElement item)
    {
        string id = Id(item);
        var start = Instant("start");
        var end = Instant("end");
        if (end <= start) throw InvalidResponse();
        bool hidden = !Same(Text(item, "sensitivity"), "normal");
        return new(id, hidden ? "日程详情已隐藏" : MailMime.SafeText(Text(item, "subject"), 1024, true), start, end,
            Flag(item, "isAllDay"), hidden, Flag(item, "isCancelled"));

        DateTimeOffset Instant(string field)
        {
            if (!item.TryGetProperty(field, out var value) || !Same(Text(value, "timeZone"), "UTC") ||
                !DateTimeOffset.TryParse(Text(value, "dateTime"), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var time) || time.Offset != TimeSpan.Zero) throw InvalidResponse();
            return time;
        }
    }

    private MicrosoftGraphConnection Require(MailDelegationAccess access)
    {
        var graph = Volatile.Read(ref _graph);
        ObjectDisposedException.ThrowIf(graph is null, this);
        if (!Access.HasFlag(access)) throw new UnauthorizedAccessException("本次连接未开启此操作。");
        return graph;
    }

    private static bool Same(string? x, string? y) => string.Equals(x, y, StringComparison.OrdinalIgnoreCase);

    private static string Address(string? value)
    {
        if (value?.Trim() is not { Length: > 2 and <= 320 } address || !MailMime.IsDeliverableAddress(address) ||
            address.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '<' or '>' or '\\' or '/' or '?' or '#' or '%') ||
            !MailboxAddress.TryParse(address, out var parsed) || !Same(parsed.Address, address))
            throw new ArgumentException("请输入完整、单独的邮箱地址或用户登录名。");
        return address;
    }

    private static bool ValidId(string? id) => CalendarOnlineValidation.Identifier(id) &&
        id is not ("." or "..") && !id.Contains('\\');

    private static string Id(JsonElement item) => Text(item, "id") is { } id && ValidId(id) ? id : throw InvalidResponse();

    private static bool Flag(JsonElement source, string name) =>
        source.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}
