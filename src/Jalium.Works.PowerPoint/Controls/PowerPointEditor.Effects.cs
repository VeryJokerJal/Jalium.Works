using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    private bool EffectKey(KeyEventArgs e)
    {
        if (e.Key != Key.Escape || e.KeyboardModifiers != ModifierKeys.None || !_tools.Effects.Expanded ||
            GetTemplateChild("PART_ShapeEffects") is not FrameworkElement { IsKeyboardFocusWithin: true }) return false;
        _tools.Effects.Toggle.Execute(null);
        return true;
    }

    private sealed class ShapeEffectTools : Bindable
    {
        private readonly PowerPointEditor _owner;
        private Guid? _target;
        private bool _expanded;

        internal ShapeEffectTools(PowerPointEditor owner)
        {
            _owner = owner;
            Toggle = new(ToggleDetails, () => Shown);
            Preview = new(TogglePreview, () => CanPreview);
            Modify = new(value => Change(value as string), value => Editable &&
                (value is not ("Clear" or "Less" or "More") || Current is { Present: not SlideEffectKind.None }));
        }

        private SlideObject? Shape => _owner._selection.Count <= 1
            ? _owner.SelectedGroupMember?.Source ?? _owner.SelectedObject : null;
        private SlideShapeEffects? Current => Shape?.Effects;
        private bool Shown => Shape is { } shape && (shape.Effects is { Present: not SlideEffectKind.None } ||
            SlideShapeEffects.SupportsSilhouette(shape));
        private bool Editable => _owner.CanEdit && Shape is { } shape && SlideShapeEffects.SupportsSilhouette(shape) &&
            (shape.Effects is null || shape.Effects.Capabilities(shape).PreservedOnly == SlideEffectKind.None);
        public WorksCommand Toggle { get; }
        public WorksCommand Modify { get; }
        public WorksCommand Preview { get; }
        private bool CanPreview => _owner.CanEdit && Shape is { Effects: { RequiresSourcePackage: false } style } shape &&
            (style.ApprovedPreview is not null || SlideShapeEffects.SupportsSilhouette(shape) &&
                style.Capabilities(shape).PreservedOnly != SlideEffectKind.None);
        public Visibility PreviewVisibility => UiState.Visible(CanPreview);
        public string PreviewLabel => Current?.ApprovedPreview is not null ? "恢复默认预览" : "使用轻投影预览";
        public bool Expanded => _expanded;
        public Visibility Visibility => UiState.Visible(Shown);
        public Visibility BodyVisibility => UiState.Visible(Shown && Expanded);
        public Visibility ActionsVisibility => UiState.Visible(Editable);
        public bool Shadow => Current?.Shadow is not null;
        public bool Glow => Current?.Glow is not null;
        public bool Reflection => Current?.Reflection is not null;
        public bool Edge => Current?.SoftEdge is not null;
        public bool Depth => Current?.Depth is not null;
        public string ToggleLabel => Expanded ? "收起" : "展开";
        public string ToggleName => ToggleLabel + "形状效果，" + Summary;
        public string Summary
        {
            get
            {
                if (Current is not { Present: not SlideEffectKind.None } style) return "无效果";
                var support = style.Capabilities(Shape!);
                if (support.ApprovedAppearance != SlideEffectKind.None) return "已选替代预览";
                List<string> labels = [];
                if (Shadow) labels.Add("阴影");
                if (Glow) labels.Add("发光");
                if (Reflection) labels.Add("倒影");
                if (Edge) labels.Add("柔化边缘");
                if (Depth) labels.Add("立体");
                if (support.PreservedOnly != SlideEffectKind.None) return "保留原效果";
                return labels.Count <= 3 ? string.Join(" · ", labels) : $"已启用 {labels.Count} 项效果";
            }
        }
        public string Help
        {
            get
            {
                if (Current is { } style)
                {
                    var status = style.Capabilities(Shape!);
                    if (status.RequiresSourcePackage) return "效果依赖原文件资源，请使用原始 PPTX 包保存。";
                    if (status.PreservedOnly != SlideEffectKind.None)
                    {
                        string kept = $"已保留{SlideShapeEffects.Describe(status.PreservedOnly)}的原始参数。";
                        if (status.ApprovedAppearance != SlideEffectKind.None)
                            return kept + $"Works 画布与导出使用{SlideShapeEffects.Describe(status.ApprovedAppearance)}预览。";
                        return kept + (CanPreview && style.ApprovedPreview is null
                            ? "可用轻投影替代整组效果，仅影响 Works 画布与导出。" : "当前仅显示可预览的部分。");
                    }
                }
                if (!_owner.CanEdit) return "当前文档为只读。";
                return "按填充轮廓近似显示。点选可叠加，再次点选可移除。";
            }
        }

        private void TogglePreview()
        {
            Guid? id = _target;
            var reviewed = Current;
            if (!_owner.TryCommitInput() || _owner._document is not { } deck || _owner.CurrentSlide is not { } slide ||
                !CanPreview || Shape is not { } shape || shape.Id != id || reviewed != Current) return;
            var preview = reviewed?.ApprovedPreview is null ? SlideShapeEffects.Create(shadow: new()) : null;
            _owner.Execute(PowerPointSdk.StaticPreviewChange(deck, slide, shape.Id, preview));
        }

        private void ToggleDetails()
        {
            _expanded = !_expanded;
            Refresh();
            _owner.Dispatcher.BeginInvoke(() =>
            {
                var name = Expanded && Editable ? "PART_EffectShadow" :
                    Expanded && CanPreview ? "PART_EffectPreview" : "PART_ToggleEffects";
                if (_owner.GetTemplateChild(name) is not Control { IsVisible: true } button) return;
                button.Focus();
                button.BringIntoView();
            });
        }

        internal void Refresh()
        {
            if (_target != Shape?.Id)
            {
                _target = Shape?.Id;
                _expanded = false;
            }
            foreach (string key in new[] { nameof(Visibility), nameof(Expanded), nameof(BodyVisibility), nameof(ActionsVisibility),
                nameof(Shadow), nameof(Glow), nameof(Reflection), nameof(Edge), nameof(Depth), nameof(ToggleLabel), nameof(ToggleName),
                nameof(PreviewLabel), nameof(PreviewVisibility), nameof(Summary), nameof(Help), nameof(Strength) }) Notify(key);
            Preview.Requery();
            Toggle.Requery();
            Modify.Requery();
        }

        public string Strength
        {
            get
            {
                if (Current is not { } style || !Editable) return "";
                List<string> values = [];
                if (style.Shadow is { } shade) values.Add("阴影 " + Points(shade.Distance));
                if (style.Glow is { } glow) values.Add("发光 " + Points(glow.Radius));
                if (style.Reflection is { } mirror) values.Add($"倒影 {mirror.Opacity:P0}");
                if (style.SoftEdge is { } edge) values.Add("柔化 " + Points(edge));
                if (style.Depth is { } depth) values.Add("厚度 " + Points(depth.Height));
                return string.Join(" · ", values);
            }
        }
        private static string Points(double value) => value.ToString("0.#", CultureInfo.CurrentCulture) + " 磅";

        private void Change(string? choice)
        {
            Guid? id = _target;
            if (!_owner.TryCommitInput() || _owner._document is not { } deck || _owner.CurrentSlide is not { } slide ||
                !Editable || Shape is not { } shape || shape.Id != id) return;
            var style = shape.Effects;
            var shadow = style?.Shadow;
            var glow = style?.Glow;
            var mirror = style?.Reflection;
            var edge = style?.SoftEdge;
            var depth = style?.Depth;
            switch (choice)
            {
                case "Shadow": shadow = shadow is null ? new() : null; break;
                case "Glow": glow = glow is null ? new() : null; break;
                case "Reflection": mirror = mirror is null ? new() : null; break;
                case "Edge": edge = edge is null ? 5 : null; break;
                case "Depth": depth = depth is null ? new() : null; break;
                case "Clear": shadow = null; glow = null; mirror = null; edge = null; depth = null; break;
                case "Less":
                case "More":
                    double factor = choice == "Less" ? .75 : 4d / 3;
                    double Scale(double amount) => Math.Clamp(amount * factor, Math.Min(amount, .25), 256);
                    double Fade(double opacity) => Math.Clamp(opacity * factor, Math.Min(opacity, .02), 1);
                    if (shadow is not null) shadow = shadow with
                    {
                        Opacity = Fade(shadow.Opacity), Blur = Scale(shadow.Blur), Distance = Scale(shadow.Distance)
                    };
                    if (glow is not null) glow = glow with { Radius = Scale(glow.Radius), Opacity = Fade(glow.Opacity) };
                    if (mirror is not null) mirror = mirror with { Opacity = Fade(mirror.Opacity) };
                    if (edge is not null) edge = Scale(edge.Value);
                    if (depth is not null) depth = depth with { Height = Scale(depth.Height) };
                    break;
                default: return;
            }
            var next = shadow is null && glow is null && mirror is null && edge is null && depth is null
                ? null : SlideShapeEffects.Create(shadow, glow, mirror, edge, depth);
            if (style is not null && next is not null) next = next.KeepNativeSettingsFrom(style);
            if (style == next) return;
            _owner.Execute(PowerPointSdk.ShapeEffectChange(deck, slide, shape.Id, next));
        }
    }
}
