using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, MaxDepth = 12, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(ImmutableDictionary<Guid, WorksheetPivotChartSeriesStyle>))]
internal sealed partial class NativePivotChartStylesJson : JsonSerializerContext;

internal static partial class OpenXmlFormat
{
    private static readonly XNamespace Chart2010 = "http://schemas.microsoft.com/office/drawing/2007/8/2/chart";
    private static readonly XNamespace Chart2014 = "http://schemas.microsoft.com/office/drawing/2014/chart";
    private static readonly XNamespace PivotChartMetadata = "urn:jalium:works:spreadsheet:pivot-chart:1";
    private const string PivotChartButtonsUri = "{781A3756-C4B2-4CAC-9D66-4F8BD8637D16}";
    private const string PivotChartExpansionUri = "{E28EC0CA-F0BB-4C9C-879D-F8772B89E7AC}";
    private const string PivotChartStylesUri = "{812C237E-1372-46A9-8A16-723FB479C44B}";

    private static readonly (string Name, WorksheetPivotChartButtons Button)[] PivotChartDropZones =
    [
        ("dropZoneFilter", WorksheetPivotChartButtons.ReportFilters),
        ("dropZoneCategories", WorksheetPivotChartButtons.Categories),
        ("dropZoneData", WorksheetPivotChartButtons.Values),
        ("dropZoneSeries", WorksheetPivotChartButtons.Series)
    ];

    private sealed record PivotChartReference(string? Sheet, string Table, string Part, int FormatId,
        WorksheetPivotChartButtons Buttons, bool Expand, ImmutableDictionary<Guid, WorksheetPivotChartSeriesStyle> Styles)
    {
        internal ImmutableDictionary<int, WorksheetChartSeriesFormatting> Paints { get; init; } =
            ImmutableDictionary<int, WorksheetChartSeriesFormatting>.Empty;
    }

    private sealed record PivotChartFormat(int Index, int Measure, ImmutableArray<FormulaValue> Members,
        WorksheetChartSeriesFormatting? Appearance = null);

    private sealed class PivotChartImport
    {
        private readonly Dictionary<Guid, PivotChartReference> _sources = [];
        private readonly Dictionary<Guid, ILookup<int, PivotChartFormat>> _formats = [];

        internal void Attach(Guid chartId, PivotChartReference source) => _sources.Add(chartId, source);

        internal void RememberFormats(WorkbookPivotDefinition definition, XElement table, XElement[] metadata,
            FormulaValue[][] members, int[] fieldOrder)
        {
            if (Child(table, "chartFormats") is not { } formats) return;
            var entries = new List<(int Chart, PivotChartFormat Format)>();
            foreach (var format in Items(formats, "chartFormat").Take(4096))
            {
                int chart = Integer(Attr(format, "chart"), -1);
                int index = Integer(Attr(format, "format"), -1);
                if (chart < 0 || index < 0 || Attr(format, "series") is "0" or "false") continue;
                int measure = -1;
                var values = new Dictionary<int, FormulaValue>();
                foreach (var reference in Items(Child(Child(format, "pivotArea"), "references"), "reference"))
                {
                    int position = Integer(Attr(Child(reference, "x"), "v"), 0);
                    if (!uint.TryParse(Attr(reference, "field"), NumberStyles.None, CultureInfo.InvariantCulture, out uint raw)) continue;
                    if (raw == uint.MaxValue - 1) { measure = position; continue; }
                    if (raw >= fieldOrder.Length || position < 0) continue;
                    int field = fieldOrder[raw];
                    var item = Items(Child(metadata[field], "items"), "item").Skip(position).FirstOrDefault();
                    int itemIndex = Integer(Attr(item, "x"), -1);
                    if ((uint)itemIndex < members[field].Length) values.TryAdd(field, members[field][itemIndex]);
                }
                if ((uint)measure >= definition.Measures.Length) continue;
                var key = definition.ColumnFields.TakeWhile(values.ContainsKey).Select(field => values[field]).ToImmutableArray();
                if (key.Length != values.Count) continue;
                entries.Add((chart, new(index, measure, key)));
            }
            if (entries.Count > 0) _formats[definition.Id] = entries.ToLookup(entry => entry.Chart, entry => entry.Format);
        }

