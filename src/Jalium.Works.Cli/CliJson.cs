using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Cli;

[JsonDerivedType(typeof(TextContent))]
[JsonDerivedType(typeof(WorkbookContent))]
[JsonDerivedType(typeof(PresentationContent))]
[JsonDerivedType(typeof(PdfContent))]
internal abstract record InspectContent;

internal sealed record TextContent(int Paragraphs, PageSetup Page) : InspectContent;
internal sealed record WorksheetSummary(string Name, int Cells);
internal sealed record WorkbookContent(WorksheetSummary[] Worksheets) : InspectContent;
internal sealed record PresentationContent(int Slides, double Width, double Height) : InspectContent;
internal sealed record PdfContent(int Bytes) : InspectContent;
internal sealed record InspectReport(int Schema, Guid Id, DocumentKind Kind, long Revision, bool IsReadOnly,
    InspectContent Content, ImmutableArray<CompatibilityNotice> Notices);
internal sealed record ConversionReport(string Path, long Revision, DocumentFormat Format, ImmutableArray<CompatibilityNotice> Notices,
    DocumentFormat SourceFormat, Guid SourceDocumentId, bool AllowLoss);
internal sealed record PdfRecoveryReport(string Path, long Revision, string Mode, int SourcePageCount,
    ImmutableArray<PdfRecoveredPage> Pages, ImmutableArray<CompatibilityNotice> Notices);
internal sealed record PdfExportReport(string Path, long Revision, int PageCount, ImmutableArray<CompatibilityNotice> Notices,
    FixedPageEnvironment Environment);
internal sealed record PngExportReport(string Path, PngPageReceipt Image, ImmutableArray<CompatibilityNotice> Notices,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PngRenderEnvironment? Environment = null);
internal sealed record CellReport(string Sheet, string Address, string? Input, FormulaValue Value, string Display, CellStyle? DisplayStyle);
internal sealed record CompatibilityFailure(string Error, SavePreview Preview);
internal sealed record CliFailure(string Error, string Message);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true,
    UseStringEnumConverter = true, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(InspectReport))]
[JsonSerializable(typeof(ConversionReport))]
[JsonSerializable(typeof(PdfRecoveryReport))]
[JsonSerializable(typeof(PdfExportReport))]
[JsonSerializable(typeof(PdfArchiveExportResult))]
[JsonSerializable(typeof(PdfTaggedExportResult))]
[JsonSerializable(typeof(PdfValidationReport))]
[JsonSerializable(typeof(PngExportReport))]
[JsonSerializable(typeof(CellReport))]
[JsonSerializable(typeof(ImmutableArray<PdfSearchHit>), TypeInfoPropertyName = "PdfSearchHits")]
[JsonSerializable(typeof(CompatibilityFailure))]
[JsonSerializable(typeof(CliFailure))]
internal sealed partial class CliJson : JsonSerializerContext;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(WorksDocumentValidationReport))]
internal sealed partial class CliValidationJson : JsonSerializerContext;
