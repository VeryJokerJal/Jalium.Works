using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum DocumentKind { Text, Workbook, Presentation, Pdf }

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$document")]
[JsonDerivedType(typeof(TextDocument), "text")]
[JsonDerivedType(typeof(WorkbookDocument), "workbook")]
[JsonDerivedType(typeof(PresentationDocument), "presentation")]
public abstract record OfficeDocument(Guid Id)
{
    [JsonIgnore]
    public abstract DocumentKind Kind { get; }
}

public enum ParagraphRole { Body, Title, Heading, Subheading, Caption }
public enum ParagraphAlignment { Left, Center, Right, Justify, Start, End }
public enum TextPunctuationCompression { None, Punctuation, PunctuationAndKana }

public sealed record TextTypography(bool? UseKinsoku = null, bool? SpaceLatin = null, bool? SpaceDigits = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? SnapToGrid { get; init; }
}

public sealed record TextFormat(
    string? Font = null, double? PointSize = null, string? Color = null,
    bool Bold = false, bool Italic = false, bool Underline = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? SnapToGrid { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public TextFormatOverride ExplicitOverrides { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CharacterStyleId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextScriptFonts? Fonts { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextThemeColor? ThemeColor { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextHighlightColor? Highlight { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? CharacterSpacing { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextBaseline? Baseline { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextEmphasisMark? Emphasis { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Hidden { get; init; }
}

[method: JsonConstructor]
public sealed record TextRun(string Text, TextFormat Format)
{
    public TextRun(string text) : this(text, new TextFormat()) { }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextPicture? Picture { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextEquation? Equation { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextContentControl? ContentControl { get; init; }

    public static TextRun FromPicture(TextPicture picture) => new("") { Picture = picture };
    public static TextRun FromEquation(TextEquation equation) => new(TextEquation.Anchor.ToString()) { Equation = equation };
    public static TextRun FromContentControl(TextContentControl control) => new(TextContentControl.Anchor.ToString()) { ContentControl = control };
}

public sealed record TextParagraph(
    Guid Id, ImmutableArray<TextRun> Runs, ParagraphRole Role = ParagraphRole.Body,
    ParagraphAlignment Alignment = ParagraphAlignment.Left)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StyleId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ExplicitAlignment { get; init; }
    /// <summary>The identity Word uses to correlate this paragraph between saved revisions.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? NativeParagraphId { get; init; }
    public ImmutableArray<ParagraphLink> Links { get; init; } = [];
    public ImmutableArray<ParagraphBookmark> Bookmarks { get; init; } = [];
    public ImmutableArray<TextField> Fields { get; init; } = [];
    // Source-generated deserialization supplies default for missing init properties in older paragraphs.
    private readonly ImmutableArray<TextPhoneticGuide> _phoneticGuides = [];
    public ImmutableArray<TextPhoneticGuide> PhoneticGuides
    {
        get => _phoneticGuides;
        init => _phoneticGuides = value.IsDefault ? [] : value;
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextListAssignment? Numbering { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SuppressStyleNumbering { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextTypography? Typography { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextParagraphPagination? Pagination { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextParagraphLayout? Layout { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SuppressLineNumbering { get; init; }
    /// <summary>Optional explicit outline level. Zero denotes body text. Null uses the paragraph role.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? OutlineLevel { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextParagraphProofing? Proofing { get; init; }

    [JsonIgnore]
    public string Text => string.Concat(Runs.Select(run => run.Text));

    public static TextParagraph Create(string text = "", ParagraphRole role = ParagraphRole.Body)
        => new(Guid.NewGuid(), [new TextRun(text)], role);
}

public sealed record PageSetup(
    double Width = 595.28, double Height = 841.89,
    double Left = 56.7, double Top = 56.7, double Right = 56.7, double Bottom = 56.7)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double Gutter { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool GutterOnRight { get; init; }

    /// <summary>Resolves physical page margins in points using the logical page number.</summary>
    public PageSetup ResolveMargins(TextPageBinding binding, int pageNumber)
    {
        bool mirroredEven = binding == TextPageBinding.Mirrored && pageNumber % 2 == 0;
        if (!mirroredEven && Gutter == 0 && !GutterOnRight) return this;
        double left = mirroredEven ? Right : Left;
        double right = mirroredEven ? Left : Right;
        if (binding == TextPageBinding.Top)
            return new(Width, Height, left, Top + Gutter, right, Bottom);
        return GutterOnRight != mirroredEven
            ? new(Width, Height, left, Top, right + Gutter, Bottom)
            : new(Width, Height, left + Gutter, Top, right, Bottom);
    }
}

public enum TextPageBinding { Standard, Mirrored, Top }

public sealed record TextDocument(Guid Id, ImmutableArray<TextParagraph> Paragraphs, PageSetup Page)
    : OfficeDocument(Id)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public TextPageBinding PageBinding { get; init; }

    public PageSetup GetFirstPageGeometry() => Page.ResolveMargins(PageBinding, FirstPageNumber ?? 1);

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextStyleSheet? Styles { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextFontTable? FontTable { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WordVbaProject? VbaProject { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? DefaultTabWidth { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IgnoreHangingIndentForNumberingTab { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool KeepFloatingTablesOnPage { get; init; }
    public ImmutableArray<TextCommentThread> CommentThreads { get; init; } = [];
    private readonly ImmutableArray<TextFigure> _figures = [];
    public ImmutableArray<TextFigure> Figures { get => _figures; init => _figures = value.IsDefault ? [] : value; }

    /// <summary>Pictures attached to physical pages independently of the document's paragraphs.</summary>
    public ImmutableArray<TextPagePicture> PagePictures
    {
        get => _pagePictures;
        init => _pagePictures = value.IsDefault ? [] : value;
    }
    private readonly ImmutableArray<TextPagePicture> _pagePictures = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextProofingSettings? Proofing { get; init; }
    public ImmutableArray<TextNote> Notes { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextNoteSettings? NoteSettings { get; init; }
    public ImmutableArray<TextRevision> Revisions { get; init; } = [];
    private readonly ImmutableArray<TextStructureRevision> _structureRevisions = [];
    public ImmutableArray<TextStructureRevision> StructureRevisions
    {
        get => _structureRevisions;
        init => _structureRevisions = value.IsDefault ? [] : value;
    }
    public bool TrackTextRevisions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextEditingProtection? EditingProtection { get; init; }
    public ImmutableArray<TextEditableRange> EditableRanges { get; init; } = [];
    public ImmutableArray<TextTable> Tables { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextTableStyleSheet? TableStyles { get; init; }
    public ImmutableArray<TextListStyle> ListStyles { get; init; } = [];
    public ImmutableArray<TextListInstance> Lists { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<TextNamedNumberingStyle> NumberingStyles { get; init; } = [];
    public ImmutableDictionary<Guid, RasterAsset> Assets { get; init; } = ImmutableDictionary<Guid, RasterAsset>.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PageHeaderFooter? HeaderFooter { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? FirstPageNumber { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextPunctuationCompression? PunctuationCompression { get; init; }
    public ImmutableArray<TextSectionBreak> SectionBreaks { get; init; } = [];
    private readonly ImmutableArray<TextFieldSpan> _fieldSpans = [];
    public ImmutableArray<TextFieldSpan> FieldSpans { get => _fieldSpans; init => _fieldSpans = value.IsDefault ? [] : value; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextColumnLayout? Columns { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextLineNumbering? LineNumbering { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextDocumentGrid? DocumentGrid { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextPageDecorations? PageDecorations { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PageBackgroundColor { get; init; }
    public ImmutableArray<TextCustomXmlItem> CustomXmlItems { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NativeGlossaryXml { get; init; }

    /// <summary>Returns effective section settings in body order, including the first section.</summary>
    public ImmutableArray<TextSectionLayout> GetSectionLayouts() => TextSections.Resolve(this);

    [JsonIgnore]
    public override DocumentKind Kind => DocumentKind.Text;
}

public sealed record TextTableCell(Guid Id, ImmutableArray<TextParagraph> Paragraphs, int ColumnSpan = 1, string? Fill = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextTableBorders? Borders { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextTablePreferredWidth? PreferredWidth { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextTableMargins? Margins { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public TextTableVerticalAlignment VerticalAlignment { get; init; }

    public static TextTableCell Create() => new(Guid.NewGuid(), [TextParagraph.Create()]);
}

public sealed record TextTableRow(Guid Id, ImmutableArray<TextTableCell> Cells, bool Header = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextTableBorders? Borders { get; init; }

    /// <summary>True keeps a row together when feasible. False explicitly allows a split.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? KeepTogether { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextTableMargins? CellMargins { get; init; }

    public static TextTableRow Create(int columns) => new(Guid.NewGuid(),
        Enumerable.Range(0, columns).Select(_ => TextTableCell.Create()).ToImmutableArray());
}

public sealed record TextTable(Guid Id, Guid? AfterParagraphId, ImmutableArray<double> ColumnWidths, ImmutableArray<TextTableRow> Rows)
{
    /// <summary>The owning cell of a nested table. Its paragraph anchor is relative to that cell.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ParentCellId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextTableFloatingPosition? FloatingPosition { get; init; }

    /// <summary>Rectangles spanning multiple rows. The upper-left cell owns the content.</summary>
    public ImmutableArray<CellRange> VerticalMerges { get; init; } = [];

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public TextTableLayout Layout { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextTablePreferredWidth? PreferredWidth { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextTableMargins? CellMargins { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextTableDesign? Design { get; init; }

    [JsonIgnore]
    public int RepeatingHeaderRowCount => Rows.TakeWhile(row => row.Header).Count();
}

public enum TextTableVerticalAlignment { Top, Center, Bottom }

public enum TextTableLayout { Fixed, AutoFit }

public enum TextTableWidthUnit { Points, Percent, None }

/// <summary>A table width is relative to the text column. A cell width is relative to its table.</summary>
public sealed record TextTablePreferredWidth(TextTableWidthUnit Unit, double Value = 0)
{
    internal bool IsValid => Unit switch
    {
        TextTableWidthUnit.Points => Value is >= 0 and <= 907_200,
        TextTableWidthUnit.Percent => Value is >= 0 and <= 655.34,
        TextTableWidthUnit.None => Value == 0,
        _ => false
    };

    internal double? InPoints(double referenceWidth) => Unit switch
    {
        TextTableWidthUnit.Points => Value,
        TextTableWidthUnit.Percent => referenceWidth * Value / 100,
        _ => null
    };
}

/// <summary>Cell margins in points. An unspecified side inherits the next applicable default.</summary>
public sealed record TextTableMargins(double? Left = null, double? Top = null, double? Right = null, double? Bottom = null)
{
    internal bool IsEmpty => Left is null && Top is null && Right is null && Bottom is null;
    internal bool IsValid => Side(Left) && Side(Top) && Side(Right) && Side(Bottom);

    internal static TextTableMargins Resolve(TextTableMargins? cell, TextTableMargins? row, TextTableMargins? table) =>
        new(cell?.Left ?? row?.Left ?? table?.Left ?? 5, cell?.Top ?? row?.Top ?? table?.Top ?? 5,
            cell?.Right ?? row?.Right ?? table?.Right ?? 5, cell?.Bottom ?? row?.Bottom ?? table?.Bottom ?? 5);

    private static bool Side(double? value) => value is null or >= 0 and <= 14_400;
}

/// <summary>The Normal style font used to interpret spreadsheet column widths.</summary>
public sealed record WorkbookGridFont(string Family, double Points)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public WorksheetThemeFontRole Theme { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ThemeScript { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetCellColor? Color { get; init; }
}

public sealed record WorkbookDocument(Guid Id, ImmutableArray<Worksheet> Sheets) : OfficeDocument(Id)
{
    private readonly ImmutableArray<WorkbookExternalLink> _externalLinks = [];
    private readonly ImmutableArray<WorkbookDataConnection> _dataConnections = [];
    private readonly ImmutableDictionary<Guid, WorksheetCommentPerson> _commentPeople = ImmutableDictionary<Guid, WorksheetCommentPerson>.Empty;
    [JsonIgnore]
    public override DocumentKind Kind => DocumentKind.Workbook;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public WorkbookCalculationMode CalculationMode { get; init; }
    public bool PrecisionAsDisplayed { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long CalculationRevision { get; init; }
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal WorkbookCoordinateHistory? Coordinates { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkbookVbaProject? VbaProject { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkbookGridFont? GridFont { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkbookCellPalette? CellPalette { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkbookFontTheme? FontTheme { get; init; }
    private readonly ImmutableArray<WorksheetNamedStyle> _namedCellStyles = [];
    public ImmutableArray<WorksheetNamedStyle> NamedCellStyles
    {
        get => _namedCellStyles;
        init => _namedCellStyles = value.IsDefault ? [] : value;
    }
    /// <summary>Worksheet tabs selected in the saved workbook view.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetTabSelection? TabSelection { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Guid PrimaryWindowId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkbookWindowBounds? PrimaryWindowBounds { get; init; }
    public WorkbookWindowVisibility PrimaryWindowVisibility { get; init; }
    private ImmutableArray<WorkbookWindowView> _additionalWindows = [];
    public ImmutableArray<WorkbookWindowView> AdditionalWindows
    {
        get => _additionalWindows;
        init => _additionalWindows = value.IsDefault ? [] : value;
    }
    public ImmutableArray<WorkbookDefinedName> DefinedNames { get; init; } = [];
    private ImmutableArray<WorkbookSlicer> _slicers = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<WorkbookSlicer> Slicers
    {
        get => _slicers;
        init => _slicers = value.IsDefault ? [] : value;
    }
    public ImmutableDictionary<Guid, WorksheetCommentPerson> CommentPeople
    {
        get => _commentPeople;
        init => _commentPeople = value ?? ImmutableDictionary<Guid, WorksheetCommentPerson>.Empty;
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<WorkbookExternalLink> ExternalLinks
    {
        get => _externalLinks;
        init => _externalLinks = value.IsDefault ? [] : value;
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<WorkbookDataConnection> DataConnections
    {
        get => _dataConnections;
        init => _dataConnections = value.IsDefault ? [] : value;
    }
    private readonly ImmutableArray<WorksheetDelimitedImportRecord> _delimitedImports = [];

    /// <summary>Recent successful text imports, with their source fingerprint and interpretation choices.</summary>
    public ImmutableArray<WorksheetDelimitedImportRecord> DelimitedImports
    {
        get => _delimitedImports;
        init => _delimitedImports = value.IsDefault ? [] : value;
    }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkbookProtection? Protection { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkbookDataModel? DataModel { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public WorkbookDateSystem DateSystem { get; init; }
    public WorkbookReferenceStyle ReferenceStyle { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LegacyImplicitIntersection { get; init; }
}

public sealed record WorkbookDefinedName(Guid Id, string Name, Guid? WorksheetId, string Formula, bool Hidden = false, string? Comment = null);

public enum WorksheetVisibility { Visible, Hidden, VeryHidden }
public enum WorksheetKind { Grid, ChartSheet }

/// <summary>The saved magnification and fit setting of a chart sheet.</summary>
public readonly record struct WorksheetChartSheetView(int ZoomPercent, bool FitToWindow = false);
public sealed record WorksheetChartSheetProtection(bool Content, bool Objects, SpreadsheetProtectionKey? Key = null);

public sealed record Worksheet(Guid Id, string Name, ImmutableDictionary<CellAddress, Cell> Cells)
{
    private readonly ImmutableArray<WorksheetDrawing> _drawings = [];
    private readonly ImmutableArray<WorksheetDataTable> _dataTables = [];
    private readonly ImmutableArray<WorksheetDrawingPassthrough> _drawingPassthrough = [];
    private readonly ImmutableArray<WorksheetEmbeddedObject> _embeddedObjects = [];
    private readonly ImmutableDictionary<int, double> _columnWidths = ImmutableDictionary<int, double>.Empty;
    private readonly ImmutableDictionary<CellAddress, WorksheetCommentThread> _commentThreads = ImmutableDictionary<CellAddress, WorksheetCommentThread>.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public WorksheetKind Kind { get; init; }
    [JsonIgnore]
    public bool IsChartSheet => Kind == WorksheetKind.ChartSheet;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetChartSheetView? ChartSheetView { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetChartSheetProtection? ChartSheetProtection { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public WorksheetVisibility Visibility { get; init; }
    [JsonIgnore]
    public bool IsVisible => Visibility == WorksheetVisibility.Visible;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TabColor { get; init; }
    public ImmutableDictionary<CellAddress, WorksheetNote> Notes { get; init; } = ImmutableDictionary<CellAddress, WorksheetNote>.Empty;
    public ImmutableDictionary<CellAddress, WorksheetCommentThread> CommentThreads
    {
        get => _commentThreads;
        init => _commentThreads = value ?? ImmutableDictionary<CellAddress, WorksheetCommentThread>.Empty;
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public FrozenWorksheetPane FrozenPane { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetSplitView? SplitView { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetViewportState? Viewport { get; init; }
    /// <summary>The worksheet's saved reading direction, also used by context-directed data bars.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RightToLeft { get; init; }
    public ImmutableArray<WorksheetValidation> Validations { get; init; } = [];
    public ImmutableArray<WorksheetMerge> Merges { get; init; } = [];
    public ImmutableArray<WorkbookTable> Tables { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<WorksheetArrayFormula> ArrayFormulas { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<WorksheetDataTable> DataTables
    {
        get => _dataTables;
        init => _dataTables = value.IsDefault ? [] : value;
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetScenarioSet? ScenarioSet { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<WorkbookPivotTable> PivotTables { get; init; } = [];
    public ImmutableArray<WorksheetChart> Charts { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<WorksheetDrawing> Drawings
    {
        get => _drawings;
        init => _drawings = value.IsDefault ? [] : value;
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<WorksheetDrawingPassthrough> DrawingPassthrough
    {
        get => _drawingPassthrough;
        init => _drawingPassthrough = value.IsDefault ? [] : value;
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<WorksheetEmbeddedObject> EmbeddedObjects
    {
        get => _embeddedObjects;
        init => _embeddedObjects = value.IsDefault ? [] : value;
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<WorksheetSparklineGroup> SparklineGroups { get; init; } = [];
    public double? DefaultRowHeight { get; init; }
    /// <summary>Rows whose size was set explicitly. Other rows can grow as their contents are laid out.</summary>
    public ImmutableDictionary<int, double> RowHeights { get; init; } = ImmutableDictionary<int, double>.Empty;
    /// <summary>Automatic row heights cached by the application that last saved an XLSX file.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableDictionary<int, double>? AutomaticRowHeights { get; init; }
    /// <summary>Explicit column widths in the native spreadsheet character units.</summary>
    public ImmutableDictionary<int, double> ColumnWidths
    {
        get => _columnWidths;
        init => _columnWidths = value ?? ImmutableDictionary<int, double>.Empty;
    }
    public ImmutableArray<WorksheetConditionalFormat> ConditionalFormats { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetProtection? Protection { get; init; }
    public ImmutableArray<WorksheetEditableRange> EditableRanges { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetFilter? AutoFilter { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetAdvancedFilter? AdvancedFilter { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetSortState? SortState { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetPrintSettings? PrintSettings { get; init; }
    public ImmutableArray<int> ManuallyHiddenRows { get; init; } = [];
    public ImmutableArray<int> ManuallyHiddenColumns { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetOutline? Outline { get; init; }
    public WorksheetMerge? MergeAt(CellAddress address) => Merges.FirstOrDefault(merge => merge.Range.Contains(address));
    public WorksheetArrayFormula? ArrayFormulaAt(CellAddress address) => ArrayFormulas.FirstOrDefault(item => item.Range.Contains(address));
    public WorksheetDataTable? DataTableAt(CellAddress address) => DataTables.FirstOrDefault(item => item.Output.Contains(address));
    public WorkbookPivotTable? PivotAt(CellAddress address) => PivotTables.FirstOrDefault(item => item.Output.Contains(address));
    public CellRange ExpandMergedSelection(CellRange selection) => WorksheetMerges.Expand(Merges, selection);

    public CellRange CenteredAcrossRange(CellAddress anchor)
    {
        int last = anchor.Column;
        if (Cells.GetValueOrDefault(anchor) is { Input.Length: > 0, Style.HorizontalAlignment: CellHorizontalAlignment.CenterAcross })
            while (last + 1 < CellAddress.ColumnCount)
            {
                var adjacent = new CellAddress(anchor.Row, last + 1);
                if (Cells.GetValueOrDefault(adjacent) is not { Input.Length: 0, Style.HorizontalAlignment: CellHorizontalAlignment.CenterAcross }
                    || MergeAt(adjacent) is not null)
                    break;
                last++;
            }
        return new CellRange(anchor, new CellAddress(anchor.Row, last));
    }
    public static Worksheet Create(string name) => new(Guid.NewGuid(), name, ImmutableDictionary<CellAddress, Cell>.Empty);
}

public readonly record struct FrozenWorksheetPane(int Rows, int Columns)
{
    [JsonIgnore]
    public bool IsActive => Rows != 0 || Columns != 0;
    [JsonIgnore]
    public bool IsValid => Rows is >= 0 and < CellAddress.RowCount && Columns is >= 0 and < CellAddress.ColumnCount;
}

public enum CellValueKind { Auto, Text, Number, Boolean, Error }
public enum CellNumberFormat { General, Decimal, Percent, Currency, Date, Time, DateTime }
public enum CellHorizontalAlignment { General, Left, Center, Right, CenterAcross, Fill, Justify, Distributed }
public enum CellVerticalAlignment { Bottom, Center, Top, Justify, Distributed }

public sealed record Cell(string Input, CellValueKind ValueKind = CellValueKind.Auto, CellStyle? Style = null, string? ImportedCache = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CellValueKind? ImportedCacheKind { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkbookFormulaResult? CalculatedCache { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkbookArrayResult? ImportedArrayCache { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FormulaResultUnverified { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetRichText? RichText { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetRichValue? RichValue { get; init; }
    [JsonIgnore]
    public bool IsFormula => ValueKind == CellValueKind.Auto && Input.StartsWith('=');

    public Cell WithRichValue(WorksheetRichValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        value.Validate();
        return new(value.DisplayName, CellValueKind.Text, Style) { RichValue = value };
    }

    /// <summary>Stores editable runs as a literal value, including text that resembles a formula or number.</summary>
    public Cell WithRichText(WorksheetRichText text)
    {
        ArgumentNullException.ThrowIfNull(text);
        text.Validate();
        return this with
        {
            Input = text.PlainText, ValueKind = CellValueKind.Text, ImportedCache = null, ImportedCacheKind = null,
            CalculatedCache = null, ImportedArrayCache = null, FormulaResultUnverified = false, RichValue = null, RichText = text.Runs.IsEmpty ? null : text
        };
    }

    internal static bool ContentChanged(Cell? previous, Cell? current)
        => current?.RichValue != previous?.RichValue || !(string.IsNullOrEmpty(current?.Input) && string.IsNullOrEmpty(previous?.Input)) &&
            (current?.Input != previous?.Input || current?.ValueKind != previous?.ValueKind);
}

public sealed record CellStyle(
    bool Bold = false, string? Color = null, string? Fill = null,
    CellNumberFormat NumberFormat = CellNumberFormat.General, bool Italic = false)
{
    public const int StackedTextRotation = 255;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetPatternFill? PatternFill { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetCellBorders? Borders { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetStyleLink? NamedStyle { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetFontDetails? FontDetails { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NumberFormatCode { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? BuiltInNumberFormatId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public CellHorizontalAlignment HorizontalAlignment { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public CellVerticalAlignment VerticalAlignment { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Indent { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool WrapText { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ShrinkToFit { get; init; }
    /// <summary>Degrees above the horizontal, from -90 to 90, or 255 for stacked characters.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int TextRotation { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FontFamily { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? PointSize { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Locked { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HiddenFormula { get; init; }

    internal bool IsTextLayoutValid() => Enum.IsDefined(HorizontalAlignment) && Enum.IsDefined(VerticalAlignment) &&
        Indent is >= 0 and <= 250 && TextRotation is >= -90 and <= 90 or StackedTextRotation &&
        (FontFamily is null || FontFamily.Length is > 0 and <= 255 && !string.IsNullOrWhiteSpace(FontFamily)) &&
        PointSize is null or (>= 1 and <= 409);
}

[JsonConverter(typeof(CellAddressJsonConverter))]
public readonly record struct CellAddress(int Row, int Column) : IComparable<CellAddress>
{
    public const int RowCount = 1_048_576;
    public const int ColumnCount = 16_384;

    public bool IsValid => Row is >= 0 and < RowCount && Column is >= 0 and < ColumnCount;

    public int CompareTo(CellAddress other)
        => Row == other.Row ? Column.CompareTo(other.Column) : Row.CompareTo(other.Row);

    public override string ToString() => ColumnLabel(Column) + (Row + 1).ToString(CultureInfo.InvariantCulture);

    public static string ColumnLabel(int column)
    {
        if (column is < 0 or >= ColumnCount)
            throw new ArgumentOutOfRangeException(nameof(column));

        Span<char> label = stackalloc char[3];
        var index = label.Length;
        for (int remaining = column + 1; remaining > 0; remaining = (remaining - 1) / 26)
            label[--index] = (char)('A' + (remaining - 1) % 26);
        return new string(label[index..]);
    }

    public static bool TryParse(ReadOnlySpan<char> text, out CellAddress address)
    {
        address = default;
        text = text.Trim();
        if (!text.IsEmpty && text[0] == '$')
            text = text[1..];

        int index = 0, column = 0;
        while (index < text.Length && char.ToUpperInvariant(text[index]) is >= 'A' and <= 'Z')
        {
            column = column * 26 + char.ToUpperInvariant(text[index++]) - 'A' + 1;
            if (column > ColumnCount)
                return false;
        }

        if (index < text.Length && text[index] == '$')
            index++;

        if (column == 0 || !int.TryParse(text[index..], NumberStyles.None, CultureInfo.InvariantCulture, out int row))
            return false;

        address = new CellAddress(row - 1, column - 1);
        return address.IsValid;
    }
}

public sealed class CellAddressJsonConverter : JsonConverter<CellAddress>
{
    public override CellAddress Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => Parse(reader.GetString());

    public override CellAddress ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => Parse(reader.GetString());

    public override void Write(Utf8JsonWriter writer, CellAddress value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.ToString());

    public override void WriteAsPropertyName(Utf8JsonWriter writer, CellAddress value, JsonSerializerOptions options)
        => writer.WritePropertyName(value.ToString());

    private static CellAddress Parse(string? text) => CellAddress.TryParse(text, out var address)
        ? address : throw new JsonException("无效的单元格地址。");
}

public readonly record struct CellRange(CellAddress Start, CellAddress End)
{
    public int Top => Math.Min(Start.Row, End.Row);
    public int Bottom => Math.Max(Start.Row, End.Row);
    public int Left => Math.Min(Start.Column, End.Column);
    public int Right => Math.Max(Start.Column, End.Column);
    public long Count => (long)(Bottom - Top + 1) * (Right - Left + 1);
    public bool Contains(CellAddress address)
        => address.Row >= Top && address.Row <= Bottom && address.Column >= Left && address.Column <= Right;
    public bool Intersects(CellRange other)
        => Top <= other.Bottom && Bottom >= other.Top && Left <= other.Right && Right >= other.Left;

    public override string ToString() => Start == End ? Start.ToString() : $"{new CellAddress(Top, Left)}:{new CellAddress(Bottom, Right)}";
}

public record LogicalBounds(double X, double Y, double Width, double Height);
public enum SlideObjectKind { Text, Rectangle, Ellipse, Line, Image, Table, Chart, Media, Group }
public enum SlidePictureMask
{
    Rectangle = 0,
    Ellipse = 1,
    RoundedRectangle,
    SnippedRectangle,
    Triangle,
    RightTriangle,
    Diamond,
    Parallelogram,
    Trapezoid,
    Pentagon,
    Hexagon,
    Octagon,
    Chevron,
    RightArrow,
    FivePointStar,
    Heart,
    Plus,
    Donut
}

/// <summary>A native DrawingML adjustment value of a picture's preset geometry.</summary>
public readonly record struct SlidePictureMaskAdjustment(string Name, int Value);

public sealed record SlideObject(
    Guid Id, SlideObjectKind Kind, LogicalBounds Bounds, string Text = "",
    double PointSize = 24, string Color = "#172A24", string? Fill = null, bool Bold = false,
    string? Stroke = null, double Rotation = 0, ParagraphAlignment Alignment = ParagraphAlignment.Left,
    Guid? AssetId = null, ImageCrop? Crop = null, string AlternateText = "")
{
    /// <summary>Local shape effects. The preview never replaces the native parameters.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideShapeEffects? Effects { get; init; }
    /// <summary>The explicit object name. Groups use the name in their group record.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Hidden { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideTable? Table { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideChart? Chart { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideMedia? Media { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideVisual? Visual { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideTextBox? TextBox { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideRichText? RichText { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideObjectDesign? Design { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideObjectGroup? Group { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideConnector? Connector { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FlipHorizontal { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FlipVertical { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public SlidePictureMask PictureMask { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<SlidePictureMaskAdjustment> PictureMaskAdjustments { get; init; }
    /// <summary>A custom picture outline, used with the default rectangular preset and no preset adjustments.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlidePicturePath? PictureOutline { get; init; }
    internal bool HasPictureOutline => PictureOutline is not null || PictureMask != SlidePictureMask.Rectangle;
    /// <summary>Multiplies the source picture's alpha. Null preserves the original alpha.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? PictureOpacity { get; init; }
    /// <summary>The full-resolution raster kept with a compressed picture.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? OriginalPictureAssetId { get; init; }

    internal SlideRichText EditableRichText()
    {
        if (RichText is { } rich) return rich;
        var plain = SlideRichText.FromPlainText(Text);
        return Design?.TextBody is null ? plain : new(plain.Paragraphs.Select(paragraph =>
            paragraph with { Placeholder = new() }).ToImmutableArray());
    }

    /// <summary>Updates the formatted text and its plain text projection for search and accessibility.</summary>
    public SlideObject WithRichText(SlideRichText value)
    {
        ArgumentNullException.ThrowIfNull(value);
        value.Validate();
        return this with { Text = value.PlainText, RichText = value };
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideAction? ClickAction { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsZoomSummary { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsDecorative { get; init; }
    /// <summary>Explicit cross-slide pairing name. PPTX stores it with the native double-exclamation prefix.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MorphKey { get; init; }
}

public sealed record Slide(Guid Id, string? Background, ImmutableArray<SlideObject> Objects, string Notes = "", bool Hidden = false)
{
    // Preserves copy provenance within the editing session for native save preflight.
    [JsonIgnore]
    internal ImmutableStack<Guid> DuplicateSources { get; init; } = ImmutableStack<Guid>.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideDesignBinding? Design { get; init; }
    /// <summary>Resolved master and layout graphics, painted beneath editable slide objects.</summary>
    [JsonIgnore]
    public ImmutableArray<SlideObject> InheritedArtwork { get; internal init; } = [];
    internal IEnumerable<SlideObject> DrawingObjects => InheritedArtwork.Where(item => !item.Hidden)
        .Concat(SlideObjectTree.Project(Objects, includeHidden: false));
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideTransition? Transition { get; init; }
    public ImmutableArray<SlideAnimation> Animations { get; init; } = [];
    public ImmutableArray<Guid> ReadingOrder { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideRehearsal? Rehearsal { get; init; }

    [JsonIgnore]
    public string Label
    {
        get
        {
            var content = SlideObjectTree.All(Objects).Where(item => !item.IsDecorative);
            return content.Where(item => item.Kind != SlideObjectKind.Image && !string.IsNullOrWhiteSpace(item.Text))
                .OrderByDescending(item => item.PointSize).Select(item => FirstLine(item.Text)).FirstOrDefault()
                ?? content.SelectMany(item => item.Table?.Rows.SelectMany(row => row.Cells) ?? [])
                    .Select(cell => FirstLine(cell.Text)).FirstOrDefault(text => text.Length > 0)
                ?? content.Select(item => item.Chart?.Title).FirstOrDefault(title => !string.IsNullOrWhiteSpace(title))
                ?? content.Select(item => item.Media?.Name).FirstOrDefault(name => name is not null)
                ?? (content.Any(item => item.Kind == SlideObjectKind.Chart) ? "图表" :
                    content.Any(item => item.Kind == SlideObjectKind.Table) ? "表格" : "空白幻灯片");
        }
    }

    private static string FirstLine(string text) => text.ReplaceLineEndings("\n").Trim().Split('\n')[0];
}

public sealed record PresentationDocument(Guid Id, ImmutableArray<Slide> Slides, double Width = 960, double Height = 540)
    : OfficeDocument(Id)
{
    /// <summary>PowerPoint's final flag is an editing preference, independent of encryption.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsMarkedAsFinal { get; init; }
    /// <summary>A modification verifier exists in the original package. Its contents stay in the source.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasModificationPassword { get; init; }
    [JsonIgnore]
    public bool IsEditRestricted => IsMarkedAsFinal || HasModificationPassword;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PresentationDesign? Design { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PresentationVbaProject? VbaProject { get; init; }
    public ImmutableDictionary<Guid, RasterAsset> Assets { get; init; } = ImmutableDictionary<Guid, RasterAsset>.Empty;
    public ImmutableDictionary<Guid, SlideMediaAsset> MediaAssets { get; init; } = ImmutableDictionary<Guid, SlideMediaAsset>.Empty;
    public ImmutableDictionary<Guid, SlideVisualAsset> VisualAssets { get; init; } = ImmutableDictionary<Guid, SlideVisualAsset>.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideViewSettings? ViewSettings { get; init; }
    public ImmutableArray<SlideCommentThread> CommentThreads { get; init; } = [];
    public ImmutableArray<PresentationSection> Sections { get; init; } = [];
    public ImmutableArray<PresentationCustomShow> CustomShows { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? DefaultCustomShowId { get; init; }
    /// <summary>Paper coordinate system for the notes master, in points.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PresentationPageSize? NotesPaper { get; init; }
    /// <summary>Independent handout paper, when supplied by the source format. Otherwise uses notes paper.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PresentationPageSize? HandoutPaper { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PresentationPrintMaster? NotesMaster { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PresentationPrintMaster? HandoutMaster { get; init; }
    [JsonIgnore]
    public override DocumentKind Kind => DocumentKind.Presentation;

    public static PresentationPageSize DefaultNotesPaper { get; } = new PresentationPageSize(210 * 72 / 25.4, 297 * 72 / 25.4).Normalize();

    internal PresentationPageSize PrintPaper(bool handouts) =>
        (handouts ? HandoutPaper ?? NotesPaper : NotesPaper) ?? DefaultNotesPaper;

    internal IEnumerable<SlideObject> SourceObjects(ImmutableArray<Slide> slides, PresentationDesign? design) =>
        slides.SelectMany(slide => SlideObjectTree.All(slide.Objects)).Concat(design?.ArtworkObjects() ?? [])
            .Concat(NotesMaster?.Artwork ?? []).Concat(HandoutMaster?.Artwork ?? []);
}

public sealed record PdfDocument(Guid Id, ImmutableArray<byte> Bytes)
    : OfficeDocument(Id)
{
    public override DocumentKind Kind => DocumentKind.Pdf;
}

public static class DocumentFactory
{
    public static OfficeDocument Create(DocumentKind kind) => kind switch
    {
        DocumentKind.Text => new TextDocument(Guid.NewGuid(), [TextParagraph.Create()], new PageSetup()),
        DocumentKind.Workbook => new WorkbookDocument(Guid.NewGuid(), [Worksheet.Create("Sheet1")]),
        DocumentKind.Presentation => new PresentationDocument(Guid.NewGuid(), [CreateSlide()]),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static Slide CreateSlide() => new(Guid.NewGuid(), "#FFFFFF", []);
}
