using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Jalium.Works.Engine;

public sealed class OfficePasswordRequiredException() : UnauthorizedAccessException("此 Office 文件需要打开密码。");
public sealed class OfficePasswordIncorrectException() : UnauthorizedAccessException("打开密码未通过验证。");
public sealed class OfficeIntegrityException() : IOException("加密的 Office 文件未通过完整性校验。");

/// <summary>Retains a verified package key and its encrypted password envelope for subsequent saves.</summary>
internal sealed partial class OfficePackageEncryption
{
    private const int BlockSize = 16, SegmentSize = 4096, DefaultSpinCount = 100_000, MaximumSpinCount = 10_000_000;
    private const int MaximumInformationBytes = 64 * 1024;
    private static readonly UnicodeEncoding PasswordEncoding = new(false, false, throwOnInvalidBytes: true);
    private static readonly XNamespace EncryptionNamespace = "http://schemas.microsoft.com/office/2006/encryption";
    private static readonly XNamespace PasswordNamespace = "http://schemas.microsoft.com/office/2006/keyEncryptor/password";
    private static ReadOnlySpan<byte> VerifierBlock => [0xfe, 0xa7, 0xd2, 0x76, 0x3b, 0x4b, 0x9e, 0x79];
    private static ReadOnlySpan<byte> VerifierHashBlock => [0xd7, 0xaa, 0x0f, 0x6d, 0x30, 0x61, 0x34, 0x4e];
    private static ReadOnlySpan<byte> KeyBlock => [0x14, 0x6e, 0x0b, 0xe7, 0xab, 0xac, 0xd0, 0xd6];
    private static ReadOnlySpan<byte> IntegrityKeyBlock => [0x5f, 0xb2, 0xad, 0x01, 0x0c, 0xb9, 0xe1, 0xf6];
    private static ReadOnlySpan<byte> IntegrityValueBlock => [0xa0, 0x67, 0x7f, 0x02, 0xb2, 0x2c, 0x84, 0x33];

    private readonly byte[] _key;
    private readonly CipherParameters _data;
    private readonly PasswordEnvelope _password;

    private OfficePackageEncryption(byte[] key, CipherParameters data, PasswordEnvelope password)
    {
        _key = key;
        _data = data;
        _password = password;
    }

    ~OfficePackageEncryption() => CryptographicOperations.ZeroMemory(_key);

