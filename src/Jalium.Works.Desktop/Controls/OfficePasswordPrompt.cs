using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Desktop;

[TemplatePart(Name = "PART_Password", Type = typeof(PasswordBox))]
[TemplatePart(Name = "PART_Confirmation", Type = typeof(PasswordBox))]
public sealed class OfficePasswordPrompt : Control
{
    public static readonly DependencyProperty MessageProperty = DependencyProperty.Register(nameof(Message),
        typeof(string), typeof(OfficePasswordPrompt), new PropertyMetadata(""));
    public static readonly DependencyProperty ErrorProperty = DependencyProperty.Register(nameof(Error),
        typeof(string), typeof(OfficePasswordPrompt), new PropertyMetadata(""));
    public static readonly DependencyProperty MaximumLengthProperty = DependencyProperty.Register(nameof(MaximumLength),
        typeof(int), typeof(OfficePasswordPrompt), new PropertyMetadata(255));
    public static readonly DependencyProperty RequiresConfirmationProperty = DependencyProperty.Register(nameof(RequiresConfirmation),
        typeof(bool), typeof(OfficePasswordPrompt), new PropertyMetadata(false));

    private PasswordBox? _password;
    private PasswordBox? _confirmation;

    static OfficePasswordPrompt() => DefaultStyleKeyProperty.OverrideMetadata(typeof(OfficePasswordPrompt),
        new FrameworkPropertyMetadata(typeof(OfficePasswordPrompt)));

    public string Message { get => (string)GetValue(MessageProperty)!; set => SetValue(MessageProperty, value); }
    public string Error { get => (string)GetValue(ErrorProperty)!; set => SetValue(ErrorProperty, value); }
    public int MaximumLength { get => (int)GetValue(MaximumLengthProperty)!; set => SetValue(MaximumLengthProperty, value); }
    public bool RequiresConfirmation { get => (bool)GetValue(RequiresConfirmationProperty)!; set => SetValue(RequiresConfirmationProperty, value); }

    public override void OnApplyTemplate()
    {
        Clear();
        base.OnApplyTemplate();
        _password = GetTemplateChild("PART_Password") as PasswordBox;
        _confirmation = GetTemplateChild("PART_Confirmation") as PasswordBox;
    }

    internal void FocusPassword()
    {
        ApplyTemplate();
        _password?.Focus();
    }

    internal bool TryReadPassword(out string? value)
    {
        value = null;
        if (_password?.Password is not { Length: > 0 } password || password.Length > MaximumLength)
        {
            Error = "请输入有效的打开密码。";
            _password?.Focus();
            return false;
        }
        if (RequiresConfirmation && !string.Equals(password, _confirmation?.Password, StringComparison.Ordinal))
        {
            Error = "两次输入的密码不一致。";
            _confirmation?.Focus();
            return false;
        }
        value = password;
        return true;
    }

    internal void Clear()
    {
        if (_password is not null) _password.Password = "";
        if (_confirmation is not null) _confirmation.Password = "";
    }
}
