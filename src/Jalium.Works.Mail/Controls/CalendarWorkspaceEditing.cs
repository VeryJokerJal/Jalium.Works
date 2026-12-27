using System.Globalization;
using Jalium.UI;

namespace Jalium.Works.Mail;

public sealed partial class CalendarWorkspace
{
    private sealed partial class View
    {
        private static readonly CultureInfo CalendarCulture = CultureInfo.InvariantCulture;
        private CalendarEventContext? _editing;
        private CalendarTiming? _initialTiming;
        private CalendarRecurrence? _initialRule;
        private bool _deleting, _showAsFree;
        public bool ShowAsFree { get => _showAsFree; set => Set(ref _showAsFree, value); }
        private CalendarEditScope _scope;
        private string _eventZone = "", _location = "", _notes = "", _dayCount = "1";
        private string _repeatEvery = "1", _repeatCount = "", _repeatUntil = "";

        public WorksCommand EditEvent { get; }
        public WorksCommand DeleteEvent { get; }
        public WorksCommand SingleScope { get; }
        public WorksCommand FutureScope { get; }
        public WorksCommand SeriesScope { get; }
        public string ComposerHeading => _deleting ? "删除本地日程" : _editing is null ? "新建本地日程" : "编辑日程";
        public Visibility EditActionsVisibility => UiState.Visible(_selected is { } selected && _localSeries.Contains(selected.Key.SeriesId));
        public Visibility EditFieldsVisibility => UiState.Visible(!_deleting);
        public Visibility DeleteFieldsVisibility => UiState.Visible(_deleting);
        public Visibility ScopeVisibility => UiState.Visible(HasScopes);
        public Visibility FutureScopeVisibility => UiState.Visible(CanEditFollowing);
        public bool IsSingleScope => _scope == CalendarEditScope.Occurrence;
        public bool IsFutureScope => _scope == CalendarEditScope.Following;
        public bool IsSeriesScope => _scope == CalendarEditScope.Series;
        public Visibility RecurrenceVisibility => UiState.Visible(_editing is null || EditScope != CalendarEditScope.Occurrence);
        public Visibility RecurrenceOptionsVisibility => UiState.Visible((RecurrenceVisibility == Visibility.Visible) && Recurrence != 0);
        public Visibility AllDayFields => UiState.Visible(AllDay);
        public bool CanEditDate => _editing is null || EditScope != CalendarEditScope.Following;
        public string SelectedReminder => _selected?.ReminderMinutes is { } minutes ? minutes == 0 ? "开始时提醒" : $"开始前 {minutes} 分钟提醒" : "";
        public Visibility ReminderVisibility => UiState.Visible(_selected?.ReminderMinutes is not null);
        public string EventZone { get => _eventZone; set => Set(ref _eventZone, value ?? ""); }
        public string Location { get => _location; set => Set(ref _location, value ?? ""); }
        public string Notes { get => _notes; set => Set(ref _notes, value ?? ""); }
        public string DayCount { get => _dayCount; set => Set(ref _dayCount, value ?? ""); }
        public string RepeatEvery { get => _repeatEvery; set => Set(ref _repeatEvery, value ?? ""); }
        public string RepeatCount { get => _repeatCount; set => Set(ref _repeatCount, value ?? ""); }
        public string RepeatUntil { get => _repeatUntil; set => Set(ref _repeatUntil, value ?? ""); }
        private void ChangeScope(CalendarEditScope scope)
        {
            if (_scope == scope || !HasScopes || scope == CalendarEditScope.Following && !CanEditFollowing) return;
            _scope = scope;
            Changed(nameof(IsSingleScope), nameof(IsFutureScope), nameof(IsSeriesScope));
            LoadEditValues();
        }

        private bool HasScopes => _editing is { } edit &&
            (edit.Series.Segments.Length > 1 || edit.Series.Segments.Any(value => value.Schedule.Recurrence is not null));
        private bool CanEditFollowing => _editing is { } edit && (_deleting || !edit.Occurrence.IsException) &&
            edit.RecurrenceSource?.Recurrence is not null;
        private CalendarEditScope EditScope => HasScopes ? _scope : CalendarEditScope.Occurrence;

        internal async Task RevealAsync(CalendarOccurrence occurrence)
        {
            _mode = CalendarViewMode.Day;
            _anchor = CalendarClock.Day(occurrence.DisplayStart);
            _excluded.Remove(occurrence.CalendarId);
            ShowComposer(false);
            Select(occurrence);
            await RefreshAsync();
        }

