using System.Collections.Immutable;

namespace Jalium.Works.Engine;

/// <summary>The common slide dimensions of a presentation, measured in points.</summary>
public readonly record struct PresentationPageSize(double Width, double Height)
{
    public const double MinimumPoints = 72;
    public const double MaximumPoints = 4_032;
    internal const double EmuPerPoint = 12_700;

    public bool IsValid => Valid(Width) && Valid(Height);

    private static bool Valid(double value) => value is >= MinimumPoints and <= MaximumPoints;

    internal PresentationPageSize Normalize() => new(ToNativePoint(Width), ToNativePoint(Height));

    private static double ToNativePoint(double points) => Math.Round(points * EmuPerPoint) / EmuPerPoint;
}

public enum PresentationResizeMode
{
    /// <summary>Centers the uniformly scaled original slide area within the new page.</summary>
    Fit,
    /// <summary>Uniformly scales the original slide area to cover the new page, centered.</summary>
    Fill,
    /// <summary>Keeps all objects in their original page coordinates.</summary>
    CanvasOnly
}

/// <summary>Changes the size of all slides and, optionally, scales their content as one undoable edit.</summary>
public sealed record SetPresentationPageSize(double Width, double Height, PresentationResizeMode Mode = PresentationResizeMode.Fit) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not PresentationDocument deck)
            throw new InvalidOperationException("仅演示文稿支持幻灯片页面尺寸。");
        var requested = new PresentationPageSize(Width, Height);
        if (!requested.IsValid) throw new InvalidDataException("宽度和高度必须在 2.54 至 142.24 厘米之间。");
        if (!Enum.IsDefined(Mode)) throw new InvalidDataException("页面内容的缩放方式无效。");
        var before = new PresentationPageSize(deck.Width, deck.Height);
        var size = requested.Normalize();
        if (size == before) return deck;

        var transform = SlidePageTransform.Create(before, size, Mode);
        var slides = transform.IsIdentity ? deck.Slides : deck.Slides.Select(slide => slide with
        {
            Objects = slide.Objects.Select(transform.Resize).ToImmutableArray()
        }).ToImmutableArray();
        var design = transform.IsIdentity || deck.Design is null ? deck.Design : transform.Resize(deck.Design);
        if (design is not null)
        {
            var projection = new SlideDesignProjection(design);
            slides = projection.Resolve(slides, size.Width, preserveFallbackGeometry: true);
            projection.ValidateSlides(slides);
        }
        var view = transform.IsIdentity || deck.ViewSettings is null || deck.ViewSettings.Guides.IsEmpty ? deck.ViewSettings :
            deck.ViewSettings with { Guides = deck.ViewSettings.Guides.Select(transform.Move).ToImmutableArray() };
        var comments = transform.IsIdentity ? deck.CommentThreads : deck.CommentThreads.Select(thread => thread with
        {
            Anchor = thread.Anchor with { OriginalPosition = transform.Move(thread.Anchor.OriginalPosition) }
        }).ToImmutableArray();

        view?.Validate();
        SlideComments.Validate(comments);
        slides = SlideConnectorGeometry.Reconcile(slides, deck.Slides);
        DocumentValidation.Slides(slides, deck.Assets, deck.MediaAssets, deck.VisualAssets);
        return deck with { Width = size.Width, Height = size.Height, Slides = slides, Design = design, ViewSettings = view, CommentThreads = comments };
    }
}

internal sealed class SlidePageTransform(double scale, double offsetX, double offsetY)
{
    private double Scale { get; } = scale;
    internal bool IsIdentity => Scale == 1 && offsetX == 0 && offsetY == 0;

    internal static SlidePageTransform Create(PresentationPageSize before, PresentationPageSize after, PresentationResizeMode mode)
    {
        if (mode == PresentationResizeMode.CanvasOnly) return new(1, 0, 0);
        double widthRatio = after.Width / before.Width;
        double heightRatio = after.Height / before.Height;
        double scale = mode == PresentationResizeMode.Fit ? Math.Min(widthRatio, heightRatio) : Math.Max(widthRatio, heightRatio);
        if (!(scale > 0) || !double.IsFinite(scale)) throw new InvalidDataException("无法按此比例缩放原有页面。");
        return new(scale, (after.Width - before.Width * scale) / 2, (after.Height - before.Height * scale) / 2);
    }

