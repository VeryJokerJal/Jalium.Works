using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Media.Imaging;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.PowerPoint;

/// <summary>A lookless equation composer for mathematical text on slides.</summary>
public sealed class SlideEquationPane : Control
{
    private static readonly DependencyPropertyKey TemplateStateKey = DependencyProperty.RegisterReadOnly(
        nameof(TemplateState), typeof(object), typeof(SlideEquationPane), new PropertyMetadata(null));
    public static readonly DependencyProperty TemplateStateProperty = TemplateStateKey.DependencyProperty;
    public object? TemplateState => GetValue(TemplateStateProperty);
    private FrameworkElement? _surface;
    private TextBox? _source;

    static SlideEquationPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(SlideEquationPane),
        new FrameworkPropertyMetadata(typeof(SlideEquationPane)));

    public override void OnApplyTemplate()
    {
        _surface?.ClearValue(DataContextProperty);
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_EquationSurface") as FrameworkElement;
        _source = GetTemplateChild("PART_EquationSource") as TextBox;
        if (_surface is not null) _surface.DataContext = TemplateState;
    }

    internal void SetTemplateState(object? state)
    {
        SetValue(TemplateStateKey, state);
        if (_surface is not null) _surface.DataContext = state;
    }

    internal void FocusInput() => _source?.Focus();

    internal static BitmapImage DecodePreview(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        return bitmap;
    }
}

public partial class PowerPointEditor
{
    private SlideEquationPane? _equationPane;

    private void ShowEquationPane(bool edit)
    {
        if (_equationPane is null || !TryCommitInput() || CurrentSlide is not { } slide) return;
        if (!edit) OpenEquation(slide.Id, null, 0, 0, 0);
        else if (SelectedObject is { RichText: not null } shape)
            OpenEquation(slide.Id, shape, 0, 0, 0, PowerPointSdk.FindEquations(shape.RichText));
    }

    private void OpenEquation(Guid slideId, SlideObject? shape, int paragraph, int offset, int length,
        ImmutableArray<SlideEquationLocation> equations = default)
    {
        if (_tools.Transitions.IsOpen) _tools.Transitions.Toggle();
        _tools.Review.Close();
        _tools.Comments.Close();
        _tools.Animations.Close();
        _tools.Charts.Close();
        _tools.ReadingOrder.Close();
        _tools.Media.Close();
        _tools.RichText.Close();
        _tools.Layout.Close();
        _tools.Equations.Open(slideId, shape, paragraph, offset, length, equations);
        _equationPane?.FocusInput();
    }

    private sealed class EquationTools : Bindable
    {
        private readonly PowerPointEditor _owner;
        private Guid _slide;
        private SlideObject? _target;
        private ImmutableArray<SlideEquationLocation> _locations = [];
        private int _index, _paragraph, _offset, _length;
        private bool _open, _preserved, _loading;
        private string _source = "", _status = "";
        private MathExpression? _expression;
        private BitmapImage? _preview;

        internal EquationTools(PowerPointEditor owner)
        {
            _owner = owner;
            Dismiss = new(Close);
            Apply = new(Save, () => IsOpen && !IsReadOnly && _expression is not null);
            Previous = new(() => Select(_index - 1), () => _index > 0);
            Next = new(() => Select(_index + 1), () => _index + 1 < _locations.Length);
            Preset = new(parameter =>
            {
                if (parameter is string source) Source = source;
                _owner._equationPane?.FocusInput();
            }, _ => IsOpen && !IsReadOnly);
        }

