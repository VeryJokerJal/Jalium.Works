using System.Collections.Immutable;
using Jalium.UI;
using Jalium.Works.Sdk.UI;
using static Jalium.Works.Sdk.UI.UiState;

namespace Jalium.Works.Project;

public sealed partial class ProjectWorkspace
{
    private enum BoardTool { Card, Bucket, Sprint, Activity }
    private sealed record CardView(Guid Id, string Name, string Accessible, string Label, string Owners, string Schedule,
        string State, string Sprint, string Checklist, string Files, string Outline, bool Selected,
        double DoneWidth, Visibility Complete, Visibility InProgress, Visibility Warning, Visibility HasChecklist,
        Visibility HasFiles, Visibility HasSprint, WorksCommand Open);
    private sealed record LaneView(Guid? Id, string Title, string Amount, string AddName, string EditName,
        double Width, Visibility Editable, Visibility NoItems, Visibility More, CardView[] Items,
        WorksCommand Create, WorksCommand Edit, WorksCommand Expand);
    private sealed record ActivityView(string Title, string Detail, string Caption);
    private sealed record SprintView(string Title, string Dates, WorksCommand Edit);

    private sealed partial class View
    {
        private readonly ProjectWorkspace owner;
        private BoardTool tool;
        private bool requestBoard;
        private Guid? editingId, sprintFilter;
        private string boardSearch = "";
        private double boardWidth = 930;
        private const int Batch = 24;
        private readonly Dictionary<Guid, int> shown = [];
        public bool BoardCurrent => mode == 3;
        public bool BoardCanMove => BoardCurrent && Ready && !Dirty;
        public Visibility BoardPanel => Visible(BoardCurrent);
        public Visibility SchedulePanel => Visible(!PortfolioCurrent && !BoardCurrent);
        public Visibility BoardEditor => Visible(BoardCurrent && !settings && tool == BoardTool.Card && Current is not null);
        public Visibility BoardSetup => Visible(BoardCurrent && !settings && tool is BoardTool.Bucket or BoardTool.Sprint);
        public Visibility SprintEditor => Visible(tool == BoardTool.Sprint);
        public Visibility BoardRemove => Visible(editingId is not null);
        public Visibility BoardLog => Visible(BoardCurrent && tool == BoardTool.Activity && !settings);
        public Visibility EditActions => Visible(!PortfolioCurrent && tool != BoardTool.Activity);
        public Visibility NoActivity => Visible(Activities.Length == 0);
        public Visibility SampleAvailable => Visible(Session is not null && Plan.Buckets.IsEmpty && Plan.Sprints.IsEmpty &&
            Plan.Resources.IsEmpty && Plan.Baselines.IsEmpty);
        public string BoardHeading => tool switch
        {
            BoardTool.Bucket => editingId.HasValue ? "编辑分组" : "新建分组",
            BoardTool.Sprint => editingId.HasValue ? "编辑冲刺" : "新建冲刺",
            BoardTool.Activity => "看板动态",
            _ => $"任务卡片   {Current?.Outline}"
        };
        public string GroupLabel => tool == BoardTool.Sprint ? "冲刺名称" : "分组名称";
        public string RemoveTitle => tool == BoardTool.Sprint ? "移除冲刺，保留任务" : "移回未分组并移除分组";
        public string FilterLabel => Session?.Current.Plan.Sprints.FirstOrDefault(s => s.Id == sprintFilter)?.Name ?? "全部冲刺";
        public string BoardSearch
        {
            get => boardSearch;
            set
            {
                if (Set(ref boardSearch, value ?? ""))
                {
                    shown.Clear();
                    RebuildLanes();
                }
            }
        }

        public LaneView[] Lanes { get; private set; } = [];
        public ActivityView[] Activities { get; private set; } = [];
        public SprintView[] SprintChoices { get; private set; } = [];
        public string BoardCount { get; private set; } = "";
        public WorksCommand ShowBoard => new(OpenBoard);
        public WorksCommand NextSprint => new(() =>
        {
            if (!CanSwitch()) return;
            sprintFilter = CycleSprint(sprintFilter);
            shown.Clear();
            Notify(nameof(FilterLabel));
            RebuildLanes();
        });
        public WorksCommand NewBucket => new(() => EditGroup(BoardTool.Bucket, null));
        public WorksCommand NewSprint => new(() => EditGroup(BoardTool.Sprint, null));
        public WorksCommand ShowActivity => new(() => EditGroup(tool == BoardTool.Activity ? BoardTool.Card : BoardTool.Activity, null));
        public WorksCommand RemoveGroup => new(() => Run(() =>
        {
            if (editingId is not { } id) throw new InvalidOperationException("请先选择分组或冲刺。");
            return Session!.ApplyAsync(tool == BoardTool.Sprint ? ProjectSdk.RemoveSprint(Plan, id)
                : ProjectSdk.RemoveBucket(Schedule, id), token);
        }));

