using System.Collections.Immutable;
using System.Net.Mail;
using System.Text;
using System.Text.Json.Serialization;
using System.Xml;

namespace Jalium.Works.Engine;

public enum TextCommentAnchorState { Attached, Edited, TextRemoved, ParagraphRemoved, Unmapped, AmbiguousEdit }

public sealed record TextCommentAnchor(Guid ParagraphId, int Start, int Length, string OriginalQuote,
    TextCommentAnchorState State = TextCommentAnchorState.Attached)
{
    [JsonIgnore]
    public bool CanLocate => State is TextCommentAnchorState.Attached or TextCommentAnchorState.Edited;

    /// <summary>The end of a range in another paragraph. Length is zero when End is set.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextRangePoint? End { get; init; }

    [JsonIgnore]
    public TextRangePoint StartPoint => new(ParagraphId, Start);

    [JsonIgnore]
    public TextRangePoint EndPoint => End ?? new(ParagraphId, Start + Length);

    [JsonIgnore]
    public bool IsPoint => End is null && Length == 0;

    internal TextCommentAnchor WithRange(TextRangePoint start, TextRangePoint end) => this with
    {
        ParagraphId = start.ParagraphId,
        Start = start.Offset,
        Length = start.ParagraphId == end.ParagraphId ? end.Offset - start.Offset : 0,
        End = start.ParagraphId == end.ParagraphId ? null : end
    };

    internal TextCommentAnchor Detach(TextCommentAnchorState state) => this with { End = null, Length = 0, State = state };
}

public sealed record TextCommentMention(int Start, int Length, string? Address = null);

public sealed record TextCommentMessage(Guid Id, string Author, string Body, DateTimeOffset? CreatedAt = null, string? Initials = null,
    Guid? ReplyTo = null)
{
    public ImmutableArray<TextCommentMention> Mentions { get; init; } = [];
}

public sealed record TextCommentStatus(Guid Id, string Author, DateTimeOffset At, bool Resolved);

public sealed record TextCommentThread(Guid Id, TextCommentAnchor Anchor, ImmutableArray<TextCommentMessage> Messages, bool Resolved = false)
{
    public ImmutableArray<TextCommentStatus> History { get; init; } = [];
}

public sealed record AddTextComment(Guid ThreadId, Guid ParagraphId, int Start, int Length, TextCommentMessage Message) : DocumentEdit
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextRangePoint? End { get; init; }

    public override ImmutableArray<Guid> Targets => End is { } last && last.ParagraphId != ParagraphId
        ? [ParagraphId, last.ParagraphId] : [ParagraphId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var text = TextComments.Text(document);
        if (string.IsNullOrWhiteSpace(Message.Body)) throw new InvalidDataException("请输入批注内容。");
        return TextComments.With(text, text.CommentThreads.Add(new(ThreadId, TextComments.Anchor(text, ParagraphId, Start, Length, End), [Message])));
    }
}

public sealed record ReplyToTextComment(Guid ThreadId, TextCommentMessage Message) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [ThreadId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (string.IsNullOrWhiteSpace(Message.Body)) throw new InvalidDataException("请输入回复内容。");
        return TextComments.Update(document, ThreadId, thread => thread with
        {
            Messages = thread.Messages.Add(Message with { ReplyTo = Message.ReplyTo ?? thread.Messages[0].Id })
        });
    }
}

/// <summary>Replaces a comment's text while retaining its identity, author, and thread position.</summary>
public sealed record SetTextCommentBody(Guid ThreadId, Guid MessageId, string OriginalBody, string Body,
    ImmutableArray<TextCommentMention> Mentions) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [ThreadId, MessageId];
    internal override OfficeDocument Apply(OfficeDocument document) => TextComments.Update(document, ThreadId, thread =>
    {
        int index = DocumentValidation.FindIndex(thread.Messages, message => message.Id == MessageId);
        if (index < 0 || thread.Messages[index].Body != OriginalBody)
            throw new EditConflictException("该批注已修改，请重新查找。");
        var message = thread.Messages[index] with { Body = Body, Mentions = Mentions };
        return thread with { Messages = thread.Messages.SetItem(index, message) };
    });
}

