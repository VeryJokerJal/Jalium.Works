using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum DocumentFormat { Works, Text, Csv, Tsv, Docx, Xlsx, Pptx, Pdf, Potx, Ppsx, Pptm, Potm, Ppsm, Odp, Ppt, Xlsm, Xltx, Xltm, Docm, Dotx, Dotm, Odt, Ods, Rtf, Doc, Dot, Xls, Xlt, Html, Xlsb }
public enum CompatibilityImpact { Information, Limited, PotentialLoss }

/// <summary>Describes the file behind the current session, including its detected document format.</summary>
public sealed record DocumentSourceInfo(string? FileName, string? LocalPath, DocumentFormat? Format, bool IsReadOnly)
{
    public bool ExtensionMismatch => FileName is not null && Format is { } format &&
        DocumentStore.FindFormatForPath(FileName) != format;
}

internal sealed class UnrecognizedDocumentFormatException() : NotSupportedException("未识别到可打开的文档格式。");

/// <summary>Identifies a location in the editable model by slide, worksheet or paragraph.</summary>
public sealed record CompatibilityTarget(Guid ContainerId, Guid? ObjectId = null, string? Segment = null);

public sealed record CompatibilityNotice(string Code, string Location, CompatibilityImpact Impact, string Message)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<CompatibilityTarget> Targets { get; init; }

    public bool Equals(CompatibilityNotice? other) => other is not null &&
        Code == other.Code && Location == other.Location && Impact == other.Impact && Message == other.Message &&
        Targets.AsSpan().SequenceEqual(other.Targets.AsSpan());

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Code);
        hash.Add(Location);
        hash.Add(Impact);
        hash.Add(Message);
        foreach (var target in Targets.AsSpan()) hash.Add(target);
        return hash.ToHashCode();
    }
}
public sealed record SavePreview(DocumentFormat Format, ImmutableArray<CompatibilityNotice> Notices)
{
    public bool RequiresConfirmation => Notices.Any(notice => notice.Impact == CompatibilityImpact.PotentialLoss);
    public bool RequiresNewDestination { get; init; }
}

public sealed record SaveOptions(bool AllowLoss = false, bool Overwrite = false)
{
    /// <summary>Optional recovery file for the snapshot prepared before the destination is replaced.</summary>
    public string? RecoveryPath { get; init; }

    /// <summary>An approved plan for the same captured revision and destination.</summary>
    public SavePreflight? Preflight { get; init; }

    internal string? PlaintextRecoveryPath { get; init; }
}

public sealed class CompatibilityException(SavePreview preview) : InvalidOperationException("保存前需确认以下格式差异。")
{
    public SavePreview Preview { get; } = preview;
}

internal sealed record SourceFile(DocumentFormat Format, string Digest, OfficeDocument Original, bool FromExternal,
    ImmutableArray<byte> DetachedBytes = default, int? NativeVersion = null, WorksheetTabSelection? StoredTabs = null,
    ImmutableDictionary<Guid, WorksheetSplitView>? StoredSplits = null, WorkbookWindowChanges? StoredWindows = null,
    WorkbookPackageLayout? WorkbookLayout = null, WordPackageLayout? WordLayout = null,
    PresentationPackageLayout? PresentationLayout = null, XlsbWorkbookSource? XlsbLayout = null,
    bool HasPresentationSignature = false, string? InputName = null);

internal readonly record struct WorkbookSaveView(WorksheetTabSelection? Tabs, ImmutableDictionary<Guid, WorksheetSplitView> Splits,
    WorkbookWindowChanges? Windows = null);

public sealed record WriteReceipt(long Revision, DocumentFormat Format, string Sha256, long ByteLength,
    bool SourceCommitted, SavePreview Preview);

public sealed record RecoveryRecord(
    int SchemaVersion, DateTimeOffset SavedAt, string? OriginalPath, string Title, long Revision, OfficeDocument Document)
{
    internal PreparedSave? Prepared { get; init; }
}

public static partial class DocumentStore
{
    public const int SchemaVersion = 2;
    internal const int MaximumFileBytes = 96 * 1024 * 1024;
    private static readonly byte[] PackageMarker = "JALIUM-WORKS\n"u8.ToArray();
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly SemaphoreSlim[] DestinationGates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public static string Extension(DocumentFormat format) => format switch
    {
        DocumentFormat.Works => ".jwork", DocumentFormat.Text => ".txt", DocumentFormat.Csv => ".csv",
        DocumentFormat.Tsv => ".tsv", DocumentFormat.Docx => ".docx", DocumentFormat.Xlsx => ".xlsx",
        DocumentFormat.Docm => ".docm", DocumentFormat.Dotx => ".dotx", DocumentFormat.Dotm => ".dotm", DocumentFormat.Odt => ".odt",
        DocumentFormat.Xlsm => ".xlsm", DocumentFormat.Xltx => ".xltx", DocumentFormat.Xltm => ".xltm", DocumentFormat.Ods => ".ods",
        DocumentFormat.Rtf => ".rtf", DocumentFormat.Doc => ".doc", DocumentFormat.Dot => ".dot", DocumentFormat.Html => ".html",
        DocumentFormat.Xls => ".xls", DocumentFormat.Xlt => ".xlt", DocumentFormat.Xlsb => ".xlsb",
        DocumentFormat.Pptx => ".pptx", DocumentFormat.Potx => ".potx", DocumentFormat.Ppsx => ".ppsx",
        DocumentFormat.Pptm => ".pptm", DocumentFormat.Potm => ".potm", DocumentFormat.Ppsm => ".ppsm",
        DocumentFormat.Odp => ".odp", DocumentFormat.Ppt => ".ppt", DocumentFormat.Pdf => ".pdf",
        _ => throw new ArgumentOutOfRangeException(nameof(format))
    };