        public void OpenBoard()
        {
            if (Session is null) { requestBoard = true; return; }
            Switch(3);
        }

        private void ResetBoard()
        {
            sprintFilter = editingId = null;
            tool = BoardTool.Card;
            boardSearch = "";
            shown.Clear();
            Notify(nameof(BoardSearch));
        }

        private void EditGroup(BoardTool next, Guid? id)
        {
            if (!CanSwitch()) return;
            tool = next;
            editingId = id;
            settings = next == BoardTool.Card && selected is null;
            Refresh("");
        }

        private Guid? CycleSprint(Guid? id)
        {
            if (Plan.Sprints.IsEmpty) { Message = "请先创建冲刺。"; return null; }
            var next = Plan.Sprints.TakeWhile(s => s.Id != id).Count();
            return id is null ? Plan.Sprints[0].Id : next + 1 < Plan.Sprints.Length ? Plan.Sprints[next + 1].Id : null;
        }

        public void ResizeBoard(double width)
        {
            if (!double.IsFinite(width) || width < 100 || Math.Abs(boardWidth - width) < 2) return;
            boardWidth = width;
            RebuildLanes();
        }

        private void RevealTask(ProjectSchedule result, Guid taskId)
        {
            var bucket = ProjectSdk.Board(result).FirstOrDefault(l => l.Items.Any(i => i.Task.Id == taskId));
            if (bucket is null) return;
            int index = bucket.Items.TakeWhile(i => i.Task.Id != taskId).Count();
            if (index >= Batch) shown[bucket.Id ?? Guid.Empty] = index + Batch;
        }

        private void UpdateBoard()
        {
            if (BoardCurrent && Session is not null)
            {
                if (sprintFilter is { } sprint && !Plan.Sprints.Any(s => s.Id == sprint)) sprintFilter = null;
                RebuildLanes();
                SprintChoices = [.. Plan.Sprints.Select(s => new SprintView(s.Name,
                    $"{s.Start:yyyy.MM.dd} — {s.Finish:yyyy.MM.dd}", new(() => EditGroup(BoardTool.Sprint, s.Id))))];
                Activities = tool == BoardTool.Activity
                    ? [.. Plan.BoardHistory.Reverse().Take(100).Select(Activity)] : [];
            }
            NotifyMany(nameof(BoardCurrent), nameof(BoardPanel), nameof(SchedulePanel), nameof(BoardEditor),
                nameof(BoardSetup), nameof(SprintEditor), nameof(BoardRemove), nameof(BoardLog), nameof(Activities),
                nameof(NoActivity), nameof(EditActions), nameof(SampleAvailable), nameof(GroupLabel), nameof(RemoveTitle),
                nameof(SprintChoices), nameof(FilterLabel));
        }

        private static ActivityView Activity(BoardActivity entry)
        {
            var changes = new List<string>();
            if (entry.Change.HasFlag(BoardChange.Moved))
                changes.Add($"{entry.From} · {entry.FromIndex + 1} → {entry.To} · {entry.ToIndex + 1}");
            if (entry.Change.HasFlag(BoardChange.Created)) changes.Add("新增任务");
            if (entry.Change.HasFlag(BoardChange.Removed)) changes.Add("移除任务");
            if (entry.Change.HasFlag(BoardChange.Reassigned)) changes.Add("变更指派");
            if (entry.Change.HasFlag(BoardChange.Progress)) changes.Add("更新进度");
            if (entry.Change.HasFlag(BoardChange.Sprint)) changes.Add("调整冲刺");
            if (entry.Change.HasFlag(BoardChange.Details)) changes.Add("编辑卡片");
            if (entry.Change.HasFlag(BoardChange.Checklist)) changes.Add("更新清单");
            if (entry.Change.HasFlag(BoardChange.Attachments)) changes.Add("更新附件");
            string prefix = entry.Operation switch { BoardOperation.Undo => "撤销  ", BoardOperation.Redo => "重做  ", _ => "" };
            return new(entry.TaskName, prefix + string.Join(" · ", changes),
                $"{entry.At.ToLocalTime():MM/dd HH:mm}   {entry.Actor}   ·   修订 {entry.Revision}");
        }

