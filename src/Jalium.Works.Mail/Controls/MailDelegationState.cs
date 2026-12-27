using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Mail;

public sealed partial class MailDelegationPane
{
    private enum Page { Setup, Home, Inbox, Calendar, Reader, Compose, Appointment, Preview, Receipt }

    private sealed record Row(string Heading, string Caption, string Meta, string Tag, WorksCommand? Open)
    {
        public string AccessibleName => $"{Heading}，{Caption}，{Meta}，{Tag}";
        public Visibility OpenVisibility => UiState.Visible(Open is not null);
        public Visibility TagVisibility => UiState.Visible(Tag.Length > 0);
    }

    private sealed partial class View : Bindable
    {
        private readonly MailDelegationPane _owner;
        private readonly List<WorksCommand> _actions = [];
        private CancellationTokenSource? _call;
        private MicrosoftGraphDelegation? _session;
        private Page _page;
        private string _notice = "";
        private bool _leaving;

        internal View(MailDelegationPane owner)
        {
            _owner = owner;
            Back = Action(GoBack);
            Connect = Action(() => _ = ConnectAsync(), () => !Connected);
            Disconnect = Action(() => { Reset(); _owner.FocusPart(); }, () => Connected && !Editing);
            Stop = new(() => _call?.Cancel(), () => Busy && _page != Page.Preview);
            Inbox = Action(() => Load(Page.Inbox), () => CanBrowse && Has(MailDelegationAccess.ReadInbox));
            Calendar = Action(() => Load(Page.Calendar), () => CanBrowse && Has(MailDelegationAccess.ReadCalendar));
            Compose = Action(() => Edit(Page.Compose), () => CanBrowse && Has(MailDelegationAccess.SendMail));
            Appointment = Action(() => Edit(Page.Appointment), () => CanBrowse && Has(MailDelegationAccess.CreateAppointment));
            Reload = Action(() => Load(_page), () => _page is Page.Inbox or Page.Calendar);
            Next = Action(() => Load(_page, next: true), () => More);
            Earlier = Action(() => Shift(-7), () => _page == Page.Calendar);
            Later = Action(() => Shift(7), () => _page == Page.Calendar);
            Review = Action(Prepare, () => Editing && !_leaving);
            Submit = Action(Confirm, () => _page == Page.Preview && _pending is not null);
            Discard = Action(Finish, () => _leaving);
            Revise = Action(() => Edit(_lastEdit, true), () => _page == Page.Receipt && _rejected);
        }

        public WorksCommand Back { get; }
        public WorksCommand Connect { get; }
        public WorksCommand Disconnect { get; }
        public WorksCommand Stop { get; }
        public WorksCommand Inbox { get; }
        public WorksCommand Calendar { get; }
        public WorksCommand Compose { get; }
        public WorksCommand Appointment { get; }
        public WorksCommand Reload { get; }
        public WorksCommand Next { get; }
        public WorksCommand Earlier { get; }
        public WorksCommand Later { get; }
        public WorksCommand Review { get; }
        public WorksCommand Submit { get; }
        public WorksCommand Discard { get; }
        public WorksCommand Revise { get; }
        public string Actor { get; set => Set(ref field, value); } = "";
        public string Owner { get; set => Set(ref field, value); } = "";
        public bool ReadInbox { get; set => Set(ref field, value); } = true;
        public bool ReadCalendar { get; set => Set(ref field, value); }
        public bool SendMail { get; set => Set(ref field, value); }
        public bool CreateEvent { get; set => Set(ref field, value); }

        public int ScopeColumns { get; set => Set(ref field, value); } = 4;
        public bool Busy => _call is not null;
        public bool Interactive => !Busy;
        public bool Connected => _session is not null;
        internal bool Editing => _page is Page.Compose or Page.Appointment;
        private bool CanBrowse => _page is Page.Home or Page.Inbox or Page.Calendar;
        private bool Has(MailDelegationAccess value) => _session?.Access.HasFlag(value) == true;
        private MicrosoftGraphDelegation Session => _session ?? throw new InvalidOperationException("请重新连接。");
        public bool ShowingInbox => _page == Page.Inbox;
        public bool ShowingCalendar => _page == Page.Calendar;
        public string Identity => _session is null ? "" : $"当前账号   {_session.Actor}";
        public string SharedAddress => _session?.Owner ?? "";
        public string BackLabel => _leaving ? "继续编辑" : _page switch
        {
            Page.Setup or Page.Home => "返回邮箱",
            Page.Reader => "返回收件箱",
            Page.Preview => "返回修改",
            Page.Receipt => "完成",
            _ => "返回"
        };
        public string Notice => _notice;
        public string Waiting => _page switch
        {
            Page.Setup => "正在核对登录账号…",
            Page.Preview => "正在提交，请勿重复操作…",
            _ => "正在读取共享数据…"
        };
        public Visibility SetupVisibility => UiState.Visible(!Connected);
        public Visibility SessionVisibility => UiState.Visible(Connected);
        public Visibility DisconnectVisibility => UiState.Visible(CanBrowse || _page == Page.Reader);
        public Visibility NavigationVisibility => UiState.Visible(CanBrowse);
        public Visibility HomeVisibility => UiState.Visible(_page == Page.Home);
        public Visibility InboxVisibility => UiState.Visible(Has(MailDelegationAccess.ReadInbox));
        public Visibility CalendarVisibility => UiState.Visible(Has(MailDelegationAccess.ReadCalendar));
        public Visibility ComposeVisibility => UiState.Visible(Has(MailDelegationAccess.SendMail));
        public Visibility AppointmentVisibility => UiState.Visible(Has(MailDelegationAccess.CreateAppointment));
        public Visibility NoticeVisibility => UiState.Visible(_notice.Length > 0 && !Busy);
        public Visibility BusyVisibility => UiState.Visible(Busy);
        public Visibility StopVisibility => UiState.Visible(Busy && _page != Page.Preview);

