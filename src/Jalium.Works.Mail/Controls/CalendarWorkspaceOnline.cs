using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Mail;

public sealed partial class CalendarWorkspace
{
    /// <summary>Optional host-managed meeting service. By default the template requests a one-use delegated Teams token.</summary>
    public ICalendarOnlineMeetingProvider? OnlineMeetingProvider { get; set; }

    private PasswordBox? _onlineToken;
    private string? TakeOnlineToken()
    {
        if (_onlineToken is null) return null;
        string value = _onlineToken.Password;
        _onlineToken.Password = "";
        return value;
    }

    private sealed partial class View
    {
        private CalendarSeries? _online;
        private ICalendarOnlineMeetingProvider? _hostService;
        private CancellationTokenSource? _onlineCall;
        private bool _askDelete;
        private Guid[] _queue = [];
        private CalendarOnlineMeeting? Link => _online?.OnlineMeeting;
        private bool Deleting => _askDelete || Link?.State == CalendarOnlineMeetingState.DeletePending;
        private bool Recovering => Deleting && Link?.RemoteId is null;
        private bool NeedsRequest => Deleting || Link?.State != CalendarOnlineMeetingState.Ready;
        private bool CanUseService => Link is null || Link.ProviderId == (_hostService?.ProviderId ?? MicrosoftGraphMeetingProvider.Id);
        internal bool OnlineOpen => _online is not null;
        internal bool OnlineRunning => _onlineCall is not null;
        internal bool HasConfirmation => _pending.Length != 0;

        public WorksCommand OpenOnline { get; }
        public WorksCommand NextOnline { get; }
        public WorksCommand OnlineBack { get; }
        public WorksCommand OnlineCopy { get; }
        public WorksCommand OnlineRemove { get; }
        public WorksCommand OnlineSubmit { get; }
        public WorksCommand OnlineStop { get; }
        public bool OnlineIdle => !OnlineRunning;
        public Visibility CalendarPageVisibility => UiState.Visible(!Planner.IsOpen && !OnlineOpen);
        public Visibility OnlineVisibility => UiState.Visible(OnlineOpen);
        public Visibility QueueVisibility => UiState.Visible(_queue.Length > 0);
        public Visibility NextOnlineVisibility => UiState.Visible(_queue.Any(id => id != _online?.Id));
        public Visibility OnlineCopyVisibility => UiState.Visible(!Deleting && Link?.State == CalendarOnlineMeetingState.Ready);
        public Visibility OnlineDeleteVisibility => UiState.Visible(!Deleting && Link is not null && CanUseService);
        public Visibility OnlineRequestVisibility => UiState.Visible(NeedsRequest && CanUseService);
        public Visibility OnlineTokenVisibility => UiState.Visible(NeedsRequest && CanUseService && _hostService is null);
        public Visibility OnlineStopVisibility => UiState.Visible(OnlineRunning);
        public Visibility OnlineActionVisibility => UiState.Visible(OnlineIdle);
        public Visibility OnlineStatusVisibility => UiState.Visible(!string.IsNullOrEmpty(Status));
        public string OnlineQueueLabel => $"线上待处理 · {_queue.Length}";
        public string OpenOnlineLabel => SelectedSeries?.OnlineMeeting?.State switch
        {
            CalendarOnlineMeetingState.Ready => "查看加入链接", CalendarOnlineMeetingState.Creating => "找回线上会议",
            CalendarOnlineMeetingState.UpdatePending => "更新线上会议", CalendarOnlineMeetingState.DeletePending => "处理线上删除",
            _ => "添加线上会议"
        };
        public string OnlineBackLabel => _askDelete && Link?.State != CalendarOnlineMeetingState.DeletePending ? "放弃删除" : "返回日历";
        public string OnlineTitle => _online?.Segments[0].Schedule.Title ?? "";
        public string OnlineHost => _online?.Organizer ?? "";
        public string OnlineService => (Link?.ProviderId ?? _hostService?.ProviderId) switch
        {
            null or MicrosoftGraphMeetingProvider.Id => "Microsoft Teams", { } id => id
        };
        public string OnlineWhen
        {
            get
            {
                if (_online is null) return "";
                var timing = _online.Segments[0].Schedule.Timing;
                var start = timing.Start.Local;
                var end = timing.End.Local;
                string until = end.Date == start.Date ? $"{end:HH:mm}" : $"{end:MM-dd HH:mm}";
                return $"{start:yyyy-MM-dd  HH:mm} – {until}   ·   {timing.Start.Zone}";
            }
        }
        public string OnlineBadge => _online?.IsCancelled == true ? "本地已取消" : Deleting ? "待删除" : Link?.State switch
        {
            CalendarOnlineMeetingState.Ready => "已同步", CalendarOnlineMeetingState.Creating => "待确认",
            CalendarOnlineMeetingState.UpdatePending => "待更新", _ => "尚未创建"
        };
        public string OnlineUrl => !Deleting && Link?.State == CalendarOnlineMeetingState.Ready ? Link.JoinUrl ?? "" : "";
        public string OnlineAction => Recovering ? "找回或创建后删除" : Deleting ? "确认删除线上会议" : Link?.State switch
        {
            CalendarOnlineMeetingState.Creating => "按原标识重试",
            CalendarOnlineMeetingState.UpdatePending => "同步更改", _ => "创建加入链接"
        };
        public string OnlineExplanation => !CanUseService ? "请通过原会议服务管理此链接。" :
            Recovering ? "上次创建结果未知。将按原标识找回会议并删除。如果服务中没有记录，将先创建再删除。" :
            Deleting ? "删除后原链接将失效。" + (_online?.IsCancelled == true ? "本地会议已取消。" : "本地会议和会议室预订将保留。") :
            Link?.State switch
            {
                CalendarOnlineMeetingState.Ready => "仅向参会者分享加入链接。日历不会自动发送邀请。",
                CalendarOnlineMeetingState.Creating => "上次创建结果未知。将使用原标识查询或创建会议，并核对最新主题和时间。",
                CalendarOnlineMeetingState.UpdatePending => "本地排期已更改。将更新原会议的主题和时间，保留同一场线上会议。",
                _ => "仅同步主题和时间。人员、地点和备注留在本地，不自动发送邀请。"
            };

