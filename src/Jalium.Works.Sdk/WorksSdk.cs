using System.Collections.Immutable;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Sdk;

public sealed record WorksSaveRecovery(WorksSession Session, bool DestinationCommitted);

public static partial class WorksSdk
{
    public const int ProtocolVersion = 1;

    public static WorksSession Create(DocumentKind kind) => new(DocumentSession.Create(kind));
    public static WorksSession FromDocument(OfficeDocument document) => new(DocumentSession.FromDocument(document));

    /// <summary>Builds an independent PDF from the specified source pages.</summary>
    public static Task<PdfPageComposition> ComposePdfPagesAsync(ImmutableArray<PdfDocument> sources,
        ImmutableArray<PdfPagePlacement> pages, string title, bool allowLoss = false, CancellationToken cancellationToken = default)
        => Guard(() => PdfPageComposer.ComposeAsync(sources, pages, title, allowLoss, cancellationToken), "pdf-pages");

    public static Task<WorksSession> OpenAsync(string path, CancellationToken cancellationToken = default)
        => Guard(async () => new WorksSession(await DocumentStore.OpenAsync(path, cancellationToken).ConfigureAwait(false)), "open");

    /// <summary>Open the verified completed save, or recover the unsaved working snapshot as an independent session.</summary>
    public static Task<WorksSaveRecovery> RecoverSaveAsync(string recoveryPath, CancellationToken cancellationToken = default)
        => Guard(async () =>
        {
            var recovery = await DocumentStore.RecoverSaveAsync(recoveryPath, cancellationToken).ConfigureAwait(false);
            return new WorksSaveRecovery(new(recovery.Session), recovery.DestinationCommitted);
        }, "recover-save");

    public static Task<WorksSession> OpenAsync(Stream input, WorksOpenOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return Guard(async () => new WorksSession(await DocumentStore.OpenAsync(input, options.FileNameHint,
            options.ReadOnly, options.MaximumBytes, cancellationToken).ConfigureAwait(false)), "open");
    }

    /// <summary>Opens an Office Open XML file encrypted with an Office Agile password.</summary>
    public static Task<WorksSession> OpenProtectedAsync(string path, string password, CancellationToken cancellationToken = default)
        => Guard(async () => new WorksSession(await DocumentStore.OpenProtectedAsync(path, password, cancellationToken).ConfigureAwait(false)), "open");

    /// <summary>Opens a password-protected Office package from a readable stream.</summary>
    public static Task<WorksSession> OpenProtectedAsync(Stream input, WorksOpenOptions options, string password,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return Guard(async () => new WorksSession(await DocumentStore.OpenProtectedAsync(input, options.FileNameHint, password,
            options.ReadOnly, options.MaximumBytes, cancellationToken).ConfigureAwait(false)), "open");
    }

    internal static async Task<T> Guard<T>(Func<Task<T>> action, string location)
    {
        try { return await action().ConfigureAwait(false); }
        catch (Exception error) when (error is not (OperationCanceledException or WorksSdkException or OutOfMemoryException))
        {
            throw Fault(error, location);
        }
    }

