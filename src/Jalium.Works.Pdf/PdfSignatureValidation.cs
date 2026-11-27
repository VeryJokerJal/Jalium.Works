using System.Collections.Immutable;
using System.Formats.Asn1;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using Jalium.Works.Output;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using ModelPdf = Jalium.Works.Engine.PdfDocument;
using PdfFile = PdfSharp.Pdf.PdfDocument;
using PdfFileReader = PdfSharp.Pdf.IO.PdfReader;

namespace Jalium.Works.Pdf;

public enum PdfSignatureCoverage { Unproven, EntireFile, EarlierRevision }

public enum PdfSignatureIntegrity { NotChecked, Verified, Invalid, Unsupported }

public enum PdfSignerChainStatus { ValidOffline, Untrusted, Unavailable }

/// <summary>Certificate details reported after verifying the signer over the signed document bytes.</summary>
public sealed record PdfSignatureSigner(string Subject, string Issuer, string CertificateSha256,
    DateTimeOffset ValidFrom, DateTimeOffset ValidUntil, PdfSignerChainStatus ChainStatus,
    ImmutableArray<string> ChainIssues);

/// <summary>Separates file coverage, cryptographic verification, and the current local certificate chain.</summary>
public sealed record PdfSignatureResult(string FieldName, string SubFilter, PdfSignatureCoverage Coverage,
    PdfSignatureIntegrity Integrity, int? SignedRevisionBytes, ImmutableArray<PdfSignatureSigner> Signers, string Code);

/// <summary>Results for the signature fields and certification entry reachable in the active document revision.</summary>
public sealed record PdfSignatureReport(DateTimeOffset CheckedAt, ImmutableArray<PdfSignatureResult> Signatures);

internal static class PdfSignatureValidator
{
    private const int MaximumSignatures = 48;
    private const long MaximumCheckedBytes = 512L * 1024 * 1024;
    private const string CmsSignedData = "1.2.840.113549.1.7.2";
    private const string CmsData = "1.2.840.113549.1.7.1";
    private const string ContentTypeAttribute = "1.2.840.113549.1.9.3";

    internal static Task<PdfSignatureReport> CheckAsync(ModelPdf source, CancellationToken token) => Task.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        if (source.Bytes.IsDefaultOrEmpty || source.Bytes.Length > PdfPageComposer.MaximumBytes)
            throw new InvalidDataException("PDF 签名输入无效或超过文件预算。");
        var bytes = ImmutableCollectionsMarshal.AsArray(source.Bytes)!;
        using var input = new MemoryStream(bytes, writable: false);
        using var file = PdfFileReader.Open(input, PdfDocumentOpenMode.Import);
        if (PdfInputSecurity.IsEncrypted(file))
            throw new NotSupportedException("受保护的 PDF 无法检查签名。");

