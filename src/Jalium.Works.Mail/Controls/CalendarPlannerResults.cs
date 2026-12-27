using System.Globalization;
using Jalium.UI;

namespace Jalium.Works.Mail;

public sealed partial class CalendarWorkspace
{
    private sealed record PlannerCandidate(string Time, string Detail, string Attendance, bool IsCurrent, WorksCommand Select)
    {
        public string AccessibleName => $"{Time}，{Detail}，{Attendance}";
        public Visibility SelectedVisibility => UiState.Visible(IsCurrent);
    }

    private sealed record PlannerBlock(double Width, CalendarAvailabilityStatus Status, string Hint)
    {
        public bool Busy => Status == CalendarAvailabilityStatus.Busy;
        public bool OffHours => Status == CalendarAvailabilityStatus.OutsideHours;
        public bool Unavailable => Status is CalendarAvailabilityStatus.Closed or CalendarAvailabilityStatus.TooSmall;
    }
    private sealed record PlannerTrack(string Name, string Detail, string Hint, PlannerBlock[] Blocks, double BarWidth,
        Thickness HighlightOffset, double HighlightWidth)
    {
        public Visibility HighlightVisibility => UiState.Visible(HighlightWidth > 0);
    }

    private sealed partial class PlannerState
    {
        public PlannerTrack[] Tracks { get; private set; } = [];
        public PlannerCandidate[] Slots { get; private set; } = [];
        public string StartLabel { get; private set; } = "";
        public string MiddleLabel { get; private set; } = "";
        public string EndLabel { get; private set; } = "";
        public string ResultHeading => _results is null ? "共同空闲时间" : $"{Date}  ·  参与日历";
        public string SlotHeading => $"候选时间   {Slots.Length}";
        public string BookLabel => _editing is not null ? "确认改期" :
            _selected?.Members.LastOrDefault()?.Policy == CalendarBookingPolicy.ApprovalRequired ? "提交本地申请" : "安排本地会议";
        public string Summary => _selected is null ? "" : _narrow ? SlotTime(_selected) : SlotTime(_selected) + "  ·  " + RoomName(_selected);
        public string Conflicts { get; private set; } = "";
        public string GuestSummary { get; private set; } = "";
        public Visibility ConflictVisibility => UiState.Visible(Conflicts.Length != 0);
        public double NameWidth => _narrow && _width < 500 ? 96 : 150;
        public double PlotWidth => Math.Max(82, Math.Floor(_width - (_narrow ? 0 : LeftWidth) - NameWidth - 68));

        private CalendarMeetingSearch BuildSearch()
        {
            if (Host?.Availability is null) throw new InvalidOperationException("请先在「工作时间」中配置组织者的邮箱和工作时段。");
            if (!DateOnly.TryParseExact(Date.Trim(), "yyyy-MM-dd", Format, DateTimeStyles.None, out var date))
                throw new InvalidDataException("请按 YYYY-MM-DD 输入会议日期。");
            int start = Minute(From, false), end = Minute(Until, true);
            if (end <= start) throw new InvalidDataException("结束时间应晚于开始时间。");
            var midnight = date.ToDateTime(TimeOnly.MinValue);
            var first = CalendarWallTime.Resolve(midnight.AddMinutes(start), ZoneLabel);
            var last = CalendarWallTime.Resolve(midnight.AddMinutes(end), ZoneLabel, preferLaterOverlap: true);
            if (first.Resolution == CalendarWallResolution.GapBeforeTransition || last.Resolution == CalendarWallResolution.GapBeforeTransition)
                throw new InvalidDataException("所选边界落在夏令时跳过的时段，请调整时间。");
            if (!int.TryParse(Duration.Trim(), NumberStyles.None, Format, out int length) || length is < 1 or > 1440 ||
                TimeSpan.FromMinutes(length) > last.Instant - first.Instant)
                throw new InvalidDataException("会议时长应为 1 至 1440 分钟，且不超出搜索时段。");
            int seats = 0;
            if (Seats.Trim().Length != 0 && (!int.TryParse(Seats.Trim(), NumberStyles.None, Format, out seats) || seats is < 1 or > 10000))
                throw new InvalidDataException("最低座位数应为 1 至 10000，也可留空按人数计算。");
            if (seats != 0 && !Rooms.Any(r => r.Included)) throw new InvalidDataException("已指定座位数，请至少勾选一个候选会议室。");
            return new(Organizer, first.Instant, last.Instant, length, Math.Min(15, length), seats, Limit: 100)
            {
                Required = [.. People.Where(p => p.Index == 1).Select(p => p.Calendar.Id)],
                Optional = [.. People.Where(p => p.Index == 2).Select(p => p.Calendar.Id)],
                Rooms = [.. Rooms.Where(r => r.Included).Select(r => r.Calendar.Id)],
                RescheduleSeriesId = _editing?.Id,
                ExpectedRevision = _editing?.Revision
            };
        }

