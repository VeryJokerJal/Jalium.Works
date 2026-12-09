using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

/// <summary>An embedded or linked image. Width and height are expressed in points.</summary>
public sealed record TextPicture(Guid Id, Guid AssetId, double Width, double Height, ImageCrop? Crop = null,
    double Rotation = 0, string AlternateText = "")
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextPictureAnchor? Anchor { get; init; }

    /// <summary>External image URI. Relative targets are based on the document's location.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LinkTarget { get; init; }

    /// <summary>Absolute source margins in points, retained until an image with known dimensions is available.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextPictureSourceCrop? SourceCrop { get; init; }

    /// <summary>Original vector source. AssetId may reference a compatibility preview.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SvgImageAsset? Svg { get; init; }

    /// <summary>Identifies an external SVG reference, including links with no cached source.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsSvgLink { get; init; }

    /// <summary>Picture opacity from zero to one. Null uses full opacity.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Opacity { get; init; }

    /// <summary>Display color adjustments applied to the original source.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PictureColorAdjustments? ColorAdjustments { get; init; }

    internal bool HasValidSource(ImmutableDictionary<Guid, RasterAsset> assets) =>
        (LinkTarget is null ? !IsSvgLink : TextPictureLinks.Normalize(LinkTarget) is not null && (Svg is null || IsSvgLink)) &&
        (AssetId == Guid.Empty ? LinkTarget is not null || Svg is not null : assets.ContainsKey(AssetId)) &&
        (SourceCrop is null || LinkTarget is not null && AssetId == Guid.Empty && Svg is null && Crop is null && SourceCrop.IsValid) &&
        (Opacity is null or (>= 0 and <= 1)) && (ColorAdjustments is null or { IsValid: true });

    internal byte Alpha => (byte)Math.Round((Opacity ?? 1) * 255);

    internal TextPicture WithPreview(RasterAsset source)
    {
        var crop = SourceCrop is { } margins ? OpenDocumentText.ResolvePictureCrop(margins, source) : Crop;
        return this with { AssetId = source.Id, Crop = crop, SourceCrop = null, Svg = null, IsSvgLink = false };
    }

    internal TextPicture WithPreview(SvgImageAsset source, RasterAsset? fallback)
    {
        var crop = SourceCrop is { } margins ? OpenDocumentText.ResolvePictureCrop(margins, source) : Crop;
        return this with { AssetId = fallback?.Id ?? Guid.Empty, Svg = source, Crop = crop, SourceCrop = null, IsSvgLink = LinkTarget is not null };
    }

    public TextPictureLayout Layout(double maximumWidth, double maximumHeight)
    {
        double angle = Rotation % 360 * Math.PI / 180;
        double cosine = Math.Abs(Math.Cos(angle)), sine = Math.Abs(Math.Sin(angle));
        double width = Width * cosine + Height * sine, height = Width * sine + Height * cosine;
        double scale = Math.Min(1, Math.Min(maximumWidth / width, maximumHeight / height));
        return new(width * scale, height * scale, Width * scale, Height * scale);
    }
}

/// <summary>Physical source margins for a linked image without a local preview.</summary>
public sealed record TextPictureSourceCrop(double Left, double Top, double Right, double Bottom)
{
    internal bool IsValid => Valid(Left) && Valid(Top) && Valid(Right) && Valid(Bottom);
    private static bool Valid(double value) => value >= 0 && double.IsFinite(value);
}

public readonly record struct TextPictureLayout(double Width, double Height, double ImageWidth, double ImageHeight);

public enum TextPictureHorizontalReference { Column, Page, Margin, Character, ParagraphContent }
public enum TextPictureVerticalReference { Paragraph, Page, Margin, Line }
public enum TextPictureAlignment { Offset, Start, Center, End }
public enum TextPictureWrap { Square, TopAndBottom, InFrontOfText, BehindText, Tight, Through }
public enum TextPictureWrapSide { Both, Left, Right, Largest }

