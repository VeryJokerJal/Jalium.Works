using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

/// <summary>Editable shape paste options tied to the target slide and revision.</summary>
public sealed class SlideShapePastePreview
{
    private readonly Slide _slide;
    private readonly double _x;
    private readonly double _y;
    private readonly string _accent;
    private readonly string _ink;

    internal SlideShapePastePreview(DocumentSnapshot snapshot, Slide slide, TextFigureNode shape,
        double x, double y, string accent, string ink, ImmutableArray<WorksPasteNotice> notices)
    {
        Snapshot = snapshot;
        _slide = slide;
        Shape = shape;
        _x = x;
        _y = y;
        _accent = accent;
        _ink = ink;
        Notices = notices;
    }

    internal DocumentSnapshot Snapshot { get; }
    public Guid DocumentId => Snapshot.Document.Id;
    public long Revision => Snapshot.Revision;
    public Guid SlideId => _slide.Id;
    public TextFigureNode Shape { get; }
    public ImmutableArray<WorksPasteNotice> Notices { get; }
    public bool RequiresConfirmation => !Notices.IsEmpty;

    internal SetSlides ToEdit(WorksPasteFormatting formatting, bool acceptChanges)
    {
        if (RequiresConfirmation && !acceptChanges)
            throw new InvalidOperationException("请确认粘贴预览中的图形转换。");
        var shape = WorksClipboard.FormatPastedShape(Shape, formatting, _accent, _ink);
        var item = ToSlideObject(shape with { Frame = shape.Frame with { X = _x, Y = _y } });
        var deck = (PresentationDocument)Snapshot.Document;
        return new(deck.Slides.Replace(_slide, _slide with { Objects = _slide.Objects.Add(item) }));
    }

    private static SlideObject ToSlideObject(TextFigureNode source)
    {
        var kind = source.Kind switch
        {
            TextFigureKind.Rectangle => SlideObjectKind.Rectangle,
            TextFigureKind.Ellipse => SlideObjectKind.Ellipse,
            TextFigureKind.Connector => SlideObjectKind.Line,
            TextFigureKind.Group => SlideObjectKind.Group,
            _ => SlideObjectKind.Text
        };
        var item = new SlideObject(source.Id, kind, source.Frame, source.Text, source.TextSize,
            source.TextColor, source.Fill, Stroke: source.Stroke, Rotation: source.Rotation,
            Alignment: source.TextAlignment, AlternateText: source.AlternateText ?? "")
        {
            Name = kind != SlideObjectKind.Group && SlideObjectTree.ValidName(source.Name) ? source.Name : null,
            FlipHorizontal = source.FlipX,
            FlipVertical = source.FlipY,
            Connector = kind == SlideObjectKind.Line ? new(SlideConnectorKind.Straight) : null,
            Group = source.ChildSpace is { } space ? new(
                SlideObjectTree.ValidName(source.Name) ? source.Name : "图形组合", space,
                source.Children.Select(ToSlideObject).ToImmutableArray()) : null
        };
        return item;
    }
}

public static partial class PowerPointSdk
{
    public static WorksShapeClipboard CopyShapes(WorksSession session, Guid slideId, ImmutableArray<Guid> objectIds,
        long? revision = null) => CopyShapes(GetDocument(session, revision), slideId, objectIds);

    internal static WorksShapeClipboard CopyShapes(PresentationDocument deck, Guid slideId, ImmutableArray<Guid> objectIds)
    {
        if (objectIds.IsDefaultOrEmpty || objectIds.Length > 256 || objectIds.Distinct().Count() != objectIds.Length)
            throw new ArgumentException("请选择一个或多个不同的图形。", nameof(objectIds));
        var (_, slide) = SlideObjectTree.RequireSlide(deck, slideId);
        if (deck.Design is { } design) slide = new SlideDesignProjection(design).Resolve(slide, deck.Width);
        var ids = objectIds.ToHashSet();
        var matches = SlideObjectTree.Locations(slide.Objects).Where(item => ids.Contains(item.Source.Id)).ToArray();
        if (matches.Length != ids.Count || matches.Any(item => !item.IsVisible || item.Layer != matches[0].Layer))
            throw new InvalidOperationException("请选择同一图层中可见的图形。");

        bool textStyles = false, connectors = false, hidden = false, actions = false;
        var figures = matches.Select(item => ToFigure(item.Projected)).ToImmutableArray();
        var root = figures.Length == 1 ? figures[0] : GroupShapes("所选图形", figures);
        var notices = ImmutableArray.CreateBuilder<WorksPasteNotice>();
        if (textStyles) notices.Add(new("SHAPE-TEXT", "混排样式、项目符号和文本框布局会转换为可编辑的基础文字。"));
        if (connectors) notices.Add(new("SHAPE-CONNECTOR", "连接线保留已显示的路径，并转换为独立线段。"));
        if (hidden) notices.Add(new("SHAPE-HIDDEN", "已从复制内容中排除隐藏图形。"));
        if (actions) notices.Add(new("SHAPE-ACTION", "请在目标图形重新添加放映动作或超链接。"));
        return WorksClipboard.ShapeSnapshot(root, notices.ToImmutable());

        TextFigureNode ToFigure(SlideObject item)
        {
            var kind = item.Kind switch
            {
                SlideObjectKind.Rectangle => TextFigureKind.Rectangle,
                SlideObjectKind.Ellipse => TextFigureKind.Ellipse,
                SlideObjectKind.Text => TextFigureKind.TextBox,
                SlideObjectKind.Line => TextFigureKind.Connector,
                SlideObjectKind.Group => TextFigureKind.Group,
                _ => throw new InvalidOperationException("请选择矩形、椭圆、文本框、线条或仅包含这些对象的组合。")
            };
            textStyles |= item.Text.Length != 0 && (item.Bold || item.TextBox is not null || item.RichText is not null);
            actions |= item.ClickAction is not null;
            string name = item.Group?.Name ?? item.Name ?? "";
            var node = new TextFigureNode(item.Id, kind, item.Bounds, name, item.Rotation,
                item.FlipHorizontal, item.FlipVertical, kind == TextFigureKind.Connector ? null : item.Fill,
                kind == TextFigureKind.Connector ? item.Stroke ?? item.Color : item.Stroke,
                StrokeWidth: 1, Text: item.Text, TextColor: item.Color, TextSize: item.PointSize, TextAlignment: item.Alignment)
            {
                AlternateText = item.AlternateText.Length == 0 ? null : item.AlternateText
            };
            if (item.Group is { } group)
            {
                hidden |= group.Children.Any(child => child.Hidden);
                return node with { ChildSpace = group.ChildBounds, Children = group.Children.Where(child => !child.Hidden).Select(ToFigure).ToImmutableArray() };
            }
            if (item.Connector is { } connector)
            {
                connectors |= connector.Start is not null || connector.End is not null || connector.Kind != SlideConnectorKind.Straight;
                var path = SlideConnectorGeometry.GetPath(item);
                if (path.Length > 2)
                {
                    var segments = path.Zip(path.Skip(1), (start, end) => (start, end))
                        .Where(pair => pair.start != pair.end).Select(pair => CreateSegment(pair.start, pair.end, node)).ToImmutableArray();
                    if (segments.Length > 1)
                    {
                        var frame = new LogicalBounds(0, 0, Math.Max(.01, item.Bounds.Width), Math.Max(.01, item.Bounds.Height));
                        return node with
                        {
                            Kind = TextFigureKind.Group,
                            Frame = item.Bounds with { Width = frame.Width, Height = frame.Height },
                            Stroke = null, ChildSpace = frame, Children = segments
                        };
                    }
                }
            }
            return node;
        }
    }

