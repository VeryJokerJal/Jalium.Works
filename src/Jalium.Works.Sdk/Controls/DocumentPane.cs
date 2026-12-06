using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk.UI;

[TemplatePart(Name = "PART_EditorSurface", Type = typeof(FrameworkElement))]
public abstract class DocumentPane : Control, IDisposable
{
    private bool _disposed;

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
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties, typeof(WorkGlyph))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties, typeof(CellGrid))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties, typeof(WorkItemsControl))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties, typeof(CellSurface))]
    protected DocumentPane(DocumentKind kind) => SupportedKind = kind;

    internal static readonly DependencyProperty SessionProperty =
        DependencyProperty.Register(nameof(Session), typeof(DocumentSession), typeof(DocumentPane),
            new PropertyMetadata(null, OnSessionChanged));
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
        get => (DocumentSession?)GetValue(SessionProperty);
        set => SetValue(SessionProperty, value);
    }
    public WorksSession? SdkSession
    {
        get => (WorksSession?)GetValue(SdkSessionProperty);
        set => SetValue(SdkSessionProperty, value);
    }
    public DocumentKind SupportedKind { get; }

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
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_EditorSurface") is FrameworkElement surface)
            surface.DataContext = TemplateState;
    }

    public virtual void Activate() { }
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
        if (Session is not { IsReadOnly: false } session || _disposed)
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
        if (value is WorksSession session && session.Kind != pane.SupportedKind)
            throw new ArgumentException($"此编辑器需要 {pane.SupportedKind} 会话。", nameof(SdkSession));
        return value;
    }

    private static void OnSdkSessionChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
        => ((DocumentPane)sender).Session = (e.NewValue as WorksSession)?.GetEditorSession();

    private static void OnSessionChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var pane = (DocumentPane)sender;
        if (e.OldValue is DocumentSession previous)
            previous.Changed -= pane.OnRevision;
        if (e.NewValue is DocumentSession session)
            session.Changed += pane.OnRevision;
        pane.SessionChanged();
        if (e.NewValue is DocumentSession updated)
            pane.Refresh(updated.Snapshot);
    }

    private void OnRevision(object? sender, DocumentSnapshot snapshot)
    {
        void Apply()
        {
            if (!_disposed && Session is { } session && ReferenceEquals(sender, session) && session.Snapshot.Revision == snapshot.Revision)
                Refresh(snapshot);
        }
        if (Dispatcher.CheckAccess()) Apply();
        else Dispatcher.BeginInvoke(Apply);
    }

    private static void OnZoomChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var pane = (DocumentPane)sender;
        pane.OnZoomChanged();
        pane.ZoomChanged?.Invoke(pane, EventArgs.Empty);
    }

    public virtual void Dispose()
    {
        if (Session is { } session)
            session.Changed -= OnRevision;
        _disposed = true;
    }
}