    internal static OfficePackageEncryption Create(string password, CancellationToken token)
    {
        if (password is not { Length: >= 1 and <= 255 })
            throw new ArgumentException("请输入 1 至 255 个字符的打开密码。", nameof(password));
        var data = new CipherParameters(32, HashKind.Sha512, RandomNumberGenerator.GetBytes(16));
        var parameters = data with { Salt = RandomNumberGenerator.GetBytes(16) };
        byte[] passwordHash = PasswordHash(password, parameters, DefaultSpinCount, token);
        byte[] masterKey = RandomNumberGenerator.GetBytes(data.KeySize);
        byte[] verifier = RandomNumberGenerator.GetBytes(parameters.Salt.Length);
        Span<byte> verifierHash = stackalloc byte[parameters.HashSize];
        try
        {
            Hash(parameters.Hash, verifier, verifierHash);
            var envelope = new PasswordEnvelope(parameters, DefaultSpinCount,
                PasswordField(parameters, passwordHash, VerifierBlock, verifier, encrypt: true),
                PasswordField(parameters, passwordHash, VerifierHashBlock, verifierHash, encrypt: true),
                PasswordField(parameters, passwordHash, KeyBlock, masterKey, encrypt: true));
            return new(masterKey, data, envelope);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(masterKey);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordHash);
            CryptographicOperations.ZeroMemory(verifier);
            CryptographicOperations.ZeroMemory(verifierHash);
        }
    }

    internal static (byte[] Package, OfficePackageEncryption Protection) Open(CompoundFileReader storage, string? password,
        int maximumBytes, CancellationToken token)
    {
        var metadata = ReadMetadata(storage);
        if (password is null) throw new OfficePasswordRequiredException();
        if (password.Length > 1024) throw new ArgumentException("打开密码超过支持的长度。", nameof(password));
        byte[] ciphertext = ReadCiphertext(storage, maximumBytes, out int length);
        var envelope = metadata.Password;
        byte[] hash = PasswordHash(password, envelope.Cipher, envelope.Rounds, token);
        byte[]? key = null;
        try
        {
            CheckVerifier(envelope, hash);
            byte[] padded = PasswordField(envelope.Cipher, hash, KeyBlock, envelope.EncryptedKey, encrypt: false);
            try { key = padded.AsSpan(0, metadata.Data.KeySize).ToArray(); }
            finally { CryptographicOperations.ZeroMemory(padded); }
            var plain = OpenPackage(ciphertext, length, key, metadata, token);
            var protection = new OfficePackageEncryption(key, metadata.Data, envelope);
            key = null;
            return (plain, protection);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(hash);
            if (key is not null) CryptographicOperations.ZeroMemory(key);
        }
    }

    internal byte[] ReadOriginal(byte[] original, CancellationToken token)
    {
        var storage = new CompoundFileReader(original, token);
        var metadata = ReadMetadata(storage);
        byte[] ciphertext = ReadCiphertext(storage, DocumentStore.MaximumFileBytes, out int length);
        return OpenPackage(ciphertext, length, _key, metadata, token);
    }

    internal byte[] WritePackage(byte[] plain, CancellationToken token)
    {
        // A new data salt separates the package IVs on each save with the same password envelope.
        var data = _data with { Salt = RandomNumberGenerator.GetBytes(_data.Salt.Length) };
        byte[] encrypted = new byte[sizeof(ulong) + Align(plain.Length)];
        WriteUInt64LittleEndian(encrypted, (ulong)plain.Length);
        TransformPackage(plain, encrypted.AsSpan(sizeof(ulong)), _key, data, encrypt: true, token);

        // Office uses a full hash-length HMAC key in its SHA-512 password-protected files.
        byte[] integrityKey = RandomNumberGenerator.GetBytes(Math.Max(data.Salt.Length, data.HashSize));
        try
        {
            byte[] mac = Mac(data.Hash, integrityKey, encrypted);
            try
            {
                var metadata = new Metadata(data, _password,
                    PackageField(data, _key, IntegrityKeyBlock, integrityKey, encrypt: true),
                    PackageField(data, _key, IntegrityValueBlock, mac, encrypt: true));
                return OfficeEncryptionStorage.Write(WriteMetadata(metadata), encrypted, token);
            }
            finally { CryptographicOperations.ZeroMemory(mac); }
        }
        finally { CryptographicOperations.ZeroMemory(integrityKey); }
    }

    private static void CheckVerifier(PasswordEnvelope envelope, ReadOnlySpan<byte> hash)
    {
        var cipher = envelope.Cipher;
        byte[] verifier = PasswordField(cipher, hash, VerifierBlock, envelope.Verifier, encrypt: false);
        byte[]? expected = null;
        Span<byte> actual = stackalloc byte[cipher.HashSize];
        try
        {
            expected = PasswordField(cipher, hash, VerifierHashBlock, envelope.VerifierHash, encrypt: false);
            Hash(cipher.Hash, verifier.AsSpan(0, cipher.Salt.Length), actual);
            if (!CryptographicOperations.FixedTimeEquals(expected.AsSpan(0, actual.Length), actual))
                throw new OfficePasswordIncorrectException();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(verifier);
            if (expected is not null) CryptographicOperations.ZeroMemory(expected);
            CryptographicOperations.ZeroMemory(actual);
        }
    }

    private static byte[] OpenPackage(byte[] encrypted, int length, byte[] key, Metadata metadata, CancellationToken token)
    {
        var cipher = metadata.Data;
        if (key.Length != cipher.KeySize) throw Invalid();
        byte[] macKey = PackageField(cipher, key, IntegrityKeyBlock, metadata.HmacKey, encrypt: false);
        byte[]? expected = null, computed = null;
        try
        {
            expected = PackageField(cipher, key, IntegrityValueBlock, metadata.HmacValue, encrypt: false);
            computed = Mac(cipher.Hash, macKey, encrypted);
            if (!CryptographicOperations.FixedTimeEquals(expected.AsSpan(0, computed.Length), computed))
                throw new OfficeIntegrityException();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(macKey);
            if (expected is not null) CryptographicOperations.ZeroMemory(expected);
            if (computed is not null) CryptographicOperations.ZeroMemory(computed);
        }
        byte[] plain = new byte[length];
        try
        {
            TransformPackage(encrypted.AsSpan(sizeof(ulong)), plain, key, cipher, encrypt: false, token);
            return plain;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(plain);
            throw;
        }
    }

    private static byte[] ReadCiphertext(CompoundFileReader storage, int maximumBytes, out int length)
    {
        byte[] encrypted = storage.Stream("EncryptedPackage", maximumBytes) ?? throw Invalid();
        if (encrypted.Length < sizeof(ulong)) throw Invalid();
        ulong storedLength = ReadUInt64LittleEndian(encrypted);
        if (storedLength > (ulong)maximumBytes || storedLength > DocumentStore.MaximumFileBytes)
            throw new InvalidDataException("Office 加密包超过解密预算。");
        length = (int)storedLength;
        if (length < 4 || encrypted.Length != sizeof(ulong) + Align(length)) throw Invalid();
        return encrypted;
    }

    private static void TransformPackage(ReadOnlySpan<byte> input, Span<byte> output, byte[] key, CipherParameters cipher,
        bool encrypt, CancellationToken token)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        Span<byte> iv = stackalloc byte[BlockSize];
        Span<byte> index = stackalloc byte[sizeof(uint)];
        Span<byte> tail = stackalloc byte[SegmentSize];
        int size = encrypt ? input.Length : output.Length;
        try
        {
            for (int offset = 0; offset < size; offset += SegmentSize)
            {
                token.ThrowIfCancellationRequested();
                WriteInt32LittleEndian(index, offset / SegmentSize);
                InitializationVector(cipher, index, iv);
                int length = Math.Min(SegmentSize, size - offset), padded = Align(length);
                if (length == padded)
                {
                    if (encrypt) aes.EncryptCbc(input.Slice(offset, length), iv, output.Slice(offset, padded), PaddingMode.None);
                    else aes.DecryptCbc(input.Slice(offset, padded), iv, output.Slice(offset, length), PaddingMode.None);
                }
                else if (encrypt)
                {
                    tail[..padded].Clear();
                    input.Slice(offset, length).CopyTo(tail);
                    aes.EncryptCbc(tail[..padded], iv, output.Slice(offset, padded), PaddingMode.None);
                }
                else
                {
                    aes.DecryptCbc(input.Slice(offset, padded), iv, tail[..padded], PaddingMode.None);
                    tail[..length].CopyTo(output[offset..]);
                }
            }
        }
        finally { CryptographicOperations.ZeroMemory(tail); }
    }

    private static byte[] PasswordField(CipherParameters cipher, ReadOnlySpan<byte> passwordHash, ReadOnlySpan<byte> block,
        ReadOnlySpan<byte> value, bool encrypt)
    {
        Span<byte> combined = stackalloc byte[64 + 8];
        Span<byte> material = stackalloc byte[64];
        Span<byte> key = stackalloc byte[cipher.KeySize];
        Span<byte> iv = stackalloc byte[BlockSize];
        try
        {
            passwordHash.CopyTo(combined);
            block.CopyTo(combined[passwordHash.Length..]);
            Hash(cipher.Hash, combined[..(passwordHash.Length + block.Length)], material);
            Fit(material[..cipher.HashSize], key);
            InitializationVector(cipher, [], iv);
            return Field(key, iv, value, encrypt);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(combined);
            CryptographicOperations.ZeroMemory(material);
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] PackageField(CipherParameters cipher, byte[] key, ReadOnlySpan<byte> block,
        ReadOnlySpan<byte> value, bool encrypt)
    {
        Span<byte> iv = stackalloc byte[BlockSize];
        InitializationVector(cipher, block, iv);
        return Field(key, iv, value, encrypt);
    }

    private static byte[] Field(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> value, bool encrypt)
    {
        using var aes = Aes.Create();
        aes.SetKey(key);
        if (!encrypt) return aes.DecryptCbc(value, iv, PaddingMode.None);
        Span<byte> padded = stackalloc byte[Align(value.Length)];
        padded.Clear();
        value.CopyTo(padded);
        try { return aes.EncryptCbc(padded, iv, PaddingMode.None); }
        finally { CryptographicOperations.ZeroMemory(padded); }
    }

    private static byte[] PasswordHash(string password, CipherParameters cipher, int rounds, CancellationToken token)
    {
        Span<byte> passwordBytes = stackalloc byte[cipher.Salt.Length + sizeof(char) * password.Length];
        Span<byte> hash = stackalloc byte[cipher.HashSize];
        Span<byte> iteration = stackalloc byte[sizeof(uint) + cipher.HashSize];
        try
        {
            token.ThrowIfCancellationRequested();
            cipher.Salt.CopyTo(passwordBytes);
            PasswordEncoding.GetBytes(password, passwordBytes[cipher.Salt.Length..]);
            Hash(cipher.Hash, passwordBytes, hash);
            for (int i = 0; i < rounds; i++)
            {
                if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
                WriteInt32LittleEndian(iteration, i);
                hash.CopyTo(iteration[sizeof(uint)..]);
                Hash(cipher.Hash, iteration, hash);
            }
            return hash.ToArray();
        }
        catch (EncoderFallbackException)
        {
            throw new ArgumentException("打开密码包含无效的 Unicode 字符。", nameof(password));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
            CryptographicOperations.ZeroMemory(hash);
            CryptographicOperations.ZeroMemory(iteration);
        }
    }

    private static void InitializationVector(CipherParameters cipher, ReadOnlySpan<byte> block, Span<byte> iv)
    {
        if (block.IsEmpty) { Fit(cipher.Salt, iv); return; }
        Span<byte> input = stackalloc byte[64 + 8];
        Span<byte> hash = stackalloc byte[64];
        cipher.Salt.CopyTo(input);
        block.CopyTo(input[cipher.Salt.Length..]);
        Hash(cipher.Hash, input[..(cipher.Salt.Length + block.Length)], hash);
        Fit(hash[..cipher.HashSize], iv);
    }

    private static void Fit(ReadOnlySpan<byte> bytes, Span<byte> target)
    {
        target.Fill(0x36);
        bytes[..Math.Min(bytes.Length, target.Length)].CopyTo(target);
    }

    private static void Hash(HashKind kind, ReadOnlySpan<byte> source, Span<byte> destination)
    {
        _ = kind switch
        {
            HashKind.Sha1 => SHA1.HashData(source, destination),
            HashKind.Sha256 => SHA256.HashData(source, destination),
            HashKind.Sha384 => SHA384.HashData(source, destination),
            _ => SHA512.HashData(source, destination)
        };
    }

    private static byte[] Mac(HashKind kind, byte[] key, byte[] ciphertext) => kind switch
    {
        HashKind.Sha1 => HMACSHA1.HashData(key, ciphertext),
        HashKind.Sha256 => HMACSHA256.HashData(key, ciphertext),
        HashKind.Sha384 => HMACSHA384.HashData(key, ciphertext),
        _ => HMACSHA512.HashData(key, ciphertext)
    };

    private static int Align(int value) => (value + BlockSize - 1) & ~(BlockSize - 1);
    private static InvalidDataException Invalid() => new("Office 加密包的结构或参数无效。");

    private enum HashKind { Sha1, Sha256, Sha384, Sha512 }
    private sealed record CipherParameters(int KeySize, HashKind Hash, byte[] Salt)
    {
        internal int HashSize => Hash switch { HashKind.Sha1 => 20, HashKind.Sha256 => 32, HashKind.Sha384 => 48, _ => 64 };
    }
    private sealed record PasswordEnvelope(CipherParameters Cipher, int Rounds, byte[] Verifier, byte[] VerifierHash, byte[] EncryptedKey);
    private sealed record Metadata(CipherParameters Data, PasswordEnvelope Password, byte[] HmacKey, byte[] HmacValue);
}