        private void RebuildLanes()
        {
            if (Session is null || !BoardCurrent) return;
            string query = BoardSearch.Trim();
            bool Match(BoardItem item) => (!sprintFilter.HasValue || item.Sprint?.Id == sprintFilter) &&
                (query.Length == 0 || item.Task.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.Task.Card.Labels.Any(l => l.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                item.Assignees.Any(a => a.Name.Contains(query, StringComparison.OrdinalIgnoreCase)));
            var board = ProjectSdk.Board(Schedule);
            int across = Math.Max(1, (int)((boardWidth - 20) / 252));
            double width = Math.Clamp(Math.Floor((boardWidth - 28) / Math.Min(across, board.Length)) - 12, 236, 350);
            int count = 0, done = 0;
            Lanes = [.. board.Select(lane =>
            {
                Guid key = lane.Id ?? Guid.Empty;
                int max = shown.GetValueOrDefault(key, Batch);
                var items = lane.Items.Where(Match).ToArray();
                count += items.Length;
                done += items.Count(i => i.Status == CardStatus.Completed);
                return new LaneView(lane.Id, lane.Name, items.Length.ToString(), $"添加任务到 {lane.Name}", $"编辑分组 {lane.Name}",
                    width, Visible(lane.Id.HasValue), Visible(items.Length == 0), Visible(items.Length > max),
                    [.. items.Take(max).Select(Card)], new(() => Run(() => AddTask(lane.Id))),
                    new(() => EditGroup(BoardTool.Bucket, lane.Id)),
                    new(() => { shown[key] = max + Batch; RebuildLanes(); }));
            })];
            BoardCount = $"{done} / {count} 已完成";
            NotifyMany(nameof(Lanes), nameof(BoardCount));
        }

        private CardView Card(BoardItem item)
        {
            var t = item.Task;
            var card = t.Card;
            string owners = item.Assignees.IsEmpty ? "待指派" : string.Join("、", item.Assignees.Select(r => r.Name));
            string state = item.Status switch { CardStatus.Completed => "已完成", CardStatus.InProgress => $"{t.Progress}%", _ => "未开始" };
            string date = t.Deadline is { } deadline ? $"{deadline:MM/dd} 截止" :
                t.Duration == 0 ? $"{item.Schedule.Start:MM/dd} 里程碑" : $"{item.Schedule.Start:MM/dd} — {item.Schedule.Finish:MM/dd}";
            bool late = item.Schedule.MissedDeadline || item.OutsideSprint;
            if (late) date += item.Schedule.MissedDeadline ? " · 逾期" : " · 超出冲刺";
            return new(t.Id, t.Name, $"任务卡片 {t.Name}", card.Labels.IsEmpty ? "任务" : string.Join(" · ", card.Labels),
                owners, date, state, item.Sprint?.Name ?? "", $"{card.Checklist.Count(c => c.Completed)}/{card.Checklist.Length}",
                card.Attachments.Length.ToString(), item.Schedule.Outline, selected == t.Id, 72 * t.Progress / 100d,
                Visible(t.Progress == 100), Visible(t.Progress is > 0 and < 100), Visible(late), Visible(card.Checklist.Length > 0),
                Visible(card.Attachments.Length > 0), Visible(item.Sprint is not null), new(() => Select(t.Id)));
        }

        public void Move(Guid id, Guid? bucket, Guid? before, long revision)
        {
            if (!BoardCanMove || Plan.Revision != revision) return;
            var target = ProjectSdk.Board(Schedule).FirstOrDefault(l => l.Id == bucket);
            if (target is null) return;
            var items = target.Items.Where(i => i.Task.Id != id).ToArray();
            int slot = before is null ? items.Length : Array.FindIndex(items, i => i.Task.Id == before);
            if (slot >= 0) MoveTo(id, bucket, slot);
        }

        private void MoveTo(Guid id, Guid? bucket, int slot)
        {
            if (!CanSwitch()) return;
            var draft = ProjectSdk.MoveCard(Schedule, id, bucket, slot);
            if (ReferenceEquals(draft, Plan)) return;
            Run(async () =>
            {
                var result = await Session!.ApplyAsync(draft, token);
                selected = id;
                settings = false;
                RevealTask(result, id);
                return result;
            });
        }

        private void Nudge(int across, int offset)
        {
            if (!CanSwitch() || Current is not { Summary: false } row) return;
            var lanes = ProjectSdk.Board(Schedule);
            int lane = lanes.TakeWhile(l => l.Id != row.Task.Card.BucketId).Count();
            int next = lane + across;
            if (next < 0 || next >= lanes.Length) return;
            int index = across == 0 ? lanes[lane].Items.TakeWhile(i => i.Task.Id != row.Task.Id).Count() + offset
                : lanes[next].Items.Length;
            if (index < 0 || across == 0 && index >= lanes[lane].Items.Length) return;
            MoveTo(row.Task.Id, lanes[next].Id, index);
        }
    }
}
