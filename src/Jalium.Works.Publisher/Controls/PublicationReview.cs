using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Media.Imaging;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Publisher;

public sealed partial class PublisherWorkspace
{
    public PublicationMigration? Migration => _view.Migration;
    public Func<CancellationToken, Task<PublicationMigration?>>? OpenMigration { get; set; }
    public Func<PublicationMigration, CancellationToken, Task<bool>>? SaveMigrationReport { get; set; }
    public Func<PublicationMigration, CancellationToken, Task<bool>>? ExportMigrationPdf { get; set; }
    public Action<PresentationDocument>? CreateMigrationCopy { get; set; }

    /// <summary>Temporarily shows the original thumbnail, reconstructed pages and loss report over the current draft.</summary>
    public void ShowMigration(PublicationMigration migration)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(migration);
        if (_view.Busy || _view.Pending is not null) throw new InvalidOperationException("请先完成当前的文件操作。");
        _view.Review(migration);
    }

    private sealed record ReviewItem(string Label, string Message, string Help, WorksCommand Show, string Action);

    private sealed partial class View
    {
        private readonly LatestUiRequest _reviewRequest = new();
        private bool _checking, _original, _reviewLoading, _accepted, _viewReady;
        private int _reviewPage, _reportStart;
        private bool _onlyOmitted;
        private PublicationImportIssue? _detail;
        private ImmutableArray<PublicationImportIssue> Entries => Migration is null ? [] : _onlyOmitted ? Migration.Omitted : Migration.Issues;
        public Visibility OmittedVisibility => UiState.Visible(Migration is { CanExport: true, Omitted.Length: > 0 });
        public string OmittedLabel => $"只看未恢复项  ({Migration?.Omitted.Length ?? 0})";
        public bool OnlyOmitted
        {
            get => _onlyOmitted;
            set
            {
                if (!Reviewing || !Set(ref _onlyOmitted, value)) return;
                SetReportStart(0);
            }
        }

        private string _reviewNote = "";
        private const int ItemsPerGroup = 6;
        internal PublicationMigration? Migration { get; private set; }
        public WorksCommand Import { get; }
        public WorksCommand Leave { get; }
        public WorksCommand Report { get; }
        public WorksCommand Convert { get; }
        public WorksCommand PrintCopy { get; }
        public WorksCommand Inspect { get; }
        public WorksCommand Compare { get; }
        public WorksCommand PrevSheet { get; }
        public WorksCommand NextSheet { get; }
        public WorksCommand PrevGroup { get; }
        public WorksCommand NextGroup { get; }
        public BitmapImage? ReviewImage { get; private set; }
        public ReviewItem[] ReviewItems { get; private set; } = [];
        public string ReviewNote => _reviewNote;
        public string InspectLabel => _checking ? "预览" : "核对";
        public string CompareLabel => _detail is not null ? Migration?.CanExport == true ? $"查看第 {_reviewPage} 页" : "返回" :
            _original ? "查看重建页" : "原文件缩略图";
        public string ReviewTitle => _detail is not null ? $"{_detail.Location} · 内嵌图，仅供参考" : _original ? "原文件缩略图   ·   仅供参考" :
            Migration?.PageCount > 0 ? "迁移副本预览" : "原文件";
        public string ReviewPosition => _detail is not null ? "内嵌图" : _original ? "原图" : Migration?.PageCount > 0 ? $"{_reviewPage}  /  {Migration.PageCount}" : "—";
        public string ReviewSummary => Migration is not { } plan ? "" : plan.CanExport
            ? $"重建 {plan.PageCount} 页 · {plan.TextBoxCount} 个文字框 · {plan.PictureCount} 张插图" +
                (plan.TableCount == 0 ? "" : $" · {plan.TableCount} 个表格")
            : "无法生成可编辑副本或 PDF";
        public string ReviewCategory => Migration?.CanExport == true ? "逐项核对" : "无法迁移";
        public string ReviewWarning => Migration switch
        {
            { CanExport: false } => "请核对下方原因。可以保存报告，原文件不会被修改。",
            { } plan when plan.Issues.Any(issue => issue.Code == "PUB-ORDER") =>
                "正文已按存储顺序重排，可能包含原先不显示的文字。分享前请逐页检查。",
            _ => "版面可能有变化。请核对文字、图片和页数，原文件不会被修改。"
        };
        public string ReportPosition => !Entries.IsEmpty
            ? $"{_reportStart + 1} – {_reportStart + ReviewItems.Length}  /  {Entries.Length}" : "";
        public string Placeholder => _reviewLoading ? "正在生成预览…" : "没有可用的预览";
        public string ReviewAction => _compact ? "创建副本" : "创建可编辑副本";
        public string ReportAction => _compact ? "存报告" : "保存报告";
        public Visibility ReviewVisibility => UiState.Visible(Migration is not null);
        public Visibility DraftVisibility => UiState.Visible(Migration is null);
        public Visibility ReviewNoteVisibility => UiState.Visible(_reviewNote.Length > 0);
        public Visibility ReviewBoardVisibility => UiState.Visible(!_compact || !_checking);
        public Visibility ReviewPanelVisibility => UiState.Visible(!_compact || _checking);
        public Visibility ReviewAcceptVisibility => UiState.Visible(Migration?.CanExport == true);
        public Visibility ReportGroupVisibility => UiState.Visible(Entries.Length > ItemsPerGroup);
        public Visibility SheetBarVisibility => UiState.Visible(_detail is not null || Migration?.CanExport == true);
        public Visibility CompareVisibility => UiState.Visible(CanCompare);
        private bool CanCompare => _detail is not null || Migration is { OriginalThumbnail: not null, PageCount: > 0 };
        public Visibility ReviewImageVisibility => UiState.Visible(ReviewImage is not null);
        public Visibility ReviewEmptyVisibility => UiState.Visible(ReviewImage is null);
        public bool Accepted
        {
            get => _accepted;
            set
            {
                if (Busy || Migration?.CanExport != true || !Set(ref _accepted, value)) return;
                Convert.Requery(); PrintCopy.Requery();
            }
        }

        public bool Reviewing => !Busy && Migration is not null;
        private bool CanConvert => Reviewing && _viewReady && !_reviewLoading && Migration!.CanExport &&
            (_accepted || !Migration.RequiresConfirmation);

        private async Task ImportAsync()
        {
            if (!Editable || _owner.OpenMigration is not { } open) return;
            PublicationMigration? plan = null;
            if (await WithFileAsync(async token => (plan = await open(token)) is not null) && plan is not null)
                Review(plan);
        }

        internal void Review(PublicationMigration? plan)
        {
            _reviewRequest.Cancel();
            Migration = plan;
            _accepted = _viewReady = _checking = _reviewLoading = false;
            _detail = null;
            _original = plan is { PageCount: 0, OriginalThumbnail: not null };
            _checking = _compact && plan is { PageCount: 0, OriginalThumbnail: null };
            Notify(nameof(ReviewWarning)); Notify(nameof(InspectLabel));
            _reviewPage = 1;
            ReviewMessage("");
            _onlyOmitted = false;
            Notify(nameof(OnlyOmitted)); Notify(nameof(OmittedLabel)); Notify(nameof(OmittedVisibility));
            SetReportStart(0);
            SwapReview(null);
            Notify(nameof(Accepted)); Notify(nameof(ReviewSummary)); Notify(nameof(ReviewCategory));
            Notify(nameof(ReviewVisibility)); Notify(nameof(DraftVisibility)); Notify(nameof(ReviewAcceptVisibility));
            Notify(nameof(ReportGroupVisibility)); Notify(nameof(CompareVisibility));
            UpdateCommands();
            if (plan is not null)
            {
                _owner.FocusPart("PART_Leave");
                _ = ShowReviewAsync();
            }
            else
            {
                _owner.FocusPart(_compact && !_editing ? "PART_Position" : "PART_Import");
                Fit();
            }
        }

        private void SetReportStart(int index)
        {
            _reportStart = index;
            ReviewItems = Migration is not { } plan ? [] :
                [.. Entries.Skip(index).Take(ItemsPerGroup).Select(issue =>
                {
                    string label = issue.Page is int page ? $"第 {page} 页 · {issue.Location}" : issue.Location;
                    bool canLocate = issue.Page is > 0 && issue.Page <= plan.PageCount;
                    if (issue.IsOmitted && canLocate) label = "未恢复 · " + label;
                    string action = issue.Preview is not null ? "看图" : canLocate ? "定位" : issue.Severity == PublicationImportSeverity.Blocked ? "阻止" : "说明";
                    return new ReviewItem(label, issue.Message, issue.Code,
                        new WorksCommand(() => Locate(issue.Page ?? 1, issue.Preview is null ? null : issue),
                            () => Reviewing && (canLocate || issue.Preview is not null) &&
                            ReferenceEquals(plan, Migration)), action);
                })];
            Notify(nameof(ReviewItems)); Notify(nameof(ReportPosition)); Notify(nameof(ReportGroupVisibility));
            PrevGroup.Requery(); NextGroup.Requery();
            (_owner.GetTemplateChild("PART_ReportScroll") as ScrollViewer)?.ScrollToVerticalOffset(0);
        }

        private void MoveGroup(int offset)
        {
            bool forward = offset > 0;
            bool focused = (_owner.GetTemplateChild(forward ? "PART_NextGroup" : "PART_PrevGroup") as Control)?.IsKeyboardFocused == true;
            SetReportStart(_reportStart + offset);
            if (focused && !(forward ? NextGroup : PrevGroup).CanExecute(null))
                _owner.FocusPart(forward ? "PART_PrevGroup" : "PART_NextGroup");
        }

        private void CheckPane(bool checking)
        {
            _checking = checking;
            Notify(nameof(InspectLabel)); Notify(nameof(ReviewPanelVisibility)); Notify(nameof(ReviewBoardVisibility));
            _owner.FocusPart(Migration?.CanExport == true
                ? _checking ? "PART_AcceptReport" : "PART_Sheet"
                : _checking && _owner.SaveMigrationReport is not null ? "PART_Report" : "PART_Leave");
        }

        private void SwitchComparison()
        {
            _original = _detail is null ? !_original : Migration?.PageCount == 0;
            _detail = null;
            if (_compact && Migration?.PageCount == 0) CheckPane(true);
            _ = ShowReviewAsync();
        }

        private void Locate(int page, PublicationImportIssue? detail = null)
        {
            if (!Reviewing || page < 1 || page > Migration!.PageCount && detail is null) return;
            _detail = detail;
            _reviewPage = page;
            _original = false;
            if (_compact) CheckPane(false);
            _ = ShowReviewAsync();
        }

        private void ReviewMessage(string value)
        {
            Set(ref _reviewNote, value, nameof(ReviewNote));
            Notify(nameof(ReviewNoteVisibility));
        }

        private void SwapReview(BitmapImage? image)
        {
            var prior = ReviewImage;
            ReviewImage = image;
            Notify(nameof(ReviewImage)); Notify(nameof(ReviewImageVisibility)); Notify(nameof(ReviewEmptyVisibility));
            prior?.Dispose();
        }

        private async Task ShowReviewAsync()
        {
            using var work = _reviewRequest.Begin();
            if (work is null || Migration is not { } plan) return;
            _reviewLoading = true;
            ReviewMessage("");
            SwapReview(null);
            RefreshReview();
            try
            {
                bool thumbnail = _original || _detail is not null;
                RasterAsset? picture = _detail?.Preview ?? plan.OriginalThumbnail;
                if (!thumbnail && plan.Document is { } document)
                {
                    double dpi = Math.Clamp(72 * 1350 / Math.Max(document.Width, document.Height), 36, 240);
                    using var bytes = new MemoryStream();
                    await plan.RenderPreviewAsync(bytes, _reviewPage, dpi, work.Token);
                    if (!work.IsCurrent) return;
                    picture = RasterAsset.Read(bytes.GetBuffer().AsSpan(0, (int)bytes.Length));
                }
                if (picture is null) return;
                var pixels = await Task.Run(() => RasterAssetDecoder.Decode(picture), work.Token);
                if (!work.IsCurrent) return;
                SwapReview(ScreenImage(pixels));
                if (!thumbnail) _viewReady = true;
            }
            catch (OperationCanceledException) when (!work.IsCurrent) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (!work.IsCurrent) return;
                _viewReady = false;
                ReviewMessage("此页暂时无法预览，可保存报告查看迁移限制。");
            }
            finally
            {
                if (work.IsCurrent)
                {
                    _reviewLoading = false;
                    RefreshReview();
                }
            }
        }

        private static BitmapImage ScreenImage(DecodedRaster pixels) =>
            BitmapImage.FromDecodedImage(new DecodedImage(pixels.Pixels, pixels.Width, pixels.Height,
                pixels.Width * 4, NativePixelFormat.Rgba8));

        private void ConvertFile()
        {
            if (!CanConvert || Migration is not { } plan || _owner.CreateMigrationCopy is not { } create) return;
            try { create(plan.CreatePresentation(_accepted)); }
            catch (Exception error) when (error is not OutOfMemoryException) { ReviewMessage(error.Message); }
        }

        private async Task SaveReviewAsync(bool pdf)
        {
            if (!Reviewing || pdf && !CanConvert || Migration is not { } plan) return;
            var write = pdf ? _owner.ExportMigrationPdf : _owner.SaveMigrationReport;
            if (write is null) return;
            ReviewMessage("");
            if (await WithFileAsync(token => write(plan, token)))
                ReviewMessage(pdf ? "已保存迁移副本的 PDF。" : "已保存迁移报告。");
        }

        private void RefreshReview()
        {
            Import.Requery(); Leave.Requery(); Inspect.Requery(); Report.Requery(); Compare.Requery();
            PrintCopy.Requery(); Convert.Requery(); PrevSheet.Requery(); NextSheet.Requery();
            PrevGroup.Requery(); NextGroup.Requery();
            Notify(nameof(CompareVisibility)); Notify(nameof(SheetBarVisibility));
            Notify(nameof(CompareLabel)); Notify(nameof(ReviewTitle)); Notify(nameof(ReviewPosition));
            Notify(nameof(ReviewAction)); Notify(nameof(ReportAction)); Notify(nameof(Placeholder)); Notify(nameof(Reviewing));
            Notify(nameof(ReviewPanelVisibility)); Notify(nameof(ReviewBoardVisibility));
        }
    }
}
