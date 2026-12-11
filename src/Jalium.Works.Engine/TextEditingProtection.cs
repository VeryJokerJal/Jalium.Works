using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum TextEditingMode { None, ReadOnly, FillForms, Comments, TrackedChanges, Unsupported }

public sealed record TextEditingProtection(TextEditingMode Mode, bool Enforced = true, bool RestrictFormatting = false,
    string? NativeMarkup = null)
{
    [JsonIgnore]
    public bool IsActive => Enforced && (Mode != TextEditingMode.None || RestrictFormatting);

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WordEditingProtectionKey? PasswordKey { get; init; }

    [JsonIgnore]
    public bool RequiresNativeUnlock => IsActive && (Mode == TextEditingMode.Unsupported || PasswordKey is not null ||
        NativeMarkup is { } xml && OpenXmlFormat.HasWordEditingPasswordMetadata(TextContentControls.ReadNative(xml, "documentProtection")));

    [JsonIgnore]
    public bool CanVerifyPassword => GetPasswordVerifier() is not null;

    internal WordEditingProtectionKey? GetPasswordVerifier()
    {
        if (!IsActive || Mode == TextEditingMode.Unsupported) return null;
        if (PasswordKey is not null) return PasswordKey.IsValid ? PasswordKey : null;
        return NativeMarkup is { } xml
            ? OpenXmlFormat.ReadWordEditingPassword(TextContentControls.ReadNative(xml, "documentProtection")) : null;
    }
}

public sealed record TextRangePoint(Guid ParagraphId, int Offset);

/// <summary>An editing exception bounded by UTF-16 positions in the final text view.</summary>
public sealed record TextEditableRange(Guid Id, TextRangePoint Start, TextRangePoint End, string? Group = "everyone",
    string? Editor = null, int? FirstColumn = null, int? LastColumn = null)
{
    [JsonIgnore]
    public bool GrantsEveryone => Group == "everyone" && Editor is null && FirstColumn is null && LastColumn is null;
}

public sealed record SetTextEditingProtection(TextEditingProtection? Protection) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("当前文档不支持编辑限制。");
        if (text.EditingProtection == Protection) return text;
        if (text.EditingProtection?.RequiresNativeUnlock == true)
            throw new UnauthorizedAccessException("编辑限制需要通过密码验证后才能更改或停止。");
        if (Protection is { Mode: TextEditingMode.Unsupported } || Protection?.NativeMarkup is not null)
            throw new InvalidDataException("只能通过命令设置受支持的编辑限制。");
        if (Protection is { IsActive: true, Mode: TextEditingMode.FillForms } && text.TrackTextRevisions)
            throw new InvalidOperationException("请先关闭修订记录，再开启表单保护。");
        var updated = text with
        {
            EditingProtection = Protection,
            TrackTextRevisions = Protection is { IsActive: true, Mode: TextEditingMode.TrackedChanges } || text.TrackTextRevisions
        };
        TextEditingProtectionPolicy.Validate(updated);
        return updated;
    }
}

public sealed class WordEditingPasswordException(string message, bool unsupported) : UnauthorizedAccessException(message)
{
    public bool Unsupported { get; } = unsupported;
}

internal sealed record VerifiedTextProtectionRemoval : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("当前文档不支持编辑限制。");
        return text.EditingProtection is { IsActive: true } ? text with { EditingProtection = null } : text;
    }
}

public sealed record SetTextEditableRanges(ImmutableArray<TextEditableRange> Ranges) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => Ranges.Select(range => range.Id).ToImmutableArray();

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("当前文档不支持可编辑区域。");
        var updated = text with { EditableRanges = Ranges };
        TextEditingProtectionPolicy.Validate(updated);
        return text.EditableRanges.SequenceEqual(Ranges) ? text : updated;
    }
}

public sealed record TextContentControlValue(string? Text = null, DateOnly? Date = null, bool? Checked = null,
    ImmutableArray<TextRun> RichRuns = default, TextPicture? Picture = null);

