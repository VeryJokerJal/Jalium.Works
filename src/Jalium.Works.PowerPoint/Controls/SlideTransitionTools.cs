using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    private sealed class SlideTransitionTools : Bindable
    {
        private readonly PowerPointEditor _owner;
        private bool _open, _loading, _click = true, _automatic;
        private int _kind, _direction;
        private string _duration = "750", _delay = "5000";
        private SlideTransition? _original;
        private Slide? _from, _to;
        private SlideMorphPlan? _plan;
        private int _fromNumber;
        private string _previewStatus = "";

        internal SlideTransitionTools(PowerPointEditor owner)
        {
            _owner = owner;
            Preview = new(PreviewMorph, () => KindIndex == (int)SlideTransitionKind.Morph && _plan is not null && _owner._stage is not null);
        }

        public string[] EffectNames { get; } = ["无效果", "淡化", "经黑淡化", "推移", "擦除", "平滑变形"];
        public string[] DirectionNames { get; } = ["向左", "向右", "向上", "向下"];
        public bool IsOpen => _open;
        public Visibility Visibility => UiState.Visible(_open);
        public Visibility InspectorVisibility => UiState.Visible(!_open);
        public Visibility DirectionVisibility => UiState.Visible(HasDirection);
        public Visibility DurationVisibility => UiState.Visible(KindIndex != 0);
        public Visibility MorphVisibility => UiState.Visible(KindIndex == (int)SlideTransitionKind.Morph);
        public Visibility DelayVisibility => UiState.Visible(Automatic);
        public string MorphSummary => _plan is not { } plan ? "此页之前没有可用于预览的幻灯片。" :
            $"从第 {_fromNumber} 张进入 · 匹配 {plan.Analysis.Pairs.Length} 项 · {plan.Analysis.Leaving + plan.Analysis.Entering} 项单独淡入或淡出";
        public string MorphConflicts => _plan is { Analysis.RepeatedKeys.IsEmpty: false } plan
            ? $"{plan.Analysis.RepeatedKeys.Length} 个标识重复，按同类与画布层级匹配。" : "";
        public string PreviewStatus { get => _previewStatus; private set => Set(ref _previewStatus, value); }
        public WorksCommand Preview { get; }
        private bool HasDirection => (SlideTransitionKind)KindIndex is SlideTransitionKind.Push or SlideTransitionKind.Wipe;
        internal bool Dirty { get; set; }

        public int KindIndex
        {
            get => _kind;
            set
            {
                if ((uint)value >= (uint)EffectNames.Length || !Edit(ref _kind, value, nameof(KindIndex))) return;
                Notify(nameof(DirectionVisibility));
                Notify(nameof(DurationVisibility));
                Notify(nameof(MorphVisibility));
                RefreshMorph();
            }
        }
        public int DirectionIndex
        {
            get => _direction;
            set { if ((uint)value < (uint)DirectionNames.Length) Edit(ref _direction, value, nameof(DirectionIndex)); }
        }
        public string Duration { get => _duration; set => Edit(ref _duration, value, nameof(Duration)); }
        public string Delay { get => _delay; set => Edit(ref _delay, value, nameof(Delay)); }
        public bool Click { get => _click; set => Edit(ref _click, value, nameof(Click)); }
        public bool Automatic
        {
            get => _automatic;
            set { if (Edit(ref _automatic, value, nameof(Automatic))) Notify(nameof(DelayVisibility)); }
        }

        internal void Toggle()
        {
            _open = !_open;
            if (!_open) _owner._stage?.StopMorphPreview();
            Notify(nameof(IsOpen));
            Notify(nameof(Visibility));
            Notify(nameof(InspectorVisibility));
            RefreshMorph();
        }

        internal void Load(SlideTransition? transition)
        {
            _loading = true;
            _original = transition;
            try
            {
                KindIndex = (int)(transition?.Kind ?? SlideTransitionKind.Cut);
                DirectionIndex = (int)(transition?.Direction ?? SlideTransitionDirection.Left);
                Duration = (transition is { Kind: not SlideTransitionKind.Cut } effect ? effect.DurationMilliseconds : 750u)
                    .ToString(CultureInfo.CurrentCulture);
                Delay = (transition?.AdvanceAfterMilliseconds ?? 5000u).ToString(CultureInfo.CurrentCulture);
                Click = transition?.AdvanceOnClick ?? true;
                Automatic = transition?.AdvanceAfterMilliseconds is not null;
                Dirty = false;
            }
            finally { _loading = false; }
            RefreshMorph();
        }

        internal bool TryBuild(out SlideTransition? transition)
        {
            transition = null;
            var kind = (SlideTransitionKind)KindIndex;
            uint duration = _original is { Kind: SlideTransitionKind.Cut } cut ? cut.DurationMilliseconds : 0;
            if (kind != SlideTransitionKind.Cut && !uint.TryParse(Duration, NumberStyles.Integer, CultureInfo.CurrentCulture, out duration))
                return false;
            uint? delay = null;
            if (Automatic)
            {
                if (!uint.TryParse(Delay, NumberStyles.Integer, CultureInfo.CurrentCulture, out uint value) ||
                    value > SlideTransition.MaximumAdvanceMilliseconds) return false;
                delay = value;
            }
            if (_original is not null || kind != SlideTransitionKind.Cut || !Click || delay is not null)
                transition = new(kind, duration, HasDirection ? (SlideTransitionDirection)DirectionIndex : SlideTransitionDirection.Left, Click, delay,
                    kind == SlideTransitionKind.Morph ? _original?.MorphDetail ?? SlideMorphDetail.Objects : SlideMorphDetail.Objects);
            return true;
        }

        private void RefreshMorph()
        {
            if (!_open || KindIndex != (int)SlideTransitionKind.Morph)
            {
                _from = _to = null;
                _plan = null;
                Preview.Requery();
                return;
            }
            Slide? previous = null;
            int page = _owner._index - 1;
            if (_owner._document is { } deck)
            {
                while (page >= 0 && deck.Slides[page].Hidden) page--;
                if (page >= 0) previous = deck.Slides[page];
            }
            var current = _owner.CurrentSlide;
            if (ReferenceEquals(_from, previous) && ReferenceEquals(_to, current) && _fromNumber == page + 1) return;
            _from = previous;
            _to = current;
            _fromNumber = page + 1;
            _plan = previous is not null && current is not null ? new(previous, current) : null;
            PreviewStatus = "";
            Notify(nameof(MorphSummary)); Notify(nameof(MorphConflicts));
            Preview.Requery();
        }

        private void PreviewMorph()
        {
            if (!TryBuild(out var effect) || effect is null)
            { PreviewStatus = "请输入有效的切换时长。"; return; }
            if (_owner._stage is not { } stage || _from is not { } previous || _to is not { } current || _plan is not { } plan) return;
            if (stage.IsMorphPreviewRunning)
            {
                stage.StopMorphPreview();
                PreviewStatus = "预览已停止。";
            }
            else PreviewStatus = stage.PreviewMorph(previous, current, effect, plan) ? "已启动画布预览。" : "当前设置直接显示目标页。";
        }

        private bool Edit<T>(ref T field, T value, string property)
        {
            if (!Set(ref field, value, property)) return false;
            if (!_loading) Dirty = true;
            return true;
        }
    }
}
