using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string SparklineExtensionUri = "{05C60535-1F16-4FD2-B633-F4F36F0B64E0}";
    private static readonly XNamespace SparklineXml = "http://schemas.microsoft.com/office/spreadsheetml/2009/9/main";
    private static readonly XNamespace SpreadsheetFormulaXml = "http://schemas.microsoft.com/office/excel/2006/main";
    private static readonly XNamespace SpreadsheetRevision2Xml = "http://schemas.microsoft.com/office/spreadsheetml/2015/revision2";
    private static readonly string[] SparklineThemeKeys = ["lt1", "dk1", "lt2", "dk2", "accent1", "accent2", "accent3", "accent4", "accent5", "accent6", "hlink", "folHlink"];
    private static readonly string[] SparklineDefaultTheme = ["FFFFFF", "000000", "E7E6E6", "44546A", "4472C4", "ED7D31", "A5A5A5", "FFC000", "5B9BD5", "70AD47", "0563C1", "954F72"];

    private static bool IsSparklineExtension(XElement element) =>
        string.Equals(Attr(element, "uri"), SparklineExtensionUri, StringComparison.OrdinalIgnoreCase) &&
        element.Elements().Take(2).ToArray() is [var groups] && groups.Name == SparklineXml + "sparklineGroups";

    private static ImmutableArray<Worksheet> ReadSparklines(PackageReader package, string workbookPart,
        ImmutableArray<Worksheet> sheets, IReadOnlyList<KeyValuePair<string, XElement>?> extensions,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (extensions.All(extension => extension is null)) return sheets;
        var byName = sheets.ToDictionary(sheet => sheet.Name, StringComparer.OrdinalIgnoreCase);
        string? themePath = package.Related(workbookPart, "theme");
        var scheme = themePath is not null ? ChildrenDeep(package.TryXml(themePath), "clrScheme").FirstOrDefault() : null;
        var ids = new HashSet<Guid>();
        int totalMembers = 0;
        long totalSourceCells = 0;
        for (int sheetIndex = 0; sheetIndex < sheets.Length; sheetIndex++)
        {
            if (extensions[sheetIndex] is not { } extension) continue;
            var sheet = sheets[sheetIndex];
            var groups = ImmutableArray.CreateBuilder<WorksheetSparklineGroup>();
            var destinations = new HashSet<CellAddress>();
            bool incomplete = false;
            int index = 0;
            foreach (var native in extension.Value.Elements(SparklineXml + "sparklineGroup"))
            {
                package.CheckCancellation();
                if (ids.Count == WorkbookSparklines.MaximumGroups || totalMembers == WorkbookSparklines.MaximumMembers) { incomplete = true; break; }
                Guid fallbackId = package.Identity(SparklineKey(sheetIndex, index++));
                Guid id = Guid.TryParse((string?)native.Attribute(SpreadsheetRevision2Xml + "uid"), out var uid) && uid != Guid.Empty ? uid : fallbackId;
                if (ids.Contains(id) || native.Element(SpreadsheetFormulaXml + "f") is not null || Enabled(native, "dateAxis"))
                {
                    incomplete = true;
                    continue;
                }
                var members = ImmutableArray.CreateBuilder<WorksheetSparkline>();
                var memberAddresses = new HashSet<CellAddress>();
                long sourceCells = 0;
                bool invalid = false;
                foreach (var member in native.Element(SparklineXml + "sparklines")?.Elements(SparklineXml + "sparkline") ?? [])
                {
                    if (totalMembers + members.Count == WorkbookSparklines.MaximumMembers ||
                        !CellAddress.TryParse(member.Element(SpreadsheetFormulaXml + "sqref")?.Value, out var destination) ||
                        !TrySource(byName, sheet, member.Element(SpreadsheetFormulaXml + "f")?.Value, destination, out var series) ||
                        destinations.Contains(destination) || !memberAddresses.Add(destination) ||
                        sheet.MergeAt(destination) is { } merge && merge.Anchor != destination ||
                        totalSourceCells + (sourceCells += series.Source.Count) > WorkbookSparklines.MaximumSourceCells)
                    {
                        invalid = true;
                        break;
                    }
                    members.Add(series);
                }
                var kind = Attr(native, "type") switch
                {
                    null or "line" => WorksheetSparklineKind.Line, "column" => WorksheetSparklineKind.Column,
                    "stacked" => WorksheetSparklineKind.WinLoss, _ => (WorksheetSparklineKind)(-1)
                };
                var group = new WorksheetSparklineGroup(id, kind, members.ToImmutable())
                {
                    Blanks = Attr(native, "displayEmptyCellsAs") switch
                    {
                        null or "zero" => WorksheetSparklineBlanks.Zero, "gap" => WorksheetSparklineBlanks.Gap,
                        "span" => WorksheetSparklineBlanks.Connect, _ => (WorksheetSparklineBlanks)(-1)
                    },
                    Minimum = Axis(native, "minAxisType", "manualMin"), Maximum = Axis(native, "maxAxisType", "manualMax"),
                    ShowAxis = Enabled(native, "displayXAxis"), IncludeHidden = Enabled(native, "displayHidden"),
                    RightToLeft = Enabled(native, "rightToLeft"), LineWeight = Number(native, "lineWeight", .75),
                    Points = Flag("markers", WorksheetSparklinePoints.Markers) | Flag("first", WorksheetSparklinePoints.First) |
                        Flag("last", WorksheetSparklinePoints.Last) | Flag("high", WorksheetSparklinePoints.High) |
                        Flag("low", WorksheetSparklinePoints.Low) | Flag("negative", WorksheetSparklinePoints.Negative),
                    Colors = ReadSparklineColors(native, scheme, ref incomplete)
                };
                if (invalid || !WorkbookSparklines.ValidGroup(group)) { incomplete = true; continue; }
                ids.Add(id);
                destinations.UnionWith(memberAddresses);
                totalMembers += group.Members.Length;
                totalSourceCells += sourceCells;
                groups.Add(group);

                WorksheetSparklinePoints Flag(string name, WorksheetSparklinePoints value) => Enabled(native, name) ? value : 0;
            }
            if (incomplete)
                notices.Add(Loss("XLS-SPARKLINE-LIMITED", extension.Key, "日期轴、名称引用、无效或超出预算的迷你图以及特殊颜色可能仅随源文件保留。"));
            if (groups.Count != 0) sheets = sheets.SetItem(sheetIndex, sheet with { SparklineGroups = groups.ToImmutable() });
        }
        return sheets;

        static bool Enabled(XElement native, string name) => Attr(native, name) is "1" or "true";
        static double Number(XElement native, string name, double fallback) => Attr(native, name) is { } value
            ? double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : double.NaN
            : fallback;
        static WorksheetSparklineAxis Axis(XElement native, string attribute, string manual) => Attr(native, attribute) switch
        {
            null or "individual" => new(), "group" => new(WorksheetSparklineAxisMode.Group),
            "custom" => new(WorksheetSparklineAxisMode.Custom, Number(native, manual, double.NaN)), _ => new((WorksheetSparklineAxisMode)(-1))
        };
    }

    private static bool TrySource(Dictionary<string, Worksheet> sheets, Worksheet origin, string? formula, CellAddress destination, out WorksheetSparkline member)
    {
        member = null!;
        if (string.IsNullOrWhiteSpace(formula) || formula.Length > 160) return false;
        formula = formula.Trim().TrimStart('=');
        int separator = formula.LastIndexOf('!');
        if (separator >= 0)
        {
            string sheetName = formula[..separator];
            if (sheetName.Length >= 2 && sheetName[0] == '\'' && sheetName[^1] == '\'') sheetName = sheetName[1..^1].Replace("''", "'", StringComparison.Ordinal);
            if (!sheets.TryGetValue(sheetName, out origin!)) return false;
            formula = formula[(separator + 1)..];
        }
        int boundary = formula.IndexOf(':');
        if (!CellAddress.TryParse(boundary < 0 ? formula.AsSpan() : formula.AsSpan(0, boundary), out var first)) return false;
        var last = first;
        if (boundary >= 0 && !CellAddress.TryParse(formula.AsSpan(boundary + 1), out last)) return false;
        member = new(destination, origin.Id, new(new(Math.Min(first.Row, last.Row), Math.Min(first.Column, last.Column)),
            new(Math.Max(first.Row, last.Row), Math.Max(first.Column, last.Column))));
        return WorkbookSparklines.ValidMember(member);
    }

    private static WorksheetSparklineColors ReadSparklineColors(XElement group, XElement? scheme, ref bool incomplete)
    {
        var defaults = new WorksheetSparklineColors();
        bool lost = false;
        var result = new WorksheetSparklineColors(Read("colorSeries", defaults.Series), Read("colorNegative", defaults.Negative),
            Read("colorAxis", defaults.Axis), Read("colorMarkers", defaults.Markers), Read("colorFirst", defaults.First),
            Read("colorLast", defaults.Last), Read("colorHigh", defaults.High), Read("colorLow", defaults.Low));
        incomplete |= lost;
        return result;

        string Read(string name, string fallback)
        {
            if (group.Element(SparklineXml + name) is not { } node) return fallback;
            string? rgb = Attr(node, "rgb");
            int theme = Integer(Attr(node, "theme"), -1);
            if (rgb is null && theme >= 0 && theme < SparklineThemeKeys.Length)
            {
                var color = Child(scheme, SparklineThemeKeys[theme])?.Elements().FirstOrDefault();
                rgb = Attr(color, "lastClr") ?? Attr(color, "val") ?? SparklineDefaultTheme[theme];
            }
            int indexed = Integer(Attr(node, "indexed"), -1);
            if (rgb is null && indexed is 0 or 8 or 64) rgb = "000000";
            if (rgb is null && indexed is 1 or 9 or 65) rgb = "FFFFFF";
            if (rgb is null || !WorkbookSparklines.ValidColor("#" + rgb)) { lost = true; return fallback; }
            if (double.TryParse(Attr(node, "tint"), NumberStyles.Float, CultureInfo.InvariantCulture, out var tint) && tint is >= -1 and <= 1 && tint != 0)
                rgb = TintSparklineColor(rgb, tint);
            return "#" + (rgb.Length == 8 && rgb.StartsWith("FF", StringComparison.OrdinalIgnoreCase) ? rgb[2..] : rgb).ToUpperInvariant();
        }
    }

    private static string TintSparklineColor(string rgb, double tint)
    {
        ReadOnlySpan<char> channels = rgb.AsSpan(rgb.Length - 6);
        double red = byte.Parse(channels[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255d;
        double green = byte.Parse(channels[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255d;
        double blue = byte.Parse(channels[4..], NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255d;
        double max = Math.Max(red, Math.Max(green, blue)), min = Math.Min(red, Math.Min(green, blue));
        double lightness = (max + min) / 2;
        double adjusted = tint < 0 ? lightness * (1 + tint) : lightness + (1 - lightness) * tint;
        double chroma = max - min;
        double factor = chroma == 0 ? 0 : (1 - Math.Abs(2 * adjusted - 1)) / (1 - Math.Abs(2 * lightness - 1));
        return (rgb.Length == 8 ? rgb[..2] : "") + Channel(red) + Channel(green) + Channel(blue);

        string Channel(double value) => ((int)Math.Round(255 * Math.Clamp((value - lightness) * factor + adjusted, 0, 1))).ToString("X2", CultureInfo.InvariantCulture);
    }

    private static XElement? WriteSparklines(PackageWriter package, Worksheet sheet, IReadOnlyDictionary<Guid, string> sourceNames, int sheetIndex) =>
        sheet.SparklineGroups.IsEmpty ? null : new XElement(S + "extLst", new XElement(S + "ext", new XAttribute("uri", SparklineExtensionUri),
            new XElement(SparklineXml + "sparklineGroups", new XAttribute(XNamespace.Xmlns + "x14", SparklineXml),
                new XAttribute(XNamespace.Xmlns + "xm", SpreadsheetFormulaXml), sheet.SparklineGroups.Select((group, index) =>
                {
                    package.Identity(SparklineKey(sheetIndex, index), group.Id);
                    return new XElement(SparklineXml + "sparklineGroup", new XAttribute("type", group.Kind switch
                    {
                        WorksheetSparklineKind.Column => "column", WorksheetSparklineKind.WinLoss => "stacked", _ => "line"
                    }), new XAttribute("displayEmptyCellsAs", group.Blanks switch
                    {
                        WorksheetSparklineBlanks.Zero => "zero", WorksheetSparklineBlanks.Connect => "span", _ => "gap"
                    }), new XAttribute("lineWeight", group.LineWeight),
                    Axis("minAxisType", "manualMin", group.Minimum), Axis("maxAxisType", "manualMax", group.Maximum),
                    Flag("displayXAxis", group.ShowAxis), Flag("displayHidden", group.IncludeHidden), Flag("rightToLeft", group.RightToLeft),
                    Flag("markers", group.Points.HasFlag(WorksheetSparklinePoints.Markers)), Flag("first", group.Points.HasFlag(WorksheetSparklinePoints.First)),
                    Flag("last", group.Points.HasFlag(WorksheetSparklinePoints.Last)), Flag("high", group.Points.HasFlag(WorksheetSparklinePoints.High)),
                    Flag("low", group.Points.HasFlag(WorksheetSparklinePoints.Low)), Flag("negative", group.Points.HasFlag(WorksheetSparklinePoints.Negative)),
                    Color("colorSeries", group.Colors.Series), Color("colorNegative", group.Colors.Negative), Color("colorAxis", group.Colors.Axis),
                    Color("colorMarkers", group.Colors.Markers), Color("colorFirst", group.Colors.First), Color("colorLast", group.Colors.Last),
                    Color("colorHigh", group.Colors.High), Color("colorLow", group.Colors.Low),
                    new XElement(SparklineXml + "sparklines", group.Members.Select(member => new XElement(SparklineXml + "sparkline",
                        new XElement(SpreadsheetFormulaXml + "f", "'" + sourceNames[member.SourceSheetId].Replace("'", "''", StringComparison.Ordinal) + "'!" + member.Source),
                        new XElement(SpreadsheetFormulaXml + "sqref", member.Destination)))));
                }))));

    private static object?[] Axis(string name, string manual, WorksheetSparklineAxis axis) =>
        [new XAttribute(name, axis.Mode.ToString().ToLowerInvariant()), axis.Value is { } value ? new XAttribute(manual, value) : null];

    private static XAttribute? Flag(string name, bool enabled) => enabled ? new XAttribute(name, 1) : null;
    private static XElement Color(string name, string color) => new(SparklineXml + name, new XAttribute("rgb", (color.Length == 7 ? "FF" : "") + color[1..]));
    private static string SparklineKey(int sheet, int group) => $"sparkline:{sheet}:{group}";
}
