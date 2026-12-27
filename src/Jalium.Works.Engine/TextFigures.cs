using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json.Serialization;
using System.Xml;

namespace Jalium.Works.Engine;

public enum TextFigureKind { Rectangle, Ellipse, Connector, TextBox, WordArt, Group, Chart, Ink }
public enum TextFigureAlignment { Left, Center, Right, Top, Middle, Bottom }

/// <summary>A shape or group with a frame in its parent's coordinate space, measured in points.</summary>
public sealed record TextFigureNode(Guid Id, TextFigureKind Kind, LogicalBounds Frame, string Name = "", double Rotation = 0,
    bool FlipX = false, bool FlipY = false, string? Fill = null, string? Stroke = null, double StrokeWidth = 1,
    string Text = "", string TextColor = "#1D2C25", double TextSize = 16, ParagraphAlignment TextAlignment = ParagraphAlignment.Left)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LogicalBounds? ChildSpace { get; init; }
    public ImmutableArray<TextFigureNode> Children { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideChart? Chart { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextInkTrace? Ink { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AlternateText { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ChartSourceUnavailable { get; init; }
}

/// <summary>A floating figure attached to a body paragraph. The root's origin is supplied by its anchor.</summary>
public sealed record TextFigure(Guid AnchorParagraphId, TextPictureAnchor Anchor, TextFigureNode Root);

/// <summary>Replaces editable chart data atomically, keeping the object's identity, size, and paragraph placement.</summary>
public sealed record SetTextChart(Guid FigureId, SlideChart Chart) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [FigureId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var text = TextFigures.Document(document);
        int index = DocumentValidation.FindIndex(text.Figures, item => item.Root.Id == FigureId);
        if (index < 0 || text.Figures[index] is not { Root.Kind: TextFigureKind.Chart, Root.Chart: { } previous } figure || Chart is null)
            throw new InvalidDataException("找不到可编辑的 Word 图表。");
        Chart.Validate();
        if (!figure.Root.ChartSourceUnavailable && Chart.HasSameData(previous)) return text;
        var root = figure.Root with { Chart = Chart, ChartSourceUnavailable = false };
        return TextFigures.WithFigures(text, text.Figures.SetItem(index, figure with { Root = root }));
    }
}

public sealed record SetTextFigure(TextFigure Figure) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [Figure.AnchorParagraphId, Figure.Root.Id];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var text = TextFigures.Document(document);
        if (Figure?.Root is null) throw new InvalidDataException("缺少图形内容。");
        int index = DocumentValidation.FindIndex(text.Figures, item => item.Root.Id == Figure.Root.Id);
        if (index >= 0 && text.Figures[index].Anchor.Locked && text.Figures[index].AnchorParagraphId != Figure.AnchorParagraphId)
            throw new InvalidOperationException("图形锚点已锁定。");
        if (index >= 0 && text.Figures[index] == Figure) return text;
        return TextFigures.WithFigures(text, index < 0 ? text.Figures.Add(Figure) : text.Figures.SetItem(index, Figure));
    }
}

public sealed record RemoveTextFigure(Guid FigureId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [FigureId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var text = TextFigures.Document(document);
        var remaining = text.Figures.RemoveAll(figure => figure.Root.Id == FigureId);
        return remaining == text.Figures ? text : text with { Figures = remaining };
    }
}

public sealed record GroupTextFigures(Guid GroupId, ImmutableArray<Guid> FigureIds, string Name) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => FigureIds.Add(GroupId);

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var text = TextFigures.Document(document);
        var selected = TextFigures.Selection(text, FigureIds);
        if (selected.Any(item => item.Root.Kind == TextFigureKind.Ink))
            throw new InvalidOperationException("墨迹需保留独立笔迹，请使用墨迹选择进行整体变换。");
        if (selected.Any(item => item.Root.Kind == TextFigureKind.Chart))
            throw new InvalidOperationException("Word 图表保持为独立的可编辑对象。请选择其他图形进行组合。");
        if (GroupId == Guid.Empty) throw new InvalidDataException("组合标识无效。");
        var first = selected[0];
        var bounds = TextFigureGeometry.Enclosing(selected.Select(figure => TextFigureGeometry.Bounds(figure.Root, figure.Anchor.X, figure.Anchor.Y)));
        var frame = new LogicalBounds(0, 0, bounds.Width, bounds.Height);
        var root = new TextFigureNode(GroupId, TextFigureKind.Group, frame, Name)
        {
            ChildSpace = frame,
            Children = selected.Select(figure => figure.Root with
            {
                Frame = figure.Root.Frame with { X = figure.Anchor.X - bounds.X, Y = figure.Anchor.Y - bounds.Y }
            }).ToImmutableArray()
        };
        var group = new TextFigure(first.AnchorParagraphId, first.Anchor with
        {
            X = bounds.X, Y = bounds.Y, ZOrder = selected.Max(figure => figure.Anchor.ZOrder)
        }, root);
        var ids = FigureIds.ToHashSet();
        int insert = text.Figures.IndexOf(selected[^1]);
        var result = text.Figures.Insert(insert + 1, group).RemoveAll(figure => ids.Contains(figure.Root.Id));
        return TextFigures.WithFigures(text, result);
    }
}

