using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public enum SavePreflightState { Ready, PreservesSource, RequiresConfirmation, RequiresNewDestination, ReadOnly, Unsupported }

/// <summary>Describes saving the captured document revision to a file or stream.</summary>
/// <remarks>Approve this plan on the session that created it. Runtime I/O and source integrity checks still run at save time.</remarks>
public sealed record SavePreflight(Guid DocumentId, long Revision, string? Destination, DocumentFormat? Format,
    SavePreflightState State, ImmutableArray<CompatibilityNotice> Notices, bool PasswordRequested, bool IsOriginal,
    bool IsExactCopy, string? Code = null, string? Message = null)
{
    internal Guid SaveSessionId { get; init; }
    internal string? SourceDigest { get; init; }
}

public static partial class DocumentStore
{
    private const string UnsupportedSaveExtension = "文件扩展名不在当前保存格式范围内。";
    private const string ReadOnlySaveOriginal = "原文件处于只读模式，请使用另存副本。";
    private const string ExternalSaveOriginalLoss = "当前格式有保真差异。请将编辑结果另存到新文件，源文件会保留。";

    /// <summary>Checks the save plan for a normalized destination without opening or writing files.</summary>
    public static SavePreflight PreflightSave(DocumentSession session, string path, bool protectWithPassword = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        string target = Path.GetFullPath(path);
        return AssessSave(session, session.Capture(), target, null, protectWithPassword).Decision;
    }

    /// <summary>Checks the selected format for a stream copy without opening or writing files.</summary>
    public static SavePreflight PreflightSave(DocumentSession session, DocumentFormat format, bool protectWithPassword = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        return AssessSave(session, session.Capture(), null, format, protectWithPassword).Decision;
    }