/// <summary>Floating placement for an inline-positioned anchor in the owning paragraph. All distances use points.</summary>
public sealed record TextPictureAnchor(
    TextPictureHorizontalReference Horizontal = TextPictureHorizontalReference.Column,
    TextPictureVerticalReference Vertical = TextPictureVerticalReference.Paragraph,
    double X = 0, double Y = 0,
    TextPictureAlignment HorizontalAlignment = TextPictureAlignment.Offset,
    TextPictureAlignment VerticalAlignment = TextPictureAlignment.Offset,
    TextPictureWrap Wrap = TextPictureWrap.Square,
    TextPictureWrapSide WrapSide = TextPictureWrapSide.Both,
    double DistanceLeft = 0, double DistanceTop = 0, double DistanceRight = 0, double DistanceBottom = 0,
    bool Locked = false, bool AllowOverlap = true, bool LayoutInCell = true, uint ZOrder = 0)
{
    /// <summary>Preserves a character attachment even when both axes use larger reference areas.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AnchorToCharacter { get; init; }

    /// <summary>Wrap geometry relative to the cropped picture frame.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextPictureContour? Contour { get; init; }

    internal bool UsesContour => Wrap is TextPictureWrap.Tight or TextPictureWrap.Through;

    internal bool IsValid => Enum.IsDefined(Horizontal) && Enum.IsDefined(Vertical) && Enum.IsDefined(Wrap) &&
        Enum.IsDefined(WrapSide) && Enum.IsDefined(HorizontalAlignment) && Enum.IsDefined(VerticalAlignment) &&
        ValidOffset(X, HorizontalAlignment) && ValidOffset(Y, VerticalAlignment) && ValidDistance(DistanceLeft) &&
        ValidDistance(DistanceTop) && ValidDistance(DistanceRight) && ValidDistance(DistanceBottom) &&
        (Contour is null || Contour.DrawingPath() is not null);

    private static bool ValidOffset(double value, TextPictureAlignment alignment) =>
        value is >= (int.MinValue / 12_700d) and <= (int.MaxValue / 12_700d) &&
        (alignment == TextPictureAlignment.Offset || value == 0);

    private static bool ValidDistance(double value) => value is >= 0 and <= (uint.MaxValue / 12_700d);
}

/// <summary>Inserts a picture at a UTF-16 offset or updates an existing picture in place.</summary>
public sealed record SetParagraphPicture(Guid ParagraphId, TextPicture Picture, int? Offset = null, RasterAsset? Asset = null)
    : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [ParagraphId, Picture.Id];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text || Picture is null)
            throw new InvalidDataException("当前命令缺少有效的正文图片。");
        int index = DocumentValidation.FindIndex(text.Paragraphs, paragraph => paragraph.Id == ParagraphId);
        if (index < 0)
            throw new InvalidDataException("找不到要插入图片的正文段落。");
        var paragraph = text.Paragraphs[index];
        int existing = DocumentValidation.FindIndex(paragraph.Runs, run => run.Picture?.Id == Picture.Id);
        if (existing < 0 && Offset is null)
            throw new InvalidDataException("插入图片时需要提供段落内的位置。");
        if (Offset is { } position && (position < 0 || position > paragraph.Text.Length || !TextNavigation.Boundary(paragraph.Text, position)))
            throw new InvalidDataException("图片插入位置超出正文范围。");
        if (Offset is null && paragraph.Runs[existing].Picture == Picture && Asset is null)
            return text;

        var run = TextRun.FromPicture(Picture);
        var runs = Offset is { } location
            ? TextPictures.Insert(existing < 0 ? paragraph.Runs : paragraph.Runs.RemoveAt(existing), location, run)
            : paragraph.Runs.SetItem(existing, run);
        return TextPictures.Change(text, index, runs, TextPictures.WithAsset(text.Assets, Picture, Asset));
    }
}

public sealed record DeleteParagraphPicture(Guid ParagraphId, Guid PictureId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [ParagraphId, PictureId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text)
            throw new InvalidOperationException("当前文档不支持正文图片。");
        int index = DocumentValidation.FindIndex(text.Paragraphs, paragraph => paragraph.Id == ParagraphId);
        if (index < 0)
            return text;
        var runs = text.Paragraphs[index].Runs;
        int position = DocumentValidation.FindIndex(runs, run => run.Picture?.Id == PictureId);
        return position < 0 ? text : TextPictures.Change(text, index, runs.RemoveAt(position), text.Assets);
    }
}

/// <summary>A floating picture attached to a one-based physical page, independent of displayed page numbers.</summary>
public sealed record TextPagePicture(int PageNumber, TextPicture Picture)
{
    internal static bool ValidPage(int number) => number is >= 1 and <= DocumentValidation.MaximumFixedPages;

    internal static bool ValidAnchor(TextPictureAnchor? anchor) => anchor is
    {
        IsValid: true, AnchorToCharacter: false,
        Horizontal: TextPictureHorizontalReference.Page or TextPictureHorizontalReference.Margin,
        Vertical: TextPictureVerticalReference.Page or TextPictureVerticalReference.Margin
    };
}

