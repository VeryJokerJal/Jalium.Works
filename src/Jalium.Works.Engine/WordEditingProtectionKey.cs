using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Jalium.Works.Engine;

/// <summary>Stores a Word edit-restriction verifier. Legacy identifies Word's transitional password preprocessing.</summary>
public sealed record WordEditingProtectionKey(string Algorithm, int SpinCount, string Salt, string Hash, bool Legacy)
{
    /// <summary>Maximum password length in UTF-16 code units for new Word edit restrictions.</summary>
    public const int MaximumNewPasswordLength = 255;

    /// <summary>Maximum password length in UTF-16 code units for an imported ISO verifier.</summary>
    public const int MaximumVerificationPasswordLength = 255;

    private const int MaximumLegacyPasswordLength = 15;
    private const int NewSpinCount = 100_000;
    private const int MaximumSpinCount = 1_000_000;
    private const int MaximumSaltBytes = 64;
    private const int MaximumDigestBytes = 64;
    private const int MaximumEncodedLength = 128;

    /// <summary>Creates an ISO SHA-512 verifier for Word edit restrictions.</summary>
    public static WordEditingProtectionKey Create(string password, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var input = password.AsSpan();
        if (!ValidPassword(input, MaximumNewPasswordLength) || input[0] == '\uFEFF')
            throw new ArgumentException("请输入 1 至 255 个 UTF-16 代码单元的有效保护密码，且不能以字节顺序标记开头。", nameof(password));

        Span<byte> salt = stackalloc byte[16];
        Span<byte> digest = stackalloc byte[MaximumDigestBytes];
        RandomNumberGenerator.Fill(salt);
        try
        {
            Compute(input, legacy: false, salt, HashAlgorithmName.SHA512, NewSpinCount, digest, cancellationToken);
            return new("SHA-512", NewSpinCount, Convert.ToBase64String(salt), Convert.ToBase64String(digest), Legacy: false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(digest);
        }
    }

    internal bool IsValid
    {
        get
        {
            Span<byte> salt = stackalloc byte[MaximumSaltBytes];
            Span<byte> hash = stackalloc byte[MaximumDigestBytes];
            return TryDecode(salt, hash, out _, out _, out _);
        }
    }

    internal bool Verify(string password, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var input = password.AsSpan();
        if (!Legacy && !input.IsEmpty && input[0] == '\uFEFF') input = input[1..];
        int passwordLimit = Legacy ? MaximumLegacyPasswordLength : MaximumVerificationPasswordLength;
        if (!ValidPassword(input, passwordLimit)) return false;

        Span<byte> salt = stackalloc byte[MaximumSaltBytes];
        Span<byte> expected = stackalloc byte[MaximumDigestBytes];
        if (!TryDecode(salt, expected, out int saltLength, out var algorithm, out int hashLength)) return false;
        Span<byte> computed = stackalloc byte[hashLength];
        try
        {
            Compute(input, Legacy, salt[..saltLength], algorithm, SpinCount, computed, cancellationToken);
            return CryptographicOperations.FixedTimeEquals(computed, expected[..hashLength]);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(computed);
        }
    }

    private bool TryDecode(Span<byte> salt, Span<byte> hash, out int saltLength, out HashAlgorithmName algorithm, out int hashLength)
    {
        (algorithm, hashLength) = Algorithm switch
        {
            "SHA-1" => (HashAlgorithmName.SHA1, 20),
            "SHA-256" => (HashAlgorithmName.SHA256, 32),
            "SHA-384" => (HashAlgorithmName.SHA384, 48),
            "SHA-512" => (HashAlgorithmName.SHA512, 64),
            _ => (default(HashAlgorithmName), 0)
        };
        saltLength = 0;
        return hashLength != 0 && SpinCount is >= 0 and <= MaximumSpinCount &&
            Salt is { Length: > 0 and <= MaximumEncodedLength } && Hash is { Length: > 0 and <= MaximumEncodedLength } &&
            Convert.TryFromBase64String(Salt, salt, out saltLength) && saltLength > 0 &&
            Convert.TryFromBase64String(Hash, hash, out int decodedLength) && decodedLength == hashLength;
    }

    private static bool ValidPassword(ReadOnlySpan<char> password, int limit)
    {
        if (password.IsEmpty || password.Length > limit) return false;
        for (int index = 0; index < password.Length; index++)
        {
            char character = password[index];
            if (character == '\0') return false;
            if (char.IsSurrogate(character) && (!char.IsHighSurrogate(character) ||
                ++index == password.Length || !char.IsLowSurrogate(password[index])))
                return false;
        }
        return true;
    }

    private static void Compute(ReadOnlySpan<char> password, bool legacy, ReadOnlySpan<byte> salt, HashAlgorithmName algorithm,
        int rounds, Span<byte> digest, CancellationToken cancellationToken)
    {
        Span<byte> passwordBytes = stackalloc byte[legacy ? 16 : password.Length * sizeof(char)];
        Span<byte> round = stackalloc byte[digest.Length + sizeof(int)];
        try
        {
            if (legacy) EncodeLegacyPassword(password, passwordBytes);
            else
                for (int index = 0; index < password.Length; index++)
                    BinaryPrimitives.WriteUInt16LittleEndian(passwordBytes[(index * sizeof(char))..], password[index]);

            using var hash = IncrementalHash.CreateHash(algorithm);
            hash.AppendData(salt);
            hash.AppendData(passwordBytes);
            hash.GetHashAndReset(round[..digest.Length]);
            for (int index = 0; index < rounds; index++)
            {
                if ((index & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                BinaryPrimitives.WriteInt32LittleEndian(round[digest.Length..], index);
                hash.AppendData(round);
                hash.GetHashAndReset(round[..digest.Length]);
            }
            cancellationToken.ThrowIfCancellationRequested();
            round[..digest.Length].CopyTo(digest);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
            CryptographicOperations.ZeroMemory(round);
        }
    }

    private static void EncodeLegacyPassword(ReadOnlySpan<char> password, Span<byte> destination)
    {
        // ECMA-376 Part 4 specifies the initial words and XOR matrix. The high word
        // is their equivalent CRC-CCITT recurrence over the low seven bits of each byte.
        int high = 0xFFFF;
        int low = 0;
        for (int index = 0; index < password.Length; index++)
        {
            int current = LegacyByte(password[index]);
            high ^= (current & 0x7F) << 8;
            for (int bit = 0; bit < 8; bit++)
                high = ((high << 1) ^ ((high & 0x8000) == 0 ? 0 : 0x1021)) & 0xFFFF;
            low = Rotate(low) ^ LegacyByte(password[^(index + 1)]);
        }
        low = Rotate(low) ^ password.Length ^ 0xCE4B;
        uint key = ((uint)high << 16) | (uint)low;
        ReadOnlySpan<byte> hex = "0123456789ABCDEF"u8;
        destination.Clear();
        // Word hashes the verifier bytes in little-endian order as uppercase UTF-16LE hex.
        for (int index = 0; index < sizeof(uint); index++)
        {
            int value = (byte)(key >> (index * 8));
            destination[index * 4] = hex[value >> 4];
            destination[index * 4 + 2] = hex[value & 0xF];
        }

        static int LegacyByte(char character)
        {
            int lowByte = character & 0xFF;
            return lowByte == 0 ? character >> 8 : lowByte;
        }

        static int Rotate(int value) => ((value << 1) & 0x7FFF) | ((value >> 14) & 1);
    }
}
