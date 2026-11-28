using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public sealed record WorksheetCommentPerson(Guid Id, string DisplayName, string? UserId = null, string? ProviderId = null);

/// <summary>A range in a comment's text associated with a workbook participant.</summary>
public sealed record WorksheetCommentMention(Guid Id, Guid PersonId, int StartIndex, int Length);

public sealed record WorksheetCommentMessage(Guid Id, Guid PersonId, string Text, DateTimeOffset? CreatedAt = null,
    Guid? ParentId = null, bool Resolved = false)
{
    public ImmutableArray<WorksheetCommentMention> Mentions { get; init; } = [];
}

public sealed record WorksheetCommentThread(WorksheetCommentMessage Root)
{
    public ImmutableArray<WorksheetCommentMessage> Replies { get; init; } = [];
    [JsonIgnore]
    public Guid Id => Root.Id;
    [JsonIgnore]
    public bool IsResolved => Root.Resolved;
}

/// <summary>Adds, updates, or removes a thread at an address with its new workbook participants.</summary>
public sealed record SetWorksheetCommentThread(Guid SheetId, CellAddress Address, WorksheetCommentThread? Thread,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<WorksheetCommentPerson> NewPeople = default) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => Thread?.Root is { } root ? [SheetId, root.Id] : [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook)
            throw new InvalidOperationException("当前文档不是工作簿。");
        if (!Address.IsValid) throw new ArgumentOutOfRangeException(nameof(Address));
        int index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == SheetId);
        var worksheet = workbook.Sheets[index];
        var previous = worksheet.CommentThreads.GetValueOrDefault(Address);
        if (previous == Thread && NewPeople.IsDefaultOrEmpty) return workbook;
        if (Thread is not null && (Thread.Root is null || worksheet.Notes.ContainsKey(Address) || previous is not null && previous.Id != Thread.Id))
            throw new InvalidOperationException("单元格已有备注，或编辑后的线程批注标识与原标识不一致。");

        var people = workbook.CommentPeople.ToBuilder();
        foreach (var person in NewPeople.AsSpan())
        {
            if (person is null || people.TryGetValue(person.Id, out var existing) && existing != person)
                throw new InvalidDataException("批注参与者的标识与已有身份冲突。");
            people[person.Id] = person;
        }
        var threads = Thread is null ? worksheet.CommentThreads.Remove(Address) : worksheet.CommentThreads.SetItem(Address, Thread);
        var updated = workbook with { CommentPeople = people.ToImmutable(),
            Sheets = workbook.Sheets.SetItem(index, worksheet with { CommentThreads = threads }) };
        WorksheetCommentRules.Validate(updated);
        return updated;
    }
}

public sealed record WorksheetCommentTextChange(Guid SheetId, CellAddress Address, Guid ThreadId, Guid MessageId,
    string Text, ImmutableArray<WorksheetCommentMention> Mentions);

/// <summary>Updates the text and mention ranges of existing messages in a single workbook edit.</summary>
public sealed record SetWorkbookCommentTexts(ImmutableArray<WorksheetCommentTextChange> Changes) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => Changes.IsDefault ? [] :
        [.. Changes.Select(change => change?.SheetId ?? Guid.Empty).Concat(Changes.Select(change => change?.MessageId ?? Guid.Empty)).Distinct()];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook) throw new InvalidOperationException("当前文档不是工作簿。");
        if (Changes.IsDefault || Changes.Length > WorksheetCommentRules.MaximumMessages ||
            Changes.Any(change => change is null || change.SheetId == Guid.Empty || !change.Address.IsValid ||
                change.ThreadId == Guid.Empty || change.MessageId == Guid.Empty || change.Text is null || change.Mentions.IsDefault) ||
            Changes.Select(change => change.MessageId).Distinct().Count() != Changes.Length)
            throw new InvalidDataException("修改包含无效或重复的批注消息。");
        if (Changes.IsEmpty) return workbook;

        var pendingSheets = Changes.GroupBy(change => change.SheetId).ToDictionary(group => group.Key);
        var sheets = workbook.Sheets.ToBuilder();
        bool changed = false;
        for (int index = 0; index < sheets.Count; index++)
        {
            var sheet = sheets[index];
            if (!pendingSheets.Remove(sheet.Id, out var sheetChanges)) continue;
            var threads = sheet.CommentThreads.ToBuilder();
            foreach (var group in sheetChanges.GroupBy(change => change.Address))
            {
                if (!threads.TryGetValue(group.Key, out var thread) || group.Any(change => change.ThreadId != thread.Id))
                    throw StaleComment();
                var pending = group.ToDictionary(change => change.MessageId);
                var root = UpdateMessage(thread.Root);
                ImmutableArray<WorksheetCommentMessage>.Builder? replies = null;
                for (int replyIndex = 0; replyIndex < thread.Replies.Length && pending.Count != 0; replyIndex++)
                {
                    var previous = thread.Replies[replyIndex];
                    var updated = UpdateMessage(previous);
                    if (updated != previous) (replies ??= thread.Replies.ToBuilder())[replyIndex] = updated;
                }
                if (pending.Count != 0) throw StaleComment();
                if (root != thread.Root || replies is not null)
                    threads[group.Key] = thread with { Root = root, Replies = replies?.ToImmutable() ?? thread.Replies };

                WorksheetCommentMessage UpdateMessage(WorksheetCommentMessage message)
                {
                    if (!pending.Remove(message.Id, out var change) ||
                        change.Text == message.Text && change.Mentions.SequenceEqual(message.Mentions)) return message;
                    return message with { Text = change.Text, Mentions = change.Mentions };
                }
            }
            var updatedThreads = threads.ToImmutable();
            if (updatedThreads == sheet.CommentThreads) continue;
            sheets[index] = sheet with { CommentThreads = updatedThreads };
            changed = true;
        }
        if (pendingSheets.Count != 0) throw StaleComment();
        if (!changed) return workbook;
        var updatedWorkbook = workbook with { Sheets = sheets.ToImmutable() };
        WorksheetCommentRules.Validate(updatedWorkbook);
        return updatedWorkbook;
    }

    private static EditConflictException StaleComment() => new("批注位置或消息已更新，请重新查找。");
}