/// <summary>Updates the value of an existing form field without altering its definition.</summary>
public sealed record FillTextContentControl(Guid ParagraphId, Guid ControlId, TextContentControlValue Value,
    RasterAsset? Asset = null) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [ParagraphId, ControlId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("当前文档不支持表单填写。");
        var paragraph = text.Paragraphs.FirstOrDefault(item => item.Id == ParagraphId);
        var control = paragraph?.Runs.Select(run => run.ContentControl).FirstOrDefault(item => item?.Id == ControlId);
        if (control is not { AllowsValueEdit: true }) throw new UnauthorizedAccessException("此表单字段不可填写。");
        bool rich = !Value.RichRuns.IsDefaultOrEmpty;
        bool other = Value.Date.HasValue || Value.Checked.HasValue || Value.Picture is not null || Asset is not null;
        var updated = control.Kind switch
        {
            TextControlKind.PlainText or TextControlKind.DropDown or TextControlKind.ComboBox when !other && !rich =>
                control with { Text = Value.Text },
            TextControlKind.RichText when !other && (!rich || Value.Text is null) =>
                control with { Text = Value.Text, RichRuns = rich ? Value.RichRuns : [] },
            TextControlKind.Date when Value.Text is null && !rich && Value.Checked is null && Value.Picture is null && Asset is null =>
                control with { Date = Value.Date },
            TextControlKind.CheckBox when Value.Text is null && !rich && Value.Date is null && Value.Picture is null && Asset is null =>
                control with { Checked = Value.Checked },
            TextControlKind.Picture when Value.Text is null && !rich && Value.Date is null && Value.Checked is null =>
                control with { Picture = Value.Picture },
            _ => throw new InvalidDataException("表单值与字段类型不符。")
        };
        if (text.EditingProtection is { IsActive: true, RestrictFormatting: true } &&
            control.Kind is TextControlKind.RichText or TextControlKind.Picture)
            throw new UnauthorizedAccessException("此字段可能更改文档格式，因此不能在格式受限时填写。");
        var result = (TextDocument)new SetParagraphContentControl(ParagraphId, updated, Asset: Asset).Apply(text);
        if (TextContentControls.FindLockConflict(text, result.Paragraphs, result.Tables) is { } conflict)
            throw new TextBoundFieldConflictException(conflict.ControlId, $"该值会修改关联的锁定字段。{conflict.Message}");
        if (text.EditingProtection?.IsActive == true)
        {
            var current = TextContentControls.Controls(result.Paragraphs, result.Tables).ToDictionary(item => item.Id);
            var affected = TextContentControls.Controls([], text.Tables)
                .FirstOrDefault(item => TextContentControls.ValueChanged(item, current[item.Id]));
            if (affected is not null)
                throw new TextBoundFieldConflictException(affected.Id, "该值会修改受保护的表格字段。");
        }
        return result;
    }
}

internal sealed class TextBoundFieldConflictException(Guid controlId, string message) : UnauthorizedAccessException(message)
{
    internal Guid ControlId { get; } = controlId;
}

internal static class TextEditingProtectionPolicy
{
    internal const int MaximumRanges = 4096;
    private static readonly TextFormat PlainFormat = new();

    internal static void Validate(TextDocument document)
    {
        if (document.EditingProtection is { } protection)
        {
            if (!Enum.IsDefined(protection.Mode) || protection.Mode == TextEditingMode.Unsupported && protection.NativeMarkup is null ||
                protection is { IsActive: true, Mode: TextEditingMode.TrackedChanges } && !document.TrackTextRevisions ||
                protection.PasswordKey is { } key && (!protection.IsActive || protection.NativeMarkup is not null || !key.IsValid))
                throw new InvalidDataException("文档的编辑限制无效。");
            if (protection.NativeMarkup is { } xml && (xml.Length > 16_384 ||
                OpenXmlFormat.ReadNativeEditingProtection(TextContentControls.ReadNative(xml, "documentProtection"), xml) != protection))
                throw new InvalidDataException("原生保护设置与编辑限制不一致。");
        }
        var ranges = document.EditableRanges;
        if (ranges.IsDefault || ranges.Length > MaximumRanges) throw new InvalidDataException("可编辑区域数量无效。");
        if (ranges.IsEmpty) return;
        var order = ParagraphMap(document);
        var ids = new HashSet<Guid>();
        foreach (var range in ranges)
        {
            if (range is null || range.Start is null || range.End is null || range.Id == Guid.Empty || !ids.Add(range.Id) ||
                !order.TryGetValue(range.Start.ParagraphId, out var start) || !order.TryGetValue(range.End.ParagraphId, out var end) ||
                !TextComments.ValidRange(start.Paragraph.Text, range.Start.Offset, 0) ||
                !TextComments.ValidRange(end.Paragraph.Text, range.End.Offset, 0) ||
                (start.Index, range.Start.Offset).CompareTo((end.Index, range.End.Offset)) > 0 ||
                range.Group?.Length > 128 || range.Editor?.Length > 1024 || range.FirstColumn is < 0 || range.LastColumn is < 0 ||
                range.FirstColumn > range.LastColumn)
                throw new InvalidDataException("可编辑区域的权限或位置无效。");
        }
    }

