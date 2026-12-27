using Jalium.UI;

namespace Jalium.Works.Mail;

public sealed partial class CalendarWorkspace
{
    private sealed partial class View
    {
        private Dictionary<Guid, CalendarSeries> _series = [];
        private bool _compact;
        private string _pending = "";
        internal void StatusMessage(string message) => Status = message;
        private CalendarSeries? SelectedSeries => _selected is { } selected ? _series.GetValueOrDefault(selected.Key.SeriesId) : null;

        public PlannerState Planner { get; }
        public WorksCommand OpenPlanner { get; }
        public WorksCommand Reschedule { get; }
        public WorksCommand CancelMeeting { get; }
        public WorksCommand AcceptRoom { get; }
        public WorksCommand DeclineRoom { get; }
        public WorksCommand ConfirmMeetingAction { get; }
        public WorksCommand KeepMeeting { get; }
        public WorksCommand ReturnToAgenda { get; }
        public bool CompactDetails => _compact && (_selected is not null || _composing);
        public double DetailWidth { get; private set; } = 275;
        public Visibility AgendaPane => UiState.Visible(!CompactDetails);
        public Visibility SideVisibility => UiState.Visible(!_compact);
        public Visibility InspectVisibility => UiState.Visible(!_compact || CompactDetails);
        public Visibility ReturnVisibility => UiState.Visible(CompactDetails && !_composing);
        public Visibility AttendanceVisibility => UiState.Visible(Attendance.Length != 0);
        public Visibility MeetingVisibility => UiState.Visible(SelectedSeries?.Meeting is not null && _pending.Length == 0);
        public Visibility RoomRequestVisibility => UiState.Visible(SelectedSeries?.Meeting?.RoomId is not null &&
            Resource?.Response is CalendarResponse.NeedsAction or CalendarResponse.Tentative && _pending.Length == 0);
        public Visibility ConfirmationVisibility => UiState.Visible(_pending.Length != 0);
        public Visibility RoomVisibility => UiState.Visible(Resource is not null);
        public Visibility RejectedVisibility => UiState.Visible(Resource?.Response == CalendarResponse.Declined);
        private CalendarParticipant? Resource => SelectedSeries is { Participants.IsDefaultOrEmpty: false } s ?
            s.Participants.FirstOrDefault(p => p.Role == CalendarParticipantRole.Resource) : null;
        public string RoomState => Resource is { } room ? $"会议室 · {Response(room.Response)}" : "";
        public string ConfirmLabel => _pending switch { "accept" => "确认接受", "decline" => "确认拒绝", _ => "确认取消会议" };
        public string ConfirmText => _pending switch
        {
            "accept" => "复核当前忙闲后，接受这个本地会议室请求。",
            "decline" => "拒绝将释放会议室时段，会议会保留在组织者的日历。",
            _ when SelectedSeries?.OnlineMeeting is not null => "将释放本地时段。线上会议仍需在「线上待处理」中确认删除。",
            _ => "取消本地会议并释放参与者和会议室时段。不会向外部发送通知。"
        };
        public string Attendance
        {
            get
            {
                if (SelectedSeries is not { } s) return "";
                var rows = new List<string>();
                if (s.Organizer is { } host) rows.Add("组织者   " + host);
                if (!s.Participants.IsDefaultOrEmpty)
                    rows.AddRange(s.Participants.Select(p => (p.Role switch
                    {
                        CalendarParticipantRole.Resource => "资源", CalendarParticipantRole.Optional => "可选", _ => "必选"
                    }) + "   " + (p.Name.Length == 0 ? p.Address : p.Name) + " · " + Response(p.Response)));
                return string.Join("\n", rows);
            }
        }

        private static string Response(CalendarResponse value) => value switch
        {
            CalendarResponse.Accepted => "已接受", CalendarResponse.Declined => "已拒绝",
            CalendarResponse.Tentative => "暂定", _ => "待回复"
        };

