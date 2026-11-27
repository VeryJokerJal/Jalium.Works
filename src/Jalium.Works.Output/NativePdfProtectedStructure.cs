using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

namespace Jalium.Works.Output;

internal sealed partial class NativePdfStructure
{
    private readonly bool _probeProtected;
    private NativePdfStandardSecurity? _protectedSecurity;
    private ReadOnlyMemory<char>? _protectedPassword;
    private int _encryptionObject;
    private List<byte[]>? _protectedObjectStreams;

    internal NativePdfPermissions ProtectedPermissions => _protectedSecurity?.Permissions ?? throw Invalid();

    internal static bool TryValidateProtectedInput(ReadOnlyMemory<byte> bytes, CancellationToken token = default)
    {
        if (!TryReadProtectedStructure(bytes, null, token, out var document, out _)) return false;
        document.ClearProtectedState();
        return true;
    }

    internal static bool TryOpenProtectedReader(ReadOnlyMemory<byte> bytes, ReadOnlyMemory<char> password,
        CancellationToken token, [NotNullWhen(true)] out NativePdfStructure? document,
        [NotNullWhen(true)] out NativePdfMetadata? metadata) =>
        TryReadProtectedStructure(bytes, password, token, out document, out metadata);

    private static bool TryReadProtectedStructure(ReadOnlyMemory<byte> bytes, ReadOnlyMemory<char>? password,
        CancellationToken token, [NotNullWhen(true)] out NativePdfStructure? document,
        [NotNullWhen(true)] out NativePdfMetadata? metadata)
    {
        token.ThrowIfCancellationRequested();
        document = null;
        metadata = null;
        if (bytes.Length is < 20 or > MaximumBytes) return false;
        var reader = new NativePdfStructure(bytes, token, allowPageUnits: true, probeProtected: true) { _protectedPassword = password };
        try
        {
            var result = reader.Read();
            if (reader._signatureSensitive) return false;
            document = reader;
            metadata = result;
            return true;
        }
        catch (InvalidDataException) { return false; }
        catch (CryptographicException) { return false; }
        finally
        {
            reader._protectedPassword = null;
            if (document is null) reader.ClearProtectedState();
        }
    }

    internal void ClearProtectedState()
    {
        _protectedSecurity?.Dispose();
        _protectedSecurity = null;
        if (_expandedObjects is { } expanded) CryptographicOperations.ZeroMemory(expanded);
        if (_protectedObjectStreams is { } streams)
        {
            foreach (var buffer in streams) CryptographicOperations.ZeroMemory(buffer);
            streams.Clear();
        }
    }

    private void WriteProtectedScratch(MemoryStream stream, ReadOnlySpan<byte> data)
    {
        byte[]? previous = _protectedSecurity is null ? null : stream.GetBuffer();
        stream.Write(data);
        if (previous is not null && !ReferenceEquals(previous, stream.GetBuffer()))
            CryptographicOperations.ZeroMemory(previous);
    }

