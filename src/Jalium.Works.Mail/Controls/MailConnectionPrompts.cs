using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Mail;

[TemplatePart(Name = "PART_DisplayName", Type = typeof(TextBox))]
[TemplatePart(Name = "PART_Address", Type = typeof(TextBox))]
[TemplatePart(Name = "PART_UserName", Type = typeof(TextBox))]
[TemplatePart(Name = "PART_IncomingHost", Type = typeof(TextBox))]
[TemplatePart(Name = "PART_IncomingPort", Type = typeof(TextBox))]
[TemplatePart(Name = "PART_IncomingSecurity", Type = typeof(ComboBox))]
[TemplatePart(Name = "PART_OutgoingHost", Type = typeof(TextBox))]
[TemplatePart(Name = "PART_OutgoingPort", Type = typeof(TextBox))]
[TemplatePart(Name = "PART_OutgoingSecurity", Type = typeof(ComboBox))]
[TemplatePart(Name = "PART_Authentication", Type = typeof(ComboBox))]
public sealed class MailAccountPrompt : Control
{
    public static readonly DependencyProperty ErrorProperty = DependencyProperty.Register(nameof(Error),
        typeof(string), typeof(MailAccountPrompt), new PropertyMetadata(""));

    static MailAccountPrompt() => DefaultStyleKeyProperty.OverrideMetadata(typeof(MailAccountPrompt),
        new FrameworkPropertyMetadata(typeof(MailAccountPrompt)));

    public string Error { get => (string)GetValue(ErrorProperty)!; private set => SetValue(ErrorProperty, value); }

    internal void FocusAddress()
    {
        ApplyTemplate();
        (GetTemplateChild("PART_Address") as TextBox)?.Focus();
    }

    internal bool TryReadAccount(out MailAccount? account)
    {
        account = null;
        if (!int.TryParse(Read("PART_IncomingPort"), out int incomingPort) || !int.TryParse(Read("PART_OutgoingPort"), out int outgoingPort))
        {
            Error = "请填写 IMAP 和 SMTP 的数字端口。";
            return false;
        }
        string address = Read("PART_Address");
        string label = Read("PART_DisplayName");
        string userName = Read("PART_UserName");
        var candidate = new MailAccount(Guid.NewGuid(), label.Length == 0 ? address : label, address, userName.Length == 0 ? address : userName,
            new(Read("PART_IncomingHost"), incomingPort, Security("PART_IncomingSecurity")),
            new(Read("PART_OutgoingHost"), outgoingPort, Security("PART_OutgoingSecurity")),
            Index("PART_Authentication") == 1 ? MailAuthentication.OAuth2 : MailAuthentication.Password);
        try { MailWorkspaceSession.ValidateAccount(candidate); }
        catch (InvalidDataException error) { Error = error.Message; return false; }
        account = candidate;
        return true;
    }

    private string Read(string name) => (GetTemplateChild(name) as TextBox)?.Text?.Trim() ?? "";
    private int Index(string name) => (GetTemplateChild(name) as ComboBox)?.SelectedIndex ?? 0;
    private MailTransportSecurity Security(string name) => Index(name) == 1 ? MailTransportSecurity.StartTls : MailTransportSecurity.Tls;
}

[TemplatePart(Name = "PART_MailCredential", Type = typeof(PasswordBox))]
public sealed class MailCredentialPrompt : Control
{
    public static readonly DependencyProperty MessageProperty = DependencyProperty.Register(nameof(Message),
        typeof(string), typeof(MailCredentialPrompt), new PropertyMetadata(""));
    public static readonly DependencyProperty ErrorProperty = DependencyProperty.Register(nameof(Error),
        typeof(string), typeof(MailCredentialPrompt), new PropertyMetadata(""));
    private PasswordBox? _credential;

    static MailCredentialPrompt() => DefaultStyleKeyProperty.OverrideMetadata(typeof(MailCredentialPrompt),
        new FrameworkPropertyMetadata(typeof(MailCredentialPrompt)));

    public string Message { get => (string)GetValue(MessageProperty)!; set => SetValue(MessageProperty, value); }
    public string Error { get => (string)GetValue(ErrorProperty)!; private set => SetValue(ErrorProperty, value); }

    public override void OnApplyTemplate()
    {
        Clear();
        base.OnApplyTemplate();
        _credential = GetTemplateChild("PART_MailCredential") as PasswordBox;
    }

    internal void FocusCredential()
    {
        ApplyTemplate();
        _credential?.Focus();
    }

    internal bool TryReadCredential(out string? value)
    {
        value = _credential?.Password;
        if (!string.IsNullOrWhiteSpace(value) && value.Length <= 16384 && !value.Any(char.IsControl)) return true;
        value = null;
        Error = "请输入有效的邮箱凭证。";
        _credential?.Focus();
        return false;
    }

    internal void Clear()
    {
        if (_credential is not null) _credential.Password = "";
    }
}
