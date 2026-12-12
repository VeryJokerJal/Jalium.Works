using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Sdk.UI;
using static Jalium.Works.Sdk.UI.UiState;

namespace Jalium.Works.Project;

public sealed partial class ProjectWorkspace
{
    /// <summary>Review an external plan without replacing or mutating the active session.</summary>
    public Task PreviewMigrationAsync(string path, CancellationToken token = default) =>
        view.PreviewAsync(path, token);

    public ProjectMigration? PendingMigration => view.Migration;
    private sealed record ReviewLine(string Location, string Title, string Detail, string Badge,
        Visibility Warning, Visibility Info);

    private sealed partial class View
    {
        private int reviewPage;
        private bool reviewTasks;
        private const int ReviewPageSize = 40;
        public ProjectMigration? Migration { get; private set; }
        public Visibility EditorVisibility => Visible(Migration is null);
        public Visibility ReviewVisibility => Visible(Migration is not null);
        public Visibility SaveVisibility => Visible(Migration?.CanSave == true);
        public string ImportFile { get; private set; } = "";
        public string ReviewHeading => Migration?.Schedule?.Plan.Name ?? "无法生成计划";
        public string ReviewCounts => Migration?.Schedule is { } s
            ? $"{s.Rows.Length} 项任务     {s.Plan.Links.Length} 条依赖     {s.Plan.Resources.Length} 项资源     {s.Plan.Baselines.Length} 条基线"
            : "当前计划和源文件均保持原样，请先处理以下问题。";
        public string ReviewIssues => $"迁移明细   {Migration?.Issues.Length ?? 0}";
        public string ReviewWarnings => Migration is { CanSave: true } result
            ? result.Issues.Count(i => i.Severity == MigrationSeverity.Loss) is int losses and > 0
                ? $"有 {losses} 项内容未完整保留" : "请核对日期和分配"
            : "导入已停止";
        public bool ShowChecks => !reviewTasks;
        public bool ShowRows => reviewTasks;
        public ReviewLine[] ReviewLines { get; private set; } = [];
        private int ReviewCount => (reviewTasks ? Migration?.Schedule?.Rows.Length : Migration?.Issues.Length) ?? 0;
        public bool PreviousEnabled => reviewPage > 0;
        public bool NextEnabled => (reviewPage + 1) * ReviewPageSize < ReviewCount;
        public string ReviewPages => $"{reviewPage + 1} / {Math.Max(1, (ReviewCount + ReviewPageSize - 1) / ReviewPageSize)}";
        public WorksCommand ImportProject => new(PickImport);
        public WorksCommand DismissReview => new(() => { if (!Busy) SetMigration(null, ""); });
        public WorksCommand ExportReport => new(() => ExportReview(true));
        public WorksCommand SaveMigration => new(() => ExportReview(false));
        public WorksCommand CheckIssues => new(() => ShowReview(false, 0));
        public WorksCommand ReviewSchedule => new(() => ShowReview(true, 0));
        public WorksCommand PreviousReview => new(() => ShowReview(reviewTasks, reviewPage - 1));
        public WorksCommand NextReview => new(() => ShowReview(reviewTasks, reviewPage + 1));

        private void SetMigration(ProjectMigration? migration, string file)
        {
            if (migration is null && Migration is null) return;
            Migration = migration;
            ImportFile = file;
            ShowReview(false, 0);
            NotifyMany(nameof(ImportFile), nameof(ReviewHeading), nameof(ReviewCounts), nameof(ReviewIssues),
                nameof(ReviewWarnings), nameof(SaveVisibility), nameof(ReviewVisibility), nameof(EditorVisibility));
        }

