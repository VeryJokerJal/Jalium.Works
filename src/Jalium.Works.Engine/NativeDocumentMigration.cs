using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum NativeSchemaFailure
{
    UnsupportedEnvelope, UnsupportedModel, UnrecognizedContent, LegacyOriginalProtected,
    SourceChanged, TargetExists, UpgradeNotRequired, RecoveryConflict
}

public sealed class NativeSchemaException(NativeSchemaFailure failure, string message, int? version = null,
    Exception? innerException = null) : IOException(message, innerException)
{
    public NativeSchemaFailure Failure { get; } = failure;
    public int? Version { get; } = version;
    public string? PayloadPath => (InnerException as JsonException)?.Path is { Length: <= 512 } path ? path : null;
}

public sealed record NativeMigrationPreview(string SourcePath, DocumentKind Kind, Guid DocumentId, int SourceSchemaVersion,
    int TargetSchemaVersion, int ModelSchemaVersion, string SourceSha256, long SourceByteLength)
{
    public bool RequiresUpgrade => SourceSchemaVersion < TargetSchemaVersion;
}

public sealed record NativeMigrationReceipt(NativeMigrationPreview Source, string TargetPath, string TargetSha256, long TargetByteLength);

public static partial class DocumentStore
{
    private const int LegacySchemaVersion = 1;
    public const int ModelSchemaVersion = 1;
    public const int RecoverySchemaVersion = 2;