        internal void Reset()
        {
            var previous = _call;
            _call = null;
            previous?.Cancel();
            _session?.Dispose();
            _session = null;
            Actor = Owner = "";
            ReadInbox = true;
            SendMail = CreateEvent = ReadCalendar = false;
            _owner.ClearPassword();
            ClearEditor();
            _lastEdit = default;
            ClearData();
            _day = DateOnly.FromDateTime(DateTime.Today);
            Show(Page.Setup);
        }

        private void GoBack()
        {
            if (_leaving) { _leaving = false; Show(_page, "Subject"); return; }
            switch (_page)
            {
                case Page.Setup or Page.Home: _owner.Close(); break;
                case Page.Reader: _message = null; Show(Page.Inbox, "Inbox"); break;
                case Page.Preview: Edit(_lastEdit, true); break;
                case Page.Compose or Page.Appointment when HasChanges:
                    _leaving = true;
                    Show(_page, "Back");
                    break;
                default: Finish(); break;
            }
        }

        private string HomeFocus => Has(MailDelegationAccess.ReadInbox) ? "Inbox" :
            Has(MailDelegationAccess.ReadCalendar) ? "Calendar" : Has(MailDelegationAccess.SendMail) ? "Compose" : "Appointment";

        private void Finish()
        {
            ClearData();
            ClearEditor();
            Show(Page.Home, HomeFocus);
        }

        private async Task ConnectAsync()
        {
            var password = _owner._password?.Password ?? "";
            _owner.ClearPassword();
            var access = (ReadInbox ? MailDelegationAccess.ReadInbox : 0) | (ReadCalendar ? MailDelegationAccess.ReadCalendar : 0) |
                (SendMail ? MailDelegationAccess.SendMail : 0) | (CreateEvent ? MailDelegationAccess.CreateAppointment : 0);
            await ExecuteAsync(async token =>
            {
                var connection = await MicrosoftGraphDelegation.ConnectAsync(password, Actor, Owner, access, _owner.GraphClient, token);
                if (token.IsCancellationRequested) { connection.Dispose(); token.ThrowIfCancellationRequested(); }
                _session = connection;
                Show(Page.Home, HomeFocus);
            });
        }

        private WorksCommand Action(Action operation, Func<bool>? can = null)
        {
            var command = new WorksCommand(operation, () => !Busy && (can?.Invoke() ?? true));
            _actions.Add(command);
            return command;
        }

        private void Show(Page page, string? focus = null, string notice = "")
        {
            _page = page;
            _notice = notice;
            Refresh();
            if (_owner.GetTemplateChild("PART_DelegationScroll") is ScrollViewer scroll) scroll.ScrollToVerticalOffset(0);
            if (focus is not null) _owner.FocusPart(focus);
        }

        private async Task ExecuteAsync(Func<CancellationToken, Task> operation)
        {
            if (Busy) return;
            using var call = new CancellationTokenSource();
            _call = call;
            _notice = "";
            Refresh();
            if (_page != Page.Preview) _owner.FocusPart("Stop");
            try { await operation(call.Token); }
            catch (OperationCanceledException) when (call.IsCancellationRequested)
            {
                if (call == _call) _notice = "操作已停止。";
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (call != _call) return;
                if (_page is Page.Inbox or Page.Calendar or Page.Reader)
                {
                    ClearData();
                    _page = Page.Home;
                }
                _notice = error is InvalidOperationException or ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException
                    ? error.Message.Split(" (Parameter", StringSplitOptions.None)[0] : "操作未完成，请核对连接和访问范围。";
            }
            finally
            {
                if (_call == call)
                {
                    _call = null;
                    Refresh();
                    if (_notice.Length > 0) _owner.FocusPart(Connected ? "Back" : "DelegationToken");
                }
            }
        }

        private void Refresh()
        {
            Changed(nameof(Busy), nameof(Interactive), nameof(Connected), nameof(SetupVisibility), nameof(SessionVisibility),
                nameof(DisconnectVisibility), nameof(NavigationVisibility), nameof(HomeVisibility), nameof(ShowingInbox), nameof(ShowingCalendar),
                nameof(InboxVisibility), nameof(CalendarVisibility), nameof(ComposeVisibility), nameof(AppointmentVisibility),
                nameof(BackLabel), nameof(Waiting), nameof(Identity), nameof(SharedAddress), nameof(Notice), nameof(NoticeVisibility),
                nameof(BusyVisibility), nameof(StopVisibility));
            UpdateData();
            UpdateEditor();
            foreach (var action in _actions) action.Requery();
            foreach (var row in Rows) row.Open?.Requery();
            Stop.Requery();
        }

        private void Changed(params string[] names) { foreach (var name in names) Notify(name); }
    }
}