        private void OpenComposer()
        {
            _editing = null;
            _deleting = false;
            _scope = CalendarEditScope.Occurrence;
            Title = "";
            Location = Notes = Reminder = RepeatCount = RepeatUntil = "";
            EventDate = _anchor.ToString("yyyy-MM-dd", CalendarCulture);
            EventZone = _owner.ViewerTimeZone;
            Start = "09:00";
            Duration = "60";
            DayCount = RepeatEvery = "1";
            Recurrence = 0;
            AllDay = ShowAsFree = false;
            _initialTiming = null;
            _initialRule = null;
            ShowComposer(true);
        }

        private Task BeginEditingAsync() => BeginChangeAsync(deleting: false);
        private Task DeleteAsync() => BeginChangeAsync(deleting: true);

        private async Task BeginChangeAsync(bool deleting)
        {
            if (_selected is not { } selected) return;
            var token = _owner._lifetime.Token;
            var session = await _owner.ConnectAsync(token);
            var current = await session.GetEventAsync(selected.Key, _owner.ViewerTimeZone, token);
            if (current is null) { await RefreshAsync(); Status = "日程已移除。"; return; }
            if (current.Series.Organizer is not null) throw new InvalidOperationException("外部组织者的日程由会议邀请更新。");
            _editing = current;
            _deleting = deleting;
            _scope = CalendarEditScope.Occurrence;
            Changed(nameof(FutureScopeVisibility), nameof(IsSingleScope), nameof(IsFutureScope), nameof(IsSeriesScope));
            LoadEditValues();
            ShowComposer(true);
        }

        private void LoadEditValues()
        {
            if (_editing is not { } edit || _deleting) return;
            var occurrence = edit.Occurrence;
            var schedule = new CalendarSchedule(occurrence.Title, occurrence.Timing, null, occurrence.Location, occurrence.Notes, occurrence.ReminderMinutes)
            { ShowAsFree = occurrence.ShowAsFree };
            if (EditScope == CalendarEditScope.Series)
                schedule = edit.Series.Segments[0].Schedule;
            else if (EditScope == CalendarEditScope.Following && edit.RecurrenceSource is { Recurrence: { } rule } source)
            {
                if (rule.Count is { } count)
                {
                    var start = CalendarClock.Day(source.Timing.Start.Local);
                    int prior = CalendarExpansion.Dates(source, start, occurrence.Key.OriginalDate.AddDays(-1), _owner._lifetime.Token).Count();
                    rule = rule with { Count = Math.Max(1, count - prior) };
                }
                schedule = schedule with { Recurrence = rule };
            }
            _initialTiming = schedule.Timing;
            _initialRule = schedule.Recurrence;
            Title = schedule.Title;
            Location = schedule.Location;
            Notes = schedule.Notes;
            AllDay = schedule.Timing.IsAllDay;
            ShowAsFree = schedule.ShowAsFree;
            EventZone = schedule.Timing.Start.Zone;
            EventDate = schedule.Timing.Start.Local.ToString("yyyy-MM-dd", CalendarCulture);
            Start = schedule.Timing.Start.Local.ToString("HH:mm", CalendarCulture);
            Duration = DurationLabel(schedule.Timing);
            DayCount = DaysLabel(schedule.Timing);
            Reminder = schedule.ReminderMinutes?.ToString(CalendarCulture) ?? "";
            Recurrence = _initialRule is not null ? (int)_initialRule.Frequency + 1 : 0;
            RepeatEvery = (_initialRule?.Interval ?? 1).ToString(CalendarCulture);
            RepeatCount = _initialRule?.Count?.ToString(CalendarCulture) ?? "";
            RepeatUntil = UntilLabel(_initialRule, EventZone);
            Changed(nameof(RecurrenceVisibility), nameof(RecurrenceOptionsVisibility), nameof(CanEditDate));
        }

        private async Task SaveAsync()
        {
            var token = _owner._lifetime.Token;
            var session = await _owner.ConnectAsync(token);
            if (_deleting && _editing is { } deletion)
            {
                await session.DeleteLocalEventAsync(deletion.Occurrence.Key, deletion.Series.Revision, EditScope, token);
                ShowComposer(false);
                Select(null);
                await RefreshAsync();
                Status = "已删除所选范围的日程。";
                return;
            }

            var timing = ReadTiming();
            var schedule = new CalendarSchedule(Title.Trim(), timing, ReadRule(), Location.Trim(), Notes,
                ReadOptionalInt(Reminder, 0, 10_080, "提醒须填写 0–10080 分钟。")) { ShowAsFree = ShowAsFree };
            if (_editing is not { } edit)
                await session.CreateEventAsync(CalendarSdk.LocalCalendarId, schedule, token);
            else if (EditScope == CalendarEditScope.Occurrence)
                await session.SetOccurrenceAsync(edit.Occurrence.Key, edit.Series.Revision, schedule, token);
            else if (EditScope == CalendarEditScope.Following)
                await session.SplitFutureAsync(edit.Occurrence.Key, edit.Series.Revision, schedule, token);
            else
                await session.UpdateSeriesAsync(edit.Series.Id, edit.Series.Revision, schedule, token);

            _excluded.Remove(_editing?.Series.CalendarId ?? CalendarSdk.LocalCalendarId);
            _anchor = CalendarClock.Day(timing.IsAllDay ? timing.Start.Local : CalendarClock.Convert(timing.Start.Instant, CalendarClock.Zone(_owner.ViewerTimeZone)));
            ShowComposer(false);
            await RefreshAsync();
            Status = "日程已保存到本机。";
        }

