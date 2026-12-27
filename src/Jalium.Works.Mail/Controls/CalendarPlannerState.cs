using System.Globalization;
using System.Runtime.CompilerServices;
using Jalium.UI;
using Jalium.UI.Media;

namespace Jalium.Works.Mail;

public sealed partial class CalendarWorkspace
{
    private sealed class ParticipantChoice : Bindable
    {
        private readonly Action _changed;
        private int _index;
        internal CalendarDefinition Calendar { get; }
        internal bool IsRoom => Calendar.Availability!.Policy != CalendarBookingPolicy.Person;
        public string Label => Calendar.Name;
        public string Detail => IsRoom ? Calendar.Availability!.Capacity + " 人 · " + PolicyName(Calendar.Availability.Policy) :
            Calendar.Availability!.TimeZone;
        public string AccessibleName => $"{Label}，{Detail}";
        public Brush Color => UiState.Brush(Calendar.Color);
        public string[] Options { get; } = ["不参加", "必选", "可选"];
        public Visibility PersonVisibility => UiState.Visible(!IsRoom);
        public Visibility RoomVisibility => UiState.Visible(IsRoom);
        public int Index
        {
            get => _index;
            set
            {
                if (value is >= 0 and <= 2 && Set(ref _index, value))
                {
                    Notify(nameof(Included));
                    _changed();
                }
            }
        }
        public bool Included { get => _index == 1; set => Index = value ? 1 : 0; }

        internal ParticipantChoice(CalendarDefinition calendar, int index, Action changed)
        {
            Calendar = calendar;
            _index = index;
            _changed = changed;
        }
    }

    private static string PolicyName(CalendarBookingPolicy policy) => policy switch
    {
        CalendarBookingPolicy.Automatic => "自动接受", CalendarBookingPolicy.ApprovalRequired => "需确认",
        CalendarBookingPolicy.Closed => "不开放", _ => "人员"
    };

    private sealed partial class PlannerState : Bindable
    {
        private readonly CalendarWorkspace _owner;
        private readonly Func<CalendarSeries?, Task> _leave;
        private CalendarWorkspaceSession? _session;
        private CalendarSnapshot _snapshot = new(0, [], []);
        private CalendarSeries? _editing;
        private CalendarMeetingSearch? _search;
        private CalendarMeetingSuggestions? _results;
        private CalendarMeetingSlot? _selected;
        private bool _open, _busy, _profile, _narrow, _review, _loading;
        private double _width = 1120;
        private string _title = "", _date = "", _from = "09:00", _until = "18:00", _duration = "30", _seats = "", _message = "";
        private static readonly CultureInfo Format = CultureInfo.InvariantCulture;
        private Guid Organizer => _editing?.CalendarId ?? CalendarSdk.LocalCalendarId;
        private CalendarDefinition? Host => _snapshot.Calendars.FirstOrDefault(c => c.Id == Organizer);
        private CalendarWorkspaceSession Session => _session ?? throw new InvalidOperationException("尚未连接日历。");
        private CancellationToken Token => _owner._lifetime.Token;

        internal PlannerState(CalendarWorkspace owner, Func<CalendarSeries?, Task> leave)
        {
            _owner = owner;
            _leave = leave;
            Back = Command(ReturnAsync);
            Settings = Command(() => SwitchProfileAsync(!_profile));
            AddProfile = Command(() => EditProfileAsync(_snapshot.Calendars.Length), () => !_profileDirty);
            SaveProfile = Command(SaveProfileAsync);
            Import = Command(ImportAsync, () => !NewProfile && !ProfileDirty);
            Weekdays = Command(() => { SetPeriods(CalendarWorkingPeriod.Weekdays()); return Task.CompletedTask; });
            ResetProfile = Command(() => EditProfileAsync(_profileIndex));
            Search = Command(SearchAsync);
            Book = Command(BookAsync, () => _selected is not null && _results is not null);
            Conditions = Command(() => { _review = false; _owner.FocusCalendar("MeetingTitle"); return Task.CompletedTask; });
            Reload = Command(ReloadAsync, () => !_profileDirty);
        }

        public WorksCommand Back { get; }
        public WorksCommand Settings { get; }
        public WorksCommand AddProfile { get; }
        public WorksCommand SaveProfile { get; }
        public WorksCommand Import { get; }
        public WorksCommand Weekdays { get; }
        public WorksCommand ResetProfile { get; }
        public WorksCommand Search { get; }
        public WorksCommand Book { get; }
        public WorksCommand Conditions { get; }
        public WorksCommand Reload { get; }