internal static class WorksheetCommentRules
{
    internal const int MaximumPeople = 10_000, MaximumMessages = 20_000, MaximumMentions = 40_000;
    internal const int MaximumTextLength = 32_767, MaximumCharacters = 8 * 1024 * 1024;

    internal static bool IsValidPerson(WorksheetCommentPerson person) =>
        person.Id != Guid.Empty && !string.IsNullOrWhiteSpace(person.DisplayName) &&
        person.DisplayName.Length <= WorksheetNotes.MaximumAuthorLength && !person.DisplayName.Any(char.IsControl) &&
        WorksheetNotes.IsXmlText(person.DisplayName) && IsOptionalText(person.UserId) && IsOptionalText(person.ProviderId);

    private static bool IsOptionalText(string? value) => value is null ||
        value.Length <= 1024 && !value.Any(char.IsControl) && WorksheetNotes.IsXmlText(value);

    internal static void Validate(WorkbookDocument workbook)
    {
        if (workbook.CommentPeople.Count > MaximumPeople)
            throw new InvalidDataException("工作簿的批注参与者超出预算。");
        foreach (var (id, person) in workbook.CommentPeople)
            if (person is null || id != person.Id || !IsValidPerson(person))
                throw new InvalidDataException("工作簿包含无效的批注参与者。");

        var budget = new Budget();
        foreach (var sheet in workbook.Sheets)
        {
            if (sheet.CommentThreads.Count > MaximumMessages)
                throw new InvalidDataException("工作表的线程批注超出预算。");
            foreach (var (address, thread) in sheet.CommentThreads)
                if (!address.IsValid || sheet.Notes.ContainsKey(address) || !budget.TryAdd(thread, workbook.CommentPeople))
                    throw new InvalidDataException("工作簿包含无效、重复或超出预算的线程批注。");
        }
    }

    internal sealed class Budget
    {
        private readonly HashSet<Guid> _messages = [];
        private readonly HashSet<Guid> _mentions = [];
        private int _characters;

        internal bool TryAdd(WorksheetCommentThread? thread, IReadOnlyDictionary<Guid, WorksheetCommentPerson> people)
        {
            if (thread?.Root is null || thread.Root.ParentId is not null || thread.Replies.IsDefault ||
                thread.Replies.Length >= MaximumMessages - _messages.Count)
                return false;

            var messages = new HashSet<Guid>();
            var mentions = new HashSet<Guid>();
            int characters = 0;
            foreach (var message in thread.Replies.Prepend(thread.Root))
            {
                if (message is null || message.Id == Guid.Empty || _messages.Contains(message.Id) ||
                    !people.ContainsKey(message.PersonId) || (message.Id != thread.Root.Id &&
                        (message.ParentId is not { } parent || !messages.Contains(parent))) ||
                    !messages.Add(message.Id) || message.Text is null || message.Text.Length > MaximumTextLength ||
                    !WorksheetNotes.IsXmlText(message.Text) || message.Mentions.IsDefault ||
                    message.Mentions.Length > MaximumMentions - _mentions.Count - mentions.Count)
                    return false;
                characters += message.Text.Length;
                if (characters > MaximumCharacters - _characters) return false;
                int end = 0;
                foreach (var mention in message.Mentions.OrderBy(item => item?.StartIndex))
                {
                    if (mention is null || mention.Id == Guid.Empty || !people.ContainsKey(mention.PersonId) ||
                        mention.StartIndex < end || mention.Length <= 0 || mention.StartIndex >= message.Text.Length ||
                        mention.Length > message.Text.Length - mention.StartIndex ||
                        _mentions.Contains(mention.Id) || !mentions.Add(mention.Id))
                        return false;
                    end = mention.StartIndex + mention.Length;
                    if (!CharacterBoundary(message.Text, mention.StartIndex) || !CharacterBoundary(message.Text, end))
                        return false;
                }
            }
            _messages.UnionWith(messages);
            _mentions.UnionWith(mentions);
            _characters += characters;
            return true;
        }

        private static bool CharacterBoundary(string text, int index) => index == text.Length || !char.IsLowSurrogate(text[index]);
    }
}
