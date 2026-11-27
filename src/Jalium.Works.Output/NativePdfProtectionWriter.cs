using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Jalium.Works.Output;

internal sealed partial class NativePdfStructure
{
    internal static bool TryWriteProtectedCopy(ReadOnlyMemory<byte> bytes, ReadOnlySpan<char> user, ReadOnlySpan<char> owner,
        bool aes256, int permissions, CancellationToken token, [NotNullWhen(true)] out byte[]? protectedBytes)
    {
        token.ThrowIfCancellationRequested();
        protectedBytes = null;
        int passwordLimit = aes256 ? NativePdfStandardSecurity.ModernPasswordLimit : 32;
        if (bytes.Length is < 20 or > MaximumBytes || user.Length > passwordLimit || owner.Length > passwordLimit ||
            owner.IsEmpty || user.SequenceEqual(owner))
            return false;

        Span<byte> userBytes = stackalloc byte[passwordLimit];
        Span<byte> ownerBytes = stackalloc byte[passwordLimit];
        try
        {
            if (!NativePdfSaslPrep.TryEncode(user, aes256, userBytes, out int userLength) ||
                !NativePdfSaslPrep.TryEncode(owner, aes256, ownerBytes, out int ownerLength)) return false;
            var source = new NativePdfStructure(bytes, token, allowPageUnits: true);
            _ = source.Read();
            if (source._signatureSensitive)
                throw new NotSupportedException("带签名或认证权限的 PDF 无法重写为加密副本。");
            protectedBytes = source.WriteProtectedCopy(userBytes[..userLength], ownerBytes[..ownerLength], aes256, permissions);
            return true;
        }
        catch (InvalidDataException) { return false; }
        catch (CryptographicException) { return false; }
        finally
        {
            CryptographicOperations.ZeroMemory(userBytes);
            CryptographicOperations.ZeroMemory(ownerBytes);
        }
    }

    private byte[] WriteProtectedCopy(ReadOnlySpan<byte> user, ReadOnlySpan<byte> owner, bool aes256, int permissions)
    {
        var trailer = _trailer!;
        if (HasObjectStreamCollections || trailer.Keys.Any(key => key is not ("Size" or "Root" or "Info" or "ID" or "Prev")))
            throw Invalid();
        var root = ReadReference(Required(trailer, "Root"));
        var catalog = GetPageObject(root);
        if (catalog.ContainsKey("Extensions")) throw Invalid();
        if (catalog.TryGetValue("AcroForm", out var form)) VerifyProtectionForm(form);
        int size = ReadInteger(Required(trailer, "Size"));
        var originalInfo = ReadCompositionInfo();
        if (size >= MaximumObjects - (originalInfo is { Reference: null } ? 1 : 0)) throw Invalid();
        if (owner.IsEmpty || owner.SequenceEqual(user))
            throw new ArgumentException("所有者口令经过 PDF 规范化后必须非空，并与查看口令不同。", "ownerPassword");
        string id = ReadPermanentFileId() ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        string currentId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        string dictionary;
        using var security = aes256
            ? NativePdfStandardSecurity.CreateAes256(user, owner, permissions, _token, out dictionary)
            : NativePdfStandardSecurity.CreateAes128(user, owner, permissions, Convert.FromHexString(id), out dictionary);
        using var output = new MemoryStream();
        var writer = new NativePdfObjects(output, _token, MaximumBytes);
        for (int number = 1; number < size; number++)
            writer.Reserve(_entries.TryGetValue(number, out var entry) && entry.InUse ? entry.Generation : 0);
        int encryption = writer.Reserve();
        int info = originalInfo?.Reference?.Object ?? 0;
        if (originalInfo is { Reference: null }) info = writer.Reserve();
        string originalVersion = Encoding.ASCII.GetString(HeaderVersion);
        writer.Begin(aes256 ? "2.0" : string.CompareOrdinal(originalVersion, "1.6") < 0 ? "1.6" : originalVersion);

        var strings = new List<NativePdfValueRange>();
        var references = _structuralStreams.Count == 0 ? null : new List<NativePdfReferenceOccurrence>();
        var body = new ArrayBufferWriter<byte>();
        if (originalInfo is { Reference: null } direct)
        {
            var cursor = CursorFor(direct.Body);
            _ = cursor.ReadDictionary(references, strings.Add);
            ValidateProtectedReferences(references);
            WriteEncryptedObjectBody(body, strings, direct.Body, null, 0, info, 0, security);
            writer.RawObject(info, body.WrittenSpan);
        }
        foreach (var entry in _entries.Values)
        {
            if (!entry.InUse || _structuralStreams.Contains(entry.Number)) continue;
            _token.ThrowIfCancellationRequested();
            strings.Clear();
            references?.Clear();
            var cursor = OpenEntry(entry);
            cursor.SkipTrivia();
            int start = cursor.Position;
            NativePdfValueRange? length = null;
            byte[]? stream = null;
            if (cursor.AtDictionary)
            {
                var fields = cursor.ReadDictionary(references, strings.Add);
                int end = cursor.Position;
                if (cursor.TryKeyword("stream"u8))
                {
                    ValidateProtectionFilters(fields);
                    length = Required(fields, "Length");
                    var payload = cursor.ReadStreamRange(ReadStreamLength(length.Value));
                    stream = security.EncryptPayload(_input.Span[payload.Start..payload.End], entry.Number, entry.Generation);
                }
                WriteEncryptedObjectBody(body, strings, new(start, end), length, stream?.Length ?? 0,
                    entry.Number, entry.Generation, security);
            }
            else
            {
                cursor.SkipValue(references: references, onString: strings.Add);
                WriteEncryptedObjectBody(body, strings, new(start, cursor.Position), null, 0, entry.Number, entry.Generation, security);
            }
            ValidateProtectedReferences(references);
            writer.RawObject(entry.Number, body.WrittenSpan, stream, stream is not null);
        }
        writer.Object(encryption, dictionary);
        writer.Finish(root.Object, info, id, currentId, allowFreeEntries: true, encryption: encryption);
        return output.ToArray();
    }