    internal static WorksSdkException Fault(Exception error, string location) => error switch
    {
        DocumentSessionClosedException => Error("SESSION_CLOSED", location, error.Message, "打开新的会话。", error: error),
        NativeSchemaException schema => NativeSchemaFault(schema, location),
        OfficePasswordRequiredException => Error("OFFICE_PASSWORD_REQUIRED", location, error.Message,
            "提供打开密码后重试。", true, error),
        OfficePasswordIncorrectException => Error("OFFICE_PASSWORD_INCORRECT", location, error.Message,
            "核对打开密码后重试。", true, error),
        OfficeIntegrityException => Error("OFFICE_ENCRYPTION_INTEGRITY", location, error.Message,
            "使用通过完整性验证的文件副本。", false, error),
        CompatibilityException compatible => new WorksSdkException(Diagnostic("EXPORT_LOSS_BLOCKED", location,
            "输出需要确认兼容性损失。", "检查差异报告，再选择保留原件或允许转换。"), compatible, compatible.Preview.Notices),
        EditConflictException when location == "save" => Error("REVISION_CONFLICT", location, error.Message,
            "重新检查当前文档和保存目标，再确认保存。", true, error),
        PdfAccessException pdf when location is "render-png" or "pdf-text-page" => pdf.Error switch
        {
            PdfAccessError.PasswordRequired => Error("PDF_PASSWORD_REQUIRED", location, pdf.Message, "授权读取 PDF 后重试。", true, error),
            PdfAccessError.InvalidPassword => Error("PDF_PASSWORD_INCORRECT", location, pdf.Message, "核对 PDF 口令后重试。", true, error),
            PdfAccessError.PermissionDenied => Error("PDF_PERMISSION_DENIED", location, pdf.Message, "使用有提取权限的授权或文档。", false, error),
            _ => Error("PDF_ENCRYPTION_UNSUPPORTED", location, pdf.Message, "使用受支持的 PDF 加密配置。", false, error)
        },
        EditConflictException when location == "render-png" => Error("REVISION_CONFLICT", location, error.Message,
            "重新预检指定页面，再导出 PNG。", true, error),
        EditConflictException when location == "pdf-text-page" => Error("REVISION_CONFLICT", location, error.Message,
            "重新读取当前 PDF 修订并取得对应授权。", true, error),
        EditConflictException => Error("REVISION_CONFLICT", location, "文档版本或编辑目标已变化。", "重新读取快照，再提交修改。", true, error),
        WorksheetValidationException validation => Error("CELL_VALIDATION_FAILED", validation.Address.ToString(), validation.Message,
            "按工作表的数据验证条件调整输入。", error: error),
        WorksheetSortConstraintException sort => Error(sort.Code, sort.Range?.ToString() ?? location, sort.Message,
            "按工作表结构调整排序范围和方向。", error: error),
        WorksheetMergeException merge => Error("MERGED_CELL_CONFLICT", merge.Range.ToString(), merge.Message,
            "调整合并范围或编辑左上单元格。", error: error),
        WorksheetRangeOverwriteException move => Error("RANGE_MOVE_OVERWRITE", move.Preview.Destination.ToString(), move.Message,
            "核对目标区域后确认覆盖，或选择其他位置。", error: error),
        WorksheetAdvancedFilterOverwriteException extract => Error("ADVANCED_FILTER_OVERWRITE", extract.Output.Range.ToString(), extract.Message,
            "预览提取范围后确认覆盖，或选择其他位置。", error: error),
        WorksheetSpillEditException spill => Error("SPILL_DESTINATION_READ_ONLY", spill.Address.ToString(), spill.Message,
            "修改或删除公式锚点。", error: error),
        WorksheetArrayEditException array => Error("FIXED_ARRAY_EDIT_CONFLICT", array.Range.ToString(), array.Message,
            "针对完整的固定数组范围操作。", error: error),
        WorksheetDataTableEditException table => Error("DATA_TABLE_EDIT_CONFLICT", table.Range.ToString(), table.Message,
            "在模拟运算表面板编辑或删除结果区域。", error: error),
        WorksheetPivotException pivot => Error("PIVOT_EDIT_CONFLICT", pivot.Address?.ToString() ?? location, pivot.Message,
            "检查数据透视表的源、字段和输出位置。", error: error),
        WordEditingPasswordException { Unsupported: true } => Error("WORD_EDIT_PASSWORD_UNSUPPORTED", location, error.Message,
            "使用支持源校验格式的应用处理编辑限制。", error: error),
        WordEditingPasswordException => Error("WORD_EDIT_PASSWORD_INCORRECT", location, error.Message,
            "核对编辑限制密码后重试。", true, error),
        SpreadsheetProtectionException protection => Error("WORKSHEET_PROTECTED",
            protection.Address?.ToString() ?? protection.SheetId?.ToString("D") ?? location, protection.Message,
            "使用可编辑区域，或先取消相应的保护。", error: error),
        TimeoutException when location is "pdf-archive" or "pdf-conformance" => Error("PDF_VALIDATION_TIMEOUT", location,
            "本地 PDF 验证达到超时限制。", "调整验证预算或重试。", true, error),
        SaveRecoveryException => Error("SAVE_RECOVERY_UNAVAILABLE", location, error.Message,
            "检查恢复位置后重试，也可以改用其他恢复目录。", true, error),
        InvalidDataException when error.Message.Contains("预算", StringComparison.Ordinal) => Error("RESOURCE_LIMIT", location,
            "文档超出当前操作的资源预算。", "拆分文档或缩小处理范围。", false, error),
        InvalidDataException or System.Text.Json.JsonException or System.Xml.XmlException or DecoderFallbackException => Error("DOCUMENT_CORRUPT", location,
            "文档或编辑数据的结构无效。", "检查原始数据，或使用另一份有效副本。", false, error),
        NotSupportedException => Error(location == "open" ? "FORMAT_UNSUPPORTED" : "FEATURE_UNSUPPORTED", location,
            error.Message, "查询当前版本的能力清单。", false, error),
        FileNotFoundException or DirectoryNotFoundException => Error("SOURCE_NOT_FOUND", location,
            "找不到指定的文件或目录。", "核对位置后重试。", false, error),
        UnauthorizedAccessException => Error("PERMISSION_DENIED", location, "没有访问资源所需的权限。", "检查会话和存储权限。", false, error),
        IOException => Error("IO_FAILED", location, "读取或写入文件失败。", "检查文件是否已被修改、存储是否可用，或使用其他位置。", true, error),
        ArgumentException => Error("INVALID_ARGUMENT", location, "请求参数超出支持范围。", "调整参数后重试。", false, error),
        DllNotFoundException => Error("PLATFORM_UNAVAILABLE", location, "找不到适用于当前平台的组件。", "检查运行时、体系结构和宿主所需的平台组件。", false, error),
        _ => Error("INTERNAL_ERROR", location, "操作未完成。", "使用诊断追踪标识查阅宿主日志。", false, error)
    };

    internal static WorksDiagnostic Diagnostic(string code, string location, string message, string action,
        bool retryable = false, WorksSeverity severity = WorksSeverity.Error)
        => new(code, severity, location, retryable, Guid.NewGuid().ToString("N"), message, action);

    internal static WorksSdkException Error(string code, string location, string message, string action,
        bool retryable = false, Exception? error = null)
        => new(Diagnostic(code, location, message, action, retryable), error);
}