        internal WorkbookDocument Finish(WorkbookDocument workbook, ImmutableArray<CompatibilityNotice>.Builder notices)
        {
            if (_sources.Count == 0) return workbook;
            var sheets = workbook.Sheets;
            var projections = new Dictionary<Guid, WorkbookPivotCharts.Data>();
            for (int index = 0; index < sheets.Length; index++)
            {
                var sheet = sheets[index];
                var charts = sheet.Charts;
                for (int position = 0; position < charts.Length; position++)
                {
                    var chart = charts[position];
                    if (!_sources.TryGetValue(chart.Id, out var link)) continue;
                    var candidates = sheets.Where(item => link.Sheet is null || WorkbookSlicers.SameField(item.Name, link.Sheet))
                        .SelectMany(item => item.PivotTables.Where(table => WorkbookSlicers.SameField(table.Definition.Name, link.Table))
                            .Select(table => (Sheet: item, Table: table))).Take(2).ToArray();
                    if (candidates is [var source])
                    {
                        string? caption = source.Table.Definition.ColumnFields.IsEmpty && source.Table.Definition.Measures.Length == 1
                            ? chart.Series.FirstOrDefault()?.Name : null;
                        try
                        {
                            if (!projections.TryGetValue(source.Table.Definition.Id, out var projection))
                                projections.Add(source.Table.Definition.Id, projection = WorkbookPivotCharts.Describe(source.Table));
                            var styles = link.Styles;
                            if (_formats.TryGetValue(source.Table.Definition.Id, out var formats))
                                foreach (var format in formats[link.FormatId])
                                {
                                    if (!link.Paints.TryGetValue(format.Index, out var paint)) continue;
                                    var definition = source.Table.Definition;
                                    var cache = projection.State.LayoutCache;
                                    var style = WorkbookPivotCharts.SeriesStyle(definition, cache, format.Measure, format.Members, paint);
                                    var key = WorkbookPivotCharts.SeriesKey(definition, cache, format.Members, definition.Measures[format.Measure], style.Measure);
                                    if (!styles.ContainsKey(key)) styles = styles.Add(key, style);
                                }
                            var bound = chart with
                            {
                                Pivot = new(source.Sheet.Id, source.Table.Definition.Id, link.Buttons)
                                {
                                    ShowExpandCollapse = link.Expand,
                                    AggregateCaption = WorkbookSlicers.ValidLabel(caption) ? caption : null,
                                    SeriesStyles = styles
                                }
                            };
                            charts = charts.SetItem(position, WorkbookPivotCharts.Build(bound, source.Table, projection, import: true));
                            continue;
                        }
                        catch (WorksheetPivotException) { }
                    }
                    notices.Add(Loss("XLS-PIVOT-CHART-SOURCE", link.Part,
                        "透视图可显示已保存的数据。其源透视表需要随原文件保留。"));
                    charts = charts.SetItem(position, chart with
                    {
                        Pivot = new(Guid.Empty, Guid.Empty, WorksheetPivotChartButtons.None) { ShowExpandCollapse = false }
                    });
                }
                if (charts != sheet.Charts) sheets = sheets.SetItem(index, sheet with { Charts = charts });
            }
            return workbook with { Sheets = sheets };
        }
    }

