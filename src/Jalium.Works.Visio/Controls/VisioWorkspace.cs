using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Sdk.UI;
using static Jalium.Works.Sdk.UI.UiState;

namespace Jalium.Works.Visio;

[TemplatePart(Name = "PART_EditorSurface", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_DrawingViewport", Type = typeof(ScrollViewer))]
[TemplatePart(Name = "PART_DrawingPage", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_Label", Type = typeof(TextBox))]
public sealed partial class VisioWorkspace : Control, IDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly View view;
    private ScrollViewer? viewport;
    private FrameworkElement? paper;
    private bool loaded, changingPath, disposed;
    private int loadNumber;

    static VisioWorkspace() => DefaultStyleKeyProperty.OverrideMetadata(typeof(VisioWorkspace),
        new FrameworkPropertyMetadata(typeof(VisioWorkspace)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(View))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PaletteItem))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DrawingItem))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(Caption))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(Choice))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(TemplateCard))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ThreadItem))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ImportRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(LayerItem))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(Swatch))]
    public VisioWorkspace()
    {
        view = new(this, lifetime.Token);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += Resize;
    }

    public static readonly DependencyProperty StoragePathProperty = DependencyProperty.Register(nameof(StoragePath),
        typeof(string), typeof(VisioWorkspace), new PropertyMetadata(null, PathChanged));

    public string? StoragePath
    {
        get => (string?)GetValue(StoragePathProperty);
        set => SetValue(StoragePathProperty, value);
    }

    public object TemplateState => view;
    public DiagramSession? Session => view.Session;
    public Guid? CurrentPageId => view.Scene?.Page.Id;
    public Guid? SelectionId => view.Selected;
    public bool HasUnappliedChanges => view.Dirty;
    public bool IsSaving => view.Busy;

    protected override Size MeasureOverride(Size availableSize)
    {
        // Choose the column layout before measuring the viewport so fit-to-page uses its final width.
        view.PrepareWidth(availableSize.Width);
        return base.MeasureOverride(availableSize);
    }

    public override void OnApplyTemplate()
    {
        Disconnect();
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_EditorSurface") is FrameworkElement surface) surface.DataContext = view;
        viewport = GetTemplateChild("PART_DrawingViewport") as ScrollViewer;
        paper = GetTemplateChild("PART_DrawingPage") as FrameworkElement;
        if (viewport is not null) viewport.SizeChanged += Resize;
        ResizeView();
    }

    private void Disconnect()
    {
        CancelDrag();
        if (viewport is not null) viewport.SizeChanged -= Resize;
        viewport = null;
        paper = null;
    }

    private void Resize(object sender, SizeChangedEventArgs args) => ResizeView();
    private void ResizeView() => view.Resize(ActualWidth, viewport?.ActualWidth ?? 0, viewport?.ActualHeight ?? 0);
    private static void PathChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var owner = (VisioWorkspace)sender;
        if (owner.loaded && !owner.changingPath && !owner.disposed) _ = owner.LoadDefaultAsync();
    }

    private void OnLoaded(object? sender, RoutedEventArgs args)
    {
        loaded = true;
        if (Session is null && loadNumber == 0) _ = LoadDefaultAsync();
        ResizeView();
    }

    private void OnUnloaded(object? sender, RoutedEventArgs args)
    {
        CancelDrag();
        loaded = false;
    }

    private async Task LoadDefaultAsync()
    {
        try { await LoadAsync(StoragePath, true, lifetime.Token); }
        catch (OperationCanceledException) when (disposed) { }
        catch (Exception error) when (Expected(error)) { view.Message = error.Message; }
    }

    public Task OpenAsync(string path, CancellationToken token = default) => LoadAsync(Path.GetFullPath(path), false, token);

    private async Task LoadAsync(string? path, bool create, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (view.Busy || view.Dirty) throw new InvalidOperationException("请先应用或取消当前编辑。");
        int request = ++loadNumber;
        long? revision = Session?.Current.Revision;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, token);
        linked.Token.ThrowIfCancellationRequested();
        var session = string.IsNullOrWhiteSpace(path)
            ? VisioSdk.FromDocument(VisioSdk.Create("我的图示", DiagramTemplate.Flowchart))
            : create ? await VisioSdk.OpenOrCreateAsync(path, "我的图示", DiagramTemplate.Flowchart, linked.Token)
                     : await VisioSdk.OpenAsync(path, linked.Token);
        if (request != loadNumber || disposed) return;
        linked.Token.ThrowIfCancellationRequested();
        if (view.Busy || view.Dirty || Session?.Current.Revision != revision)
            throw new InvalidOperationException("打开期间当前图示发生更改，请重试。");
        CancelDrag();
        changingPath = true;
        try { StoragePath = session.StoragePath; }
        finally { changingPath = false; }
        view.Attach(session);
    }

    private static bool Expected(Exception e) => e is InvalidDataException or InvalidOperationException or
        IOException or UnauthorizedAccessException or ArgumentException or FormatException or OverflowException or NotSupportedException;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        SizeChanged -= Resize;
        Disconnect();
        lifetime.Cancel();
        lifetime.Dispose();
    }

    private sealed record Choice(string Name, WorksCommand Select, bool Current = false, string Detail = "");
    private sealed record TemplateCard(string Name, DrawingItem[] Preview, WorksCommand Select);
    private sealed record LayerItem(string Name, bool Current, string Eye, string Lock, string Printer,
        string VisibilityName, string LockName, string PrintName, WorksCommand Select, WorksCommand ToggleVisibility,
        WorksCommand ToggleLock, WorksCommand TogglePrint);
    private sealed record Swatch(string Name, Jalium.UI.Media.Brush Fill, Jalium.UI.Media.Brush Edge, WorksCommand Select);

    private sealed partial class View : Bindable
    {
        private readonly VisioWorkspace owner;
        private readonly CancellationToken token;
        private Guid pageId, layerId;
        private bool compact, inspector = true, palette = true;
        private string message = "正在打开图示…";
        private string mode = "";
        private Guid? connectionStart;
        private bool placingBend;
        private double viewportWidth, viewportHeight, zoom = 1;
        private bool fit = true;
        public DiagramSession? Session { get; private set; }
        public DiagramScene? Scene { get; private set; }
        private DiagramDocument Document => Session!.Current;
        private DiagramPage Page => Scene!.Page;
        internal Guid? Selected { get; private set; }
        private DiagramFigure? Figure => Scene?.Figures.FirstOrDefault(f => f.Shape.Id == Selected);
        private DiagramRoute? Route => Scene?.Routes.FirstOrDefault(r => r.Connector.Id == Selected);
        public string Message { get => message; set => Set(ref message, value); }
        public bool Busy { get; private set; }
        public bool Dirty { get; private set; }
        public bool Ready => Session is not null && !Busy;
        public bool Editable => Ready && !Dirty;
        public bool CanUndo => Editable && Session!.CanUndo;
        public bool CanRedo => Editable && Session!.CanRedo;
        public string Title => Session?.Current.Name ?? "图示";
        public string Stats => Scene is null ? "" : $"{Scene.Figures.Count(f => !f.Shape.IsContainer)} 个形状   ·   {Scene.Routes.Length} 条连线";
        public string PageTitle => Scene?.Page.Name ?? "";
        public string Scale => Scene is null ? "" : $"1 ∶ {Page.Scale:0.###}";
        public string Zoom => $"{zoom:P0}";
        public bool Fitted => fit;
        public bool Connecting { get; private set; }
        public bool ShowGrid { get; private set; } = true;
        public bool ShowInspector => inspector && !reviewing;
        public bool ShowPalette => palette;
        public Visibility Inspector => Visible(ShowInspector);
        public Visibility Stencil => Visible(palette);
        public Visibility LongTitle => Visible(!compact);
        public Visibility Empty => Visible(Scene is { Figures.Length: 0 });
        public Visibility Gallery => Visible(mode == "Gallery");
        public Visibility ExportPanel => Visible(mode == "Export");
        public Visibility Checks => Visible(mode == "Checks");
        public Visibility Backdrop => Visible(mode.Length > 0);
        public Visibility NoIssues => Visible(Issues.Length == 0);
        public double PaletteWidth => compact ? 168 : 176;
        public double InspectorWidth => compact ? 208 : 238;
        public Choice[] Pages { get; private set; } = [];
        public Choice[] Issues { get; private set; } = [];
        public bool PanelOpen => mode.Length > 0;
        public double PanelWidth => mode switch
        {
            "Import" => import?.CanSave == true ? 690 : 452,
            "Gallery" or "Table" => 608,
            _ => 374
        };
        public TemplateCard[] Templates { get; private set; } = [];
        public LayerItem[] Layers { get; private set; } = [];
        public WorksCommand Action { get; }

        internal View(VisioWorkspace owner, CancellationToken token)
        {
            this.owner = owner;
            this.token = token;
            Action = new(p => Invoke(p as string ?? ""));
            Swatches = CreateSwatches();
        }

        internal void Attach(DiagramSession session)
        {
            Session = session;
            initial = session.Current;
            reviewing = differences = false;
            inspector = !compact;
            Changed(nameof(ReviewOpen), nameof(ReviewPanel), nameof(ShowInspector), nameof(Inspector));
            pageId = session.Current.Pages[0].Id;
            fit = true;
            ResetTool();
            Refresh(null, session.StoragePath is null ? "内存图示，可导出可编辑副本" :
                File.Exists(session.StoragePath) ? "已打开图示，编辑后自动保存" : "示例页，首次编辑后自动保存");
        }

        private void Changed(params string[] names)
        {
            foreach (var name in names) Notify(name);
        }

        private void StateChanged() => Changed(nameof(Ready), nameof(Editable), nameof(CanUndo), nameof(CanRedo),
            nameof(Busy), nameof(Dirty), nameof(CanApply), nameof(CanDelete), nameof(CanChange), nameof(CanEditField), nameof(CanBind), nameof(CanPost),
            nameof(CanMerge), nameof(CanImport), nameof(DraftActions));

        internal void PrepareWidth(double width)
        {
            if (width > 0 && double.IsFinite(width) && compact != (width < 1080))
            {
                compact = width < 1080;
                if (!Dirty) inspector = !compact;
                Changed(nameof(LongTitle), nameof(PaletteWidth), nameof(ReviewWidth), nameof(InspectorWidth), nameof(Inspector), nameof(ShowInspector));
            }
        }

        internal void Resize(double width, double availableWidth, double availableHeight)
        {
            PrepareWidth(width);
            viewportWidth = availableWidth;
            viewportHeight = availableHeight;
            if (Scene is not null && fit && UpdateFit()) Draw();
        }

        private bool UpdateFit()
        {
            if (!fit || viewportWidth < 80 || viewportHeight < 80) return false;
            double next = Math.Clamp(Math.Min((viewportWidth - 56) / Page.Width, (viewportHeight - 52) / Page.Height), .04, 1.25);
            if (Math.Abs(next - zoom) < .001) return false;
            zoom = next;
            return true;
        }

        private void Refresh(Guid? selected, string notice)
        {
            if (Document.Pages.All(page => page.Id != pageId)) pageId = Document.Pages[0].Id;
            Scene = VisioSdk.GetScene(Document, pageId);
            if (Page.Layers.All(layer => layer.Id != layerId))
                layerId = (Page.Layers.LastOrDefault(layer => layer.Visible && !layer.Locked) ?? Page.Layers[^1]).Id;
            Pages = Document.Pages.Select(p => new Choice(p.Name, new(() => SwitchPage(p.Id)), p.Id == pageId)).ToArray();
            Palette = Document.Masters.Select((master, i) =>
                new PaletteItem(this, master, i == 0 || master.Stencil != Document.Masters[i - 1].Stencil)).ToArray();
            Layers = Page.Layers.Select(Layer).ToArray();
            UpdateFit();
            Selected = selected;
            if (Figure is null && Route is null) Selected = null;
            Draw();
            ReadInspector();
            ResetReview();
            Message = notice;
            Changed(nameof(Title), nameof(Stats), nameof(Scale), nameof(Empty), nameof(Pages), nameof(PageTitle), nameof(Layers), nameof(Palette));
            StateChanged();
        }

        private void SwitchPage(Guid id)
        {
            if (!Guard() || id == pageId) return;
            pageId = id;
            ResetTool();
            Refresh(null, "已切换绘图页");
        }

        private bool Guard()
        {
            if (!Ready) return false;
            if (Dirty) Message = reviewing ? "请先发布或取消当前批注。" : "请先应用或取消右侧的更改。";
            return !Dirty;
        }
    }
}