    private static readonly DocumentJson StrictNativeJson = new(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        MaxDepth = 48,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    });

    /// <summary>Checks the complete native package and identifies the source bytes that may be upgraded.</summary>
    public static async Task<NativeMigrationPreview> PreviewNativeMigrationAsync(string path, CancellationToken cancellationToken = default)
    {
        var source = Path.GetFullPath(path);
        var bytes = await ReadFileAsync(source, cancellationToken).ConfigureAwait(false);
        return await Task.Run(() => InspectNativeForMigration(source, bytes, cancellationToken).Preview, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Upgrades a validated JWORK package to a new path. The original and any existing destination are preserved.</summary>
    public static async Task<NativeMigrationReceipt> UpgradeNativeAsync(NativeMigrationPreview preview, string targetPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        string source = Path.GetFullPath(preview.SourcePath), target = Path.GetFullPath(targetPath);
        if (!string.Equals(Path.GetExtension(target), Extension(DocumentFormat.Works), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("升级后的文件需要 .jwork 扩展名。", nameof(targetPath));
        if (PathsEqual(source, target))
            throw LegacyOriginal();
        if (!preview.RequiresUpgrade)
            throw new NativeSchemaException(NativeSchemaFailure.UpgradeNotRequired, "源文件已使用当前的 JWORK 模式。", preview.SourceSchemaVersion);

        byte[] bytes;
        try { bytes = await ReadFileAsync(source, cancellationToken).ConfigureAwait(false); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw ChangedMigrationSource(error);
        }
        if (!string.Equals(Digest(bytes), preview.SourceSha256, StringComparison.Ordinal))
            throw ChangedMigrationSource();
        var inspected = await Task.Run(() =>
        {
            var (actual, document) = InspectNativeForMigration(source, bytes, cancellationToken);
            if (!actual.RequiresUpgrade)
                throw new NativeSchemaException(NativeSchemaFailure.UpgradeNotRequired, "源文件已使用当前的 JWORK 模式。", actual.SourceSchemaVersion);
            return (actual, upgraded: Write(document, DocumentFormat.Works, cancellationToken));
        }, cancellationToken).ConfigureAwait(false);

        await WithDestinationAsync(target, async () =>
        {
            if (File.Exists(target) || Directory.Exists(target))
                throw new NativeSchemaException(NativeSchemaFailure.TargetExists, "升级目标已存在。请选择新的文件名。");
            await AtomicFile.WriteVerifiedAsync(target, inspected.upgraded, overwrite: false,
                token => VerifyMigrationSourceAsync(source, preview.SourceSha256, token), cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

        return new(inspected.actual, target, Digest(inspected.upgraded), inspected.upgraded.Length);
    }

    private static (NativeMigrationPreview Preview, OfficeDocument Document) InspectNativeForMigration(string path, byte[] bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var (document, version) = DecodeNativeDocument(bytes);
        return (new(path, document.Kind, document.Id, version, SchemaVersion, ModelSchemaVersion, Digest(bytes), bytes.Length), document);
    }

    internal static (OfficeDocument Document, int Version) DecodeNativeDocument(ReadOnlySpan<byte> bytes)
    {
        if (!bytes.StartsWith(PackageMarker))
            throw new InvalidDataException("所选文件不是 JWORK 文档。");
        var (document, version) = ReadNativePackage(bytes[PackageMarker.Length..]);
        DocumentValidation.Validate(document);
        return (document, version);
    }

    private static async Task VerifyMigrationSourceAsync(string path, string expected, CancellationToken token)
    {
        try
        {
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (input.Length > MaximumFileBytes ||
                !string.Equals(Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(input, token).ConfigureAwait(false)),
                    expected, StringComparison.Ordinal))
                throw ChangedMigrationSource();
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw ChangedMigrationSource(error);
        }
    }

    private static NativeSchemaException ChangedMigrationSource(Exception? inner = null) =>
        new(NativeSchemaFailure.SourceChanged, "源文件在预览后发生变化。请重新预检。", innerException: inner);

    private static NativeSchemaException LegacyOriginal() =>
        new(NativeSchemaFailure.LegacyOriginalProtected, "旧版 JWORK 原件受保护。请另存为新的 JWORK 文件。", LegacySchemaVersion);

    private static bool NeedsNewNativeDestination(SourceFile? source, OfficeDocument document, bool samePath) =>
        samePath && source?.NativeVersion == LegacySchemaVersion && !ReferenceEquals(document, source.Original);

    private static ImmutableArray<CompatibilityNotice> NativeNotices(int version) => version == LegacySchemaVersion
        ? [new("JWORK_LEGACY_SCHEMA", "JWORK", CompatibilityImpact.Information, "已读取旧版 JWORK。编辑内容可另存为新版，原件会保留。")]
        : [];

    private static SavePreview ProtectedLegacySave() => new(DocumentFormat.Works,
        [new("JWORK_UPGRADE_COPY_REQUIRED", "JWORK", CompatibilityImpact.PotentialLoss, "请将编辑后的旧版 JWORK 另存为新版副本。原件会保留。")])
        { RequiresNewDestination = true };

    private static async Task ProtectNativeDestinationAsync(string path, CancellationToken token)
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        byte[] marker = new byte[PackageMarker.Length];
        int markerLength = await input.ReadAtLeastAsync(marker, marker.Length, throwOnEndOfStream: false, token).ConfigureAwait(false);
        if (markerLength != marker.Length || !marker.AsSpan().SequenceEqual(PackageMarker)) return;
        long length = input.Length;
        if (length > MaximumFileBytes) throw new InvalidDataException("目标文件超过当前 96 MB 导入预算。");
        if (length < marker.Length) throw new IOException("目标文件在检查期间已变化。");
        byte[] payload = GC.AllocateUninitializedArray<byte>((int)length - marker.Length);
        await input.ReadExactlyAsync(payload, token).ConfigureAwait(false);
        if (input.ReadByte() != -1) throw new IOException("目标文件在检查期间已变化。");
        var (document, version) = ReadNativePackage(payload);
        if (version != SchemaVersion) throw LegacyOriginal();
        DocumentValidation.Validate(document);
    }

    private static (OfficeDocument Document, int Version) ReadNativePackage(ReadOnlySpan<byte> payload)
    {
        int version = ReadEnvelopeVersion(payload, SchemaVersion);
        try
        {
            var document = (version == LegacySchemaVersion
                ? JsonSerializer.Deserialize(payload, StrictNativeJson.LegacyNativePackage)?.Document
                : JsonSerializer.Deserialize(payload, StrictNativeJson.CurrentNativePackage)?.Model) ?? throw UnrecognizedContent(version);
            return (version == LegacySchemaVersion ? LegacyDocumentModel.Upgrade(document) : document, version);
        }
        catch (JsonException error) { throw UnrecognizedContent(version, error); }
    }

    private static RecoveryRecord ReadNativeRecovery(ReadOnlySpan<byte> payload)
    {
        int version = ReadEnvelopeVersion(payload, RecoverySchemaVersion);
        try
        {
            var record = version == LegacySchemaVersion
                ? JsonSerializer.Deserialize(payload, StrictNativeJson.RecoveryRecord)
                : JsonSerializer.Deserialize(payload, StrictNativeJson.CurrentRecoveryPackage) is { } current
                    ? new RecoveryRecord(version, current.SavedAt, current.OriginalPath, current.Title, current.Revision, current.Model)
                    { Prepared = current.Prepared }
                    : null;
            if (record is not { Revision: >= 0, Document: not null, Title: not null } || record.SavedAt == default)
                throw UnrecognizedContent(version);
            return version == LegacySchemaVersion ? record with { Document = LegacyDocumentModel.Upgrade(record.Document) } : record;
        }
        catch (JsonException error) { throw UnrecognizedContent(version, error); }
    }

    private static int ReadEnvelopeVersion(ReadOnlySpan<byte> payload, int supportedVersion)
    {
        int? envelope = null, model = null;
        try
        {
            var reader = new Utf8JsonReader(payload, new JsonReaderOptions { MaxDepth = 48 });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw UnrecognizedContent();
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                bool isEnvelope = reader.ValueTextEquals("schemaVersion"u8);
                bool isModel = reader.ValueTextEquals("modelSchemaVersion"u8);
                if (!reader.Read()) break;
                if (isEnvelope)
                {
                    envelope = IntegerVersion(ref reader);
                    if (envelope == LegacySchemaVersion) return LegacySchemaVersion;
                    if (envelope != supportedVersion)
                        throw new NativeSchemaException(NativeSchemaFailure.UnsupportedEnvelope,
                            $"文件模式版本 {envelope} 不受当前版本支持。文件已保留。", envelope);
                }
                else if (isModel) model = IntegerVersion(ref reader);
                else reader.Skip();
                if (envelope.HasValue && model.HasValue)
                {
                    if (model != ModelSchemaVersion)
                        throw new NativeSchemaException(NativeSchemaFailure.UnsupportedModel,
                            $"文档模型版本 {model} 不受当前版本支持。文件已保留。", model);
                    return envelope.Value;
                }
            }
            throw UnrecognizedContent(envelope);
        }
        catch (JsonException error) { throw UnrecognizedContent(envelope, error); }

        static int IntegerVersion(ref Utf8JsonReader reader) =>
            reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var version) && version > 0
                ? version : throw UnrecognizedContent();
    }

    private static NativeSchemaException UnrecognizedContent(int? version = null, JsonException? inner = null) =>
        new(NativeSchemaFailure.UnrecognizedContent, "文件含有未知或无效的模式数据。文件已保留。", version, inner);

    private static byte[] WriteNativePackage(OfficeDocument document) =>
        [..PackageMarker, ..JsonSerializer.SerializeToUtf8Bytes(new CurrentNativePackage(SchemaVersion, ModelSchemaVersion, document),
            StrictNativeJson.CurrentNativePackage)];

    internal sealed record LegacyNativePackage(int SchemaVersion, OfficeDocument Document);
    internal sealed record CurrentNativePackage(int SchemaVersion, int ModelSchemaVersion, OfficeDocument Model);
    internal sealed record CurrentRecoveryPackage(int SchemaVersion, int ModelSchemaVersion, DateTimeOffset SavedAt,
        string? OriginalPath, string Title, long Revision, OfficeDocument Model,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PreparedSave? Prepared = null);
}