    private double X(double value) => value * Scale + offsetX;
    private double Y(double value) => value * Scale + offsetY;
    private double Font(double value) => Math.Clamp(value * Scale, 1, 400);

    internal SlideCommentPosition Move(SlideCommentPosition point) => new(X(point.X), Y(point.Y));

    internal SlideGuide Move(SlideGuide guide) => guide with
    {
        Position = guide.Orientation == SlideGuideOrientation.Vertical ? X(guide.Position) : Y(guide.Position)
    };

    private LogicalBounds Resize(LogicalBounds bounds, bool preserveZero = false)
    {
        if (Scale == 1) return bounds with { X = X(bounds.X), Y = Y(bounds.Y) };
        double minimum = preserveZero ? 0 : 1;
        return new(X(bounds.X), Y(bounds.Y), Math.Max(minimum, bounds.Width * Scale), Math.Max(minimum, bounds.Height * Scale));
    }

    internal PresentationMasterText Resize(PresentationMasterText field) => field with
    {
        Bounds = field.Bounds is { } bounds ? Resize(bounds) : null,
        PointSize = Font(field.PointSize)
    };

    internal SlideObject Resize(SlideObject shape)
    {
        var bounds = Resize(shape.Bounds, preserveZero: shape.Connector is not null);
        if (Scale == 1) return shape with { Bounds = bounds };
        if (shape.Group is { } group)
            return shape with { Bounds = bounds, Group = group with { Children = SlideObjectTree.Map(group.Children, ResizeTypography) } };
        return ResizeTypography(shape) with { Bounds = bounds, Table = shape.Table is null ? null : Resize(shape.Table) };
    }

    private SlideObject ResizeTypography(SlideObject shape)
    {
        if (shape.Group is not null) return shape;
        var box = shape.TextBox;
        if (box is not null || shape.Kind == SlideObjectKind.Text || shape.Text.Length > 0 || shape.RichText is not null)
        {
            box ??= SlideTextBox.DefaultFor(shape.Kind);
            box = box with
            {
                LeftInset = box.LeftInset * Scale, TopInset = box.TopInset * Scale,
                RightInset = box.RightInset * Scale, BottomInset = box.BottomInset * Scale,
                ColumnGap = box.ColumnGap * Scale, LineSpacingPoints = box.LineSpacingPoints * Scale
            };
        }
        return shape with
        {
            PointSize = Font(shape.PointSize), TextBox = box,
            Design = shape.Design is { } design ? design with
            {
                TextBody = design.TextBody?.Scale(Scale), Paragraphs = Resize(design.Paragraphs)
            } : null,
            RichText = shape.RichText is null ? null : Resize(shape.RichText)
        };
    }

    internal PresentationDesign Resize(PresentationDesign design) => design with
    {
        DefaultParagraphs = Resize(design.DefaultParagraphs),
        Masters = design.Masters.Select(master => master with
        {
            Placeholders = Resize(master.Placeholders), Artwork = master.Artwork.Select(Resize).ToImmutableArray(),
            TitleStyle = ResizeMasterStyle(master.TitleStyle, design.DefaultParagraphs, 36),
            BodyStyle = ResizeMasterStyle(master.BodyStyle, design.DefaultParagraphs, 22),
            OtherStyle = ResizeMasterStyle(master.OtherStyle, design.DefaultParagraphs, 22)
        }).ToImmutableArray(),
        Layouts = design.Layouts.Select(layout => layout with
        {
            Placeholders = Resize(layout.Placeholders), Artwork = layout.Artwork.Select(Resize).ToImmutableArray()
        }).ToImmutableArray()
    };

