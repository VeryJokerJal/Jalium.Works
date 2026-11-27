using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Jalium.Works.Engine;

/// <summary>Stores SpreadsheetML edit protection verifier metadata without storing a password.</summary>
public sealed record SpreadsheetProtectionKey(string? LegacyHash = null, string? Algorithm = null,
    string? Hash = null, string? Salt = null, uint SpinCount = 0)
{
    public static SpreadsheetProtectionKey Create(ReadOnlySpan<char> password, CancellationToken cancellationToken = default)
    {
        if (password.Length is < 1 or > 255)
            throw new ArgumentException("保护密码需要 1 至 255 个字符。", nameof(password));
        const uint rounds = 100_000;
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        Span<byte> result = stackalloc byte[64];
        ComputeHash("SHA-512", salt, password, rounds, result, cancellationToken);
        return new(Algorithm: "SHA-512", Hash: Convert.ToBase64String(result), Salt: Convert.ToBase64String(salt), SpinCount: rounds);
    }

    public bool CanVerify => Algorithm is "SHA-1" or "SHA-256" or "SHA-384" or "SHA-512" ||
        Algorithm is null && LegacyHash is { Length: 4 };

    public bool Verify(ReadOnlySpan<char> password, CancellationToken cancellationToken = default)
    {
        if (password.Length is < 1 or > 255 || !IsValid() || !CanVerify) return false;
        cancellationToken.ThrowIfCancellationRequested();
        if (Algorithm is null)
        {
            ushort legacy = 0;
            for (int index = password.Length - 1; index >= 0; index--)
            {
                if (password[index] > 127) return false;
                legacy = (ushort)(Rotate(legacy) ^ password[index]);
            }
            legacy = (ushort)(Rotate(legacy) ^ password.Length ^ 0xCE4B);
            Span<byte> actual = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(actual, legacy);
            return CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(LegacyHash!));
        }
        var expected = Convert.FromBase64String(Hash!);
        Span<byte> computed = stackalloc byte[64];
        int count = ComputeHash(Algorithm, Convert.FromBase64String(Salt!), password, SpinCount, computed, cancellationToken);
        return CryptographicOperations.FixedTimeEquals(computed[..count], expected);

        static int Rotate(int value) => ((value << 1) & 0x7FFF) | ((value >> 14) & 1);
    }

    internal bool IsValid()
    {
        if (LegacyHash is not null && (LegacyHash.Length != 4 || !LegacyHash.All(char.IsAsciiHexDigit))) return false;
        if (Algorithm is null) return LegacyHash is not null && Hash is null && Salt is null && SpinCount == 0;
        return Algorithm is { Length: > 0 and <= 80 } && !Algorithm.Any(char.IsControl) && SpinCount <= 10_000_000 &&
            TryLength(Hash, 172, out int hashLength) && hashLength > 0 && (LengthFor(Algorithm) == 0 || hashLength == LengthFor(Algorithm)) &&
            TryLength(Salt, 87_384, out int saltLength) && saltLength <= 65_536;
    }

    private static bool TryLength(string? value, int limit, out int bytes)
    {
        bytes = 0;
        if (value is null || value.Length > limit) return false;
        byte[] buffer = new byte[(value.Length / 4 + 1) * 3];
        return Convert.TryFromBase64String(value, buffer, out bytes);
    }

    private static int LengthFor(string algorithm) => algorithm switch
    {
        "SHA-1" => 20, "SHA-256" => 32, "SHA-384" => 48, "SHA-512" => 64, _ => 0
    };

    private static int ComputeHash(string algorithm, ReadOnlySpan<byte> salt, ReadOnlySpan<char> password,
        uint rounds, Span<byte> result, CancellationToken token)
    {
        int length = LengthFor(algorithm);
        byte[] initial = new byte[salt.Length + Encoding.Unicode.GetByteCount(password)];
        try
        {
            salt.CopyTo(initial);
            Encoding.Unicode.GetBytes(password, initial.AsSpan(salt.Length));
            Digest(algorithm, initial, result);
            Span<byte> round = stackalloc byte[68];
            var payload = round[..(length + 4)];
            for (uint index = 0; index < rounds; index++)
            {
                if ((index & 1023) == 0) token.ThrowIfCancellationRequested();
                result[..length].CopyTo(payload);
                BinaryPrimitives.WriteUInt32LittleEndian(payload[length..], index);
                Digest(algorithm, payload, result);
            }
            return length;
        }
        finally { CryptographicOperations.ZeroMemory(initial); }
    }

    private static int Digest(string algorithm, ReadOnlySpan<byte> source, Span<byte> destination) => algorithm switch
    {
        "SHA-1" => SHA1.HashData(source, destination),
        "SHA-256" => SHA256.HashData(source, destination),
        "SHA-384" => SHA384.HashData(source, destination),
        "SHA-512" => SHA512.HashData(source, destination),
        _ => throw new NotSupportedException("当前保护密码算法无法验证。")
    };
}
