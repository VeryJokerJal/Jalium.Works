using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

public enum WorksPasteFormatting { KeepSource, MatchDestination }

public sealed record WorksPasteNotice(string Code, string Message);

/// <summary>A table cell whose text is always literal. Pictures reference the clipboard's own asset set.</summary>
public sealed record WorksTableClipboardCell(string Text, int ColumnSpan, CellStyle? Style, ImmutableArray<TextPicture> Pictures)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetRichText? RichText { get; init; }
}

public sealed record WorksTableClipboardRow(ImmutableArray<WorksTableClipboardCell> Cells, bool Header);

/// <summary>Editable slide formatting and the displayed dimensions of the source table, in points.</summary>
public sealed record WorksSlideTableSource(SlideTable Table, double Width, double Height, string AlternateText = "", double Rotation = 0);

/// <summary>A self-contained table transfer, with widths in points and no references to the source session.</summary>
public sealed record WorksTableClipboard(ImmutableArray<double> ColumnWidths, ImmutableArray<WorksTableClipboardRow> Rows,
    ImmutableDictionary<Guid, RasterAsset> Assets, ImmutableArray<WorksPasteNotice> Notices)
{
    public ImmutableArray<CellRange> VerticalMerges { get; init; } = [];

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksSlideTableSource? Presentation { get; init; }
}

/// <summary>Editable chart data copied at a fixed revision. Dimensions are in points.</summary>
public sealed record WorksChartClipboard(SlideChart Chart, double Width, double Height, string AlternateText,
    ImmutableArray<WorksPasteNotice> Notices);

public static partial class WorksClipboard
{
    public const string TableFormat = "Jalium Works Table 1";
    public const string ChartFormat = "Jalium Works Chart 1";
    public const int MaximumTableCells = 20_000;
    internal const int MaximumTableCharacters = 2_000_000;
    private const int MaximumTableBytes = 24 * 1024 * 1024;
    private const int MaximumChartBytes = 2 * 1024 * 1024;
    internal const int MaximumPictureCount = 64;
    internal const int MaximumTableAssetBytes = 8 * 1024 * 1024;

    public static byte[] EncodeTable(WorksTableClipboard table)
    {
        Validate(table);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(table, WorksClipboardJson.Default.WorksTableClipboard);
        if (bytes.Length > MaximumTableBytes && table.Presentation is not null)
            return EncodeTable(PortableTable(table));
        if (bytes.Length > MaximumTableBytes) throw InvalidTable();
        return bytes;
    }

    internal static WorksTableClipboard PortableTable(WorksTableClipboard table) => table with
    {
        Presentation = null,
        Assets = ImmutableDictionary<Guid, RasterAsset>.Empty,
        Notices = table.Notices.Add(new("SLIDE-TABLE-CAPACITY", "原稿样式或图片项目符号超出剪贴板容量，将使用通用表格格式。"))
    };