    public static DocumentFormat DefaultFormat(DocumentKind kind) => kind switch
    {
        DocumentKind.Text => DocumentFormat.Docx, DocumentKind.Workbook => DocumentFormat.Xlsx,
        DocumentKind.Presentation => DocumentFormat.Pptx, DocumentKind.Pdf => DocumentFormat.Pdf,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static DocumentFormat FormatForPath(string path) => FindFormatForPath(path)
        ?? throw new NotSupportedException(UnsupportedSaveExtension);

    internal static DocumentFormat? FindFormatForPath(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jwork" => DocumentFormat.Works, ".txt" => DocumentFormat.Text, ".csv" => DocumentFormat.Csv,
        ".tsv" => DocumentFormat.Tsv, ".docx" => DocumentFormat.Docx, ".xlsx" => DocumentFormat.Xlsx,
        ".docm" => DocumentFormat.Docm, ".dotx" => DocumentFormat.Dotx, ".dotm" => DocumentFormat.Dotm, ".odt" => DocumentFormat.Odt,
        ".xlsm" => DocumentFormat.Xlsm, ".xltx" => DocumentFormat.Xltx, ".xltm" => DocumentFormat.Xltm, ".ods" => DocumentFormat.Ods,
        ".rtf" => DocumentFormat.Rtf, ".doc" => DocumentFormat.Doc, ".dot" => DocumentFormat.Dot, ".html" or ".htm" => DocumentFormat.Html,
        ".xls" => DocumentFormat.Xls, ".xlt" => DocumentFormat.Xlt, ".xlsb" => DocumentFormat.Xlsb,
        ".pptx" => DocumentFormat.Pptx, ".potx" => DocumentFormat.Potx, ".ppsx" => DocumentFormat.Ppsx,
        ".pptm" => DocumentFormat.Pptm, ".potm" => DocumentFormat.Potm, ".ppsm" => DocumentFormat.Ppsm,
        ".odp" => DocumentFormat.Odp, ".ppt" => DocumentFormat.Ppt, ".pdf" => DocumentFormat.Pdf,
        _ => null
    };

    public static Task<DocumentSession> OpenAsync(string path, CancellationToken cancellationToken = default) =>
        OpenFileAsync(path, null, cancellationToken);

    public static Task<DocumentSession> OpenProtectedAsync(string path, string password, CancellationToken cancellationToken = default) =>
        OpenFileAsync(path, password ?? throw new ArgumentNullException(nameof(password)), cancellationToken);

    internal static async Task<DocumentSession> OpenFileAsync(string path, string? password, CancellationToken cancellationToken,
        bool readOnly = false, bool readOnlySlideShows = false)
    {
        var fullPath = Path.GetFullPath(path);
        var bytes = await ReadFileAsync(fullPath, cancellationToken).ConfigureAwait(false);
        var session = await Task.Run(() => OpenLoadedFile(fullPath, bytes, password, cancellationToken,
            forceReadOnly: readOnly, readOnlySlideShows: readOnlySlideShows), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return session;
    }

    private static DocumentSession OpenLoadedFile(string fullPath, byte[] bytes, string? password, CancellationToken token,
        string? digest = null, long revision = 0, bool forceReadOnly = false, bool readOnlySlideShows = false)
    {
        token.ThrowIfCancellationRequested();
        var (document, format, notices, foreign) = Read(bytes, fullPath, password, MaximumFileBytes, token,
            out int? nativeVersion, out var workbookLayout, out var wordLayout, out var presentationLayout,
            out var xlsbLayout, out var protection, localFile: true);
        bool readOnly = forceReadOnly || readOnlySlideShows && format is (DocumentFormat.Ppsx or DocumentFormat.Ppsm) ||
            document.Kind == DocumentKind.Pdf || new FileInfo(fullPath).IsReadOnly || xlsbLayout?.ReservedForWriting == true;
        return new DocumentSession(document, fullPath, new SourceFile(format, digest ?? Digest(bytes), document, foreign, NativeVersion: nativeVersion,
            WorkbookLayout: workbookLayout, WordLayout: wordLayout, PresentationLayout: presentationLayout, XlsbLayout: xlsbLayout),
            notices, readOnly, revision, cancellationToken: token, protection: protection);
    }

    public static Task<DocumentSession> OpenAsync(Stream input, string fileNameHint, bool readOnly = false,
        int maximumBytes = MaximumFileBytes, CancellationToken cancellationToken = default) =>
        OpenStreamAsync(input, fileNameHint, null, readOnly, maximumBytes, cancellationToken);

    public static Task<DocumentSession> OpenProtectedAsync(Stream input, string fileNameHint, string password, bool readOnly = false,
        int maximumBytes = MaximumFileBytes, CancellationToken cancellationToken = default) =>
        OpenStreamAsync(input, fileNameHint, password ?? throw new ArgumentNullException(nameof(password)), readOnly, maximumBytes, cancellationToken);

    private static async Task<DocumentSession> OpenStreamAsync(Stream input, string fileNameHint, string? password,
        bool readOnly, int maximumBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileNameHint);
        if (!input.CanRead)
            throw new ArgumentException("输入流需要可读。", nameof(input));
        if (maximumBytes is < 1 or > MaximumFileBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        cancellationToken.ThrowIfCancellationRequested();
        using var temporary = new MemoryStream();
        byte[] block = new byte[Math.Min(65536, maximumBytes + 1)];
        while (true)
        {
            // A stream may not support Length or seeking. One extra byte distinguishes exact fit from overflow.
            int remaining = maximumBytes - (int)temporary.Length;
            var request = block.AsMemory(0, Math.Min(block.Length, remaining + 1));
            cancellationToken.ThrowIfCancellationRequested();
            int count = await input.ReadAsync(request, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (count == 0) break;
            if (count > remaining)
                throw new InvalidDataException("输入文档超过读取预算。");
            if (temporary.Length + count > temporary.Capacity && temporary.Capacity > maximumBytes / 2)
                temporary.Capacity = maximumBytes;
            temporary.Write(block, 0, count);
        }
        byte[] bytes = temporary.Length == temporary.Capacity ? temporary.GetBuffer() : temporary.ToArray();
        var session = await Task.Run(() =>
        {
            var (document, format, notices, foreign) = Read(bytes, fileNameHint, password, maximumBytes, cancellationToken,
                out int? nativeVersion, out var workbookLayout, out var wordLayout, out var presentationLayout, out var xlsbLayout, out var protection);
            var detached = System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray(bytes);
            return new DocumentSession(document, source: new SourceFile(format, Digest(bytes), document, foreign, detached, nativeVersion,
                WorkbookLayout: workbookLayout, WordLayout: wordLayout, PresentationLayout: presentationLayout, XlsbLayout: xlsbLayout,
                InputName: Path.GetFileName(fileNameHint)),
                notices: notices, readOnly: readOnly || document.Kind == DocumentKind.Pdf || xlsbLayout?.ReservedForWriting == true,
                displayName: Path.GetFileNameWithoutExtension(fileNameHint), cancellationToken: cancellationToken, protection: protection);
        }, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return session;
    }

    public static SavePreview PreviewSave(DocumentSession session, string path)
    {
        var capture = session.Capture();
        var target = Path.GetFullPath(path);
        bool samePath = PathsEqual(target, capture.Path);
        if (NeedsNewNativeDestination(capture.Source, capture.Snapshot.Document, samePath)) return ProtectedLegacySave();
        var format = FindTargetFormat(target, capture.Path, capture.Source) ?? throw new NotSupportedException(UnsupportedSaveExtension);
        return PreviewCapturedSave(capture.Snapshot.Document, capture.Source, session.Notices, format, capture.View,
            capture.Protection, samePath, out _);
    }

    public static SavePreview PreviewSave(DocumentSession session, DocumentFormat format)
    {
        var capture = session.Capture();
        return PreviewCapturedSave(capture.Snapshot.Document, capture.Source, session.Notices, format, capture.View,
            capture.Protection, false, out _);
    }

    public static async Task<string> SaveAsync(DocumentSession session, string path, SaveOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var target = Path.GetFullPath(path);
        await SaveFileAsync(session, target, options, cancellationToken).ConfigureAwait(false);
        return target;
    }

    public static Task<WriteReceipt> SaveFileAsync(DocumentSession session, string path, SaveOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SaveFileAsync(session, path, options, null, cancellationToken);

    public static Task<WriteReceipt> SaveProtectedFileAsync(DocumentSession session, string path, string password,
        SaveOptions? options = null, CancellationToken cancellationToken = default) =>
        SaveFileAsync(session, path, options, password ?? throw new ArgumentNullException(nameof(password)), cancellationToken);

    private static async Task<WriteReceipt> SaveFileAsync(DocumentSession session, string path, SaveOptions? options,
        string? password, CancellationToken cancellationToken)
    {
        var target = Path.GetFullPath(path);
        options ??= new SaveOptions();
        await session.SaveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            session.EnsureActive();
            var capture = session.Capture();
            bool passwordRequested = password is not null;
            CheckPreflightBinding(options.Preflight, session, capture.Snapshot, target, passwordRequested);
            var assessment = AssessSave(session, capture, target, null, passwordRequested);
            var (preview, plan) = RequireSavePlan(assessment, options.Preflight, options.AllowLoss);
            bool samePath = assessment.Decision.IsOriginal;
            var format = preview.Format;
            var document = capture.Snapshot.Document;

            string? plaintextRecovery = null;
            if (options.PlaintextRecoveryPath is { } recoveryToRemove)
            {
                if (!passwordRequested)
                    throw new ArgumentException("只有设置打开密码时才能清理明文恢复副本。", nameof(options));
                plaintextRecovery = Path.GetFullPath(recoveryToRemove);
                if (PathsEqual(plaintextRecovery, target) || PathsEqual(plaintextRecovery, capture.Path))
                    throw new ArgumentException("恢复副本需要独立的文件位置。", nameof(options));
            }

            var protection = await PrepareProtectionAsync(capture.Protection, format, password, cancellationToken).ConfigureAwait(false);
            var (bytes, savedWordLayout, savedWorkbookLayout, savedPresentationLayout) = await EncodeAsync(document, capture.Path, capture.Source, format, capture.View, plan,
                    capture.Protection, protection, cancellationToken)
                .ConfigureAwait(false);
            string digest = Digest(bytes);
            bool keepOriginal = samePath && plan.ExactCopy && ReferenceEquals(capture.Protection, protection);
            if (!keepOriginal && protection is null && capture.Protection is null && options.RecoveryPath is { } recoveryPath &&
                document.Kind != DocumentKind.Pdf)
            {
                string journal = Path.GetFullPath(recoveryPath);
                if (PathsEqual(journal, target) || PathsEqual(journal, capture.Path))
                    throw new ArgumentException("恢复副本需要独立的文件位置。", nameof(options));
                await PrepareRecoveryAsync(journal, target, bytes.Length, digest, capture.Snapshot,
                    capture.Path, capture.View, cancellationToken).ConfigureAwait(false);
            }

            await WithDestinationAsync(target, async () =>
            {
                if (Directory.Exists(target))
                    throw new IOException("保存位置是文件夹，请选择文件名。");
                bool replace = File.Exists(target);
                if (!samePath && replace && !options.Overwrite)
                    throw new IOException("目标文件已存在。");
                Func<CancellationToken, Task>? verify = samePath && capture.Source is { } previous
                    ? token => AssertUnchangedAsync(target, previous, token)
                    : replace ? token => ProtectNativeDestinationAsync(target, token) : null;
                if (keepOriginal)
                {
                    if (verify is not null) await verify(cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    if (plaintextRecovery is { } recovery)
                    {
                        var verifyDestination = verify;
                        verify = async token =>
                        {
                            if (verifyDestination is not null) await verifyDestination(token).ConfigureAwait(false);
                            token.ThrowIfCancellationRequested();
                            File.Delete(recovery);
                        };
                    }
                    await AtomicFile.WriteVerifiedAsync(target, bytes, replace, verify, cancellationToken, digest).ConfigureAwait(false);
                }
            }, cancellationToken).ConfigureAwait(false);

            var layout = plan.KeepsSource
                ? plan.WorksheetEdits?.Layout ?? plan.Structure?.Layout ?? plan.Rename?.Layout ?? plan.Removal?.Layout ?? capture.Source?.WorkbookLayout
                : null;
            if (savedWorkbookLayout is not null)
                layout = savedWorkbookLayout;
            else if (layout is not null && plan.WorksheetEdits?.Cells is { } edits)
                layout = edits.SavedLayout(layout);
            session.MarkSaved(capture.Snapshot, target, new SourceFile(format, digest, document,
                plan.KeepsSource && capture.Source!.FromExternal, NativeVersion: format == DocumentFormat.Works
                    ? plan.ExactCopy ? capture.Source!.NativeVersion : SchemaVersion : null,
                StoredTabs: capture.View.Tabs, StoredSplits: capture.View.Splits, StoredWindows: capture.View.Windows, WorkbookLayout: layout,
                WordLayout: plan.KeepsSource ? savedWordLayout ?? capture.Source?.WordLayout : null,
                PresentationLayout: plan.KeepsSource ? savedPresentationLayout ?? capture.Source?.PresentationLayout : null,
                XlsbLayout: plan.KeepsSource ? capture.Source?.XlsbLayout : null,
                HasPresentationSignature: plan.ExactCopy && capture.Source?.HasPresentationSignature == true), protection);
            return new WriteReceipt(capture.Snapshot.Revision, format, digest, bytes.Length, true, preview);
        }
        finally
        {
            session.SaveGate.Release();
        }
    }

    public static Task<WriteReceipt> WriteCopyAsync(DocumentSession session, Stream output, DocumentFormat format,
        bool allowLoss = false, CancellationToken cancellationToken = default) =>
        WriteCopyAsync(session, output, format, allowLoss, null, false, null, cancellationToken);

    public static Task<WriteReceipt> WriteProtectedCopyAsync(DocumentSession session, Stream output, DocumentFormat format, string password,
        bool allowLoss = false, CancellationToken cancellationToken = default) =>
        WriteCopyAsync(session, output, format, allowLoss, null, false,
            password ?? throw new ArgumentNullException(nameof(password)), cancellationToken);

    internal static Task<WriteReceipt> WriteCompactPresentationCopyAsync(DocumentSession session, Stream output,
        DocumentFormat format, long? expectedRevision, bool allowLoss, CancellationToken token)
    {
        if (!format.IsPresentationPackage() && format != DocumentFormat.Works) throw new ArgumentOutOfRangeException(nameof(format));
        return WriteCopyAsync(session, output, format, allowLoss, expectedRevision, true, null, token);
    }

    private static async Task<WriteReceipt> WriteCopyAsync(DocumentSession session, Stream output, DocumentFormat? format,
        bool allowLoss, long? expectedRevision, bool compact, string? password, CancellationToken cancellationToken,
        SavePreflight? approval = null, bool markAsFinal = false)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!output.CanWrite)
            throw new ArgumentException("输出流需要可写。", nameof(output));
        var capture = session.Capture();
        bool passwordRequested = password is not null;
        CheckPreflightBinding(approval, session, capture.Snapshot, null, passwordRequested);
        if (expectedRevision is { } revision && revision != capture.Snapshot.Revision)
            throw new EditConflictException("文档已变化，请重新确认副本。");
        var document = markAsFinal ? FinalPresentation(session, capture.Snapshot, format!.Value, expectedRevision!.Value) :
            compact ? SlidePictureAssets.CompactCopy(capture.Snapshot.Document as PresentationDocument ??
            throw new InvalidOperationException("当前文档不是演示文稿。")) : capture.Snapshot.Document;
        var (preview, plan) = RequireSavePlan(AssessSave(session, capture, null, format, passwordRequested, document),
            approval, allowLoss);
        cancellationToken.ThrowIfCancellationRequested();
        var protection = await PrepareProtectionAsync(capture.Protection, preview.Format, password, cancellationToken).ConfigureAwait(false);
        var (bytes, _, _, _) = await EncodeAsync(document, capture.Path, capture.Source, preview.Format, capture.View, plan,
            capture.Protection, protection, cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        return new WriteReceipt(capture.Snapshot.Revision, preview.Format, Digest(bytes), bytes.Length, false, preview);
    }

    public static async Task WriteRecoveryAsync(string path, DocumentSession session, string title,
        CancellationToken cancellationToken = default)
    {
        var record = CaptureRecovery(session, title);
        if (record.Document.Kind != DocumentKind.Pdf)
            await WriteRecoveryAsync(path, record, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Captures a revision and its current saved-view metadata for deferred recovery writes.</summary>
    public static RecoveryRecord CaptureRecovery(DocumentSession session, string title)
    {
        var capture = session.Capture();
        if (capture.Protection is not null)
            throw new InvalidOperationException("受打开密码保护的 Office 文件不能写入明文恢复副本。");
        return new(RecoverySchemaVersion, DateTimeOffset.UtcNow, capture.Path, title, capture.Snapshot.Revision,
            WithSavedViews(capture.Snapshot.Document, capture.View));
    }

    public static async Task WriteRecoveryAsync(string path, RecoveryRecord record, CancellationToken cancellationToken = default)
    {
        var bytes = EncodeRecovery(record, cancellationToken);
        string target = Path.GetFullPath(path);
        await WithDestinationAsync(target, () =>
        {
            bool replace = File.Exists(target);
            return AtomicFile.WriteVerifiedAsync(target, bytes, replace, replace ? Verify : null, cancellationToken);
        }, cancellationToken).ConfigureAwait(false);

        async Task Verify(CancellationToken token)
        {
            var prior = ReadNativeRecovery(await ReadFileAsync(target, token).ConfigureAwait(false));
            DocumentValidation.Validate(prior.Document);
            if (prior.Document.Id != record.Document.Id || prior.Revision > record.Revision)
                throw new NativeSchemaException(NativeSchemaFailure.RecoveryConflict, "恢复位置包含其他文档或更高修订。原记录会保留。", prior.SchemaVersion);
        }
    }

    public static async Task<DocumentSession> RecoverAsync(string path, CancellationToken cancellationToken = default)
    {
        var bytes = await ReadFileAsync(path, cancellationToken).ConfigureAwait(false);
        return Recover(bytes, cancellationToken);
    }

    internal static byte[] EncodeRecovery(RecoveryRecord record, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.SchemaVersion is not (LegacySchemaVersion or RecoverySchemaVersion))
            throw new NativeSchemaException(NativeSchemaFailure.UnsupportedEnvelope, "恢复副本版本不受支持。", record.SchemaVersion);
        if (record.Revision < 0 || record.Document is null || record.Title is null || record.SavedAt == default)
            throw UnrecognizedContent(record.SchemaVersion);
        token.ThrowIfCancellationRequested();
        DocumentValidation.Validate(record.Document);
        var envelope = new CurrentRecoveryPackage(RecoverySchemaVersion, ModelSchemaVersion, record.SavedAt,
            record.OriginalPath, record.Title, record.Revision, record.Document, record.Prepared);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, StrictNativeJson.CurrentRecoveryPackage);
        if (bytes.Length > MaximumFileBytes) throw new InvalidDataException("恢复副本超过当前 96 MB 写入预算。");
        return bytes;
    }

    internal static DocumentSession Recover(byte[] bytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var recovered = ReadNativeRecovery(bytes);
        return new DocumentSession(recovered.Document, revision: recovered.Revision, recovered: true, displayName: recovered.Title);
    }

    private static DocumentFormat? FindTargetFormat(string path, string? originalPath, SourceFile? source)
        => source is not null && PathsEqual(path, originalPath) ? source.Format : FindFormatForPath(path);

    private static SavePreview ProtectBinaryWorkbookSource(SavePreview preview, SourceFile? source, bool samePath) =>
        preview.Format.IsBinaryWorkbook() && samePath && source is { FromExternal: true } && preview.RequiresConfirmation
            ? preview with { RequiresNewDestination = true } : preview;

    private static bool CanReuseOriginal(OfficeDocument document, SourceFile? source, DocumentFormat format, WorkbookSaveView view)
    {
        // An HTML copy packages the editable view and any local images together.
        if (format == DocumentFormat.Html || source is null || format != source.Format || !ReferenceEquals(document, source.Original)) return false;
        return document is not WorkbookDocument book || !format.IsWorkbookPackage() && !format.IsBinaryWorkbook() && format != DocumentFormat.Works ||
            SameWorkbookView(book, source, view);
    }

    private static bool SameWorkbookView(WorkbookDocument book, SourceFile source, WorkbookSaveView view)
    {
        var stored = source.StoredSplits ?? ImmutableDictionary<Guid, WorksheetSplitView>.Empty;
        return Equals(view.Windows, source.StoredWindows) &&
            WorksheetTabs.Equal(view.Tabs, source.StoredTabs ?? WorksheetTabs.Normalize(book, book.TabSelection)) &&
            (ReferenceEquals(view.Splits, stored) || view.Splits.Count == stored.Count &&
                view.Splits.All(pair => WorksheetSplitView.Equal(pair.Value, stored.GetValueOrDefault(pair.Key))));
    }

    private readonly record struct SourceSavePlan(bool ExactCopy = false, bool PatchViews = false,
        WorkbookWorksheetSave? WorksheetEdits = null, CompatibilityNotice? Blocked = null, WorkbookStructureSave? Structure = null,
        WordBodySave? TextEdits = null, PresentationPackageEdit? PresentationEdits = null, WorkbookWorksheetRename? Rename = null,
        WorkbookWorksheetRemoval? Removal = null, XlsbValueSave? XlsbValues = null)
    {
        internal bool KeepsSource => ExactCopy || PatchViews || WorksheetEdits is not null || Structure is not null ||
            TextEdits is not null || PresentationEdits is not null || Rename is not null || Removal is not null || XlsbValues is not null;
    }

    private static SourceSavePlan PlanSourceSave(OfficeDocument document, SourceFile? source, DocumentFormat format,
        WorkbookSaveView view, ImmutableArray<CompatibilityNotice> notices)
    {
        if (CanReuseOriginal(document, source, format, view)) return new(ExactCopy: true);
        if (format == DocumentFormat.Xlsb && document is WorkbookDocument xlsb &&
            source is { Format: DocumentFormat.Xlsb, Original: WorkbookDocument originalXlsb, XlsbLayout: { } xlsbSource } &&
            !notices.Any(notice => notice.Code == "OOXML-SIGNATURE"))
        {
            var values = OpenXmlFormat.PlanXlsbValueSave(originalXlsb, xlsb, xlsbSource, out var xlsbBlocked);
            return values is { Sheets.IsEmpty: true } ? new(ExactCopy: true) : new(Blocked: xlsbBlocked, XlsbValues: values);
        }
        if (format.IsWordPackage() && document is TextDocument text && source is
            { Format: var wordFormat, FromExternal: true, Original: TextDocument originalText, WordLayout: { } wordLayout } &&
            wordFormat == format && !notices.Any(notice => notice.Code is "OOXML-SIGNATURE" or "DOC-PACKAGE-TYPE"))
        {
            var changes = WordBodySave.ForChanges(originalText, text, wordLayout, out var blockedChart);
            return new(TextEdits: changes, Blocked: blockedChart);
        }
        if (format.IsPresentationPackage() && document is PresentationDocument deck && source is
            { Format: var deckFormat, FromExternal: true, Original: PresentationDocument originalDeck, PresentationLayout: { } deckLayout } &&
            deckFormat == format && originalDeck.IsMarkedAsFinal == deck.IsMarkedAsFinal &&
            !notices.Any(notice => notice.Code is "OOXML-SIGNATURE" or "OOXML-MACRO" or "PPT-PACKAGE-TYPE"))
        {
            var changes = PresentationPackageEdit.ForChanges(originalDeck, deck, deckLayout, out var dependency);
            return new(PresentationEdits: changes,
                Blocked: (dependency?.Code is "PPT-PACKAGE-CHART" or "PPT-PACKAGE-SLIDE-ORDER" or "PPT-PACKAGE-COMMENTS") ||
                    notices.Any(notice => notice.Impact == CompatibilityImpact.PotentialLoss)
                    ? dependency : null);
        }
        if (!format.IsWorkbookPackage() || source is not { Format: var sourceFormat, FromExternal: true, Original: WorkbookDocument original } ||
            sourceFormat != format || document is not WorkbookDocument book || notices.Any(notice => notice.Code is
                "OOXML-SIGNATURE" or "OOXML-MACRO" or "XLS-VBA-SIGNATURE" or "XLS-PACKAGE-TYPE" or "XLS-SHEET-KIND" or "XLS-NO-VISIBLE-WORKSHEET"))
            return default;

        bool patchViews = !SameWorkbookView(book, source, view) ||
            book.Sheets.Zip(original.Sheets).Any(pair => pair.First.FrozenPane != pair.Second.FrozenPane ||
                !WorksheetSplitView.Equal(pair.First.SplitView, pair.Second.SplitView) || pair.First.Viewport != pair.Second.Viewport);
        if (patchViews && (view.Tabs is null || notices.Any(notice => notice.Code == "XLS-VIEW-LAYOUT") &&
            !SameWindowMembership(book, original, view.Windows, source.StoredWindows)))
            return default;
        if (HasOnlyWorksheetViewChanges(book, original))
            return new(PatchViews: patchViews || !ReferenceEquals(book, original));
        if (source.WorkbookLayout is not { } sourceLayout) return default;
        var removal = WorkbookWorksheetRemoval.Create(original, book, sourceLayout, out var removalBlocked);
        if (removalBlocked is not null) return new(Blocked: removalBlocked);
        var basis = removal?.Baseline ?? original;
        var basisLayout = removal?.Layout ?? sourceLayout;
        var rename = WorkbookWorksheetRename.Create(basis, book, basisLayout, out var renameBlocked);
        if (renameBlocked is not null) return new(Blocked: renameBlocked);
        var structure = WorkbookStructureSave.ForChanges(original, book, sourceLayout, rename, removal, out var tail, out var structureBlocked);
        if (structure is not null)
            return new(PatchViews: patchViews || removal is not null || tail?.Tabs?.UpdatesViews == true,
                WorksheetEdits: tail, Structure: structure, Rename: rename, Removal: removal);
        if (structureBlocked is not null)
            return new(Blocked: structureBlocked);
        var edits = WorkbookWorksheetSave.ForChanges(rename?.Baseline ?? basis, book, rename?.Layout ?? basisLayout,
            out var blocked, keepEmpty: rename is not null || removal is not null);
        if (edits is null && removal is not null)
            blocked ??= WorkbookWorksheetRemoval.Blocked(sourceLayout.WorkbookPart, "同一修订中的其他编辑需要单独保存其原生引用或部件。");
        return new(PatchViews: edits is not null && (patchViews || removal is not null || edits.Tabs?.UpdatesViews == true),
            WorksheetEdits: edits, Blocked: blocked, Rename: edits is null ? null : rename, Removal: edits is null ? null : removal);
    }

    internal static bool HasOnlyWorksheetViewChanges(WorkbookDocument book, WorkbookDocument original)
    {
        if (ReferenceEquals(book, original)) return true;
        if (book.Sheets.Length != original.Sheets.Length || book with { Sheets = original.Sheets } != original) return false;
        for (int index = 0; index < book.Sheets.Length; index++)
        {
            var sheet = book.Sheets[index];
            var previous = original.Sheets[index];
            if (!ReferenceEquals(sheet, previous) && sheet with { FrozenPane = previous.FrozenPane, SplitView = previous.SplitView,
                Viewport = previous.Viewport } != previous)
                return false;
        }
        return true;
    }

    private static bool SameWindowMembership(WorkbookDocument book, WorkbookDocument original,
        WorkbookWindowChanges? current, WorkbookWindowChanges? stored) =>
        (current?.IncludePrimary ?? true) == (stored?.IncludePrimary ?? true) &&
        (current?.Additional ?? book.AdditionalWindows).Select(window => window.Id)
            .SequenceEqual((stored?.Additional ?? original.AdditionalWindows).Select(window => window.Id));

    private static async Task<(byte[] Bytes, WordPackageLayout? WordLayout, WorkbookPackageLayout? WorkbookLayout, PresentationPackageLayout? PresentationLayout)> EncodeAsync(
        OfficeDocument document, string? path, SourceFile? source, DocumentFormat format,
        WorkbookSaveView view, SourceSavePlan plan, OfficePackageEncryption? sourceProtection, OfficePackageEncryption? targetProtection,
        CancellationToken token)
    {
        if (plan.ExactCopy && ReferenceEquals(sourceProtection, targetProtection))
            return (await ReadOriginalAsync(path, source!, token).ConfigureAwait(false), null, null, null);

        var result = await EncodeClearAsync(document, path, source, format, view, plan, sourceProtection, token).ConfigureAwait(false);
        if (targetProtection is null) return result;
        try
        {
            return (await Task.Run(() => targetProtection.WritePackage(result.Bytes, token), token).ConfigureAwait(false),
                result.WordLayout, result.WorkbookLayout, result.PresentationLayout);
        }
        finally { CryptographicOperations.ZeroMemory(result.Bytes); }
    }

    private static async Task<(byte[] Bytes, WordPackageLayout? WordLayout, WorkbookPackageLayout? WorkbookLayout, PresentationPackageLayout? PresentationLayout)> EncodeClearAsync(OfficeDocument document, string? path,
        SourceFile? source, DocumentFormat format, WorkbookSaveView view, SourceSavePlan plan, OfficePackageEncryption? protection,
        CancellationToken token)
    {
        if (!plan.KeepsSource)
        {
            byte[]? metadataSource = format is DocumentFormat.Odt or DocumentFormat.Ods or DocumentFormat.Rtf && source?.Format == format
                ? await ReadOriginalAsync(path, source, token).ConfigureAwait(false) : null;
            if (document is WorkbookDocument workbook && format != DocumentFormat.Works)
                document = OpenXmlFormat.ConvertXlsbFormulaCaches(workbook);
            return (await Task.Run(() => Write(WithSavedViews(document, view), format, token, metadataSource), token).ConfigureAwait(false), null, null, null);
        }
        byte[] bytes = await ReadOriginalAsync(path, source!, token).ConfigureAwait(false);
        if (protection is not null)
        {
            var encrypted = bytes;
            bytes = await Task.Run(() => protection.ReadOriginal(encrypted, token), token).ConfigureAwait(false);
        }
        if (plan.ExactCopy) return (bytes, null, null, null);
        try
        {
            if (plan.TextEdits is { } textEdits)
            {
                var (word, layout) = await Task.Run(() => OpenXmlFormat.PatchWordBody(bytes, textEdits, source!.WordLayout!, format, token), token).ConfigureAwait(false);
                return (word, layout, null, null);
            }
            if (plan.PresentationEdits is { } slideEdits)
            {
                var (deck, layout) = await Task.Run(() => OpenXmlFormat.PatchPresentation(bytes, slideEdits, source!.PresentationLayout!, token),
                    token).ConfigureAwait(false);
                return (deck, null, null, layout);
            }
            if (plan.XlsbValues is { } values)
                return (await Task.Run(() => OpenXmlFormat.PatchXlsbValues(bytes, values, token), token).ConfigureAwait(false), null, null, null);
            var (workbookBytes, workbookLayout) = await Task.Run(() => OpenXmlFormat.PatchWorkbook(bytes,
                (WorkbookDocument)WithSavedViews(document, view),
                (WorkbookDocument)WithSavedViews(source!.Original, new(source.StoredTabs,
                    source.StoredSplits ?? ImmutableDictionary<Guid, WorksheetSplitView>.Empty, source.StoredWindows)),
                plan.PatchViews, plan.WorksheetEdits, plan.Structure, plan.Rename, plan.Removal, source.WorkbookLayout, token), token).ConfigureAwait(false);
            return (workbookBytes, null, workbookLayout, null);
        }
        finally { if (protection is not null) CryptographicOperations.ZeroMemory(bytes); }
    }

    private static OfficeDocument WithSavedViews(OfficeDocument document, WorkbookSaveView view)
    {
        if (document is not WorkbookDocument book) return document;
        if (view.Tabs is { } tabs && !WorksheetTabs.Equal(book.TabSelection, tabs) &&
            (book.TabSelection is not null || !WorksheetTabs.Equal(tabs, WorksheetTabs.Normalize(book, null))))
            book = book with { TabSelection = tabs };
        if (!view.Splits.IsEmpty)
            book = book with
            {
                Sheets = [.. book.Sheets.Select(sheet => view.Splits.TryGetValue(sheet.Id, out var split) ? sheet with { SplitView = split } : sheet)]
            };
        if (view.Windows is not { } windows) return book;
        var additional = windows.Additional.Select(window => WorkbookWindowViews.Normalize(book, window)).ToImmutableArray();
        if (!windows.IncludePrimary && additional.FirstOrDefault(window => window.Visibility == WorkbookWindowVisibility.Visible) is { } promoted)
        {
            return book with
            {
                PrimaryWindowId = promoted.Id,
                PrimaryWindowBounds = promoted.Bounds,
                PrimaryWindowVisibility = promoted.Visibility,
                TabSelection = promoted.Tabs,
                AdditionalWindows = additional.Remove(promoted),
                Sheets = [.. book.Sheets.Select(sheet =>
                {
                    var state = promoted.Worksheets.GetValueOrDefault(sheet.Id) ?? WorksheetWindowState.Default;
                    return sheet with { Viewport = state.Viewport, FrozenPane = state.FrozenPane, SplitView = state.SplitView };
                })]
            };
        }
        return book with
        {
            PrimaryWindowBounds = windows.PrimaryBounds,
            AdditionalWindows = additional,
            Sheets = [.. book.Sheets.Select(sheet => windows.PrimaryViewports.TryGetValue(sheet.Id, out var viewport)
                ? sheet with { Viewport = viewport } : sheet)]
        };
    }

    private static SavePreview Preview(OfficeDocument document, SourceFile? source, ImmutableArray<CompatibilityNotice> originalNotices,
        DocumentFormat format, WorkbookSaveView view, out SourceSavePlan plan)
    {
        var notices = ImmutableArray.CreateBuilder<CompatibilityNotice>();
        plan = PlanSourceSave(document, source, format, view, originalNotices);
        if (document is PresentationDocument { HasModificationPassword: true } && !plan.ExactCopy)
            throw new NotSupportedException("修改密码只能随原包保留。请以相同格式保存原样副本。");
        if (document is PresentationDocument { IsMarkedAsFinal: true } && format == DocumentFormat.Odp)
            notices.Add(new("PPT-FINAL-FLAG", "最终版标记", CompatibilityImpact.PotentialLoss, "ODP 副本不能保留最终版只读标记。"));
        if (plan.TextEdits is { } textEdits)
        {
            string message = textEdits switch
            {
                { FigureAppends.IsEmpty: false } => "保存将在原 Word 包追加可编辑图形或内嵌数据图表，保留已有绘图与关联部件。",
                { ChartEdits.IsEmpty: false } when textEdits.ChartEdits.Values.Any(chart => chart.Source.Embedded is not null)
                    => "保存将在原 Word 包中更新图表和可编辑的内嵌数据，保留无关的部件与关系。",
                { ChartEdits.IsEmpty: false } => "保存将在原 Word 包中更新图表缓存及本次可保留的改动。",
                { Settings: not null } => "保存将在原 Word 包中更新编辑限制或修订设置，保留无关的设置与部件。",
                { Bibliography: not null } or { Citations.IsEmpty: false } => "保存将在原 Word 包中应用文献和引用修改。",
                { Structure: not null } => "保存将在原包插入或删除正文段落并更新文字，继续使用原文件的表格、分节和相关部件。",
                _ => "保存将更新原包中的正文或表格文字。源文件的格式、关系和无关部件会随文件保留。"
            };
            return new SavePreview(format, [new("DOC-PACKAGE-PRESERVED", "Word 内容", CompatibilityImpact.Information, message)]);
        }
        if (plan.Structure is { } structure)
            return new SavePreview(format, [new("XLS-PACKAGE-STRUCTURE-PRESERVED", "Excel 工作簿", CompatibilityImpact.Information,
                "保存将在原包中更新编辑区域、表格、引用和绘图坐标。"),
                .. (structure.Layout.ManualCalculation && structure.Layout.FormulaCount > 0
                    ? new[] { new CompatibilityNotice("XLS-PACKAGE-RECALC", "公式缓存", CompatibilityImpact.Limited,
                        "源工作簿沿用手动计算模式。请在 Excel 中重新计算结构编辑后的公式。") } : []),
                .. plan.WorksheetEdits?.Notices ?? [],
                .. (plan.Removal is null ? [] : new[] { WorkbookWorksheetRemoval.Notice }),
                .. (plan.Rename is null ? [] : new[] { WorkbookWorksheetRename.Notice })]);
        if (plan.Removal is not null)
            return new SavePreview(format, [WorkbookWorksheetRemoval.Notice,
                .. (plan.Rename is null ? [] : new[] { WorkbookWorksheetRename.Notice }), .. plan.WorksheetEdits?.Notices ?? []]);
        if (plan.Rename is not null)
            return new SavePreview(format, [WorkbookWorksheetRename.Notice, .. plan.WorksheetEdits?.Notices ?? []]);
        if (plan.WorksheetEdits is { } worksheetEdits && (worksheetEdits.Append is not null || worksheetEdits.Tabs is not null))
            return new SavePreview(format, worksheetEdits.Notices);
        if (plan.WorksheetEdits?.Cells is { } edits)
            return new SavePreview(format, [new("XLS-PACKAGE-PRESERVED", "Excel 工作簿", CompatibilityImpact.Information,
                "保存将更新原包内的相关内容、计算信息或页面设置。未涉及的关系、扩展、图表与资源继续使用原内容。"), .. edits.Notices]);
        if (plan.PresentationEdits is { } presentationEdits)
        {
            string message = presentationEdits switch
            {
                { Insertion: not null, Removal: not null } =>
                    "保存将在原演示包新增和删除指定幻灯片，并更新分节、放映与链接。",
                { Insertion: not null } =>
                    "保存将在原演示包新增可编辑的幻灯片、内容及所需部件，继续使用原有版式、幻灯片和相关资源。",
                { Removal: not null } => "保存将在原演示包删除所选幻灯片及其独占的备注、批注和资源，更新相关分节、放映与链接。",
                { SlideOrder: not null } => "保存将在原演示包更新幻灯片顺序或分节。保留原有幻灯片、标识、版式及相关资源。",
                _ when presentationEdits.Slides.Any(slide => !slide.ShapeAppends.IsEmpty) =>
                    "保存将在原演示包追加可编辑对象。未涉及的对象、关系、扩展与资源继续使用原内容。",
                { Review: not null, Slides.IsEmpty: true } => "保存将在原演示包更新批注线程、回复和作者记录。",
                _ => "保存将在原包更新相关幻灯片、图表数据、表格或讲者备注。未涉及的对象、关系、扩展与资源继续使用原内容。"
            };
            return new SavePreview(format, [new("PPT-PACKAGE-PRESERVED", "演示文稿", CompatibilityImpact.Information, message),
                .. presentationEdits.Insertion?.Pages.Where(page => page.Copy is not null).Select(page =>
                    new CompatibilityNotice("PPT-PACKAGE-NATIVE-SLIDE-COPY", page.Copy!.Source, CompatibilityImpact.Information,
                        "副本沿用源页的原生内容，并为需要独立编辑的部件分配新路径。") { Targets = [new(page.Id)] }) ?? [],
                .. presentationEdits.Review?.Pages.Select(page =>
                    new CompatibilityNotice("PPT-PACKAGE-COMMENTS-UPDATED", page.Source.Part ?? page.SlidePart,
                        CompatibilityImpact.Information, "此页的经典批注将在原演示包更新。") { Targets = [new(page.SlideId)] }) ?? [],
                .. presentationEdits.Review?.Modern?.Pages.Select(page =>
                    new CompatibilityNotice("PPT-PACKAGE-COMMENTS-UPDATED", page.Location,
                        CompatibilityImpact.Information, "此页的现代批注将在原演示包更新。") { Targets = [new(page.SlideId)] }) ?? [],
                .. presentationEdits.Removal?.Notices ?? []]);
        }
        if (plan.XlsbValues is { } binary)
            return new SavePreview(format, [new("XLSB-PACKAGE-PRESERVED", "工作簿", CompatibilityImpact.Information,
                "保存会修补已编辑的二进制单元格，沿用相关公式、图表、样式及其他原生部件。受影响的工作表索引可由 Excel 重建。"),
                .. (binary.Source.HasFormulas ? new[] { new CompatibilityNotice("XLSB-RECALCULATE", "公式缓存", CompatibilityImpact.Limited,
                    "文件保留公式及此前缓存，Excel 按保存的计算模式更新结果。") } : [])]);
        if (plan.KeepsSource) return new SavePreview(format, []);
        if (format == DocumentFormat.Xlsb && document.Kind == DocumentKind.Workbook)
            return new SavePreview(format, [plan.Blocked ?? new("XLSB-SAVE-NEEDS-SOURCE", "XLSB 文件", CompatibilityImpact.PotentialLoss,
                "XLSB 写入需要原始二进制工作簿及可保留的修改。请将当前内容另存为 XLSX 或 JWORK。")]) { RequiresNewDestination = true };
        if (format is DocumentFormat.Doc or DocumentFormat.Dot && document.Kind == DocumentKind.Text)
            return new SavePreview(format, [new("DOC-BINARY-CONVERT", "文件格式", CompatibilityImpact.PotentialLoss,
                "编辑后的旧版 Word 文件需要另存为现代 Word 文件、ODT、RTF 或 JWORK。")]) { RequiresNewDestination = true };
        if (format == DocumentFormat.Ppt && document.Kind == DocumentKind.Presentation)
            return new SavePreview(format, [new("PPT-BINARY-CONVERT", "文件格式", CompatibilityImpact.PotentialLoss,
                "编辑后的旧版 PPT 需要另存为现代演示文稿或 JWORK 副本。")]) { RequiresNewDestination = true };
        bool matches = (document.Kind, format) switch
        {
            (DocumentKind.Pdf, DocumentFormat.Pdf) => true,
            (DocumentKind.Text, _) => format.IsWordPackage() ||
                format is DocumentFormat.Odt or DocumentFormat.Rtf or DocumentFormat.Text or DocumentFormat.Works or DocumentFormat.Html,
            (DocumentKind.Workbook, _) => format.IsWorkbookPackage() || format.IsBinaryWorkbook() ||
                format is DocumentFormat.Csv or DocumentFormat.Tsv or DocumentFormat.Ods or DocumentFormat.Works,
            (DocumentKind.Presentation, _) => format is DocumentFormat.Works or DocumentFormat.Odp || format.IsPresentationPackage(),
            _ => false
        };
        if (!matches)
            throw new NotSupportedException("目标格式与当前文档类型不匹配。");

        if (!originalNotices.IsDefaultOrEmpty)
            notices.AddRange(originalNotices.Where(notice => notice.Impact == CompatibilityImpact.PotentialLoss &&
                (notice.Code is "ODT-METADATA" or "ODS-METADATA" or "RTF-METADATA" &&
                    source is { Format: DocumentFormat.Odt or DocumentFormat.Ods or DocumentFormat.Rtf }
                    ? format != source.Format : source is null or { FromExternal: true })));
        if (plan.Blocked is { } blocked)
            notices.Add(blocked);
        if (document is WorkbookDocument withObjects && withObjects.Sheets.Any(sheet => !sheet.EmbeddedObjects.IsEmpty) &&
            (format != DocumentFormat.Works || source?.Format.IsWorkbookPackage() == true))
            notices.Add(new("XLS-OBJECT-SOURCE", "工作表对象", CompatibilityImpact.PotentialLoss,
                format == DocumentFormat.Works
                    ? "JWORK 只保留对象位置、显示值和可用预览，不保存二进制组件、外部链接或控件写入权限。请保留原始工作簿。"
                    : "重新生成文件会省略工作表中的嵌入对象、控件或链接。请保留原始工作簿并将此副本保存到其他位置。"));
        if (document is PresentationDocument presentationWithEffects && (format == DocumentFormat.Works || format.IsPresentationPackage()) &&
            (presentationWithEffects.Slides.Any(slide => SlideObjectTree.All(slide.Objects)
                .Any(item => item.Effects?.RequiresSourcePackage == true)) ||
            SlideShapeEffects.MasterArtwork(presentationWithEffects).Any(item => item.Effects?.RequiresSourcePackage == true)))
        {
            if (format.IsPresentationPackage())
                throw new NotSupportedException("部分形状效果依赖原始 PPTX 资源，无法重新生成。请保留原包，或明确移除这些效果后另存。");
            if (!notices.Any(notice => notice.Code == "PPT-EFFECT-SOURCE"))
                notices.Add(new("PPT-EFFECT-SOURCE", "形状效果", CompatibilityImpact.PotentialLoss,
                    "JWORK 只能记录这些效果需要原包，不能保存所依赖的资源。请同时保留原始 PPTX。"));
        }
        if (document is PresentationDocument revised && source is { Original: PresentationDocument original } &&
            source.Format.IsPresentationPackage())
            notices.AddRange(SlidePosterConversions.SaveNotices(original, revised));
        if (format != DocumentFormat.Works && document is WorkbookDocument withBinaryCaches &&
            OpenXmlFormat.HasUnresolvedXlsbFormulas(withBinaryCaches))
            notices.Add(new("XLSB-CACHED-VALUES", "公式缓存", CompatibilityImpact.PotentialLoss, "转换后的文件使用无法解释的二进制公式的缓存值。"));
        if (format.IsBinaryWorkbook() && WithSavedViews(document, view) is WorkbookDocument legacy)
        {
            bool requiresNewDestination = BinaryWorkbook.Preview(legacy, notices);
            return new SavePreview(format, notices.ToImmutable()) { RequiresNewDestination = requiresNewDestination };
        }
        if (format.IsWorkbookPackage() && source is { FromExternal: true, Original: WorkbookDocument sourceWorkbook, WorkbookLayout: { } layout })
            notices.AddRange(WorkbookPackageEdit.RebuildNotices(layout, sourceWorkbook));
        if (format.IsWorkbookPackage() && document is WorkbookDocument workbookPackage)
        {
            if (workbookPackage.Sheets.Any(sheet => sheet.PrintSettings?.CustomPaper is not null))
                notices.Add(OpenXmlFormat.CustomWorksheetPaperNotice());
            notices.AddRange(OpenXmlFormat.SlicerCompatibilityNotices(workbookPackage));
            foreach (var sheet in workbookPackage.Sheets)
                foreach (var pivot in sheet.PivotTables)
                    if (OpenXmlFormat.HasGroupedCalculatedItems(pivot.Definition))
                        notices.Add(new("XLS-PIVOT-GROUPED-CALCULATED-ITEM", $"{sheet.Name} · {pivot.Definition.Name}",
                            CompatibilityImpact.PotentialLoss,
                            "此 Excel 副本将保留透视表的单元格结果。JWORK 可继续编辑同一报表中的日期分组与计算项。"));
        }
        if (document is TextDocument withBreaks && format.IsWordPackage() && TextSectionBreakRevisions.HasStartCompatibilityDifference(withBreaks))
            notices.Add(new("EXPORT-DOCX-SECTION-START-REVIEW", "分节符修订", CompatibilityImpact.Limited,
                "Microsoft Word 合并采用不同起始方式的节时，会沿用后节的起始方式。Jalium Word 保留原断点的起始方式。"));
        if (document is TextDocument revisable && format.IsWordPackage() && TextSectionFormatRevisions.RestartsNumbering(revisable))
            notices.Add(new("EXPORT-DOCX-REVISION-PAGE-NUMBER", "分节页码修订", CompatibilityImpact.Limited,
                "Microsoft Word 拒绝从连续页码改为重新编号的修订时，仍会沿用新的起始值。Jalium Word 可以恢复连续编号。"));
        if (document is TextDocument { VbaProject: not null } && !format.AllowsWordVba() && format != DocumentFormat.Works)
            notices.Add(new("EXPORT-DOC-VBA", "VBA 项目", CompatibilityImpact.PotentialLoss,
                $"{Extension(format)[1..].ToUpperInvariant()} 将省略 VBA 项目和补充数据。"));
        if (document is WorkbookDocument { VbaProject: { } project } macroWorkbook)
        {
            if (format.AllowsWorkbookVba() && !project.CanWrite(macroWorkbook.Sheets))
                return new SavePreview(format, [new("EXPORT-XLS-VBA-BINDINGS", "VBA 文档模块", CompatibilityImpact.PotentialLoss,
                    "部分 VBA 文档模块对应的工作表已移除或更换类型。请选择 JWORK 保存编辑结果和原始 VBA 项目，或确认改用无宏格式。"),
                    .. notices]) { RequiresNewDestination = true };
            if (!format.AllowsWorkbookVba() && format != DocumentFormat.Works)
                notices.Add(new("EXPORT-XLS-VBA", "VBA 项目", CompatibilityImpact.PotentialLoss,
                    $"{Extension(format)[1..].ToUpperInvariant()} 文件会省略 VBA 项目及其文档模块绑定。"));
        }
        if (document is PresentationDocument presentation && format.IsPresentationPackage())
        {
            if (presentation.Design?.DefaultParagraphs?.Values.Any(style => style.Bullet?.PictureBullet is not null) == true)
                notices.Add(new("EXPORT-PPT-DEFAULT-PICTURE-BULLET", "演示文稿默认样式", CompatibilityImpact.Information,
                    "演示文稿级的图片项目符号将写入各母版的默认样式，JWORK 可保留演示文稿级声明。"));
            if (presentation.VbaProject is not null && !format.AllowsVba())
                notices.Add(new("EXPORT-PPT-VBA", "VBA 项目", CompatibilityImpact.PotentialLoss,
                    $"{Extension(format).TrimStart('.').ToUpperInvariant()} 文件会省略 VBA 项目。"));
            if (presentation.PrintPaper(handouts: true) != presentation.PrintPaper(handouts: false))
                notices.Add(new("EXPORT-PPT-HANDOUT-PAPER", "讲义母版", CompatibilityImpact.PotentialLoss,
                    "PowerPoint 格式共用备注纸张。讲义母版的装饰和字段将等比放入备注纸张。"));
            if (presentation.HandoutMaster is { HandoutFrames.IsEmpty: false })
                notices.Add(new("EXPORT-PPT-HANDOUT-LAYOUT", "讲义母版", CompatibilityImpact.PotentialLoss,
                    "PowerPoint 使用内置讲义网格。ODP 的自定义缩略图位置可在 ODP 或 JWORK 中保留。"));
            if (!presentation.CommentThreads.IsEmpty)
            {
                var slides = presentation.Slides.Select(slide => slide.Id).ToHashSet();
                if (presentation.CommentThreads.Any(thread => !slides.Contains(thread.Anchor.SlideId)))
                    notices.Add(new("PPT-COMMENT-SLIDE-REMOVED", "审阅", CompatibilityImpact.PotentialLoss,
                        "所在页已删除的批注仍可在 JWORK 中保留。PowerPoint 文件仅保存现存幻灯片的批注。"));
            }
        }
        if (document is PresentationDocument odp && format == DocumentFormat.Odp)
        {
            OpenDocumentPresentation.Preview(odp, notices);
            if (odp.Slides.Any(slide => SlideObjectTree.All(slide.Objects).Any(item => item.Group?.Diagram is not null)))
                notices.Add(new("EXPORT-ODP-DIAGRAM", "图示", CompatibilityImpact.PotentialLoss,
                    "ODP 副本会保留图示形状和文字。请使用 PPTX 或 JWORK 继续编辑图示层级和布局。"));
            foreach (var slide in odp.Slides)
                foreach (var chart in SlideObjectTree.All(slide.Objects).Where(item => item.Chart?.WorkbookLink is not null))
                    notices.Add(new("EXPORT-PPT-CHART-LINK", chart.Chart!.Title, CompatibilityImpact.PotentialLoss,
                        "ODP 副本使用图表标题。PPTX 和 JWORK 支持保留图表及工作簿链接。")
                        { Targets = [new(slide.Id, chart.Id)] });
        }
        if (document is TextDocument odt && format == DocumentFormat.Odt)
            OpenDocumentText.Preview(odt, notices);
        static bool HasCurvedWrap(TextPictureAnchor? anchor) => anchor is { UsesContour: true, Contour: { } contour } &&
            contour.DrawingPath()?.Any(segment => segment.Verb == FixedPathVerb.Cubic) == true;
        if (document is TextDocument { PagePictures.IsEmpty: false } && format is not (DocumentFormat.Odt or DocumentFormat.Works))
            notices.Add(new("EXPORT-FIXED-PAGE-PICTURE", "浮动对象", CompatibilityImpact.PotentialLoss,
                "此格式会省略固定到物理页的图片。使用 ODT 或 JWORK 可以保留这些图片及其位置。"));
        if (document is TextDocument anchored && format.IsWordPackage() &&
            (anchored.Paragraphs.Any(paragraph => paragraph.Runs.Any(run => run.Picture?.Anchor?.Horizontal == TextPictureHorizontalReference.ParagraphContent)) ||
             anchored.Figures.Any(figure => figure.Anchor.Horizontal == TextPictureHorizontalReference.ParagraphContent)))
            notices.Add(new("EXPORT-DOCX-PICTURE-ANCHOR", "浮动对象", CompatibilityImpact.PotentialLoss,
                "相对段落内容区的横向锚点在 Word 包格式中改用栏作为基准。"));
        if (document is TextDocument curved && format.IsWordPackage() &&
            (curved.Paragraphs.Any(paragraph => paragraph.Runs.Any(run => HasCurvedWrap(run.Picture?.Anchor))) ||
             curved.Figures.Any(figure => HasCurvedWrap(figure.Anchor))))
            notices.Add(new("EXPORT-DOCX-WRAP-CURVE", "浮动对象", CompatibilityImpact.Limited,
                "Word 包使用多边形环绕，曲线轮廓会写成贴合曲线的折线。"));
        if (document is TextDocument linkedText && format.IsWordPackage() && TextNavigation.Story(linkedText)
            .Any(paragraph => paragraph.Runs.Any(run => (run.Picture ?? run.ContentControl?.Picture)?.SourceCrop is not null)))
            notices.Add(new("EXPORT-DOCX-PICTURE-CROP", "图片", CompatibilityImpact.PotentialLoss,
                "缺少原图尺寸，绝对裁剪无法写入 Word 包格式。更新图片预览后可保留裁剪。"));
        if (document is TextDocument floatingTables && format is DocumentFormat.Odt or DocumentFormat.Rtf &&
            floatingTables.Tables.Any(table => table.FloatingPosition is not null))
            notices.Add(new("EXPORT-FLOATING-TABLE-POSITION", "表格", CompatibilityImpact.PotentialLoss,
                "此格式会把浮动表格保存为正文表格。DOCX 和 JWORK 保留浮动位置和环绕。"));
        if (document is TextDocument { FontTable: not null } && format is DocumentFormat.Odt or DocumentFormat.Rtf or DocumentFormat.Text or DocumentFormat.Html)
            notices.Add(new("EXPORT-WORD-FONT-TABLE", "文档字体", CompatibilityImpact.PotentialLoss,
                "此格式会省略文档嵌入字体和替换规则。DOCX 和 JWORK 可保留字体清单。"));
        if (document is TextDocument tableBookmarks && format is DocumentFormat.Odt or DocumentFormat.Rtf or DocumentFormat.Html &&
            TextNavigation.Bookmarks(tableBookmarks).Any(bookmark => bookmark.TableColumns is not null))
            notices.Add(new("EXPORT-WORD-TABLE-BOOKMARKS", "表格列书签", CompatibilityImpact.PotentialLoss,
                "此副本将表格列书签写为定位点。DOCX 和 JWORK 保留所选单元格范围。"));
        if (document is TextDocument rtf && format == DocumentFormat.Rtf)
            RichTextFormat.Preview(rtf, notices);
        if (document is TextDocument web && format == DocumentFormat.Html)
            TextHtmlFormat.Preview(web, notices);
        if (document is WorkbookDocument ods && format == DocumentFormat.Ods)
            OpenDocumentSpreadsheet.Preview(ods, notices);
        if (document is WorkbookDocument simulations && format is (DocumentFormat.Ods or DocumentFormat.Csv or DocumentFormat.Tsv))
        {
            WorkbookDataTables.ReportMaterialization(simulations, notices);
            WorkbookScenarios.ReportMaterialization(simulations, notices);
            WorksheetRichValueExport.ReportMaterialization(simulations, notices);
        }
        if (document is WorkbookDocument scenarioBook && format.IsWorkbookPackage())
            OpenXmlFormat.PreviewScenarioValues(scenarioBook.Sheets, notices);
        if (document is WorkbookDocument widths && widths.Sheets.Any(sheet => !sheet.ColumnWidths.IsEmpty) &&
            (source?.Format == DocumentFormat.Ods && format.IsWorkbookPackage() ||
                format == DocumentFormat.Ods && source?.Format.IsWorkbookPackage() == true))
            notices.Add(new("ODS-COLUMN-UNITS", "列宽", CompatibilityImpact.Limited,
                "ODS 使用物理长度，XLSX 使用基于默认字体的字符宽度。转换采用参考字宽，字体度量可能导致列宽差异。"));
        if (document is TextDocument text && format == DocumentFormat.Text
            && (text.Page != new PageSetup() || text.PageBinding != TextPageBinding.Standard || !text.Tables.IsEmpty ||
                !text.Assets.IsEmpty || text.HeaderFooter is not null || !text.Lists.IsEmpty
                || !text.SectionBreaks.IsEmpty || text.FirstPageNumber is not null || !text.Notes.IsEmpty || !text.Figures.IsEmpty
                || text.Styles is not null || text.Paragraphs.Any(p => p.Role != ParagraphRole.Body || p.Alignment != ParagraphAlignment.Left ||
                    !p.Links.IsEmpty || !p.Bookmarks.IsEmpty || p.Runs.Any(run => run.Picture is not null || run.Equation is not null || run.ContentControl is not null || run.Format != new TextFormat()))))
            notices.Add(new("EXPORT-TEXT", "正文", CompatibilityImpact.PotentialLoss, "纯文本会固定列表编号，把表格和公式转换为文本，并移除图片、样式和页面设置。"));
        if (document is TextDocument protectedText && format == DocumentFormat.Text &&
            (protectedText.EditingProtection is not null || !protectedText.EditableRanges.IsEmpty))
            notices.Add(new("EXPORT-PROTECTION", "正文", CompatibilityImpact.PotentialLoss, "纯文本无法保留文档的编辑限制和权限区域。"));
        if (document is TextDocument proofed && (format == DocumentFormat.Text &&
            (proofed.Proofing is not null || TextComments.Paragraphs(proofed).Any(paragraph => paragraph.Proofing is not null)) ||
            format.IsWordPackage() && proofed.Proofing is { } proofing &&
            (!proofing.DictionaryWords.IsEmpty || !proofing.IgnoredWords.IsEmpty || !proofing.IgnoredRules.IsEmpty)))
            notices.Add(new("EXPORT-PROOFING", "校对", CompatibilityImpact.PotentialLoss,
                format == DocumentFormat.Text ? "纯文本无法保留校对设置。" : "DOCX 保留校对语言和开关。忽略规则和本文词典可随 JWORK 保存。"));
        if (document is TextDocument linkedCharts && !format.IsWordPackage() && format != DocumentFormat.Works)
        {
            foreach (var figure in linkedCharts.Figures.Where(item => item.Root.Chart?.WorkbookLink is not null))
                notices.Add(new("EXPORT-DOC-CHART-LINK", figure.Root.Name, CompatibilityImpact.PotentialLoss,
                    "请选择 DOCX 或 JWORK 保留图表、缓存及工作簿链接。")
                    { Targets = [new(figure.AnchorParagraphId, figure.Root.Id)] });
        }
        if (document is TextDocument chartText && format.IsWordPackage() &&
            chartText.Figures.Any(item => item.Root.ChartSourceUnavailable))
            notices.Add(new("EXPORT-CHART-LINK", "图表", CompatibilityImpact.PotentialLoss,
                "缺少可读取数据源的图表将用当前缓存重建为内嵌数据副本。原文件仍保留原链接。"));
        if (document is WorkbookDocument { DelimitedImports.IsEmpty: false } && format is DocumentFormat.Csv or DocumentFormat.Tsv or DocumentFormat.Ods
            or DocumentFormat.Xls or DocumentFormat.Xlt)
            notices.Add(new("EXPORT-TEXT-IMPORTS", "文本导入记录", CompatibilityImpact.PotentialLoss, "此格式不保存导入记录。XLSX 和 JWORK 可保留来源校验值及列类型。"));
        if (document is WorkbookDocument { DataModel: not null } && !format.IsWorkbookPackage() && format != DocumentFormat.Works)
            notices.Add(new("EXPORT-DATA-MODEL", "工作簿数据模型", CompatibilityImpact.PotentialLoss, "数据模型可保存到 XLSX 或 JWORK。"));
        if (document is WorkbookDocument workbook && format is DocumentFormat.Csv or DocumentFormat.Tsv)
        {
            var firstVisible = DelimitedText.ExportSheet(workbook);
            if (workbook.Sheets.Length > 1)
                notices.Add(new("EXPORT-SHEETS", "工作簿", CompatibilityImpact.PotentialLoss, "分隔文本仅保存第一张可见数据工作表。"));
            if (firstVisible.TabColor is not null)
                notices.Add(new("EXPORT-SHEET-COLOR", firstVisible.Name, CompatibilityImpact.PotentialLoss, "分隔文本无法保留工作表标签颜色。"));
            if (firstVisible.FrozenPane.IsActive || firstVisible.SplitView is not null ||
                !workbook.AdditionalWindows.IsEmpty || view.Windows is { Additional.IsEmpty: false })
                notices.Add(new("EXPORT-PANES", firstVisible.Name, CompatibilityImpact.PotentialLoss, "分隔文本无法保留工作簿窗口和窗格。"));
            if (workbook.Protection is not null || firstVisible.Protection is not null || !firstVisible.EditableRanges.IsEmpty)
                notices.Add(new("EXPORT-PROTECTION", firstVisible.Name, CompatibilityImpact.PotentialLoss, "分隔文本无法保留工作簿和单元格的编辑保护。"));
            if (!firstVisible.Tables.IsEmpty)
                notices.Add(new("EXPORT-TABLES", firstVisible.Name, CompatibilityImpact.PotentialLoss, "分隔文本会保留结构化表格的单元格数据。表名、计算列和样式随源工作簿保留。"));
            if (!firstVisible.Merges.IsEmpty || !firstVisible.Validations.IsEmpty || !firstVisible.ConditionalFormats.IsEmpty)
                notices.Add(new("EXPORT-REGIONS", firstVisible.Name, CompatibilityImpact.PotentialLoss, "分隔文本无法保留合并区域、数据验证或条件格式。"));
            if (firstVisible.AutoFilter is not null || firstVisible.AdvancedFilter is not null || !firstVisible.ManuallyHiddenRows.IsEmpty ||
                !firstVisible.ManuallyHiddenColumns.IsEmpty || firstVisible.Outline is { Groups.IsEmpty: false })
                notices.Add(new("EXPORT-FILTER", firstVisible.Name, CompatibilityImpact.PotentialLoss, "分隔文本包含各行列的数据。筛选、大纲和隐藏状态随源工作簿保留。"));
            if (firstVisible.SortState is not null || firstVisible.Tables.Any(table => table.SortState is not null))
                notices.Add(new("EXPORT-SORT", firstVisible.Name, CompatibilityImpact.PotentialLoss, "分隔文本按当前顺序导出，排序设置随源工作簿保留。"));
            if (workbook.Sheets.Any(sheet => !sheet.Charts.IsEmpty || !WorksheetAdvancedCharts.Get(sheet).IsEmpty))
                notices.Add(new("EXPORT-CHARTS", firstVisible.Name, CompatibilityImpact.PotentialLoss, "分隔文本保存单元格数据。图表、系列引用和缓存随工作簿保留。"));
            if (workbook.Sheets.Any(sheet => !sheet.Drawings.IsEmpty || !sheet.DrawingPassthrough.IsEmpty))
                notices.Add(new("EXPORT-XLS-DRAWINGS", firstVisible.Name, CompatibilityImpact.PotentialLoss, "分隔文本无法保留工作表图片、形状和文本框。"));
            if (!firstVisible.Notes.IsEmpty)
                notices.Add(new("EXPORT-XLS-NOTES", firstVisible.Name, CompatibilityImpact.PotentialLoss, "分隔文本无法保留单元格备注。"));
            if (!firstVisible.CommentThreads.IsEmpty)
                notices.Add(new("EXPORT-XLS-THREADS", firstVisible.Name, CompatibilityImpact.PotentialLoss, "分隔文本无法保留线程批注、回复和提及。"));
            if (firstVisible.PrintSettings is not null)
                notices.Add(new("EXPORT-PRINT-SETUP", firstVisible.Name, CompatibilityImpact.PotentialLoss, "分隔文本无法保留页面设置。"));
            if (firstVisible.Cells.Values.Any(cell => cell.IsFormula || cell.Style != null))
                notices.Add(new("EXPORT-CELLS", firstVisible.Name, CompatibilityImpact.PotentialLoss, "分隔文本保存计算结果，无法保留公式和格式。"));
            if (firstVisible.Cells.Values.Any(cell => !cell.IsFormula && FormulaValue.FromCell(cell) is { Kind: FormulaValueKind.Text, Text: { Length: > 0 } value }
                && DelimitedText.PotentialFormula(value)))
                notices.Add(new("EXPORT-FORMULATEXT", firstVisible.Name, CompatibilityImpact.PotentialLoss, "可能被其他程序当作公式的文字会添加前导单引号。"));
        }
        return new SavePreview(format, notices.ToImmutable());
    }

    private static (OfficeDocument Document, DocumentFormat Format, ImmutableArray<CompatibilityNotice> Notices, bool Foreign)
        Read(byte[] bytes, string path, string? password, int maximumBytes, CancellationToken token,
            out int? nativeVersion, out WorkbookPackageLayout? workbookLayout, out WordPackageLayout? wordLayout,
            out PresentationPackageLayout? presentationLayout, out XlsbWorkbookSource? xlsbLayout,
            out OfficePackageEncryption? protection, bool localFile = false)
    {
        nativeVersion = null;
        workbookLayout = null;
        wordLayout = null;
        presentationLayout = null;
        xlsbLayout = null;
        protection = null;
        var prefix = bytes.AsSpan();
        var storage = CompoundFileReader.Matches(prefix) ? new CompoundFileReader(bytes, token) : null;
        if (storage is not null && (storage.Contains("EncryptedPackage") || storage.Contains("EncryptionInfo")))
        {
            var opened = OfficePackageEncryption.Open(storage, password, maximumBytes, token);
            try
            {
                var result = OpenXmlFormat.Read(opened.Package, token, out workbookLayout, out wordLayout, out presentationLayout, out xlsbLayout);
                protection = opened.Protection;
                return result;
            }
            finally { CryptographicOperations.ZeroMemory(opened.Package); }
        }
        if (password is not null)
            throw new NotSupportedException("此文件没有受支持的 Office 打开密码。");
        if (prefix.StartsWith(PackageMarker))
        {
            var (document, version) = ReadNativePackage(prefix[PackageMarker.Length..]);
            nativeVersion = version;
            return (document, DocumentFormat.Works, NativeNotices(version), false);
        }
        if (prefix.StartsWith("\u0050\u004b\u0003\u0004"u8))
            return OpenDocumentPackage.TryRead(bytes, token) ?? OpenXmlFormat.Read(bytes, token, out workbookLayout, out wordLayout, out presentationLayout, out xlsbLayout);
        if (storage is not null)
        {
            if (storage.Contains("WordDocument")) return BinaryWord.Read(storage, Digest(bytes), token);
            if (storage.Contains("PowerPoint Document")) return BinaryPresentation.Read(storage, Digest(bytes), token);
            if (storage.Contains("Workbook") || storage.Contains("Book")) return BinaryWorkbook.Read(storage, Digest(bytes), token);
            throw new NotSupportedException("此 Office 二进制容器没有受支持的 Word、Excel 或 PowerPoint 文档流。");
        }
        if (RichTextFormat.Matches(prefix))
        {
            var (text, notices) = RichTextFormat.Read(bytes, token);
            return (text, DocumentFormat.Rtf, notices, true);
        }
        if (prefix.StartsWith("%PDF-"u8) || PdfFileHeader.HasOffsetHeader(prefix))
            return (new PdfDocument(StableIds.From("pdf", Digest(bytes)), ImmutableArray.Create(bytes)), DocumentFormat.Pdf, [], false);

        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is ".htm" or ".html" || TextHtmlFormat.Matches(prefix))
        {
            var (document, diagnostics) = TextHtmlFormat.Read(bytes, Digest(bytes), localFile ? path : null, token);
            return (document, DocumentFormat.Html, diagnostics, true);
        }
        if (extension is not (".txt" or ".csv" or ".tsv"))
            throw new UnrecognizedDocumentFormatException();
        string content = DecodeText(bytes);
        if (content.IndexOf('\0') >= 0)
            throw new InvalidDataException("此文件不是有效的文本。");
        string identity = Digest(bytes);
        if (extension == ".txt")
        {
            var paragraphs = content.ReplaceLineEndings("\n").Split('\n')
                .Select((line, index) => new TextParagraph(StableIds.From(identity, $"p:{index}"), [new TextRun(line)]))
                .ToImmutableArray();
            return (new TextDocument(StableIds.From("text", identity), paragraphs, new PageSetup()), DocumentFormat.Text, [], false);
        }
        var separator = extension == ".csv" ? ',' : '\t';
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        foreach (var (row, column, value) in DelimitedText.Read(content, separator))
        {
            token.ThrowIfCancellationRequested();
            var address = new CellAddress(row, column);
            if (!address.IsValid || cells.Count >= DocumentValidation.MaximumCells)
                throw new InvalidDataException("分隔文本超出支持的工作表容量。");
            if (value.Length > 0)
                cells[address] = new Cell(value, DelimitedText.ImportKind(value));
        }
        var sheet = new Worksheet(StableIds.From(identity, "sheet"), "Sheet1", cells.ToImmutable());
        return (new WorkbookDocument(StableIds.From("delimited", identity), [sheet]),
            extension == ".csv" ? DocumentFormat.Csv : DocumentFormat.Tsv, [], false);
    }

    private static string DecodeText(byte[] bytes)
    {
        var span = bytes.AsSpan();
        if (span.StartsWith(Encoding.UTF8.GetPreamble()))
            return Utf8.GetString(span[3..]);
        if (span.StartsWith(Encoding.Unicode.GetPreamble()))
            return new UnicodeEncoding(false, true, true).GetString(span[2..]);
        if (span.StartsWith(Encoding.BigEndianUnicode.GetPreamble()))
            return new UnicodeEncoding(true, true, true).GetString(span[2..]);
        return Utf8.GetString(bytes);
    }

    private static byte[] Write(OfficeDocument document, DocumentFormat format, CancellationToken token, byte[]? metadataSource = null)
    {
        var bytes = format switch
        {
            DocumentFormat.Works => WriteNativePackage(document),
            DocumentFormat.Text => Utf8.GetBytes(TextProjection((TextDocument)document)),
            DocumentFormat.Csv or DocumentFormat.Tsv => Utf8.GetBytes(DelimitedText.Write((WorkbookDocument)document, format == DocumentFormat.Csv ? ',' : '\t', token)),
            DocumentFormat.Odp => OpenDocumentPresentation.Write((PresentationDocument)document, token),
            DocumentFormat.Odt => OpenDocumentText.Write((TextDocument)document, token,
                metadataSource is null ? null : OpenDocumentPackage.ReadMetadata(metadataSource)),
            DocumentFormat.Ods => OpenDocumentSpreadsheet.Write(WorkbookDataTables.MaterializeResults((WorkbookDocument)document, token), token,
                metadataSource is null ? null : OpenDocumentPackage.ReadMetadata(metadataSource)),
            DocumentFormat.Xls or DocumentFormat.Xlt => BinaryWorkbook.Write(
                WorkbookDataTables.MaterializeResults((WorkbookDocument)document, token), format, token),
            DocumentFormat.Rtf => RichTextFormat.Write((TextDocument)document, token, metadataSource),
            DocumentFormat.Html => TextHtmlFormat.Write((TextDocument)document, token),
            _ when format.IsWordPackage() || format.IsWorkbookPackage() || format.IsPresentationPackage() =>
                OpenXmlFormat.Write(document, format, token),
            DocumentFormat.Pdf => ((PdfDocument)document).Bytes.ToArray(),
            _ => throw new NotSupportedException()
        };
        if (bytes.Length > MaximumFileBytes)
            throw new InvalidDataException("输出文件超过当前 96 MB 文档预算。");
        return bytes;
    }

    private static string TextProjection(TextDocument text)
    {
        var tables = new TextTableHierarchy(text.Tables);
        var numbering = TextNumbering.Resolve(text);
        var lines = new List<string>();
        AddRows(null);
        foreach (var paragraph in text.Paragraphs)
        {
            lines.Add(Project(paragraph));
            AddRows(paragraph.Id);
        }
        return string.Join(Environment.NewLine, lines);

        void AddRows(Guid? anchor)
        {
            foreach (var table in tables.At(null, anchor))
                foreach (var row in table.Rows)
                    lines.Add(string.Join('\t', row.Cells.Select(cell => string.Join(' ', tables.CellParagraphs(cell).Select(Project)))));
        }

        string Project(TextParagraph paragraph) => numbering.GetValueOrDefault(paragraph.Id)?.PlainText + string.Concat(
            paragraph.Runs.Select(run => run.Equation is { } equation ? LinearMath.Format(equation.Expression) : run.ContentControl?.DisplayText() ?? run.Text));
    }

    private static async Task<TResult> WithDestinationAsync<TResult>(string path, Func<Task<TResult>> action, CancellationToken token)
    {
        var gate = DestinationGates[(uint)PathComparer.GetHashCode(path) % DestinationGates.Length];
        await gate.WaitAsync(token).ConfigureAwait(false);
        try { return await action().ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    private static Task WithDestinationAsync(string path, Func<Task> action, CancellationToken token)
        => WithDestinationAsync(path, async () => { await action().ConfigureAwait(false); return true; }, token);

    private static async Task<byte[]> ReadOriginalAsync(string? path, SourceFile source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var bytes = path is not null ? await ReadFileAsync(path, token).ConfigureAwait(false)
            : !source.DetachedBytes.IsDefault ? source.DetachedBytes.ToArray() : throw new InvalidOperationException("源包已释放。");
        if (Digest(bytes) != source.Digest)
            throw new IOException("源文件已被其他程序修改，请重新打开，或另存编辑后的副本。");
        return bytes;
    }

    private static async Task AssertUnchangedAsync(string path, SourceFile source, CancellationToken token)
        => _ = await ReadOriginalAsync(path, source, token).ConfigureAwait(false);

    internal static async Task<byte[]> ReadFileAsync(string path, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 65_536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > MaximumFileBytes)
            throw new InvalidDataException("文件超过当前 96 MB 导入预算。");
        byte[] result = GC.AllocateUninitializedArray<byte>((int)stream.Length);
        await stream.ReadExactlyAsync(result, token).ConfigureAwait(false);
        if (stream.ReadByte() != -1)
            throw new IOException("文件在读取过程中已变化。");
        return result;
    }

    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static bool PathsEqual(string? left, string? right) => PathComparer.Equals(left, right);
    internal static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, MaxDepth = 48, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(DocumentStore.LegacyNativePackage))]
[JsonSerializable(typeof(DocumentStore.CurrentNativePackage))]
[JsonSerializable(typeof(DocumentStore.CurrentRecoveryPackage))]
[JsonSerializable(typeof(RecoveryRecord))]
internal sealed partial class DocumentJson : JsonSerializerContext;

internal static class StableIds
{
    internal static Guid From(string scope, string path)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(scope + "\0" + path), hash);
        return new Guid(hash[..16]);
    }
}

public static class DelimitedText
{
    public static IEnumerable<(int Row, int Column, string Value)> Read(string text, char separator)
    {
        if (text.Length == 0)
            yield break;
        var value = new StringBuilder();
        int row = 0, column = 0;
        bool quoted = false, closed = false, atEndOfRow = false;
        for (int i = 0; i < text.Length; i++)
        {
            char item = text[i];
            atEndOfRow = false;
            if (quoted)
            {
                if (item == '"' && i + 1 < text.Length && text[i + 1] == '"')
                {
                    value.Append('"');
                    i++;
                }
                else if (item == '"')
                {
                    quoted = false;
                    closed = true;
                }
                else
                    value.Append(item);
                if (value.Length > 32_767)
                    throw new InvalidDataException("字段超出单元格长度限制。");
                continue;
            }

            if (item == separator || item is '\r' or '\n')
            {
                yield return (row, column++, value.ToString());
                value.Clear();
                closed = false;
                if (item is '\r' or '\n')
                {
                    if (item == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                        i++;
                    row++;
                    column = 0;
                    atEndOfRow = true;
                }
                continue;
            }
            if (closed)
                throw new InvalidDataException("带引号字段后出现意外字符。");
            if (item == '"' && value.Length == 0)
                quoted = true;
            else
                value.Append(item);
            if (value.Length > 32_767)
                throw new InvalidDataException("字段超出单元格长度限制。");
        }
        if (quoted)
            throw new InvalidDataException("分隔文本存在未闭合的引号。");
        if (!atEndOfRow)
            yield return (row, column, value.ToString());
    }

    public static string Escape(string value, char separator) =>
        value.IndexOfAny([separator, '"', '\r', '\n']) >= 0 ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : value;

    internal static bool PotentialFormula(string text) => text.AsSpan().TrimStart() is [var first, ..] && first is '=' or '+' or '-' or '@';

    internal static CellValueKind ImportKind(string text)
    {
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            && double.IsFinite(value) && text == value.ToString("G", CultureInfo.InvariantCulture))
            return CellValueKind.Number;
        if (text is "TRUE" or "FALSE")
            return CellValueKind.Boolean;
        return CellValueKind.Text;
    }