public sealed record UngroupTextFigure(Guid GroupId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [GroupId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var text = TextFigures.Document(document);
        int at = DocumentValidation.FindIndex(text.Figures, item => item.Root.Id == GroupId);
        if (at < 0 || text.Figures[at] is not { Root.Kind: TextFigureKind.Group } group)
            throw new InvalidDataException("找不到要取消组合的图形。");
        if (group.Anchor.Locked || group.Anchor.HorizontalAlignment != TextPictureAlignment.Offset || group.Anchor.VerticalAlignment != TextPictureAlignment.Offset)
            throw new InvalidOperationException("取消组合需要使用未锁定的偏移定位。");

        var projection = TextFigureGeometry.ChildTransform(group.Root,
            Matrix3x2.CreateTranslation((float)group.Anchor.X, (float)group.Anchor.Y));
        var figures = group.Root.Children.Select(child => Separate(child, projection)).ToImmutableArray();
        return TextFigures.WithFigures(text, text.Figures.RemoveAt(at).InsertRange(at, figures));

        TextFigure Separate(TextFigureNode node, Matrix3x2 parent)
        {
            var world = TextFigureGeometry.NodeTransform(node, parent);
            var xAxis = new Vector2(world.M11, world.M12);
            var yAxis = new Vector2(world.M21, world.M22);
            double xScale = xAxis.Length(), yScale = yAxis.Length();
            if (Math.Abs(Vector2.Dot(xAxis, yAxis)) > xScale * yScale * .0001)
                throw new InvalidOperationException("非等比组合变换已产生斜切，取消组合会改变图形外观。");
            var frame = new LogicalBounds(0, 0, node.Frame.Width * xScale, node.Frame.Height * yScale);
            var root = node with
            {
                Frame = frame,
                FlipX = false,
                FlipY = world.GetDeterminant() < 0,
                Rotation = Math.Atan2(xAxis.Y, xAxis.X) * 180 / Math.PI,
                StrokeWidth = node.Kind == TextFigureKind.Group || node.Stroke is null ? node.StrokeWidth : node.StrokeWidth * xScale,
                TextSize = node.Text.Length == 0 ? node.TextSize : node.TextSize * xScale
            };
            if (node.Kind != TextFigureKind.Group && (node.Text.Length != 0 || node.Stroke is not null) && Math.Abs(xScale - yScale) > Math.Max(xScale, yScale) * .0001)
                throw new InvalidOperationException("非等比变换下的文字和边线需要保留在原组合中。");
            var origin = TextFigureGeometry.NodeTransform(root, Matrix3x2.Identity);
            return new(group.AnchorParagraphId, group.Anchor with { X = world.M31 - origin.M31, Y = world.M32 - origin.M32 }, root);
        }
    }
}

public sealed record AlignTextFigures(ImmutableArray<Guid> FigureIds, TextFigureAlignment Alignment) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => FigureIds;

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var text = TextFigures.Document(document);
        if (!Enum.IsDefined(Alignment)) throw new InvalidDataException("图形对齐方式无效。");
        var selected = TextFigures.Selection(text, FigureIds);
        var bounds = selected.ToDictionary(item => item.Root.Id, item => TextFigureGeometry.Bounds(item.Root, item.Anchor.X, item.Anchor.Y));
        var first = bounds[FigureIds[0]];
        bool horizontal = Alignment is TextFigureAlignment.Left or TextFigureAlignment.Center or TextFigureAlignment.Right;
        double line = Coordinate(first);
        var figures = text.Figures.Select(item =>
        {
            if (!bounds.TryGetValue(item.Root.Id, out var rect)) return item;
            double delta = line - Coordinate(rect);
            return delta == 0 ? item : item with
            {
                Anchor = horizontal ? item.Anchor with { X = item.Anchor.X + delta } : item.Anchor with { Y = item.Anchor.Y + delta }
            };
        }).ToImmutableArray();
        return figures.SequenceEqual(text.Figures) ? text : TextFigures.WithFigures(text, figures);

        double Coordinate(LogicalBounds rect) => Alignment switch
        {
            TextFigureAlignment.Left => rect.X, TextFigureAlignment.Center => rect.X + rect.Width / 2,
            TextFigureAlignment.Right => rect.X + rect.Width, TextFigureAlignment.Top => rect.Y,
            TextFigureAlignment.Middle => rect.Y + rect.Height / 2, _ => rect.Y + rect.Height
        };
    }
}

