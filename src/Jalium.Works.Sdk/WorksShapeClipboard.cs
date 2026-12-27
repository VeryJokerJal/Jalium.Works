using System.Collections.Immutable;
using System.Text.Json;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

/// <summary>A self-contained editable shape or group. Coordinates and dimensions are in points.</summary>
public sealed record WorksShapeClipboard(TextFigureNode Root, ImmutableArray<WorksPasteNotice> Notices);

public static partial class WorksClipboard
{
    public const string ShapeFormat = "Jalium Works Shape 1";
    private const int MaximumShapeBytes = 2 * 1024 * 1024;
    private const int MaximumShapeNodes = 256;

    public static byte[] EncodeShape(WorksShapeClipboard shape)
    {
        Validate(shape);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(shape, WorksClipboardJson.Default.WorksShapeClipboard);
        if (bytes.Length > MaximumShapeBytes) throw InvalidShape();
        return bytes;
    }

    public static WorksShapeClipboard DecodeShape(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is 0 or > MaximumShapeBytes) throw InvalidShape();
        WorksShapeClipboard shape;
        try { shape = JsonSerializer.Deserialize(bytes, WorksClipboardJson.Default.WorksShapeClipboard) ?? throw InvalidShape(); }
        catch (JsonException error) { throw new InvalidDataException("剪贴板图形格式无效。", error); }
        Validate(shape);
        return shape;
    }

    public static string ShapeText(WorksShapeClipboard shape)
    {
        Validate(shape);
        return string.Join("\r\n", TextFigureGeometry.Flatten(shape.Root)
            .Select(leaf => leaf.Node.Text).Where(text => text.Length != 0));
    }

    internal static void Validate(WorksShapeClipboard shape)
    {
        ArgumentNullException.ThrowIfNull(shape);
        if (shape.Root?.Frame is not { X: 0, Y: 0 } || shape.Root.Kind is TextFigureKind.Chart or TextFigureKind.Ink || !ValidNotices(shape.Notices))
            throw InvalidShape();
        int count = 0;
        TextFigures.ValidateNode(shape.Root, [], 0, ref count);
        if (count > MaximumShapeNodes || TextFigureGeometry.Bounds(shape.Root) is not
            { X: >= -144_000 and <= 144_000, Y: >= -144_000 and <= 144_000, Width: >= 0 and <= 144_000, Height: >= 0 and <= 144_000 })
            throw InvalidShape();
    }

    internal static WorksShapeClipboard ShapeSnapshot(TextFigureNode root, ImmutableArray<WorksPasteNotice> notices)
    {
        var snapshot = new WorksShapeClipboard(root with { Frame = root.Frame with { X = 0, Y = 0 } }, notices);
        Validate(snapshot);
        return snapshot;
    }

    internal static TextFigureNode NewShapeIdentities(TextFigureNode node) => node with
    {
        Id = Guid.NewGuid(),
        Rotation = node.Rotation % 360,
        Children = node.Children.Select(NewShapeIdentities).ToImmutableArray()
    };

    internal static TextFigureNode FitShape(TextFigureNode node, double width, double height)
    {
        var bounds = TextFigureGeometry.Bounds(node);
        double scale = Math.Min(1, Math.Min(width / Math.Max(.01, bounds.Width), height / Math.Max(.01, bounds.Height)));
        if (!double.IsFinite(scale) || scale <= 0) throw new InvalidOperationException("可用区域过小，无法放置图形。");
        if (scale == 1) return node;
        var frame = node.Frame with { Width = node.Frame.Width * scale, Height = node.Frame.Height * scale };
        return node.Kind == TextFigureKind.Group ? node with { Frame = frame } : node with
        {
            Frame = frame,
            TextSize = Math.Max(1, node.TextSize * scale),
            StrokeWidth = node.StrokeWidth * scale
        };
    }

    internal static TextFigureNode FormatPastedShape(TextFigureNode shape, WorksPasteFormatting formatting,
        string accent, string ink) => formatting switch
    {
        WorksPasteFormatting.KeepSource => shape,
        WorksPasteFormatting.MatchDestination => Match(shape, SlideThemeColors.AdjustLightness(accent, .24, .76), accent, ink),
        _ => throw new ArgumentOutOfRangeException(nameof(formatting))
    };

    private static TextFigureNode Match(TextFigureNode shape, string fill, string stroke, string ink) => shape with
    {
        Fill = shape.Fill is null ? null : fill,
        Stroke = shape.Stroke is null ? null : stroke,
        TextColor = ink,
        Children = shape.Children.Select(child => Match(child, fill, stroke, ink)).ToImmutableArray()
    };

    private static InvalidDataException InvalidShape() => new("剪贴板图形包含无效内容或超出粘贴容量。");
}
