using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk.UI;

[TemplatePart(Name = "PART_EditorSurface", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_SourceReview", Type = typeof(WorksSourceReview))]
[TemplatePart(Name = "PART_QuerySourceReview", Type = typeof(WorksSourceReview))]
public abstract class DocumentPane : Control, IDisposable
{
    private volatile SessionBinding? _binding;
    private WorksSourceReview? _sourceReview, _queryReview;
    private long _sessionChange;
    private volatile bool _disposed;

    // Jalium's shared theme resolves the column styles by their x:Static keys.
    [DynamicDependency(nameof(DataGridTextColumn.DefaultElementStyleKey), typeof(DataGridTextColumn))]
    [DynamicDependency(nameof(DataGridTextColumn.DefaultEditingElementStyleKey), typeof(DataGridTextColumn))]
    [DynamicDependency(nameof(DataGridCheckBoxColumn.DefaultElementStyleKey), typeof(DataGridCheckBoxColumn))]
    [DynamicDependency(nameof(DataGridCheckBoxColumn.DefaultEditingElementStyleKey), typeof(DataGridCheckBoxColumn))]
    [DynamicDependency(nameof(DataGridComboBoxColumn.DefaultElementStyleKey), typeof(DataGridComboBoxColumn))]
    [DynamicDependency(nameof(DataGridComboBoxColumn.DefaultEditingElementStyleKey), typeof(DataGridComboBoxColumn))]
    [DynamicDependency(nameof(DataGridComboBoxColumn.TextBlockComboBoxStyleKey), typeof(DataGridComboBoxColumn))]
    [DynamicDependency(nameof(DataGridHyperlinkColumn.DefaultElementStyleKey), typeof(DataGridHyperlinkColumn))]
    [DynamicDependency(nameof(DataGridHyperlinkColumn.DefaultEditingElementStyleKey), typeof(DataGridHyperlinkColumn))]
    [DynamicDependency(nameof(SdkSession), typeof(DocumentPane))]
    [DynamicDependency(nameof(TemplateState), typeof(DocumentPane))]
    [DynamicDependency(nameof(IsReadingView), typeof(DocumentPane))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(DocumentReadingEffectConverter))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(DocumentReadingThemeIndexConverter))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties, typeof(WorkButton))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties |
        DynamicallyAccessedMemberTypes.PublicFields, typeof(ChartGroupingPicker))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties, typeof(WorkGlyph))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties, typeof(CellGrid))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties, typeof(WorkItemsControl))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties, typeof(CellSurface))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor, typeof(WorksSourceReview))]
    protected DocumentPane(DocumentKind kind) => SupportedKind = kind;

    public static readonly DependencyProperty SdkSessionProperty =
        DependencyProperty.Register(nameof(SdkSession), typeof(WorksSession), typeof(DocumentPane),
            new PropertyMetadata(null, OnSdkSessionChanged, CoerceSdkSession));
    public static readonly DependencyProperty ZoomProperty =
        DependencyProperty.Register(nameof(Zoom), typeof(double), typeof(DocumentPane), new PropertyMetadata(1.0, OnZoomChanged));
    public static readonly DependencyProperty IsReadingViewProperty =
        DependencyProperty.Register(nameof(IsReadingView), typeof(bool), typeof(DocumentPane), new FrameworkPropertyMetadata(false));
    private static readonly DependencyPropertyKey TemplateStatePropertyKey =
        DependencyProperty.RegisterReadOnly(nameof(TemplateState), typeof(object), typeof(DocumentPane),
            new FrameworkPropertyMetadata(null));
    public static readonly DependencyProperty TemplateStateProperty = TemplateStatePropertyKey.DependencyProperty;

    internal DocumentSession? Session
    {
        get => CurrentBinding?.Engine;
        set
        {
            if (_disposed || _binding?.SdkSession is null && ReferenceEquals(_binding?.Engine, value))
                return;
            long change = Interlocked.Increment(ref _sessionChange);
            ReplaceSessionBinding(value is null ? null : new SessionBinding(this, value, change));
        }
    }
    public WorksSession? SdkSession
    {
        get => (WorksSession?)GetValue(SdkSessionProperty);
        set { if (!_disposed) SetValue(SdkSessionProperty, value); }
    }
    public DocumentKind SupportedKind { get; }

    private SessionBinding? CurrentBinding => _binding is { } binding && IsCurrentSessionBinding(binding) ? binding : null;

    internal object? CaptureSessionBinding() => CurrentBinding;
    internal CancellationToken SessionLifetime => CurrentBinding?.Lifetime ?? new CancellationToken(canceled: true);

    internal bool IsCurrentSessionBinding(object? identity) => !_disposed && _binding is { } binding &&
        ReferenceEquals(binding, identity) && binding.Change == Volatile.Read(ref _sessionChange) && binding.IsOpen;

    /// <summary>Presentation state for a control template. The host controls the editor's DataContext.</summary>
    public object? TemplateState
    {
        get => GetValue(TemplateStateProperty);
        protected set => SetValue(TemplateStatePropertyKey, value);
    }

    public double Zoom
    {
        get => (double)GetValue(ZoomProperty)!;
        set => SetValue(ZoomProperty, double.IsFinite(value) ? Math.Clamp(value, 0.5, 2.0) : 1);
    }

    /// <summary>Uses the compact reading presentation for the editor's template.</summary>
    public bool IsReadingView
    {
        get => (bool)GetValue(IsReadingViewProperty)!;
        set => SetValue(IsReadingViewProperty, value);
    }

    public event EventHandler? ZoomChanged;
    public event EventHandler? StatusChanged;
    public string ViewStatus { get; private set; } = "";
    public string ViewSelectionSummary { get; private set; } = "";
    public string ViewSelectionDetails { get; private set; } = "";
    internal Action<string>? Report { get; set; }
    internal bool Loading { get; set; }

    public override void OnApplyTemplate()
    {
        BindSourceReviews(null);
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_EditorSurface") is FrameworkElement surface)
            surface.DataContext = TemplateState;
        _sourceReview = GetTemplateChild("PART_SourceReview") as WorksSourceReview;
        _queryReview = GetTemplateChild("PART_QuerySourceReview") as WorksSourceReview;
        BindSourceReviews(Session);
    }

    private void BindSourceReviews(DocumentSession? session)
    {
        if (_sourceReview is null && _queryReview is null) return;
        var access = session is null ? null : WorksSourceAccess.For(session);
        if (_sourceReview is not null) _sourceReview.Access = access;
        if (_queryReview is not null) _queryReview.Access = access;
    }

    internal ValueTask<bool> ConfirmSourceAsync(WorksSourceRequest request, CancellationToken token) =>
        _sourceReview?.ConfirmAsync(request, token) ?? ValueTask.FromResult(false);

    public virtual void Activate() { }

    /// <summary>Reveals an object referred to by an import or save finding.</summary>
    public virtual bool LocateCompatibilityTarget(CompatibilityTarget target) => false;

    /// <summary>Lists the current editor's toolbar actions on its UI thread. Query again after
    /// changing documents or editing modes. The returned commands recheck availability when invoked.</summary>
    public IReadOnlyList<EditorCommand> GetEditorCommands()
    {
        if (!Dispatcher.CheckAccess()) throw new InvalidOperationException("请在编辑器所在的 UI 线程上查询命令。");
        return CurrentBinding is null ? [] : CreateEditorCommands();
    }

    internal virtual IReadOnlyList<EditorCommand> CreateEditorCommands() => [];
    /// <summary>Indicates that the editor holds input which has not reached its document session.</summary>
    public virtual bool HasPendingInput => false;

    public virtual void CommitPendingInput() { }
    /// <summary>Commits pending control input before an operation that uses the document snapshot.</summary>
    public virtual bool TryCommitPendingInput()
    {
        CommitPendingInput();
        return true;
    }
    public abstract void Find();

    protected virtual void SessionChanged() { }
    protected virtual void Refresh(DocumentSnapshot snapshot) { }
    protected virtual void OnZoomChanged() { }

    protected void SetStatus(string status)
    {
        if (ViewStatus == status)
            return;
        ViewStatus = status;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    protected void SetSelectionSummary(string summary, string detail = "")
    {
        if (ViewSelectionSummary == summary && ViewSelectionDetails == detail) return;
        ViewSelectionSummary = summary;
        ViewSelectionDetails = detail;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    internal bool Execute(DocumentEdit edit, string? undoGroup = null)
    {
        if (Session is not { IsReadOnly: false } session)
            return false;
        try { return session.Execute(edit, "Desktop", undoGroup).Changed; }
        catch (Exception error)
        {
            Report?.Invoke(error.Message);
            return false;
        }
    }

    private static object? CoerceSdkSession(DependencyObject sender, object? value)
    {
        var pane = (DocumentPane)sender;
        if (pane._disposed || value is not WorksSession session) return null;
        if (session.Kind != pane.SupportedKind)
            throw new ArgumentException($"此编辑器需要 {pane.SupportedKind} 会话。", nameof(SdkSession));
        return session.TryGetEditorBinding(out _, out _) ? session : null;
    }

    private static void OnSdkSessionChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var pane = (DocumentPane)sender;
        if (pane._disposed) return;
        long change = Interlocked.Increment(ref pane._sessionChange);
        void Apply()
        {
            if (pane._disposed || change != Volatile.Read(ref pane._sessionChange)) return;
            var session = pane.SdkSession;
            var binding = session is not null && session.TryGetEditorBinding(out var engine, out var lifetime)
                ? new SessionBinding(pane, engine, change, session, lifetime) : null;
            if (change == Volatile.Read(ref pane._sessionChange)) pane.ReplaceSessionBinding(binding);
        }
        if (pane.Dispatcher.CheckAccess()) Apply();
        else pane.PostToDispatcher(Apply);
    }

    private void ReplaceSessionBinding(SessionBinding? binding)
    {
        if (binding is { IsOpen: false }) binding = null;
        if (ReferenceEquals(_binding, binding)) return;
        var previous = _binding;
        _binding = binding;
        previous?.Detach();
        BindSourceReviews(binding?.Engine);
        if (_disposed) return;
        binding?.Attach();
        SessionChanged();
        if (binding is not null) PublishRevision(binding, binding.Engine.Snapshot);
    }

    private void OnRevision(SessionBinding binding, DocumentSnapshot snapshot)
    {
        void Apply() => PublishRevision(binding, snapshot);
        if (Dispatcher.CheckAccess()) Apply();
        else PostToDispatcher(Apply);
    }

    private void PublishRevision(SessionBinding binding, DocumentSnapshot snapshot)
    {
        if (!IsCurrentSessionBinding(binding) || ReferenceEquals(binding.Presented, snapshot) ||
            !ReferenceEquals(binding.Engine.Snapshot, snapshot)) return;
        binding.Presented = snapshot;
        Refresh(snapshot);
    }

    private void CloseSdkBinding(SessionBinding binding)
    {
        if (_disposed || !ReferenceEquals(_binding, binding) ||
            SdkSession is { } replacement && !ReferenceEquals(replacement, binding.SdkSession)) return;
        CoerceValue(SdkSessionProperty);
        if (!ReferenceEquals(_binding, binding) || SdkSession is not null) return;
        // Jalium can observe null before coercion compares the old and new values.
        // Publish that transition without replacing the host's binding expression.
        OnPropertyChanged(new DependencyPropertyChangedEventArgs(SdkSessionProperty, binding.SdkSession, null));
        if (ReferenceEquals(_binding, binding)) ReplaceSessionBinding(null);
    }

    private void PostToDispatcher(Action apply)
    {
        if (_disposed || Dispatcher.HasShutdownStarted) return;
        try { _ = Dispatcher.InvokeAsync(apply); }
        catch (InvalidOperationException) when (Dispatcher.HasShutdownStarted) { }
    }

    private static void OnZoomChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var pane = (DocumentPane)sender;
        if (pane._disposed) return;
        pane.OnZoomChanged();
        pane.ZoomChanged?.Invoke(pane, EventArgs.Empty);
    }

    public virtual void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReplaceSessionBinding(null);
        ClearValue(SdkSessionProperty);
    }

    private sealed class SessionBinding(DocumentPane pane, DocumentSession engine, long change, WorksSession? sdkSession = null,
        CancellationToken lifetime = default)
    {
        private CancellationTokenRegistration _closing;
        private CancellationTokenSource? _attached;
        internal CancellationToken Lifetime => (_attached ??= CancellationTokenSource.CreateLinkedTokenSource(lifetime)).Token;
        internal DocumentSession Engine { get; } = engine;
        internal long Change { get; } = change;
        internal WorksSession? SdkSession { get; } = sdkSession;
        internal bool IsOpen => !lifetime.IsCancellationRequested &&
            (SdkSession is null || SdkSession.TryGetEditorBinding(out _, out _));
        internal DocumentSnapshot? Presented { get; set; }

        internal void Attach()
        {
            Engine.Changed += RevisionChanged;
            if (SdkSession is not null)
                _closing = lifetime.UnsafeRegister(static state => ((SessionBinding)state!).QueueClose(), this);
        }

        internal void Detach()
        {
            Engine.Changed -= RevisionChanged;
            _closing.Unregister();
            if (_attached is null) return;
            try { _attached.Cancel(); }
            catch (AggregateException) { /* A host cancellation callback must not prevent detaching the editor. */ }
            finally { _attached.Dispose(); }
        }

        private void RevisionChanged(object? sender, DocumentSnapshot snapshot) => pane.OnRevision(this, snapshot);

        private void QueueClose()
        {
            // Dispatcher posting can run host hooks on this thread. They cannot prevent SDK shutdown.
            try { pane.PostToDispatcher(() => pane.CloseSdkBinding(this)); }
            catch (Exception) { }
        }
    }
}