    public static SlideShapePastePreview PreviewPasteShape(WorksSession session, Guid slideId, WorksShapeClipboard source,
        long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        return PreviewPasteShape(session.GetSnapshot(revision), slideId, source);
    }

    public static EditResult PasteShape(WorksSession session, SlideShapePastePreview preview,
        WorksPasteFormatting formatting, bool acceptChanges = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preview);
        return session.ApplyCommands(new(preview.DocumentId, preview.Revision, Guid.NewGuid(), "powerpoint.clipboard",
            [preview.ToEdit(formatting, acceptChanges)]));
    }

    internal static SlideShapePastePreview PreviewPasteShape(DocumentSnapshot snapshot, Guid slideId, WorksShapeClipboard source)
    {
        WorksClipboard.Validate(source);
        var (deck, slide) = SlideObjectTree.RequireSlide(snapshot.Document, slideId);
        var fitted = WorksClipboard.FitShape(source.Root, deck.Width * .85, deck.Height * .8);
        var shape = WorksClipboard.NewShapeIdentities(fitted);
        var visual = TextFigureGeometry.Bounds(shape);
        var notices = fitted == source.Root ? source.Notices :
            source.Notices.Add(new("SHAPE-FIT", "图形已按幻灯片面积等比缩放。"));
        var leaves = TextFigureGeometry.Flatten(shape);
        if (leaves.Any(leaf => leaf.Node.Kind == TextFigureKind.WordArt))
            notices = notices.Add(new("SHAPE-TEXT", "艺术字将转换为可编辑文本框。"));
        if (leaves.Any(leaf => leaf.Node.Stroke is not null && Math.Abs(leaf.Node.StrokeWidth - 1) > .001))
            notices = notices.Add(new("SHAPE-STROKE", "描边采用演示形状的默认线宽。"));
        var themeColors = SlideDesignProjection.DefaultColors;
        if (deck.Design is { } design && slide.Design is { } binding)
        {
            var layout = design.Layouts.First(item => item.Id == binding.LayoutId);
            var master = design.Masters.First(item => item.Id == layout.MasterId);
            themeColors = design.Themes.First(item => item.Id == master.ThemeId).Colors;
        }
        return new(snapshot, slide, shape, (deck.Width - visual.Width) / 2 - visual.X,
            (deck.Height - visual.Height) / 2 - visual.Y, themeColors["accent1"], themeColors["dk1"], notices);
    }

    private static TextFigureNode GroupShapes(string name, ImmutableArray<TextFigureNode> figures)
    {
        var bounds = TextFigureGeometry.Enclosing(figures.Select(figure => TextFigureGeometry.Bounds(figure)));
        bounds = bounds with { Width = Math.Max(.01, bounds.Width), Height = Math.Max(.01, bounds.Height) };
        return new(Guid.NewGuid(), TextFigureKind.Group, new(0, 0, bounds.Width, bounds.Height), name)
        {
            ChildSpace = bounds,
            Children = figures
        };
    }

    private static TextFigureNode CreateSegment(SlideConnectorPoint start, SlideConnectorPoint end, TextFigureNode style) =>
        style with
        {
            Id = Guid.NewGuid(), Rotation = 0, FlipX = end.X < start.X, FlipY = end.Y < start.Y,
            Frame = new(Math.Min(start.X, end.X), Math.Min(start.Y, end.Y), Math.Abs(end.X - start.X), Math.Abs(end.Y - start.Y)),
            AlternateText = null
        };
}
