using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Jalium.Works.Mail;

internal static class MailSmimeCertificates
{
    private const string EmailProtection = "1.3.6.1.5.5.7.3.4";

    internal static bool Matches(X509Certificate2 certificate, string? address)
    {
        if (string.IsNullOrWhiteSpace(address) || address.Any(char.IsControl)) return false;
        // Read all rfc822Name values, including alternate mail aliases. Prefer SAN to the legacy subject field.
        if (certificate.Extensions["2.5.29.17"] is { } extension)
        {
            var raw = new AsnReader(extension.RawData, AsnEncodingRules.DER);
            var names = raw.ReadSequence();
            raw.ThrowIfNotEmpty();
            var tag = new Asn1Tag(TagClass.ContextSpecific, 1);
            bool any = false, matched = false;
            while (names.HasData)
            {
                if (names.PeekTag().HasSameClassAndValue(tag))
                {
                    var name = names.ReadCharacterString(UniversalTagNumber.IA5String, tag);
                    any = true;
                    matched |= string.Equals(address, name, StringComparison.OrdinalIgnoreCase);
                }
                else names.ReadEncodedValue();
            }
            if (any) return matched;
        }
        var subject = certificate.GetNameInfo(X509NameType.EmailName, forIssuer: false);
        return string.Equals(address, subject, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool Permitted(X509Certificate2 certificate, bool signing, bool historical = false)
    {
        DateTime now = DateTime.UtcNow;
        if (!historical && (certificate.NotBefore.ToUniversalTime() > now || certificate.NotAfter.ToUniversalTime() < now))
            return false;
        if (certificate.Extensions.OfType<X509BasicConstraintsExtension>().Any(e => e.CertificateAuthority)) return false;
        foreach (var eku in certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>())
            if (!eku.EnhancedKeyUsages.Cast<Oid>().Any(oid => oid.Value == EmailProtection)) return false;
        var flags = signing ? X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation : X509KeyUsageFlags.KeyEncipherment;
        if (certificate.Extensions.OfType<X509KeyUsageExtension>().Any(usage => (usage.KeyUsages & flags) == 0)) return false;
        using var rsa = certificate.GetRSAPublicKey();
        if (rsa is not null) return rsa.KeySize >= 2048;
        if (!signing) return false;
        using var ec = certificate.GetECDsaPublicKey();
        return ec is { KeySize: >= 256 };
    }

    internal static bool Trusted(X509Certificate2 certificate, X509ChainPolicy? policy,
        X509Certificate2Collection? intermediates = null)
    {
        using var chain = new X509Chain();
        var local = policy?.Clone() ?? new X509ChainPolicy
        {
            RevocationMode = X509RevocationMode.Offline,
            RevocationFlag = X509RevocationFlag.ExcludeRoot
        };
        local.DisableCertificateDownloads = true;
        local.VerificationFlags = X509VerificationFlags.NoFlag;
        local.VerificationTime = DateTime.UtcNow;
        if (local.RevocationMode == X509RevocationMode.Online) local.RevocationMode = X509RevocationMode.Offline;
        if (!local.ApplicationPolicy.Cast<Oid>().Any(oid => oid.Value == EmailProtection))
            local.ApplicationPolicy.Add(new Oid(EmailProtection));
        if (intermediates is not null) local.ExtraStore.AddRange(intermediates);
        chain.ChainPolicy = local;
        return chain.Build(certificate);
    }
}
