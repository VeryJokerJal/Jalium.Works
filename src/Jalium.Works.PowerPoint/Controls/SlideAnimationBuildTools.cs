using System.Collections.Immutable;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    private sealed partial class AnimationTools
    {
        private PartChoice[] _partChoices = [new("整个对象")];
        private string[] _partNames = ["整个对象"];
        private int _partIndex;
        private bool _animateBackground;

        public string[] PartNames => _partNames;
        public Visibility PartVisibility => UiState.Visible(_partChoices.Length > 1);
        public Visibility BuildVisibility => UiState.Visible(SelectedPart.Build is not null);
        public bool AnimateBackground
        {
            get => _animateBackground;
            set { if (Set(ref _animateBackground, value)) StopPreview(); }
        }
        public int PartIndex
        {
            get => _partIndex;
            set
            {
                if ((uint)value >= (uint)_partChoices.Length || !Set(ref _partIndex, value)) return;
                StopPreview();
                Notify(nameof(BuildVisibility));
                Notify(nameof(ApplyLabel));
            }
        }

        private PartChoice SelectedPart => _partChoices[_partIndex];

        private void RefreshParts(SlideAnimationPart? target = null)
        {
            var choices = new List<PartChoice> { new("整个对象") };
            if ((uint)Target < (uint)_objects.Length)
            {
                var shape = _objects[Target];
                var kind = shape.Chart is not null ? SlideAnimationPartKind.ChartSeries : SlideAnimationPartKind.Paragraph;
                var parts = SlideAnimations.BuildParts(shape, kind, includeBackground: true);
                if (_selected is null && parts.Length > 1)
                    choices.Add(new(shape.Chart is not null ? "逐系列添加" : "逐段添加", Build: kind));
                var text = kind == SlideAnimationPartKind.Paragraph && parts.Length > 1 ? shape.EditableRichText() : null;
                foreach (var part in parts)
                    choices.Add(new(PartCaption(shape, part, text), part));
                // An imported effect can target an empty paragraph.
                if (target is { } existing && SlideAnimations.SupportsPart(shape, existing) && !parts.Contains(existing))
                    choices.Add(new(PartCaption(shape, existing, text), existing));
            }
            _partChoices = choices.ToArray();
            _partNames = [.. _partChoices.Select(choice => choice.Caption)];
            _partIndex = target is { } partTarget ? Math.Max(0, Array.FindIndex(_partChoices, choice => choice.Part == partTarget)) : 0;
            Notify(nameof(PartNames)); Notify(nameof(PartIndex)); Notify(nameof(PartVisibility)); Notify(nameof(BuildVisibility)); Notify(nameof(ApplyLabel));
        }

        private ImmutableArray<SlideAnimation> DraftEffects(SlideAnimation draft) => SelectedPart.Build is { } kind
            ? PowerPointSdk.BuildAnimationEffects(_objects[Target], draft, kind, AnimateBackground)
            : [draft];

        private static string PartCaption(SlideObject shape, SlideAnimationPart part, SlideRichText? text = null) => part.Kind switch
        {
            SlideAnimationPartKind.Paragraph => $"第 {part.Index + 1} 段 · {PartLabel((text ?? shape.EditableRichText()).Paragraphs[part.Index].PlainText)}",
            SlideAnimationPartKind.ChartSeries => $"系列 {part.Index + 1} · {PartLabel(shape.Chart!.Series[part.Index].Name)}",
            SlideAnimationPartKind.ShapeBackground => "文字框背景",
            _ => "图表背景"
        };

        private static string PartLabel(string value)
        {
            string text = value.ReplaceLineEndings(" ").Trim();
            if (text.Length <= 34) return text;
            int length = char.IsHighSurrogate(text[33]) ? 33 : 34;
            return text[..length] + "…";
        }

        private sealed record PartChoice(string Caption, SlideAnimationPart? Part = null, SlideAnimationPartKind? Build = null);
    }
}
