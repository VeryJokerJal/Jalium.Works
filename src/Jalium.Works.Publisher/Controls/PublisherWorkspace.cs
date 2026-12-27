using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Publisher;

/// <summary>Template-driven variable-data composer. The host owns file pickers and document tabs.</summary>
public sealed partial class PublisherWorkspace : Control, IDisposable
{
    private readonly View _view;
    private readonly CancellationTokenSource _lifetime = new();
    private FrameworkElement? _stage;
    private bool _disposed;

    static PublisherWorkspace() => DefaultStyleKeyProperty.OverrideMetadata(typeof(PublisherWorkspace),
        new FrameworkPropertyMetadata(typeof(PublisherWorkspace)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(View))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(Field))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ProofField))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ReviewItem))]
    public PublisherWorkspace()
    {
        _view = new(this);
    }

    public object TemplateState => _view;
    public PublicationDraft Draft => _view.Draft;
    public PublicationProof? Proof => _view.Proof;
    public bool HasUnappliedChanges => _view.Dirty;
    public bool IsSaving => _view.Busy;

    public Func<PublicationDraft, CancellationToken, Task<bool>>? SaveDraft { get; set; }
    public Func<CancellationToken, Task<PublicationDraft?>>? OpenDraft { get; set; }
    public Func<PublicationProof, CancellationToken, Task<bool>>? ExportPdf { get; set; }
    public Action<PublicationProof>? CreateCopy { get; set; }

    public void ShowDraft(PublicationDraft draft)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(draft);
        draft.Check();
        if (_view.Busy) throw new InvalidOperationException("请等当前文件操作完成。");
        if (Migration is not null) _view.Review(null);
        _view.Offer(draft);
    }

    public Task<bool> SaveDraftAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_view.Busy) return Task.FromResult(false);
        if (Migration is not null) _view.Review(null);
        if (_view.Pending is not null) _view.Cancel.Execute(null);
        return _view.SaveAsync();
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (_disposed) return;
        if (GetTemplateChild("PART_EditorSurface") is FrameworkElement surface) surface.DataContext = _view;
        if (_stage is not null) _stage.SizeChanged -= SizeStage;
        _stage = GetTemplateChild("PART_PreviewStage") as FrameworkElement;
        if (_stage is not null) _stage.SizeChanged += SizeStage;
        _view.Attach();
    }

    private void SizeStage(object sender, SizeChangedEventArgs e) => _view.Fit();

    protected override Size MeasureOverride(Size size)
    {
        _view.Resize(size.Width);
        return base.MeasureOverride(size);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled || _disposed) return;
        if (Migration is not null)
        {
            var command = (e.KeyboardModifiers, e.Key) switch
            {
                (ModifierKeys.None, Key.Escape) => _view.Leave,
                (ModifierKeys.None, Key.F6) => _view.Inspect,
                (ModifierKeys.Control, Key.PageUp) => _view.PrevSheet,
                (ModifierKeys.Control, Key.PageDown) => _view.NextSheet,
                (ModifierKeys.Control, Key.S) => _view.Report,
                _ => null
            };
            if (command is null) return;
            command.Execute(null);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && _view.Pending is not null) _view.Cancel.Execute(null);
        else if (e.KeyboardModifiers == ModifierKeys.Control && e.Key == Key.S && _view.Save.CanExecute(null))
            _view.Save.Execute(null);
        else if (e.KeyboardModifiers == ModifierKeys.Control && e.Key == Key.PageDown && _view.Next.CanExecute(null))
            _view.Next.Execute(null);
        else if (e.KeyboardModifiers == ModifierKeys.Control && e.Key == Key.PageUp && _view.Previous.CanExecute(null))
            _view.Previous.Execute(null);
        else if (e.KeyboardModifiers == ModifierKeys.None && e.Key == Key.F6) _view.SwitchPane();
        else return;
        e.Handled = true;
    }

    private void FocusPart(string part) => (GetTemplateChild(part) as Control)?.Focus();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_stage is not null) _stage.SizeChanged -= SizeStage;
        _lifetime.Cancel();
        _view.Dispose();
        _lifetime.Dispose();
    }

    private sealed record ProofField(string Name, string Value);

    private sealed class Field(string label, string value, Action<Field> update) : Bindable
    {
        private string _text = value;
        public string Label { get; } = label;
        public bool Multiline => Label is "导言" or "收件地址";
        public double EditorHeight => Label switch { "导言" => 152, "收件地址" => 72, _ => 34 };
        public string Value
        {
            get => _text;
            set { if (Set(ref _text, value ?? "")) update(this); }
        }
    }
}