    private static PivotChartReference? ReadPivotChartReference(XElement space, string part)
    {
        var source = space.Element(ChartXml + "pivotSource") ??
            space.Descendants(XName.Get("pivotSource", "http://schemas.microsoft.com/office/drawing/2012/chart")).FirstOrDefault();
        if (Child(source, "name")?.Value is not { Length: > 0 and <= 1024 } text) return null;
        int bracket = text.LastIndexOf(']');
        var reference = text[(bracket + 1)..];
        int separator = reference.LastIndexOf('!');
        string? sheet = separator < 0 ? null : reference[..separator];
        if (sheet is { Length: > 0 } && sheet.EndsWith('\''))
            sheet = sheet.Trim('\'').Replace("''", "'", StringComparison.Ordinal);
        string table = reference[(separator + 1)..].Trim();
        if (!WorkbookSlicers.ValidLabel(table)) return null;
        var options = space.Descendants(Chart2010 + "pivotOptions").FirstOrDefault();
        var buttons = options is null ? WorksheetPivotChartButtons.All : WorksheetPivotChartButtons.None;
        if (options is not null && ChartOption(options, "dropZonesVisible", false))
            foreach (var (name, button) in PivotChartDropZones)
                if (ChartOption(options, name, false)) buttons |= button;
        var expand = space.Descendants(Chart2014 + "showExpandCollapseFieldButtons").FirstOrDefault();
        var styles = ImmutableDictionary<Guid, WorksheetPivotChartSeriesStyle>.Empty;
        if (space.Descendants(PivotChartMetadata + "styles").FirstOrDefault()?.Value is { Length: > 0 and <= 524288 } json)
        {
            try
            {
                var restored = JsonSerializer.Deserialize(json, NativePivotChartStylesJson.Default.ImmutableDictionaryGuidWorksheetPivotChartSeriesStyle);
                if (restored is { Count: <= 4096 } && restored.All(pair => pair.Key != Guid.Empty && pair.Value is { Formatting: not null }))
                    styles = restored;
            }
            catch (JsonException) { }
        }
        return new(sheet, table, part, Integer(Val(source, "fmtId"), 0), buttons, Attr(expand, "val") is "1" or "true", styles);

        static bool ChartOption(XElement parent, string name, bool fallback) =>
            parent.Element(Chart2010 + name) is { } item ? Attr(item, "val") is "1" or "true" : fallback;
    }

    private static ImmutableDictionary<int, WorksheetChartSeriesFormatting> ReadPivotChartPaints(XElement chart, WorksheetChartKind kind)
    {
        var styles = ImmutableDictionary.CreateBuilder<int, WorksheetChartSeriesFormatting>();
        foreach (var format in Items(Child(chart, "pivotFmts"), "pivotFmt").Take(4096))
            if (Integer(Val(format, "idx"), -1) is >= 0 and var index && ReadWorksheetSeriesFormatting(format, kind) is { } paint)
                styles.TryAdd(index, paint);
        return styles.ToImmutable();
    }

    private static bool TryReadPivotChartLabels(XElement reference, int maximumPoints, out WorksheetChartSource? result)
    {
        result = null;
        var cache = reference.Element(ChartXml + "multiLvlStrCache");
        int count = Integer(Val(cache, "ptCount"));
        if (count < 0 || count > maximumPoints) return false;
        var levels = cache?.Elements(ChartXml + "lvl").Take(33).Reverse().ToArray() ?? [];
        if (levels.Length > 32 || (long)levels.Length * count > 8 * WorkbookPivotCharts.MaximumPoints) return false;
        var labels = new string?[levels.Length][];
        for (int level = 0; level < levels.Length; level++)
        {
            var values = labels[level] = new string?[count];
            foreach (var point in levels[level].Elements(ChartXml + "pt"))
            {
                int position = Integer(Attr(point, "idx"), -1);
                if ((uint)position >= count || values[position] is not null) return false;
                values[position] = point.Element(ChartXml + "v")?.Value ?? "";
            }
            for (int index = 1; index < count; index++)
                values[index] ??= values[index - 1];
        }
        result = new WorksheetChartSource(null, WorksheetChartDataKind.Labels)
        {
            Cache = [.. Enumerable.Range(0, count).Select(index =>
                FormulaValue.String(string.Join(" ", labels.Select(level => level[index]).Where(label => !string.IsNullOrEmpty(label)))))]
        };
        return true;
    }

    private sealed class PivotChartExport
    {
        private readonly Dictionary<Guid, PivotChartOutput> _charts = [];
        private readonly Dictionary<Guid, List<PivotChartOutput>> _reports = [];

        internal PivotChartExport(WorkbookDocument workbook, DocumentFormat format)
        {
            foreach (var chart in workbook.Sheets.SelectMany(sheet => sheet.Charts))
            {
                if (chart.Pivot is not { IsLinked: true } link || WorkbookPivotCharts.Resolve(workbook, link) is not { } source ||
                    HasGroupedCalculatedItems(source.Table.Definition)) continue;
                if (!_reports.TryGetValue(link.PivotId, out var charts)) _reports.Add(link.PivotId, charts = []);
                var data = charts.Count > 0 ? charts[0].Data : WorkbookPivotCharts.Describe(source.Table);
                var formats = SeriesFormats(chart, source.Table, data);
                var output = new PivotChartOutput(chart, "Workbook" + DocumentStore.Extension(format), source.Sheet.Name,
                    source.Table, data, charts.Count, formats);
                charts.Add(output);
                _charts.Add(chart.Id, output);
            }
        }