        public WorksCommand Dismiss { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Previous { get; }
        public WorksCommand Next { get; }
        public WorksCommand Preset { get; }
        public bool IsOpen => _open;
        public bool IsReadOnly => !_owner.CanEdit || _preserved;
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility Navigation => UiState.Visible(_locations.Length > 1);
        public Visibility Presets => UiState.Visible(!IsReadOnly);
        public Visibility PreviewVisibility => UiState.Visible(_preview is not null);
        public Visibility PromptVisibility => UiState.Visible(_preview is null);
        public BitmapImage? Preview => _preview;
        public string Status => _status;
        public string Heading => _locations.IsEmpty ? _target is null ? "插入公式" : "插入行内公式" : "编辑公式";
        public string Context => _locations.IsEmpty ? _target is null ? "在幻灯片中央创建可移动的公式。" : $"文本段落 {_paragraph + 1}" :
            $"公式 {_index + 1} / {_locations.Length} · 第 {_paragraph + 1} 段";
        public string ApplyLabel => _locations.IsEmpty ? "插入公式" : "应用公式";
        public string Source
        {
            get => _source;
            set { if (Set(ref _source, value) && !_loading && !IsReadOnly) Draft(value); }
        }

        internal void Open(Guid slide, SlideObject? shape, int paragraph, int offset, int length, ImmutableArray<SlideEquationLocation> locations)
        {
            _slide = slide;
            _target = shape;
            _locations = locations.IsDefault ? [] : locations;
            _paragraph = paragraph;
            _offset = offset;
            _length = length;
            _open = true;
            if (_locations.IsEmpty) Load(null);
            else Select(0);
            Notify(nameof(IsOpen));
            Notify(nameof(Visibility));
            _owner._tools.NotifyInspectorMode();
        }

        internal void Close()
        {
            if (!_open) return;
            _open = false;
            _target = null;
            _locations = [];
            _expression = null;
            SetPreview(null);
            Notify(nameof(IsOpen));
            Notify(nameof(Visibility));
            _owner._tools.NotifyInspectorMode();
        }

        internal void Refresh()
        {
            if (!_open) return;
            if (_owner.CurrentSlide?.Id != _slide || _target is { } target &&
                (_owner.SelectedObject is not { } current || current.Id != target.Id || current.RichText != target.RichText || current.Text != target.Text))
                Close();
        }

        private void Select(int index)
        {
            _index = index;
            var equation = _locations[index];
            _paragraph = equation.Paragraph;
            _offset = equation.Offset;
            _length = 1;
            Load(equation.Expression);
        }

        private void Load(MathExpression? expression)
        {
            _preserved = expression is not null && LinearMath.HasPreservedNodes(expression);
            _loading = true;
            Source = expression is null ? "" : LinearMath.Format(expression);
            _loading = false;
            _expression = expression;
            SetPreview(expression);
            SetStatus(_preserved ? "此公式含保留的原生结构，仍可随 PPTX 和 JWORK 保存。" : "");
            Notify(nameof(IsReadOnly));
            Notify(nameof(Presets));
            Notify(nameof(Heading));
            Notify(nameof(Context));
            Notify(nameof(ApplyLabel));
            Notify(nameof(Navigation));
            Previous.Requery();
            Next.Requery();
            Apply.Requery();
            Preset.Requery();
        }

        private void Draft(string value)
        {
            _expression = null;
            SetStatus("");
            try { if (!string.IsNullOrWhiteSpace(value)) _expression = LinearMath.Parse(value); }
            catch (Exception error) when (error is InvalidDataException or FormatException) { SetStatus(error.Message); }
            SetPreview(_expression);
            Apply.Requery();
        }

        private void SetStatus(string value) { _status = value; Notify(nameof(Status)); }

        private void SetPreview(MathExpression? expression)
        {
            var old = _preview;
            _preview = expression is null ? null : SlideEquationPane.DecodePreview(DocumentOutput.RenderEquationPreview(expression, 23, 250));
            Notify(nameof(Preview));
            Notify(nameof(PreviewVisibility));
            Notify(nameof(PromptVisibility));
            old?.Dispose();
        }

        private void Save()
        {
            if (IsReadOnly || _expression is not { } expression || _owner.CurrentSlide is not { } slide || slide.Id != _slide ||
                _owner._document is not { } deck) return;
            try
            {
                if (_target is null)
                {
                    var shape = PowerPointSdk.CreateEquationShape(deck, expression);
                    var previous = _owner._picked;
                    _owner._picked = shape.Id;
                    if (_owner.ChangeSlide(slide with { Objects = slide.Objects.Add(shape) })) Close();
                    else _owner._picked = previous;
                    return;
                }
                if (_owner.SelectedObject is not { } current || current.Id != _target.Id ||
                    current.Text != _target.Text || current.RichText != _target.RichText) return;
                var rich = current.RichText ?? SlideRichText.FromPlainText(current.Text);
                var paragraph = rich.Paragraphs[_paragraph].WithEquation(_offset, _length, expression);
                var changed = current.WithRichText(new(rich.Paragraphs.SetItem(_paragraph, paragraph)));
                if (_owner.ChangeSlide(slide with { Objects = slide.Objects.Replace(current, changed) })) Close();
            }
            catch (Exception error) when (error is InvalidDataException or ArgumentException)
            {
                SetStatus(error.Message);
            }
        }
    }
}
