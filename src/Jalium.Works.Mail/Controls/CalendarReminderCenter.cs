using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.UI.Threading;
using System.Windows.Input;

namespace Jalium.Works.Mail;

/// <summary>Shows pending reminders from a local calendar whenever the host keeps the control loaded.</summary>
[TemplatePart(Name = "PART_ReminderSurface", Type = typeof(FrameworkElement))]
public sealed class CalendarReminderCenter : Control, IDisposable
{
    public static readonly DependencyProperty StoragePathProperty = DependencyProperty.Register(nameof(StoragePath), typeof(string),
        typeof(CalendarReminderCenter), new PropertyMetadata(null, OnStorageChanged));
    public static readonly DependencyProperty OpenCommandProperty = DependencyProperty.Register(nameof(OpenCommand), typeof(ICommand),
        typeof(CalendarReminderCenter), new PropertyMetadata(null));

    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly DispatcherTimer _clock;
    private readonly ReminderView _view;
    private CalendarWorkspaceSession? _session;
    private long _pathVersion;
    private bool _disposed;

    static CalendarReminderCenter() => DefaultStyleKeyProperty.OverrideMetadata(typeof(CalendarReminderCenter),
        new FrameworkPropertyMetadata(typeof(CalendarReminderCenter)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ReminderView))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ReminderRow))]
    public CalendarReminderCenter()
    {
        _view = new(this);
        _clock = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(20) };
        _clock.Tick += Tick;
        Loaded += Start;
        Unloaded += Stop;
    }

    public string? StoragePath { get => (string?)GetValue(StoragePathProperty); set => SetValue(StoragePathProperty, value); }
    public ICommand? OpenCommand { get => (ICommand?)GetValue(OpenCommandProperty); set => SetValue(OpenCommandProperty, value); }
    public object TemplateState => _view;
    public event EventHandler<CalendarOccurrenceKey>? OpenRequested;

    public override void OnApplyTemplate()
    {
        _view.IsOpen = false;
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_ReminderSurface") is FrameworkElement root) root.DataContext = _view;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (!_view.IsOpen || e.Key != Key.Escape) return;
        _view.IsOpen = false;
        e.Handled = true;
    }

    protected override HitTestResult? HitTestCore(Point point)
    {
        var hit = base.HitTestCore(point);
        return hit?.VisualHit == this ? null : hit;
    }

    private void Open(CalendarOccurrenceKey key)
    {
        if (OpenCommand is { } command && command.CanExecute(key)) command.Execute(key);
        OpenRequested?.Invoke(this, key);
    }

    private static void OnStorageChanged(DependencyObject owner, DependencyPropertyChangedEventArgs e)
    {
        var center = (CalendarReminderCenter)owner;
        center._pathVersion++;
        center._session = null;
        center._view.SetItems([]);
        if (center.IsLoaded) _ = center.RefreshAsync();
    }

    private void Start(object? sender, RoutedEventArgs e) { _clock.Start(); _ = RefreshAsync(); }
    private void Stop(object? sender, RoutedEventArgs e) { _clock.Stop(); _view.IsOpen = false; }
    private void Tick(object? sender, EventArgs e) => _ = RefreshAsync();

    private async Task RefreshAsync(CalendarOccurrenceKey? dismiss = null)
    {
        if (_disposed || StoragePath is not { Length: > 0 } directory) return;
        long pathVersion = _pathVersion;
        var token = _lifetime.Token;
        bool entered = false;
        try
        {
            if (dismiss.HasValue) { await _gate.WaitAsync(token); entered = true; }
            else if (!(entered = _gate.Wait(0))) return;
            if (pathVersion != _pathVersion || _disposed) return;
            if (!File.Exists(Path.Combine(directory, "calendar.json"))) { _view.SetItems([]); return; }
            var session = _session ?? await CalendarSdk.OpenAsync(directory, token);
            if (pathVersion != _pathVersion || _disposed) return;
            _session = session;
            if (dismiss is { } key) await session.DismissReminderAsync(key, token);
            var now = DateTimeOffset.UtcNow;
            var result = await session.RefreshReminderInboxAsync(now.AddHours(-24), now, TimeZoneInfo.Local.Id, token);
            if (pathVersion != _pathVersion || _disposed) return;
            _view.SetItems(result);
            _view.Status = "";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        { if (!_disposed && pathVersion == _pathVersion) _view.Status = error.Message; }
        finally
        {
            if (entered)
            {
                _gate.Release();
                if (!_disposed && IsLoaded && pathVersion != _pathVersion) _ = RefreshAsync();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _clock.Stop();
        _clock.Tick -= Tick;
        Loaded -= Start;
        Unloaded -= Stop;
        _view.IsOpen = false;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private sealed class ReminderView : Bindable
    {
        private readonly CalendarReminderCenter _owner;
        private bool _open;
        private string _status = "";
        private ReminderRow[] _items = [];

        internal ReminderView(CalendarReminderCenter owner)
        {
            _owner = owner;
            Toggle = new(() => { IsOpen = !IsOpen; if (IsOpen) _ = _owner.RefreshAsync(); });
            Close = new(() => IsOpen = false);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand Close { get; }
        public bool IsOpen { get => _open; set { if (Set(ref _open, value)) Notify(nameof(PanelVisibility)); } }
        public Visibility PanelVisibility => UiState.Visible(IsOpen);
        public string Status { get => _status; set { if (Set(ref _status, value)) Notify(nameof(StatusVisibility)); } }
        public Visibility StatusVisibility => UiState.Visible(_status.Length != 0);
        public Visibility EmptyVisibility => UiState.Visible(_items.Length == 0);
        public Visibility CountVisibility => UiState.Visible(_items.Length != 0);
        public string CountLabel => _items.Length > 99 ? "99+" : _items.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
        public IReadOnlyList<ReminderRow> Items => _items;

        internal void SetItems(IEnumerable<CalendarReminder> reminders)
        {
            var values = reminders.ToArray();
            if (_items.Select(item => item.Reminder).SequenceEqual(values)) return;
            _items = values.Select(value => new ReminderRow(value,
                new(() => { IsOpen = false; _owner.Open(value.Occurrence.Key); }),
                new(() => _ = _owner.RefreshAsync(value.Occurrence.Key)))).ToArray();
            Notify(nameof(Items)); Notify(nameof(EmptyVisibility)); Notify(nameof(CountVisibility)); Notify(nameof(CountLabel));
        }
    }

    private sealed record ReminderRow(CalendarReminder Reminder, WorksCommand Open, WorksCommand Dismiss)
    {
        public string Title => Reminder.Occurrence.Title;
        public string Time => Reminder.Occurrence.Timing.IsAllDay ? $"{Reminder.Occurrence.DisplayStart:MM-dd} · 全天" :
            $"{Reminder.Occurrence.DisplayStart:MM-dd HH:mm}";
        public string AccessibleName => $"查看日程 {Title}";
        public string DismissName => $"清除提醒 {Title}";
    }
}
