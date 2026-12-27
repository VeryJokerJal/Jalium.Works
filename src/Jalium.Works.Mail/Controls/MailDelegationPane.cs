using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;

namespace Jalium.Works.Mail;

/// <summary>Lookless, session-only shared Inbox and delegated calendar. Unloading releases the connection.</summary>
[TemplatePart(Name = "PART_DelegationSurface", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_DelegationToken", Type = typeof(PasswordBox))]
public sealed partial class MailDelegationPane : Control
{
    private static readonly DependencyPropertyKey StateKey = DependencyProperty.RegisterReadOnly(
        nameof(TemplateState), typeof(object), typeof(MailDelegationPane), new PropertyMetadata(null));
    public static readonly DependencyProperty TemplateStateProperty = StateKey.DependencyProperty;
    public object? TemplateState => GetValue(TemplateStateProperty);
    private readonly View _view;
    private FrameworkElement? _surface;
    private PasswordBox? _password;
    internal HttpClient? GraphClient { get; set; }

    static MailDelegationPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(MailDelegationPane),
        new FrameworkPropertyMetadata(typeof(MailDelegationPane)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(View))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(Row))]
    public MailDelegationPane()
    {
        _view = new(this);
        SetValue(StateKey, _view);
        PreviewKeyDown += HandleKey;
        SizeChanged += (_, args) => _view.ScopeColumns = args.NewSize.Width < 545 ? 2 : 4;
        IsVisibleChanged += (_, _) => { if (!IsVisible) Disconnect(); };
        Unloaded += (_, _) => Disconnect();
    }

    public event EventHandler? CloseRequested;

    public override void OnApplyTemplate()
    {
        _surface?.ClearValue(DataContextProperty);
        ClearPassword();
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_DelegationSurface") as FrameworkElement;
        _password = GetTemplateChild("PART_DelegationToken") as PasswordBox;
        if (_surface is not null) _surface.DataContext = TemplateState;
    }

    /// <summary>Stops pending reads and drops all session data. A submitted write may still reach the service.</summary>
    public void Disconnect()
    {
        ClearPassword();
        _view.Reset();
    }

    private void ClearPassword()
    {
        if (_password is not null) _password.Password = "";
    }

    private void Close()
    {
        Disconnect();
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private void HandleKey(object sender, KeyEventArgs args)
    {
        if (args.Handled || InputMethod.IsComposing) return;
        WorksCommand? command = args.Key switch
        {
            Key.Escape => _view.Busy ? _view.Stop : _view.Back,
            Key.Enter when args.IsControlDown && !_view.Connected => _view.Connect,
            Key.Enter when args.IsControlDown && _view.Editing => _view.Review,
            Key.F5 => _view.Reload,
            _ => null
        };
        if (command is null || !command.CanExecute(null)) return;
        command.Execute(null);
        args.Handled = true;
    }

    internal void FocusPart(string name = "Actor") => _ = Dispatcher.BeginInvoke(() =>
    {
        if (!IsVisible) return;
        ApplyTemplate();
        if (GetTemplateChild("PART_" + name) is not Control { IsVisible: true, IsEnabled: true } field) return;
        field.Focus();
        field.BringIntoView();
    });
}

public sealed partial class MailWorkspace
{
    private MailDelegationPane? _delegation;

    private void AttachDelegation()
    {
        _delegation = GetTemplateChild("PART_Delegation") as MailDelegationPane;
        if (_delegation is not null) _delegation.CloseRequested += OnDelegationClosed;
    }

    private void DetachDelegation()
    {
        if (_delegation is null) return;
        _delegation.CloseRequested -= OnDelegationClosed;
        _delegation.Disconnect();
        _delegation = null;
    }

    private void OnDelegationClosed(object? sender, EventArgs e)
    {
        _view.ShowDelegation(false);
        FocusMailPart("OpenDelegation");
    }

    private sealed partial class MailView
    {
        public WorksCommand OpenDelegation { get; }
        internal bool Delegating { get; private set; }
        public Visibility DelegationVisibility => UiState.Visible(Delegating);

        internal void ShowDelegation(bool visible)
        {
            Delegating = visible;
            Changed(nameof(MailPageVisibility), nameof(DelegationVisibility));
        }

        private async Task OpenDelegationAsync()
        {
            await FlushAsync(Token);
            if (_owner._delegation is not { } pane || Migration.IsOpen || Rules.IsOpen) return;
            ShowDelegation(true);
            pane.FocusPart();
        }
    }
}
