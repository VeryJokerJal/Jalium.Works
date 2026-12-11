using System.Collections.Immutable;
using System.Runtime.CompilerServices;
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
                var access = OpenManaged(bytes, secret, token, revision) ?? OpenWithCompatibilityReader(bytes, secret, token, revision);
                transferred = access.Info.IsEncrypted;
                return access;
            }
            finally
            {
                if (!transferred && secret is not null) Array.Clear(secret);
            }
        });
    }

    private static PdfReadAccess? OpenManaged(ImmutableArray<byte> bytes, char[]? password, CancellationToken token, long revision)
    {
        var input = bytes.AsMemory();
        if (NativePdfStructure.TryReadPageCount(input, out int count, token)) return Unprotected(bytes, count, revision);
        if (password is null)
        {
            if (NativePdfStructure.TryValidateProtectedInput(input, token)) throw PdfAccessException.RequiresPassword();
            return null;
        }
        if (!NativePdfStructure.TryOpenProtectedReader(input, password, token, out var document, out var metadata)) return null;
        try
        {
            var permissions = document.ProtectedPermissions;
            return new(bytes, password, new(permissions.IsOwner ? PdfAccessRole.Owner : PdfAccessRole.User, metadata.Pages.Length,
                permissions.MayExtract, permissions.MayPrint, permissions.MayPrintHighQuality, permissions.MayAnnotate,
                permissions.MayFillForms, permissions.MayModify, permissions.MayAssemble), revision);
        }
        finally { document.ClearProtectedState(); }
    }

    private static PdfReadAccess Unprotected(ImmutableArray<byte> bytes, int count, long revision) =>
        new(bytes, [], new(PdfAccessRole.Unprotected, count, true, true, true, true, true, true, true), revision);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PdfReadAccess OpenWithCompatibilityReader(ImmutableArray<byte> bytes, char[]? password,
        CancellationToken token, long revision)
    {
        using var stream = new MemoryStream(ImmutableCollectionsMarshal.AsArray(bytes)!, writable: false);
        bool asked = false;
        string? supplied = password is null ? null : new string(password);
        PdfDocument? file;
        try
        {
            file = PdfFileReader.Open(stream, supplied, PdfDocumentOpenMode.Import,
                args => { asked = true; args.Abort = true; });
        }
        catch (PdfReaderException) when (asked)
        {
            throw password is null ? PdfAccessException.RequiresPassword() : PdfAccessException.RejectedPassword();
        }
        catch (Exception error) when (error is NotSupportedException or CryptographicException)
        {
            throw PdfAccessException.Unsupported();
        }
        using (file)
        {
            token.ThrowIfCancellationRequested();
            if (asked || file is null)
                throw password is null ? PdfAccessException.RequiresPassword() : PdfAccessException.RejectedPassword();
            if (!PdfInputSecurity.IsEncrypted(file)) return Unprotected(bytes, file.PageCount, revision);
            if (password is null) throw PdfAccessException.RequiresPassword();
            bool owner = CanOpenAsOwner(bytes, supplied!);
            var settings = file.SecuritySettings;
            return new(bytes, password, new(owner ? PdfAccessRole.Owner : PdfAccessRole.User, file.PageCount,
                owner || settings.PermitExtractContent, owner || settings.PermitPrint,
                owner || (settings.PermitPrint && settings.PermitFullQualityPrint),
                owner || settings.PermitAnnotations, owner || settings.PermitAnnotations || settings.PermitFormsFill,
                owner || settings.PermitModifyDocument, owner || settings.PermitAssembleDocument), revision);
        }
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
        => WithPassword(password => DocumentOutput.ReadPdfTextCoreAsync(_bytes, pageNumber, cancellationToken, password), forText: true);

    public Task<ImmutableArray<PdfSearchHit>> FindTextAsync(string query, CancellationToken cancellationToken = default)
        => WithPassword(password => DocumentOutput.FindPdfCoreAsync(_bytes, query, cancellationToken, password), forText: true);

    public Task<PdfTextSearchReport> SearchTextAsync(string query, CancellationToken cancellationToken = default)
        => WithPassword(password => DocumentOutput.SearchPdfTextCoreAsync(_bytes, query, cancellationToken, password), forText: true);

    /// <summary>Reads selectable native text and visible geometry from a one-based page of this authorized revision.</summary>
    public Task<PdfTextPage> ReadTextPageAsync(int pageNumber, CancellationToken cancellationToken = default)
    {
        if (pageNumber < 1 || pageNumber > Info.PageCount) throw new ArgumentOutOfRangeException(nameof(pageNumber));
        cancellationToken.ThrowIfCancellationRequested();
        return WithPassword(password => DocumentOutput.ReadPdfTextPageCoreAsync(_bytes, _revision, pageNumber,
            cancellationToken, password), forText: true);
    }

    internal Task<PdfTextPage> ReadTextPageAsync(ImmutableArray<byte> bytes, long revision, int pageNumber,
        CancellationToken token)
    {
        if (_bytes != bytes || _revision != revision)
            throw new Jalium.Works.Engine.EditConflictException("授权与要读取的 PDF 修订不匹配。");
        try { return ReadTextPageAsync(pageNumber, token); }
        catch (ObjectDisposedException) { throw PdfAccessException.RequiresPassword(); }
    }

    /// <summary>Recovers editable paragraphs using this revision's text extraction permission.</summary>
    public Task<PdfTextRecoveryResult> RecoverTextAsync(PdfTextRecoveryOptions? options = null, IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
        => WithPassword(password => DocumentOutput.RecoverPdfTextCoreAsync(_bytes, _revision, options, progress,
            cancellationToken, password), forText: true);

    /// <summary>Reads the visible navigation links on a one-based page of this authorized revision.</summary>
    public Task<ImmutableArray<PdfPageLink>> ReadPageLinksAsync(int pageNumber, CancellationToken cancellationToken = default)
    {
        if (pageNumber < 1 || pageNumber > Info.PageCount) throw new ArgumentOutOfRangeException(nameof(pageNumber));
        return WithPassword(password => PdfPageLinkReader.ReadAsync(_bytes, pageNumber, password, cancellationToken));
    }

    private Task<T> WithPassword<T>(Func<ReadOnlyMemory<char>?, Task<T>> operation, bool forText = false)
    {
        char[]? copy;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_password is null, this);
            if (forText && !Info.MayExtract) throw PdfAccessException.DeniedExtraction();
            copy = Info.IsEncrypted ? (char[])_password.Clone() : null;
        }
        return copy is null ? operation(null) : RunWithPassword(copy);

        async Task<T> RunWithPassword(char[] password)
        {
            try { return await operation(password.AsMemory()).ConfigureAwait(false); }
            finally { Array.Clear(password); }
        }
    }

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

    internal string? ReadPageRasterPassword(ImmutableArray<byte> bytes, long revision)
    {
        if (_bytes != bytes || _revision != revision)
            throw new Jalium.Works.Engine.EditConflictException("授权与要导出的 PDF 修订不匹配。");
        lock (_gate)
        {
            if (_password is null) throw PdfAccessException.RequiresPassword();
            if (!Info.MayExtract)
                throw new PdfAccessException(PdfAccessError.PermissionDenied, "当前 PDF 权限禁止导出页面图像。");
            return Info.IsEncrypted ? new string(_password) : null;
        }
    }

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