public sealed record SetTextCommentResolved(Guid ThreadId, TextCommentStatus Status) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [ThreadId];

    internal override OfficeDocument Apply(OfficeDocument document) => TextComments.Update(document, ThreadId, thread =>
        thread.Resolved == Status.Resolved ? thread : thread with { Resolved = Status.Resolved, History = thread.History.Add(Status) });
}

public sealed record ReanchorTextComment(Guid ThreadId, Guid ParagraphId, int Start, int Length) : DocumentEdit
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextRangePoint? End { get; init; }

    public override ImmutableArray<Guid> Targets => End is { } last && last.ParagraphId != ParagraphId
        ? [ThreadId, ParagraphId, last.ParagraphId] : [ThreadId, ParagraphId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var text = TextComments.Text(document);
        var anchor = TextComments.Anchor(text, ParagraphId, Start, Length, End);
        return TextComments.Update(text, ThreadId, thread => thread with { Anchor = anchor });
    }
}

public static partial class TextComments
{
    internal const int MaximumThreads = 4096, MaximumMessages = 8192, MaximumThreadMessages = 256, MaximumHistory = 256;
    internal const int MaximumBodyLength = 8192, MaximumQuoteLength = 512, MaximumAuthorLength = 255;

    /// <summary>Recognizes local @mentions and addresses typed in a comment. Detection does not contact a directory.</summary>
    public static ImmutableArray<TextCommentMention> FindMentions(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var result = ImmutableArray.CreateBuilder<TextCommentMention>();
        for (int index = 0; index < body.Length; index++)
        {
            if (body[index] != '@' || index > 0 && (char.IsLetterOrDigit(body[index - 1]) || body[index - 1] is '_' or '@')) continue;
            int end = index + 1;
            while (end < body.Length && (char.IsLetterOrDigit(body[end]) || body[end] is '_' or '-' or '.' or '@')) end++;
            while (end > index + 1 && body[end - 1] is '.' or '@') end--;
            if (end <= index + 1) continue;
            string value = body[(index + 1)..end];
            result.Add(new(index, end - index, ValidAddress(value) ? value : null));
            index = end - 1;
        }
        return result.ToImmutable();
    }

    internal static bool ValidAddress(string address) => address is { Length: <= 254 } &&
        !address.Any(character => char.IsWhiteSpace(character) || char.IsControl(character) || character is '"' or '<' or '>' or '\\' or '?' or '#') &&
        MailAddress.TryCreate(address, out var parsed) && string.Equals(parsed.Address, address, StringComparison.OrdinalIgnoreCase);

    internal static TextDocument Text(OfficeDocument document) => document as TextDocument ??
        throw new InvalidOperationException("当前文档不支持正文批注。");

    internal static OfficeDocument Update(OfficeDocument document, Guid id, Func<TextCommentThread, TextCommentThread> update)
    {
        var text = Text(document);
        int index = DocumentValidation.IndexOf(text.CommentThreads, thread => thread.Id == id);
        var previous = text.CommentThreads[index];
        var next = update(previous);
        return next == previous ? text : With(text, text.CommentThreads.SetItem(index, next));
    }

    internal static TextDocument With(TextDocument text, ImmutableArray<TextCommentThread> threads)
    {
        var updated = text with { CommentThreads = threads };
        Validate(updated);
        return updated;
    }

    internal static IEnumerable<TextParagraph> Paragraphs(TextDocument document) => document.Paragraphs.Concat(document.Tables
        .SelectMany(table => table.Rows).SelectMany(row => row.Cells).SelectMany(cell => cell.Paragraphs));

    internal static TextCommentAnchor Anchor(TextDocument document, Guid paragraph, int start, int length, TextRangePoint? end = null)
    {
        if (start >= 0 && length >= 0 && start <= int.MaxValue - length && (end is null || length == 0) &&
            new TextCommentStory(document).CreateAnchor(new(paragraph, start), end ?? new(paragraph, start + length)) is { } anchor)
            return anchor;
        throw new InvalidDataException("批注位置需要位于有效的正文范围中。");
    }

