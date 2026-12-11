using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public enum WordEditPreflightStatus { Ready, ReadOnly, Blocked, NoChanges }

/// <summary>A field fill or text replacement checked against one Word session and revision.</summary>
public sealed class WordEditPreflight
{
    private readonly WeakReference<DocumentSession> _session;

    internal WordEditPreflight(DocumentSession session, DocumentSnapshot snapshot, DocumentEdit edit,
        WordEditPreflightStatus status, WorksDiagnostic? diagnostic, Guid? conflictTargetId)
    {
        _session = new(session);
        Edit = edit;
        DocumentId = snapshot.Document.Id;
        Revision = snapshot.Revision;
        Status = status;
        Diagnostic = diagnostic;
        ConflictTargetId = conflictTargetId;
    }

    internal DocumentEdit Edit { get; }
    public Guid DocumentId { get; }
    public long Revision { get; }
    public ImmutableArray<Guid> Targets => Edit.Targets;
    public WordEditPreflightStatus Status { get; }
    public bool IsReady => Status == WordEditPreflightStatus.Ready;
    public WorksDiagnostic? Diagnostic { get; }
    /// <summary>The associated field that blocked this edit, when the validator can identify it.</summary>
    public Guid? ConflictTargetId { get; }

    internal void RequireReady(DocumentSession session)
    {
        if (!_session.TryGetTarget(out var owner) || !ReferenceEquals(owner, session))
            throw WorksSdk.Error("REVISION_CONFLICT", "word-edit", "编辑预检属于另一份文档会话。", "重新检查当前文档。", true);
        if (!IsReady)
            throw new WorksSdkException(Diagnostic!);
    }
}

public static partial class WordSdk
{
    /// <summary>Checks the proposed field value, linked fields and document protection at the selected revision.</summary>
    public static Task<WordEditPreflight> PreflightFillContentControlAsync(WorksSession session, Guid paragraphId,
        Guid controlId, TextContentControlValue value, RasterAsset? asset = null, long? revision = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(value);
        var edit = new FillTextContentControl(paragraphId, controlId, value, asset);
        return session.Start(token => PreflightEditAsync(session.GetEditorSession(), session.GetSnapshot(revision), edit, token),
            cancellationToken, "word-edit");
    }

    /// <summary>Checks a precise UTF-16 range replacement under the current protection and revision rules.</summary>
    public static Task<WordEditPreflight> PreflightReplaceEditableTextAsync(WorksSession session, Guid paragraphId,
        int start, int length, ImmutableArray<TextRun> replacement, string author, long? revision = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(author);
        var edit = CreateEditableTextReplacement(paragraphId, start, length, replacement, author);
        return session.Start(token => PreflightEditAsync(session.GetEditorSession(), session.GetSnapshot(revision), edit, token),
            cancellationToken, "word-edit");
    }

    /// <summary>Applies the checked edit through the normal revision-checked transaction.</summary>
    public static EditResult ApplyEditWithPreflight(WorksSession session, WordEditPreflight preflight, Guid? idempotencyKey = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preflight);
        preflight.RequireReady(session.GetEditorSession());
        return session.ApplyCommands(new(preflight.DocumentId, preflight.Revision, idempotencyKey ?? Guid.NewGuid(),
            "word.protection", [preflight.Edit]));
    }

    internal static Task<WordEditPreflight> PreflightEditAsync(DocumentSession session, DocumentSnapshot snapshot,
        DocumentEdit edit, CancellationToken token = default) =>
        Task.Run(() => InspectEdit(session, snapshot, edit, token), token);

    internal static EditResult ApplyEditWithPreflight(DocumentSession session, WordEditPreflight preflight)
    {
        preflight.RequireReady(session);
        return session.Execute(new EditCommand(Guid.NewGuid(), preflight.DocumentId, preflight.Revision,
            "local", preflight.Edit, "Desktop"));
    }

    private static WordEditPreflight InspectEdit(DocumentSession session, DocumentSnapshot snapshot, DocumentEdit edit,
        CancellationToken token)
    {
        const string location = "word-edit";
        token.ThrowIfCancellationRequested();
        if (session.IsReadOnly)
            return Result(WordEditPreflightStatus.ReadOnly, WorksSdk.Diagnostic("PERMISSION_DENIED", location,
                "会话为只读，无法编辑文档。", "使用允许编辑的副本。"));
        if (snapshot.Document is not TextDocument document)
            return Blocked("DOCUMENT_KIND_MISMATCH", "当前文档不是 Word 文档。", "使用 Word 文档会话。");

        try
        {
            var projected = DocumentSession.PrepareEdit(snapshot, edit, token);
            if (ReferenceEquals(projected, document))
                return Result(WordEditPreflightStatus.NoChanges, WorksSdk.Diagnostic("WORD_EDIT_NO_CHANGES", location,
                    "当前输入与文档内容相同。", "修改输入后重新检查。", severity: WorksSeverity.Information));
            return Result(WordEditPreflightStatus.Ready);
        }
        catch (TextBoundFieldConflictException error)
        {
            return Blocked("WORD_LINKED_FIELD_LOCKED", error.Message, "检查关联字段的绑定或编辑限制。", error.ControlId);
        }
        catch (UnauthorizedAccessException error)
        {
            return Blocked("PERMISSION_DENIED", error.Message, "选择可编辑的字段或范围。");
        }
        catch (InvalidDataException error) when (error.Message.Contains("预算", StringComparison.Ordinal))
        {
            return Result(WordEditPreflightStatus.Blocked, WorksSdk.Fault(error, location).Diagnostic);
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException)
        {
            return Blocked("WORD_EDIT_INVALID_VALUE", error.Message, "调整字段值或替换范围后重试。");
        }
        catch (EditConflictException error)
        {
            return Result(WordEditPreflightStatus.Blocked, WorksSdk.Fault(error, location).Diagnostic);
        }
        catch (InvalidOperationException error)
        {
            return Blocked("WORD_EDIT_CONFLICT", error.Message, "检查范围中的现有字段或修订。");
        }

        WordEditPreflight Blocked(string code, string message, string action, Guid? conflictTargetId = null) =>
            Result(WordEditPreflightStatus.Blocked, WorksSdk.Diagnostic(code, location, message, action), conflictTargetId);

        WordEditPreflight Result(WordEditPreflightStatus status, WorksDiagnostic? diagnostic = null, Guid? conflictTargetId = null)
        {
            token.ThrowIfCancellationRequested();
            return new(session, snapshot, edit, status, diagnostic, conflictTargetId);
        }
    }
}