    internal static bool Changed(OfficeDocument previous, OfficeDocument current, DocumentEdit edit) =>
        previous is TextDocument before && current is TextDocument after &&
        (before.EditingProtection != after.EditingProtection || ChangesPermissions(edit));

    private static bool ChangesPermissions(DocumentEdit edit) =>
        edit is SetTextEditingProtection or SetTextEditableRanges || edit is EditBatch batch && batch.Edits.Any(ChangesPermissions);

    internal static void CheckCommand(TextDocument document, DocumentEdit edit)
    {
        if (document.EditingProtection is not { IsActive: true } protection ||
            edit is EditBatch or SetTextEditingProtection or VerifiedTextProtectionRemoval or ApplyTextProofingSuggestion or ReplaceTextRanges) return;
        if (edit is AddTextComment or ReplyToTextComment or SetTextCommentResolved or ReanchorTextComment)
        {
            if (protection.Mode is TextEditingMode.None or TextEditingMode.Comments or TextEditingMode.TrackedChanges) return;
        }
        else if (edit is FillTextContentControl fill)
        {
            if (protection.Mode is TextEditingMode.FillForms && !document.TrackTextRevisions &&
                (!protection.RestrictFormatting || fill.Value.RichRuns.IsDefaultOrEmpty && fill.Value.Picture is null))
                return;
        }
        else if (edit is ReviseText revise)
        {
            if (protection.Mode is TextEditingMode.None or TextEditingMode.TrackedChanges ||
                protection.Mode == TextEditingMode.ReadOnly && Contains(document, revise.ParagraphId, revise.Start, revise.Length))
            {
                if (!protection.RestrictFormatting || IsPlainEdit(document, revise)) return;
            }
        }
        else if (edit is InsertTextParagraphBoundary or DeleteTextParagraphBoundary)
        {
            if (protection.Mode is TextEditingMode.None or TextEditingMode.TrackedChanges && !protection.RestrictFormatting) return;
        }
        else if (edit is ReplaceParagraphs projection)
        {
            if (protection.Mode is TextEditingMode.None or TextEditingMode.ReadOnly or TextEditingMode.TrackedChanges &&
                !projection.UseSuppliedFields && !projection.UseSuppliedNavigation && projection.FieldSpans.IsDefault &&
                (!document.TrackTextRevisions || !string.IsNullOrWhiteSpace(projection.RevisionAuthor)))
            {
                if (protection.Mode == TextEditingMode.ReadOnly)
                {
                    if (projection.Paragraphs.IsDefault || projection.Paragraphs.Length != document.Paragraphs.Length)
                        throw Denied();
                    for (int index = 0; index < document.Paragraphs.Length; index++)
                    {
                        var old = document.Paragraphs[index];
                        var next = projection.Paragraphs[index];
                        if (next is null || next.Id != old.Id) throw Denied();
                        if (old != next) CheckProjectedTextRange(document, old, next);
                    }
                }
                return;
            }
        }
        throw Denied();
    }

    internal static TextDocument AfterEdit(TextDocument before, TextDocument after, DocumentEdit edit)
    {
        if (ReferenceEquals(before, after)) return after;
        if (edit is ReplaceParagraphs && before.EditingProtection is { IsActive: true } protection)
            CheckProjection(before, after, protection);
        if (edit is SetTextEditableRanges or RefreshTextTableFormulas or InsertTextParagraphBoundary or DeleteTextParagraphBoundary or InsertTextSectionBreak or RemoveTextSectionBreak ||
            edit is ReviewTextRevisions && TextParagraphBoundaries.Present(before) || before.EditableRanges.IsEmpty ||
            before.Paragraphs == after.Paragraphs && before.Tables == after.Tables) return after;

        var old = ParagraphMap(before);
        var updated = ParagraphMap(after);
        var shifted = before.EditableRanges.Where(range => updated.ContainsKey(range.Start.ParagraphId) && updated.ContainsKey(range.End.ParagraphId))
            .Select(range => range with { Start = Shift(range.Start, false), End = Shift(range.End, true) })
            .Where(range => (updated[range.Start.ParagraphId].Index, range.Start.Offset)
                .CompareTo((updated[range.End.ParagraphId].Index, range.End.Offset)) <= 0).ToImmutableArray();
        return before.EditableRanges.SequenceEqual(shifted) ? after : after with { EditableRanges = shifted };

        TextRangePoint Shift(TextRangePoint point, bool end)
        {
            string previous = old[point.ParagraphId].Paragraph.Text;
            string current = updated[point.ParagraphId].Paragraph.Text;
            if (previous == current) return point;
            var (start, oldEnd, newEnd) = edit is ReviseText exact && point.ParagraphId == exact.ParagraphId
                ? (exact.Start, exact.Start + exact.Length, exact.Start + exact.Replacement.Sum(run => run.Text.Length))
                : TextNavigation.ChangedRange(previous, current);
            int offset = point.Offset < start || point.Offset == start && !end ? point.Offset :
                point.Offset > oldEnd || point.Offset == oldEnd && end ? point.Offset + newEnd - oldEnd : end ? newEnd : start;
            return point with { Offset = offset };
        }
    }

