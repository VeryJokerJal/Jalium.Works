using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Sdk.UI;
using static Jalium.Works.Sdk.UI.UiState;

namespace Jalium.Works.Project;

public sealed partial class ProjectWorkspace
{
    private sealed record CheckView(string Text, string Icon, bool Done, string ToggleLabel, string RemoveLabel,
        WorksCommand Toggle, WorksCommand Remove);
    private sealed record FileView(string Name, string SaveLabel, string RemoveLabel, WorksCommand Save, WorksCommand Remove);

    private sealed partial class View
    {
        private ImmutableArray<ProjectCheck> checks = [];
        private ImmutableArray<ProjectAttachment> attachments = [];
        private Guid? assignedSprint;
        public CheckView[] CheckRows { get; private set; } = [];
        public FileView[] FileRows { get; private set; } = [];
        public string Labels { get => Read(); set => Edit(value); }
        public string CardNotes { get => Read(); set => Edit(value); }
        public string NewCheck { get => Read(); set => Edit(value); }
        public string GroupName { get => Read(); set => Edit(value); }
        public string SprintStart { get => Read(); set => Edit(value); }
        public string SprintFinish { get => Read(); set => Edit(value); }
        public string AssignedSprint => Session?.Current.Plan.Sprints.FirstOrDefault(s => s.Id == assignedSprint)?.Name ?? "未安排";
        public string CheckHeading => $"检查清单   {checks.Count(c => c.Completed)} / {checks.Length}";
        public string LaneName => Session?.Current.Plan.Buckets.FirstOrDefault(b => b.Id == Current?.Task.Card.BucketId)?.Name ?? ProjectSdk.InboxName;
        public string StatusLabel => Progress switch { "100" => "已完成", "0" or "" => "未开始", _ => "进行中" };

        public WorksCommand MoveLeft => new(() => Nudge(-1, 0));
        public WorksCommand MoveRight => new(() => Nudge(1, 0));
        public WorksCommand MoveUp => new(() => Nudge(0, -1));
        public WorksCommand MoveDown => new(() => Nudge(0, 1));
        public WorksCommand ChangeSprint => new(() =>
        {
            if (!Ready || Plan.Sprints.IsEmpty) { Message = "请先创建冲刺。"; return; }
            assignedSprint = CycleSprint(assignedSprint);
            MarkDirty();
            Notify(nameof(AssignedSprint));
        });
        public WorksCommand ChangeStatus => new(() => Progress = StatusLabel switch
            { "未开始" => "50", "进行中" => "100", _ => "0" });
        public WorksCommand AddCheck => new(() =>
        {
            if (!Ready || string.IsNullOrWhiteSpace(NewCheck)) return;
            if (checks.Length >= 100) { Message = "每项任务最多支持 100 个检查项。"; return; }
            checks = checks.Add(new(Guid.NewGuid(), NewCheck.Trim()));
            NewCheck = "";
            RefreshDetails();
        });
        public WorksCommand AddFile => new(PickAttachment);

        private void FillBoardFields()
        {
            if (!BoardCurrent || Session is null) return;
            var sprint = tool == BoardTool.Sprint ? Plan.Sprints.FirstOrDefault(s => s.Id == editingId) : null;
            GroupName = tool == BoardTool.Bucket ? Plan.Buckets.FirstOrDefault(b => b.Id == editingId)?.Name ?? "" : sprint?.Name ?? "";
            SprintStart = Date(sprint?.Start ?? Plan.Start);
            SprintFinish = Date(sprint?.Finish ?? Plan.Start.AddDays(13));
            var card = Current?.Task.Card ?? new();
            assignedSprint = card.SprintId;
            Labels = string.Join(", ", card.Labels);
            CardNotes = card.Notes;
            NewCheck = "";
            checks = card.Checklist;
            attachments = card.Attachments;
            RefreshDetails();
            NotifyMany(nameof(AssignedSprint), nameof(LaneName));
        }