    private void VerifyProtectionForm(NativePdfValueRange form)
    {
        try
        {
            VerifyExcerptForm(form, dynamicXfaStreams: null);
            foreach (var page in _pageReferences)
                if (GetPageObject(page).TryGetValue("Annots", out var annotations)) VerifyOmittedAnnotations(annotations);
        }
        catch (NotSupportedException)
        {
            // The compatibility reader determines whether signature flags or values block encryption.
            throw Invalid();
        }
    }

    private void ValidateProtectedReferences(List<NativePdfReferenceOccurrence>? references)
    {
        if (references?.Any(reference => _structuralStreams.Contains(reference.Reference.Object)) == true) throw Invalid();
    }

    private void ValidateProtectionFilters(Dictionary<string, NativePdfValueRange> fields)
    {
        if (fields.ContainsKey("F") || fields.ContainsKey("FFilter") || fields.ContainsKey("FDecodeParms")) throw Invalid();
        if (!fields.TryGetValue("Filter", out var filter)) return;
        var cursor = OpenPageValue(filter, out bool indirect);
        if (!cursor.TryKeyword("null"u8))
        {
            if (cursor.Next == '[')
            {
                cursor.OpenArray();
                while (!cursor.TryCloseArray())
                    if (ReadStreamFilterName(ref cursor) == "Crypt") throw Invalid();
            }
            else if (cursor.ReadName() == "Crypt") throw Invalid();
        }
        FinishPageValue(ref cursor, indirect);
    }

    private void WriteEncryptedObjectBody(ArrayBufferWriter<byte> buffer, List<NativePdfValueRange> strings,
        NativePdfValueRange body, NativePdfValueRange? length, int cipherLength, int number, int generation, NativePdfStandardSecurity security)
    {
        buffer.Clear();
        int position = body.Start;
        if (length is { } field)
        {
            int index = strings.FindIndex(item => item.Start >= field.Start);
            if (index < 0) strings.Add(field);
            else strings.Insert(index, field);
        }
        foreach (var range in strings)
        {
            _token.ThrowIfCancellationRequested();
            if (range.Start < position || range.End > body.End) throw Invalid();
            WritePdfSyntaxWithoutComments(buffer, _input.Span[position..range.Start]);
            if (range == length)
                buffer.Write(Encoding.ASCII.GetBytes(cipherLength.ToString(CultureInfo.InvariantCulture)));
            else
                WriteEncryptedString(buffer, _input.Span[range.Start..range.End], number, generation, security);
            position = range.End;
        }
        WritePdfSyntaxWithoutComments(buffer, _input.Span[position..body.End]);
    }

    private static void WritePdfSyntaxWithoutComments(ArrayBufferWriter<byte> buffer, ReadOnlySpan<byte> syntax)
    {
        int marker;
        while ((marker = syntax.IndexOf((byte)'%')) >= 0)
        {
            buffer.Write(syntax[..marker]);
            int lineEnd = syntax[marker..].IndexOfAny((byte)'\r', (byte)'\n');
            if (lineEnd < 0) return;
            syntax = syntax[(marker + lineEnd)..];
        }
        buffer.Write(syntax);
    }

    private static void WriteEncryptedString(ArrayBufferWriter<byte> buffer, ReadOnlySpan<byte> raw,
        int number, int generation, NativePdfStandardSecurity security)
    {
        byte[]? rental = null;
        Span<byte> plain = raw.Length <= 512 ? stackalloc byte[512] : (rental = ArrayPool<byte>.Shared.Rent(raw.Length));
        try
        {
            int count = NativePdfStringBytes.Decode(raw, plain);
            byte[] cipher = security.EncryptPayload(plain[..count], number, generation);
            if (2 * cipher.Length + 2 > NativePdfStructureCursor.MaximumTokenBytes) throw Invalid();
            buffer.Write("<"u8);
            var text = buffer.GetSpan(2 * cipher.Length);
            if (!Convert.TryToHexString(cipher, text, out int written)) throw Invalid();
            buffer.Advance(written);
            buffer.Write(">"u8);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            if (rental is not null) ArrayPool<byte>.Shared.Return(rental);
        }
    }
}
