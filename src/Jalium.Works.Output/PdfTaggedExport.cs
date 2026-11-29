using System.Globalization;
using System.Xml;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

/// <summary>The validator's report is produced for the exact bytes offered for publication.</summary>
public sealed record PdfTaggedExportResult(string? Path, long Revision, int PageCount, PdfValidationReport Validation);

public static partial class DocumentOutput
{
    /// <summary>Renders a Word snapshot with a semantic structure tree and verifies the PDF/UA-1 profile locally.</summary>
    public static async Task<PdfTaggedExportResult> ExportTaggedPdfAsync(DocumentSnapshot snapshot, string title, string path,
        string language, PdfValidationOptions validator, bool overwrite = false, FixedPageSettings? settings = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(language);
        XmlConvert.VerifyXmlChars(title);
        string destination = Path.GetFullPath(path);
        if (!string.Equals(Path.GetExtension(destination), ".pdf", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("带标签文档需要 .pdf 扩展名。", nameof(path));
        if (snapshot.Document is not TextDocument document)
            throw new NotSupportedException("当前带标签 PDF 导出适用于 Word 文档。");
        if (language.Length is < 2 or > 64 || language.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-') ||
            CultureInfo.GetCultureInfo(language).Name is not { Length: >= 2 } canonicalLanguage)
            throw new ArgumentException("请输入文档语言标记，例如 zh-CN 或 en-US。", nameof(language));
        cancellationToken.ThrowIfCancellationRequested();
        var tags = PdfWordTagPlan.Create(document, cancellationToken);
        var verifier = VeraPdfValidation.Prepare(validator, PdfValidationProfile.PdfUa1);
        var artifact = await RenderTaggedWordAsync(snapshot, tags, title, canonicalLanguage,
            settings ?? FixedPageSettings.Capture(), cancellationToken).ConfigureAwait(false);
        var validation = await verifier.CheckAsync(artifact.Bytes, cancellationToken).ConfigureAwait(false);
        if (validation.IsCompliant)
            await AtomicFile.WriteAsync(destination, artifact.Bytes, overwrite, cancellationToken).ConfigureAwait(false);
        return new(validation.IsCompliant ? destination : null, artifact.Revision, artifact.PageCount, validation);
    }

    internal static async Task<PdfArtifact> RenderTaggedWordAsync(DocumentSnapshot snapshot, PdfWordTagPlan tags, string title,
        string language, FixedPageSettings settings, CancellationToken token = default)
    {
        var artifact = await RenderPdfCoreAsync(snapshot, title, settings.CalculationTime, settings.GetCulture(), null,
            settings.FontAssets, null, token, settings.WorksheetSource, wordTags: tags).ConfigureAwait(false);
        var bytes = await Task.Run(() => PdfWordTagWriter.Write(artifact.Bytes, tags, title.Trim(), language, token),
            token).ConfigureAwait(false);
        return artifact with { Bytes = bytes };
    }
}
