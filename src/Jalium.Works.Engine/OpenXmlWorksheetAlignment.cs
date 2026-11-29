using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static CellStyle ReadWorkbookAlignment(XElement? alignment, string part, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (alignment is null) return new();
        string? horizontal = Attr(alignment, "horizontal");
        string? vertical = Attr(alignment, "vertical");
        int indent = Integer(Attr(alignment, "indent"));
        int rotation = Integer(Attr(alignment, "textRotation"));
        if (horizontal is not (null or "general" or "left" or "center" or "right" or "centerContinuous" or "fill" or "justify" or "distributed") ||
            vertical is not (null or "bottom" or "center" or "top" or "justify" or "distributed") ||
            indent is < 0 or > 250 || rotation is not (>= 0 and <= 180 or CellStyle.StackedTextRotation) ||
            Attr(alignment, "readingOrder") is not (null or "0") || Attr(alignment, "relativeIndent") is not (null or "0") ||
            Attr(alignment, "justifyLastLine") is not (null or "0" or "false") ||
            !HasOnlyAttributes(alignment, "horizontal", "vertical", "indent", "textRotation", "wrapText", "shrinkToFit",
                "readingOrder", "relativeIndent", "justifyLastLine"))
            notices.Add(Loss("XLS-ALIGNMENT", part, "部分单元格对齐属性超出支持范围。"));
        return new CellStyle
        {
            HorizontalAlignment = horizontal switch
            {
                "left" => CellHorizontalAlignment.Left,
                "center" => CellHorizontalAlignment.Center,
                "right" => CellHorizontalAlignment.Right,
                "centerContinuous" => CellHorizontalAlignment.CenterAcross,
                "fill" => CellHorizontalAlignment.Fill,
                "justify" => CellHorizontalAlignment.Justify,
                "distributed" => CellHorizontalAlignment.Distributed,
                _ => CellHorizontalAlignment.General
            },
            VerticalAlignment = vertical switch
            {
                "center" => CellVerticalAlignment.Center,
                "top" => CellVerticalAlignment.Top,
                "justify" => CellVerticalAlignment.Justify,
                "distributed" => CellVerticalAlignment.Distributed,
                _ => CellVerticalAlignment.Bottom
            },
            Indent = Math.Clamp(indent, 0, 250),
            WrapText = Attr(alignment, "wrapText") is "1" or "true",
            ShrinkToFit = Attr(alignment, "shrinkToFit") is "1" or "true",
            TextRotation = rotation switch { >= 0 and <= 90 => rotation, <= 180 and > 90 => 90 - rotation,
                CellStyle.StackedTextRotation => rotation, _ => 0 }
        };
    }

    private static XElement? WriteWorkbookAlignment(CellStyle style)
    {
        var horizontal = style.HorizontalAlignment switch
        {
            CellHorizontalAlignment.Left => "left",
            CellHorizontalAlignment.Center => "center",
            CellHorizontalAlignment.Right => "right",
            CellHorizontalAlignment.CenterAcross => "centerContinuous",
            CellHorizontalAlignment.Fill => "fill",
            CellHorizontalAlignment.Justify => "justify",
            CellHorizontalAlignment.Distributed => "distributed",
            _ => null
        };
        var vertical = style.VerticalAlignment switch
        {
            CellVerticalAlignment.Center => "center",
            CellVerticalAlignment.Top => "top",
            CellVerticalAlignment.Justify => "justify",
            CellVerticalAlignment.Distributed => "distributed",
            _ => null
        };
        if (horizontal is null && vertical is null && style.Indent == 0 && style.TextRotation == 0 && !style.WrapText && !style.ShrinkToFit)
            return null;
        return new XElement(S + "alignment",
            horizontal is null ? null : new XAttribute("horizontal", horizontal),
            vertical is null ? null : new XAttribute("vertical", vertical),
            style.Indent == 0 ? null : new XAttribute("indent", style.Indent),
            style.TextRotation == 0 ? null : new XAttribute("textRotation", style.TextRotation < 0 ? 90 - style.TextRotation : style.TextRotation),
            style.WrapText ? new XAttribute("wrapText", 1) : null,
            style.ShrinkToFit ? new XAttribute("shrinkToFit", 1) : null);
    }
}