    internal static string Quote(string text, int start, int length)
    {
        int end = start + Math.Min(length, MaximumQuoteLength);
        if (!TextNavigation.Boundary(text, end)) end--;
        return text[start..end];
    }

    internal static bool ValidRange(string text, int start, int length) => start >= 0 && length >= 0 &&
        start <= text.Length - length && TextNavigation.Boundary(text, start) && TextNavigation.Boundary(text, start + length);

    internal static void Validate(TextDocument document)
    {
        var threads = document.CommentThreads;
        if (threads.IsDefault || threads.Length > MaximumThreads) Fail();
        if (threads.IsEmpty) return;
        var story = new TextCommentStory(document);
        var ids = new HashSet<Guid>();
        int count = 0;
        foreach (var thread in threads)
        {
            if (thread is null || !Unique(thread.Id) || thread.Anchor is not { } anchor || !Enum.IsDefined(anchor.State) ||
                anchor.Start < 0 || anchor.Length < 0 || !XmlText(anchor.OriginalQuote, MaximumQuoteLength) ||
                thread.Messages.IsDefaultOrEmpty || thread.Messages.Length > MaximumThreadMessages ||
                (count += thread.Messages.Length) > MaximumMessages || thread.History.IsDefault || thread.History.Length > MaximumHistory ||
                anchor.End is { } end && (anchor.Length != 0 || end.ParagraphId == anchor.ParagraphId) ||
                anchor.CanLocate && (anchor.Start > int.MaxValue - anchor.Length || !story.Contains(anchor.StartPoint, anchor.EndPoint)) ||
                !anchor.CanLocate && !anchor.IsPoint) Fail();
            var sent = new HashSet<Guid>();
            foreach (var message in thread.Messages)
            {
                if (message is null || !Unique(message.Id) || !Author(message.Author) || !XmlText(message.Body, MaximumBodyLength) ||
                    message.Initials is { } initials && !XmlText(initials, 32) ||
                    message.Mentions.IsDefault || message.Mentions.Length > 128 ||
                    (sent.Count == 0 ? message.ReplyTo is not null : message.ReplyTo is not { } replyTo || !sent.Contains(replyTo))) Fail();
                sent.Add(message.Id);
                int previousEnd = 0;
                foreach (var mention in message.Mentions)
                {
                    if (mention is null || mention.Start < previousEnd || mention.Length < 2 || !ValidRange(message.Body, mention.Start, mention.Length) ||
                        message.Body[mention.Start] != '@' || mention.Address is { } address && !ValidAddress(address)) Fail();
                    previousEnd = mention.Start + mention.Length;
                }
            }
            foreach (var change in thread.History)
                if (change is null || !Unique(change.Id) || !Author(change.Author)) Fail();
            if (!thread.History.IsEmpty && thread.History[^1].Resolved != thread.Resolved) Fail();
        }

        bool Unique(Guid id) => id != Guid.Empty && ids.Add(id);
        static bool Author(string value) => XmlText(value, MaximumAuthorLength) && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);
    }

    internal static int EarliestEquivalentEdit(string before, string after, int start, int oldEnd, int newEnd)
    {
        if (start == 0 || (start == oldEnd) == (start == newEnd)) return start;
        int shorter = Math.Min(before.Length, after.Length);
        int suffix = before.Length - oldEnd;
        while (suffix < shorter && before[^(suffix + 1)] == after[^(suffix + 1)]) suffix++;
        int earliest = shorter - suffix;
        while (earliest < start && (!TextNavigation.Boundary(before, earliest) || !TextNavigation.Boundary(after, earliest))) earliest++;
        return Math.Min(start, earliest);
    }

    private static bool XmlText(string value, int max)
    {
        if (value is null || value.Length > max) return false;
        try { XmlConvert.VerifyXmlChars(value); return true; }
        catch (XmlException) { return false; }
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void Fail() => throw new InvalidDataException("批注内容、线程历史或文字位置无效或超出文档容量。");
}