    private SlidePlaceholderFormatting? ResizeMasterStyle(SlidePlaceholderFormatting? style,
        ImmutableDictionary<int, SlideParagraphFormatting>? defaults, double fallbackSize)
    {
        var resized = Resize(style);
        if (Scale == 1 || style?.PointSize is not null) return resized;
        ImmutableDictionary<int, SlideParagraphFormatting>.Builder? levels = null;
        for (int level = 0; level <= 8; level++)
        {
            if (SlideParagraphFormatting.AtLevel(style?.Paragraphs, level)?.Characters?.PointSize is not null ||
                SlideParagraphFormatting.AtLevel(defaults, level)?.Characters?.PointSize is not null)
                continue;
            // Size implicit text with the rest of the page at the role level, where slides still inherit it.
            levels ??= (resized?.Paragraphs ?? ImmutableDictionary<int, SlideParagraphFormatting>.Empty).ToBuilder();
            var paragraph = levels.GetValueOrDefault(level) ?? SlideParagraphFormatting.Empty;
            levels[level] = paragraph with
            {
                Characters = (paragraph.Characters ?? SlideCharacterFormatting.Empty) with { PointSize = Font(fallbackSize) }
            };
        }
        return levels is null ? resized : (resized ?? SlidePlaceholderFormatting.Empty) with { Paragraphs = levels.ToImmutable() };
    }

    private ImmutableArray<SlidePlaceholderDefinition> Resize(ImmutableArray<SlidePlaceholderDefinition> definitions) =>
        definitions.Select(item => item with { Formatting = Resize(item.Formatting)! }).ToImmutableArray();

    private SlidePlaceholderFormatting? Resize(SlidePlaceholderFormatting? format) => format is null ? null : format with
    {
        Bounds = format.Bounds is { } bounds ? Resize(bounds) : null,
        PointSize = format.PointSize is { } font ? Font(font) : null,
        TextBody = format.TextBody?.Scale(Scale), Paragraphs = Resize(format.Paragraphs)
    };

    private ImmutableDictionary<int, SlideParagraphFormatting>? Resize(ImmutableDictionary<int, SlideParagraphFormatting>? styles) =>
        styles?.ToImmutableDictionary(pair => pair.Key, pair => pair.Value.Scale(Scale));

    private SlideRichText Resize(SlideRichText rich) => new(rich.Paragraphs.Select(paragraph => paragraph with
    {
        LeftIndent = paragraph.LeftIndent * Scale, RightIndent = paragraph.RightIndent * Scale,
        FirstLineIndent = paragraph.FirstLineIndent * Scale, SpaceBefore = paragraph.SpaceBefore * Scale,
        SpaceAfter = paragraph.SpaceAfter * Scale, LineSpacingPoints = paragraph.LineSpacingPoints * Scale,
        BulletAppearance = paragraph.BulletAppearance?.Scale(Scale),
        Placeholder = paragraph.Placeholder is { } placeholder ? placeholder with
        {
            Local = placeholder.Local?.Scale(Scale), EndCharacters = placeholder.EndCharacters?.Scale(Scale)
        } : null,
        Runs = paragraph.Runs.Select(run => run with
        {
            Style = run.Style is { PointSize: { } size } style ? style with { PointSize = Font(size) } : run.Style,
            LocalFormatting = run.LocalFormatting?.Scale(Scale)
        }).ToImmutableArray()
    }).ToImmutableArray());

    internal SlideTable Resize(SlideTable table) => table with
    {
        ColumnWidths = table.ColumnWidths.Select(width => width * Scale).ToImmutableArray(),
        Rows = table.Rows.Select(row => row with { Height = row.Height * Scale, Cells = row.Cells.Select(Resize).ToImmutableArray() }).ToImmutableArray()
    };

    private SlideTableCell Resize(SlideTableCell cell)
    {
        var margins = cell.Margins ?? new SlideTableMargins();
        return cell with
        {
            PointSize = Font(cell.PointSize), RichText = cell.RichText is { } rich ? Resize(rich) : null,
            Margins = new(margins.Left * Scale, margins.Top * Scale, margins.Right * Scale, margins.Bottom * Scale),
            Borders = cell.Borders is { } borders ? new(Resize(borders.Left), Resize(borders.Right), Resize(borders.Top), Resize(borders.Bottom)) : null
        };
    }

    private SlideTableBorder? Resize(SlideTableBorder? border) => border is null ? null : border with { Width = border.Width * Scale };
}