    /// <summary>Copies the approved document revision to a caller-owned stream.</summary>
    public static Task<WriteReceipt> WriteCopyWithPreflightAsync(DocumentSession session, Stream output, SavePreflight preflight,
        bool allowLoss = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preflight);
        return WriteCopyAsync(session, output, preflight.Format, allowLoss, null, false, null, cancellationToken, preflight);
    }

    /// <summary>Copies the approved document revision with an opening password.</summary>
    public static Task<WriteReceipt> WriteProtectedCopyWithPreflightAsync(DocumentSession session, Stream output, SavePreflight preflight,
        string password, bool allowLoss = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preflight);
        ArgumentNullException.ThrowIfNull(password);
        return WriteCopyAsync(session, output, preflight.Format, allowLoss, null, false, password, cancellationToken, preflight);
    }

    private readonly record struct SaveAssessment(SavePreflight Decision, SavePreview? Preview,
        SourceSavePlan Plan, Exception? Rejection);

    private static SaveAssessment AssessSave(DocumentSession session,
        (DocumentSnapshot Snapshot, string? Path, SourceFile? Source, WorkbookSaveView View, OfficePackageEncryption? Protection) capture,
        string? target, DocumentFormat? streamFormat, bool passwordRequested, OfficeDocument? documentOverride = null)
    {
        var document = documentOverride ?? capture.Snapshot.Document;
        bool isOriginal = target is not null && PathsEqual(target, capture.Path);
        var format = target is null ? streamFormat : FindTargetFormat(target, capture.Path, capture.Source);
        if (NeedsNewNativeDestination(capture.Source, document, isOriginal))
        {
            var legacy = ProtectedLegacySave();
            var notice = legacy.Notices[0];
            return Answer(SavePreflightState.RequiresNewDestination, legacy, code: notice.Code, message: notice.Message,
                rejection: LegacyOriginal());
        }
        if (isOriginal && session.IsReadOnly)
            return Answer(SavePreflightState.ReadOnly, code: "PERMISSION_DENIED", message: ReadOnlySaveOriginal,
                rejection: new IOException(ReadOnlySaveOriginal));
        if (format is not { } selected)
            return Answer(SavePreflightState.Unsupported, code: "FORMAT_UNSUPPORTED", message: UnsupportedSaveExtension,
                rejection: new NotSupportedException(UnsupportedSaveExtension));

        try { CheckPasswordProtectionFormat(selected, passwordRequested); }
        catch (NotSupportedException error)
        {
            return Answer(SavePreflightState.Unsupported, code: "PASSWORD_PROTECTION_UNSUPPORTED", message: error.Message,
                rejection: error);
        }

        SavePreview preview;
        SourceSavePlan plan;
        try
        {
            preview = PreviewCapturedSave(document, capture.Source, session.Notices, selected, capture.View, capture.Protection,
                isOriginal, out plan);
        }
        catch (NotSupportedException error)
        {
            return Answer(SavePreflightState.Unsupported, code: "FORMAT_UNSUPPORTED", message: error.Message,
                rejection: error);
        }
        var loss = preview.Notices.FirstOrDefault(notice => notice.Impact == CompatibilityImpact.PotentialLoss);
        if (preview.RequiresNewDestination)
            return Answer(SavePreflightState.RequiresNewDestination, preview, plan,
                loss?.Code ?? "SAVE_NEW_DESTINATION_REQUIRED", loss?.Message);
        if (loss is not null && isOriginal && capture.Source is { FromExternal: true })
            return Answer(SavePreflightState.RequiresNewDestination, preview, plan,
                "SAVE_NEW_DESTINATION_REQUIRED", ExternalSaveOriginalLoss);
        if (loss is not null)
            return Answer(SavePreflightState.RequiresConfirmation, preview, plan, "EXPORT_LOSS_BLOCKED", loss.Message);
        return Answer(plan.KeepsSource ? SavePreflightState.PreservesSource : SavePreflightState.Ready, preview, plan);

        SaveAssessment Answer(SavePreflightState state, SavePreview? savePreview = null, SourceSavePlan sourcePlan = default,
            string? code = null, string? message = null, Exception? rejection = null)
        {
            bool exactCopy = sourcePlan.ExactCopy && !passwordRequested &&
                (capture.Protection is null || format is { } output && SupportsPasswordProtection(output));
            var decision = new SavePreflight(capture.Snapshot.Document.Id, capture.Snapshot.Revision, target, format, state,
                savePreview?.Notices ?? [], passwordRequested, isOriginal, exactCopy, code, message)
            {
                SaveSessionId = session.SaveSessionId,
                SourceDigest = capture.Source?.Digest
            };
            return new(decision, savePreview, sourcePlan, rejection);
        }
    }

    private static SavePreview PreviewCapturedSave(OfficeDocument document, SourceFile? source,
        ImmutableArray<CompatibilityNotice> notices, DocumentFormat format, WorkbookSaveView view,
        OfficePackageEncryption? protection, bool isOriginal, out SourceSavePlan plan)
    {
        var preview = Preview(document, source, notices, format, view, out plan);
        if (isOriginal && preview.Notices.Any(notice => notice.Code is "PPT-POSTER-CONVERSION" or "XLS-OBJECT-SOURCE"))
            preview = preview with { RequiresNewDestination = true };
        return ProtectBinaryWorkbookSource(PreviewPasswordProtection(preview, protection), source, isOriginal);
    }

    private static void CheckPreflightBinding(SavePreflight? approval, DocumentSession session, DocumentSnapshot snapshot,
        string? target, bool passwordRequested)
    {
        if (approval is not null && (approval.SaveSessionId != session.SaveSessionId || approval.DocumentId != snapshot.Document.Id ||
            approval.Revision != snapshot.Revision || !PathsEqual(approval.Destination, target) || approval.PasswordRequested != passwordRequested))
            throw SavePreflightChanged();
    }

    private static (SavePreview Preview, SourceSavePlan Plan) RequireSavePlan(SaveAssessment assessment, SavePreflight? approval, bool allowLoss)
    {
        var decision = assessment.Decision;
        if (approval is not null && (approval.SourceDigest != decision.SourceDigest ||
            approval.Format != decision.Format || approval.State != decision.State ||
            approval.IsOriginal != decision.IsOriginal || approval.IsExactCopy != decision.IsExactCopy ||
            approval.Code != decision.Code || approval.Message != decision.Message || approval.Notices.IsDefault ||
            !approval.Notices.SequenceEqual(decision.Notices)))
            throw SavePreflightChanged();
        if (assessment.Rejection is { } rejection)
            throw rejection;
        var preview = assessment.Preview!;
        if (preview.RequiresNewDestination || preview.RequiresConfirmation && !allowLoss)
            throw new CompatibilityException(preview);
        if (decision.State == SavePreflightState.RequiresNewDestination)
            throw new IOException(ExternalSaveOriginalLoss);
        return (preview, assessment.Plan);
    }

    private static EditConflictException SavePreflightChanged() =>
        new("文档、目标或保存能力已变化。请重新检查并确认保存。");
}