        private async Task SearchAsync()
        {
            if (_profile) return;
            InvalidateCandidates();
            var search = BuildSearch();
            var result = await Session.FindMeetingTimesAsync(search, Token);
            if (_owner._disposed) return;
            _search = search;
            _results = result;
            _selected = result.Candidates.FirstOrDefault();
            _review = true;
            RefreshResults();
            _owner.FocusCalendar(_narrow ? "ChangeSearch" : "FindSlots");
        }

        private async Task BookAsync()
        {
            if (_search is null || _selected is null || _profile) return;
            if (string.IsNullOrWhiteSpace(Title))
            {
                _review = false;
                _message = "请先填写会议主题。";
                _owner.FocusCalendar("MeetingTitle");
                return;
            }
            var previous = _editing?.Segments[0].Schedule;
            var result = await Session.ScheduleMeetingAsync(_search, _selected, Title.Trim(), previous?.Notes ?? "",
                previous is null ? 15 : previous.ReminderMinutes, Token);
            if (result.Series is not null)
            {
                await CloseAsync(result.Series);
                return;
            }
            string details = string.Join("、", result.CheckedSlot.Members.Where(m => m.Status != CalendarAvailabilityStatus.Free)
                .Select(m => $"{m.Name}（{Describe(m.Status)}）"));
            string reason = result.Outcome switch
            {
                CalendarMeetingOutcome.RoomDeclined => "会议室拒绝了本次安排",
                CalendarMeetingOutcome.AvailabilityChanged => "参与日历或可选人员的忙闲已变化",
                _ => "该时段已出现冲突"
            };
            InvalidateCandidates();
            _message = reason + (details.Length == 0 ? "" : "，" + details) + "。未保存会议，请重新查找。";
            _owner.FocusCalendar("FindSlots");
        }

        private static string Describe(CalendarAvailabilityStatus status) => status switch
        {
            CalendarAvailabilityStatus.Busy => "忙碌", CalendarAvailabilityStatus.OutsideHours => "非工作时间",
            CalendarAvailabilityStatus.TooSmall => "容量不足", CalendarAvailabilityStatus.Closed => "不开放", _ => "空闲"
        };

        private string SlotTime(CalendarMeetingSlot slot)
        {
            var zone = CalendarClock.Zone(ZoneLabel);
            var start = TimeZoneInfo.ConvertTime(slot.Start, zone);
            var end = TimeZoneInfo.ConvertTime(slot.End, zone);
            return zone.IsAmbiguousTime(start.DateTime) || start.Offset != end.Offset ?
                $"{start:HH:mm zzz} – {end:HH:mm zzz}" : $"{start:HH:mm} – {end:HH:mm}";
        }

        private static string RoomName(CalendarMeetingSlot slot) => slot.RoomId is null ? "无会议室" :
            slot.Members.Last().Name + (slot.Members.Last().Policy == CalendarBookingPolicy.ApprovalRequired ? " · 需确认" : "");