    internal static string Write(WorkbookDocument workbook, char separator, CancellationToken token) =>
        Write(workbook, ExportSheet(workbook), separator, CultureInfo.InvariantCulture, writeFormulas: false,
            protectFormulaLikeText: true, token);

    internal static string Write(WorkbookDocument workbook, Worksheet sheet, char separator, CultureInfo culture,
        bool writeFormulas, bool protectFormulaLikeText, CancellationToken token)
    {
        if (sheet.Cells.IsEmpty)
            return "";
        var calculation = new WorkbookCalculation(workbook);
        var used = sheet.Cells.Keys.Concat(calculation.CalculatedDestinations(sheet.Id)).ToHashSet();
        int endRow = used.Max(address => address.Row), endColumn = used.Max(address => address.Column);
        if ((long)(endRow + 1) * (endColumn + 1) > 2_000_000)
            throw new InvalidDataException("工作表矩形区域过大，无法导出为分隔文本。");
        var result = new StringBuilder();
        for (int row = 0; row <= endRow; row++)
        {
            token.ThrowIfCancellationRequested();
            for (int column = 0; column <= endColumn; column++)
            {
                if (column > 0)
                    result.Append(separator);
                var address = new CellAddress(row, column);
                if (!used.Contains(address))
                    continue;
                if (writeFormulas && sheet.Cells.GetValueOrDefault(address) is { IsFormula: true } cell)
                {
                    result.Append(Escape(cell.Input, separator));
                    continue;
                }
                var value = calculation.Value(sheet.Id, address);
                string display = value.Display(culture: culture);
                if (protectFormulaLikeText && value.Kind == FormulaValueKind.Text && PotentialFormula(display))
                    display = "'" + display;
                result.Append(Escape(display, separator));
            }
            result.Append("\r\n");
        }
        return result.ToString();
    }

    internal static Worksheet ExportSheet(WorkbookDocument workbook) =>
        workbook.Sheets.FirstOrDefault(sheet => sheet.IsVisible && !sheet.IsChartSheet) ??
        throw new InvalidOperationException("工作簿需要至少一张可见数据工作表才能导出分隔文本。");
}
