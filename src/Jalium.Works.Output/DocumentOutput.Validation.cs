using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Xml;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    /// <summary>Checks document import and, for PDF, the cross-reference structure and page tree.</summary>
    public static async Task<WorksDocumentValidationReport> ValidateDocumentAsync(string path, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var hint = DocumentStore.FindFormatForPath(path);
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 65_536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (input.Length > DocumentStore.MaximumFileBytes)
            return ValidationFailure(WorksDocumentValidationStatus.Unsupported, hint, "DOCUMENT_READ_LIMIT", "文档超出读取容量。");

        // Keep recognizable malformed documents distinct from input outside the import formats.
        byte[] prefix = new byte[1032];
        int length = await input.ReadAtLeastAsync(prefix, prefix.Length, false, token).ConfigureAwait(false);
        var (markedFormat, hasDocumentMarker) = ValidationInputMarker(prefix.AsSpan(0, length));
        input.Position = 0;
        var format = markedFormat ?? hint;

        try
        {
            var session = await DocumentStore.OpenAsync(input, Path.GetFileName(path), readOnly: true, cancellationToken: token)
                .ConfigureAwait(false);
            var document = session.Snapshot.Document;
            if (document is PdfDocument pdf)
            {
                if (NativePdfStructure.TryReadPageCount(pdf.Bytes.AsMemory(), out int pages, out bool encrypted, out _, token))
                    return new(WorksDocumentValidationStatus.Valid, DocumentFormat.Pdf, DocumentKind.Pdf, pages, []);
                return encrypted ? ValidationPasswordRequired(DocumentFormat.Pdf) : InvalidValidationInput(DocumentFormat.Pdf);
            }

            return new(WorksDocumentValidationStatus.Valid, session.SourceFormat, document.Kind, null, ValidationFindings(session.Notices));
        }
        catch (OfficePasswordRequiredException)
        {
            return ValidationPasswordRequired(hint is { } office &&
                DocumentStore.SupportsPasswordProtection(office) ? office : null);
        }
        catch (NativeSchemaException error) when (error.Failure is NativeSchemaFailure.UnsupportedEnvelope or NativeSchemaFailure.UnsupportedModel)
        {
            return ValidationFailure(WorksDocumentValidationStatus.Unsupported, DocumentFormat.Works,
                "DOCUMENT_VERSION_UNSUPPORTED", "当前读取器不支持该文档版本。");
        }
        catch (NotSupportedException error) when (error is not PlatformNotSupportedException)
        {
            return format is not null && !hasDocumentMarker && format != DocumentFormat.Html
                ? InvalidValidationInput(format)
                : ValidationFailure(WorksDocumentValidationStatus.Unsupported, format,
                    "DOCUMENT_UNSUPPORTED", "当前读取器不支持该文档类型或使用的格式特性。");
        }
        catch (Exception error) when (error is InvalidDataException or XmlException or JsonException or DecoderFallbackException or
            OfficeIntegrityException or WorkbookModelException or NativeSchemaException { Failure: NativeSchemaFailure.UnrecognizedContent })
        {
            return InvalidValidationInput(format);
        }
    }

    private static (DocumentFormat? Format, bool HasDocumentMarker) ValidationInputMarker(ReadOnlySpan<byte> prefix)
    {
        if (CompoundFileReader.Matches(prefix) || prefix.StartsWith("PK\u0003\u0004"u8)) return (null, true);
        if (prefix.StartsWith("JALIUM-WORKS\n"u8)) return (DocumentFormat.Works, true);
        if (RichTextFormat.Matches(prefix)) return (DocumentFormat.Rtf, true);
        if (prefix.StartsWith("%PDF-"u8) || PdfFileHeader.Find(prefix) >= 0) return (DocumentFormat.Pdf, true);
        if (TextHtmlFormat.Matches(prefix)) return (DocumentFormat.Html, true);
        return (null, false);
    }

    private static WorksDocumentValidationReport InvalidValidationInput(DocumentFormat? format) => format == DocumentFormat.Pdf
        ? ValidationFailure(WorksDocumentValidationStatus.Invalid, format, "PDF_INVALID", "无法读取有效的 PDF 结构或页面树。")
        : ValidationFailure(WorksDocumentValidationStatus.Invalid, format, "DOCUMENT_INVALID", "无法读取文档结构或内容。");

    private static WorksDocumentValidationReport ValidationPasswordRequired(DocumentFormat? format) =>
        ValidationFailure(WorksDocumentValidationStatus.PasswordRequired, format,
            format == DocumentFormat.Pdf ? "PDF_PASSWORD_REQUIRED" : "DOCUMENT_PASSWORD_REQUIRED", "文档需要打开密码。");

    private static WorksDocumentValidationReport ValidationFailure(WorksDocumentValidationStatus status, DocumentFormat? format,
        string code, string message) => new(status, format, ValidationDocumentKind(format), null,
            [new(code, WorksDocumentValidationSeverity.Error, message)]);

    private static DocumentKind? ValidationDocumentKind(DocumentFormat? format) => format switch
    {
        DocumentFormat.Pdf => DocumentKind.Pdf,
        DocumentFormat.Text or DocumentFormat.Rtf or DocumentFormat.Html or DocumentFormat.Doc or DocumentFormat.Dot or DocumentFormat.Odt
            => DocumentKind.Text,
        DocumentFormat.Csv or DocumentFormat.Tsv or DocumentFormat.Xls or DocumentFormat.Xlt or DocumentFormat.Xlsb or DocumentFormat.Ods
            => DocumentKind.Workbook,
        DocumentFormat.Ppt or DocumentFormat.Odp => DocumentKind.Presentation,
        { } known when known.IsWordPackage() => DocumentKind.Text,
        { } known when known.IsWorkbookPackage() => DocumentKind.Workbook,
        { } known when known.IsPresentationPackage() => DocumentKind.Presentation,
        _ => null
    };

    private static ImmutableArray<WorksDocumentValidationFinding> ValidationFindings(ImmutableArray<CompatibilityNotice> notices)
    {
        var findings = ImmutableArray.CreateBuilder<WorksDocumentValidationFinding>();
        var reported = new HashSet<(string Code, WorksDocumentValidationSeverity Severity)>();
        foreach (var notice in notices)
        {
            string code = notice.Code.Length <= 64 && notice.Code.Length > 0 &&
                notice.Code.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c is '-' or '_')
                ? notice.Code : "DOCUMENT_COMPATIBILITY";
            var severity = notice.Impact == CompatibilityImpact.Information
                ? WorksDocumentValidationSeverity.Information : WorksDocumentValidationSeverity.Warning;
            if (!reported.Add((code, severity))) continue;
            if (findings.Count == WorksDocumentValidationReport.MaximumFindings)
            {
                findings[^1] = new("DOCUMENT_FINDINGS_LIMIT", WorksDocumentValidationSeverity.Warning, "另有兼容性说明未列出。");
                break;
            }
            string message = notice.Impact switch
            {
                CompatibilityImpact.Information => "源文档包含一项兼容性说明。",
                CompatibilityImpact.Limited => "当前读取器对一项源文档特性的支持有限。",
                _ => "一项源文档特性可能无法完全保留。"
            };
            findings.Add(new(code, severity, message));
        }
        return findings.ToImmutable();
    }
}