        var checkedAt = DateTimeOffset.UtcNow;
        var signatures = ReadCandidates(file, token);
        var results = ImmutableArray.CreateBuilder<PdfSignatureResult>(signatures.Count);
        long checkedBytes = 0;
        foreach (var signature in signatures)
        {
            token.ThrowIfCancellationRequested();
            results.Add(Check(signature, bytes, checkedAt, ref checkedBytes, token));
        }
        return new PdfSignatureReport(checkedAt, results.ToImmutable());
    }, token);

    private static PdfSignatureResult Check(Candidate signature, byte[] bytes, DateTimeOffset checkedAt,
        ref long checkedBytes, CancellationToken token)
    {
        string subFilter = signature.Value?.Elements.GetName("/SubFilter") ?? "";
        PdfSignatureCoverage coverage = PdfSignatureCoverage.Unproven;
        int? revisionBytes = null;
        PdfSignatureResult Result(PdfSignatureIntegrity integrity, string code, ImmutableArray<PdfSignatureSigner> signers = default) =>
            new(signature.Name, subFilter, coverage, integrity, revisionBytes, signers.IsDefault ? [] : signers, code);

        if (signature.Reference is not { Position: > 0 and <= int.MaxValue } reference)
            return Result(signature.Value is null ? PdfSignatureIntegrity.Invalid : PdfSignatureIntegrity.Unsupported,
                signature.Value is null ? "SIGNATURE_VALUE_INVALID" : "SIGNATURE_OFFSET_UNAVAILABLE");
        if (!PdfSignedRange.TryRead(bytes, (int)reference.Position, reference.ObjectNumber, reference.GenerationNumber, out var range))
            return Result(PdfSignatureIntegrity.Invalid, "SIGNATURE_BYTE_RANGE_INVALID");
        if (!range.HasRevisionBoundary(bytes))
            return Result(PdfSignatureIntegrity.Invalid, "SIGNATURE_REVISION_INVALID");

        checkedBytes += range.RevisionEnd;
        if (checkedBytes > MaximumCheckedBytes)
            return Result(PdfSignatureIntegrity.NotChecked, "SIGNATURE_CHECK_BUDGET");
        if (range.RevisionEnd < bytes.Length && !MatchesSignedRevision(bytes, range.RevisionEnd, reference, token))
            return Result(PdfSignatureIntegrity.Invalid, "SIGNATURE_REVISION_INVALID");
        coverage = range.RevisionEnd == bytes.Length ? PdfSignatureCoverage.EntireFile : PdfSignatureCoverage.EarlierRevision;
        revisionBytes = range.RevisionEnd;
        string type = signature.Value?.Elements.GetName("/Type") ?? "";
        if (subFilter is not ("/adbe.pkcs7.detached" or "/ETSI.CAdES.detached") ||
            type is not ("" or "/Sig"))
            return Result(PdfSignatureIntegrity.Unsupported, "SIGNATURE_PROFILE_UNSUPPORTED");

        token.ThrowIfCancellationRequested();
        try
        {
            byte[] contents = range.DecodeContents(bytes);
            if (!TryReadDetachedCms(contents, out var encoded))
                return Result(PdfSignatureIntegrity.Unsupported, "SIGNATURE_CMS_NOT_DETACHED");
            var cms = new SignedCms(new ContentInfo(range.GetSignedBytes(bytes)), detached: true);
            cms.Decode(encoded.Span);
            var signers = cms.SignerInfos;
            if (signers.Count is < 1 or > 16)
                return Result(PdfSignatureIntegrity.Invalid, "SIGNATURE_SIGNER_INVALID");
            var certificates = cms.Certificates;
            try
            {
                if (certificates.Count > 64)
                    return Result(PdfSignatureIntegrity.NotChecked, "SIGNATURE_CHECK_BUDGET");
                foreach (SignerInfo signer in signers)
                {
                    token.ThrowIfCancellationRequested();
                    if (!IsSupportedDigest(signer.DigestAlgorithm.Value))
                        return Result(PdfSignatureIntegrity.Unsupported, "SIGNATURE_DIGEST_UNSUPPORTED");
                    if (signer.SignerIdentifier.Type == SubjectIdentifierType.NoSignature || !MatchesContentType(signer))
                        return Result(PdfSignatureIntegrity.Invalid, "SIGNATURE_SIGNER_INVALID");
                    signer.CheckSignature(verifySignatureOnly: true);
                }

                var identities = ImmutableArray.CreateBuilder<PdfSignatureSigner>(signers.Count);
                foreach (SignerInfo signer in signers)
                {
                    token.ThrowIfCancellationRequested();
                    using var certificate = signer.Certificate;
                    if (certificate is null)
                        return Result(PdfSignatureIntegrity.Invalid, "SIGNATURE_SIGNER_CERTIFICATE_MISSING");
                    identities.Add(CheckChain(certificate, certificates, checkedAt));
                }
                return Result(PdfSignatureIntegrity.Verified, "SIGNATURE_CMS_VERIFIED", identities.ToImmutable());
            }
            finally
            {
                foreach (var certificate in certificates) certificate.Dispose();
            }
        }
        catch (Exception error) when (error is AsnContentException or CryptographicException or InvalidOperationException)
        {
            return Result(PdfSignatureIntegrity.Invalid, "SIGNATURE_CMS_INVALID");
        }
        catch (NotSupportedException)
        {
            return Result(PdfSignatureIntegrity.Unsupported, "SIGNATURE_PROVIDER_UNAVAILABLE");
        }
    }

    private static bool MatchesSignedRevision(byte[] data, int end, PdfReference expected, CancellationToken token)
    {
        using var input = new MemoryStream(data, 0, end, writable: false);
        try
        {
            using var signed = PdfFileReader.Open(input, PdfDocumentOpenMode.Import);
            return !PdfInputSecurity.IsEncrypted(signed) && ReadCandidates(signed, token).Any(signature =>
                signature.Reference is { } prior && prior.Position == expected.Position && prior.ObjectID == expected.ObjectID);
        }
        catch (Exception error) when (error is PdfReaderException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    internal static bool HasSignatures(PdfFile file, CancellationToken token) => ReadCandidates(file, token).Count != 0;

    private static List<Candidate> ReadCandidates(PdfFile file, CancellationToken token)
    {
        var catalog = file.Internals.Catalog.Elements;
        var signatures = new List<Candidate>();
        var seenFields = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        var seenSignatures = new HashSet<PdfObjectID>();
        int remaining = 4096;
        if (Direct(DirectDictionary(catalog["/AcroForm"])?.Elements["/Fields"]) is PdfArray fields)
            Walk(fields, "", null, 0);
        if (DirectDictionary(catalog["/Perms"])?.Elements["/DocMDP"] is { } certification)
            Add("DocMDP", certification);
        return signatures;

        void Walk(PdfArray children, string parent, string? fieldType, int depth)
        {
            foreach (PdfItem child in children.Elements)
            {
                token.ThrowIfCancellationRequested();
                if (--remaining < 0 || depth > 32)
                    throw new InvalidDataException("PDF 表单字段超出签名检查预算。");
                if (DirectDictionary(child) is not { } field || !seenFields.Add(field)) continue;
                string explicitType = field.Elements.GetName("/FT");
                string? type = explicitType.Length > 0 ? explicitType : fieldType;
                string title = field.Elements.GetString("/T");
                if (title.Length > 256) title = title[..256];
                string name = title.Length == 0 ? parent : parent.Length == 0 ? title : parent + "." + title;
                if (name.Length > 256) name = name[..256];
                if (type == "/Sig" && field.Elements["/V"] is { } value && Direct(value) is not PdfNull)
                    Add(name.Length == 0 ? "Signature" : name, value);
                if (Direct(field.Elements["/Kids"]) is PdfArray descendants)
                    Walk(descendants, name, type, depth + 1);
            }
        }

        void Add(string name, PdfItem item)
        {
            var reference = item as PdfReference;
            if (reference is not null && !seenSignatures.Add(reference.ObjectID)) return;
            if (signatures.Count >= MaximumSignatures)
                throw new InvalidDataException("PDF 签名数量超出检查预算。");
            signatures.Add(new Candidate(name, DirectDictionary(item), reference));
        }
    }

    private static bool TryReadDetachedCms(byte[] contents, out ReadOnlyMemory<byte> encoded)
    {
        var padded = new AsnReader(contents, AsnEncodingRules.BER);
        encoded = padded.ReadEncodedValue();
        if (contents.AsSpan(encoded.Length).IndexOfAnyExcept((byte)0) >= 0)
            throw new AsnContentException("Signature Contents has nonzero padding.");
        var envelope = new AsnReader(encoded, AsnEncodingRules.BER).ReadSequence();
        if (envelope.ReadObjectIdentifier() != CmsSignedData) return false;
        var wrapper = envelope.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0));
        var signed = wrapper.ReadSequence();
        wrapper.ThrowIfNotEmpty();
        envelope.ThrowIfNotEmpty();
        _ = signed.ReadInteger();
        _ = signed.ReadSetOf();
        var encapsulated = signed.ReadSequence();
        return encapsulated.ReadObjectIdentifier() == CmsData && !encapsulated.HasData;
    }

    private static bool MatchesContentType(SignerInfo signer)
    {
        if (signer.SignedAttributes.Count == 0) return true;
        bool present = false;
        foreach (CryptographicAttributeObject attribute in signer.SignedAttributes)
        {
            if (attribute.Oid.Value != ContentTypeAttribute) continue;
            if (present || attribute.Values.Count != 1) return false;
            var reader = new AsnReader(attribute.Values[0].RawData, AsnEncodingRules.DER);
            if (reader.ReadObjectIdentifier() != CmsData || reader.HasData) return false;
            present = true;
        }
        return present;
    }

    private static bool IsSupportedDigest(string? oid) =>
        oid is "2.16.840.1.101.3.4.2.1" or "2.16.840.1.101.3.4.2.2" or "2.16.840.1.101.3.4.2.3";

    private static PdfSignatureSigner CheckChain(X509Certificate2 certificate, X509Certificate2Collection included,
        DateTimeOffset checkedAt)
    {
        PdfSignerChainStatus status;
        ImmutableArray<string> issues;
        try
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.DisableCertificateDownloads = true;
            chain.ChainPolicy.VerificationTime = checkedAt.UtcDateTime;
            chain.ChainPolicy.ExtraStore.AddRange(included);
            bool supportedUsage = certificate.Extensions.OfType<X509KeyUsageExtension>().All(extension =>
                (extension.KeyUsages & (X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation)) != 0);
            bool valid = chain.Build(certificate);
            var messages = chain.ChainStatus.Select(item => item.Status.ToString()).ToImmutableArray();
            issues = supportedUsage ? messages : messages.Add("InvalidSigningKeyUsage");
            status = valid && supportedUsage ? PdfSignerChainStatus.ValidOffline : PdfSignerChainStatus.Untrusted;
        }
        catch (Exception error) when (error is CryptographicException or PlatformNotSupportedException)
        {
            status = PdfSignerChainStatus.Unavailable;
            issues = ["CertificateChainUnavailable"];
        }

        return new PdfSignatureSigner(certificate.Subject, certificate.Issuer, certificate.GetCertHashString(HashAlgorithmName.SHA256),
            certificate.NotBefore, certificate.NotAfter, status, issues);
    }

    private static PdfItem? Direct(PdfItem? item) => item is PdfReference reference ? reference.Value : item;
    private static PdfDictionary? DirectDictionary(PdfItem? item) => Direct(item) as PdfDictionary;

    private sealed record Candidate(string Name, PdfDictionary? Value, PdfReference? Reference);
}
