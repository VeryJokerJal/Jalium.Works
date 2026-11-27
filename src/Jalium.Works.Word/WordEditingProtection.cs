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

    public static EditResult SetEditableRanges(WorksSession session, ImmutableArray<TextEditableRange> ranges, long? expectedRevision = null) =>
        ApplyProtectionEdit(session, new SetTextEditableRanges(ranges), expectedRevision);

    public static EditResult FillContentControl(WorksSession session, Guid paragraphId, Guid controlId, TextContentControlValue value,
        RasterAsset? asset = null, long? expectedRevision = null) =>
        ApplyProtectionEdit(session, new FillTextContentControl(paragraphId, controlId, value, asset), expectedRevision);

    /// <summary>Replaces a precise text range under the document's current editing and change tracking rules.</summary>
    public static EditResult ReplaceEditableText(WorksSession session, Guid paragraphId, int start, int length,
        ImmutableArray<TextRun> replacement, string author, long? expectedRevision = null) =>
        ApplyProtectionEdit(session, new ReviseText(paragraphId, start, length, replacement, author.Trim(),
            DateTimeOffset.UtcNow, Guid.NewGuid()) { RespectTracking = true }, expectedRevision);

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
