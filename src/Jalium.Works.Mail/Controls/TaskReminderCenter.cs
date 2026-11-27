using System.Diagnostics.CodeAnalysis;
using System.Windows.Input;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.UI.Threading;

namespace Jalium.Works.Mail;

/// <summary>Shows durable reminders while a host keeps this lookless control loaded.</summary>
[TemplatePart(Name = "PART_ReminderSurface", Type = typeof(FrameworkElement))]
public sealed class TaskReminderCenter : Control, IDisposable
{
    public static readonly DependencyProperty StoragePathProperty = DependencyProperty.Register(nameof(StoragePath), typeof(string),
        typeof(TaskReminderCenter), new PropertyMetadata(null, OnStorageChanged));
    public static readonly DependencyProperty OpenTaskCommandProperty = DependencyProperty.Register(nameof(OpenTaskCommand), typeof(ICommand),
        typeof(TaskReminderCenter), new PropertyMetadata(null));
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherTimer _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly View _view;
    private FrameworkElement? _surface;
    private long _pathVersion;
    private bool _disposed;

    static TaskReminderCenter() => DefaultStyleKeyProperty.OverrideMetadata(typeof(TaskReminderCenter), new FrameworkPropertyMetadata(typeof(TaskReminderCenter)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(View))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(Row))]
    public TaskReminderCenter()
    {
        _view = new(this);
        _clock = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(20) };
        _clock.Tick += Tick;
        Loaded += Start;
        Unloaded += Stop;
    }

    public string? StoragePath { get => (string?)GetValue(StoragePathProperty); set => SetValue(StoragePathProperty, value); }
    public ICommand? OpenTaskCommand { get => (ICommand?)GetValue(OpenTaskCommandProperty); set => SetValue(OpenTaskCommandProperty, value); }
    public object TemplateState => _view;
    public event EventHandler<TaskOccurrenceKey>? TaskRequested;

    public override void OnApplyTemplate()
    {
        _surface?.ClearValue(DataContextProperty);
        _view.IsOpen = false;
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_ReminderSurface") as FrameworkElement;
        if (_surface is not null && !_disposed) _surface.DataContext = _view;
    }

    protected override HitTestResult? HitTestCore(Point point)
    {
        var hit = base.HitTestCore(point);
        return hit?.VisualHit == this ? null : hit;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (!_view.IsOpen || e.Key != Key.Escape) return;
        _view.IsOpen = false;
        e.Handled = true;
    }

    private void Open(TaskOccurrenceKey key)
    {
        if (OpenTaskCommand is { } command && command.CanExecute(key)) command.Execute(key);
        TaskRequested?.Invoke(this, key);
    }

    private static void OnStorageChanged(DependencyObject owner, DependencyPropertyChangedEventArgs e)
    {
        var center = (TaskReminderCenter)owner;
        center._pathVersion++;
        center._view.Show([]);
        if (center.IsLoaded && !center._disposed) _ = center.RefreshAsync();
    }

    private void Start(object? sender, RoutedEventArgs e) { _clock.Start(); _ = RefreshAsync(); }
    private void Stop(object? sender, RoutedEventArgs e) { _clock.Stop(); _view.IsOpen = false; }
    private void Tick(object? sender, EventArgs e) => _ = RefreshAsync();

    private async Task RefreshAsync(TaskOccurrenceKey? dismiss = null)
    {
        if (_disposed || StoragePath is not { Length: > 0 } directory) return;
        var version = _pathVersion;
        var token = _lifetime.Token;
        bool entered = false;
        try
        {
            if (dismiss.HasValue) { await _gate.WaitAsync(token); entered = true; }
            else if (!(entered = _gate.Wait(0))) return;
            if (version != _pathVersion || _disposed) return;
            if (!File.Exists(Path.Combine(directory, "tasks.json"))) { _view.Show([]); return; }
            var session = await TasksSdk.OpenAsync(directory, token);
            if (dismiss is { } key && version == _pathVersion) await session.DismissReminderAsync(key, token);
            var pending = await session.RefreshRemindersAsync(DateTimeOffset.UtcNow, token);
            if (version != _pathVersion || _disposed) return;
            _view.Show(pending);
            _view.Status = "";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException)
        { if (version == _pathVersion && !_disposed) _view.Status = "暂时无法读取待办提醒。"; }
        finally
        {
            if (entered)
            {
                _gate.Release();
                if (!_disposed && IsLoaded && version != _pathVersion) _ = RefreshAsync();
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
        _surface?.ClearValue(DataContextProperty);
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private sealed class View : Bindable
    {
        private readonly TaskReminderCenter _owner;
        private bool _open;
        private string _status = "";
        private int _count;

        internal View(TaskReminderCenter owner)
        {
            _owner = owner;
            Toggle = new(() => { IsOpen = !IsOpen; if (IsOpen) _ = owner.RefreshAsync(); });
            Close = new(() => IsOpen = false);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand Close { get; }
        public bool IsOpen { get => _open; set { if (Set(ref _open, value)) Notify(nameof(Panel)); } }
        public string Status { get => _status; set { if (Set(ref _status, value)) Notify(nameof(HasStatus)); } }
        public Visibility HasStatus => UiState.Visible(_status.Length > 0);
        public Visibility Panel => UiState.Visible(_open);
        public Visibility Empty => UiState.Visible(_count == 0);
        public Visibility HasCount => UiState.Visible(_count > 0);
        public string Count => _count > 99 ? "99+" : _count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        public Row[] Rows { get; private set; } = [];

        internal void Show(IReadOnlyList<TaskReminder> items)
        {
            if (_count == items.Count && Rows.Select(row => row.Value).SequenceEqual(items.Take(80))) return;
            _count = items.Count;
            Rows = [.. items.Take(80).Select(value => new Row(value,
                new(() => { IsOpen = false; _owner.Open(value.Occurrence); }), new(() => _ = _owner.RefreshAsync(value.Occurrence))))];
            Notify(nameof(Rows)); Notify(nameof(Empty)); Notify(nameof(HasCount)); Notify(nameof(Count));
        }
    }

    private sealed record Row(TaskReminder Value, WorksCommand Open, WorksCommand Dismiss)
    {
        public string Title => Value.Title;
        public string Detail => $"{Value.Due.Local:MM-dd HH:mm} {Value.Due.Zone}";
        public string OpenName => $"查看待办 {Title}";
        public string DismissName => $"清除待办提醒 {Title}";
    }
}
