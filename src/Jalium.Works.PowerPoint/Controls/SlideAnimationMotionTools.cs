using System.Diagnostics;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Threading;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    private sealed partial class AnimationTools
    {
        private SlideMotionPath _path = SlideMotionPath.Line(.25, 0);
        private string _angle = "360", _growX = "150", _growY = "150", _acceleration = "0", _deceleration = "0";
        private int _direction;
        private bool _smoothPath = true, _settingPosition;
        private readonly Stopwatch _previewClock = new();
        private DispatcherTimer? _previewTimer;
        private SlideAnimationPlan? _previewPlan;
        private long _previewLength, _previewStart;
        private double _previewPosition;

        public string[] DirectionNames { get; } = ["下方", "上方", "右侧", "左侧", "右下", "左下", "右上", "左上"];
        public int DirectionIndex
        {
            get => _direction;
            set { if ((uint)value < (uint)DirectionNames.Length && Set(ref _direction, value)) StopPreview(); }
        }
        public string Angle { get => _angle; set { if (Set(ref _angle, value)) StopPreview(); } }
        public string GrowX { get => _growX; set { if (Set(ref _growX, value)) StopPreview(); } }
        public string GrowY { get => _growY; set { if (Set(ref _growY, value)) StopPreview(); } }
        public string Acceleration { get => _acceleration; set { if (Set(ref _acceleration, value)) StopPreview(); } }
        public string Deceleration { get => _deceleration; set { if (Set(ref _deceleration, value)) StopPreview(); } }
        public bool SmoothPath { get => _smoothPath; set => Set(ref _smoothPath, value); }

        public Visibility DirectionVisibility => UiState.Visible(SlideAnimations.IsFly((SlideAnimationKind)Kind));
        public Visibility RotationVisibility => UiState.Visible(Kind == (int)SlideAnimationKind.Spin);
        public Visibility ScaleVisibility => UiState.Visible(Kind == (int)SlideAnimationKind.GrowShrink);
        public Visibility PathVisibility => UiState.Visible(Kind == (int)SlideAnimationKind.MotionPath);
        public Visibility DrawingVisibility => UiState.Visible(_owner._stage?.IsDrawingAnimationPath == true);
        public Visibility PreviewVisibility => UiState.Visible(_previewPlan is not null);
        public string PreviewLabel => _previewClock.IsRunning ? "暂停" : _previewPlan is null ? "预览" : "播放";
        public string PreviewTime => $"{_previewPosition * _previewLength / 1_000_000:0.00} / {_previewLength / 1000d:0.00} 秒";
        public string PathSummary => _path.Closed ? $"闭合路径 · {_path.Segments.Length} 段" : $"{_path.Segments.Length} 段";
        public WorksCommand DrawPath { get; }
        public WorksCommand ResetPath { get; }
        public WorksCommand Preview { get; }

        public double PreviewPosition
        {
            get => _previewPosition;
            set
            {
                if (!double.IsFinite(value) || !Set(ref _previewPosition, Math.Clamp(value, 0, 1000)) || _settingPosition) return;
                PausePreview();
                RenderPreview((long)Math.Round(_previewPosition * _previewLength / 1000));
            }
        }

        private bool CanDrawPath() => IsOpen && _owner.CanEdit && (uint)Target < (uint)_objects.Length &&
            Kind == (int)SlideAnimationKind.MotionPath && _owner._stage is not null;

        private void RefreshPathGuide()
        {
            if (CanDrawPath())
                _owner._stage?.ShowAnimationPath(_objects[Target].Id, _path, ChangePath, () => Notify(nameof(DrawingVisibility)));
            else
                _owner._stage?.ShowAnimationPath(null, null, null, null);
            Notify(nameof(DrawingVisibility));
        }

        private void LoadMotion(SlideAnimation? effect)
        {
            DirectionIndex = (int)(effect?.Direction ?? default);
            Angle = (effect?.RotationDegrees ?? SlideAnimations.DefaultRotation).ToString(CultureInfo.CurrentCulture);
            GrowX = ((effect?.Scale?.X ?? SlideAnimations.DefaultScale) * 100).ToString(CultureInfo.CurrentCulture);
            GrowY = ((effect?.Scale?.Y ?? SlideAnimations.DefaultScale) * 100).ToString(CultureInfo.CurrentCulture);
            Acceleration = ((effect?.Easing?.Accelerate ?? 0) * 100).ToString(CultureInfo.CurrentCulture);
            Deceleration = ((effect?.Easing?.Decelerate ?? 0) * 100).ToString(CultureInfo.CurrentCulture);
            ChangePath(effect?.Path ?? SlideMotionPath.Line(.25, 0));
        }

        private void ChangePath(SlideMotionPath path)
        {
            StopPreview();
            _path = path;
            Notify(nameof(PathSummary));
            RefreshPathGuide();
        }

        private bool BuildDraft(out SlideAnimation effect)
        {
            effect = null!;
            if ((uint)Target >= (uint)_objects.Length) return false;
            uint duration = 1, repeats = 1;
            var kind = (SlideAnimationKind)Kind;
            bool timed = SlideAnimations.IsTimed(kind);
            if (!Number(Delay, out uint delay) || timed && (!Number(Duration, out duration) || !Number(Repeats, out repeats)))
                return Report("请输入有效的动画时长、延迟与重复次数。");

            SlideAnimationEasing? ease = null;
            if (timed)
            {
                if (!Decimal(Acceleration, out double start) || !Decimal(Deceleration, out double end) || start < 0 || end < 0 || start + end > 100)
                    return Report("加速和减速的百分比之和须在 0 至 100 之间。");
                if (start != 0 || end != 0) ease = new(start / 100, end / 100);
            }

            double? angle = null;
            SlideAnimationScale? size = null;
            if (kind == SlideAnimationKind.Spin)
            {
                if (!Decimal(Angle, out double degrees) || degrees is < -3600 or > 3600)
                    return Report("旋转角度须在 −3 600° 至 3 600° 之间。");
                if (degrees != SlideAnimations.DefaultRotation) angle = degrees;
            }
            if (kind == SlideAnimationKind.GrowShrink)
            {
                if (!Decimal(GrowX, out double horizontal) || !Decimal(GrowY, out double vertical) ||
                    horizontal is < .1 or > 10_000 || vertical is < .1 or > 10_000)
                    return Report("缩放比例须在 0.1% 至 10 000% 之间。");
                if (horizontal != 150 || vertical != 150) size = new(horizontal / 100, vertical / 100);
            }

            effect = new(_selected ?? Guid.NewGuid(), _objects[Target].Id, kind,
                (SlideAnimationTrigger)Trigger, duration, delay, repeats, timed && Reverse)
            {
                Direction = SlideAnimations.IsFly(kind) ? (SlideAnimationDirection)DirectionIndex : default,
                RotationDegrees = angle,
                Scale = size,
                Path = kind == SlideAnimationKind.MotionPath ? _path : null,
                Easing = ease,
                Part = SelectedPart.Part,
                TriggerObjectId = SelectedTrigger
            };
            return SlideAnimations.IsValid(effect) || Report("时长须为 1 至 120 000 毫秒，延迟不超过 24 小时，重复为 1 至 20 次。");
        }

        private bool Report(string message)
        {
            _owner.Report?.Invoke(message);
            return false;
        }

        private static bool Decimal(string text, out double value) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value) && double.IsFinite(value);

        private void TogglePreview()
        {
            if (_previewClock.IsRunning) { PausePreview(); return; }
            if (_owner._stage is null || !_owner.TryCommitPendingInput() || _owner.CurrentSlide is not { } slide ||
                _owner._document is not { } deck || !BuildDraft(out var effect)) return;
            var draft = DraftEffects(effect);
            if (draft.IsDefaultOrEmpty || draft.Length > SlideAnimations.MaximumEffects) return;
            var preview = slide with
            {
                Animations = [.. draft.Select(item => item with
                {
                    Trigger = item.Trigger == SlideAnimationTrigger.WithPrevious ? item.Trigger : SlideAnimationTrigger.AfterPrevious,
                    TriggerObjectId = null,
                    DelayMilliseconds = draft.Length > 1 ? item.DelayMilliseconds : 0
                })]
            };
            _previewPlan = new(preview, deck.Width, deck.Height);
            _previewLength = SlideAnimations.Schedule(preview.Animations).Max(step => step.End);
            _previewStart = _previewPosition >= 1000 ? 0 : (long)Math.Round(_previewPosition * _previewLength / 1000);
            if (_previewTimer is null)
            {
                _previewTimer = new(DispatcherPriority.Render, _owner.Dispatcher) { Interval = TimeSpan.FromMilliseconds(16) };
                _previewTimer.Tick += (_, _) =>
                {
                    long elapsed = _previewStart + _previewClock.ElapsedMilliseconds;
                    RenderPreview(Math.Min(elapsed, _previewLength));
                    if (elapsed >= _previewLength) PausePreview();
                };
            }
            Notify(nameof(PreviewVisibility));
            RenderPreview(_previewStart);
            if (_previewLength <= 1 || WorksAppearance.GetReduceMotion(_owner))
                RenderPreview(_previewLength);
            else
            {
                _previewClock.Restart();
                _previewTimer.Start();
            }
            Notify(nameof(PreviewLabel));
        }

        private void RenderPreview(long elapsed)
        {
            if (_previewPlan is not { } plan) return;
            var frame = plan.Evaluate(elapsed, ReadOnlySpan<long>.Empty, WorksAppearance.GetReduceMotion(_owner));
            _owner._stage?.ShowAnimationPreview(frame, StopPreview);
            _settingPosition = true;
            try { PreviewPosition = 1000d * elapsed / _previewLength; }
            finally { _settingPosition = false; }
            Notify(nameof(PreviewTime));
        }

        private void PausePreview()
        {
            _previewClock.Stop();
            _previewTimer?.Stop();
            Notify(nameof(PreviewLabel));
        }

        private void StopPreview()
        {
            if (_previewPlan is null) return;
            _previewPlan = null;
            PausePreview();
            _owner._stage?.ShowAnimationPreview(null);
            PreviewPosition = 0;
            Notify(nameof(PreviewVisibility));
            Notify(nameof(PreviewLabel));
        }
    }
}
