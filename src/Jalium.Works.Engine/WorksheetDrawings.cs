using System.Collections.Immutable;
using System.Xml;

namespace Jalium.Works.Engine;

public enum WorksheetDrawingKind { Picture, Rectangle, Ellipse, TextBox, Line }

public sealed record WorksheetDrawing(Guid Id, string Name, WorksheetDrawingKind Kind, WorksheetChartAnchor Anchor)
{
    public RasterAsset? Picture { get; init; }
    public ImageCrop? Crop { get; init; }
    public string Text { get; init; } = "";
    public string? AlternateText { get; init; }
    public uint? Fill { get; init; }
    public uint? Stroke { get; init; }
    public uint TextColor { get; init; } = 0xFF243630;
    public double FontSize { get; init; } = 14;
    public double StrokeWidth { get; init; } = 1;
    public double Rotation { get; init; }
    public bool FlipHorizontal { get; init; }
    public bool FlipVertical { get; init; }
    public string? Hyperlink { get; init; }
    public bool PrintWithSheet { get; init; } = true;
    public int DrawingOrder { get; init; }
    public uint NativeNonvisualId { get; init; }
}

public sealed record WorksheetDrawingRelationship(string Id, string Type, string Target, bool External = false);

public sealed record WorksheetDrawingPart(string Path, string ContentType,
    [property: System.Text.Json.Serialization.JsonConverter(typeof(RasterBytesConverter))] ImmutableArray<byte> Bytes,
    ImmutableArray<WorksheetDrawingRelationship> Relationships);

/// <summary>Unmodeled native drawing content and its passive package dependencies.</summary>
public sealed record WorksheetDrawingPassthrough(Guid Id, int DrawingOrder, string Xml,
    ImmutableArray<WorksheetDrawingRelationship> Relationships, ImmutableArray<WorksheetDrawingPart> Parts,
    WorksheetChartAnchor? Anchor = null);

public sealed record SetWorksheetDrawing(Guid SheetId, Guid DrawingId, WorksheetDrawing? Drawing) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId, DrawingId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook) throw new InvalidOperationException("当前文档不是工作簿。");
        if (DrawingId == Guid.Empty || Drawing is not null && Drawing.Id != DrawingId)
            throw new ArgumentException("绘图对象标识无效。", nameof(DrawingId));
        int index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == SheetId);
        var sheet = workbook.Sheets[index];
        var prior = sheet.Drawings.FirstOrDefault(item => item.Id == DrawingId);
        if (prior == Drawing) return workbook;
        var drawings = Drawing is null ? sheet.Drawings.Remove(prior!) :
            prior is null ? sheet.Drawings.Add(Drawing) : sheet.Drawings.Replace(prior, Drawing);
        var sheets = workbook.Sheets.SetItem(index, sheet with { Drawings = drawings });
        WorksheetDrawings.Validate(sheets);
        return workbook with { Sheets = sheets };
    }
}

public static class WorksheetDrawings
{
    internal const int MaximumObjectsPerSheet = 64;
    internal const int MaximumObjects = 192;
    internal const int MaximumPartBytes = 8 * 1024 * 1024;
    internal const int MaximumBytes = 32 * 1024 * 1024;
    internal const int MaximumObjectXml = 512 * 1024;
    internal const int MaximumPartsPerObject = 24;
    private const int MaximumDrawingOrder = 1_000_000;
    private const string OfficeRelationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/";

    /// <summary>Returns transformed axis-aligned bounds in worksheet logical pixel coordinates.</summary>
    public static LogicalBounds VisualBounds(WorksheetDrawing drawing, LogicalBounds bounds)
    {
        if (drawing.Rotation == 0) return bounds;
        var angle = drawing.Rotation * Math.PI / 180;
        double width = Math.Abs(bounds.Width * Math.Cos(angle)) + Math.Abs(bounds.Height * Math.Sin(angle));
        double height = Math.Abs(bounds.Width * Math.Sin(angle)) + Math.Abs(bounds.Height * Math.Cos(angle));
        return new(bounds.X + (bounds.Width - width) / 2, bounds.Y + (bounds.Height - height) / 2, width, height);
    }

