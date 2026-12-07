using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

public enum WorksSessionState { Ready, ReadOnly, Closing, Closed }
public enum WorksSeverity { Information, Warning, Error }
public enum WorksSupport { Limited, ViewOnly, Preserved, Unsupported }
public enum WorksOperation { Read, Render, Edit, Calculate, Execute, Export, RoundTrip }

public sealed record WorksCapability(WorksOperation Operation, WorksSupport Support, string Scope);

public sealed record WorksDiagnostic(string Code, WorksSeverity Severity, string Location, bool Retryable,
    string TraceId, string Message, string SuggestedAction);

public sealed class WorksSdkException : InvalidOperationException
{
    internal WorksSdkException(WorksDiagnostic diagnostic, Exception? inner = null, ImmutableArray<CompatibilityNotice> notices = default)
        : base(diagnostic.Message, inner)
    {
        Diagnostic = diagnostic;
        Notices = notices.IsDefault ? [] : notices;
    }

    public WorksDiagnostic Diagnostic { get; }
    public ImmutableArray<CompatibilityNotice> Notices { get; }
}

public sealed record WorksOpenOptions(string FileNameHint, bool ReadOnly = false,
    int MaximumBytes = 96 * 1024 * 1024);

public sealed record ApplyRequest(Guid DocumentId, long BaseRevision, Guid IdempotencyKey,
    string ActorId, ImmutableArray<DocumentEdit> Edits, string Origin = "SDK");

public sealed record WorksChange(long Revision, ImmutableArray<Guid> Targets, string Origin, DateTimeOffset CommittedAt);
public sealed record CalculatedCell(CellAddress Address, string? Input, FormulaValue Value, string Display)
{
    public CellStyle? DisplayStyle { get; init; }
    public WorksheetDataBar? DataBar { get; init; }
    public WorksheetCellIcon? Icon { get; init; }
    public FormulaValue? ImportedStaleValue { get; init; }
    public bool NeedsRecalculation { get; init; }
    public WorkbookFormulaResultOrigin ResultOrigin { get; init; }
}
public sealed record CalculationResult(long Revision, Guid WorksheetId, CellRange Range, ImmutableArray<CalculatedCell> Cells,
    ImmutableArray<WorksDiagnostic> Diagnostics);

public readonly record struct LayoutPoint(double X, double Y);
public readonly record struct LayoutRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public bool IsValid => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Width) && double.IsFinite(Height)
        && double.IsFinite(Right) && double.IsFinite(Bottom) && Width >= 0 && Height >= 0;
    public bool Intersects(LayoutRect rect) => X <= rect.Right && Right >= rect.X && Y <= rect.Bottom && Bottom >= rect.Y;
    public LayoutRect Intersect(LayoutRect rect)
    {
        double left = Math.Max(X, rect.X), top = Math.Max(Y, rect.Y);
        return new LayoutRect(left, top, Math.Max(0, Math.Min(Right, rect.Right) - left), Math.Max(0, Math.Min(Bottom, rect.Bottom) - top));
    }
}

public enum LayoutRole { Page, Text, Shape, Image, TableCell, Table, Chart }
public sealed record LayoutNode(Guid Id, LayoutRole Role, LayoutRect Bounds, string Label,
    Guid? ObjectId = null, int Layer = 0)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? ReadingIndex { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool OmitFromAccessibility { get; init; }
}

public sealed record LayoutPage(int PageNumber, LayoutRect Bounds, ImmutableArray<LayoutNode> Content);
public sealed record LayoutOptions(int MaxPages = 200, bool IncludeTextGeometry = true);
public sealed record LayoutSnapshot(Guid DocumentId, long Revision, ImmutableArray<LayoutPage> Pages,
    ImmutableArray<byte> FixedPagePdf, ImmutableArray<WorksDiagnostic> Diagnostics);

public sealed record PagePaintCommand(int PageNumber, LayoutRect SourcePoints, double DeviceUnitsPerPoint,
    ImmutableArray<byte> PdfSource);

public sealed record ViewportFrame(Guid DocumentId, long Revision, LayoutRect Viewport, LayoutRect DirtyRegion,
    PagePaintCommand? Paint, ImmutableArray<LayoutNode> VisibleNodes);

public sealed record AccessibilityNode(Guid Id, LayoutRole Role, string Name, LayoutRect Bounds,
    bool IsFocused, ImmutableArray<AccessibilityNode> Children);