        private void RefreshResults()
        {
            var options = _results?.Candidates ?? [];
            Slots = options.Select(slot => new PlannerCandidate(SlotTime(slot), RoomName(slot),
                slot.OptionalConflicts > 0 ? $"{slot.OptionalConflicts} 位可选冲突" : "全员空闲", slot == _selected,
                Command(() => { _selected = slot; RefreshResults(); _owner.FocusCalendar("BookMeeting"); return Task.CompletedTask; }))).ToArray();
            Conflicts = _selected is not null ? string.Join("、", _selected.Members.Where(m => m.Status != CalendarAvailabilityStatus.Free)
                .Select(m => $"{m.Name}（{Describe(m.Status)}）")) : "";
            GuestSummary = _selected is null ? "" : _narrow ? RoomName(_selected) :
                "组织者及与会者 " + _selected.Members.Count(m => m.Role != CalendarParticipantRole.Resource).ToString(Format) + " 人";
            if (_results is not null && _search is { } search)
            {
                var zone = CalendarClock.Zone(ZoneLabel);
                StartLabel = TimeZoneInfo.ConvertTime(search.Earliest, zone).ToString("HH:mm", Format);
                EndLabel = TimeZoneInfo.ConvertTime(search.Latest, zone).ToString("HH:mm", Format);
                MiddleLabel = TimeZoneInfo.ConvertTime(search.Earliest + (search.Latest - search.Earliest) / 2, zone).ToString("HH:mm", Format);
            }
            BuildTracks();
            foreach (var name in new[] { nameof(Slots), nameof(Summary), nameof(BookLabel), nameof(SlotHeading),
                nameof(StartLabel), nameof(EndLabel), nameof(MiddleLabel), nameof(PromptVisibility), nameof(ResultVisibility),
                nameof(SlotVisibility), nameof(NoSlotVisibility), nameof(Conflicts), nameof(ConflictVisibility), nameof(GuestSummary),
                nameof(ResultHeading) }) Notify(name);
            Book.Requery();
        }

        private void BuildTracks()
        {
            Notify(nameof(NameWidth)); Notify(nameof(PlotWidth));
            Tracks = _results is null || _search is null ? [] :
                _results.Tracks.Select((track, index) => BuildTrack(_search, track, _results.FirstSlot[index])).ToArray();
            Notify(nameof(Tracks));
        }

        private PlannerTrack BuildTrack(CalendarMeetingSearch search, CalendarAvailabilityTrack source, CalendarAvailabilityCheck member)
        {
            double Scale(DateTimeOffset time) => Math.Round((time - search.Earliest).TotalMinutes /
                (search.Latest - search.Earliest).TotalMinutes * PlotWidth);
            var zone = CalendarClock.Zone(ZoneLabel);
            var selected = _selected?.Members.FirstOrDefault(m => m.CalendarId == member.CalendarId);
            string role = member.CalendarId == Organizer ? "组织者" : member.Role switch
            {
                CalendarParticipantRole.Required => "必选", CalendarParticipantRole.Optional => "可选", _ => "会议室"
            };
            string detail = selected is null ? member.Status is CalendarAvailabilityStatus.TooSmall or CalendarAvailabilityStatus.Closed
                ? Describe(member.Status) : role : $"{selected.LocalStart:HH:mm}–{selected.LocalEnd:HH:mm}";
            string hint = $"{member.Name} · {role} · {member.TimeZone}" + (selected is null ? "" : $" · {Describe(selected.Status)}");
            var bars = source.Intervals.Select(block =>
            {
                var status = member.Status == CalendarAvailabilityStatus.TooSmall ? member.Status : block.Status;
                string time = $"{TimeZoneInfo.ConvertTime(block.Start, zone):HH:mm}–{TimeZoneInfo.ConvertTime(block.End, zone):HH:mm}";
                return new PlannerBlock(Scale(block.End) - Scale(block.Start), status, time + " · " + Describe(status));
            }).Where(block => block.Width > 0).ToArray();
            double offset = selected is null ? 0 : Scale(selected.LocalStart);
            return new(member.Name, detail, hint, bars, PlotWidth, new Thickness(offset, 0, 0, 0),
                selected is null ? 0 : Math.Max(2, Scale(selected.LocalEnd) - offset));
        }
    }
}