        private static ImmutableArray<PivotChartFormat> SeriesFormats(WorksheetChart chart, WorkbookPivotTable table,
            WorkbookPivotCharts.Data data)
        {
            var formats = ImmutableArray.CreateBuilder<PivotChartFormat>();
            for (int index = 0; index < chart.Series.Length; index++)
            {
                var series = data.Series[index];
                formats.Add(new(index, series.Measure, series.Members, chart.Series[index].Formatting));
            }

            var link = chart.Pivot!;
            var active = chart.Series.Select(series => series.PivotKey).ToHashSet();
            var inactive = link.SeriesStyles.Where(pair => !active.Contains(pair.Key) && pair.Value.Formatting.Color is not null).ToArray();
            if (inactive.Length == 0) return formats.ToImmutable();
            var definition = table.Definition;
            var layout = data.State.LayoutCache;
            var fields = definition.ColumnFields;
            var members = fields.Select(field => WorkbookPivots.MembersFor(layout, field, includeMissing: true)
                .ToHashSet(new WorkbookPivots.MemberComparer())).ToArray();
            foreach (var entry in inactive)
            {
                var style = entry.Value;
                if (style.Columns.Length > fields.Length) continue;
                int measure = -1;
                for (int index = 0; index < definition.Measures.Length; index++)
                {
                    var value = definition.Measures[index];
                    if (!WorkbookSlicers.SameField(WorkbookPivots.Caption(value, layout.Fields), style.Measure) ||
                        !WorkbookSlicers.SameField(layout.Fields[value.Field], style.SourceField)) continue;
                    measure = index;
                    break;
                }
                if (measure < 0) continue;
                var path = ImmutableArray.CreateBuilder<FormulaValue>(style.Columns.Length);
                for (int index = 0; index < style.Columns.Length; index++)
                {
                    var member = style.Columns[index];
                    if (!WorkbookSlicers.SameField(layout.Fields[fields[index]], member.Field) ||
                        !members[index].TryGetValue(member.Value, out var value)) break;
                    path.Add(value);
                }
                if (path.Count == style.Columns.Length)
                    formats.Add(new(formats.Count, measure, path.MoveToImmutable(), style.Formatting));
            }
            return formats.ToImmutable();
        }

        internal PivotChartOutput? Chart(Guid id) => _charts.GetValueOrDefault(id);
        internal IReadOnlyList<PivotChartOutput> Report(Guid id) => _reports.TryGetValue(id, out var list) ? list : [];
    }

