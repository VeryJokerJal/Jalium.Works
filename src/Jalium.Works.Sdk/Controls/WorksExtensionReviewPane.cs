using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Sdk.UI;

/// <summary>Review a proposed batch in a replaceable template. Hosts decide whether and when to commit it.</summary>
[TemplatePart(Name = "PART_ReviewSurface", Type = typeof(FrameworkElement))]
public sealed class WorksExtensionReviewPane : Control
{
    private readonly ReviewState _state;

    static WorksExtensionReviewPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WorksExtensionReviewPane),
        new FrameworkPropertyMetadata(typeof(WorksExtensionReviewPane)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ReviewState))]
    [DynamicDependency(nameof(Preview), typeof(WorksExtensionReviewPane))]
    public WorksExtensionReviewPane() => _state = new(this);

    public static readonly DependencyProperty PreviewProperty =
        DependencyProperty.Register(nameof(Preview), typeof(WorksExtensionPreview), typeof(WorksExtensionReviewPane),
            new PropertyMetadata(null, static (sender, _) => ((WorksExtensionReviewPane)sender)._state.Refresh()));

    public WorksExtensionPreview? Preview
    {
        get => (WorksExtensionPreview?)GetValue(PreviewProperty);
        set => SetValue(PreviewProperty, value);
    }

    public event EventHandler? ApplyRequested;
    public event EventHandler? DismissRequested;

    /// <summary>Retain the comparison for inspection, but prevent applying obsolete changes.</summary>
    public void InvalidatePreview(string reason) => _state.Disable(reason);

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_ReviewSurface") is FrameworkElement surface)
            surface.DataContext = _state;
    }

    private sealed class ReviewState : Bindable
    {
        private readonly WorksExtensionReviewPane _pane;
        private int _index;
        private bool _disabled;
        private string _status = "";

        internal ReviewState(WorksExtensionReviewPane pane)
        {
            _pane = pane;
            Previous = new(() => { _index--; Move(); }, () => _index > 0);
            Next = new(() => { _index++; Move(); }, () => _index + 1 < Count);
            Dismiss = new(() => pane.DismissRequested?.Invoke(pane, EventArgs.Empty));
            Apply = new(() => pane.ApplyRequested?.Invoke(pane, EventArgs.Empty), () => Count != 0 && !_disabled);
        }

        public WorksCommand Previous { get; }
        public WorksCommand Next { get; }
        public WorksCommand Dismiss { get; }
        public WorksCommand Apply { get; }
        private WorksExtensionPreview? Preview => _pane.Preview;
        private int Count => Preview?.Batch?.Changes.Length ?? 0;
        private WorksObjectEdit? Change => Count == 0 ? null : Preview!.Batch!.Changes[_index];
        public string Title => Preview?.Manifest.Name ?? "扩展预览";
        public string Source => Preview is { } preview ? $"版本 {preview.Manifest.Version}   ·   文档修订 {preview.Revision}" : "";
        public string Summary => Preview?.Summary ?? "";
        public string Status => _status;
        public string Location => Change?.Target.Label ?? "";
        public string Position => Count == 0 ? "" : $"{_index + 1} / {Count}";
        public string Action => Change?.Action switch
        {
            WorksObjectAction.SetFormula => "写入公式",
            WorksObjectAction.SetNumber => "写入数字",
            WorksObjectAction.SetBoolean => "写入逻辑值",
            WorksObjectAction.RenameSheet => "重命名工作表",
            WorksObjectAction.ClearCell => "清除单元格",
            WorksObjectAction.SetSlideHidden => "更改幻灯片可见性",
            WorksObjectAction.ReplaceRange => "替换文字",
            _ => "修改文本"
        };
        public string Before => Change is not { } change ? "" : change.Action switch
        {
            WorksObjectAction.SetSlideHidden => change.Target.IsHidden ? "隐藏" : "显示",
            WorksObjectAction.ReplaceRange => change.Length == 0 ? "（插入点）" : change.Target.Text.Substring(change.Start, change.Length),
            _ => change.Target.Text.Length == 0 ? "（空白）" : change.Target.Text
        };
        public string After => Change is not { } change ? "" : change.Action switch
        {
            WorksObjectAction.SetSlideHidden => change.Value == "TRUE" ? "隐藏" : "显示",
            _ => change.Value.Length == 0 ? "（清空）" : change.Value
        };
        public string ApplyLabel => Count > 1 ? $"应用全部 {Count} 项" : "应用修改";
        public Visibility ChangeVisibility => UiState.Visible(Count > 0);

        internal void Disable(string reason)
        {
            _disabled = true;
            _status = reason;
            Notify(nameof(Status));
            Apply.Requery();
        }

        internal void Refresh()
        {
            _index = 0;
            _disabled = false;
            _status = Count == 0 ? "文档没有更改。" : "确认后一次写入全部修改，可整体撤销。";
            Notify(nameof(Title)); Notify(nameof(Source)); Notify(nameof(Summary)); Notify(nameof(Status));
            Notify(nameof(ApplyLabel)); Notify(nameof(ChangeVisibility));
            Apply.Requery();
            Move();
        }

        private void Move()
        {
            Notify(nameof(Location)); Notify(nameof(Position)); Notify(nameof(Action));
            Notify(nameof(Before)); Notify(nameof(After));
            Previous.Requery(); Next.Requery();
        }
    }
}
