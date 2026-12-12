using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Sdk.UI;
using static Jalium.Works.Sdk.UI.UiState;

namespace Jalium.Works.Project;

[TemplatePart(Name = "PART_EditorSurface", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_TimeAxis", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_BoardScroll", Type = typeof(ScrollViewer))]
[TemplatePart(Name = "PART_BoardPreview", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_BoardMarker", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_ReviewScroll", Type = typeof(ScrollViewer))]
public sealed partial class ProjectWorkspace : Control, IDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly View view;
    private FrameworkElement? axis;
    private bool loaded, changingPath;
    private int loadNumber;

    static ProjectWorkspace() => DefaultStyleKeyProperty.OverrideMetadata(typeof(ProjectWorkspace),
        new FrameworkPropertyMetadata(typeof(ProjectWorkspace)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(View))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ChartRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(UsageRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(Tick))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(LaneView))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CardView))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CheckView))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FileView))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ActivityView))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SprintView))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ProjectLine))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(HandoffLine))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ShortageLine))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ReviewLine))]
    public ProjectWorkspace()
    {
        view = new(this, lifetime.Token);
        Loaded += OnLoaded;
        Unloaded += OnBoardUnloaded;
        scrollTimer.Tick += AutoScroll;
    }

    public static readonly DependencyProperty StoragePathProperty = DependencyProperty.Register(nameof(StoragePath),
        typeof(string), typeof(ProjectWorkspace), new PropertyMetadata(null, PathChanged));

    public string? StoragePath
    {
        get => (string?)GetValue(StoragePathProperty);
        set => SetValue(StoragePathProperty, value);
    }

    public object TemplateState => view;
    public ProjectSession? Session => view.Session;
    public bool HasUnappliedChanges => view.Dirty;
    public bool IsSaving => view.Busy;
    public void ShowBoard() => view.OpenBoard();

    public override void OnApplyTemplate()
    {
        DisconnectBoard();
        if (axis is not null) axis.SizeChanged -= Resize;
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_EditorSurface") is FrameworkElement surface) surface.DataContext = view;
        ConnectBoard();
        axis = GetTemplateChild("PART_TimeAxis") as FrameworkElement;
        if (axis is not null)
        {
            axis.SizeChanged += Resize;
            view.Resize(axis.ActualWidth);
        }
    }

    private void Resize(object sender, SizeChangedEventArgs args) => view.Resize(axis?.ActualWidth ?? 0);

    private static void PathChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var owner = (ProjectWorkspace)sender;
        if (owner.loaded && !owner.changingPath) _ = owner.LoadDefaultAsync();
    }

    private void OnLoaded(object? sender, RoutedEventArgs args)
    {
        if (loaded) return;
        loaded = true;
        if (Session is null && loadNumber == 0) _ = LoadDefaultAsync();
    }

    private async Task LoadDefaultAsync()
    {
        try { await LoadAsync(StoragePath, true, lifetime.Token); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception e) when (IsPlanError(e)) { view.Message = e.Message; }
    }

    public Task OpenAsync(string path, CancellationToken token = default) => LoadAsync(Path.GetFullPath(path), false, token);

    private async Task LoadAsync(string? path, bool create, CancellationToken token)
    {
        if (view.Busy || view.Dirty) throw new InvalidOperationException("请先应用或取消当前编辑。");
        int request = ++loadNumber;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        var session = string.IsNullOrWhiteSpace(path)
            ? ProjectSdk.FromPlan(ProjectSdk.Create("我的项目", DateOnly.FromDateTime(DateTime.Today)))
            : create ? await ProjectSdk.OpenOrCreateAsync(path, linked.Token) : await ProjectSdk.OpenAsync(path, linked.Token);
        if (request != loadNumber || linked.IsCancellationRequested) return;
        if (view.Busy || view.Dirty) throw new InvalidOperationException("请先应用或取消当前编辑。");
        changingPath = true;
        try { StoragePath = session.StoragePath; }
        finally { changingPath = false; }
        view.Attach(session);
    }

    private static bool IsPlanError(Exception e) => e is InvalidDataException or InvalidOperationException or
        IOException or UnauthorizedAccessException or ArgumentException or FormatException or OverflowException;

    public void Dispose()
    {
        if (lifetime.IsCancellationRequested) return;
        Loaded -= OnLoaded;
        Unloaded -= OnBoardUnloaded;
        scrollTimer.Tick -= AutoScroll;
        DisconnectBoard();
        if (axis is not null) axis.SizeChanged -= Resize;
        lifetime.Cancel();
        lifetime.Dispose();
    }

    private sealed partial class View : Bindable
    {
        private readonly CancellationToken token;
        private Guid? selected, resourceId;
        private ProjectResource? Resource => Session?.Current.Plan.Resources.FirstOrDefault(r => r.Id == resourceId);
        private int mode;
        private bool settings;
        private string message = "正在读取计划…";
        public string Message { get => message; set => Set(ref message, value); }
        public ProjectSession? Session { get; private set; }
        private ProjectSchedule Schedule => Session!.Current;
        private ProjectPlan Plan => Schedule.Plan;
        private TaskSchedule? Current => Session?.Current.Rows.FirstOrDefault(r => r.Task.Id == selected);
        public bool Busy { get; private set; }
        public bool Dirty { get; private set; }
        public bool Ready => Session is not null && !Busy;
        public bool CanUndo => Ready && Session!.CanUndo && !Dirty;
        public bool CanRedo => Ready && Session!.CanRedo && !Dirty;
        public bool CanLevel => Ready && !Dirty && Schedule.Conflicts.Any();
        public bool CanBaseline => Ready && !Dirty && !Plan.Tasks.IsEmpty && Plan.Baselines.Length < 11;
        public Visibility Empty => Visible(Ready && !PortfolioCurrent && Plan.Tasks.IsEmpty && (!BoardCurrent || Plan.Buckets.IsEmpty));
        public Visibility TaskPanel => Visible(!PortfolioCurrent && !BoardCurrent && !settings && Resource is null && Current is not null);
        public Visibility ResourcePanel => Visible(!settings && Resource is not null);
        public Visibility SettingsPanel => Visible(!PortfolioCurrent && settings);
        public Visibility LeafPanel => Visible(Current is { Summary: false });
        public Visibility DeletePanel => Visible(!PortfolioCurrent && !settings && tool == BoardTool.Card && Resource is null && Current is { Summary: false });
        public Visibility Gantt => Visible(mode == 0);
        public Visibility Network => Visible(mode == 1);
        public Visibility Resources => Visible(mode == 2);
        public Visibility TaskList => Visible(mode is 0 or 1);
        public bool GanttCurrent => mode == 0;
        public bool NetworkCurrent => mode == 1;
        public bool ResourcesCurrent => mode == 2;
        public bool SettingsCurrent => settings;
        public string Title => Session?.Current.Plan.Name ?? "项目计划";
        public string Range => Session is null ? "" : $"{Plan.Start:yyyy.MM.dd}   —   {Schedule.Finish:yyyy.MM.dd}";
        public string Totals => Session is null ? "" : $"{Schedule.Rows.Count(r => !r.Summary)} 项任务";
        public string Critical => Session is null ? "" : $"{Schedule.Rows.Count(r => r.Critical)} 项关键";
        public string Conflicts => Session is null ? "" : $"{Schedule.Conflicts.Count()} 处超配";
        public string Budget => Session is null ? "" : $"预算  {Schedule.Budget:N0}";
        public string Values => Session is null ? "" : $"截至 {Plan.StatusDate:MM/dd}    计划值 {Schedule.PlannedValue:N0}    挣值 {Schedule.EarnedValue:N0}    实际成本 {Schedule.ActualCost:N0}";
        public string Baseline => Session?.Current.Plan.Baselines.LastOrDefault()?.Name ?? "未设基线";
        public string Heading => PortfolioCurrent ? "跨项目依赖" : settings ? "计划设置" : BoardCurrent ? BoardHeading : Resource is not null ? "资源设置" :
            Current is { } row ? $"{(row.Summary ? "摘要" : row.Duration == 0 ? "里程碑" : "任务")}   {row.Outline}" : "任务";
        public string Detail => Current is { } row ? $"{row.Start:MM/dd} — {row.Finish:MM/dd}     总时差 {row.TotalFloat} 天 · 自由 {row.FreeFloat} 天" : "";
        public string Variance => Current is { } row ?
            $"工时 {row.WorkHours:0.#} h     成本 {row.Budget:N0}" + (row.FinishVariance is { } days ? $"     偏差 {days:+0;-0;0} 天" : "") : "";

        public WorksCommand Add { get; }
        public WorksCommand Sample { get; }
        public WorksCommand Remove { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Cancel { get; }
        public WorksCommand Settings { get; }
        public WorksCommand SaveCopy { get; }
        public WorksCommand Capture { get; }
        public WorksCommand Level { get; }
        public WorksCommand Undo { get; }
        public WorksCommand Redo { get; }
        public WorksCommand ShowGantt { get; }
        public WorksCommand ShowNetwork { get; }
        public WorksCommand ShowResources { get; }

        public View(ProjectWorkspace owner, CancellationToken token)
        {
            this.owner = owner;
            this.token = token;
            Add = new(() => Run(() => AddTask()));
            Sample = new(() => Run(LoadSample));
            Remove = new(() => Run(RemoveTask));
            Apply = new(() => Run(Commit, allowDirty: true));
            Cancel = new(() => { if (Ready) { tool = BoardTool.Card; settings = selected is null; Refresh("已取消编辑"); } });
            Settings = new(() => { if (CanSwitch()) { tool = BoardTool.Card; settings = !settings || selected is null; Refresh(""); } });
            SaveCopy = new(() => SaveAs(owner));
            Capture = new(() => Run(() => Session!.ApplyAsync(ProjectSdk.CaptureBaseline(Schedule,
                $"基线 {Plan.Baselines.Length + 1}"), token)));
            Level = new(() => Run(async () =>
            {
                var original = Plan;
                var suggestion = await Task.Run(() => ProjectSdk.SuggestLeveling(original, token: token), token);
                if (ReferenceEquals(suggestion, original)) throw new InvalidOperationException("现有限制下无法减少超配，请调整分配或固定日期。");
                return await Session!.ApplyAsync(suggestion, token);
            }));
            Undo = new(() => Run(() => Session!.UndoAsync(Plan.Revision, token)));
            Redo = new(() => Run(() => Session!.RedoAsync(Plan.Revision, token)));
            ShowGantt = new(() => Switch(0));
            ShowNetwork = new(() => Switch(1));
            ShowResources = new(() => Switch(2));
        }

        public void Attach(ProjectSession session)
        {
            SetMigration(null, "");
            Session = session;
            resourceId = null;
            selected = Schedule.Rows.FirstOrDefault(r => !r.Summary)?.Task.Id;
            settings = selected is null;
            ResetBoard();
            ResetPortfolio();
            mode = requestBoard ? 3 : 0;
            requestBoard = false;
            page = 0;
            Refresh("已打开计划");
        }

        private async void SaveAs(ProjectWorkspace owner)
        {
            if (!CanSwitch() || Window.GetWindow(owner) is not { } window) return;
            try
            {
                var picker = new Microsoft.Win32.SaveFileDialog
                {
                    Title = "另存项目副本", Filter = "项目计划|*.jplan", DefaultExt = ".jplan", FileName = "计划副本.jplan"
                };
                if (picker.ShowDialog(window) != true) return;
                await ProjectSdk.SaveCopyAsync(Plan, picker.FileName, token);
                Message = $"已保存副本 · {Path.GetFileName(picker.FileName)}";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (IsPlanError(error)) { Message = error.Message; }
        }

        private bool CanSwitch()
        {
            if (Dirty) Message = "请应用或取消右侧的编辑后再切换。";
            return Ready && !Dirty;
        }

        private void Switch(int target)
        {
            if (!CanSwitch()) return;
            SetMigration(null, "");
            if (resourceId is not null && target != 2) resourceId = null;
            if (target == 3)
            {
                if (Current is not { Summary: false }) selected = Schedule.Rows.FirstOrDefault(r => !r.Summary)?.Task.Id;
                settings = selected is null;
            }
            tool = BoardTool.Card;
            mode = target;
            page = 0;
            Refresh("");
        }

        private void SelectResource(Guid id)
        {
            if (!CanSwitch()) return;
            resourceId = id;
            settings = false;
            Refresh("");
        }

        private void Select(Guid id)
        {
            if (!CanSwitch()) return;
            tool = BoardTool.Card;
            resourceId = null;
            selected = id;
            settings = false;
            Refresh("");
        }

        private async void Run(Func<Task<ProjectSchedule>> action, bool allowDirty = false)
        {
            if (!Ready || !allowDirty && !CanSwitch()) return;
            Busy = true;
            Notify(nameof(Ready));
            try
            {
                var schedule = await action();
                if (token.IsCancellationRequested) return;
                if (mode != 2 || Resource is null) resourceId = null;
                tool = BoardTool.Card;
                if (schedule.Rows.All(r => r.Task.Id != selected || BoardCurrent && r.Summary))
                    selected = schedule.Rows.FirstOrDefault(r => !r.Summary)?.Task.Id;
                settings = selected is null;
                Refresh(Session!.StoragePath is null ? "更改已应用" : $"已保存 · 修订 {Plan.Revision}");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (IsPlanError(error)) { Message = error.Message; }
            finally
            {
                Busy = false;
                NotifyMany(nameof(Ready), nameof(CanUndo), nameof(CanRedo), nameof(Empty), nameof(CanLevel), nameof(CanBaseline));
            }
        }

        private void Refresh(string text)
        {
            FillFields();
            RebuildChart();
            UpdateBoard();
            Message = text;
            UpdatePortfolio();
            NotifyMany(nameof(Ready), nameof(Title), nameof(Range), nameof(Totals), nameof(Critical), nameof(Conflicts),
                nameof(Budget), nameof(Values), nameof(Baseline), nameof(Heading), nameof(Detail), nameof(Variance),
                nameof(Empty), nameof(TaskPanel), nameof(LeafPanel), nameof(DeletePanel), nameof(SettingsPanel), nameof(ResourcePanel),
                nameof(SettingsCurrent), nameof(CanUndo), nameof(CanRedo), nameof(CanLevel), nameof(CanBaseline),
                nameof(Gantt), nameof(Network), nameof(Resources), nameof(TaskList), nameof(GanttCurrent),
                nameof(NetworkCurrent), nameof(ResourcesCurrent));
        }

        private void NotifyMany(params string[] names)
        {
            foreach (var name in names) Notify(name);
        }
    }
}