        public bool IsOpen => _open;
        internal bool TryRevealCalendar()
        {
            if (_busy || _profileDirty)
            {
                _message = "请先完成排期设置再打开其他日程。";
                RefreshLayout();
                return false;
            }
            _open = false;
            RefreshLayout();
            return true;
        }
        public bool ProfileOpen => _profile;
        public bool Available => !_busy;
        public bool ScheduleOpen => !_profile;
        public Visibility CalendarVisibility => UiState.Visible(!_open);
        public Visibility PlannerVisibility => UiState.Visible(_open);
        public Visibility ProfileVisibility => UiState.Visible(_profile);
        public Visibility PlanningVisibility => UiState.Visible(!_profile);
        public Visibility ConditionVisibility => UiState.Visible(!_narrow || !_review);
        public Visibility ReviewVisibility => UiState.Visible(!_narrow || _review);
        public Visibility ChangeVisibility => UiState.Visible(_narrow && _review);
        public Visibility PromptVisibility => UiState.Visible(_results is null);
        public Visibility ResultVisibility => UiState.Visible(_results is not null);
        public Visibility SlotVisibility => UiState.Visible(_selected is not null);
        public Visibility NoSlotVisibility => UiState.Visible(_results is not null && _selected is null);
        public Visibility NoticeVisibility => UiState.Visible(Notice.Length > 0);
        public Visibility NoPeopleVisibility => UiState.Visible(People.Length == 0);
        public Visibility NoRoomsVisibility => UiState.Visible(Rooms.Length == 0);
        public string Notice => _busy ? "正在处理…" : _message;
        public string BackLabel => _profile ? "返回排期" : _narrow && _review ? "修改条件" : "返回日历";
        public string Heading => _editing is null ? "会议排期" : "会议改期";
        public string ZoneLabel => _owner.ViewerTimeZone;
        public string HostLabel => Host?.Availability?.Address ?? "请先配置本地日历";
        public double LeftWidth => _narrow ? _width : Math.Clamp(Math.Round(_width * .29), 295, 366);
        public string Title
        {
            get => _title;
            set { if (Set(ref _title, value ?? "")) Book.Requery(); }
        }
        public string Date { get => _date; set => Condition(ref _date, value); }
        public string From { get => _from; set => Condition(ref _from, value); }
        public string Until { get => _until; set => Condition(ref _until, value); }
        public string Duration { get => _duration; set => Condition(ref _duration, value); }
        public string Seats { get => _seats; set => Condition(ref _seats, value); }
        public ParticipantChoice[] People { get; private set; } = [];
        public ParticipantChoice[] Rooms { get; private set; } = [];

        private void Condition(ref string storage, string value, [CallerMemberName] string field = "")
        {
            if (!_loading && Set(ref storage, value ?? "", field)) InvalidateCandidates();
        }

        private void InvalidateCandidates()
        {
            if (_loading) return;
            _selected = null;
            _search = null;
            _results = null;
            _review = false;
            _message = "";
            RefreshResults();
            RefreshLayout();
        }

        internal async Task OpenAsync(CalendarWorkspaceSession session, DateOnly day, CalendarSeries? series)
        {
            var snapshot = await session.SnapshotAsync(Token);
            if (series is not null && snapshot.Events.FirstOrDefault(e => e.Id == series.Id)?.Revision != series.Revision)
                throw new InvalidOperationException("会议已经更新，请先刷新日历。");
            _editing = series;
            _session = session;
            _snapshot = snapshot;
            var schedule = series?.Segments[0].Schedule;
            var zone = CalendarClock.Zone(_owner.ViewerTimeZone);
            _title = schedule?.Title ?? "";
            _duration = schedule is null ? "30" :
                ((int)(schedule.Timing.End.Instant - schedule.Timing.Start.Instant).TotalMinutes).ToString(Format);
            _seats = series?.Meeting is { MinimumSeats: > 0 } links ? links.MinimumSeats.ToString(Format) : "";
            _date = (schedule is null ? day : CalendarClock.Day(CalendarClock.Convert(schedule.Timing.Start.Instant, zone))).ToString("yyyy-MM-dd", Format);
            _from = "09:00";
            _until = "18:00";
            if (schedule is not null)
            {
                var localStart = CalendarClock.Convert(schedule.Timing.Start.Instant, zone);
                var localEnd = CalendarClock.Convert(schedule.Timing.End.Instant, zone);
                _from = localStart.ToString("HH:mm", Format);
                _until = localStart.Hour < 17 && localStart.Date == localEnd.Date && localEnd.Hour < 19 ? "19:00" : "24:00";
            }
            _open = true;
            _profile = Host?.Availability is null;
            _profileIndex = Array.FindIndex(snapshot.Calendars.ToArray(), c => c.Id == Organizer);
            _profileDirty = false;
            InvalidateCandidates();
            LoadChoices(initial: true);
            LoadProfile(_profileIndex);
            Resize(_owner.ActualWidth);
            foreach (var field in new[] { nameof(Title), nameof(Date), nameof(From), nameof(Until), nameof(Duration), nameof(Seats),
                nameof(Heading), nameof(ZoneLabel) }) Notify(field);
            _owner.FocusCalendar(_profile ? "ProfileAddress" : "MeetingTitle");
        }

