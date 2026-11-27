using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Pdf;

internal static class PdfProtectionExample
{
    internal static async Task VerifyAsync(string? output, CancellationToken token)
    {
        const string content = "Protected delivery room";
        var document = new TextDocument(Guid.NewGuid(), [TextParagraph.Create(content)], new PageSetup());
        var artifact = await DocumentOutput.RenderPdfAsync(new(0, document), "Synthetic security demo", token: token);
        await using var plaintext = PdfSdk.FromDocument(new PdfDocument(Guid.NewGuid(), ImmutableArray.Create(artifact.Bytes)));
        foreach (var algorithm in Enum.GetValues<PdfEncryptionAlgorithm>())
        {
            var encrypted = await PdfSdk.ProtectCopyAsync(plaintext, "sample-view".AsMemory(), "sample-owner".AsMemory(),
                new(algorithm), cancellationToken: token);
            try
            {
                _ = await DocumentOutput.FindPdfAsync(encrypted.Bytes, content, token);
                throw new InvalidDataException("Protected search returned content without authorization.");
            }
            catch (PdfAccessException error) when (error.Error == PdfAccessError.PasswordRequired) { }

            await using var protectedSession = PdfSdk.FromDocument(encrypted);
            try
            {
                using var invalid = await PdfSdk.AuthorizeAsync(protectedSession, "incorrect".AsMemory(), cancellationToken: token);
                throw new InvalidDataException("The wrong PDF password was accepted.");
            }
            catch (PdfAccessException error) when (error.Error == PdfAccessError.InvalidPassword) { }
            using var reader = await PdfSdk.AuthorizeAsync(protectedSession, "sample-view".AsMemory(), cancellationToken: token);
            using var owner = await PdfSdk.AuthorizeAsync(protectedSession, "sample-owner".AsMemory(), cancellationToken: token);
            if (reader.Info.Role != PdfAccessRole.User || reader.Info.MayExtract || reader.Info.MayPrint ||
                owner.Info.Role != PdfAccessRole.Owner || !(await owner.ReadPageTextAsync(1, token)).Contains(content, StringComparison.Ordinal))
                throw new InvalidDataException("The protected PDF did not apply the proper user and owner permissions.");

            if (output is not null && algorithm == PdfEncryptionAlgorithm.Aes128)
            {
                await using var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write);
                await protectedSession.SaveCopyAsync(stream, DocumentFormat.Pdf, cancellationToken: token);
            }
        }
        Console.WriteLine("Protected and reopened AES-128 and AES-256 PDFs with role-aware access.");
    }
}