        private void ShowReview(bool tasks, int pageIndex)
        {
            reviewTasks = tasks && Migration?.Schedule is not null;
            reviewPage = Math.Clamp(pageIndex, 0, Math.Max(0, (ReviewCount - 1) / ReviewPageSize));
            int skip = reviewPage * ReviewPageSize;
            ReviewLines = Migration is not { } report ? [] : reviewTasks
                ? [.. report.Schedule!.Rows.Skip(skip).Take(ReviewPageSize).Select(r =>
                    new ReviewLine(r.Outline, r.Task.Name, $"{r.Start:yyyy.MM.dd} — {r.Finish:yyyy.MM.dd}    ·    {r.Progress:0}% 已完成",
                        r.Summary ? "摘要" : r.Duration == 0 ? "里程碑" : $"{r.Duration} 天", Visibility.Collapsed, Visibility.Visible))]
                : [.. report.Issues.Skip(skip).Take(ReviewPageSize).Select(i =>
                    new ReviewLine(i.Location, i.Field, i.Message, i.Severity switch
                    {
                        MigrationSeverity.Blocked => "已阻止", MigrationSeverity.Loss => "有损失", _ => "提示"
                    }, Visible(i.Severity != MigrationSeverity.Notice), Visible(i.Severity == MigrationSeverity.Notice)))];
            NotifyMany(nameof(ReviewLines), nameof(ReviewPages), nameof(PreviousEnabled), nameof(NextEnabled),
                nameof(ShowChecks), nameof(ShowRows));
            if (owner.GetTemplateChild("PART_ReviewScroll") is ScrollViewer scroll) scroll.ScrollToVerticalOffset(0);
        }

        public async Task PreviewAsync(string path, CancellationToken cancellation)
        {
            if (!CanSwitch()) throw new InvalidOperationException("请先应用或取消当前编辑。");
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, token);
            Busy = true;
            Message = "正在检查源文件…";
            Notify(nameof(Ready));
            try
            {
                var result = await ProjectSdk.PreviewMigrationAsync(path, linked.Token);
                linked.Token.ThrowIfCancellationRequested();
                SetMigration(result, Path.GetFileName(path));
                Message = "预览不会修改源文件或当前计划。";
            }
            catch (OperationCanceledException) { Message = "已取消检查"; throw; }
            catch (Exception error) when (IsPlanError(error)) { Message = error.Message; throw; }
            finally { Busy = false; Notify(nameof(Ready)); }
        }

        private async void PickImport()
        {
            if (!CanSwitch() || Window.GetWindow(owner) is not { } window) return;
            try
            {
                var picker = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "检查外部计划", Filter = "计划文件|*.xml;*.json;*.mpp|Project XML|*.xml|Planner JSON|*.json|Project 二进制文件（仅检查格式）|*.mpp"
                };
                if (picker.ShowDialog(window) == true) await PreviewAsync(picker.FileName, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (IsPlanError(error)) { Message = error.Message; }
        }

        private async void ExportReview(bool reportOnly)
        {
            if (!Ready || Migration is not { } migration || Window.GetWindow(owner) is not { } window) return;
            try
            {
                var picker = new Microsoft.Win32.SaveFileDialog
                {
                    Title = reportOnly ? "保存迁移报告" : "另存为新计划",
                    Filter = reportOnly ? "文本报告|*.txt" : "项目计划|*.jplan",
                    DefaultExt = reportOnly ? ".txt" : ".jplan",
                    FileName = reportOnly ? "迁移报告.txt" : "迁移后的计划.jplan"
                };
                if (picker.ShowDialog(window) != true || Migration != migration || !Ready) return;
                Busy = true;
                Notify(nameof(Ready));
                if (reportOnly) await migration.SaveReportAsync(picker.FileName, token);
                else await migration.SaveCopyAsync(picker.FileName, token);
                Message = reportOnly ? $"报告已保存 · {Path.GetFileName(picker.FileName)}"
                    : $"已另存 {Path.GetFileName(picker.FileName)}，可通过“打开”继续编辑。";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (IsPlanError(error)) { Message = error.Message; }
            finally { Busy = false; Notify(nameof(Ready)); }
        }
    }
}
