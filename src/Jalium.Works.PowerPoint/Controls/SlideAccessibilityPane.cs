using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

/// <summary>A replaceable surface for editing slide reading order and object descriptions.</summary>
[TemplatePart(Name = "PART_ReadingOrderSurface", Type = typeof(FrameworkElement))]
public sealed class SlideAccessibilityPane : Control
{
    private FrameworkElement? _surface;
    private static readonly DependencyPropertyKey TemplateStateKey = DependencyProperty.RegisterReadOnly(
        nameof(TemplateState), typeof(object), typeof(SlideAccessibilityPane), new PropertyMetadata(null));

    public static readonly DependencyProperty TemplateStateProperty = TemplateStateKey.DependencyProperty;
    public object? TemplateState => GetValue(TemplateStateProperty);

    static SlideAccessibilityPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(SlideAccessibilityPane),
        new FrameworkPropertyMetadata(typeof(SlideAccessibilityPane)));

    public override void OnApplyTemplate()
    {
        _surface?.ClearValue(DataContextProperty);
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_ReadingOrderSurface") as FrameworkElement;
        if (_surface is { } surface) surface.DataContext = TemplateState;
    }

    internal void SetTemplateState(object? state)
    {
        SetValue(TemplateStateKey, state);
        if (_surface is { } surface) surface.DataContext = state;
    }
}

public partial class PowerPointEditor
{
    private SlideAccessibilityPane? _accessibilityPane;

    private void ToggleReadingOrder()
    {
        var reading = _tools.ReadingOrder;
        if (reading.IsOpen)
            reading.Close();
        else if (_accessibilityPane is not null && TryCommitInput())
        {
            if (_tools.Transitions.IsOpen) _tools.Transitions.Toggle();
            _tools.Review.Close();
            _tools.Comments.Close();
            _tools.Animations.Close();
            _tools.Charts.Close();
            _tools.Media.Close();
            _tools.RichText.Close();
            _tools.Layout.Close();
            reading.Open();
        }
        _tools.NotifyInspectorMode();
    }

    private sealed record ReadingRow(SlideObject Item, int Order)
    {
        public string Label => SlideReadingOrder.GetName(Item);
        public string Rank => Item.IsDecorative ? "装饰" : Order.ToString(System.Globalization.CultureInfo.CurrentCulture);
        public override string ToString() => $"{Rank} · {Label}";
    }

    private sealed class ReadingOrderTools : Bindable
    {
        private readonly PowerPointEditor _owner;
        private Slide? _lastSlide;
        private ReadingRow? _selected;
        private Guid? _lastPicked;
        private bool _open, _decorative;
        private string _alternateText = "", _status = "";

        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ReadingRow))]
        internal ReadingOrderTools(PowerPointEditor owner)
        {
            _owner = owner;
            CloseCommand = new(owner.ToggleReadingOrder);
            Locate = new(() =>
            {
                if (Selected is not { } selected) return;
                owner.Picked(owner, new SlidePick(selected.Item.Id));
                owner.Activate();
            }, () => Selected is not null);
            Earlier = new(() => Move(-1), () => CanEdit && Selected is { } row && Rows.IndexOf(row) > 0);
            Later = new(() => Move(1), () => CanEdit && Selected is { } row && Rows.IndexOf(row) < Rows.Length - 1);
            Apply = new(ApplyDescription, () => CanEdit && Selected is { } row &&
                (row.Item.AlternateText != AlternateText || row.Item.IsDecorative != Decorative));
        }

        public ImmutableArray<ReadingRow> Rows { get; private set; } = [];
        public WorksCommand CloseCommand { get; }
        public WorksCommand Locate { get; }
        public WorksCommand Earlier { get; }
        public WorksCommand Later { get; }
        public WorksCommand Apply { get; }
        public bool IsOpen => _open;
        public bool CanEdit => _owner.CanEdit;
        public bool IsReadOnly => !CanEdit;
        public Visibility Visibility => UiState.Visible(_open);
        public Visibility SelectionVisibility => UiState.Visible(Selected is not null);
        public string Summary => Rows.IsEmpty ? "当前幻灯片没有对象" : $"朗读 {Rows.Count(row => !row.Item.IsDecorative)} 个对象";
        public string Status { get => _status; private set => Set(ref _status, value); }
        public string AlternateText { get => _alternateText; set { if (Set(ref _alternateText, value ?? "")) Apply.Requery(); } }
        public bool Decorative { get => _decorative; set { if (Set(ref _decorative, value)) Apply.Requery(); } }

        public ReadingRow? Selected
        {
            get => _selected;
            set
            {
                var previous = _selected;
                if (!Set(ref _selected, value)) return;
                if (previous?.Item.Id != value?.Item.Id || previous?.Item.AlternateText != value?.Item.AlternateText ||
                    previous?.Item.IsDecorative != value?.Item.IsDecorative)
                {
                    AlternateText = value?.Item.AlternateText ?? "";
                    Decorative = value?.Item.IsDecorative == true;
                }
                Notify(nameof(SelectionVisibility));
                Requery();
            }
        }

        internal void Open()
        {
            if (!Set(ref _open, true, nameof(IsOpen))) return;
            Notify(nameof(Visibility));
            Status = "";
            Refresh();
        }

        internal void Close()
        {
            if (!Set(ref _open, false, nameof(IsOpen))) return;
            Notify(nameof(Visibility));
            _lastSlide = null;
            _lastPicked = null;
            Selected = null;
        }

        internal void Refresh()
        {
            if (!IsOpen || _owner.CurrentSlide is not { } slide) return;
            Guid? candidate = _lastPicked != _owner._picked ? _owner._picked ?? Selected?.Item.Id : Selected?.Item.Id ?? _owner._picked;
            _lastPicked = _owner._picked;
            if (!ReferenceEquals(_lastSlide, slide))
            {
                int reading = 0;
                Rows = [.. SlideReadingOrder.Resolve(slide).Select(item => new ReadingRow(item, item.IsDecorative ? 0 : ++reading))];
                _lastSlide = slide;
                Notify(nameof(Rows));
                Notify(nameof(Summary));
            }
            Selected = Rows.FirstOrDefault(row => row.Item.Id == candidate) ?? Rows.FirstOrDefault();
            Requery();
        }

        private void Requery()
        {
            Notify(nameof(CanEdit));
            Notify(nameof(IsReadOnly));
            Locate.Requery(); Earlier.Requery(); Later.Requery(); Apply.Requery();
        }

        private void Move(int delta)
        {
            if (Selected is not { } row) return;
            int oldPosition = Rows.IndexOf(row);
            int position = oldPosition + delta;
            if (oldPosition < 0 || position < 0 || position >= Rows.Length) return;
            var order = Rows.Select(item => item.Item.Id).ToImmutableArray();
            Commit(slide => PowerPointSdk.WithReadingOrder(slide, order.RemoveAt(oldPosition).Insert(position, row.Item.Id)),
                "已更新阅读顺序。");
        }

        private void ApplyDescription()
        {
            if (Selected is not { } row) return;
            Commit(slide => PowerPointSdk.WithObjectAccessibility(slide, row.Item.Id, AlternateText, Decorative), "已保存对象说明。");
        }

        private void Commit(Func<Slide, Slide> change, string message)
        {
            if (!_owner.TryCommitInput() || _owner.CurrentSlide is not { } slide) return;
            try
            {
                var updated = change(slide);
                if (!ReferenceEquals(updated, slide) && _owner.ChangeSlide(updated)) Status = message;
                Refresh();
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException)
            {
                Status = error.Message;
            }
        }
    }
}
