using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;

namespace Jalium.Works.Mail;

/// <summary>Replaceable planner surface hosted by the calendar. All appearance and item layouts live in the theme.</summary>
[TemplatePart(Name = "PART_PlannerSurface", Type = typeof(FrameworkElement))]
public sealed class CalendarMeetingPlanner : Control
{
    private FrameworkElement? _surface;
    private static readonly DependencyPropertyKey TemplateStateKey = DependencyProperty.RegisterReadOnly(
        nameof(TemplateState), typeof(object), typeof(CalendarMeetingPlanner), new PropertyMetadata(null));
    public static readonly DependencyProperty TemplateStateProperty = TemplateStateKey.DependencyProperty;
    public object? TemplateState => GetValue(TemplateStateProperty);

    static CalendarMeetingPlanner() => DefaultStyleKeyProperty.OverrideMetadata(typeof(CalendarMeetingPlanner),
        new FrameworkPropertyMetadata(typeof(CalendarMeetingPlanner)));

    public override void OnApplyTemplate()
    {
        _surface?.ClearValue(DataContextProperty);
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_PlannerSurface") as FrameworkElement;
        if (_surface is not null) _surface.DataContext = TemplateState;
    }

    internal void Connect(object? state)
    {
        SetValue(TemplateStateKey, state);
        if (_surface is not null) _surface.DataContext = state;
    }

    internal void FocusField(string partName)
    {
        ApplyTemplate();
        if (GetTemplateChild("PART_" + partName) is Control { IsVisible: true, IsEnabled: true } field)
        {
            field.Focus();
            field.BringIntoView();
        }
    }
}

public sealed partial class CalendarWorkspace
{
    private CalendarMeetingPlanner? _planner;

    private void ConnectPlanner()
    {
        _planner = GetTemplateChild("PART_MeetingPlanner") as CalendarMeetingPlanner;
        _planner?.Connect(_view.Planner);
        SizeChanged += ResizeCalendar;
        PreviewKeyDown += CalendarKeys;
        _view.Resize(ActualWidth);
    }

    private void DisconnectPlanner()
    {
        if (_onlineToken is not null) _onlineToken.Password = "";
        _onlineToken = null;
        SizeChanged -= ResizeCalendar;
        PreviewKeyDown -= CalendarKeys;
        _planner?.Connect(null);
        _planner = null;
    }

    private void ResizeCalendar(object sender, SizeChangedEventArgs e) => _view.Resize(e.NewSize.Width);

    private void CalendarKeys(object sender, KeyEventArgs e)
    {
        if (e.Handled || InputMethod.IsComposing || e.OriginalSource is ComboBox { IsDropDownOpen: true }) return;
        var planner = _view.Planner;
        WorksCommand? command = e.Key switch
        {
            Key.Escape when _view.OnlineRunning => _view.OnlineStop,
            Key.Escape when _view.OnlineOpen => _view.OnlineBack,
            Key.Escape when _view.HasConfirmation => _view.KeepMeeting,
            Key.Escape when planner.IsOpen => planner.Back,
            Key.Enter when planner.IsOpen && e.IsControlDown => planner.ProfileOpen ? planner.SaveProfile : planner.Search,
            Key.Escape when _view.CompactDetails => _view.ReturnToAgenda,
            _ => null
        };
        if (command is null || !command.CanExecute(null)) return;
        command.Execute(null);
        e.Handled = true;
    }

    private void FocusCalendar(string name) => _ = Dispatcher.BeginInvoke(() =>
    {
        if (_disposed) return;
        if (_view.Planner.IsOpen) _planner?.FocusField(name);
        else if (GetTemplateChild("PART_" + name) is Control { IsVisible: true, IsEnabled: true } field)
        {
            field.Focus();
            field.BringIntoView();
        }
    });
}
