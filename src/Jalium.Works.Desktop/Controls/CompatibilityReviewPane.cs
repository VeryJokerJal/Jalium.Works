using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

public sealed class CompatibilityReviewPane : Control
{
    static CompatibilityReviewPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(CompatibilityReviewPane),
        new FrameworkPropertyMetadata(typeof(CompatibilityReviewPane)));
}

public sealed class PosterConversionPane : Control
{
    static PosterConversionPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(PosterConversionPane),
        new FrameworkPropertyMetadata(typeof(PosterConversionPane)));
}

internal sealed class CompatibilityReviewView : Bindable
{
    private readonly DocumentTab _tab;
    private WorksCompatibilityItem? _selected;
    private bool _canConvert;

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CompatibilityReviewView))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ItemRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(LocationRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PosterView))]
    internal CompatibilityReviewView(DocumentTab tab)
    {
        _tab = tab;
        Close = new(() => tab.CloseCompatibility(restoreFocus: true));
        Convert = new(() => _ = tab.Workspace.Run(ConvertAsync), () => _canConvert && !tab.Busy);
        Refresh();
    }

    public ItemRow[] Rows { get; private set; } = [];
    public LocationRow[] Locations { get; private set; } = [];
    public string Count => $"{Rows.Length} 条导入记录";
    public string Title => _selected is null ? "" : Label(_selected.Notice);
    public string Message { get; private set; } = "";
    public string Source => _selected?.Notice.Location ?? "";
    public string Severity => _selected is null ? "" : ImpactLabel(_selected.Notice.Impact);
    public string Code => _selected?.Notice.Code ?? "";
    public Visibility SelectionVisibility => UiState.Visible(_selected is not null);
    public Visibility LocationsVisibility => UiState.Visible(Locations.Length != 0);
    public Visibility ConversionVisibility => UiState.Visible(_canConvert);
    public WorksCommand Close { get; }
    public WorksCommand Convert { get; }

    internal void Refresh()
    {
        var snapshot = _tab.Session.Snapshot;
        var report = WorksCompatibility.Review(snapshot, _tab.Session.Notices);
        var selected = report.Items.FirstOrDefault(item => ReferenceEquals(item.Notice, _selected?.Notice))
            ?? report.Items.OrderByDescending(item => item.Notice.Impact).FirstOrDefault();
        Rows = [.. report.Items.OrderByDescending(item => item.Notice.Impact).Select(item =>
            new ItemRow(item, item == selected, () => Select(item)))];
        Notify(nameof(Rows));
        Notify(nameof(Count));
        Select(selected);
    }

    private void Select(WorksCompatibilityItem? item)
    {
        _selected = item;
        foreach (var row in Rows) row.Current = ReferenceEquals(row.Notice, item?.Notice);
        Locations = item is null ? [] : [.. item.Locations.Select(location =>
            new LocationRow(location.Label, new(() => Locate(location.Target), () => location.CanLocate && !_tab.Busy)))];
        Message = item?.Notice.Message ?? "";
        _canConvert = false;
        if (ConversionTarget(item) is { ObjectId: { } objectId } target &&
            _tab.Session.Snapshot.Document is PresentationDocument deck &&
            deck.Slides.FirstOrDefault(slide => slide.Id == target.ContainerId) is { } slide)
        {
            _canConvert = !_tab.Session.IsReadOnly && SlidePosterConversions.TryGetPoster(deck, slide, objectId, out _, out _);
            if (SlideObjectTree.Find(slide.Objects, objectId) is { Source: { Visual: null } })
                Message = "当前位置已是静态图片。此条记录说明原文件的导入差异。";
        }
        Notify(nameof(Title)); Notify(nameof(Message)); Notify(nameof(Source)); Notify(nameof(Severity)); Notify(nameof(Code));
        Notify(nameof(Locations)); Notify(nameof(LocationsVisibility)); Notify(nameof(SelectionVisibility)); Notify(nameof(ConversionVisibility));
        Convert.Requery();
    }

    private static CompatibilityTarget? ConversionTarget(WorksCompatibilityItem? item) =>
        item is { Notice.Code: "PPT-MODEL3D-POSTER" or "PPT-SVG-PREVIEW", Locations: [{ CanLocate: true } location] }
            ? location.Target : null;

    internal void Requery()
    {
        Convert.Requery();
        foreach (var location in Locations) location.Locate.Requery();
    }

    private bool Locate(CompatibilityTarget target)
    {
        if (_tab.Workspace.ActiveTab != _tab || _tab.Busy) return false;
        if (_tab.Editor.LocateCompatibilityTarget(target)) return true;
        _tab.Workspace.Inform("当前位置无法定位。请确认对象仍在文档中。");
        return false;
    }

    private async Task ConvertAsync()
    {
        if (!_canConvert || _tab.Busy || _tab.Workspace.ActiveTab != _tab || !_tab.Document.TryCommitInput() ||
            ConversionTarget(_selected) is not { ObjectId: { } id } target || !Locate(target))
            return;

        await using var session = new WorksSession(_tab.Session, ownsSession: false);
        var plan = PowerPointSdk.PreviewPosterConversion(session, target.ContainerId, id);
        if (plan is null) throw new InvalidOperationException("此对象已变化，或没有可用的静态预览图。");
        using var images = new RasterImageStore();
        images.Update(new Dictionary<Guid, RasterAsset> { [plan.Poster.Id] = plan.Poster });
        var picture = images.Get(plan.Poster.Id) ?? throw new InvalidDataException("无法显示此对象的预览图片。");
        var view = new PosterView(picture, plan.VisualKind == SlideVisualKind.Model3D ? "三维模型" : "SVG 矢量图",
            $"{plan.Poster.PixelWidth} × {plan.Poster.PixelHeight} 像素",
            session.SourceFormat is { } format && format.IsPresentationPackage());
        var dialog = new ContentDialog
        {
            Title = "转为静态图片",
            Content = new PosterConversionPane { DataContext = view },
            PrimaryButtonText = "转换", SecondaryButtonText = "保留原对象", CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await _tab.Workspace.Window.ShowContentDialogAsync(dialog) != ContentDialogResult.Primary ||
            _tab.Workspace.ActiveTab != _tab || _tab.Busy || _tab.Workspace.Window.IsClosingWorkspace)
            return;

        PowerPointSdk.ConvertToPoster(session, plan);
        _tab.Workspace.Inform("已将所选对象转为静态图片，可按 Ctrl+Z 撤销。");
    }

    internal static string Label(CompatibilityNotice notice) => notice.Code switch
    {
        "PPT-MODEL3D-POSTER" => "三维模型以预览图显示",
        "PPT-SVG-PREVIEW" or "DOC-SVG-PREVIEW" => "SVG 使用兼容预览",
        "PPT-ANIMATION" => "部分动画无法放映",
        "PPT-CHART-LINK" or "DOC-CHART-LINK" => "图表使用工作簿缓存",
        "DOC-CHART-SOURCE" => "图表需要重新绑定来源",
        "XLS-DRAWING-PRESERVED" => "绘图随原文件保留",
        "PPT-POSTER-CONVERSION" => "静态图转换",
        _ => notice.Location
    };

    internal static string ImpactLabel(CompatibilityImpact impact) => impact switch
    {
        CompatibilityImpact.PotentialLoss => "保存差异",
        CompatibilityImpact.Limited => "显示或编辑受限",
        _ => "说明"
    };

    internal sealed record LocationRow(string Label, WorksCommand Locate);
    internal sealed record PosterView(ImageSource Picture, string Type, string Dimensions, bool ProtectsOfficeSource)
    {
        public string SaveAdvice => ProtectsOfficeSource
            ? "转换后可另存兼容副本，原 Office 文件会保留。"
            : "转换后可像普通图片一样保存。";
    }

    internal sealed class ItemRow(WorksCompatibilityItem item, bool current, Action select) : Bindable
    {
        private bool _current = current;
        internal CompatibilityNotice Notice => item.Notice;
        public string Title => Label(Notice);
        public string Detail => item.Locations is [var location] ? location.Label : ImpactLabel(Notice.Impact);
        public string AccessibleName => $"{Title}，{Detail}";
        public bool Current { get => _current; internal set => Set(ref _current, value); }
        public WorksCommand Select { get; } = new(select);
    }
}

internal sealed partial class DocumentTab
{
    private CompatibilityReviewView? _compatibilityReview;
    public CompatibilityReviewPane? CompatibilityPane { get; private set; }
    public Visibility CompatibilityVisibility => WorkspaceModel.Visible(CompatibilityPane is not null);
    public bool CompatibilityIsOpen => CompatibilityPane is not null;

    private void ToggleCompatibility()
    {
        if (CompatibilityIsOpen) { CloseCompatibility(restoreFocus: true); return; }
        if (Session.Notices.IsDefaultOrEmpty) return;
        CloseExtension();
        _reviewVisible = _presenceVisible = false;
        NotifySidebars();
        _compatibilityReview = new(this);
        CompatibilityPane = new() { DataContext = _compatibilityReview };
        NotifyCompatibility();
    }

    internal void CloseCompatibility(bool restoreFocus = false)
    {
        if (CompatibilityPane is null) return;
        CompatibilityPane = null;
        _compatibilityReview = null;
        NotifyCompatibility();
        if (restoreFocus) Editor.Activate();
    }

    private void NotifyCompatibility()
    {
        Notify(nameof(CompatibilityPane));
        Notify(nameof(CompatibilityVisibility));
        Notify(nameof(CompatibilityIsOpen));
    }
}
