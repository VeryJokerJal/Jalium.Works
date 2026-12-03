using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Jalium.Works.Engine;

internal sealed partial class OfficePackageEncryption
{
    private static Metadata ReadMetadata(CompoundFileReader storage)
    {
        byte[] bytes = storage.Stream("EncryptionInfo", MaximumInformationBytes) ?? throw Invalid();
        if (bytes.Length < 8) throw Invalid();
        if (ReadUInt32LittleEndian(bytes) != 0x00040004 || ReadUInt32LittleEndian(bytes.AsSpan(4)) != 0x40)
            throw new NotSupportedException("当前支持 Office Agile 打开密码加密。此文件使用其他加密格式。");
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaximumInformationBytes
        };
        using var stream = new MemoryStream(bytes, 8, bytes.Length - 8, writable: false);
        using var reader = XmlReader.Create(stream, settings);
        var root = XElement.Load(reader);
        if (root.Name != EncryptionNamespace + "encryption") throw Invalid();
        var data = ReadCipher(Child(root, EncryptionNamespace + "keyData"));
        var integrity = Child(root, EncryptionNamespace + "dataIntegrity");
        var encryptors = Child(root, EncryptionNamespace + "keyEncryptors");
        var entry = Child(encryptors, EncryptionNamespace + "keyEncryptor");
        if (encryptors.Elements().Count() != 1 ||
            (string?)entry.Attribute("uri") != PasswordNamespace.NamespaceName)
            throw new NotSupportedException("此 Office 文件使用证书或多重加密接收者。");
        var source = Child(entry, PasswordNamespace + "encryptedKey");
        var cipher = ReadCipher(source);
        int rounds = Integer(source, "spinCount", 1, MaximumSpinCount);
        var password = new PasswordEnvelope(cipher, rounds,
            Bytes(source, "encryptedVerifierHashInput", Align(cipher.Salt.Length)),
            Bytes(source, "encryptedVerifierHashValue", Align(cipher.HashSize)),
            Bytes(source, "encryptedKeyValue", Align(data.KeySize)));
        var hmacKey = Bytes(integrity, "encryptedHmacKey", expected: null);
        if (hmacKey.Length != Align(data.Salt.Length) && hmacKey.Length != Align(Math.Max(data.Salt.Length, data.HashSize)))
            throw Invalid();
        return new(data, password, hmacKey, Bytes(integrity, "encryptedHmacValue", Align(data.HashSize)));
    }

    private static CipherParameters ReadCipher(XElement element)
    {
        if ((string?)element.Attribute("cipherAlgorithm") != "AES" ||
            (string?)element.Attribute("cipherChaining") != "ChainingModeCBC")
            throw new NotSupportedException("此 Office 打开密码使用不受支持的加密算法或分组模式。");
        int bits = Integer(element, "keyBits", 128, 256);
        if (bits is not (128 or 192 or 256) || Integer(element, "blockSize", BlockSize, BlockSize) != BlockSize) throw Invalid();
        var kind = (string?)element.Attribute("hashAlgorithm") switch
        {
            "SHA1" => HashKind.Sha1, "SHA256" => HashKind.Sha256, "SHA384" => HashKind.Sha384, "SHA512" => HashKind.Sha512,
            _ => throw new NotSupportedException("此 Office 打开密码使用不受支持的散列算法。")
        };
        var cipher = new CipherParameters(bits / 8, kind, Bytes(element, "saltValue", Integer(element, "saltSize", 1, 64)));
        if (Integer(element, "hashSize", 1, 64) != cipher.HashSize) throw Invalid();
        return cipher;
    }

    private static XElement Child(XElement parent, XName name)
    {
        var elements = parent.Elements(name).Take(2).ToArray();
        return elements.Length == 1 ? elements[0] : throw Invalid();
    }

    private static int Integer(XElement element, string name, int minimum, int maximum) =>
        int.TryParse((string?)element.Attribute(name), NumberStyles.None, CultureInfo.InvariantCulture, out int value) &&
        value >= minimum && value <= maximum ? value : throw Invalid();

    private static byte[] Bytes(XElement element, string name, int? expected)
    {
        string? encoded = (string?)element.Attribute(name);
        Span<byte> bytes = stackalloc byte[64];
        if (encoded is not { Length: > 0 and <= 128 } ||
            !Convert.TryFromBase64String(encoded, bytes, out int count) || expected is { } size && count != size)
            throw Invalid();
        return bytes[..count].ToArray();
    }

    private static byte[] WriteMetadata(Metadata value)
    {
        var password = value.Password;
        var xml = new XDocument(new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement(EncryptionNamespace + "encryption",
                new XAttribute(XNamespace.Xmlns + "p", PasswordNamespace),
                new XElement(EncryptionNamespace + "keyData", Attributes(value.Data)),
                new XElement(EncryptionNamespace + "dataIntegrity",
                    Encoded("encryptedHmacKey", value.HmacKey), Encoded("encryptedHmacValue", value.HmacValue)),
                new XElement(EncryptionNamespace + "keyEncryptors",
                    new XElement(EncryptionNamespace + "keyEncryptor", new XAttribute("uri", PasswordNamespace.NamespaceName),
                        new XElement(PasswordNamespace + "encryptedKey", Attributes(password.Cipher),
                            new XAttribute("spinCount", password.Rounds), Encoded("encryptedVerifierHashInput", password.Verifier),
                            Encoded("encryptedVerifierHashValue", password.VerifierHash), Encoded("encryptedKeyValue", password.EncryptedKey))))));
        using var output = new MemoryStream();
        output.Write([4, 0, 4, 0, 0x40, 0, 0, 0]);
        using (var writer = XmlWriter.Create(output, new XmlWriterSettings { Encoding = new UTF8Encoding(false) })) xml.WriteTo(writer);
        return output.ToArray();
    }

    private static XAttribute[] Attributes(CipherParameters value) =>
    [
        new("saltSize", value.Salt.Length), new("blockSize", BlockSize), new("keyBits", value.KeySize * 8),
        new("hashSize", value.HashSize), new("cipherAlgorithm", "AES"), new("cipherChaining", "ChainingModeCBC"),
        new("hashAlgorithm", value.Hash switch { HashKind.Sha1 => "SHA1", HashKind.Sha256 => "SHA256", HashKind.Sha384 => "SHA384", _ => "SHA512" }),
        Encoded("saltValue", value.Salt)
    ];

    private static XAttribute Encoded(string name, byte[] value) => new(name, Convert.ToBase64String(value));
}