    private sealed record PivotChartOutput(WorksheetChart Chart, string WorkbookName, string Sheet, WorkbookPivotTable Report,
        WorkbookPivotCharts.Data Data, int FormatId, ImmutableArray<PivotChartFormat> Formats)
    {
        internal XElement Source() => new(ChartXml + "pivotSource",
            new XElement(ChartXml + "name", $"[{WorkbookName}]{Sheet}!{Report.Definition.Name}"), ChartValue("fmtId", FormatId));

        internal XElement? Paints()
        {
            var paints = Formats.Where(format => format.Appearance?.Color is not null)
                .Select(format => new XElement(ChartXml + "pivotFmt", ChartValue("idx", format.Index),
                    WriteWorksheetSeriesPaint(format.Appearance, Chart.Kind))).ToArray();
            return paints.Length == 0 ? null : new XElement(ChartXml + "pivotFmts", paints);
        }

        internal XElement Extensions()
        {
            var link = Chart.Pivot!;
            var zones = new XElement(Chart2010 + "pivotOptions",
                PivotChartDropZones.Select(item => new XElement(Chart2010 + item.Name,
                    new XAttribute("val", link.Buttons.HasFlag(item.Button) ? 1 : 0))),
                new XElement(Chart2010 + "dropZonesVisible", new XAttribute("val", link.Buttons == WorksheetPivotChartButtons.None ? 0 : 1)));
            var expand = new XElement(Chart2014 + "pivotOptions16",
                new XElement(Chart2014 + "showExpandCollapseFieldButtons", new XAttribute("val", link.ShowExpandCollapse ? 1 : 0)));
            var visible = Chart.Series.Select(series => series.PivotKey).ToHashSet();
            var inactive = link.SeriesStyles.Where(pair => !visible.Contains(pair.Key)).ToImmutableDictionary();
            return new(ChartXml + "extLst",
                new XElement(ChartXml + "ext", new XAttribute("uri", PivotChartButtonsUri), zones),
                new XElement(ChartXml + "ext", new XAttribute("uri", PivotChartExpansionUri), expand),
                inactive.IsEmpty ? null : new XElement(ChartXml + "ext", new XAttribute("uri", PivotChartStylesUri),
                    new XElement(PivotChartMetadata + "styles",
                        JsonSerializer.Serialize(inactive, NativePivotChartStylesJson.Default.ImmutableDictionaryGuidWorksheetPivotChartSeriesStyle))));
        }

        internal XElement Source(string element, int index, WorksheetChartSource source, WorksheetChartVector vector)
        {
            var pivot = Report.Definition;
            var state = Data.State;
            int top = pivot.Anchor.Row + state.FilterRows;
            int header = top + state.HeaderRows - 1;
            int first = Math.Min(header + 1, Report.Output.Bottom);
            int column = pivot.Anchor.Column + Data.Series[index].Column;
            int labelColumn = pivot.Anchor.Column + state.LabelColumns - 1;
            var formula = element switch
            {
                "tx" => Formula(pivot.ColumnFields.IsEmpty ? header : top + state.FirstHeaderRow, column, header, column),
                "cat" => Formula(first, pivot.Anchor.Column, Report.Output.Bottom, labelColumn),
                _ => Formula(first, column, Report.Output.Bottom, column)
            };
            if (element == "cat" && pivot.RowFields.Length > 1)
            {
                var levels = Enumerable.Range(0, pivot.RowFields.Length).Reverse().Select(level =>
                    new XElement(ChartXml + "lvl", Data.Categories.Select((item, position) => level >= item.Levels.Length ||
                        position > 0 && item.Levels.Take(level + 1).SequenceEqual(Data.Categories[position - 1].Levels.Take(level + 1))
                        ? null : new XElement(ChartXml + "pt", new XAttribute("idx", position),
                            new XElement(ChartXml + "v", item.Levels[level])))));
                return new(ChartXml + "cat", new XElement(ChartXml + "multiLvlStrRef", new XElement(ChartXml + "f", formula[1..]),
                    new XElement(ChartXml + "multiLvlStrCache", ChartValue("ptCount", vector.Points.Length), levels)));
            }
            return WriteChartSource(element, source with { Formula = formula }, vector);
        }

        private string Formula(int row, int column, int endRow, int endColumn)
        {
            string first = Absolute(row, column);
            string last = Absolute(endRow, endColumn);
            return "='" + Sheet.Replace("'", "''", StringComparison.Ordinal) + "'!" + first + (first == last ? "" : ":" + last);

            static string Absolute(int row, int col) =>
                "$" + CellAddress.ColumnLabel(col) + "$" + (row + 1).ToString(CultureInfo.InvariantCulture);
        }
    }

    private static XElement? WritePivotChartFormats(IReadOnlyList<PivotChartOutput> charts,
        Dictionary<FormulaValue, int>[] itemPositions)
    {
        if (charts.Count == 0) return null;
        var formats = charts.SelectMany(chart => chart.Formats.Select(format => WriteFormat(chart, format)));
        return CountedPivotElement("chartFormats", formats);

        XElement WriteFormat(PivotChartOutput chart, PivotChartFormat band)
        {
            var fields = chart.Report.Definition.ColumnFields;
            var references = new List<XElement> { ChartFormatReference(uint.MaxValue - 1, band.Measure) };
            for (int position = 0; position < band.Members.Length; position++)
            {
                int field = fields[position];
                references.Add(ChartFormatReference((uint)field, itemPositions[field][band.Members[position]]));
            }
            return new(S + "chartFormat", new XAttribute("chart", chart.FormatId), new XAttribute("format", band.Index),
                new XAttribute("series", 1), new XElement(S + "pivotArea", new XAttribute("type", "data"),
                    new XAttribute("outline", 0), new XAttribute("fieldPosition", 0), CountedPivotElement("references", references)));
        }
    }

    private static XElement ChartFormatReference(uint field, int item) => new(S + "reference", new XAttribute("field", field),
        new XAttribute("count", 1), new XAttribute("selected", 0), new XElement(S + "x", new XAttribute("v", item)));
}