        private static string EventLabel(CalendarOccurrence occurrence, CalendarSeries? series) =>
            series is { Participants.IsDefaultOrEmpty: false } &&
            series.Participants.Any(p => p.Role == CalendarParticipantRole.Resource && p.Response == CalendarResponse.Declined)
                ? "会议室已拒绝 · " + occurrence.Title : occurrence.Title;

        internal void Resize(double width)
        {
            if (width <= 0 || !double.IsFinite(width)) return;
            _compact = width < 775;
            DetailWidth = _compact ? width : Math.Clamp(Math.Round(width * .235), 244, 320);
            Planner.Resize(width);
            Changed(nameof(SideVisibility), nameof(DetailWidth), nameof(AgendaVisibility), nameof(GridVisibility));
            UpdateMeetingDetails();
        }

        private void UpdateMeetingDetails()
        {
            Changed(nameof(AgendaPane), nameof(InspectVisibility), nameof(ReturnVisibility), nameof(Attendance), nameof(OpenOnlineLabel),
                nameof(AttendanceVisibility), nameof(RoomRequestVisibility), nameof(RoomState), nameof(RoomVisibility),
                nameof(RejectedVisibility), nameof(MeetingVisibility), nameof(ConfirmationVisibility), nameof(ConfirmLabel), nameof(ConfirmText));
        }

        private async Task OpenPlannerAsync(bool reschedule)
        {
            if (_composing) { Status = "请先保存或取消日程编辑。"; return; }
            if (reschedule && SelectedSeries?.Meeting is null) return;
            await Planner.OpenAsync(await _owner.ConnectAsync(_owner._lifetime.Token), _anchor, reschedule ? SelectedSeries : null);
        }

        private async Task LeavePlannerAsync(CalendarSeries? booked)
        {
            if (booked is null)
            {
                await RefreshAsync();
                _owner.FocusCalendar("OpenPlanner");
                return;
            }
            var key = new CalendarOccurrenceKey(booked.Id, booked.Segments[0].FromDate);
            await _owner.OpenOccurrenceAsync(key, _owner._lifetime.Token);
            Status = booked.OnlineMeeting?.State == CalendarOnlineMeetingState.UpdatePending
                ? "本地排期已保存，请确认更新线上会议。" :
                booked.Participants.Any(p => p is { Role: CalendarParticipantRole.Resource, Response: CalendarResponse.NeedsAction })
                ? "会议已保存到本地，会议室待回复。" : "已在本地日历安排会议，未发送外部邀请。";
            _owner.FocusCalendar("Reschedule");
        }

        private Task RequestMeetingAction(string action)
        {
            _pending = action;
            UpdateMeetingDetails();
            _owner.FocusCalendar(action.Length != 0 ? "KeepMeeting" : "Reschedule");
            return Task.CompletedTask;
        }

        private async Task ChangeMeetingAsync()
        {
            if (SelectedSeries is not { Meeting: not null } series || _pending.Length == 0) return;
            var token = _owner._lifetime.Token;
            var session = await _owner.ConnectAsync(token);
            string action = _pending;
            try
            {
                if (action == "cancel") await session.CancelMeetingAsync(series.Id, series.Revision, token);
                else await session.RespondToRoomRequestAsync(series.Id, series.Revision, action == "accept", token);
            }
            finally
            {
                _pending = "";
                if (!_owner._disposed) await RefreshAsync();
            }
            Status = action switch { "accept" => "本地会议室已接受。", "decline" => "已拒绝请求并释放会议室。", _ => "本地会议已取消。" };
            if (action == "cancel" && series.OnlineMeeting is not null)
            {
                Status = "本地会议已取消，请在「线上待处理」中删除线上会议。";
                _owner.FocusCalendar("OnlineQueue");
            }
            else _owner.FocusCalendar(action == "cancel" ? "OpenPlanner" : "Reschedule");
        }
    }
}
