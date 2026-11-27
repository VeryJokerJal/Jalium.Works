using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public enum PdfValidationProfile { PdfA2b, PdfUa1 }

/// <summary>Configuration for a locally installed veraPDF command-line JAR and Java runtime.</summary>
public sealed record PdfValidationOptions(string VeraPdfJar, string? JavaExecutable = null, TimeSpan? Timeout = null)
{
    /// <summary>Reads the validator location from the host environment.</summary>
    public static PdfValidationOptions? FromEnvironment()
    {
        var jar = Environment.GetEnvironmentVariable("JALIUM_WORKS_VERAPDF_JAR");
        return string.IsNullOrWhiteSpace(jar) ? null : new(jar, Environment.GetEnvironmentVariable("JALIUM_WORKS_JAVA"));
    }
}

public sealed record PdfValidationFailure(string Specification, string Clause, string Test, string Description, long FailedChecks);

/// <summary>The result of validating a specific byte sequence against one explicit profile.</summary>
public sealed record PdfValidationReport(PdfValidationProfile Profile, bool IsCompliant, string Sha256, long Bytes,
    string Validator, string ValidatorVersion, long PassedRules, long FailedRules, long PassedChecks, long FailedChecks,
    ImmutableArray<PdfValidationFailure> Failures)
{
    public Task SaveAsync(string path, bool overwrite = false, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("验证报告需要 .json 扩展名。", nameof(path));
        return AtomicFile.WriteAsync(path, JsonSerializer.SerializeToUtf8Bytes(this, PdfValidationJson.Default.PdfValidationReport),
            overwrite, cancellationToken);
    }
}

/// <summary>A failed conformance check leaves the destination unchanged and returns its validation report.</summary>
public sealed record PdfArchiveExportResult(string? Path, long Revision, int PageCount, PdfValidationReport Validation);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true, UseStringEnumConverter = true,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(PdfValidationReport))]
internal sealed partial class PdfValidationJson : JsonSerializerContext;

public static partial class DocumentOutput
{
    /// <summary>Validates existing PDF bytes locally without opening annotations, links, or attachments.</summary>
    public static Task<PdfValidationReport> ValidatePdfAsync(ImmutableArray<byte> bytes, PdfValidationProfile profile,
        PdfValidationOptions validator, CancellationToken cancellationToken = default) =>
        VeraPdfValidation.ValidateAsync(bytes.AsMemory(), profile, validator, cancellationToken);

    /// <summary>Renders a Word, Excel, or PowerPoint snapshot to PDF/A-2b and publishes it only after veraPDF passes.</summary>
    public static async Task<PdfArchiveExportResult> ExportPdfArchiveAsync(DocumentSnapshot snapshot, string title, string path,
        PdfValidationOptions validator, bool overwrite = false, FixedPageSettings? settings = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(title);
        string destination = Path.GetFullPath(path);
        if (!string.Equals(Path.GetExtension(destination), ".pdf", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("归档文档需要 .pdf 扩展名。", nameof(path));
        if (snapshot.Document is not (TextDocument or WorkbookDocument or PresentationDocument))
            throw new NotSupportedException("可从文字文档、工作簿或演示文稿生成归档。可对现有 PDF 运行合规验证。");
        var verifier = VeraPdfValidation.Prepare(validator, PdfValidationProfile.PdfA2b);
        settings ??= FixedPageSettings.Capture();
        var culture = settings.GetCulture();
        var artifact = await TryRenderNativePdfAsync(snapshot, title, settings.CalculationTime, culture, null,
            settings.FontAssets, null, settings.WorksheetSource, cancellationToken, archival: true).ConfigureAwait(false);
        var validation = artifact is null ? null : await verifier.CheckAsync(artifact.Bytes, cancellationToken).ConfigureAwait(false);
        if (artifact is null || validation is not { IsCompliant: true })
        {
            artifact = await RenderPdfCoreAsync(snapshot, title, settings.CalculationTime, culture, null,
                settings.FontAssets, null, cancellationToken, settings.WorksheetSource, archival: true).ConfigureAwait(false);
            validation = await verifier.CheckAsync(artifact.Bytes, cancellationToken).ConfigureAwait(false);
        }
        if (validation.IsCompliant)
            await AtomicFile.WriteAsync(destination, artifact.Bytes, overwrite, cancellationToken).ConfigureAwait(false);
        return new(validation.IsCompliant ? destination : null, artifact.Revision, artifact.PageCount, validation);
    }
}
