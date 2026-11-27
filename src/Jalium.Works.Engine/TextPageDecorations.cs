using System.Collections.Immutable;
using System.Xml;

namespace Jalium.Works.Engine;

public enum TextPageVariant { Regular, First, Even }
public enum TextPageBorderStyle { Solid, Dashed, Dotted, Double }
public enum TextPageBorderPages { All, First, ExceptFirst }

/// <summary>A centered text or raster watermark. Dimensions are measured in points.</summary>
public sealed record TextPageWatermark(string? Text = null, Guid? AssetId = null, string Color = "#52645C", string? Font = null,
    double Width = 300, double Height = 64, double Opacity = .17, double Rotation = -35);

public sealed record TextPageBorder(string Color = "#587267", double Width = 1.5, int Distance = 18,
    TextPageBorderStyle Style = TextPageBorderStyle.Solid, TextPageBorderPages Pages = TextPageBorderPages.All, bool OffsetFromText = false);

public sealed record TextPageDecorations(TextPageBorder? Border = null, TextPageWatermark? Regular = null,
    TextPageWatermark? First = null, TextPageWatermark? Even = null)
{
    public TextPageWatermark? ForVariant(TextPageVariant variant) => variant switch
    {
        TextPageVariant.First => First, TextPageVariant.Even => Even, _ => Regular
    };

    internal IEnumerable<Guid> AssetIds() => new[] { Regular?.AssetId, First?.AssetId, Even?.AssetId }.OfType<Guid>();
}

public sealed record SetTextPageDecorations(Guid? AfterParagraphId, TextPageDecorations? Decorations, RasterAsset? Asset = null) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => AfterParagraphId is { } id ? [id] : [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("当前文档不支持页面装饰。");
        if (Asset is { } image)
        {
            image.Validate();
            if (Decorations?.AssetIds().Contains(image.Id) != true) throw new InvalidDataException("水印图片与设置不匹配。");
            text = text with { Assets = text.Assets.SetItem(image.Id, image) };
        }
        if (AfterParagraphId is { } anchor)
        {
            int index = DocumentValidation.IndexOf(text.SectionBreaks, item => item.AfterParagraphId == anchor);
            var previous = text.SectionBreaks[index];
            if (previous.Decorations != Decorations)
                text = text with { SectionBreaks = text.SectionBreaks.SetItem(index, previous with { Decorations = Decorations }) };
        }
        else if (text.PageDecorations != Decorations) text = text with { PageDecorations = Decorations };
        if (ReferenceEquals(document, text)) return text;
        TextPageDecorationValidation.Check(Decorations, text.Assets);
        var updated = TextPictures.Prune(text);
        DocumentValidation.AssetBudget(updated.Assets);
        return updated;
    }
}

public sealed record SetTextPageBackground(string? Color) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("当前文档不支持页面底色。");
        TextPageDecorationValidation.CheckColor(Color);
        return text.PageBackgroundColor == Color ? text : text with { PageBackgroundColor = Color };
    }
}

internal static class TextPageDecorationValidation
{
    internal static void Check(TextPageDecorations? decorations, ImmutableDictionary<Guid, RasterAsset> assets)
    {
        if (decorations is null) return;
        if (decorations.Border is { } border && (!ValidColor(border.Color) || !double.IsFinite(border.Width) || border.Width is < .25 or > 12 ||
            border.Distance is < 0 or > 31 || !Enum.IsDefined(border.Style) || !Enum.IsDefined(border.Pages)))
            throw new InvalidDataException("页面边框的颜色、宽度或距离超出支持范围。");
        Check(decorations.Regular, assets);
        Check(decorations.First, assets);
        Check(decorations.Even, assets);
    }

    private static void Check(TextPageWatermark? watermark, ImmutableDictionary<Guid, RasterAsset> assets)
    {
        if (watermark is null) return;
        if ((watermark.Text is null) == (watermark.AssetId is null) || watermark.AssetId is { } id && !assets.ContainsKey(id) ||
            watermark.Text is { } text && !Printable(text, 120) ||
            watermark.Font is { } font && (!Printable(font, 120) || font.Contains('\'')) || !ValidColor(watermark.Color) ||
            !Dimensions(watermark.Width) || !Dimensions(watermark.Height) || !double.IsFinite(watermark.Opacity) ||
            watermark.Opacity is < .01 or > 1 || !double.IsFinite(watermark.Rotation) || Math.Abs(watermark.Rotation) > 360)
            throw new InvalidDataException("水印的文字、图片、尺寸或透明度无效。");
    }

    internal static void CheckColor(string? color)
    {
        if (color is not null && !ValidColor(color)) throw new InvalidDataException("颜色需要使用 #RRGGBB 格式。");
    }

    internal static bool ValidColor(string? color) => color is { Length: 7 } && color[0] == '#' && color.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") == -1;

    internal static bool Dimensions(double size) => double.IsFinite(size) && size is >= 1 and <= 14_400;

    internal static bool Printable(string value, int length)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > length || value.Any(char.IsControl)) return false;
        try { XmlConvert.VerifyXmlChars(value); return true; }
        catch (XmlException) { return false; }
    }
}
