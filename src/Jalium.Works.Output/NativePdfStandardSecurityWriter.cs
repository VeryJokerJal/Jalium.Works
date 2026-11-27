using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Jalium.Works.Output;

internal sealed partial class NativePdfStandardSecurity
{
    internal static NativePdfStandardSecurity CreateAes128(ReadOnlySpan<byte> user, ReadOnlySpan<byte> owner,
        int permissions, ReadOnlySpan<byte> firstFileId, out string dictionary)
    {
        Span<byte> paddedUser = stackalloc byte[32];
        Span<byte> paddedOwner = stackalloc byte[32];
        Span<byte> ownerKey = stackalloc byte[BlockSize];
        Span<byte> ownerEntry = stackalloc byte[32];
        Span<byte> userEntry = stackalloc byte[32];
        Span<byte> fileKey = stackalloc byte[BlockSize];
        try
        {
            PadLegacyPassword(user, paddedUser);
            PadLegacyPassword(owner, paddedOwner);
            MD5.HashData(paddedOwner, ownerKey);
            StrengthenLegacyKey(ownerKey);
            paddedUser.CopyTo(ownerEntry);
            for (int round = 0; round < 20; round++) ApplyLegacyRc4(ownerKey, ownerEntry, round);

            DeriveLegacyFileKey(paddedUser, ownerEntry, permissions, firstFileId, encryptMetadata: true, fileKey);
            WriteLegacyUserVerification(fileKey, firstFileId, userEntry[..BlockSize]);
            RandomNumberGenerator.Fill(userEntry[BlockSize..]);
            string crypt = "/CF << /StdCF << /CFM /AESV2 /Length 16 /AuthEvent /DocOpen >> >> /StmF /StdCF /StrF /StdCF";
            dictionary = FormattableString.Invariant($"<< /Filter /Standard /V 4 /R 4 /Length 128 {crypt} /P {permissions} /O <{Convert.ToHexString(ownerEntry)}> /U <{Convert.ToHexString(userEntry)}> >>");
            return new(fileKey.ToArray(), true, new(false, permissions));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(paddedUser);
            CryptographicOperations.ZeroMemory(paddedOwner);
            CryptographicOperations.ZeroMemory(ownerKey);
            CryptographicOperations.ZeroMemory(fileKey);
        }
    }

    internal static NativePdfStandardSecurity CreateAes256(ReadOnlySpan<byte> user, ReadOnlySpan<byte> owner,
        int permissions, CancellationToken token, out string dictionary)
    {
        byte[]? fileKey = RandomNumberGenerator.GetBytes(32);
        Span<byte> userEntry = stackalloc byte[48];
        Span<byte> ownerEntry = stackalloc byte[48];
        Span<byte> encryptedUserKey = stackalloc byte[32];
        Span<byte> encryptedOwnerKey = stackalloc byte[32];
        Span<byte> flags = stackalloc byte[BlockSize];
        Span<byte> encryptedFlags = stackalloc byte[BlockSize];
        try
        {
            CreateModernCredential(user, [], fileKey, userEntry, encryptedUserKey, token);
            CreateModernCredential(owner, userEntry, fileKey, ownerEntry, encryptedOwnerKey, token);
            BinaryPrimitives.WriteInt32LittleEndian(flags, permissions);
            flags.Slice(4, 4).Fill(0xff);
            "Tadb"u8.CopyTo(flags[8..]);
            RandomNumberGenerator.Fill(flags[12..]);
            using var aes = Aes.Create();
            aes.Key = fileKey;
            aes.EncryptEcb(flags, encryptedFlags, PaddingMode.None);

            string crypt = "/CF << /StdCF << /CFM /AESV3 /Length 32 /AuthEvent /DocOpen >> >> /StmF /StdCF /StrF /StdCF";
            dictionary = FormattableString.Invariant($"<< /Filter /Standard /V 5 /R 6 /Length 256 {crypt} /P {permissions} /O <{Convert.ToHexString(ownerEntry)}> /U <{Convert.ToHexString(userEntry)}> /OE <{Convert.ToHexString(encryptedOwnerKey)}> /UE <{Convert.ToHexString(encryptedUserKey)}> /Perms <{Convert.ToHexString(encryptedFlags)}> >>");
            var security = new NativePdfStandardSecurity(fileKey, true, new(false, permissions));
            fileKey = null;
            return security;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(flags);
            if (fileKey is not null) CryptographicOperations.ZeroMemory(fileKey);
        }
    }

    private static void CreateModernCredential(ReadOnlySpan<byte> password, ReadOnlySpan<byte> ownerContext,
        ReadOnlySpan<byte> fileKey, Span<byte> entry, Span<byte> encryptedKey, CancellationToken token)
    {
        var wrappingKey = new byte[32];
        Span<byte> iv = stackalloc byte[BlockSize];
        iv.Clear();
        try
        {
            RandomNumberGenerator.Fill(entry[32..]);
            HashModernPassword(password, entry.Slice(32, 8), ownerContext, 6, entry[..32], token);
            HashModernPassword(password, entry.Slice(40, 8), ownerContext, 6, wrappingKey, token);
            using var aes = Aes.Create();
            aes.Key = wrappingKey;
            aes.EncryptCbc(fileKey, iv, encryptedKey, PaddingMode.None);
        }
        finally { CryptographicOperations.ZeroMemory(wrappingKey); }
    }

    internal byte[] EncryptPayload(ReadOnlySpan<byte> plaintext, int number, int generation)
    {
        byte[] output = GC.AllocateUninitializedArray<byte>((plaintext.Length / BlockSize + 2) * BlockSize);
        var iv = output.AsSpan(0, BlockSize);
        RandomNumberGenerator.Fill(iv);
        using var aes = CreateObjectCipher(number, generation);
        aes.EncryptCbc(plaintext, iv, output.AsSpan(BlockSize), PaddingMode.PKCS7);
        return output;
    }
}