/// <summary>Uses the same child transforms for bounds, paint and page hit tests.</summary>
public static class TextFigureGeometry
{
    public readonly record struct Leaf(TextFigureNode Node, Matrix3x2 Transform);

    public static IEnumerable<Leaf> Flatten(TextFigureNode root, double x = 0, double y = 0) =>
        Walk(root, Matrix3x2.CreateTranslation((float)x, (float)y));

    public static LogicalBounds Bounds(TextFigureNode root, double x = 0, double y = 0) => Enclosing(Flatten(root, x, y).Select(leaf =>
    {
        var node = leaf.Node;
        float w = (float)node.Frame.Width, h = (float)node.Frame.Height;
        float stroke = node.Stroke is null || node.Ink is not null ? 0 : (float)node.StrokeWidth / 2;
        Vector2[] corners = [new(-stroke, -stroke), new(w + stroke, -stroke), new(w + stroke, h + stroke), new(-stroke, h + stroke)];
        var points = corners.Select(point => Vector2.Transform(point, leaf.Transform)).ToArray();
        float left = points.Min(point => point.X), top = points.Min(point => point.Y);
        return new LogicalBounds(left, top, points.Max(point => point.X) - left, points.Max(point => point.Y) - top);
    }));

    public static Guid? HitTest(TextFigureNode root, double originX, double originY, double x, double y, LogicalBounds? clip = null)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || clip is { } box && !Inside(box, x, y)) return null;
        foreach (var leaf in Flatten(root, originX, originY).Reverse())
        {
            if (!Matrix3x2.Invert(leaf.Transform, out var inverse)) continue;
            var local = Vector2.Transform(new((float)x, (float)y), inverse);
            if (Hit(leaf.Node, local)) return leaf.Node.Id;
        }
        return null;
    }

    internal static LogicalBounds Enclosing(IEnumerable<LogicalBounds> items)
    {
        double left = double.PositiveInfinity, top = double.PositiveInfinity, right = double.NegativeInfinity, bottom = double.NegativeInfinity;
        foreach (var item in items)
        {
            left = Math.Min(left, item.X); top = Math.Min(top, item.Y);
            right = Math.Max(right, item.X + item.Width); bottom = Math.Max(bottom, item.Y + item.Height);
        }
        return double.IsFinite(left) ? new(left, top, right - left, bottom - top) : new(0, 0, 0, 0);
    }

    private static IEnumerable<Leaf> Walk(TextFigureNode node, Matrix3x2 parent)
    {
        if (node.Kind != TextFigureKind.Group)
        {
            yield return new(node, NodeTransform(node, parent));
            yield break;
        }
        var child = ChildTransform(node, parent);
        foreach (var item in node.Children)
            foreach (var leaf in Walk(item, child)) yield return leaf;
    }

    internal static Matrix3x2 NodeTransform(TextFigureNode node, Matrix3x2 parent)
    {
        var frame = node.Frame;
        var center = new Vector2((float)frame.Width / 2, (float)frame.Height / 2);
        return Matrix3x2.CreateScale(node.FlipX ? -1 : 1, node.FlipY ? -1 : 1, center) *
            Matrix3x2.CreateRotation((float)(node.Rotation % 360 * Math.PI / 180), center) *
            Matrix3x2.CreateTranslation((float)frame.X, (float)frame.Y) * parent;
    }

    internal static Matrix3x2 ChildTransform(TextFigureNode group, Matrix3x2 parent)
    {
        var space = group.ChildSpace!;
        return Matrix3x2.CreateTranslation(-(float)space.X, -(float)space.Y) *
            Matrix3x2.CreateScale((float)(group.Frame.Width / space.Width), (float)(group.Frame.Height / space.Height)) * NodeTransform(group, parent);
    }

    private static bool Hit(TextFigureNode node, Vector2 point)
    {
        float width = (float)node.Frame.Width, height = (float)node.Frame.Height;
        if (node.Ink is not null) return TextInk.Hit(node, point);
        float halfStroke = node.Stroke is null ? 0 : (float)node.StrokeWidth / 2;
        if (node.Kind == TextFigureKind.Connector)
        {
            if (node.Stroke is null || halfStroke <= 0) return false;
            var end = new Vector2(width, height);
            float at = Math.Clamp(Vector2.Dot(point, end) / end.LengthSquared(), 0, 1);
            return Vector2.DistanceSquared(point, end * at) <= halfStroke * halfStroke;
        }
        bool filled = node.Fill is not null || node.Text.Length != 0 || node.Kind == TextFigureKind.Chart;
        if (node.Kind == TextFigureKind.Ellipse)
        {
            float a = width / 2, b = height / 2;
            bool outer = Ellipse(a + halfStroke, b + halfStroke);
            return outer && (filled || halfStroke > 0 && !Ellipse(a - halfStroke, b - halfStroke));
            bool Ellipse(float rx, float ry) => rx > 0 && ry > 0 &&
                MathF.Pow((point.X - a) / rx, 2) + MathF.Pow((point.Y - b) / ry, 2) <= 1;
        }
        if (!Inside(new(-halfStroke, -halfStroke, width + 2 * halfStroke, height + 2 * halfStroke), point.X, point.Y)) return false;
        return filled || halfStroke > 0 &&
            !Inside(new(halfStroke, halfStroke, width - 2 * halfStroke, height - 2 * halfStroke), point.X, point.Y);
    }

    private static bool Inside(LogicalBounds box, double x, double y) =>
        x >= box.X && y >= box.Y && x <= box.X + box.Width && y <= box.Y + box.Height;
}

