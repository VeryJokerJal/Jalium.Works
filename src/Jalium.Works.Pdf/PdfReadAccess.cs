using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Jalium.Works.Output;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using PdfFileReader = PdfSharp.Pdf.IO.PdfReader;

namespace Jalium.Works.Pdf;

public enum PdfAccessRole { Unprotected, User, Owner }

/// <summary>Effective permissions for the authenticated PDF and page count obtained after authorization.</summary>
public sealed record PdfAccessInfo(PdfAccessRole Role, int PageCount, bool MayExtract, bool MayPrint,
    bool MayPrintHighQuality, bool MayAnnotate, bool MayFillForms, bool MayModify, bool MayAssemble)
{
    public bool IsEncrypted => Role != PdfAccessRole.Unprotected;
}

/// <summary>A read-only authorization for the exact encrypted PDF revision. Dispose it when the document closes.</summary>
public sealed class PdfReadAccess : IDisposable
{
    private readonly object _gate = new();
    private readonly ImmutableArray<byte> _bytes;
    private readonly long _revision;
    private char[]? _password;

    public PdfAccessInfo Info { get; }

    private PdfReadAccess(ImmutableArray<byte> bytes, char[] password, PdfAccessInfo info, long revision)
    {
        _bytes = bytes;
        _password = password;
        Info = info;
        _revision = revision;
    }

    internal static Task<PdfReadAccess> OpenAsync(ImmutableArray<byte> bytes, ReadOnlyMemory<char>? password,
        CancellationToken token, long revision = 0)
    {
        if (bytes.IsDefaultOrEmpty || bytes.Length > PdfPageComposer.MaximumBytes)
            throw new InvalidDataException("输入无效或超过 PDF 文件预算。");
        if (password is { Length: > 1024 })
            throw new ArgumentException("PDF 口令超过长度预算。", nameof(password));
        token.ThrowIfCancellationRequested();
        char[]? secret = password?.ToArray();
        return Task.Run(() =>
        {
            bool transferred = false;
            try
            {
                token.ThrowIfCancellationRequested();
                using var stream = new MemoryStream(ImmutableCollectionsMarshal.AsArray(bytes)!, writable: false);
                bool asked = false;
                string? supplied = secret is null ? null : new string(secret);
                PdfDocument? file;
                try
                {
                    file = PdfFileReader.Open(stream, supplied, PdfDocumentOpenMode.Import,
                        args => { asked = true; args.Abort = true; });
                }
                catch (PdfReaderException) when (asked)
                {
                    throw secret is null ? PdfAccessException.RequiresPassword() : PdfAccessException.RejectedPassword();
                }
                catch (Exception error) when (error is NotSupportedException or CryptographicException)
                {
                    throw PdfAccessException.Unsupported();
                }
                using (file)
                {
                    token.ThrowIfCancellationRequested();
                    if (asked || file is null)
                        throw secret is null ? PdfAccessException.RequiresPassword() : PdfAccessException.RejectedPassword();
                    bool encrypted = PdfInputSecurity.IsEncrypted(file);
                    if (encrypted && secret is null)
                        throw PdfAccessException.RequiresPassword();
                    if (!encrypted)
                        return new PdfReadAccess(bytes, [], new(PdfAccessRole.Unprotected, file.PageCount, true, true, true,
                            true, true, true, true), revision);
                    bool owner = CanOpenAsOwner(bytes, supplied!);
                    var settings = file.SecuritySettings;
                    var access = new PdfReadAccess(bytes, secret!, new(owner ? PdfAccessRole.Owner : PdfAccessRole.User, file.PageCount,
                        owner || settings.PermitExtractContent, owner || settings.PermitPrint,
                        owner || (settings.PermitPrint && settings.PermitFullQualityPrint),
                        owner || settings.PermitAnnotations, owner || settings.PermitAnnotations || settings.PermitFormsFill,
                        owner || settings.PermitModifyDocument, owner || settings.PermitAssembleDocument), revision);
                    transferred = true;
                    return access;
                }
            }
            finally
            {
                if (!transferred && secret is not null) Array.Clear(secret);
            }
        });
    }

    internal static bool CanOpenAsOwner(ImmutableArray<byte> bytes, string password)
    {
        // Import accepts either credential. The library's public Modify opening mode authenticates
        // the owner credential. This proof never saves or retains the reopened document.
        using var stream = new MemoryStream(ImmutableCollectionsMarshal.AsArray(bytes)!, writable: false);
        bool rejected = false;
        try
        {
            using var document = PdfFileReader.Open(stream, password, PdfDocumentOpenMode.Modify,
                args => { rejected = true; args.Abort = true; });
            return !rejected && document is not null && PdfInputSecurity.IsEncrypted(document);
        }
        catch (Exception error) when (error is PdfReaderException or NotSupportedException or InvalidOperationException)
        {
            return false;
        }
    }

    public Task<string> ReadPageTextAsync(int pageNumber, CancellationToken cancellationToken = default)
        => DocumentOutput.ReadPdfTextCoreAsync(_bytes, pageNumber, ReadPassword(forText: true), cancellationToken);

    public Task<ImmutableArray<PdfSearchHit>> FindTextAsync(string query, CancellationToken cancellationToken = default)
        => DocumentOutput.FindPdfCoreAsync(_bytes, query, ReadPassword(forText: true), cancellationToken);

    public Task<PdfTextSearchReport> SearchTextAsync(string query, CancellationToken cancellationToken = default)
        => DocumentOutput.SearchPdfTextCoreAsync(_bytes, query, ReadPassword(forText: true), cancellationToken);

    /// <summary>Recovers editable paragraphs using this revision's text extraction permission.</summary>
    public Task<PdfTextRecoveryResult> RecoverTextAsync(PdfTextRecoveryOptions? options = null, IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
        => DocumentOutput.RecoverPdfTextCoreAsync(_bytes, _revision, options, ReadPassword(forText: true), progress, cancellationToken);

#if WINDOWS
    /// <summary>Recognizes a one-based page using the permissions granted by this authorization.</summary>
    public async Task<PdfOcrPage> RecognizePageAsync(int pageNumber, string? languageTag = null,
        PdfOcrRotation rotation = PdfOcrRotation.None, CancellationToken cancellationToken = default)
    {
        var password = ReadPassword(forText: true);
        if (pageNumber < 1 || pageNumber > Info.PageCount) throw new ArgumentOutOfRangeException(nameof(pageNumber));
        using var pages = await FixedPdfPages.OpenAsync(_bytes, password, false, cancellationToken).ConfigureAwait(false);
        var result = await WindowsPdfOcr.RecognizeAsync(pages, pageNumber, languageTag, rotation, cancellationToken).ConfigureAwait(false);
        return result with { SourceSha256 = PdfOcrLayer.Fingerprint(_bytes) };
    }
#endif

    internal string? ReadPassword(bool forText = false)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_password is null, this);
            if (forText && !Info.MayExtract) throw PdfAccessException.DeniedExtraction();
            return Info.IsEncrypted ? new string(_password) : null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_password is not { } secret) return;
            Array.Clear(secret);
            _password = null;
        }
        GC.SuppressFinalize(this);
    }
}
