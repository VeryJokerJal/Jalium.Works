using System.Security.Cryptography;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Pdf;
using Jalium.Works.Word;

internal static class PdfArchiveExample
{
    internal static async Task<int> VerifyAsync(string directory, CancellationToken cancellationToken)
    {
        var validator = PdfValidationOptions.FromEnvironment() ?? throw new InvalidOperationException("Set JALIUM_WORKS_VERAPDF_JAR.");
        string output = Path.GetFullPath(directory);
        Directory.CreateDirectory(output);
        var paragraph = TextParagraph.Create("Archive proof · 归档文字保留");
        await using var word = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], new PageSetup()));
        string path = Path.Combine(output, "Archive.pdf");
        var archive = await PdfSdk.ExportArchiveAsync(word, "Archive proof", path, validator, cancellationToken: cancellationToken);
        if (archive.Path != path || archive.PageCount != 1 || !archive.Validation.IsCompliant)
            throw new InvalidDataException("The generated archive did not pass PDF/A-2b verification.");
        string hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path, cancellationToken))).ToLowerInvariant();
        await using var reopened = await PdfSdk.OpenAsync(path, cancellationToken);
        var checkedAgain = await PdfSdk.ValidateConformanceAsync(reopened, PdfValidationProfile.PdfA2b, validator,
            cancellationToken: cancellationToken);
        var hits = await PdfSdk.SearchTextAsync(reopened, "归档文字保留", cancellationToken: cancellationToken);
        if (!checkedAgain.IsCompliant || checkedAgain.Sha256 != archive.Validation.Sha256 || checkedAgain.Sha256 != hash ||
            hits.Hits is not [{ Count: 1 }])
            throw new InvalidDataException("The archived PDF lost searchable text or no longer matches its verification report.");
        await checkedAgain.SaveAsync(Path.Combine(output, "Archive.validation.json"), cancellationToken: cancellationToken);

        var regular = await DocumentOutput.RenderPdfAsync(word.GetSnapshot(), "Plain PDF", cancellationToken);
        await using var ordinary = PdfSdk.FromDocument(new PdfDocument(Guid.NewGuid(), [.. regular.Bytes]));
        var rejection = await PdfSdk.ValidateConformanceAsync(ordinary, PdfValidationProfile.PdfA2b, validator,
            cancellationToken: cancellationToken);
        if (rejection.IsCompliant || rejection.Failures.IsEmpty)
            throw new InvalidDataException("The validator accepted a PDF without archival metadata and output intent.");
        await rejection.SaveAsync(Path.Combine(output, "Ordinary.validation.json"), cancellationToken: cancellationToken);
        Console.WriteLine("PDF_ARCHIVE_OK");
        return 0;
    }
}
