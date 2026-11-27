using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Notes;

[TemplatePart(Name = "PART_EditorSurface", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_NoteScroll", Type = typeof(ScrollViewer))]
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

    static NotesWorkspace() => DefaultStyleKeyProperty.OverrideMetadata(typeof(NotesWorkspace),
        new FrameworkPropertyMetadata(typeof(NotesWorkspace)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(WorkspaceState))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(NavigationRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SearchRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CardState))]
    public NotesWorkspace()
    {
        _state = new WorkspaceState(this);
        Loaded += OnLoaded;
    }

    public static readonly DependencyProperty StoragePathProperty = DependencyProperty.Register(nameof(StoragePath), typeof(string),
        typeof(NotesWorkspace), new PropertyMetadata(null, OnStoragePathChanged));

    public string? StoragePath
    {
        get => (string?)GetValue(StoragePathProperty);
        set => SetValue(StoragePathProperty, value);
    }

    public object TemplateState => _state;

    public override void OnApplyTemplate()
    {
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
        bool committed = Dispatcher.CheckAccess() ? _state.CommitPending() :
            await Dispatcher.InvokeAsync(_state.CommitPending).Task.ConfigureAwait(false);
        if (!committed) throw new InvalidDataException(_state.Status);
        if (_state.Session is { Path: not null } session)
            await session.SaveAsync(cancellationToken).ConfigureAwait(false);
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
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.Text.Json.JsonException)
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
            await Task.Delay(350, token);
            await session.SaveAsync(token);
            if (!token.IsCancellationRequested && !_disposed && ReferenceEquals(_state.Session, session))
                _state.Status = session.HasPendingChanges ? "有未保存的修改" : "已保存到此设备";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (!token.IsCancellationRequested && !_disposed && ReferenceEquals(_state.Session, session))
                _state.Status = error.Message;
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
        DisconnectInk();
        if (_scroll is not null) _scroll.PreviewMouseWheel -= ZoomWheel;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _state.Dispose();
    }
}
