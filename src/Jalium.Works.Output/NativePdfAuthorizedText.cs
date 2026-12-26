using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;

namespace Jalium.Works.Output;

internal sealed partial class NativePdfStructure
{
    private List<byte[]>? _sensitiveTextBuffers;

    internal static NativePdfTextSearchPage ReadSelectionPage(ReadOnlyMemory<byte> bytes, int pageNumber,
        CancellationToken token, ReadOnlyMemory<char>? password)
    {
        token.ThrowIfCancellationRequested();
        if (bytes.Length is < 20 or > MaximumBytes) throw Invalid();
        if (password is { } secret)
        {
            if (!TryOpenProtectedReader(bytes, secret, token, out var reader, out var metadata))
                throw PdfAccessException.Unsupported();
            try
            {
                reader.RequireTextExtractionPermission();
                return reader.ReadDocumentSelectionPage(metadata, pageNumber);
            }
            finally { reader.ClearAuthorizedTextState(); }
        }
        var document = new NativePdfStructure(bytes, token, allowPageUnits: true);
        return document.ReadDocumentSelectionPage(document.Read(), pageNumber);
    }

    private NativePdfTextSearchPage ReadDocumentSelectionPage(NativePdfMetadata metadata, int pageNumber)
    {
        if (pageNumber < 1 || pageNumber > metadata.Pages.Length) throw new ArgumentOutOfRangeException(nameof(pageNumber));
        int index = pageNumber - 1;
        var frame = metadata.Pages[index];
        return new(frame, ReadPositionedGlyphs(frame, index, NativePdfTextClipMode.Selection));
    }

    // Use the same clip and page geometry as the reader. The unprotected parser rejects encrypted trailers.
    internal static (int PageCount, IEnumerable<NativePdfTextSearchPage?> Pages) ReadSelectablePages(
        ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (bytes.Length is < 20 or > MaximumBytes) throw Invalid();
        var reader = new NativePdfStructure(bytes, token, allowPageUnits: true);
        var metadata = reader.Read();
        return (metadata.Pages.Length, Pages());

        IEnumerable<NativePdfTextSearchPage?> Pages()
        {
            for (int page = 1; page <= metadata.Pages.Length; page++)
            {
                token.ThrowIfCancellationRequested();
                NativePdfTextSearchPage? item;
                try { item = reader.ReadDocumentSelectionPage(metadata, page); }
                catch (Exception error) when (error is InvalidDataException or DecoderFallbackException or NotSupportedException)
                {
                    item = null;
                }
                yield return item;
            }
        }
    }

    internal static bool TryReadAuthorizedPageText(ReadOnlyMemory<byte> bytes, ReadOnlyMemory<char> password, int pageNumber,
        [NotNullWhen(true)] out string? text, CancellationToken token)
    {
        text = null;
        if (!TryOpenProtectedReader(bytes, password, token, out var reader, out var metadata)) return false;
        try
        {
            reader.RequireTextExtractionPermission();
            text = reader.ReadDocumentPageText(metadata, pageNumber);
            return true;
        }
        catch (Exception error) when (error is InvalidDataException or DecoderFallbackException or CryptographicException)
        {
            return false;
        }
        finally { reader.ClearAuthorizedTextState(); }
    }

    internal static bool TryReadAuthorizedSearchPages(ReadOnlyMemory<byte> bytes, ReadOnlyMemory<char> password, int maximumPages,
        out ImmutableArray<NativePdfTextSearchPage> pages, CancellationToken token,
        NativePdfTextClipMode clipMode = NativePdfTextClipMode.Search)
    {
        pages = default;
        if (!TryOpenProtectedReader(bytes, password, token, out var reader, out var metadata)) return false;
        try
        {
            reader.RequireTextExtractionPermission();
            return reader.ReadDocumentPositionedPages(metadata, maximumPages, out pages, clipMode);
        }
        catch (Exception error) when (error is InvalidDataException or DecoderFallbackException or CryptographicException)
        {
            return false;
        }
        finally { reader.ClearAuthorizedTextState(); }
    }

    internal static bool TryReadAuthorizedRecoveryPages(ReadOnlyMemory<byte> bytes, ReadOnlyMemory<char> password,
        PdfTextRecoveryOptions? options, out (int SourcePageCount, int FirstPage, ImmutableArray<NativePdfRecoveryPage> Pages) result,
        out Dictionary<int, string> fonts, CancellationToken token, bool spatialOrder = false)
    {
        result = default;
        fonts = [];
        if (!TryOpenProtectedReader(bytes, password, token, out var reader, out var metadata)) return false;
        try
        {
            reader.RequireTextExtractionPermission();
            return reader.ReadDocumentRecoveryPages(metadata, options, out result, fonts, spatialOrder);
        }
        catch (Exception error) when (error is InvalidDataException or DecoderFallbackException or CryptographicException)
        {
            return false;
        }
        finally { reader.ClearAuthorizedTextState(); }
    }

    private void RequireTextExtractionPermission()
    {
        if (!ProtectedPermissions.MayExtract) throw PdfAccessException.DeniedExtraction();
    }

    private byte[] DecodeAuthorizedTextStream(NativePdfReference reference, ReadOnlyMemory<byte> encoded,
        Dictionary<string, NativePdfValueRange> fields, bool fontProgram)
    {
        if (_protectedSecurity is not { } security) return DecodeTextStream(encoded, fields, fontProgram);
        if (fields.TryGetValue("Type", out var type) && ReadName(type) == "Metadata" && !security.EncryptMetadata)
            throw Invalid();
        byte[] plaintext = security.DecryptPayload(encoded.Span, reference.Object, reference.Generation);
        try { return RetainSensitiveText(DecodeTextStream(plaintext, fields, fontProgram)); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private byte[] RetainSensitiveText(byte[] bytes)
    {
        if (_protectedSecurity is not null) (_sensitiveTextBuffers ??= []).Add(bytes);
        return bytes;
    }

    private void ClearSensitiveText(MemoryStream stream)
    {
        if (_protectedSecurity is not null)
            CryptographicOperations.ZeroMemory(stream.GetBuffer());
    }

    private void ClearAuthorizedTextState()
    {
        if (_sensitiveTextBuffers is { } buffers)
        {
            foreach (byte[] buffer in buffers)
                CryptographicOperations.ZeroMemory(buffer);
            buffers.Clear();
        }
        ClearProtectedState();
    }
}
