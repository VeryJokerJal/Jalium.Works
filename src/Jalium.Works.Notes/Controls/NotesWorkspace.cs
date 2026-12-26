using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Notes;

[TemplatePart(Name = "PART_EditorSurface", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_SectionPassword", Type = typeof(PasswordBox))]
[TemplatePart(Name = "PART_PasswordAgain", Type = typeof(PasswordBox))]
[TemplatePart(Name = "PART_NoteScroll", Type = typeof(ScrollViewer))]
[TemplatePart(Name = "PART_CardLayer", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_InkViewport", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_InkCanvas", Type = typeof(InkCanvas))]
[TemplatePart(Name = "PART_LassoPreview", Type = typeof(NotesLassoPreview))]
public sealed partial class NotesWorkspace : Control, IDisposable
{
    private readonly WorkspaceState _state;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _saveDelay;
    private CancellationTokenSource? _load;
    private ScrollViewer? _scroll;
    private bool _disposed;
    private bool _seenLoaded;
    private string? _activePath;
    private Size _lastViewport;

    static NotesWorkspace() => DefaultStyleKeyProperty.OverrideMetadata(typeof(NotesWorkspace),
        new FrameworkPropertyMetadata(typeof(NotesWorkspace)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(WorkspaceState))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(NavigationRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SearchRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CardState))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(LibraryRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SyncRow))]
    public NotesWorkspace()
    {
        _state = new WorkspaceState(this);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public static readonly DependencyProperty StoragePathProperty = DependencyProperty.Register(nameof(StoragePath), typeof(string),
        typeof(NotesWorkspace), new PropertyMetadata(null, OnStoragePathChanged));

    public string? StoragePath
    {
        get => (string?)GetValue(StoragePathProperty);
        set => SetValue(StoragePathProperty, value);
    }

    public object TemplateState => _state;
    public NotesSnapshot? Snapshot => _state.Session?.Snapshot;
    public Guid? CurrentPageId => _state.InkPage;
    public Guid? CurrentSectionId => _state.CurrentSection?.Id;
    public bool IsChangingSection => _state.Working;

    protected override Size MeasureOverride(Size availableSize)
    {
        _state.Fit(availableSize.Width);
        if (_lastViewport != availableSize)
        {
            _lastViewport = availableSize;
            // An unchanged canvas can move under a new ancestor clip after the rail collapses.
            // Refresh the display lists in place so focused editors and their selections survive.
            if (GetTemplateChild("PART_EditorSurface") is FrameworkElement surface) RefreshViewport(surface);
        }
        return base.MeasureOverride(availableSize);

        static void RefreshViewport(DependencyObject node)
        {
            if (node is UIElement element)
            {
                if (element.Visibility != Visibility.Visible) return;
                element.InvalidateVisual();
                if (element is NotesCard) element.InvalidateMeasure();
                if (element is InkCanvas) return;
            }
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                if (VisualTreeHelper.GetChild(node, i) is { } child) RefreshViewport(child);
        }
    }

    public override void OnApplyTemplate()
    {
        ClearCredentials();
        DisconnectInk();
        if (_scroll is not null) _scroll.PreviewMouseWheel -= ZoomWheel;
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_EditorSurface") is FrameworkElement root) root.DataContext = _state;
        _scroll = GetTemplateChild("PART_NoteScroll") as ScrollViewer;
        if (_scroll is not null) _scroll.PreviewMouseWheel += ZoomWheel;
        ConnectInk();
    }

    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return;
        bool PrepareSave()
        {
            if (_state.HasPendingRecording)
            {
                _state.StopAudio();
                throw new InvalidOperationException("请先插入或放弃尚未保存的录音与时间标记。");
            }
            return _state.CommitPending();
        }
        bool committed = Dispatcher.CheckAccess() ? PrepareSave() :
            await Dispatcher.InvokeAsync(PrepareSave).Task.ConfigureAwait(false);
        if (!committed) throw new InvalidDataException(_state.Status);
        if (_state.Session is not { Path: not null } session) return;
        try { await session.SaveAsync(cancellationToken).ConfigureAwait(false); }
        catch (NotesConflictException error)
        {
            void NotifyConflict()
            {
                if (_disposed || _state.Session != session) return;
                _state.NeedsReview = true;
                _state.Status = error.Message;
            }
            if (Dispatcher.CheckAccess()) NotifyConflict();
            else await Dispatcher.InvokeAsync(NotifyConflict).Task.ConfigureAwait(false);
            throw;
        }
    }

    private static void OnStoragePathChanged(DependencyObject owner, DependencyPropertyChangedEventArgs e)
    {
        var workspace = (NotesWorkspace)owner;
        if (workspace._seenLoaded) _ = workspace.LoadAsync();
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        if (_seenLoaded) return;
        _seenLoaded = true;
        _ = LoadAsync();
    }

    private void OnUnloaded(object? sender, RoutedEventArgs e)
    {
        ClearCredentials();
        _state.StopAudio();
        if (!_disposed && !_state.Working && !_state.HasPendingRecording) _state.Dismiss();
    }

    private async Task LoadAsync()
    {
        if (_disposed || _state.Session is not null && StoragePath == _activePath) return;
        _load?.Cancel();
        var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _load = request;
        CancellationToken token = request.Token;
        string? path = StoragePath;
        _state.Status = "正在读取笔记…";
        try
        {
            await FlushAsync(token);
            var session = string.IsNullOrWhiteSpace(path) ? NotesSdk.Create() : await NotesSdk.OpenOrCreateAsync(path, token);
            if (!token.IsCancellationRequested && !_disposed)
            {
                _activePath = path;
                _state.Attach(session);
                if (session.Path is not null && session.HasPendingChanges) QueueSave();
            }
            else session.Dispose();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or System.Text.Json.JsonException)
        {
            if (!token.IsCancellationRequested && !_disposed) _state.Status = error.Message;
        }
        finally
        {
            if (ReferenceEquals(_load, request)) _load = null;
            request.Dispose();
        }
    }

    private void QueueSave()
    {
        if (_state.Session is not { Path: not null } session || _disposed) return;
        if (_state.NeedsReview)
        {
            _state.Status = "本机有未保存的修改，请核对文件版本";
            return;
        }
        _saveDelay?.Cancel();
        var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _saveDelay = request;
        _state.Status = "正在保存…";
        _ = SaveWhenQuietAsync(session, request);
    }

    private async Task SaveWhenQuietAsync(NotesSession session, CancellationTokenSource request)
    {
        var token = request.Token;
        try
        {
            await Task.Delay(550, token);
            while (true)
            {
                bool composing = false;
                bool Prepare()
                {
                    if (token.IsCancellationRequested || _disposed || !ReferenceEquals(_state.Session, session) || _state.NeedsReview)
                        return false;
                    if (InputMethod.IsComposing) { composing = true; return false; }
                    return _state.CommitForSave();
                }
                bool ready = Dispatcher.CheckAccess() ? Prepare() : await Dispatcher.InvokeAsync(Prepare).Task;
                if (ready) break;
                if (!composing) return;
                await Task.Delay(125, token);
            }
            await session.SaveAsync(token);
            if (!token.IsCancellationRequested && !_disposed && ReferenceEquals(_state.Session, session))
                _state.Status = _state.HasPage && string.IsNullOrWhiteSpace(_state.PageTitle) ? "请输入页面标题" :
                    session.HasPendingChanges ? "有未保存的修改" : "已保存到此设备";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            if (!token.IsCancellationRequested && !_disposed && ReferenceEquals(_state.Session, session))
            {
                if (error is NotesConflictException) _state.NeedsReview = true;
                _state.Status = error.Message;
            }
        }
        finally
        {
            if (ReferenceEquals(_saveDelay, request)) _saveDelay = null;
            request.Dispose();
        }
    }

    private void ZoomWheel(object? sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
        _state.ChangeZoom(e.Delta > 0 ? 1 : -1);
        e.Handled = true;
    }

    private void Reveal(NotesBounds bounds)
    {
        if (_scroll is not { } scroll) return;
        scroll.ScrollToHorizontalOffset(Math.Max(0, bounds.X * _state.Zoom - 28));
        scroll.ScrollToVerticalOffset(Math.Max(0, bounds.Y * _state.Zoom - 28));
    }

    private void ResetViewport()
    {
        _scroll?.ScrollToHorizontalOffset(0);
        _scroll?.ScrollToVerticalOffset(0);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        ClearCredentials();
        DisconnectInk();
        if (_scroll is not null) _scroll.PreviewMouseWheel -= ZoomWheel;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _state.Dispose();
    }
}