/// <summary>Adds a picture to a physical page or updates an existing page picture by its ID.</summary>
public sealed record SetPagePicture(int PageNumber, TextPicture Picture, RasterAsset? Asset = null) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [Picture.Id];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text || Picture is null || !TextPagePicture.ValidPage(PageNumber) ||
            !TextPagePicture.ValidAnchor(Picture.Anchor))
            throw new InvalidDataException("固定页图片需要有效的物理页码和页面或页边距定位。");

        var placement = new TextPagePicture(PageNumber, Picture);
        int index = DocumentValidation.FindIndex(text.PagePictures, item => item.Picture.Id == Picture.Id);
        if (index >= 0 && text.PagePictures[index] == placement && Asset is null) return text;

        var pictures = index >= 0 ? text.PagePictures.SetItem(index, placement) : text.PagePictures.Add(placement);
        var assets = TextPictures.WithAsset(text.Assets, Picture, Asset);
        DocumentValidation.TextBody(text.Paragraphs, text.Tables, assets, pictures);
        var updated = TextPictures.Prune(text with { PagePictures = pictures, Assets = assets });
        DocumentValidation.AssetBudget(updated.Assets);
        return updated;
    }
}

/// <summary>Removes a picture attached to a physical page.</summary>
public sealed record DeletePagePicture(Guid PictureId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [PictureId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text)
            throw new InvalidOperationException("当前文档不支持固定页图片。");
        int index = DocumentValidation.FindIndex(text.PagePictures, item => item.Picture.Id == PictureId);
        return index < 0 ? text : TextPictures.Prune(text with { PagePictures = text.PagePictures.RemoveAt(index) });
    }
}

internal static class TextPictures
{
    internal const int MaximumPictures = 4_000;

    internal static ImmutableDictionary<Guid, RasterAsset> WithAsset(ImmutableDictionary<Guid, RasterAsset> assets,
        TextPicture picture, RasterAsset? asset)
    {
        if (asset is null) return assets;
        asset.Validate();
        if (asset.Id != picture.AssetId)
            throw new InvalidDataException("图片对象与提供的原始资源不一致。");
        return assets.SetItem(asset.Id, asset);
    }

    internal static ImmutableArray<TextRun> Insert(ImmutableArray<TextRun> runs, int offset, TextRun item)
    {
        for (int i = 0; i < runs.Length; i++)
        {
            var run = runs[i];
            int length = run.Text.Length;
            if (offset == 0 && length > 0)
                return runs.Insert(i, item);
            if (offset < length)
                return runs.SetItem(i, run with { Text = run.Text[..offset] }).Insert(i + 1, item)
                    .Insert(i + 2, run with { Text = run.Text[offset..] });
            offset -= length;
        }
        return runs.Add(item);
    }

    internal static TextParagraph Reposition(TextParagraph previous, TextParagraph next, int start, int oldEnd, int newEnd)
    {
        if (!previous.Runs.Any(run => run.Picture is not null))
            return next;
        var supplied = next.Runs.Select(run => run.Picture?.Id).OfType<Guid>().ToHashSet();
        var runs = next.Runs;
        int position = 0;
        foreach (var run in previous.Runs)
        {
            if (run.Picture is { } picture && supplied.Add(picture.Id))
            {
                int offset = position < start ? position : position >= oldEnd ? position + newEnd - oldEnd : start;
                runs = Insert(runs, offset, run);
            }
            position += run.Text.Length;
        }
        return runs == next.Runs ? next : next with { Runs = runs };
    }

    internal static TextDocument Change(TextDocument text, int index, ImmutableArray<TextRun> runs,
        ImmutableDictionary<Guid, RasterAsset> assets)
    {
        var paragraphs = text.Paragraphs.SetItem(index, text.Paragraphs[index] with { Runs = runs.IsEmpty ? [new TextRun("")] : runs });
        DocumentValidation.TextBody(paragraphs, text.Tables, assets, text.PagePictures);
        var updated = Prune(text with { Paragraphs = paragraphs, Assets = assets });
        DocumentValidation.AssetBudget(updated.Assets);
        return updated;
    }

    internal static TextDocument Prune(TextDocument text)
    {
        if (text.Assets.IsEmpty)
            return text;
        var used = text.Paragraphs.Concat(text.Tables.SelectMany(table => table.Rows).SelectMany(row => row.Cells)
                .SelectMany(cell => cell.Paragraphs))
            .SelectMany(paragraph => paragraph.Runs).Select(run => (run.Picture ?? run.ContentControl?.Picture)?.AssetId).OfType<Guid>().ToHashSet();
        used.UnionWith(text.PagePictures.Select(placement => placement.Picture.AssetId));
        used.UnionWith(TextNumbering.Pictures(text).Select(picture => picture.AssetId));
        if (text.PageDecorations is { } first) used.UnionWith(first.AssetIds());
        foreach (var section in text.SectionBreaks)
            if (section.Decorations is { } decorations) used.UnionWith(decorations.AssetIds());
        foreach (var decorations in TextSectionBreakRevisions.RetainedDecorations(text))
            used.UnionWith(decorations.AssetIds());
        var assets = text.Assets.RemoveRange(text.Assets.Keys.Where(id => !used.Contains(id)));
        return ReferenceEquals(assets, text.Assets) ? text : text with { Assets = assets };
    }
}