        private void RefreshDetails()
        {
            CheckRows = [.. checks.Select(item => new CheckView(item.Text, item.Completed ? "\uE73E" : "\uE739",
                item.Completed, $"切换检查项 {item.Text}", $"移除检查项 {item.Text}", new(() =>
                {
                    if (!Ready || !checks.Contains(item)) return;
                    checks = checks.Replace(item, item with { Completed = !item.Completed });
                    MarkDirty();
                    RefreshDetails();
                }), new(() =>
                {
                    if (!Ready) return;
                    checks = checks.Remove(item);
                    MarkDirty();
                    RefreshDetails();
                })))];
            FileRows = [.. attachments.Select(file => new FileView(file.Name, $"另存附件 {file.Name}", $"移除附件 {file.Name}",
                new(() => ExportAttachment(file)), new(() =>
                {
                    if (!Ready) return;
                    attachments = attachments.Remove(file);
                    MarkDirty();
                    RefreshDetails();
                })))];
            NotifyMany(nameof(CheckRows), nameof(FileRows), nameof(CheckHeading));
        }

        private async void PickAttachment()
        {
            if (!Ready || Window.GetWindow(owner) is not { } window || Current is not { } task) return;
            if (attachments.Length >= 12) { Message = "每项任务最多支持 12 个附件。"; return; }
            try
            {
                var dialog = new Microsoft.Win32.OpenFileDialog { Title = "添加到任务附件", Filter = "所有文件|*.*" };
                if (dialog.ShowDialog(window) != true) return;
                var plan = Plan;
                var file = await ProjectAttachment.ReadAsync(dialog.FileName, token);
                if (token.IsCancellationRequested || !Ready || !ReferenceEquals(Plan, plan) || !BoardCurrent ||
                    Current?.Task.Id != task.Task.Id || tool != BoardTool.Card || settings) return;
                attachments = attachments.Add(file);
                MarkDirty();
                RefreshDetails();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (IsPlanError(error)) { Message = error.Message; }
        }

        private async void ExportAttachment(ProjectAttachment file)
        {
            if (!Ready || Window.GetWindow(owner) is not { } window) return;
            try
            {
                var picker = new Microsoft.Win32.SaveFileDialog { Title = "另存附件副本", FileName = file.Name, Filter = "所有文件|*.*" };
                if (picker.ShowDialog(window) != true) return;
                await file.SaveCopyAsync(picker.FileName, token);
                Message = $"已保存附件副本 · {Path.GetFileName(picker.FileName)}";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (IsPlanError(error)) { Message = error.Message; }
        }

        private ProjectTask ReadCard(ProjectTask task) => task with
        {
            Card = task.Card with
            {
                Labels = [.. Split(Labels)], Notes = CardNotes, SprintId = assignedSprint, Attachments = attachments,
                Checklist = string.IsNullOrWhiteSpace(NewCheck) ? checks : checks.Add(new(Guid.NewGuid(), NewCheck.Trim()))
            }
        };

        private Task<ProjectSchedule> CommitBoardTool()
        {
            var id = editingId ?? Guid.NewGuid();
            if (tool == BoardTool.Bucket)
            {
                var existing = Plan.Buckets.FirstOrDefault(b => b.Id == id);
                var changed = new ProjectBucket(id, GroupName.Trim());
                return Session!.ApplyAsync(Plan with
                {
                    Buckets = existing is null ? Plan.Buckets.Add(changed) : Plan.Buckets.Replace(existing, changed)
                }, token);
            }
            if (tool != BoardTool.Sprint) throw new InvalidOperationException("请选择分组或冲刺。");
            var old = Plan.Sprints.FirstOrDefault(s => s.Id == id);
            var next = new ProjectSprint(id, GroupName.Trim(),
                ParseDate(SprintStart, "冲刺开始") ?? throw new InvalidDataException("请填写冲刺开始日期。"),
                ParseDate(SprintFinish, "冲刺结束") ?? throw new InvalidDataException("请填写冲刺结束日期。"));
            return Session!.ApplyAsync(Plan with
            {
                Sprints = old is null ? Plan.Sprints.Add(next) : Plan.Sprints.Replace(old, next)
            }, token);
        }
    }
}
