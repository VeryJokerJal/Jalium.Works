using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

/// <summary>A reusable template surface for ordering and editing slide animation effects.</summary>
public sealed class SlideAnimationPane : Control
{
    private FrameworkElement? _surface;
    private static readonly DependencyPropertyKey TemplateStatePropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(TemplateState), typeof(object), typeof(SlideAnimationPane), new PropertyMetadata(null));
    public static readonly DependencyProperty TemplateStateProperty = TemplateStatePropertyKey.DependencyProperty;
    public object? TemplateState => GetValue(TemplateStateProperty);

    static SlideAnimationPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(SlideAnimationPane),
        new FrameworkPropertyMetadata(typeof(SlideAnimationPane)));

    public override void OnApplyTemplate()
    {
        _surface?.ClearValue(DataContextProperty);
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_AnimationSurface") as FrameworkElement;
        if (_surface is not null) _surface.DataContext = TemplateState;
    }

    internal void SetTemplateState(object? state)
    {
        SetValue(TemplateStatePropertyKey, state);
        if (_surface is not null) _surface.DataContext = state;
    }
}

public partial class PowerPointEditor
{
    private sealed partial class AnimationTools : Bindable
    {
        private readonly PowerPointEditor _owner;
        private ImmutableArray<SlideObject> _roots = [], _objects = [];
        private ImmutableArray<SlideAnimation> _effects = [];
        private AnimationRow[] _rows = [];
        private string[] _targets = [];
        private string[] _triggerObjects = ["放映顺序"];
        private int _triggerObjectIndex;
        private Guid? _slide, _selected;
        private bool _open, _reverse;
        private int _target = -1, _kind = 1, _trigger;
        private string _delay = "0", _duration = "500", _repeats = "1";

        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(AnimationRow))]
        internal AnimationTools(PowerPointEditor owner)
        {
            _owner = owner;
            Add = new(() => { _selected = null; Load(null); }, () => owner.CanEdit && !_objects.IsEmpty);
            Apply = new(ApplyDraft, () => owner.CanEdit && _target >= 0 &&
                (_selected is not null || _effects.Length < SlideAnimations.MaximumEffects));
            Earlier = new(() => Move(-1), () => owner.CanEdit && Neighbor(-1) >= 0);
            Later = new(() => Move(1), () => owner.CanEdit && Neighbor(1) >= 0);
            Remove = new(() => { int index = Selection; if (index >= 0) ApplyEffects(_effects.RemoveAt(index)); },
                () => owner.CanEdit && Selection >= 0);
            DrawPath = new(() => { StopPreview(); _owner._stage?.ArmAnimationPath(SmoothPath); }, CanDrawPath);
            ResetPath = new(() => ChangePath(SlideMotionPath.Line(.25, 0)), CanDrawPath);
            Preview = new(TogglePreview, () => IsOpen && Target >= 0 && _owner._stage is not null);
        }

        public bool IsOpen => _open;
        public Visibility Visibility => UiState.Visible(_open);
        public Visibility EditableVisibility => UiState.Visible(_owner.CanEdit);
        public Visibility TimedVisibility => UiState.Visible(SlideAnimations.IsTimed((SlideAnimationKind)Kind));
        public string[] EffectNames { get; } = ["出现", "淡入", "消失", "淡出", "飞入", "飞出", "旋转", "放大／缩小", "运动路径"];
        public string[] StartNames { get; } = ["单击时", "与上一动画同时", "上一动画之后"];
        public string[] Targets => _targets;
        public string[] TriggerObjects => _triggerObjects;
        public int TriggerObjectIndex
        {
            get => _triggerObjectIndex;
            set
            {
                if ((uint)value >= (uint)_triggerObjects.Length || !Set(ref _triggerObjectIndex, value)) return;
                StopPreview();
            }
        }
        private Guid? SelectedTrigger => _triggerObjectIndex > 0 && _triggerObjectIndex <= _objects.Length
            ? _objects[_triggerObjectIndex - 1].Id : null;

        public AnimationRow[] Rows => _rows;
        public string Summary => _effects.IsEmpty ? "此页没有动画" : $"{_effects.Length} 项动画";
        public string EditorTitle => _selected is null ? "添加效果" : $"编辑第 {Selection + 1} 项";
        public string ApplyLabel => SelectedPart.Build is not null ? "添加整组动画" : _selected is null ? "添加动画" : "应用动画";
        public WorksCommand Add { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Earlier { get; }
        public WorksCommand Later { get; }
        public WorksCommand Remove { get; }

        public int Target
        {
            get => _target;
            set
            {
                if (value < -1 || value >= _objects.Length || !Set(ref _target, value)) return;
                StopPreview();
                RefreshParts();
                RefreshPathGuide();
                Requery();
            }
        }
        public int Kind
        {
            get => _kind;
            set
            {
                if ((uint)value >= (uint)EffectNames.Length || !Set(ref _kind, value)) return;
                StopPreview();
                Notify(nameof(TimedVisibility));
                Notify(nameof(DirectionVisibility));
                Notify(nameof(RotationVisibility));
                Notify(nameof(ScaleVisibility));
                Notify(nameof(PathVisibility));
                RefreshPathGuide();
                Requery();
            }
        }
        public int Trigger
        {
            get => _trigger;
            set { if ((uint)value < (uint)StartNames.Length) Set(ref _trigger, value); }
        }
        public string Delay { get => _delay; set => Set(ref _delay, value); }
        public string Duration { get => _duration; set { if (Set(ref _duration, value)) StopPreview(); } }
        public string Repeats { get => _repeats; set { if (Set(ref _repeats, value)) StopPreview(); } }
        public bool Reverse { get => _reverse; set { if (Set(ref _reverse, value)) StopPreview(); } }
        private int Selection => IndexOf(_selected);

        internal void Open()
        {
            if (Set(ref _open, true, nameof(IsOpen))) Notify(nameof(Visibility));
            _slide = null;
            Refresh();
        }

        internal void Close()
        {
            if (!Set(ref _open, false, nameof(IsOpen))) return;
            StopPreview();
            RefreshPathGuide();
            Notify(nameof(Visibility));
        }

        internal void Refresh()
        {
            if (!IsOpen || _owner.CurrentSlide is not { } slide) return;
            bool pageChanged = _slide != slide.Id;
            bool objectsChanged = _roots != slide.Objects;
            bool effectsChanged = _effects != slide.Animations;
            if (pageChanged) _selected = null;
            _slide = slide.Id;
            if (objectsChanged)
            {
                Guid? previousTarget = (uint)Target < (uint)_objects.Length ? _objects[Target].Id : null;
                Guid? previousTrigger = SelectedTrigger;
                _roots = slide.Objects;
                _objects = [.. SlideObjectTree.All(slide.Objects)];
                _targets = _objects.Select((item, index) => $"{index + 1} · {Caption(item)}").ToArray();
                _triggerObjects = ["放映顺序", .. _targets];
                Notify(nameof(Targets));
                Notify(nameof(TriggerObjects));
                if (!pageChanged)
                {
                    SelectTarget(previousTarget);
                    SelectTrigger(previousTrigger);
                }
            }
            _effects = slide.Animations;
            if (pageChanged || effectsChanged)
            {
                int selection = Selection;
                if (selection < 0) _selected = null;
                Load(selection >= 0 ? _effects[selection] : null);
            }
            else if (objectsChanged)
            {
                RefreshParts(SelectedPart.Part);
                RebuildRows();
            }
            Notify(nameof(EditableVisibility));
            RefreshPathGuide();
            Requery();
        }

        private void Load(SlideAnimation? effect)
        {
            StopPreview();
            SelectTarget(effect?.ObjectId ?? _owner.SelectedObject?.Id);
            SelectTrigger(effect?.TriggerObjectId);
            Kind = (int)(effect?.Kind ?? SlideAnimationKind.FadeIn);
            Trigger = (int)(effect?.Trigger ?? SlideAnimationTrigger.OnClick);
            Delay = (effect?.DelayMilliseconds ?? 0).ToString(CultureInfo.CurrentCulture);
            Duration = (effect is not null && SlideAnimations.IsTimed(effect.Kind)
                ? effect.DurationMilliseconds : 500u).ToString(CultureInfo.CurrentCulture);
            Repeats = (effect?.RepeatCount ?? 1).ToString(CultureInfo.CurrentCulture);
            Reverse = effect?.AutoReverse == true;
            RefreshParts(effect?.Part);
            AnimateBackground = false;
            LoadMotion(effect);
            RebuildRows();
            Requery();
        }

        private void ApplyDraft()
        {
            if (!BuildDraft(out var effect)) return;
            var draft = DraftEffects(effect);
            if (draft.IsEmpty || Selection < 0 && _effects.Length + draft.Length > SlideAnimations.MaximumEffects)
            {
                Report("请减少动画数量或选择一个段落或系列。");
                return;
            }
            StopPreview();
            Guid? previous = _selected;
            int index = Selection;
            _selected = draft[0].Id;
            if (!ApplyEffects(index < 0 ? _effects.AddRange(draft) : _effects.SetItem(index, draft[0]))) _selected = previous;
        }

        private void Move(int direction)
        {
            int index = Selection;
            int next = Neighbor(direction);
            if (next < 0) return;
            ApplyEffects(_effects.SetItem(index, _effects[next]).SetItem(next, _effects[index]));
        }

        private int Neighbor(int direction)
        {
            int index = Selection;
            if (index < 0) return -1;
            Guid? trigger = _effects[index].TriggerObjectId;
            for (int neighbor = index + direction; (uint)neighbor < (uint)_effects.Length; neighbor += direction)
                if (_effects[neighbor].TriggerObjectId == trigger) return neighbor;
            return -1;
        }

        private bool ApplyEffects(ImmutableArray<SlideAnimation> effects) => _owner.CurrentSlide is { } slide &&
            _owner.TryCommitInput() && _owner.Execute(new SetSlideAnimations(slide.Id, effects));

        private void RebuildRows()
        {
            var objects = _objects.ToDictionary(item => item.Id);
            _rows = _effects.Select((effect, index) =>
            {
                string detail = StartNames[(int)effect.Trigger] + $" · {effect.DurationMilliseconds:N0} 毫秒";
                if (effect.DelayMilliseconds > 0) detail += $" · 延迟 {effect.DelayMilliseconds:N0}";
                if (effect.RepeatCount > 1) detail += $" · {effect.RepeatCount} 次";
                if (effect.AutoReverse) detail += " · 自动倒放";
                if (effect.TriggerObjectId is { } trigger && objects.TryGetValue(trigger, out var source))
                    detail = $"点选 {Caption(source)} · {detail}";
                var target = objects.GetValueOrDefault(effect.ObjectId);
                string caption = target is null ? "" : Caption(target);
                if (target is not null && effect.Part is { } part)
                    caption = PartCaption(target, part) + " · " + caption;
                return new AnimationRow($"{index + 1} · {EffectNames[(int)effect.Kind]}", caption,
                    detail, effect.Id == _selected, new WorksCommand(() => { _selected = effect.Id; Load(effect); }));
            }).ToArray();
            Notify(nameof(Rows));
            Notify(nameof(Summary));
            Notify(nameof(EditorTitle));
            Notify(nameof(ApplyLabel));
        }

        private void Requery()
        {
            Add.Requery();
            Apply.Requery();
            Earlier.Requery();
            Later.Requery();
            Remove.Requery();
            DrawPath.Requery();
            ResetPath.Requery();
            Preview.Requery();
        }

        private void SelectTarget(Guid? id)
        {
            int index = ObjectIndex(id);
            Target = index >= 0 ? index : _objects.IsEmpty ? -1 : 0;
        }

        private void SelectTrigger(Guid? id) => TriggerObjectIndex = ObjectIndex(id) + 1;

        private int ObjectIndex(Guid? id)
        {
            if (id is { } guid)
                for (int slot = 0; slot < _objects.Length; slot++)
                    if (_objects[slot].Id == guid) return slot;
            return -1;
        }

        private int IndexOf(Guid? id)
        {
            if (id is { } value)
                for (int index = 0; index < _effects.Length; index++)
                    if (_effects[index].Id == value) return index;
            return -1;
        }

        private static bool Number(string text, out uint value) =>
            uint.TryParse(text, NumberStyles.Integer, CultureInfo.CurrentCulture, out value);

        private static string Caption(SlideObject item)
        {
            string text = SlideObjectSelection.NativeName(item) ?? item.Chart?.Title ?? (item.Text.Length > 0 ? item.Text : item.AlternateText);
            if (text.Length > 0)
            {
                int end = text.AsSpan().IndexOfAny('\r', '\n');
                int length = Math.Min(28, end >= 0 ? end : text.Length);
                if (length > 0 && char.IsHighSurrogate(text[length - 1])) length--;
                if (length > 0) return text[..length] + (length < text.Length ? "…" : "");
            }
            return item.Kind switch
            {
                SlideObjectKind.Image => "图片", SlideObjectKind.Table => "表格", SlideObjectKind.Line => "线条",
                SlideObjectKind.Text => "文本框", SlideObjectKind.Chart => "图表", SlideObjectKind.Group => "组合",
                SlideObjectKind.Media => "媒体", _ => "形状"
            };
        }

        public sealed record AnimationRow(string Title, string Target, string Timing, bool Current, WorksCommand Select);
    }
}
