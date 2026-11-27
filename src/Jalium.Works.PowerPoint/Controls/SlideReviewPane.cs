using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public sealed class SlideReviewPane : Control
{
    private FrameworkElement? _surface;

    static SlideReviewPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(SlideReviewPane),
        new FrameworkPropertyMetadata(typeof(SlideReviewPane)));

    private static readonly DependencyPropertyKey TemplateStatePropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(TemplateState), typeof(object), typeof(SlideReviewPane), new PropertyMetadata(null));
    public static readonly DependencyProperty TemplateStateProperty = TemplateStatePropertyKey.DependencyProperty;
    public object? TemplateState => GetValue(TemplateStateProperty);

    public override void OnApplyTemplate()
    {
        _surface?.ClearValue(DataContextProperty);
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_ReviewSurface") as FrameworkElement;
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
    private sealed class SlideReviewTools : Bindable
    {
        private readonly PowerPointEditor _owner;
        private bool _open, _fit, _links, _images, _planOnly;
        private string _status = "", _summary = "";
        private CancellationTokenSource? _request;
        private SlideInspectionPreview? _inspection;
        private SlideCleanupPreview? _plan;

        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ReviewRow))]
        internal SlideReviewTools(PowerPointEditor owner)
        {
            _owner = owner;
            Scan = new(ScanCurrent, () => owner.Session is not null && _request is null);
            Apply = new(ApplyCurrent, () => owner.CanEdit && _plan is { CanApply: true } plan &&
                owner.Session is { } session && plan.BelongsTo(session) && plan.Revision == session.Snapshot.Revision);
            TogglePlan = new(() => { _planOnly = !_planOnly; Notify(nameof(PlanSelected)); Notify(nameof(Rows)); });
        }

        public WorksCommand Scan { get; }
        public WorksCommand Apply { get; }
        public WorksCommand TogglePlan { get; }
        public bool IsOpen
        {
            get => _open;
            private set
            {
                if (!Set(ref _open, value)) return;
                Notify(nameof(Visibility));
            }
        }
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility CleanupVisibility => UiState.Visible(_owner.CanEdit);
        public Visibility PlanVisibility => UiState.Visible(_plan is { Changes.IsEmpty: false });
        public Visibility SummaryVisibility => UiState.Visible(Summary.Length != 0);
        public bool PlanSelected => _planOnly;
        public string Status { get => _status; private set => Set(ref _status, value); }
        public string Summary { get => _summary; private set => Set(ref _summary, value); }
        public bool Fit { get => _fit; set { if (Set(ref _fit, value)) BuildPlan(); } }
        public bool Links { get => _links; set { if (Set(ref _links, value)) BuildPlan(); } }
        public bool Images { get => _images; set { if (Set(ref _images, value)) BuildPlan(); } }
        public ReviewRow[] Rows => _planOnly ? _planRows : _rows;
        private ReviewRow[] _rows = [], _planRows = [];

        internal void Open()
        {
            IsOpen = true;
            ScanCurrent();
        }

        internal void Close()
        {
            IsOpen = false;
            Reset("");
            CancelScan();
        }

        internal void Observe(DocumentSnapshot snapshot)
        {
            if (IsOpen && _inspection is { } inspected && inspected.Revision != snapshot.Revision)
                Reset("文稿已更改，请重新检查。");
            Notify(nameof(CleanupVisibility));
            Scan.Requery();
        }

        private void ScanCurrent()
        {
            if (!IsOpen || _owner.Session is not { } session || !_owner.TryCommitInput()) return;
            CancelScan();
            Reset("正在检查幻灯片与渲染字体…");
            var request = _request = new CancellationTokenSource();
            Scan.Requery();
            _ = ScanAsync(session, session.Snapshot, request, request.Token);
        }

        private async Task ScanAsync(DocumentSession session, DocumentSnapshot snapshot, CancellationTokenSource request, CancellationToken token)
        {
            SlideInspectionPreview? inspection = null;
            string? error = null;
            try
            {
                inspection = await Task.Run(() => SlideInspection.InspectAsync(session, snapshot, session.Notices, 150, token), token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception failure) { error = failure.Message; }

            _ = _owner.Dispatcher.BeginInvoke(() =>
            {
                if (!ReferenceEquals(_request, request)) return;
                CancelScan();
                if (!IsOpen || !ReferenceEquals(session, _owner.Session)) return;
                if (session.Snapshot.Revision != snapshot.Revision)
                {
                    Reset("文稿已更改，请重新检查。");
                    return;
                }
                if (inspection is null)
                {
                    Reset(error ?? "");
                    return;
                }
                _inspection = inspection;
                _rows = MakeRows(inspection.Findings);
                Status = _rows.Length == 0 && inspection.DiagnosticsComplete ? "未发现问题。"
                    : $"{_rows.Length:N0} 条诊断" + (inspection.DiagnosticsComplete ? "" : " · 部分诊断超出显示上限");
                BuildPlan();
            });
        }

        private void Reset(string status)
        {
            _inspection = null;
            _rows = [];
            Status = status;
            BuildPlan();
        }

        private void CancelScan()
        {
            var request = _request;
            _request = null;
            request?.Cancel();
            request?.Dispose();
            Scan.Requery();
        }

        private void BuildPlan()
        {
            var operations = (Fit ? SlideCleanupOperations.FitObjects : 0) |
                (Links ? SlideCleanupOperations.RemoveExternalActions : 0) |
                (Images ? SlideCleanupOperations.RemoveUnusedImages : 0);
            _plan = _inspection?.PreviewCleanup(operations);
            _planRows = MakeRows(_plan?.Changes ?? []);
            if (_plan is not { Changes.IsEmpty: false }) _planOnly = false;
            Summary = _plan switch
            {
                { IsComplete: false } => "预览超出上限，无法应用。",
                { CanApply: true } plan => $"{plan.Changes.Length:N0} 项待应用 · 可一次撤销",
                _ => ""
            };
            Notify(nameof(PlanSelected));
            Notify(nameof(PlanVisibility));
            Notify(nameof(SummaryVisibility));
            Notify(nameof(Rows));
            Apply.Requery();
        }

        private void ApplyCurrent()
        {
            if (_owner.Session is not { IsReadOnly: false } session || !_owner.TryCommitInput() ||
                _plan is not { CanApply: true } plan || !plan.BelongsTo(session)) return;
            try
            {
                var edit = new EditCommand(Guid.NewGuid(), plan.DocumentId, plan.Revision, "local",
                    new CleanPresentation(plan.Operations), "Desktop");
                var result = session.Execute(edit);
                if (result.Changed) Reset($"已应用 {plan.Changes.Length:N0} 项 · 可撤销。");
            }
            catch (EditConflictException) { Reset("文稿已更改，请重新检查。"); }
            catch (Exception error) { _owner.Report?.Invoke(error.Message); }
        }

        private ReviewRow[] MakeRows(IEnumerable<SlideInspectionFinding> findings)
        {
            if (_owner._document is not { } deck) return [];
            var slideNumbers = deck.Slides.Select((slide, index) => (slide.Id, Number: index + 1)).ToDictionary(item => item.Id, item => item.Number);
            return findings.Select(finding =>
            {
                int number = finding.SlideId is { } id ? slideNumbers.GetValueOrDefault(id) : 0;
                return new ReviewRow(finding, number, new WorksCommand(() => Jump(finding), () => number > 0));
            }).ToArray();
        }

        private void Jump(SlideInspectionFinding finding)
        {
            if (finding.SlideId is not { } id || !_owner.TryCommitInput()) return;
            _owner.Select(id);
            if (finding.ObjectId is { } objectId && _owner.CurrentSlide is { } current && current.Id == id &&
                current.Objects.Any(item => item.Id == objectId))
            {
                _owner._picked = objectId;
                _owner.UpdateStage(refreshThumbnails: false);
            }
        }

        public sealed class ReviewRow(SlideInspectionFinding finding, int number, WorksCommand jump)
        {
            public string Title => finding.Kind switch
            {
                SlideInspectionKind.OutsideSlide => "越界对象", SlideInspectionKind.FontSubstitution => "字体与字符",
                SlideInspectionKind.LowImageResolution => "图片分辨率", SlideInspectionKind.UnusedImage => "未用图片",
                SlideInspectionKind.UnusedSourceMaster => "源文件未用母版", _ => "外部放映动作"
            };
            public string Location => number > 0 ? $"第 {number} 张" : "";
            public string Detail => finding.Detail;
            public Visibility JumpVisibility => UiState.Visible(number > 0);
            public WorksCommand Jump => jump;
        }
    }
}