        private void LoadChoices(bool initial = false)
        {
            var previous = People.Concat(Rooms).ToDictionary(c => c.Calendar.Id, c => c.Index);
            var links = _editing?.Meeting;
            _loading = true;
            try
            {
                var choices = _snapshot.Calendars.Where(c => c.Id != Organizer && c.Availability is not null)
                    .Select(c => new ParticipantChoice(c, initial ?
                        (links?.Required.Contains(c.Id) == true || links?.RoomId == c.Id ? 1 : links?.Optional.Contains(c.Id) == true ? 2 : 0) :
                        previous.GetValueOrDefault(c.Id), InvalidateCandidates)).ToArray();
                People = choices.Where(c => !c.IsRoom).ToArray();
                Rooms = choices.Where(c => c.IsRoom).ToArray();
                Notify(nameof(People)); Notify(nameof(Rooms)); Notify(nameof(HostLabel));
                Notify(nameof(NoPeopleVisibility)); Notify(nameof(NoRoomsVisibility));
            }
            finally { _loading = false; }
        }

        internal void Resize(double width)
        {
            if (width <= 0 || !double.IsFinite(width)) return;
            _width = width;
            bool previous = _narrow;
            _narrow = width < 870;
            RefreshLayout();
            if (previous != _narrow && _results is not null) RefreshResults();
            else BuildTracks();
        }

        private async Task ReloadAsync()
        {
            _snapshot = await Session.SnapshotAsync(Token);
            if (_editing is { } old)
            {
                var latest = _snapshot.Events.FirstOrDefault(s => s.Id == old.Id && !s.IsCancelled);
                if (latest is null || old.Revision != latest.Revision)
                    throw new InvalidOperationException("原会议已更新或取消，请返回日历后重新选择。");
            }
            LoadChoices();
            LoadProfile(Math.Min(_profileIndex, _snapshot.Calendars.Length - 1));
            InvalidateCandidates();
            _message = "已重新读取本地日历。";
        }

        private async Task ReturnAsync()
        {
            if (_profile) { await SwitchProfileAsync(false); return; }
            if (_narrow && _review) { _review = false; _owner.FocusCalendar("MeetingTitle"); return; }
            await CloseAsync(null);
        }

        private async Task CloseAsync(CalendarSeries? series)
        {
            _open = false;
            RefreshLayout();
            await _leave(series);
        }

        private WorksCommand Command(Func<Task> action, Func<bool>? canRun = null) =>
            new(() => _ = RunAsync(action), () => _open && !_busy && (canRun?.Invoke() ?? true));

        private async Task RunAsync(Func<Task> action)
        {
            if (!_open || _busy) return;
            _busy = true;
            _message = "";
            RefreshLayout();
            try { await action(); }
            catch (OperationCanceledException) when (_owner._disposed) { }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!_open) _owner._view.StatusMessage(ex.Message);
                _message = ex is MailRevisionException ? "日历已在别处更改。请重新加载，再核对当前内容。" : ex.Message;
            }
            finally
            {
                _busy = false;
                if (!_owner._disposed) RefreshLayout();
            }
        }

        private void RefreshLayout()
        {
            foreach (var name in new[] { nameof(LeftWidth), nameof(Available), nameof(NoticeVisibility), nameof(Notice),
                nameof(CalendarVisibility), nameof(PlannerVisibility), nameof(PlanningVisibility), nameof(ProfileOpen), nameof(ScheduleOpen),
                nameof(ProfileVisibility), nameof(ConditionVisibility), nameof(ReviewVisibility), nameof(ChangeVisibility),
                nameof(BackLabel), nameof(ProfileWidth), nameof(ProfileEntryWidth) }) Notify(name);
            foreach (var command in new[] { Back, Settings, AddProfile, SaveProfile, ResetProfile, Import, Weekdays, Search,
                Book, Conditions, Reload }) command.Requery();
            foreach (var slot in Slots) slot.Select.Requery();
        }
    }
}
