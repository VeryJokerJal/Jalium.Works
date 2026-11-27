using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Jalium.Works.Output;

internal sealed partial class NativePdfStandardSecurity(byte[] key, bool encryptMetadata, NativePdfPermissions permissions,
    bool useRc4 = false) : IDisposable
{
    private const int BlockSize = 16;
    internal const int ModernPasswordLimit = 127;
    private static ReadOnlySpan<byte> PasswordPadding =>
        [0x28, 0xbf, 0x4e, 0x5e, 0x4e, 0x75, 0x8a, 0x41, 0x64, 0x00, 0x4e, 0x56, 0xff, 0xfa, 0x01, 0x08,
         0x2e, 0x2e, 0x00, 0xb6, 0xd0, 0x68, 0x3e, 0x80, 0x2f, 0x0c, 0xa9, 0xfe, 0x64, 0x53, 0x69, 0x7a];

    internal bool EncryptMetadata => encryptMetadata;
    internal NativePdfPermissions Permissions => permissions;

    internal static NativePdfStandardSecurity OpenLegacy(int revision, int keyLength, ReadOnlySpan<byte> password, ReadOnlySpan<byte> owner,
        ReadOnlySpan<byte> user, int permissions, ReadOnlySpan<byte> firstFileId, bool encryptMetadata, bool checkOwner)
    {
        Span<byte> padded = stackalloc byte[32];
        Span<byte> digest = stackalloc byte[BlockSize];
        var fileKey = digest[..keyLength];
        try
        {
            PadLegacyPassword(password, padded);
            if (checkOwner)
            {
                bool isOwner = CheckLegacyOwner(padded, owner, user, permissions, firstFileId, encryptMetadata,
                    revision, keyLength, digest, ownerDigestLength: BlockSize);
                // Some older producers rehash only the declared key-length prefix of the owner digest.
                if (!isOwner && revision >= 3 && keyLength < BlockSize)
                    isOwner = CheckLegacyOwner(padded, owner, user, permissions, firstFileId, encryptMetadata,
                        revision, keyLength, digest, ownerDigestLength: keyLength);
                if (isOwner)
                    return new(fileKey.ToArray(), encryptMetadata, new(true, permissions, revision == 2), useRc4: revision < 4);
            }
            if (!CheckLegacyUser(padded, owner, user, permissions, firstFileId, encryptMetadata, revision, keyLength, digest))
                throw NativePdfStructure.Invalid();
            return new(fileKey.ToArray(), encryptMetadata, new(false, permissions, revision == 2), useRc4: revision < 4);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(padded);
            CryptographicOperations.ZeroMemory(digest);
        }
    }

    private static bool CheckLegacyOwner(ReadOnlySpan<byte> paddedPassword, ReadOnlySpan<byte> owner, ReadOnlySpan<byte> user,
        int permissions, ReadOnlySpan<byte> firstFileId, bool encryptMetadata, int revision, int keyLength,
        Span<byte> fileKeyDigest, int ownerDigestLength)
    {
        Span<byte> ownerKey = stackalloc byte[BlockSize];
        Span<byte> recoveredUser = stackalloc byte[32];
        try
        {
            MD5.HashData(paddedPassword, ownerKey);
            if (revision >= 3) StrengthenLegacyKey(ownerKey, ownerDigestLength);
            owner.CopyTo(recoveredUser);
            for (int round = revision == 2 ? 0 : 19; round >= 0; round--)
                ApplyLegacyRc4(ownerKey[..keyLength], recoveredUser, round);
            return CheckLegacyUser(recoveredUser, owner, user, permissions, firstFileId, encryptMetadata, revision, keyLength, fileKeyDigest);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ownerKey);
            CryptographicOperations.ZeroMemory(recoveredUser);
        }
    }

    private static bool CheckLegacyUser(ReadOnlySpan<byte> password, ReadOnlySpan<byte> owner, ReadOnlySpan<byte> user,
        int permissions, ReadOnlySpan<byte> firstFileId, bool encryptMetadata, int revision, int keyLength, Span<byte> digest)
    {
        DeriveLegacyFileKey(password, owner, permissions, firstFileId, encryptMetadata, digest, revision, keyLength);
        var fileKey = digest[..keyLength];
        Span<byte> userCheck = stackalloc byte[revision == 2 ? 32 : BlockSize];
        try
        {
            if (revision == 2)
            {
                PasswordPadding.CopyTo(userCheck);
                ApplyLegacyRc4(fileKey, userCheck, 0);
            }
            else WriteLegacyUserVerification(fileKey, firstFileId, userCheck);
            return CryptographicOperations.FixedTimeEquals(userCheck, user[..userCheck.Length]);
        }
        finally { CryptographicOperations.ZeroMemory(userCheck); }
    }

    private static void PadLegacyPassword(ReadOnlySpan<byte> password, Span<byte> padded)
    {
        password = password[..Math.Min(password.Length, padded.Length)];
        password.CopyTo(padded);
        PasswordPadding[..(padded.Length - password.Length)].CopyTo(padded[password.Length..]);
    }

    private static void DeriveLegacyFileKey(ReadOnlySpan<byte> password, ReadOnlySpan<byte> owner, int permissions,
        ReadOnlySpan<byte> firstFileId, bool encryptMetadata, Span<byte> fileKey, int revision = 4, int keyLength = BlockSize)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        hash.AppendData(password);
        hash.AppendData(owner);
        Span<byte> flags = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(flags, permissions);
        hash.AppendData(flags);
        hash.AppendData(firstFileId);
        if (!encryptMetadata)
        {
            flags.Fill(0xff);
            hash.AppendData(flags);
        }

        hash.GetHashAndReset(fileKey);
        if (revision >= 3) StrengthenLegacyKey(fileKey, keyLength);
    }

    private static void WriteLegacyUserVerification(ReadOnlySpan<byte> fileKey, ReadOnlySpan<byte> firstFileId, Span<byte> check)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        hash.AppendData(PasswordPadding);
        hash.AppendData(firstFileId);
        hash.GetHashAndReset(check);
        for (int round = 0; round < 20; round++) ApplyLegacyRc4(fileKey, check, round);
    }

    private static void StrengthenLegacyKey(Span<byte> key, int digestInputLength = BlockSize)
    {
        Span<byte> digest = stackalloc byte[BlockSize];
        try
        {
            for (int round = 0; round < 50; round++)
            {
                MD5.HashData(key[..digestInputLength], digest);
                digest.CopyTo(key);
            }
        }
        finally { CryptographicOperations.ZeroMemory(digest); }
    }

    internal static NativePdfStandardSecurity OpenAes256(int revision, ReadOnlySpan<byte> password,
        ReadOnlySpan<byte> owner, ReadOnlySpan<byte> user, ReadOnlySpan<byte> ownerKey, ReadOnlySpan<byte> userKey,
        ReadOnlySpan<byte> encryptedPermissions, int permissions, bool encryptMetadata, bool checkOwner, CancellationToken token)
    {
        byte[] hash = new byte[32];
        Span<byte> iv = stackalloc byte[BlockSize];
        Span<byte> decodedPermissions = stackalloc byte[BlockSize];
        iv.Clear();
        byte[]? fileKey = null;
        try
        {
            bool ownerCredential = false;
            if (checkOwner)
            {
                HashModernPassword(password, owner.Slice(32, 8), user, revision, hash, token);
                ownerCredential = CryptographicOperations.FixedTimeEquals(hash, owner[..32]);
            }
            if (ownerCredential)
                HashModernPassword(password, owner.Slice(40, 8), user, revision, hash, token);
            else
            {
                HashModernPassword(password, user.Slice(32, 8), [], revision, hash, token);
                if (!CryptographicOperations.FixedTimeEquals(hash, user[..32])) throw NativePdfStructure.Invalid();
                HashModernPassword(password, user.Slice(40, 8), [], revision, hash, token);
            }

            using var aes = Aes.Create();
            aes.Key = hash;
            fileKey = aes.DecryptCbc(ownerCredential ? ownerKey : userKey, iv, PaddingMode.None);
            aes.Key = fileKey;
            aes.DecryptEcb(encryptedPermissions, decodedPermissions, PaddingMode.None);
            if (BinaryPrimitives.ReadInt32LittleEndian(decodedPermissions) != permissions ||
                BinaryPrimitives.ReadUInt32LittleEndian(decodedPermissions[4..]) != uint.MaxValue ||
                decodedPermissions[8] != (encryptMetadata ? 'T' : 'F') || !decodedPermissions.Slice(9, 3).SequenceEqual("adb"u8))
                throw NativePdfStructure.Invalid();

            var security = new NativePdfStandardSecurity(fileKey, encryptMetadata, new(ownerCredential, permissions));
            fileKey = null;
            return security;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(hash);
            CryptographicOperations.ZeroMemory(decodedPermissions);
            if (fileKey is not null) CryptographicOperations.ZeroMemory(fileKey);
        }
    }

    private static void HashModernPassword(ReadOnlySpan<byte> password, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> ownerContext,
        int revision, Span<byte> result, CancellationToken token)
    {
        // ISO 32000-2 Algorithm 2.B. The 48-byte user entry contributes only to owner authentication.
        const int maximumUnit = ModernPasswordLimit + 64 + 48;
        Span<byte> unit = stackalloc byte[maximumUnit];
        Span<byte> digest = stackalloc byte[64];
        Span<byte> repeated = stackalloc byte[64 * maximumUnit];
        Span<byte> ciphertext = stackalloc byte[64 * maximumUnit];
        var aesKey = new byte[BlockSize];
        try
        {
            password.CopyTo(unit);
            salt.CopyTo(unit[password.Length..]);
            ownerContext.CopyTo(unit[(password.Length + salt.Length)..]);
            int length = SHA256.HashData(unit[..(password.Length + salt.Length + ownerContext.Length)], digest);
            if (revision == 5)
            {
                digest[..32].CopyTo(result);
                return;
            }

            using var aes = Aes.Create();
            int round = 0, last;
            do
            {
                token.ThrowIfCancellationRequested();
                digest[..length].CopyTo(unit[password.Length..]);
                ownerContext.CopyTo(unit[(password.Length + length)..]);
                int unitLength = password.Length + length + ownerContext.Length;
                var block = repeated[..(64 * unitLength)];
                for (int offset = 0; offset < block.Length; offset += unitLength)
                    unit[..unitLength].CopyTo(block[offset..]);
                digest[..BlockSize].CopyTo(aesKey);
                aes.Key = aesKey;
                var encrypted = ciphertext[..block.Length];
                aes.EncryptCbc(block, digest.Slice(BlockSize, BlockSize), encrypted, PaddingMode.None);
                int choice = 0;
                foreach (byte value in encrypted[..BlockSize]) choice += value;
                last = encrypted[^1];
                length = (choice % 3) switch
                {
                    0 => SHA256.HashData(encrypted, digest),
                    1 => SHA384.HashData(encrypted, digest),
                    _ => SHA512.HashData(encrypted, digest)
                };
                round++;
            } while (round < 64 || last > round - 32);
            digest[..32].CopyTo(result);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aesKey);
            CryptographicOperations.ZeroMemory(unit);
            CryptographicOperations.ZeroMemory(digest);
            CryptographicOperations.ZeroMemory(repeated);
            CryptographicOperations.ZeroMemory(ciphertext);
        }
    }

    private static void ApplyLegacyRc4(ReadOnlySpan<byte> key, Span<byte> value, int round)
    {
        Span<byte> state = stackalloc byte[256];
        for (int i = 0; i < state.Length; i++) state[i] = (byte)i;
        int j = 0;
        for (int i = 0; i < state.Length; i++)
        {
            j = (j + state[i] + (key[i % key.Length] ^ round)) & 255;
            (state[i], state[j]) = (state[j], state[i]);
        }
        int index = 0;
        j = 0;
        foreach (ref byte next in value)
        {
            index = (index + 1) & 255;
            j = (j + state[index]) & 255;
            (state[index], state[j]) = (state[j], state[index]);
            next ^= state[(state[index] + state[j]) & 255];
        }
        CryptographicOperations.ZeroMemory(state);
    }

    internal byte[] DecryptPayload(ReadOnlySpan<byte> ciphertext, int number, int generation)
    {
        if (useRc4) return DecryptLegacyPayload(ciphertext, number, generation);
        CheckLength(ciphertext);
        using var aes = CreateObjectCipher(number, generation);
        return aes.DecryptCbc(ciphertext[BlockSize..], ciphertext[..BlockSize], PaddingMode.PKCS7);
    }

    internal void ValidatePadding(ReadOnlySpan<byte> ciphertext, int number, int generation)
    {
        if (useRc4) return;
        CheckLength(ciphertext);
        using var aes = CreateObjectCipher(number, generation);
        Span<byte> last = stackalloc byte[BlockSize];
        try
        {
            aes.DecryptCbc(ciphertext[^BlockSize..], ciphertext.Slice(ciphertext.Length - 2 * BlockSize, BlockSize), last, PaddingMode.None);
            int padding = last[^1];
            if (padding is < 1 or > BlockSize || last[^padding..].ContainsAnyExcept((byte)padding))
                throw NativePdfStructure.Invalid();
        }
        finally { CryptographicOperations.ZeroMemory(last); }
    }

    private static void CheckLength(ReadOnlySpan<byte> ciphertext)
    {
        if (ciphertext.Length < 2 * BlockSize || ciphertext.Length % BlockSize != 0) throw NativePdfStructure.Invalid();
    }

    private byte[] DecryptLegacyPayload(ReadOnlySpan<byte> ciphertext, int number, int generation)
    {
        Span<byte> input = stackalloc byte[key.Length + 5];
        Span<byte> digest = stackalloc byte[BlockSize];
        try
        {
            key.CopyTo(input);
            WriteObjectNumber(input[key.Length..], number, generation);
            MD5.HashData(input, digest);
            byte[] plaintext = ciphertext.ToArray();
            ApplyLegacyRc4(digest[..Math.Min(input.Length, BlockSize)], plaintext, 0);
            return plaintext;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
            CryptographicOperations.ZeroMemory(digest);
        }
    }

    private static void WriteObjectNumber(Span<byte> target, int number, int generation)
    {
        target[0] = (byte)number;
        target[1] = (byte)(number >> 8);
        target[2] = (byte)(number >> 16);
        BinaryPrimitives.WriteUInt16LittleEndian(target[3..], (ushort)generation);
    }

    private Aes CreateObjectCipher(int number, int generation)
    {
        var aes = Aes.Create();
        try
        {
            if (key.Length == 32)
                aes.Key = key;
            else
            {
                byte[] objectKey = new byte[BlockSize];
                Span<byte> input = stackalloc byte[BlockSize + 9];
                try
                {
                    key.CopyTo(input);
                    WriteObjectNumber(input[16..], number, generation);
                    "sAlT"u8.CopyTo(input[21..]);
                    MD5.HashData(input, objectKey);
                    aes.Key = objectKey;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(input);
                    CryptographicOperations.ZeroMemory(objectKey);
                }
            }
            return aes;
        }
        catch
        {
            aes.Dispose();
            throw;
        }
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(key);
}

internal readonly record struct NativePdfPermissions(bool IsOwner, int Flags, bool Revision2 = false)
{
    internal bool MayPrint => Has(3);
    internal bool MayModify => Has(4);
    internal bool MayExtract => Has(5);
    internal bool MayAnnotate => Has(6);
    internal bool MayFillForms => MayAnnotate || !Revision2 && Has(9);
    internal bool MayAssemble => Revision2 ? MayModify : Has(11);
    internal bool MayPrintHighQuality => MayPrint && (Revision2 || Has(12));

    private bool Has(int bit) => IsOwner || (Flags & (1 << (bit - 1))) != 0;
}