    private void OpenProtectedSecurity(Dictionary<string, NativePdfValueRange> trailer)
    {
        var entry = GetEntry(ReadReference(Required(trailer, "Encrypt")));
        if (entry.StreamNumber != 0) throw Invalid();
        var cursor = OpenEntry(entry);
        var fields = cursor.ReadDictionary();
        cursor.ExpectKeyword("endobj"u8);
        if (!cursor.AtEnd || ReadName(Required(fields, "Filter")) != "Standard" || fields.ContainsKey("SubFilter")) throw Invalid();

        int version = ReadInteger(Required(fields, "V")), revision = ReadInteger(Required(fields, "R"));
        bool legacyRc4 = (version, revision) is (1, 2) or (2, 3);
        bool aes128 = version == 4 && revision == 4;
        if (!legacyRc4 && !aes128 && (version != 5 || revision is not (5 or 6))) throw Invalid();
        int keyLength;
        if (legacyRc4)
        {
            int bits = fields.TryGetValue("Length", out var declared) ? ReadInteger(declared) : 40;
            if (bits is < 40 or > 128 || bits % 8 != 0 || revision == 2 && bits != 40 ||
                fields.ContainsKey("CF") || fields.ContainsKey("StmF") || fields.ContainsKey("StrF") ||
                fields.ContainsKey("EFF")) throw Invalid();
            keyLength = bits / 8;
        }
        else
        {
            keyLength = aes128 ? 16 : 32;
            if (ReadInteger(Required(fields, "Length")) != keyLength * 8) throw Invalid();

            string filterName = ReadName(Required(fields, "StmF"));
            if (filterName == "Identity" || ReadName(Required(fields, "StrF")) != filterName ||
                fields.TryGetValue("EFF", out var embeddedFilter) && ReadName(embeddedFilter) != filterName)
                throw Invalid();
            var filters = ReadDirectDictionary(Required(fields, "CF"));
            var filter = ReadDirectDictionary(Required(filters, filterName));
            if (filters.Count != 1 || ReadName(Required(filter, "CFM")) != (aes128 ? "AESV2" : "AESV3") ||
                filter.TryGetValue("Length", out var length) && ReadInteger(length) != keyLength ||
                filter.TryGetValue("AuthEvent", out var authEvent) && ReadName(authEvent) != "DocOpen")
                throw Invalid();
        }

        int permissions = ReadInteger(Required(fields, "P"));
        bool encryptMetadata = true;
        if (fields.TryGetValue("EncryptMetadata", out var metadata))
        {
            var value = CursorFor(metadata);
            encryptMetadata = value.TryKeyword("true"u8);
            if (!encryptMetadata) value.ExpectKeyword("false"u8);
            if (!value.AtEnd || legacyRc4 && !encryptMetadata) throw Invalid();
        }

        var ids = CursorFor(Required(trailer, "ID"));
        ids.OpenArray();
        byte[] firstId = ReadProtectionId(ref ids);
        _ = ReadProtectionId(ref ids);
        if (!ids.TryCloseArray() || !ids.AtEnd) throw Invalid();

        bool modern = revision >= 5;
        int verificationLength = modern ? 48 : 32;
        var owner = ReadProtectionString(Required(fields, "O"), verificationLength);
        var user = ReadProtectionString(Required(fields, "U"), verificationLength);
        var password = _protectedPassword.GetValueOrDefault().Span;
        bool checkOwner = _protectedPassword.HasValue;
        Span<byte> encodedPassword = stackalloc byte[modern ? NativePdfStandardSecurity.ModernPasswordLimit : 32];
        try
        {
            if (!NativePdfSaslPrep.TryEncode(password, allowUnicode: modern, encodedPassword, out int count)) throw Invalid();
            var prepared = encodedPassword[..count];
            if (!modern)
                _protectedSecurity = NativePdfStandardSecurity.OpenLegacy(revision, keyLength, prepared, owner, user, permissions,
                    firstId, encryptMetadata, checkOwner);
            else
            {
                var ownerKey = ReadProtectionString(Required(fields, "OE"), 32);
                var userKey = ReadProtectionString(Required(fields, "UE"), 32);
                var flags = ReadProtectionString(Required(fields, "Perms"), 16);
                _protectedSecurity = NativePdfStandardSecurity.OpenAes256(revision, prepared, owner, user,
                    ownerKey, userKey, flags, permissions, encryptMetadata, checkOwner, _token);
            }
        }
        finally { CryptographicOperations.ZeroMemory(encodedPassword); }
        _encryptionObject = entry.Number;
    }

    private Dictionary<string, NativePdfValueRange> ReadDirectDictionary(NativePdfValueRange range)
    {
        var cursor = CursorFor(range);
        var dictionary = cursor.ReadDictionary();
        return cursor.AtEnd ? dictionary : throw Invalid();
    }

    private byte[] ReadProtectionId(ref NativePdfStructureCursor cursor)
    {
        cursor.SkipTrivia();
        int start = cursor.Position;
        cursor.SkipValue();
        return ReadProtectionString(new(start, cursor.Position));
    }

    private byte[] ReadProtectionString(NativePdfValueRange range, int? expectedLength = null)
    {
        var encoded = _input.Span[range.Start..range.End];
        if (encoded.Length > 1024) throw Invalid();
        Span<byte> decoded = stackalloc byte[encoded.Length];
        int count = NativePdfStringBytes.Decode(encoded, decoded);
        if (count == 0 || expectedLength is { } length && count != length) throw Invalid();
        return decoded[..count].ToArray();
    }

    private Action<NativePdfValueRange>? ProtectedStringValidator(XrefEntry entry)
    {
        if (_protectedSecurity is not { } security || entry.Number == _encryptionObject || entry.StreamNumber != 0 ||
            _structuralStreams.Contains(entry.Number)) return null;

        return range =>
        {
            var encoded = _input.Span[range.Start..range.End];
            byte[]? rental = null;
            Span<byte> decoded = encoded.Length <= 512 ? stackalloc byte[512] :
                (rental = ArrayPool<byte>.Shared.Rent(encoded.Length));
            try
            {
                int count = NativePdfStringBytes.Decode(encoded, decoded);
                security.ValidatePadding(decoded[..count], entry.Number, entry.Generation);
            }
            finally
            {
                if (rental is not null) ArrayPool<byte>.Shared.Return(rental, clearArray: true);
            }
        };
    }

    private void ValidateProtectedStream(XrefEntry entry, Dictionary<string, NativePdfValueRange> fields,
        NativePdfValueRange payload, string? objectType)
    {
        if (_protectedSecurity is not { } security || _structuralStreams.Contains(entry.Number)) return;
        ValidateProtectionFilters(fields);
        if (objectType != "Metadata" || security.EncryptMetadata)
            security.ValidatePadding(_input.Span[payload.Start..payload.End], entry.Number, entry.Generation);
    }
}