internal static class TextFigures
{
    internal const int MaximumNodes = 4096;
    internal const int MaximumDepth = 8;

    internal static TextDocument Document(OfficeDocument document) => document as TextDocument ??
        throw new InvalidOperationException("仅文字文档支持正文图形。");

    internal static TextDocument WithFigures(TextDocument document, ImmutableArray<TextFigure> figures)
    {
        var updated = document with { Figures = figures };
        Validate(updated);
        return updated;
    }

    internal static ImmutableArray<TextFigure> Selection(TextDocument text, ImmutableArray<Guid> ids)
    {
        if (ids.IsDefaultOrEmpty || ids.Length < 2 || ids.Length > MaximumNodes || ids.Distinct().Count() != ids.Length)
            throw new InvalidDataException("请选取至少两个不同图形。");
        var unique = ids.ToHashSet();
        var selected = text.Figures.Where(item => unique.Contains(item.Root.Id)).OrderBy(item => item.Anchor.ZOrder).ToImmutableArray();
        if (selected.Length != ids.Length) throw new InvalidDataException("部分选取的图形已不存在。");
        var first = selected[0];
        if (selected.Any(item => item.AnchorParagraphId != first.AnchorParagraphId || item.Anchor.Locked ||
            item.Anchor.HorizontalAlignment != TextPictureAlignment.Offset || item.Anchor.VerticalAlignment != TextPictureAlignment.Offset ||
            item.Anchor with { X = 0, Y = 0, ZOrder = 0 } != first.Anchor with { X = 0, Y = 0, ZOrder = 0 }))
            throw new InvalidOperationException("请选择在同一段落、锚点参考和环绕方式一致的未锁定图形。");
        return selected;
    }

    internal static ImmutableArray<TextFigure> Reanchor(TextDocument old, ImmutableArray<TextParagraph> paragraphs)
    {
        if (old.Figures.IsEmpty || old.Paragraphs == paragraphs) return old.Figures;
        var available = paragraphs.Where(CanAnchor).Select(paragraph => paragraph.Id).ToArray();
        var remaining = available.ToHashSet();
        if (old.Figures.All(item => remaining.Contains(item.AnchorParagraphId))) return old.Figures;
        if (available.Length == 0) throw new InvalidOperationException("请保留至少一个可锚定图形的正文段落。");
        var replacements = new Dictionary<Guid, Guid>();
        Guid anchor = available[0];
        foreach (var paragraph in old.Paragraphs)
        {
            if (remaining.Contains(paragraph.Id)) anchor = paragraph.Id;
            else replacements[paragraph.Id] = anchor;
        }
        return old.Figures.Select(item => replacements.TryGetValue(item.AnchorParagraphId, out var target)
            ? item with { AnchorParagraphId = target } : item).ToImmutableArray();
    }