    public static WorksTableClipboard DecodeTable(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is 0 or > MaximumTableBytes) throw InvalidTable();
        WorksTableClipboard table;
        try { table = JsonSerializer.Deserialize(bytes, WorksClipboardJson.Default.WorksTableClipboard) ?? throw InvalidTable(); }
        catch (JsonException error) { throw new InvalidDataException("剪贴板表格格式无效。", error); }
        Validate(table);
        return table;
    }

    public static byte[] EncodeChart(WorksChartClipboard chart)
    {
        Validate(chart);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(chart, WorksClipboardJson.Default.WorksChartClipboard);
        if (bytes.Length > MaximumChartBytes) throw InvalidChart();
        return bytes;
    }

    public static WorksChartClipboard DecodeChart(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is 0 or > MaximumChartBytes) throw InvalidChart();
        WorksChartClipboard chart;
        try { chart = JsonSerializer.Deserialize(bytes, WorksClipboardJson.Default.WorksChartClipboard) ?? throw InvalidChart(); }
        catch (JsonException error) { throw new InvalidDataException("剪贴板图表格式无效。", error); }
        Validate(chart);
        return chart;
    }

    public static string TableText(WorksTableClipboard table)
    {
        Validate(table);
        var text = new StringBuilder();
        for (int index = 0; index < table.Rows.Length; index++)
        {
            if (index > 0) text.Append("\r\n");
            var row = table.Rows[index];
            int column = 0;
            foreach (var cell in row.Cells)
            {
                if (column > 0) text.Append('\t');
                text.Append(DelimitedText.Escape(cell.Text, '\t'));
                text.Append('\t', cell.ColumnSpan - 1);
                column += cell.ColumnSpan;
            }
        }
        return text.ToString();
    }

    /// <summary>Provides an HTML representation of the table, including its embedded pictures.</summary>
    public static string TableHtml(WorksTableClipboard table)
    {
        Validate(table);
        var html = new StringBuilder("<table style=\"border-collapse:collapse\"><colgroup>");
        foreach (double width in table.ColumnWidths)
            html.Append("<col style=\"width:").Append(width.ToString("0.##", CultureInfo.InvariantCulture)).Append("pt\">");
        html.Append("</colgroup><tbody>");
        var merges = new TableMergeMap(table.VerticalMerges, table.Rows.Length, table.ColumnWidths.Length);
        for (int rowIndex = 0; rowIndex < table.Rows.Length; rowIndex++)
        {
            html.Append("<tr>");
            var row = table.Rows[rowIndex];
            string tag = row.Header ? "th" : "td";
            int column = 0;
            foreach (var cell in row.Cells)
            {
                var merge = merges.At(rowIndex, column);
                column += cell.ColumnSpan;
                if (merge is { } continued && rowIndex != continued.Top) continue;
                html.Append('<').Append(tag);
                if (cell.ColumnSpan > 1)
                    html.Append(" colspan=\"").Append(cell.ColumnSpan.ToString(CultureInfo.InvariantCulture)).Append('"');
                if (merge is { } owner)
                    html.Append(" rowspan=\"").Append((owner.Bottom - owner.Top + 1).ToString(CultureInfo.InvariantCulture)).Append('"');
                html.Append(" style=\"white-space:pre-wrap;vertical-align:top;text-align:");
                html.Append(cell.Style?.HorizontalAlignment switch
                {
                    CellHorizontalAlignment.Center => "center", CellHorizontalAlignment.Right => "right",
                    CellHorizontalAlignment.Justify => "justify", _ => "left"
                });
                if (cell.Style is { } style)
                {
                    if (style.Bold) html.Append(";font-weight:bold");
                    if (style.Italic) html.Append(";font-style:italic");
                    if (style.Color is { } ink) html.Append(";color:").Append(ink);
                    if (style.Fill is { } fill) html.Append(";background-color:").Append(fill);
                }
                html.Append("\">");
                AppendTableCellHtmlText(html, cell);
                foreach (var picture in cell.Pictures)
                {
                    var asset = table.Assets[picture.AssetId];
                    html.Append("<img alt=\"").Append(WebUtility.HtmlEncode(picture.AlternateText))
                        .Append("\" style=\"width:").Append(picture.Width.ToString("0.##", CultureInfo.InvariantCulture))
                        .Append("pt;height:").Append(picture.Height.ToString("0.##", CultureInfo.InvariantCulture))
                        .Append("pt\" src=\"data:image/").Append(asset.Format == RasterFormat.Png ? "png" : "jpeg")
                        .Append(";base64,").Append(Convert.ToBase64String(asset.Bytes.AsSpan())).Append("\">");
                }
                html.Append("</").Append(tag).Append('>');
            }
            html.Append("</tr>");
        }
        return html.Append("</tbody></table>").ToString();
    }

    public static string ChartText(WorksChartClipboard chart)
    {
        Validate(chart);
        var text = new StringBuilder("类别");
        foreach (var series in chart.Chart.Series) text.Append('\t').Append(DelimitedText.Escape(series.Name, '\t'));
        for (int index = 0; index < chart.Chart.Categories.Length; index++)
        {
            text.Append("\r\n").Append(DelimitedText.Escape(chart.Chart.Categories[index], '\t'));
            foreach (var series in chart.Chart.Series)
            {
                text.Append('\t');
                if (series.Values[index] is { } value) text.Append(value.ToString("R", CultureInfo.InvariantCulture));
            }
        }
        return text.ToString();
    }

    private static void AppendTableCellHtmlText(StringBuilder html, WorksTableClipboardCell cell)
    {
        if (cell.RichText is not { } rich)
        {
            html.Append(WebUtility.HtmlEncode(cell.Text));
            return;
        }

        foreach (var run in rich.Runs)
        {
            if (run.Style is not { } style)
            {
                html.Append(WebUtility.HtmlEncode(run.Text));
                continue;
            }

            html.Append("<span style=\"");
            if (style.Bold is { } bold) html.Append(bold ? "font-weight:bold;" : "font-weight:normal;");
            if (style.Italic is { } italic) html.Append(italic ? "font-style:italic;" : "font-style:normal;");
            if (style.Underline is { } underline)
                html.Append(underline == WorksheetUnderline.None ? "text-decoration:none;" : "text-decoration:underline;");
            if (style.Color is { Source: WorksheetColorSource.Rgb } color)
                html.Append("color:").Append(WorkbookCellPalette.Default.Resolve(color)).Append(';');
            if (style.PointSize is { } points)
                html.Append("font-size:").Append(points.ToString("0.##", CultureInfo.InvariantCulture)).Append("pt;");
            html.Append("\">").Append(WebUtility.HtmlEncode(run.Text)).Append("</span>");
        }
    }

    internal static void Validate(WorksTableClipboard table)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (table.ColumnWidths.IsDefaultOrEmpty || table.Rows.IsDefaultOrEmpty ||
            (long)table.Rows.Length * table.ColumnWidths.Length > MaximumTableCells ||
            table.ColumnWidths.Any(width => width is < 1 or > 14_400 || !double.IsFinite(width)) ||
            table.Assets is null || table.Assets.Count > MaximumPictureCount || !ValidNotices(table.Notices))
            throw InvalidTable();

        long assetBytes = 0;
        foreach (var (id, asset) in table.Assets)
        {
            if (asset is null || id != asset.Id || asset.Bytes.IsDefaultOrEmpty ||
                (assetBytes += asset.Bytes.Length) > MaximumTableAssetBytes) throw InvalidTable();
            var parsed = RasterAsset.Read(asset.Bytes.AsSpan());
            if (parsed.Id != id || parsed.Format != asset.Format ||
                parsed.PixelWidth != asset.PixelWidth || parsed.PixelHeight != asset.PixelHeight) throw InvalidTable();
        }

        var merges = new TableMergeMap(table.VerticalMerges, table.Rows.Length, table.ColumnWidths.Length);
        var presentation = table.Presentation;
        var nativeMerges = presentation is null ? null : ValidateSlideSource(table, presentation);
        int pictures = 0, mergeCells = 0, rowIndex = 0;
        long placedBytes = 0;
        long characters = 0;
        foreach (var row in table.Rows)
        {
            if (row is null || row.Cells.IsDefaultOrEmpty || row.Cells.Length > table.ColumnWidths.Length) throw InvalidTable();
            int column = 0;
            foreach (var cell in row.Cells)
            {
                if (cell is null || cell.ColumnSpan < 1 || cell.ColumnSpan > table.ColumnWidths.Length - column ||
                    !ValidText(cell.Text, WorksheetRichText.MaximumCharacters) ||
                    (characters += cell.Text.Length) > MaximumTableCharacters ||
                    !ValidStyle(cell.Style) || cell.Pictures.IsDefault ||
                    (pictures += cell.Pictures.Length) > MaximumPictureCount) throw InvalidTable();
                var vertical = merges.At(rowIndex, column);
                if (vertical is { } merge)
                {
                    if (cell.ColumnSpan != merge.Right - merge.Left + 1 ||
                        rowIndex != merge.Top && (cell.Text.Length != 0 || !cell.Pictures.IsEmpty || cell.RichText is not null))
                        throw InvalidTable();
                    mergeCells++;
                }
                if (presentation is not null)
                {
                    // Both representations must describe exactly the same visible grid and literal text.
                    var native = nativeMerges![rowIndex, column] ?? new SlideTableRange(rowIndex, column, rowIndex, column);
                    if (native.Left != column || native.Right != column + cell.ColumnSpan - 1 ||
                        native.Top != (vertical?.Top ?? rowIndex) || native.Bottom != (vertical?.Bottom ?? rowIndex) ||
                        presentation.Table.Rows[rowIndex].Cells[column].Text != cell.Text || !cell.Pictures.IsEmpty)
                        throw InvalidTable();
                }
                cell.RichText?.Validate(cell.Text);
                column += cell.ColumnSpan;
                foreach (var picture in cell.Pictures)
                    if (picture is null || picture.Id == Guid.Empty || !table.Assets.TryGetValue(picture.AssetId, out var asset) ||
                        (placedBytes += asset.Bytes.Length) > MaximumTableAssetBytes ||
                        picture.Width is <= 0 or > 14_400 || picture.Height is <= 0 or > 14_400 ||
                        !double.IsFinite(picture.Width) || !double.IsFinite(picture.Height) ||
                        picture.Rotation is < -360 or > 360 || !double.IsFinite(picture.Rotation) ||
                        picture.Crop is { IsValid: false } || picture.Anchor is not null ||
                        !ValidText(picture.AlternateText, 2048)) throw InvalidTable();
            }
            if (column != table.ColumnWidths.Length) throw InvalidTable();
            rowIndex++;
        }
        if (mergeCells != merges.Count) throw InvalidTable();
    }

    private static SlideTableRange?[,] ValidateSlideSource(WorksTableClipboard table, WorksSlideTableSource source)
    {
        if (source.Table is not { } native || source.Width is not (> 0 and <= 14_400) ||
            source.Height is not (> 0 and <= 14_400) || !double.IsFinite(source.Rotation) ||
            !ValidText(source.AlternateText, 4096))
            throw InvalidTable();
        native.Validate();
        if (native.RowCount != table.Rows.Length || native.ColumnCount != table.ColumnWidths.Length ||
            !native.ColumnWidths.Select(width => Math.Max(1, width)).SequenceEqual(table.ColumnWidths))
            throw InvalidTable();
        foreach (var cell in native.Rows.SelectMany(row => row.Cells))
            if (cell.Font is { } font && !ValidText(font, 180)) throw InvalidTable();
        SlidePictureAssets.ValidateBullets(SlidePictureAssets.Bullets(native), table.Assets);
        return native.MergeMap();
    }

    internal static void Validate(WorksChartClipboard chart)
    {
        ArgumentNullException.ThrowIfNull(chart);
        if (chart.Chart is null || !ValidText(chart.AlternateText, 2048) || !ValidNotices(chart.Notices) ||
            chart.Width is < 1 or > 14_400 || chart.Height is < 1 or > 14_400 ||
            !double.IsFinite(chart.Width) || !double.IsFinite(chart.Height))
            throw InvalidChart();
        chart.Chart.Validate();
    }

    internal static WorksChartClipboard CopyChartSnapshot(SlideChart chart, LogicalBounds bounds, string alternateText)
    {
        var copy = new WorksChartClipboard(chart with { WorkbookLink = null }, Math.Max(1, bounds.Width),
            Math.Max(1, bounds.Height), alternateText,
            chart.WorkbookLink is null ? [] : [new("CHART-LINKS", "粘贴为独立的可编辑图表，使用原图表的缓存数据。")]);
        Validate(copy);
        return copy;
    }

    internal static SlideChart FormatPastedChart(SlideChart chart, WorksPasteFormatting formatting) => formatting switch
    {
        WorksPasteFormatting.KeepSource => chart,
        WorksPasteFormatting.MatchDestination => chart with
        {
            Series = chart.Series.Select(item => item with { Color = null }).ToImmutableArray()
        },
        _ => throw new ArgumentOutOfRangeException(nameof(formatting))
    };

    internal static bool ValidColor(string? color) =>
        color is null || color.Length == 7 && color[0] == '#' && color.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;

    private static bool ValidStyle(CellStyle? style) => style is null ||
        ValidColor(style.Color) && ValidColor(style.Fill) && style.Locked is null && !style.HiddenFormula &&
        style.NumberFormat == CellNumberFormat.General && style.HorizontalAlignment is
            CellHorizontalAlignment.General or CellHorizontalAlignment.Left or CellHorizontalAlignment.Center or
            CellHorizontalAlignment.Right or CellHorizontalAlignment.Justify;

    private static bool ValidNotices(ImmutableArray<WorksPasteNotice> notices) => !notices.IsDefault &&
        notices.Length <= 32 && notices.All(item => item is not null && item.Code is { Length: > 0 and <= 48 } &&
            item.Code.All(character => char.IsAsciiLetterOrDigit(character) || character == '-') &&
            ValidText(item.Message, 512) && !string.IsNullOrWhiteSpace(item.Message));

    private static bool ValidText(string? text, int length)
    {
        if (text is null || text.Length > length) return false;
        try { XmlConvert.VerifyXmlChars(text); return true; }
        catch (XmlException) { return false; }
    }

    private static InvalidDataException InvalidTable() => new("剪贴板表格包含无效内容或超出粘贴容量。");
    private static InvalidDataException InvalidChart() => new("剪贴板图表包含无效内容或超出粘贴容量。");
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(WorksTableClipboard))]
[JsonSerializable(typeof(WorksChartClipboard))]
[JsonSerializable(typeof(WorksShapeClipboard))]
[JsonSerializable(typeof(WorksClipboardImage))]
internal sealed partial class WorksClipboardJson : JsonSerializerContext;
