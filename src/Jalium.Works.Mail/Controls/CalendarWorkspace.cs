using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Media;

namespace Jalium.Works.Mail;

public static partial class CalendarSdk
{
    public static ResourceDictionary CreateTheme() => WorksTheme.Load(typeof(CalendarWorkspace), ThemeUri);
}

/// <summary>A lookless local calendar. Set StoragePath to the mailbox directory before loading.</summary>
[TemplatePart(Name = "PART_EditorSurface", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_MeetingPlanner", Type = typeof(CalendarMeetingPlanner))]
[TemplatePart(Name = "PART_OnlineToken", Type = typeof(PasswordBox))]
public sealed partial class CalendarWorkspace : Control, IDisposable
{
    public static readonly DependencyProperty StoragePathProperty = DependencyProperty.Register(nameof(StoragePath), typeof(string),
        typeof(CalendarWorkspace), new PropertyMetadata(null));
    public static readonly DependencyProperty ViewerTimeZoneProperty = DependencyProperty.Register(nameof(ViewerTimeZone), typeof(string),
        typeof(CalendarWorkspace), new PropertyMetadata(TimeZoneInfo.Local.Id, OnZoneChanged));
    private static readonly DependencyPropertyKey TemplateStateKey = DependencyProperty.RegisterReadOnly(nameof(TemplateState), typeof(object),
        typeof(CalendarWorkspace), new PropertyMetadata(null));
    public static readonly DependencyProperty TemplateStateProperty = TemplateStateKey.DependencyProperty;
    private readonly View _view;
    private readonly CancellationTokenSource _lifetime = new();
    private FrameworkElement? _surface;
    private Task<CalendarWorkspaceSession>? _opening;
    private bool _disposed;

    static CalendarWorkspace() => DefaultStyleKeyProperty.OverrideMetadata(typeof(CalendarWorkspace), new FrameworkPropertyMetadata(typeof(CalendarWorkspace)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(View))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CalendarDayRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CalendarEventRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CalendarOverlayRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CalendarModeRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PlannerState))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ParticipantChoice))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PlannerDay))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PlannerCandidate))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PlannerTrack))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PlannerBlock))]
    public CalendarWorkspace()
    {
        _view = new(this);
        SetValue(TemplateStateKey, _view);
        Loaded += Load;
    }

    public string? StoragePath { get => GetValue(StoragePathProperty) as string; set => SetValue(StoragePathProperty, value); }
    public string ViewerTimeZone { get => (string)GetValue(ViewerTimeZoneProperty)!; set => SetValue(ViewerTimeZoneProperty, value); }
    public object? TemplateState => GetValue(TemplateStateProperty);

    public override void OnApplyTemplate()
    {
        if (_surface is not null) _surface.ClearValue(DataContextProperty);
        DisconnectPlanner();
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_EditorSurface") as FrameworkElement;
        if (_surface is not null) _surface.DataContext = TemplateState;
        _onlineToken = GetTemplateChild("PART_OnlineToken") as PasswordBox;
        ConnectPlanner();
    }

    public async Task ImportFileAsync(string path, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var session = await ConnectAsync(linked.Token);
        await using var file = new FileStream(Path.GetFullPath(path), FileMode.Open, FileAccess.Read, FileShare.Read, 32768, true);
        var result = await session.ImportIcsAsync(file, CalendarSdk.LocalCalendarId, ViewerTimeZone, linked.Token);
        await _view.ShowImportAsync(result, linked.Token);
    }

    public async Task<bool> OpenOccurrenceAsync(CalendarOccurrenceKey key, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var session = await ConnectAsync(linked.Token);
        var current = await session.GetEventAsync(key, ViewerTimeZone, linked.Token);
        if (current is not null && _view.Planner.IsOpen && !_view.Planner.TryRevealCalendar()) return false;
        if (current is null) return false;
        if (_view.OnlineRunning) return false;
        if (_view.OnlineOpen) _view.CloseOnline();
        await _view.RevealAsync(current.Occurrence);
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Loaded -= Load;
        DisconnectPlanner();
        OnlineMeetingProvider = null;
        _view.CloseOnline();
        _lifetime.Cancel();
        if (_surface is not null) _surface.ClearValue(DataContextProperty);
        _lifetime.Dispose();
    }

    private async Task<CalendarWorkspaceSession> ConnectAsync(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(StoragePath)) throw new InvalidOperationException("尚未配置本地日历目录。");
        return await (_opening ??= CalendarSdk.OpenAsync(StoragePath, _lifetime.Token)).WaitAsync(token);
    }

    private void Load(object? sender, RoutedEventArgs e) => _ = _view.ExecuteAsync(_view.RefreshAsync);

    private static void OnZoneChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        var workspace = (CalendarWorkspace)element;
        if (workspace._opening is not null && !workspace._disposed) _ = workspace._view.ExecuteAsync(workspace._view.RefreshAsync);
    }

    private async Task PickImportAsync()
    {
        if (Window.GetWindow(this) is not { } window) return;
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "导入本地日历", Filter = "iCalendar 日历|*.ics" };
        if (dialog.ShowDialog(window) == true) await ImportFileAsync(dialog.FileName, _lifetime.Token);
    }

    private sealed partial class View : Bindable
    {
        private static readonly (CalendarViewMode Mode, string Text)[] ModeOptions =
            [(CalendarViewMode.Day, "日"), (CalendarViewMode.Week, "周"), (CalendarViewMode.Month, "月"), (CalendarViewMode.Agenda, "议程")];
        private readonly CalendarWorkspace _owner;
        private readonly HashSet<Guid> _excluded = [];
        private DateOnly _anchor = DateOnly.FromDateTime(DateTime.Today);
        private CalendarViewMode _mode = CalendarViewMode.Week;
        private bool _busy, _composing, _allDay;
        private string _zone = "", _status = "", _title = "", _eventDate = "", _start = "09:00", _duration = "60", _reminder = "";
        private int _recurrence;
        private CalendarOccurrence? _selected;
        private CalendarDayRow[] _days = [];
        private CalendarOverlayRow[] _calendars = [];
        private CalendarModeRow[] _modes = [];
        private HashSet<Guid> _localSeries = [];
        private long _refreshGeneration;

        internal View(CalendarWorkspace owner)
        {
            _owner = owner;
            Planner = new PlannerState(owner, LeavePlannerAsync);
            Planner.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(Planner.CalendarVisibility)) Notify(nameof(CalendarPageVisibility));
            };
            OpenOnline = Command(() => ShowOnline(false));
            NextOnline = Command(() => ShowOnline(true));
            OnlineBack = Command(LeaveOnline);
            OnlineRemove = Command(RequestOnlineDeletion);
            OnlineSubmit = Command(SubmitOnlineAsync);
            OnlineCopy = Command(CopyOnlineLink);
            OnlineStop = new WorksCommand(() => _onlineCall?.Cancel());
            OpenPlanner = Command(() => OpenPlannerAsync(false));
            Reschedule = Command(() => OpenPlannerAsync(true));
            CancelMeeting = Command(() => RequestMeetingAction("cancel"));
            AcceptRoom = Command(() => RequestMeetingAction("accept"));
            DeclineRoom = Command(() => RequestMeetingAction("decline"));
            KeepMeeting = Command(() => RequestMeetingAction(""));
            ConfirmMeetingAction = Command(ChangeMeetingAsync);
            ReturnToAgenda = Command(() => { Select(null); _owner.FocusCalendar("OpenPlanner"); return Task.CompletedTask; });
            Previous = Command(() => MoveAsync(-1));
            Next = Command(() => MoveAsync(1));
            Today = Command(async () => { _anchor = CalendarClock.Day(CalendarClock.Convert(DateTimeOffset.UtcNow, CalendarClock.Zone(owner.ViewerTimeZone))); await RefreshAsync(); });
            Import = Command(owner.PickImportAsync);
            NewEvent = Command(() => { OpenComposer(); return Task.CompletedTask; });
            SaveEvent = Command(SaveAsync);
            CancelEvent = Command(() => { ShowComposer(false); return Task.CompletedTask; });
            EditEvent = Command(BeginEditingAsync);
            DeleteEvent = Command(DeleteAsync);
            SingleScope = new(() => ChangeScope(CalendarEditScope.Occurrence));
            FutureScope = new(() => ChangeScope(CalendarEditScope.Following));
            SeriesScope = new(() => ChangeScope(CalendarEditScope.Series));
            ApplyZone = Command(async () => { _ = CalendarClock.Zone(Zone.Trim()); owner.ViewerTimeZone = Zone.Trim(); await RefreshAsync(); });
        }

        public WorksCommand Previous { get; }
        public WorksCommand Next { get; }
        public WorksCommand Today { get; }
        public WorksCommand Import { get; }
        public WorksCommand NewEvent { get; }
        public WorksCommand SaveEvent { get; }
        public WorksCommand CancelEvent { get; }
        public WorksCommand ApplyZone { get; }
        public CalendarModeRow[] Modes => _modes;
        public CalendarOverlayRow[] Calendars => _calendars;
        public CalendarDayRow[] Days => _days;
        public string[] RecurrenceChoices { get; } = ["仅一次", "每天", "每周", "每月", "每年"];
        public string RangeLabel { get; private set; } = "";
        public string Zone { get => _zone; set => Set(ref _zone, value); }
        public string Status { get => _status; private set { if (Set(ref _status, value)) Notify(nameof(OnlineStatusVisibility)); } }
        public string Title { get => _title; set => Set(ref _title, value); }
        public string EventDate { get => _eventDate; set => Set(ref _eventDate, value); }
        public string Start { get => _start; set => Set(ref _start, value); }
        public string Duration { get => _duration; set => Set(ref _duration, value); }
        public string Reminder { get => _reminder; set => Set(ref _reminder, value); }
        public int Recurrence { get => _recurrence; set { if (value >= 0 && Set(ref _recurrence, value)) Notify(nameof(RecurrenceOptionsVisibility)); } }
        public bool AllDay { get => _allDay; set { if (Set(ref _allDay, value)) Changed(nameof(TimeFields), nameof(AllDayFields)); } }
        public Visibility TimeFields => UiState.Visible(!AllDay);
        public Visibility GridVisibility => UiState.Visible(!_compact && _mode is CalendarViewMode.Week or CalendarViewMode.Month);
        public Visibility AgendaVisibility => UiState.Visible(_compact || _mode is CalendarViewMode.Day or CalendarViewMode.Agenda);
        public Visibility ComposerVisibility => UiState.Visible(_composing);
        public Visibility DetailsVisibility => UiState.Visible(_selected is not null && !_composing);
        public Visibility HintVisibility => UiState.Visible(_selected is null && !_composing);
        public string SelectedTitle => _selected?.Title ?? "";
        public string SelectedTime => _selected is { } value ? value.Timing.IsAllDay ? $"{value.DisplayStart:yyyy-MM-dd}　全天" :
            $"{value.DisplayStart:yyyy-MM-dd HH:mm} – {value.DisplayEnd:HH:mm}" : "";
        public string SelectedLocation => _selected?.Location ?? "";
        public string SelectedNotes => _selected?.Notes ?? "";

        internal async Task RefreshAsync()
        {
            var token = _owner._lifetime.Token;
            long generation = ++_refreshGeneration;
            var session = await _owner.ConnectAsync(token);
            var snapshot = await session.SnapshotAsync(token);
            var range = CalendarViewRange.For(_mode, _anchor);
            var screen = _mode == CalendarViewMode.Month
                ? new CalendarViewRange(CalendarViewRange.For(CalendarViewMode.Week, range.Start).Start,
                    CalendarViewRange.For(CalendarViewMode.Week, range.Start).Start.AddDays(42)) : range;
            var selected = snapshot.Calendars.Where(value => !_excluded.Contains(value.Id)).Select(value => value.Id).ToArray();
            var displayed = await session.GetOccurrencesAsync(screen, _owner.ViewerTimeZone, selected, token);
            if (generation != _refreshGeneration || _owner._disposed) return;
            _series = snapshot.Events.ToDictionary(value => value.Id);
            RefreshOnline();
            _localSeries = snapshot.Events.Where(value => value.Organizer is null && !value.IsCancelled).Select(value => value.Id).ToHashSet();
            Zone = _owner.ViewerTimeZone;
            RangeLabel = _mode == CalendarViewMode.Day ? range.Start.ToString("yyyy 年 M 月 d 日", CultureInfo.InvariantCulture) :
                _mode == CalendarViewMode.Month ? range.Start.ToString("yyyy 年 M 月", CultureInfo.InvariantCulture) :
                $"{range.Start:yyyy-MM-dd} 至 {range.EndExclusive.AddDays(-1):MM-dd}";
            _modes = ModeOptions.Select(option => new CalendarModeRow(option.Text, _mode == option.Mode,
                Command(async () => { _mode = option.Mode; await RefreshAsync(); }))).ToArray();
            _calendars = snapshot.Calendars.Select(calendar => new CalendarOverlayRow(calendar.Name, UiState.Brush(calendar.Color),
                !_excluded.Contains(calendar.Id), Command(async () =>
                {
                    if (!_excluded.Add(calendar.Id)) _excluded.Remove(calendar.Id);
                    await RefreshAsync();
                }))).ToArray();
            var today = CalendarClock.Day(CalendarClock.Convert(DateTimeOffset.UtcNow, CalendarClock.Zone(_owner.ViewerTimeZone)));
            var colors = snapshot.Calendars.ToDictionary(cal => cal.Id, cal => UiState.Brush(cal.Color));
            var rows = new List<CalendarDayRow>();
            for (var date = screen.Start; date < screen.EndExclusive; date = date.AddDays(1))
            {
                DateTime first = date.ToDateTime(TimeOnly.MinValue), end = date.AddDays(1).ToDateTime(TimeOnly.MinValue);
                var events = displayed.Where(value => value.DisplayStart < end && (value.DisplayEnd > first || value.DisplayStart >= first))
                    .Select(value => new CalendarEventRow(EventLabel(value, _series.GetValueOrDefault(value.Key.SeriesId)), value.Timing.IsAllDay ? "全天" : value.DisplayStart.ToString("HH:mm", CultureInfo.InvariantCulture),
                        colors[value.CalendarId], Command(() => { Select(value); return Task.CompletedTask; }))).ToArray();
                if (_mode == CalendarViewMode.Agenda && events.Length == 0) continue;
                int shown = _compact ? events.Length : _mode == CalendarViewMode.Month ? 3 : _mode == CalendarViewMode.Week ? 10 : events.Length;
                rows.Add(new(date.ToString("dd", CultureInfo.InvariantCulture), date.ToString("M 月 d 日 · ddd", CultureInfo.GetCultureInfo("zh-CN")),
                    date == today, date.Month == range.Start.Month || _mode != CalendarViewMode.Month, events.Take(shown).ToArray(), events.Length > shown ? $"另有 {events.Length - shown} 项" : ""));
            }
            _days = rows.ToArray();
            if (_selected is { } prior) Select(displayed.FirstOrDefault(value => value.Key == prior.Key));
            Changed(nameof(RangeLabel), nameof(Modes), nameof(Calendars), nameof(Days), nameof(GridVisibility), nameof(AgendaVisibility));
            if (_mode == CalendarViewMode.Agenda && _days.Length == 0) Status = "这个区间没有事件。";
        }

        internal async Task ShowImportAsync(CalendarImportResult result, CancellationToken token)
        {
            var snapshot = await (await _owner.ConnectAsync(token)).SnapshotAsync(token);
            if (snapshot.Events.FirstOrDefault(value => result.SeriesIds.Contains(value.Id)) is { } first)
            {
                var timing = first.Segments[0].Schedule.Timing;
                _anchor = CalendarClock.Day(timing.IsAllDay ? timing.Start.Local :
                    CalendarClock.Convert(timing.Start.Instant, CalendarClock.Zone(_owner.ViewerTimeZone)));
            }
            Select(null);
            await RefreshAsync();
            if (result.SeriesIds.Length == 1 && _series.TryGetValue(result.SeriesIds[0], out var imported) && imported.Meeting is not null)
            {
                var current = await (await _owner.ConnectAsync(token)).GetEventAsync(new(imported.Id, imported.Segments[0].FromDate), _owner.ViewerTimeZone, token);
                if (current is not null) Select(current.Occurrence);
            }
            Status = $"已处理 {result.SeriesIds.Length} 个日程，忽略 {result.Ignored} 项。" +
                (result.Notices.IsEmpty ? "" : " " + string.Join(" ", result.Notices));
        }

        internal async Task ExecuteAsync(Func<Task> work)
        {
            if (_busy || _owner._disposed) return;
            _busy = true;
            try { Status = ""; await work(); }
            catch (OperationCanceledException) when (_owner._disposed) { }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or
                InvalidOperationException or KeyNotFoundException) { if (!_owner._disposed) Status = error.Message; }
            finally { _busy = false; }
        }

        private async Task MoveAsync(int direction)
        {
            _anchor = _mode switch { CalendarViewMode.Month => _anchor.AddMonths(direction), CalendarViewMode.Week => _anchor.AddDays(direction * 7),
                CalendarViewMode.Agenda => _anchor.AddDays(direction * 30), _ => _anchor.AddDays(direction) };
            await RefreshAsync();
        }

        private void Select(CalendarOccurrence? value)
        {
            _selected = value;
            _pending = "";
            UpdateMeetingDetails();
            Changed(nameof(SelectedTitle), nameof(SelectedTime), nameof(SelectedLocation), nameof(SelectedNotes), nameof(DetailsVisibility),
                nameof(HintVisibility), nameof(EditActionsVisibility), nameof(SelectedReminder), nameof(ReminderVisibility));
        }
        private void ShowComposer(bool open)
        {
            _composing = open;
            _pending = "";
            UpdateMeetingDetails();
            if (!open) _editing = null;
            Changed(nameof(ComposerVisibility), nameof(DetailsVisibility), nameof(HintVisibility), nameof(ComposerHeading), nameof(ScopeVisibility),
                nameof(RecurrenceVisibility), nameof(RecurrenceOptionsVisibility), nameof(CanEditDate), nameof(EditFieldsVisibility), nameof(DeleteFieldsVisibility));
        }
        private WorksCommand Command(Func<Task> work) => new(() => _ = ExecuteAsync(work));
        private void Changed(params string[] names) { foreach (var name in names) Notify(name); }
    }

    private sealed record CalendarModeRow(string Text, bool IsCurrent, WorksCommand Open);
    private sealed record CalendarOverlayRow(string Name, Brush Color, bool IsCurrent, WorksCommand Toggle);
    private sealed record CalendarEventRow(string Title, string Time, Brush Color, WorksCommand Open)
    {
        public string AccessibleName => $"{Time} {Title}";
    }
    private sealed record CalendarDayRow(string Number, string Label, bool Today, bool InMonth, CalendarEventRow[] Events, string More)
    {
        public double Opacity => InMonth ? 1 : .52;
        public Visibility TodayVisibility => UiState.Visible(Today);
    }
}
