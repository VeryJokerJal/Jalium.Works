using Jalium.Works.Pdf;

internal static class PdfSignatureExample
{
    internal static async Task<int> RunAsync(string path, CancellationToken token)
    {
        await using var session = await PdfSdk.OpenAsync(path, token);
        var report = await PdfSdk.ValidateSignaturesAsync(session, cancellationToken: token);
        if (report.Signatures.IsEmpty) Console.WriteLine("PDF_SIGNATURE NONE");
        foreach (var signature in report.Signatures)
        {
            string chain;
            if (signature.Signers.IsEmpty) chain = "None";
            else if (signature.Signers.Any(signer => signer.ChainStatus == PdfSignerChainStatus.Untrusted)) chain = "Untrusted";
            else if (signature.Signers.Any(signer => signer.ChainStatus == PdfSignerChainStatus.Unavailable)) chain = "Unavailable";
            else chain = "ValidOffline";
            Console.WriteLine($"PDF_SIGNATURE COVERAGE={signature.Coverage} INTEGRITY={signature.Integrity} CHAIN={chain} CODE={signature.Code}");
        }
        return 0;
    }
}
