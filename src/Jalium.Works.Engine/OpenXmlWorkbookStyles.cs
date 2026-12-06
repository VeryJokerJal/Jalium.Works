using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly (WorksheetStyleParts Part, string Name)[] CellStyleFlags =
    [
        (WorksheetStyleParts.Font, "applyFont"), (WorksheetStyleParts.Number, "applyNumberFormat"),
        (WorksheetStyleParts.Alignment, "applyAlignment"), (WorksheetStyleParts.Fill, "applyFill"),
        (WorksheetStyleParts.Border, "applyBorder"), (WorksheetStyleParts.Protection, "applyProtection")
    ];

    private static int NormalFontIndex(XElement? styles)
    {
        var normal = Items(Child(styles, "cellStyles"), "cellStyle").FirstOrDefault(style => Attr(style, "builtinId") == "0");
        var format = Items(Child(styles, "cellStyleXfs"), "xf").ElementAtOrDefault(Math.Max(0, Integer(Attr(normal, "xfId"))));
        return Math.Max(0, Integer(Attr(format, "fontId")));
    }

    private static WorkbookGridFont? ReadWorkbookGridFont(XElement? styles, WorkbookFontTheme? fontTheme)
    {
        var font = Items(Child(styles, "fonts"), "font").ElementAtOrDefault(NormalFontIndex(styles));
        string? family = Attr(Child(font, "name"), "val");
        double points = Number(Attr(Child(font, "sz"), "val"), 11);
        var theme = ReadWorksheetFontRole(font);
        var color = ReadWorksheetCellColor(Child(font, "color"));
        return WorksheetThemeFontFamily.ValidFamily(family) && points is >= 1 and <= 409 &&
            (family != "Aptos" || points != 11 || theme != WorksheetThemeFontRole.None || color is not null)
            ? new(family!, points) { Theme = theme, ThemeScript = fontTheme?.Identify(theme, family), Color = color } : null;
    }

    private static CellStyle?[] ReadCellStyles(XElement? source, WorkbookGridFont? gridFont, WorkbookFontTheme? fontTheme, WorkbookColors palette, string part,
        ImmutableArray<CompatibilityNotice>.Builder notices, out ImmutableArray<WorksheetNamedStyle> namedStyles, out IReadOnlyDictionary<int, string> numberFormats)
    {
        var customFormats = new Dictionary<int, string>();
        numberFormats = customFormats;
        namedStyles = [];
        if (source is null)
            return [];
        var fonts = Items(Child(source, "fonts"), "font").ToArray();
        int normalFontIndex = NormalFontIndex(source);
        var fills = Items(Child(source, "fills"), "fill").ToArray();
        var borders = Items(Child(source, "borders"), "border").ToArray();
        var inherited = Items(Child(source, "cellStyleXfs"), "xf").ToArray();
        bool lostNumberFormat = false, limitedNumberFormat = false, limitedDecorations = false;
        foreach (var element in Items(Child(source, "numFmts"), "numFmt"))
        {
            if (Attr(element, "formatCode") is { } code && WorksheetNumberFormatting.IsStoredCode(code))
                customFormats.TryAdd(Integer(Attr(element, "numFmtId"), -1), code);
            else lostNumberFormat = true;
        }
        var catalog = ImmutableArray.CreateBuilder<WorksheetNamedStyle>();
        var byIndex = new Dictionary<int, WorksheetNamedStyle>();
        var names = new HashSet<string>(WorksheetNamedStyles.NameComparer);
        bool limitedNames = false;
        foreach (var element in Items(Child(source, "cellStyles"), "cellStyle"))
        {
            int id = Integer(Attr(element, "builtinId"), -1);
            string? name = Attr(element, "name");
            if (id == 0 || WorksheetNamedStyles.NameComparer.Equals(name, "Normal")) continue;
            int index = Integer(Attr(element, "xfId"), -1);
            if (!WorksheetNamedStyles.ValidName(name) || index < 0 || index >= inherited.Length ||
                catalog.Count == WorksheetNamedStyles.Maximum || !names.Add(name!))
            {
                limitedNames = true;
                continue;
            }
            var basis = inherited[index];
            var parts = WorksheetStyleParts.All;
            foreach (var (flag, attribute) in CellStyleFlags)
                if (Attr(basis, attribute) is "0" or "false") parts &= ~flag;
            var named = new WorksheetNamedStyle(name!, ReadStyle(basis), parts, id < 0 ? null : id, Flag(element, "hidden"));
            catalog.Add(named);
            byIndex.TryAdd(index, named);
        }
        namedStyles = catalog.ToImmutable();
        var result = Items(Child(source, "cellXfs"), "xf").Select(xf =>
        {
            var style = ReadStyle(xf);
            if (byIndex.TryGetValue(Integer(Attr(xf, "xfId"), -1), out var named))
            {
                var inheritedParts = named.Parts;
                var differences = WorksheetNamedStyles.Differences(style, named.Format);
                foreach (var (flag, attribute) in CellStyleFlags)
                    if (Attr(xf, attribute) is "1" or "true" || Attr(xf, attribute) is null && (differences & flag) != 0)
                        inheritedParts &= ~flag;
                return WorksheetNamedStyles.Overlay(style, named.Format, inheritedParts) with { NamedStyle = new(named.Name, inheritedParts) };
            }
            return style == new CellStyle() ? null : style;
        }).ToArray();
        if (limitedNames)
            notices.Add(Loss("XLS-CELL-STYLES", part, "部分命名单元格样式因结构或名称限制无法编辑。"));
        if (limitedDecorations)
            notices.Add(Loss("XLS-FORMATTING", part, "存在尚未支持的填充、边框或字体效果。"));
        if (limitedNumberFormat)
            notices.Add(new("XLS-NUMBER-FORMAT-DISPLAY", part, CompatibilityImpact.Limited, "部分数字格式以可读样式显示，格式代码或内置编号随 XLSX 保存。"));
        if (lostNumberFormat)
            notices.Add(Loss("XLS-NUMBER-FORMAT-INVALID", part, "缺失或超过格式代码长度限制的数字格式可能无法重写。"));
        return result;

        CellStyle ReadStyle(XElement xf)
        {
            int baseIndex = Integer(Attr(xf, "xfId"), -1);
            var baseStyle = baseIndex >= 0 && baseIndex < inherited.Length ? inherited[baseIndex] : null;
            int fontIndex = Facet("fontId", "applyFont");
            int fillIndex = Facet("fillId", "applyFill"), borderIndex = Facet("borderId", "applyBorder");
            int number = Facet("numFmtId", "applyNumberFormat");
            var font = fontIndex >= 0 && fontIndex < fonts.Length ? fonts[fontIndex] : null;
            var pattern = ReadWorksheetCellFill(fillIndex >= 0 && fillIndex < fills.Length ? fills[fillIndex] : null, ref limitedDecorations);
            var edges = ReadWorksheetCellBorders(borderIndex >= 0 && borderIndex < borders.Length ? borders[borderIndex] : null, ref limitedDecorations);
            var fontColor = Child(font, "color");
            bool isNormalFont = fontIndex == normalFontIndex;
            string? fontRgb = isNormalFont ? null : palette.Resolve(fontColor);
            var details = ReadWorksheetFontDetails(font, isNormalFont, fontTheme, ref limitedDecorations);
            string? fillRgb = pattern?.BaseColor(palette.Palette ?? WorkbookCellPalette.Default);
            string? rawCode = customFormats.GetValueOrDefault(number);
            string? builtInCode = rawCode is null ? WorksheetNumberFormatting.BuiltInCode(number) : null;
            var numeric = (rawCode, number) switch
            {
                (null, 4) => CellNumberFormat.Decimal, (null, 10) => CellNumberFormat.Percent, (null, 7) => CellNumberFormat.Currency,
                _ => WorksheetNumberFormatting.Category(rawCode ?? builtInCode)
            };
            int? builtIn = rawCode is null && number is > 0 and < 164 and not (4 or 7 or 10) ? number : null;
            if (rawCode is not null && !WorksheetNumberFormatting.SupportsCode(rawCode) || builtIn is not null && builtInCode is null)
                limitedNumberFormat = true;
            if (number >= 164 && rawCode is null) lostNumberFormat = true;
            if (rawCode is "yyyy-mm-dd" or "hh:mm:ss" or "yyyy-mm-dd hh:mm:ss")
                rawCode = null;
            var alignment = Child(xf, "alignment");
            string? applyAlignment = Attr(xf, "applyAlignment");
            if (baseIndex >= 0 && baseIndex < inherited.Length &&
                (applyAlignment is "0" or "false" || alignment is null && applyAlignment is not ("1" or "true")))
                alignment = Child(inherited[baseIndex], "alignment");
            var layout = ReadWorkbookAlignment(alignment, part, notices);
            string? family = Attr(Child(font, "name"), "val");
            double points = Number(Attr(Child(font, "sz"), "val"), 11);
            var protection = ReadCellProtection(xf, inherited);
            return new CellStyle(SpreadsheetFontFlag(font, "b"),
                fontRgb, fillRgb,
                numeric, SpreadsheetFontFlag(font, "i"))
            {
                PatternFill = pattern is { Pattern: WorksheetFillPattern.Solid, Foreground: { Source: WorksheetColorSource.Rgb, Tint: 0 } }
                    ? null : pattern,
                Borders = edges,
                HorizontalAlignment = layout.HorizontalAlignment, VerticalAlignment = layout.VerticalAlignment,
                Indent = layout.Indent, WrapText = layout.WrapText, ShrinkToFit = layout.ShrinkToFit, TextRotation = layout.TextRotation,
                FontFamily = !isNormalFont && WorksheetThemeFontFamily.ValidFamily(family) &&
                    (family != (gridFont?.Family ?? "Aptos") || gridFont?.Theme is WorksheetThemeFontRole.Major or WorksheetThemeFontRole.Minor &&
                        details?.Theme is null or WorksheetThemeFontRole.None) ? family : null,
                PointSize = points is >= 1 and <= 409 && points != (gridFont?.Points ?? 11) ? points : null,
                FontDetails = details,
                Locked = protection.Locked, HiddenFormula = protection.Hidden,
                NumberFormatCode = rawCode, BuiltInNumberFormatId = builtIn
            };
            int Facet(string id, string apply)
            {
                var local = Attr(xf, id);
                return Integer(baseStyle is not null && (local is null || Attr(xf, apply) is "0" or "false") ? Attr(baseStyle, id) : local);
            }
        }
    }

    private static XElement WriteCellStyles(IReadOnlyList<CellStyle> styles, WorkbookDocument workbook,
        IReadOnlyList<ConditionalCellFormat> differential,
        IReadOnlyList<WorksheetColorFilter> filterDifferential, IReadOnlyList<WorksheetColorFilter> sortDifferential,
        Dictionary<string, int>? numberFormats = null)
    {
        var codes = numberFormats ?? new Dictionary<string, int>(StringComparer.Ordinal);
        var fontIds = new Dictionary<(bool Bold, bool Italic, string Family, double Points, WorksheetFontDetails Details), int>();
        var fonts = new XElement(S + "fonts");
        var fillIds = new Dictionary<WorksheetPatternFill, int>
        {
            [new(WorksheetFillPattern.None)] = 0,
            [new(WorksheetFillPattern.Gray125)] = 1
        };
        var fills = new XElement(S + "fills", fillIds.Keys.Select(WriteWorksheetCellFill));
        var emptyBorder = new WorksheetCellBorders();
        var borderIds = new Dictionary<WorksheetCellBorders, int> { [emptyBorder] = 0 };
        var borders = new XElement(S + "borders", WriteWorksheetCellBorders(emptyBorder));
        var bases = new XElement(S + "cellStyleXfs", new XAttribute("count", workbook.NamedCellStyles.Length + 1));
        var master = new XElement(S + "cellStyles", new XAttribute("count", workbook.NamedCellStyles.Length + 1),
            new XElement(S + "cellStyle", new XAttribute("name", "Normal"), new XAttribute("xfId", 0), new XAttribute("builtinId", 0)));
        var ids = new Dictionary<string, (int Index, WorksheetNamedStyle Style)>(WorksheetNamedStyles.NameComparer);
        bases.Add(Format(new(), [], null));
        foreach (var named in workbook.NamedCellStyles)
        {
            int index = ids.Count + 1;
            ids.Add(named.Name, (index, named));
            bases.Add(Format(named.Format, CellStyleFlags.Where(flag => (named.Parts & flag.Part) == 0)
                .Select(flag => new XAttribute(flag.Name, 0)), null));
            master.Add(new XElement(S + "cellStyle", new XAttribute("name", named.Name), new XAttribute("xfId", index),
                named.BuiltInId is { } id ? new XAttribute("builtinId", id) : null,
                named.Hidden ? new XAttribute("hidden", 1) : null));
        }
        var formats = new XElement(S + "cellXfs", new XAttribute("count", styles.Count), styles.Select((style, index) =>
        {
            if (style.NamedStyle is { } link && ids.TryGetValue(link.Name, out var named))
            {
                var resolved = WorksheetNamedStyles.Resolve(style, named.Style)!;
                return Format(resolved, CellStyleFlags.Select(flag =>
                    new XAttribute(flag.Name, (named.Style.Parts & link.Inherited & flag.Part) == 0 ? 1 : 0)), named.Index);
            }
            var applied = WorksheetNamedStyles.Differences(new(), style);
            if (index > 0) applied |= WorksheetStyleParts.Font;
            return Format(style, CellStyleFlags.Where(flag => (applied & flag.Part) != 0)
                .Select(flag => new XAttribute(flag.Name, 1)), 0);
        }));
        fonts.SetAttributeValue("count", fontIds.Count);
        fills.SetAttributeValue("count", fillIds.Count);
        borders.SetAttributeValue("count", borderIds.Count);
        var formatsByCode = codes.Count == 0 ? null : new XElement(S + "numFmts", new XAttribute("count", codes.Count),
            codes.Select(pair => new XElement(S + "numFmt", new XAttribute("numFmtId", pair.Value), new XAttribute("formatCode", pair.Key))));
        return new XElement(S + "styleSheet", formatsByCode, fonts, fills, borders,
            bases, formats, master, WriteDifferentialFormats(differential, filterDifferential, sortDifferential),
            WriteWorkbookIndexedColors(workbook.CellPalette));

        XElement Format(CellStyle style, IEnumerable<XAttribute> flags, int? baseIndex)
        {
            var font = WorkbookStyleFont(style, workbook);
            if (!fontIds.TryGetValue(font, out int fontId))
            {
                fontId = fontIds.Count;
                fontIds.Add(font, fontId);
                fonts.Add(WriteWorksheetFont(font.Bold, font.Italic, font.Family, font.Points, font.Details));
            }
            int fillId = 0;
            var fill = WorkbookStyleFill(style);
            if (fill is not null && !fillIds.TryGetValue(fill, out fillId))
            {
                fillId = fillIds.Count;
                fillIds.Add(fill, fillId);
                fills.Add(WriteWorksheetCellFill(fill));
            }
            int borderId = 0;
            if (style.Borders is { IsEmpty: false } edge && !borderIds.TryGetValue(edge, out borderId))
            {
                borderId = borderIds.Count;
                borderIds.Add(edge, borderId);
                borders.Add(WriteWorksheetCellBorders(edge));
            }
            int number = StyleNumberFormatId(style, codes);
            return new XElement(S + "xf", new XAttribute("numFmtId", number), new XAttribute("fontId", fontId),
                new XAttribute("fillId", fillId), new XAttribute("borderId", borderId),
                baseIndex is { } value ? new XAttribute("xfId", value) : null, flags,
                WriteWorkbookAlignment(style), WriteCellProtection(style));
        }

    }

    private static int StyleNumberFormatId(CellStyle style, Dictionary<string, int> codes)
    {
        var (builtIn, code) = WorkbookStyleNumberFormat(style);
        if (code is null) return builtIn;
        if (codes.TryGetValue(code, out int existing)) return existing;
        int number = 164 + codes.Count;
        codes.Add(code, number);
        return number;
    }

    private static (bool Bold, bool Italic, string Family, double Points, WorksheetFontDetails Details) WorkbookStyleFont(
        CellStyle style, WorkbookDocument workbook)
    {
        var gridFont = workbook.GridFont;
        var details = style.FontDetails ?? new WorksheetFontDetails();
        var theme = details.Theme != WorksheetThemeFontRole.None ? details.Theme :
            style.FontFamily is null ? gridFont?.Theme ?? WorksheetThemeFontRole.None : WorksheetThemeFontRole.None;
        string? script = details.Theme != WorksheetThemeFontRole.None ? details.ThemeScript :
            theme == WorksheetThemeFontRole.None ? null : gridFont?.ThemeScript;
        var color = details.Color ?? (HexColor(style.Color) is { } rgb ? new(WorksheetColorSource.Rgb, rgb) : gridFont?.Color);
        string family = (workbook.FontTheme ?? WorkbookFontTheme.Default).Resolve(theme, script) ?? style.FontFamily ?? gridFont?.Family ?? "Aptos";
        return (style.Bold, style.Italic, family, style.PointSize ?? gridFont?.Points ?? 11,
            details with { Theme = theme, ThemeScript = script, Color = color });
    }

    private static WorksheetPatternFill? WorkbookStyleFill(CellStyle style) => style.PatternFill ?? (HexColor(style.Fill) is { } color
        ? new WorksheetPatternFill(WorksheetFillPattern.Solid, new(WorksheetColorSource.Rgb, color), new(WorksheetColorSource.Indexed, Index: 64))
        : null);

    private static (int BuiltIn, string? Code) WorkbookStyleNumberFormat(CellStyle style)
    {
        if (style.BuiltInNumberFormatId is { } id) return (id, null);
        if (style.NumberFormatCode is { } code) return (0, code);
        return style.NumberFormat switch
        {
            CellNumberFormat.General => (0, null), CellNumberFormat.Decimal => (4, null), CellNumberFormat.Percent => (10, null),
            CellNumberFormat.Currency => (7, null), _ => (0, WorksheetNumberFormatting.PresetCode(style.NumberFormat))
        };
    }
}
