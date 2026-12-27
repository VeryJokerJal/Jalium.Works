using System.Globalization;
using Jalium.UI;

namespace Jalium.Works.Mail;

public sealed partial class MailDelegationPane
{
    private sealed partial class View
    {
        private Page _lastEdit;
        private DelegationRequest? _pending;
        private string _initialStart = "", _initialEnd = "";
        private bool _rejected;

        public string Subject { get; set => Set(ref field, value); } = "";
        public string Body { get; set => Set(ref field, value); } = "";
        public string Recipients { get; set => Set(ref field, value); } = "";
        public string FromTime { get; set => Set(ref field, value); } = "";
        public string ToTime { get; set => Set(ref field, value); } = "";
        public string ReceiptTitle { get; private set; } = "";
        public string ReceiptDetail { get; private set; } = "";
        public string EditorTitle => _lastEdit == Page.Compose ? "代发邮件" : "新建日程";
        public string EditorDetails => _lastEdit == Page.Compose
            ? "仅发送纯文本。服务器决定收件人看到共享身份还是代表关系。离开工作区会清空未提交的内容。"
            : $"写入对方的默认日历，不邀请其他人。请使用本机时间（{TimeZoneInfo.Local.Id}）。";
        public string PreviewTitle => _pending?.IsAppointment == true ? "核对日程" : "核对代发邮件";
        public string PreviewSubject => _pending?.Subject ?? "";
        public string PreviewBody => _pending?.Body ?? "";
        public string PreviewDetails => _pending is null ? "" : _pending.IsAppointment
            ? $"日历所有者   {_pending.Owner}\n本机时间   {Interval(_pending.Start!.Value, _pending.End!.Value)}"
            : $"发件地址   {_pending.Owner}\n收件人   {string.Join("，", _pending.Recipients)}";
        public string SubmitLabel => _pending?.IsAppointment == true ? "确认创建日程" : "确认代发邮件";
        private bool HasChanges => Subject.Length != 0 || Body.Length != 0 || Recipients.Length != 0 ||
            FromTime != _initialStart || ToTime != _initialEnd;
        public Visibility EditVisibility => UiState.Visible(Editing && !_leaving);
        public Visibility MailFieldsVisibility => UiState.Visible(_page == Page.Compose);
        public Visibility TimeFieldsVisibility => UiState.Visible(_page == Page.Appointment);
        public Visibility DiscardVisibility => UiState.Visible(_leaving);
        public Visibility PreviewVisibility => UiState.Visible(_page == Page.Preview);
        public Visibility PreviewBodyVisibility => UiState.Visible(_pending is { IsAppointment: false });
        public Visibility ResultVisibility => UiState.Visible(_page == Page.Receipt);
        public Visibility ReviseVisibility => UiState.Visible(_page == Page.Receipt && _rejected);

        private void ClearEditor()
        {
            Subject = Body = Recipients = FromTime = ToTime = _initialStart = _initialEnd = "";
            ReceiptTitle = ReceiptDetail = "";
            _leaving = _rejected = false;
            _pending = null;
        }

        private void Edit(Page mode, bool resume = false)
        {
            ClearData();
            if (!resume)
            {
                ClearEditor();
                if (mode == Page.Appointment)
                {
                    DateTime day = _day.ToDateTime(new TimeOnly(9, 0));
                    if (day < DateTime.Now) day = DateTime.Today.AddDays(1).AddHours(9);
                    FromTime = _initialStart = day.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                    ToTime = _initialEnd = day.AddMinutes(30).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                }
            }
            _pending = null;
            _lastEdit = mode;
            Show(mode, mode == Page.Compose ? "Recipients" : "Subject");
        }

        private void Prepare()
        {
            try
            {
                _pending = _page == Page.Compose
                    ? Session.PrepareMail(Recipients.Split([';', ',', '；', '，'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), Subject, Body)
                    : Session.PrepareAppointment(Subject, Parse(FromTime), Parse(ToTime));
                Show(Page.Preview, "Back");
            }
            catch (ArgumentException error) { Show(_page, notice: error.Message.Split(" (Parameter", StringSplitOptions.None)[0]); }

            static DateTimeOffset Parse(string value)
            {
                if (!DateTime.TryParseExact(value.Trim(), "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                    throw new ArgumentException("时间格式应为 yyyy-MM-dd HH:mm，例如 2030-04-18 09:30。");
                return Local(DateOnly.FromDateTime(time), TimeOnly.FromDateTime(time));
            }
        }

        private void Confirm()
        {
            if (_pending is not { } request) return;
            _ = ExecuteAsync(async token =>
            {
                var receipt = await request.SubmitAsync(token);
                token.ThrowIfCancellationRequested();
                _pending = null;
                _rejected = receipt.Status == DelegationStatus.Rejected;
                if (!_rejected) ClearEditor();
                ReceiptTitle = receipt.Status switch
                {
                    DelegationStatus.Accepted => "代发请求已受理",
                    DelegationStatus.Created => "日程已创建",
                    DelegationStatus.Rejected => "服务拒绝了请求",
                    _ => "请核对服务端记录"
                };
                ReceiptDetail = receipt.Detail;
                Show(Page.Receipt, "Back");
            });
        }

        private void UpdateEditor() => Changed(nameof(ReceiptTitle), nameof(ReceiptDetail), nameof(SubmitLabel),
            nameof(EditorTitle), nameof(EditorDetails), nameof(PreviewTitle), nameof(PreviewSubject), nameof(PreviewDetails),
            nameof(PreviewBody), nameof(PreviewBodyVisibility), nameof(EditVisibility), nameof(MailFieldsVisibility),
            nameof(TimeFieldsVisibility), nameof(DiscardVisibility), nameof(PreviewVisibility), nameof(ResultVisibility), nameof(ReviseVisibility));
    }
}
