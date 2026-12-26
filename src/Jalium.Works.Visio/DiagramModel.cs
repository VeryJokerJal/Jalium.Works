using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Visio;

public enum DiagramSymbol { Process, Terminator, Decision, Data, Document, Database, Rectangle, Ellipse, Note, Person, Server, Package }
public enum DiagramPort { Auto, Left, Top, Right, Bottom }
public enum DiagramTemplate { Blank, Flowchart, Organization, Swimlane, ClassDiagram, Network, FloorPlan }
public enum DiagramTarget { Screen, Print }
public enum DiagramOrientation { LeftToRight, TopToBottom }

/// <summary>Coordinates are in typographic points from the upper left of the page.</summary>
public readonly record struct DiagramPoint(double X, double Y)
{
    internal double Distance(DiagramPoint other) => Math.Abs(X - other.X) + Math.Abs(Y - other.Y);
}

public readonly record struct DiagramBounds(double X, double Y, double Width, double Height)
{
    [JsonIgnore] public double Right => X + Width;
    [JsonIgnore] public double Bottom => Y + Height;
    [JsonIgnore] public DiagramPoint Center => new(X + Width / 2, Y + Height / 2);
    internal DiagramBounds Expand(double amount) => new(X - amount, Y - amount, Width + amount * 2, Height + amount * 2);
    internal bool Intersects(DiagramBounds other) =>
        X < other.Right && Right > other.X && Y < other.Bottom && Bottom > other.Y;
    internal bool Inside(DiagramPoint point) =>
        X < point.X && point.X < Right && Y < point.Y && point.Y < Bottom;
}

/// <summary>The master owns the defaults for every instance in all pages of the document.</summary>
public sealed record DiagramMaster(Guid Id, string Name, DiagramSymbol Symbol, double Width, double Height,
    string Fill, string Stroke, string Ink, string Stencil = "基本形状");

public sealed record DiagramLayer(Guid Id, string Name, bool Visible = true, bool Locked = false, bool Printable = true);

/// <summary>Only values supplied by the instance override its master. Null resets the corresponding property.</summary>
public sealed record DiagramShape(Guid Id, Guid LayerId, Guid MasterId, double X, double Y, string Label)
{
    /// <summary>Stable page-local number for Sheet.n! references. Zero denotes an unnumbered imported instance.</summary>
    public int SheetId { get; init; }
    public DiagramIndicator? Indicator { get; init; }
    public string? WidthFormula { get; init; }
    public string? HeightFormula { get; init; }
    public double? Width { get; init; }
    public double? Height { get; init; }
    public string? Fill { get; init; }
    public string? Stroke { get; init; }
    public string? Ink { get; init; }
    /// <summary>A background region such as a pool or lane. Connections can cross its borders.</summary>
    public bool IsContainer { get; init; }
    public ImmutableArray<DiagramField> Fields { get; init; } = [];
    private readonly ImmutableArray<DiagramSourceFormula> _sourceFormulas = [];
    public ImmutableArray<DiagramSourceFormula> SourceFormulas
    {
        get => _sourceFormulas;
        init => _sourceFormulas = value.IsDefault ? [] : value;
    }
}

public sealed record DiagramField(string Name, string Value, string? Formula = null)
{
    public DiagramDataLink? Link { get; init; }
}
public sealed record DiagramEndpoint(Guid ShapeId, DiagramPort Port = DiagramPort.Auto);

/// <summary>A logical connection. Waypoints are fixed user handles, independent of the generated elbows.</summary>
public sealed record DiagramConnector(Guid Id, Guid LayerId, DiagramEndpoint From, DiagramEndpoint To, string Label = "")
{
    public ImmutableArray<DiagramPoint> Waypoints { get; init; } = [];
    public string Stroke { get; init; } = "#65798D";
    public bool Jump { get; init; } = true;
    public bool Arrow { get; init; } = true;
}

/// <summary>One drawing point represents Scale real-world points. Print size is independent of the drawing scale.</summary>
public sealed record DiagramPage(Guid Id, string Name, double Width, double Height,
    ImmutableArray<DiagramLayer> Layers, ImmutableArray<DiagramShape> Shapes, ImmutableArray<DiagramConnector> Connectors)
{
    private readonly ImmutableArray<DiagramComment> _comments = [];
    public ImmutableArray<DiagramComment> Comments
    {
        get => _comments;
        init => _comments = value.IsDefault ? [] : value;
    }
    public int LastSheetId { get; init; }
    public double Scale { get; init; } = 1;
    public DiagramPaper Paper { get; init; } = new();
    public double Millimeters(double points) => points * Scale * 25.4 / 72;
}

public sealed record DiagramPaper(double Width = 842, double Height = 595, double Margin = 24);
public sealed record DiagramDocument(Guid Id, string Name, ImmutableArray<DiagramMaster> Masters,
    ImmutableArray<DiagramPage> Pages, long Revision = 0)
{
    public int Format { get; init; } = 1;
}

public sealed record DiagramFigure(DiagramShape Shape, DiagramMaster Master, DiagramBounds Bounds,
    string Fill, string Stroke, string Ink)
{
    public DiagramPoint Port(DiagramPort side)
    {
        var b = Bounds;
        double inset = Master.Symbol == DiagramSymbol.Data ? Math.Min(12, b.Width / 6) * .5 : 0;
        return side switch
        {
            DiagramPort.Left => new(b.X + inset, b.Center.Y),
            DiagramPort.Top => new(b.Center.X, b.Y),
            DiagramPort.Right => new(b.Right - inset, b.Center.Y),
            DiagramPort.Bottom => new(b.Center.X, b.Bottom - (Master.Symbol == DiagramSymbol.Document ? Math.Min(5, b.Height / 8) : 0)),
            _ => throw new ArgumentException("需要具体的连接点。", nameof(side))
        };
    }
}

public sealed record DiagramIssue(string Code, Guid TargetId, string Message);
public sealed record DiagramRoute(DiagramConnector Connector, ImmutableArray<DiagramPoint> Points,
    ImmutableArray<DiagramPoint> Crossings, DiagramPoint LabelPoint);
public sealed record DiagramScene(Guid DocumentId, long Revision, DiagramPage Page,
    ImmutableArray<DiagramFigure> Figures, ImmutableArray<DiagramRoute> Routes, ImmutableArray<DiagramIssue> Issues);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true, UseStringEnumConverter = true, MaxDepth = 32)]
[JsonSerializable(typeof(DiagramDocument))]
internal sealed partial class DiagramJson : JsonSerializerContext;