        private void RefreshOnline()
        {
            _queue = [.. _series.Values.Where(v => v.OnlineMeeting is { State: not CalendarOnlineMeetingState.Ready })
                .OrderByDescending(v => v.IsCancelled).ThenBy(v => v.Segments[0].Schedule.Timing.Start.Instant).Select(v => v.Id)];
            if (_online is not null) _online = _series.GetValueOrDefault(_online.Id);
            Changed(nameof(QueueVisibility), nameof(OnlineQueueLabel), nameof(OpenOnlineLabel));
            NotifyOnline();
        }

        private void NotifyOnline() => Changed(nameof(OnlineIdle), nameof(OnlineVisibility), nameof(CalendarPageVisibility),
            nameof(OnlineBackLabel), nameof(OnlineTitle), nameof(OnlineHost), nameof(OnlineService), nameof(OnlineWhen), nameof(OnlineBadge),
            nameof(OnlineUrl), nameof(OnlineExplanation), nameof(OnlineAction), nameof(OnlineCopyVisibility), nameof(OnlineDeleteVisibility),
            nameof(OnlineRequestVisibility), nameof(OnlineTokenVisibility), nameof(OnlineStopVisibility), nameof(OnlineActionVisibility),
            nameof(NextOnlineVisibility));

        private Task ShowOnline(bool next)
        {
            if (_composing) { Status = "请先保存或取消日程编辑。"; return Task.CompletedTask; }
            int index = _online is null ? -1 : Array.IndexOf(_queue, _online.Id);
            var item = next && _queue.Length != 0 ? _series[_queue[(index + 1) % _queue.Length]] : SelectedSeries;
            if (item?.Meeting is null) return Task.CompletedTask;
            _owner.TakeOnlineToken();
            _online = item;
            _hostService = _owner.OnlineMeetingProvider;
            _askDelete = false;
            NotifyOnline();
            FocusOnline();
            return Task.CompletedTask;
        }

