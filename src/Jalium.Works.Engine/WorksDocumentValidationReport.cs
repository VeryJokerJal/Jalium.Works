using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

[JsonConverter(typeof(JsonStringEnumConverter<WorksDocumentValidationStatus>))]
public enum WorksDocumentValidationStatus { Valid, Invalid, PasswordRequired, Unsupported }

[JsonConverter(typeof(JsonStringEnumConverter<WorksDocumentValidationSeverity>))]
public enum WorksDocumentValidationSeverity { Information, Warning, Error }

public sealed record WorksDocumentValidationFinding(string Code, WorksDocumentValidationSeverity Severity, string Message);

public sealed record WorksDocumentValidationReport(WorksDocumentValidationStatus Status,
    [property: JsonConverter(typeof(JsonStringEnumConverter<DocumentFormat>))] DocumentFormat? Format,
    [property: JsonConverter(typeof(JsonStringEnumConverter<DocumentKind>))] DocumentKind? Kind,
    int? PageCount, ImmutableArray<WorksDocumentValidationFinding> Findings)
{
    internal const int MaximumFindings = 64;
}
