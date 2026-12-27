using Jalium.UI;

namespace Jalium.Works.Mail;

public sealed partial class MailDelegationPane
{
    private sealed partial class View
    {
        private DateOnly _day = DateOnly.FromDateTime(DateTime.Today);
        private DelegationPage<DelegatedMail>? _inbox;
        private DelegationPage<DelegatedAppointment>? _calendar;
        private DelegatedMail? _message;
        private int _pageNumber;

        public Row[] Rows { get; private set; } = [];
        private bool More => _page == Page.Inbox && _inbox?.HasMore == true || _page == Page.Calendar && _calendar?.HasMore == true;
        public string Heading => _page == Page.Inbox ? "共享收件箱" : $"{_day:yyyy/MM/dd} — {_day.AddDays(6):MM/dd}";
        public string CountLabel => $"第 {_pageNumber} 页   ·   本页 {Rows.Length} 项";
        public string ReaderTitle => Caption(_message?.Subject);
        public string ReaderFrom => _message is null ? "" : "发件人   " + Person(_message.From) +
            (_message.Sender is { } sender && !string.Equals(sender.Address, _message.From?.Address, StringComparison.OrdinalIgnoreCase)
                ? "\n实际发送人   " + Person(sender) : "");
        public string ReaderTime => _message?.ReceivedAt?.LocalDateTime.ToString("yyyy/MM/dd   HH:mm") ?? "";
        public string ReaderBody => string.IsNullOrEmpty(_message?.Body) ? "（无可显示的纯文本）" : _message.Body;
        public string ReaderNotes => (_message?.PreviewTruncated == true ? "仅显示前 300,000 个字符。 " : "") +
            (_message?.HasAttachments == true ? "包含附件，请在原邮箱查看。" : "");
        public Visibility ListVisibility => UiState.Visible(_page is Page.Inbox or Page.Calendar);
        public Visibility NextVisibility => UiState.Visible(More);
        public Visibility WeekVisibility => UiState.Visible(ShowingCalendar);
        public Visibility ReaderVisibility => UiState.Visible(_page == Page.Reader);
        public Visibility NoRowsVisibility => UiState.Visible(!Busy && _notice.Length == 0 && Rows.Length == 0 && _page is Page.Inbox or Page.Calendar);
        public Visibility ReaderNotesVisibility => UiState.Visible(ReaderNotes.Length != 0);

        private void ClearData()
        {
            _inbox = null;
            _calendar = null;
            _message = null;
            Rows = [];
            _pageNumber = 0;
        }

        private void Shift(int days)
        {
            _day = _day.AddDays(days);
            Load(Page.Calendar);
        }

        private void Load(Page target, bool next = false)
        {
            var messages = _inbox;
            var events = _calendar;
            int number = next ? _pageNumber + 1 : 1;
            ClearData();
            _page = target;
            _pageNumber = number;
            _ = ExecuteAsync(async token =>
            {
                if (target == Page.Inbox)
                {
                    var page = next ? await messages!.NextAsync(token) : await Session.ReadInboxAsync(token);
                    token.ThrowIfCancellationRequested();
                    _inbox = page;
                    Rows = page.Items.Select(item => new Row(Caption(item.Subject), Person(item.From),
                        item.ReceivedAt?.LocalDateTime.ToString("MM/dd   HH:mm") ?? "", item.IsRead ? "" : "未读",
                        new WorksCommand(() => Read(item.Id), () => !Busy && _page == Page.Inbox && _inbox == page))).ToArray();
                }
                else
                {
                    var page = next ? await events!.NextAsync(token) :
                        await Session.ReadCalendarAsync(Local(_day, default), Local(_day.AddDays(7), default), token);
                    token.ThrowIfCancellationRequested();
                    _calendar = page;
                    Rows = page.Items.OrderBy(item => item.Start).Select(item => new Row(Caption(item.Subject),
                        Interval(item.Start, item.End), item.AllDay ? "全天" : "本机时间",
                        item.Cancelled ? "已取消" : item.Private ? "私密" : "", null)).ToArray();
                }
                Show(target, target == Page.Inbox ? "Inbox" : "Calendar");
            });
        }

        private void Read(string id) => _ = ExecuteAsync(async token =>
        {
            var message = await Session.ReadMessageAsync(id, token);
            token.ThrowIfCancellationRequested();
            _message = message;
            Show(Page.Reader, "Back");
        });

        private static string Caption(string? subject) => string.IsNullOrWhiteSpace(subject) ? "无主题" : subject;
        private static string Person(MailAddress? person) => person is null ? "未提供发件人" :
            string.IsNullOrWhiteSpace(person.Name) ? person.Address : $"{person.Name} <{person.Address}>";

        private static DateTimeOffset Local(DateOnly day, TimeOnly time)
        {
            var value = day.ToDateTime(time, DateTimeKind.Unspecified);
            var zone = TimeZoneInfo.Local;
            if (zone.IsAmbiguousTime(value) || zone.IsInvalidTime(value))
                throw new ArgumentException("所选时间处于夏令时交界，请选择明确的本机时间。");
            return new DateTimeOffset(value, zone.GetUtcOffset(value));
        }

        private static string Interval(DateTimeOffset start, DateTimeOffset end) =>
            start.LocalDateTime.Date == end.LocalDateTime.Date
                ? $"{start.LocalDateTime:yyyy/MM/dd   HH:mm} — {end.LocalDateTime:HH:mm}"
                : $"{start.LocalDateTime:yyyy/MM/dd   HH:mm} — {end.LocalDateTime:yyyy/MM/dd   HH:mm}";

        private void UpdateData() => Changed(nameof(Rows), nameof(Heading), nameof(CountLabel), nameof(ReaderTitle),
            nameof(ReaderFrom), nameof(ReaderTime), nameof(ReaderBody), nameof(ReaderNotes), nameof(ListVisibility), nameof(WeekVisibility),
            nameof(NextVisibility), nameof(ReaderVisibility), nameof(NoRowsVisibility), nameof(ReaderNotesVisibility));
    }
}