        private CalendarTiming ReadTiming()
        {
            var date = ParseDate(EventDate, "请用 YYYY-MM-DD 输入日期。");
            string zone = EventZone.Trim();
            if (_initialTiming is { } old && old.IsAllDay == AllDay && zone == old.Start.Zone && date == CalendarClock.Day(old.Start.Local) &&
                (AllDay ? DayCount == DaysLabel(old) : Start == old.Start.Local.ToString("HH:mm", CalendarCulture) && Duration == DurationLabel(old)))
                return old;
            if (AllDay)
                return CalendarTiming.AllDay(date, date.AddDays(ReadOptionalInt(DayCount, 1, 366, "全天日程的天数须在 1–366 之间。") ?? 1), zone);

            if (!TimeOnly.TryParseExact(Start, "HH:mm", CalendarCulture, DateTimeStyles.None, out var time))
                throw new InvalidDataException("请用 HH:mm 输入开始时间。");
            int length = ReadOptionalInt(Duration, 1, 527_040, "时长须在 1–527040 分钟之间。") ?? throw new InvalidDataException("请输入日程时长。");
            var first = CalendarWallTime.Resolve(date.ToDateTime(time), zone,
                _initialTiming?.Start.Resolution == CalendarWallResolution.LaterOverlap);
            var last = CalendarWallTime.FromInstant(first.Instant.AddMinutes(length), zone);
            return new(first, last, IsFloating: _initialTiming?.IsFloating == true);
        }

        private CalendarRecurrence? ReadRule()
        {
            if (RecurrenceVisibility != Visibility.Visible || Recurrence == 0) return null;
            if (Recurrence is < 1 or > 4) throw new InvalidDataException("请选择重复频率。");
            var frequency = (CalendarFrequency)(Recurrence - 1);
            var baseRule = _initialRule is { } existing && existing.Frequency == frequency ? existing : new CalendarRecurrence(frequency);
            int interval = ReadOptionalInt(RepeatEvery, 1, 366, "重复间隔须在 1–366 之间。") ?? 1;
            int? count = ReadOptionalInt(RepeatCount, 1, 10_000, "次数须在 1–10000 之间。");
            if (count.HasValue && !string.IsNullOrWhiteSpace(RepeatUntil)) throw new InvalidDataException("请填写次数或结束日期中的一项。");
            if (baseRule.UntilInstantInclusive.HasValue && RepeatUntil == UntilLabel(baseRule, _initialTiming!.Start.Zone))
                return baseRule with { Interval = interval, Count = count };
            var until = string.IsNullOrWhiteSpace(RepeatUntil) ? (DateOnly?)null : ParseDate(RepeatUntil, "请用 YYYY-MM-DD 输入重复结束日期。");
            if (until is { } end && end < ParseDate(EventDate, "日程日期无效。")) throw new InvalidDataException("结束日期早于日程日期。");
            return baseRule with { Interval = interval, Count = count, UntilDateInclusive = until, UntilInstantInclusive = null };
        }

        private static string UntilLabel(CalendarRecurrence? rule, string zone) => rule?.UntilDateInclusive?.ToString("yyyy-MM-dd", CalendarCulture) ??
            (rule?.UntilInstantInclusive is { } instant ? CalendarClock.Convert(instant, CalendarClock.Zone(zone)).ToString("yyyy-MM-dd", CalendarCulture) : "");
        private static string DurationLabel(CalendarTiming timing) => ((int)Math.Ceiling((timing.End.Instant - timing.Start.Instant).TotalMinutes)).ToString(CalendarCulture);
        private static string DaysLabel(CalendarTiming timing) => Math.Max(1,
            CalendarClock.Day(timing.End.Local).DayNumber - CalendarClock.Day(timing.Start.Local).DayNumber).ToString(CalendarCulture);
        private static DateOnly ParseDate(string text, string error) => DateOnly.TryParseExact(text, "yyyy-MM-dd", CalendarCulture,
            DateTimeStyles.None, out var date) ? date : throw new InvalidDataException(error);

        private static int? ReadOptionalInt(string text, int lower, int upper, string error)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            return int.TryParse(text, NumberStyles.None, CalendarCulture, out int value) && value >= lower && value <= upper
                ? value : throw new InvalidDataException(error);
        }
    }
}
