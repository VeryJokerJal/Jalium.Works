using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public sealed record WordEditingTarget(Guid Id, TextRangePoint Start, TextRangePoint End, string Label, bool CanEdit, bool IsFormField);

public static partial class WordSdk
{
    public static TextEditingProtection? GetEditingProtection(WorksSession session, long? revision = null) =>
        GetDocument(session, revision).EditingProtection;

    public static ImmutableArray<TextEditableRange> GetEditableRanges(WorksSession session, long? revision = null) =>
        GetDocument(session, revision).EditableRanges;

    public static EditResult SetEditingProtection(WorksSession session, TextEditingProtection? protection, long? expectedRevision = null) =>
        ApplyProtectionEdit(session, new SetTextEditingProtection(protection), expectedRevision);

    /// <summary>Applies an active Word editing restriction that requires a password to remove.</summary>
    public static Task<EditResult> SetEditingProtectionWithPasswordAsync(WorksSession session, TextEditingProtection protection,
        string password, long? expectedRevision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(protection);
        ArgumentNullException.ThrowIfNull(password);
        if (!protection.IsActive || !Enum.IsDefined(protection.Mode) || protection.Mode == TextEditingMode.Unsupported ||
            protection.NativeMarkup is not null || protection.PasswordKey is not null)
            throw new ArgumentException("请选择可启用密码的编辑限制。", nameof(protection));

        return session.RunTextEditingProtectionAsync(async token =>
        {
            token.ThrowIfCancellationRequested();
            var snapshot = session.GetSnapshot(expectedRevision);
            if (snapshot.Document is not TextDocument document)
                throw new ArgumentException("编辑限制需要 Word 会话。", nameof(session));
            if (session.State == WorksSessionState.ReadOnly || document.EditingProtection?.RequiresNativeUnlock == true)
                throw new UnauthorizedAccessException("当前会话不能改写编辑限制。");

            var key = await Task.Run(() => WordEditingProtectionKey.Create(password, token), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var edit = new SetTextEditingProtection(protection with { PasswordKey = key });
            return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.protection", [edit]));
        }, cancellationToken);
    }

    /// <summary>Verifies the edit-restriction password locally and removes the restriction at the specified revision.</summary>
    public static Task<EditResult> RemoveEditingProtectionAsync(WorksSession session, string password, long? expectedRevision = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(password);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not TextDocument)
            throw new ArgumentException("编辑限制需要 Word 会话。", nameof(session));
        return session.RemoveTextEditingProtectionAsync(password, snapshot.Revision, cancellationToken);
    }

    public static EditResult SetEditableRanges(WorksSession session, ImmutableArray<TextEditableRange> ranges, long? expectedRevision = null) =>
        ApplyProtectionEdit(session, new SetTextEditableRanges(ranges), expectedRevision);

    public static EditResult FillContentControl(WorksSession session, Guid paragraphId, Guid controlId, TextContentControlValue value,
        RasterAsset? asset = null, long? expectedRevision = null) =>
        ApplyProtectionEdit(session, new FillTextContentControl(paragraphId, controlId, value, asset), expectedRevision);

    /// <summary>Replaces a precise text range under the document's current editing and change tracking rules.</summary>
    public static EditResult ReplaceEditableText(WorksSession session, Guid paragraphId, int start, int length,
        ImmutableArray<TextRun> replacement, string author, long? expectedRevision = null) =>
        ApplyProtectionEdit(session, CreateEditableTextReplacement(paragraphId, start, length, replacement, author), expectedRevision);

    private static ReviseText CreateEditableTextReplacement(Guid paragraphId, int start, int length,
        ImmutableArray<TextRun> replacement, string author) =>
        new(paragraphId, start, length, replacement, author.Trim(), DateTimeOffset.UtcNow, Guid.NewGuid())
        {
            RespectTracking = true
        };

    /// <summary>Returns editing targets in body order for the selected protection mode.</summary>
    public static ImmutableArray<WordEditingTarget> GetEditingTargets(WorksSession session, long? revision = null) =>
        EditingTargets(GetDocument(session, revision));

    internal static ImmutableArray<WordEditingTarget> EditingTargets(TextDocument document)
    {
        var protection = document.EditingProtection;
        if (protection is { IsActive: true, Mode: TextEditingMode.FillForms })
        {
            var fields = ImmutableArray.CreateBuilder<WordEditingTarget>();
            foreach (var paragraph in document.Paragraphs)
            {
                int offset = 0;
                foreach (var run in paragraph.Runs)
                {
                    if (run.ContentControl is { } control)
                        fields.Add(new(control.Id, new(paragraph.Id, offset), new(paragraph.Id, offset + run.Text.Length),
                            control.Title.Length == 0 ? control.DisplayText() : control.Title,
                            TextEditingProtectionPolicy.CanFill(document) && control.AllowsValueEdit &&
                            (!protection.RestrictFormatting || control.Kind is not (TextControlKind.RichText or TextControlKind.Picture)), true));
                    offset += run.Text.Length;
                }
            }
            return fields.ToImmutable();
        }
        if (document.EditableRanges.IsEmpty) return [];
        var order = document.Paragraphs.Select((paragraph, index) => (paragraph.Id, index)).ToDictionary(item => item.Id, item => item.index);
        return document.EditableRanges.Where(range => order.ContainsKey(range.Start.ParagraphId) && order.ContainsKey(range.End.ParagraphId))
            .OrderBy(range => order[range.Start.ParagraphId]).ThenBy(range => range.Start.Offset)
            .Select(range => new WordEditingTarget(range.Id, range.Start, range.End,
                range.GrantsEveryone ? "所有人" : range.Editor ?? range.Group ?? "原生权限区域",
                range.GrantsEveryone && (protection is not { IsActive: true } || protection.Mode == TextEditingMode.ReadOnly), false))
            .ToImmutableArray();
    }

    private static EditResult ApplyProtectionEdit(WorksSession session, DocumentEdit edit, long? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new ApplyRequest(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.protection", [edit]));
    }
}