        private Task RequestOnlineDeletion()
        {
            if (Link is null) return Task.CompletedTask;
            _owner.TakeOnlineToken();
            _askDelete = true;
            NotifyOnline();
            _owner.FocusCalendar("OnlineBack");
            return Task.CompletedTask;
        }

        private void FocusOnline() => _owner.FocusCalendar(!CanUseService ? "OnlineBack" :
            !NeedsRequest ? "OnlineCopy" : _hostService is null ? "OnlineToken" : Deleting ? "OnlineBack" : "OnlineSubmit");

        private Task LeaveOnline()
        {
            if (_askDelete && Link?.State != CalendarOnlineMeetingState.DeletePending)
            {
                _owner.TakeOnlineToken();
                _askDelete = false;
                NotifyOnline();
                _owner.FocusCalendar("OnlineRemove");
            }
            else
            {
                CloseOnline();
                _owner.FocusCalendar(SelectedSeries?.Meeting is not null ? "OpenOnline" : _queue.Length > 0 ? "OnlineQueue" : "OpenPlanner");
            }
            return Task.CompletedTask;
        }

        internal void CloseOnline()
        {
            _owner.TakeOnlineToken();
            _askDelete = false;
            _online = null;
            _hostService = null;
            NotifyOnline();
        }

        private Task CopyOnlineLink()
        {
            if (OnlineUrl.Length == 0) return Task.CompletedTask;
            try { Clipboard.SetText(OnlineUrl); Status = "已复制加入链接。"; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Status = "无法写入剪贴板，请手动复制链接。";
                _owner.FocusCalendar("OnlineLink");
            }
            return Task.CompletedTask;
        }

        private async Task SubmitOnlineAsync()
        {
            if (_online is not { } meeting || !NeedsRequest || !CanUseService || OnlineRunning) return;
            bool deleting = Deleting, recover = Recovering;
            var service = _hostService;
            if (service is null)
            {
                try { service = new MicrosoftGraphMeetingProvider(_owner.TakeOnlineToken() ?? ""); }
                catch (ArgumentException)
                {
                    Status = "请输入有效的组织账号访问令牌，无需 Bearer 前缀。";
                    _owner.FocusCalendar("OnlineToken");
                    return;
                }
            }

            using var operation = CancellationTokenSource.CreateLinkedTokenSource(_owner._lifetime.Token);
            _onlineCall = operation;
            Status = "正在核对组织者和线上会议…";
            NotifyOnline();
            _owner.FocusCalendar("OnlineStop");
            string result;
            try
            {
                var session = await _owner.ConnectAsync(operation.Token);
                if (deleting)
                {
                    await session.DeleteOnlineMeetingAsync(meeting.Id, meeting.Revision, service, recover, operation.Token);
                    result = "线上会议已删除。";
                }
                else
                {
                    var current = await session.SyncOnlineMeetingAsync(meeting.Id, meeting.Revision, service, operation.Token);
                    result = current.OnlineMeeting?.State == CalendarOnlineMeetingState.Ready
                        ? "加入链接已保存到日历。" : "同步期间日程有变化，请核对待处理事项。";
                }
            }
            catch (OperationCanceledException) { result = "已停止等待。远端操作可能已完成，请核对状态后按原标识重试。"; }
            catch (MailRevisionException) { result = "会议已在其他窗口更改，请核对当前排期后再操作。"; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                result = _hostService is null && error is IOException or InvalidDataException or InvalidOperationException
                    ? error.Message : "会议服务未能确认操作。请检查账号和网络后重试。";
            }
            finally
            {
                _onlineCall = null;
                if (!_owner._disposed) NotifyOnline();
            }
            if (_owner._disposed) return;
            await RefreshAsync();
            if (_owner._disposed) return;
            Status = result;
            if (_online is null || _online.OnlineMeeting is null && (deleting || _online.IsCancelled))
            {
                CloseOnline();
                _owner.FocusCalendar(SelectedSeries?.Meeting is not null ? "OpenOnline" : _queue.Length != 0 ? "OnlineQueue" : "OpenPlanner");
                return;
            }
            FocusOnline();
        }
    }
}