    internal static void Validate(TextDocument document)
    {
        if (document.Figures.IsDefault || document.Figures.Length > MaximumNodes) Invalid();
        if (document.Figures.IsEmpty) return;
        var paragraphs = document.Paragraphs.Where(CanAnchor).Select(paragraph => paragraph.Id).ToHashSet();
        var ids = new HashSet<Guid>();
        int count = 0, chartCells = 0, samples = 0;
        foreach (var figure in document.Figures)
        {
            if (figure?.Anchor is not { IsValid: true } anchor || !paragraphs.Contains(figure.AnchorParagraphId) ||
                anchor.Horizontal == TextPictureHorizontalReference.Character || anchor.Vertical == TextPictureVerticalReference.Line ||
                anchor.Vertical == TextPictureVerticalReference.Paragraph && anchor.VerticalAlignment is TextPictureAlignment.Center or TextPictureAlignment.End ||
                figure.Root?.Frame is not { X: 0, Y: 0 }) Invalid();
            ValidateNode(figure.Root, ids, 0, ref count);
            if (figure.Root.Ink is { } ink && (samples += ink.Points.Length) > TextInk.MaximumDocumentSamples)
                throw new InvalidDataException("Word 墨迹采样超出文档容量。");
            if (figure.Root.Chart is { } chart && (chartCells += chart.Categories.Length * chart.Series.Length) > SlideChart.MaximumDocumentCells)
                throw new InvalidDataException("Word 图表数据超出文档容量。");
        }
    }

    internal static void ValidateNode(TextFigureNode node, HashSet<Guid> ids, int depth, ref int count)
    {
        if (node is null || depth > MaximumDepth || ++count > MaximumNodes || node.Id == Guid.Empty || !ids.Add(node.Id) ||
            !Enum.IsDefined(node.Kind) || !ValidBounds(node.Frame, node.Kind == TextFigureKind.Connector) || !double.IsFinite(node.Rotation) ||
            !XmlText(node.Name, 255) || !XmlText(node.Text, 16_384) || !XmlText(node.AlternateText ?? "", 2048) ||
            !Color(node.Fill) || !Color(node.Stroke) ||
            !Color(node.TextColor) || node.TextColor is null || node.TextSize is not (>= 1 and <= 400) ||
            node.StrokeWidth is not (> 0 and <= 96) || !Enum.IsDefined(node.TextAlignment) || node.Children.IsDefault) Invalid();
        if (node.Kind == TextFigureKind.Ink)
        {
            if (node.Ink is null || node.Stroke is null || node.Fill is not null || node.Text.Length != 0 || depth != 0) Invalid();
            TextInk.OriginalBounds(node.Ink, node.StrokeWidth);
        }
        else if (node.Ink is not null) Invalid();
        if (node.Kind == TextFigureKind.Chart)
        {
            if (node.Chart is null || depth != 0 || node.Rotation != 0 || node.FlipX || node.FlipY || node.Text.Length != 0 ||
                node.Fill is not null || node.Stroke is not null || node.Frame.Width < 48 || node.Frame.Height < 48) Invalid();
            node.Chart.Validate();
        }
        else if (node.Chart is not null || node.ChartSourceUnavailable) Invalid();
        if (node.Kind == TextFigureKind.Group)
        {
            if (node.ChildSpace is not { } space || !ValidBounds(space) || node.Children.IsEmpty || node.Text.Length != 0 ||
                node.Frame.Width / space.Width is < .001 or > 1000 || node.Frame.Height / space.Height is < .001 or > 1000) Invalid();
            foreach (var child in node.Children) ValidateNode(child, ids, depth + 1, ref count);
        }
        else if (node.ChildSpace is not null || !node.Children.IsEmpty ||
            node.Kind == TextFigureKind.Connector && (node.Text.Length != 0 || node.Fill is not null || node.Stroke is null)) Invalid();
    }

    internal static bool CanAnchor(TextParagraph paragraph) => !paragraph.Runs.Any(run => run.ContentControl is { Block: true });

    private static bool ValidBounds(LogicalBounds? frame, bool line = false) => frame is { X: >= -144_000 and <= 144_000, Y: >= -144_000 and <= 144_000,
        Width: >= 0 and <= 14_400, Height: >= 0 and <= 14_400 } &&
        (line ? frame.Width >= .01 || frame.Height >= .01 : frame.Width >= .01 && frame.Height >= .01);

    private static bool Color(string? color) => color is null || color.Length == 7 && color[0] == '#' && color.AsSpan(1).ToString().All(char.IsAsciiHexDigit);

    private static bool XmlText(string? text, int maximum)
    {
        if (text is null || text.Length > maximum) return false;
        try { XmlConvert.VerifyXmlChars(text); return true; }
        catch (XmlException) { return false; }
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void Invalid() => throw new InvalidDataException("图形的锚点、样式或坐标无效，或已超出图形容量。");
}
