using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

public static partial class WorksSdk
{
    /// <summary>Reads and validates a JWORK file, returning its versions and an exact source fingerprint.</summary>
    public static Task<NativeMigrationPreview> PreviewNativeMigrationAsync(string path, CancellationToken cancellationToken = default) =>
        Guard(() => DocumentStore.PreviewNativeMigrationAsync(path, cancellationToken), "jwork-migration-preview");

    /// <summary>Writes a verified older JWORK file to a new path and preserves the source.</summary>
    public static Task<NativeMigrationReceipt> UpgradeNativeAsync(NativeMigrationPreview preview, string targetPath,
        CancellationToken cancellationToken = default) =>
        Guard(() => DocumentStore.UpgradeNativeAsync(preview, targetPath, cancellationToken), "jwork-migration");

    /// <summary>Opens a compatible recovery checkpoint as a separate editing session.</summary>
    public static Task<WorksSession> RecoverAsync(string path, CancellationToken cancellationToken = default) =>
        Guard(async () => new WorksSession(await DocumentStore.RecoverAsync(path, cancellationToken).ConfigureAwait(false)), "recovery");

    private static WorksSdkException NativeSchemaFault(NativeSchemaException schema, string location)
    {
        var (code, next, retryable) = schema.Failure switch
        {
            NativeSchemaFailure.UnsupportedEnvelope => ("JWORK_SCHEMA_UNSUPPORTED", "使用支持该文件模式的版本打开原件。", false),
            NativeSchemaFailure.UnsupportedModel => ("JWORK_MODEL_SCHEMA_UNSUPPORTED", "使用支持该文档模型的版本打开原件。", false),
            NativeSchemaFailure.UnrecognizedContent => ("JWORK_PAYLOAD_UNRECOGNIZED", "用生成此文件的版本打开，或恢复已验证的副本。", false),
            NativeSchemaFailure.LegacyOriginalProtected => ("JWORK_LEGACY_ORIGINAL_PROTECTED", "选择新文件名以保留旧版原件。", false),
            NativeSchemaFailure.SourceChanged => ("JWORK_MIGRATION_SOURCE_CHANGED", "重新预检源文件并使用新的预检结果。", true),
            NativeSchemaFailure.TargetExists => ("JWORK_MIGRATION_TARGET_EXISTS", "选择尚未使用的文件名。", false),
            NativeSchemaFailure.UpgradeNotRequired => ("JWORK_MIGRATION_NOT_REQUIRED", "使用当前的文件继续编辑。", false),
            _ => ("JWORK_RECOVERY_CONFLICT", "使用对应文档的恢复位置，或打开已有恢复副本。", false)
        };
        return Error(code, schema.PayloadPath ?? location, schema.Message, next, retryable, schema);
    }
}
