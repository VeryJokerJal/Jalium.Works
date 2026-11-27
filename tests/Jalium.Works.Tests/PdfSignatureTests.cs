using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Pdf;

namespace Jalium.Works.Tests;

public sealed class PdfSignatureTests
{
    [Fact]
    public async Task ValidSignatureReportsEntireFileAndSeparateCertificateTrust()
    {
        var fixture = CreatePdf();
        var signature = Assert.Single((await Validate(fixture.Bytes)).Signatures);
        Assert.Equal("LocalApproval", signature.FieldName);
        Assert.Equal(PdfSignatureCoverage.EntireFile, signature.Coverage);
        Assert.Equal(PdfSignatureIntegrity.Verified, signature.Integrity);
        Assert.Equal(fixture.Bytes.Length, signature.SignedRevisionBytes);
        var signer = Assert.Single(signature.Signers);
        Assert.Equal(fixture.CertificateSha256, signer.CertificateSha256);
        Assert.Contains("Jalium synthetic test signer", signer.Subject);
        Assert.Equal(PdfSignerChainStatus.Untrusted, signer.ChainStatus);
        await using var session = PdfSdk.FromDocument(new PdfDocument(Guid.NewGuid(), [.. fixture.Bytes]));
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            PdfSdk.ProtectCopyAsync(session, "test-viewer".AsMemory(), "test-owner".AsMemory()));
    }

    [Fact]
    public async Task TamperingWithCoveredBytesInvalidatesTheDetachedSignature()
    {
        var fixture = CreatePdf();
        int title = fixture.Bytes.AsSpan().IndexOf("LocalApproval"u8);
        Assert.True(title > 0);
        fixture.Bytes[title] = (byte)'M';

        var signature = Assert.Single((await Validate(fixture.Bytes)).Signatures);
        Assert.Equal(PdfSignatureCoverage.EntireFile, signature.Coverage);
        Assert.Equal(PdfSignatureIntegrity.Invalid, signature.Integrity);
        Assert.Empty(signature.Signers);
    }

    [Fact]
    public async Task IncrementalUpdatePreservesEarlierDigestWithoutCoveringTheCurrentFile()
    {
        var fixture = CreatePdf();
        using var output = new MemoryStream();
        output.Write(fixture.Bytes);
        long info = output.Position;
        Write(output, "6 0 obj\n<< /Title (Later title) >>\nendobj\n");
        long xref = output.Position;
        Write(output, $"xref\n6 1\n{info:D10} 00000 n \ntrailer\n<< /Size 7 /Info 6 0 R /Root 1 0 R /Prev {fixture.Xref} >>\nstartxref\n{xref}\n%%EOF\n");

        var signature = Assert.Single((await Validate(output.ToArray())).Signatures);
        Assert.Equal(PdfSignatureCoverage.EarlierRevision, signature.Coverage);
        Assert.Equal(PdfSignatureIntegrity.Verified, signature.Integrity);
        Assert.Equal(fixture.Bytes.Length, signature.SignedRevisionBytes);
    }

    [Fact]
    public async Task ExtraExcludedBytePreventsCoverageEvenWithAValidCmsForThatRange()
    {
        var fixture = CreatePdf(includeUnrelatedByteInGap: true);
        var signature = Assert.Single((await Validate(fixture.Bytes)).Signatures);
        Assert.Equal(PdfSignatureCoverage.Unproven, signature.Coverage);
        Assert.Equal(PdfSignatureIntegrity.Invalid, signature.Integrity);
        Assert.Equal("SIGNATURE_BYTE_RANGE_INVALID", signature.Code);
    }

    [Fact]
    public async Task AttachedCmsAndUnsupportedProfilesCannotClaimVerification()
    {
        var attached = Assert.Single((await Validate(CreatePdf(detached: false).Bytes)).Signatures);
        Assert.Equal(PdfSignatureIntegrity.Unsupported, attached.Integrity);
        Assert.Equal("SIGNATURE_CMS_NOT_DETACHED", attached.Code);
        var unsupported = Assert.Single((await Validate(CreatePdf(subFilter: "/adbe.pkcs7.sha1").Bytes)).Signatures);
        Assert.Equal(PdfSignatureIntegrity.Unsupported, unsupported.Integrity);
        Assert.Empty(unsupported.Signers);
    }

    [Fact]
    public async Task AVisibleStampDoesNotCreateACryptographicSignature()
    {
        var report = await Validate(CreatePdf(stampOnly: true).Bytes);
        Assert.Empty(report.Signatures);
    }

    private static async Task<PdfSignatureReport> Validate(byte[] bytes)
    {
        await using var session = PdfSdk.FromDocument(new PdfDocument(Guid.NewGuid(), ImmutableArray.CreateRange(bytes)));
        return await PdfSdk.ValidateSignaturesAsync(session);
    }

    private static (byte[] Bytes, long Xref, string CertificateSha256) CreatePdf(bool detached = true,
        bool includeUnrelatedByteInGap = false, bool stampOnly = false, string subFilter = "/adbe.pkcs7.detached")
    {
        const int placeholderLength = 8192;
        const string range = "[0000000000 0000000000 0000000000 0000000000]";
        string[] objects =
        [
            stampOnly ? "<< /Type /Catalog /Pages 2 0 R >>" : "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [4 0 R] /SigFlags 3 >> >>",
            "<< /Type /Pages /Count 1 /Kids [3 0 R] >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 500 600] /Resources << >> /Annots [4 0 R] >>",
            stampOnly ? "<< /Type /Annot /Subtype /Stamp /Name /Approved /Rect [0 0 20 20] >>"
                : "<< /Type /Annot /Subtype /Widget /FT /Sig /T (LocalApproval) /V 5 0 R /Rect [0 0 20 20] >>",
            stampOnly ? "<< >>" : $"<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter {subFilter} /ByteRange {range} /Contents <{new string('0', placeholderLength)}> >>"
        ];
        using var pdf = new MemoryStream();
        Write(pdf, "%PDF-1.7\n");
        var addresses = new long[objects.Length];
        for (int index = 0; index < objects.Length; index++)
        {
            addresses[index] = pdf.Position;
            Write(pdf, $"{index + 1} 0 obj\n{objects[index]}\nendobj\n");
        }
        long xref = pdf.Position;
        Write(pdf, $"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (long address in addresses)
            Write(pdf, $"{address:D10} 00000 n \n");
        Write(pdf, $"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        byte[] file = pdf.ToArray();
        if (stampOnly) return (file, xref, "");

        int indexOfRange = file.AsSpan().IndexOf(Encoding.ASCII.GetBytes(range));
        int firstAngle = file.AsSpan().IndexOf("/Contents <"u8) + "/Contents "u8.Length;
        int end = firstAngle + placeholderLength + 2;
        int start = firstAngle - (includeUnrelatedByteInGap ? 1 : 0);
        Encoding.ASCII.GetBytes($"[0000000000 {start:D10} {end:D10} {file.Length - end:D10}]").CopyTo(file, indexOfRange);
        var signed = new byte[start + file.Length - end];
        file.AsSpan(0, start).CopyTo(signed);
        file.AsSpan(end).CopyTo(signed.AsSpan(start));
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Jalium synthetic test signer", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var cms = new SignedCms(new ContentInfo(signed), detached);
        cms.ComputeSignature(new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, certificate)
        {
            DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1"),
            IncludeOption = X509IncludeOption.EndCertOnly
        });
        var signedHex = Encoding.ASCII.GetBytes(Convert.ToHexString(cms.Encode()));
        Assert.True(signedHex.Length <= placeholderLength);
        signedHex.CopyTo(file, firstAngle + 1);
        return (file, xref, certificate.GetCertHashString(HashAlgorithmName.SHA256));
    }

    private static void Write(Stream stream, string content) => stream.Write(Encoding.ASCII.GetBytes(content));
}