    /// <summary>Finds the topmost editable drawing under a point in worksheet logical pixel coordinates.</summary>
    public static WorksheetDrawing? HitTest(Worksheet worksheet, WorksheetGridLayout layout, double x, double y)
    {
        ArgumentNullException.ThrowIfNull(worksheet);
        ArgumentNullException.ThrowIfNull(layout);
        return worksheet.Drawings.Reverse().OrderByDescending(item => item.DrawingOrder)
            .FirstOrDefault(item => Contains(item, layout.ChartBounds(item.Anchor), x, y));
    }

    public static bool Contains(WorksheetDrawing drawing, LogicalBounds bounds, double x, double y)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0 || !double.IsFinite(x) || !double.IsFinite(y)) return false;
        double localX = x - bounds.X - bounds.Width / 2, localY = y - bounds.Y - bounds.Height / 2;
        double angle = -drawing.Rotation * Math.PI / 180;
        double rotatedX = localX * Math.Cos(angle) - localY * Math.Sin(angle);
        double rotatedY = localX * Math.Sin(angle) + localY * Math.Cos(angle);
        double horizontal = rotatedX / (bounds.Width / 2), vertical = rotatedY / (bounds.Height / 2);
        if (drawing.Kind == WorksheetDrawingKind.Ellipse) return horizontal * horizontal + vertical * vertical <= 1;
        if (drawing.Kind != WorksheetDrawingKind.Line) return Math.Abs(horizontal) <= 1 && Math.Abs(vertical) <= 1;
        double vx = bounds.Width * (drawing.FlipHorizontal ? -1 : 1);
        double vy = bounds.Height * (drawing.FlipVertical ? -1 : 1);
        double direction = Math.Clamp((rotatedX * vx + rotatedY * vy) / (vx * vx + vy * vy), -.5, .5);
        double dx = rotatedX - direction * vx, dy = rotatedY - direction * vy;
        return dx * dx + dy * dy <= Math.Pow(Math.Max(4, drawing.StrokeWidth / 2), 2);
    }

    internal static bool Valid(WorksheetDrawing item) =>
        item.Id != Guid.Empty && ValidText(item.Name, 255) && !string.IsNullOrWhiteSpace(item.Name) &&
        Enum.IsDefined(item.Kind) && WorkbookCharts.ValidAnchor(item.Anchor) && item.DrawingOrder is >= -MaximumDrawingOrder and <= MaximumDrawingOrder &&
        ValidText(item.Text, 16_384) && (item.AlternateText is null || ValidText(item.AlternateText, 2048)) &&
        item.FontSize is >= 4 and <= 192 && item.StrokeWidth is >= 0 and <= 96 && item.Rotation is >= -360 and <= 360 &&
        (item.Hyperlink is null || SafeLink(item.Hyperlink)) &&
        (item.Kind is not (WorksheetDrawingKind.Picture or WorksheetDrawingKind.Line) || item.Text.Length == 0) &&
        (item.Kind == WorksheetDrawingKind.Picture ? item.Picture is not null && (item.Crop is null || item.Crop.IsValid)
            : item.Picture is null && item.Crop is null);

    internal static bool SafeLink(string? target) => target is { Length: > 0 and <= 2048 } &&
        Uri.TryCreate(target, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" or "mailto";

    internal static void Validate(ImmutableArray<Worksheet> sheets)
    {
        var ids = new HashSet<Guid>();
        var checkedImages = new HashSet<RasterAsset>();
        long bytes = 0;
        foreach (var sheet in sheets)
        {
            if (sheet.Drawings.IsDefault || sheet.DrawingPassthrough.IsDefault ||
                sheet.Drawings.Length + sheet.DrawingPassthrough.Length > MaximumObjectsPerSheet)
                throw new InvalidDataException("工作表绘图数量超出预算。");
            foreach (var item in sheet.Drawings)
            {
                if (item is null || !Valid(item) || !ids.Add(item.Id))
                    throw new InvalidDataException("工作表绘图内容、位置或样式无效。");
                if (item.Picture is { } picture)
                {
                    if (checkedImages.Add(picture)) picture.Validate();
                    bytes += picture.Bytes.Length;
                }
            }
            foreach (var native in sheet.DrawingPassthrough)
            {
                if (native is null || native.Id == Guid.Empty || !ids.Add(native.Id) ||
                    native.DrawingOrder is < 0 or > MaximumDrawingOrder || !ValidMarkup(native.Xml) ||
                    native.Parts.IsDefault || native.Parts.Length > MaximumPartsPerObject || native.Anchor is not null && !WorkbookCharts.ValidAnchor(native.Anchor))
                    throw new InvalidDataException("原始工作表绘图数据无效。");
                var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var part in native.Parts)
                {
                    if (part is null || !SafePartPath(part.Path) || !targets.Add(part.Path) ||
                        !PassiveContentType(part.ContentType) || part.Bytes.IsDefaultOrEmpty || part.Bytes.Length > MaximumPartBytes)
                        throw new InvalidDataException("工作表绘图依赖部件无效。");
                    bytes += part.Bytes.Length;
                }
                ValidateRelationships(native.Relationships, targets);
                foreach (var part in native.Parts) ValidateRelationships(part.Relationships, targets);
                bytes += (long)native.Xml.Length * sizeof(char);
            }
            if (ids.Count > MaximumObjects || bytes > MaximumBytes)
                throw new InvalidDataException("工作簿绘图内容超出预算。");
        }
    }

    private static void ValidateRelationships(ImmutableArray<WorksheetDrawingRelationship> relationships, HashSet<string> targets)
    {
        if (relationships.IsDefault || relationships.Length > MaximumPartsPerObject)
            throw new InvalidDataException("工作表绘图关系超出预算。");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var edge in relationships)
            if (edge is null || !ValidText(edge.Id, 255) || string.IsNullOrWhiteSpace(edge.Id) || !ids.Add(edge.Id) ||
                !PassiveRelationshipType(edge.Type) ||
                (edge.External ? !edge.Type.EndsWith("/hyperlink", StringComparison.Ordinal) || !SafeLink(edge.Target)
                    : !targets.Contains(edge.Target)))
                throw new InvalidDataException("工作表绘图引用无效。");
    }

    internal static bool PassiveRelationshipType(string type) => type == WorksheetAdvancedCharts.Relationship || type is not null &&
        (type.StartsWith(OfficeRelationships, StringComparison.Ordinal) ||
            type.StartsWith("http://purl.oclc.org/ooxml/officeDocument/relationships/", StringComparison.Ordinal) ||
            type.StartsWith("http://schemas.microsoft.com/office/2011/relationships/", StringComparison.Ordinal)) &&
        type.Split('/')[^1] is "image" or "hyperlink" or "chart" or "chartStyle" or "chartColorStyle" or "chartUserShapes" or
            "diagramData" or "diagramLayout" or "diagramQuickStyle" or "diagramColors" or "diagramDrawing";

    internal static bool PassiveContentType(string type) => type is not null && type.Length <= 200 &&
        (type.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ||
         type.StartsWith("application/vnd.openxmlformats-officedocument.drawing", StringComparison.OrdinalIgnoreCase) ||
         type is WorksheetAdvancedCharts.ContentType or "application/vnd.ms-office.chartstyle+xml" or "application/vnd.ms-office.chartcolorstyle+xml" or
             "application/vnd.ms-office.drawingml.diagramDrawing+xml");

    internal static bool SafePartPath(string value) => value is { Length: > 0 and <= 512 } &&
        value.Split('/').All(part => part.Length > 0 && part is not ("." or "..") &&
            part.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '.' or '-'));

    private static bool ValidText(string? value, int limit)
    {
        if (value is null || value.Length > limit) return false;
        try { XmlConvert.VerifyXmlChars(value); return true; }
        catch (XmlException) { return false; }
    }

    private static bool ValidMarkup(string? value)
    {
        if (value is null || value.Length == 0 || value.Length > MaximumObjectXml) return false;
        try
        {
            using var input = new StringReader(value);
            using var xml = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            if (xml.MoveToContent() != XmlNodeType.Element || !(xml.NamespaceURI == "http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing" &&
                    xml.LocalName is "twoCellAnchor" or "oneCellAnchor" or "absoluteAnchor" ||
                    xml.NamespaceURI == "http://schemas.openxmlformats.org/markup-compatibility/2006" && xml.LocalName == "AlternateContent")) return false;
            while (xml.Read())
                if (xml.Depth > 96) return false;
            return true;
        }
        catch (XmlException) { return false; }
    }

    internal static Worksheet Rebase(Worksheet before, Worksheet after, WorksheetStructureChange? change = null)
    {
        if (after.Drawings.IsEmpty && after.DrawingPassthrough.IsEmpty && after.EmbeddedObjects.IsEmpty) return after;
        var original = new WorksheetGridLayout(before);
        var revised = new WorksheetGridLayout(after);
        var drawings = after.Drawings;
        for (int index = 0; index < drawings.Length; index++)
        {
            var item = drawings[index];
            var anchor = RebaseAnchor(item.Anchor);
            if (anchor != item.Anchor) drawings = drawings.SetItem(index, item with { Anchor = anchor });
        }
        var passthrough = after.DrawingPassthrough;
        for (int index = 0; index < passthrough.Length; index++)
        {
            var item = passthrough[index];
            if (item.Anchor is not { } anchor) continue;
            var rebase = RebaseAnchor(anchor);
            if (rebase != anchor) passthrough = passthrough.SetItem(index, item with { Anchor = rebase });
        }
        var embedded = after.EmbeddedObjects;
        for (int index = 0; index < embedded.Length; index++)
        {
            var item = embedded[index];
            var point = item.Anchor is { } location ? RebaseAnchor(location) : null;
            CellAddress? linked = item.LinkedCell;
            if (linked is { } target && change is { } edit)
                linked = edit.MoveCoordinate(edit.Coordinate(target)) is null ? null : Move(new(target)).Cell;
            if (point != item.Anchor || linked != item.LinkedCell)
                embedded = embedded.SetItem(index, item with { Anchor = point, LinkedCell = linked, VerifiedLink = false });
        }
        return drawings == after.Drawings && passthrough == after.DrawingPassthrough && embedded == after.EmbeddedObjects ? after :
            after with { Drawings = drawings, DrawingPassthrough = passthrough, EmbeddedObjects = embedded };

        WorksheetChartAnchor RebaseAnchor(WorksheetChartAnchor prior)
        {
            if (prior.Absolute is not null) return prior;
            var bounds = original.ChartBounds(prior);
            var from = prior.Behavior == WorksheetChartAnchorBehavior.Fixed && prior.To is not null
                ? revised.MarkerAt(bounds.X, bounds.Y) : Move(prior.From);
            if (prior.To is { } limit && change is { Reorder: { } rotation } operation &&
                !rotation.IsTranslation(operation.Coordinate(prior.From.Cell), operation.Coordinate(limit.Cell)))
                return WorkbookCharts.WithMeasuredExtent(prior with { From = from }, revised, bounds.Width, bounds.Height);
            var (x, y) = revised.MarkerPosition(from);
            var to = prior.To is not { } end ? (WorksheetChartMarker?)null :
                prior.Behavior == WorksheetChartAnchorBehavior.MoveAndResize ? Move(end) :
                revised.MarkerAt(x + bounds.Width, y + bounds.Height);
            var next = prior with { From = from, To = to };
            if (WorkbookCharts.ValidAnchor(next)) return next;
            if (change?.Insert == false)
                return next with { To = null, Width = Extent(bounds.Width), Height = Extent(bounds.Height) };
            throw new InvalidOperationException("更改后绘图对象的锚点超出工作表边界。");

            static long Extent(double pixels) => Math.Clamp(WorksheetGridLayout.Emus(pixels), 1, int.MaxValue);
        }

        WorksheetChartMarker Move(WorksheetChartMarker marker)
        {
            if (change is not { } operation) return marker;
            int? position = operation.MoveCoordinate(operation.Coordinate(marker.Cell));
            if (position is null && operation.Insert)
                throw new InvalidOperationException("插入会将绘图锚点移出工作表边界。");
            return marker with { Cell = operation.At(marker.Cell, position ?? operation.Index) };
        }
    }
}