    internal static bool Contains(TextDocument document, Guid paragraphId, int start, int length)
    {
        int index = DocumentValidation.FindIndex(document.Paragraphs, paragraph => paragraph.Id == paragraphId);
        if (index < 0 || !TextComments.ValidRange(document.Paragraphs[index].Text, start, length)) return false;
        var indices = document.Paragraphs.Select((paragraph, position) => (paragraph.Id, position)).ToDictionary(item => item.Id, item => item.position);
        return document.EditableRanges.Any(range => range.GrantsEveryone &&
            indices.TryGetValue(range.Start.ParagraphId, out int from) && indices.TryGetValue(range.End.ParagraphId, out int to) &&
            (index, start).CompareTo((from, range.Start.Offset)) >= 0 && (index, start + length).CompareTo((to, range.End.Offset)) <= 0);
    }

    internal static bool CanFill(TextDocument document) => document.EditingProtection is not { IsActive: true } ||
        document.EditingProtection is { Mode: TextEditingMode.FillForms } && !document.TrackTextRevisions;

    internal static Dictionary<Guid, (TextParagraph Paragraph, int Index)> ParagraphMap(TextDocument document)
    {
        var ordered = new TextTableHierarchy(document.Tables).BodyParagraphs(document.Paragraphs);
        return ordered.Select((paragraph, index) => (paragraph, index)).ToDictionary(item => item.paragraph.Id);
    }

    private static void CheckProjection(TextDocument before, TextDocument after, TextEditingProtection protection)
    {
        if (!before.Tables.SequenceEqual(after.Tables) || before.Paragraphs.Length != after.Paragraphs.Length) throw Denied();
        for (int index = 0; index < before.Paragraphs.Length; index++)
        {
            var old = before.Paragraphs[index];
            var next = after.Paragraphs[index];
            if (old == next) continue;
            if (old with { Runs = next.Runs, Links = next.Links, Fields = next.Fields, Bookmarks = next.Bookmarks } != next)
                throw Denied();
            if (old.Runs.SequenceEqual(next.Runs))
            {
                if (!old.Fields.SequenceEqual(next.Fields) || !old.Bookmarks.SequenceEqual(next.Bookmarks) ||
                    !old.Links.SequenceEqual(next.Links)) throw Denied();
                continue;
            }
            if (old.Runs.Any(run => !IsPlain(run)) || next.Runs.Any(run => !IsPlain(run)) ||
                old.Fields.Length != 0 || old.Links.Length != 0 || old.Bookmarks.Length != 0)
                throw Denied();
            if (protection.Mode == TextEditingMode.ReadOnly)
                CheckProjectedTextRange(before, old, next);
        }
    }

    private static void CheckProjectedTextRange(TextDocument document, TextParagraph previous, TextParagraph current)
    {
        if (current.Runs.IsDefault || current.Runs.Any(run => run?.Text is null)) throw Denied();
        string before = previous.Text, after = current.Text;
        if (before == after) return;
        var (start, oldEnd, newEnd) = TextNavigation.ChangedRange(before, after);
        int first = TextComments.EarliestEquivalentEdit(before, after, start, oldEnd, newEnd);
        if (!Contains(document, previous.Id, first, oldEnd - first)) throw Denied();
    }

    private static bool IsPlain(TextRun run) => run.Format == PlainFormat &&
        run.Picture is null && run.Equation is null && run.ContentControl is null;

    private static bool IsPlainEdit(TextDocument document, ReviseText revise)
    {
        if (revise.Replacement.IsDefault || revise.Replacement.Any(run => !IsPlain(run))) return false;
        var paragraph = TextComments.Paragraphs(document).FirstOrDefault(item => item.Id == revise.ParagraphId);
        if (paragraph is null || !TextComments.ValidRange(paragraph.Text, revise.Start, revise.Length)) return false;
        return TextRevisions.Slice(paragraph.Runs, revise.Start, revise.Length).All(IsPlain);
    }

    private static UnauthorizedAccessException Denied() => new("当前文档的编辑限制拒绝此操作。");
}
