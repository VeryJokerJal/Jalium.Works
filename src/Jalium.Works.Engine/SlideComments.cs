using System.Collections.Immutable;
using System.Globalization;
using System.Xml;

namespace Jalium.Works.Engine;

public sealed record SlideCommentPosition(double X, double Y);

/// <summary>A zero-based UTF-16 position and the exact text seen by the reviewer. A paragraph break occupies one position.</summary>
public sealed record SlideCommentTextRange(int Start, string Quote)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public int Length => Quote.Length;

    internal bool IsValid => Start >= 0 && Start <= SlideRichText.MaximumCharacters &&
        SlideComments.ValidText(Quote, SlideComments.MaximumBody) && Length <= SlideRichText.MaximumCharacters - Start;

    internal bool Matches(SlideObject shape) => IsValid && CanSelect(shape, Start, Length) &&
        shape.Text.AsSpan(Start, Length).SequenceEqual(Quote);

    internal static SlideCommentTextRange? Capture(SlideObject shape, int start, int length) =>
        CanSelect(shape, start, length) ? new(start, shape.Text.Substring(start, length)) : null;

    private static bool CanSelect(SlideObject shape, int start, int length)
    {
        if (shape.Kind is not (SlideObjectKind.Text or SlideObjectKind.Rectangle or SlideObjectKind.Ellipse) ||
            start < 0 || length is < 0 or > SlideComments.MaximumBody || start > shape.Text.Length - length ||
            start > SlideRichText.MaximumCharacters - length || shape.Text.Contains('\r')) return false;
        // Check both edges against extended grapheme clusters. An index next to a combining
        // mark or within an emoji sequence can be a valid UTF-16 boundary and still split a character.
        if (start == 0 && length == shape.Text.Length || System.Text.Ascii.IsValid(shape.Text)) return true;
        int end = start + length;
        for (int offset = 0; offset < end;)
        {
            int next = offset + StringInfo.GetNextTextElementLength(shape.Text.AsSpan(offset));
            if (offset < start && next > start || next > end) return false;
            offset = next;
        }
        return true;
    }
}

public sealed record SlideCommentAnchor(Guid SlideId, Guid? ObjectId, SlideCommentPosition OriginalPosition, string ObjectLabel = "")
{
    /// <summary>The original range, retained even if subsequent edits remove the quoted text.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SlideCommentTextRange? TextRange { get; init; }
}

public sealed record SlideCommentMessage(Guid Id, string Author, string Body, DateTimeOffset? CreatedAt = null,
    string Initials = "", Guid? ReplyTo = null);

public sealed record SlideCommentThread(Guid Id, SlideCommentAnchor Anchor, ImmutableArray<SlideCommentMessage> Messages,
    bool Resolved = false);

public sealed record AddSlideComment(Guid ThreadId, Guid SlideId, Guid? ObjectId, SlideCommentMessage Message) : DocumentEdit
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SlideCommentTextRange? TextRange { get; init; }

    public override ImmutableArray<Guid> Targets => ObjectId is { } objectId ? [SlideId, objectId] : [SlideId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var deck = SlideComments.Presentation(document);
        if (string.IsNullOrWhiteSpace(Message?.Body) || Message.ReplyTo is not null)
            throw new InvalidDataException("请输入有效的批注内容。");
        var anchor = SlideComments.CaptureAnchor(deck, SlideId, ObjectId, TextRange);
        return SlideComments.With(deck, deck.CommentThreads.Add(new(ThreadId, anchor, [Message])));
    }
}

public sealed record ReplyToSlideComment(Guid ThreadId, SlideCommentMessage Message) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [ThreadId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (string.IsNullOrWhiteSpace(Message?.Body)) throw new InvalidDataException("请输入有效的回复内容。");
        return SlideComments.Update(document, ThreadId, thread => thread with
        {
            Messages = thread.Messages.Add(Message with { ReplyTo = Message.ReplyTo ?? thread.Messages[0].Id })
        });
    }
}

public sealed record SetSlideCommentResolved(Guid ThreadId, bool Resolved) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [ThreadId];

    internal override OfficeDocument Apply(OfficeDocument document) => SlideComments.Update(document, ThreadId,
        thread => thread.Resolved == Resolved ? thread : thread with { Resolved = Resolved });
}

public sealed record DeleteSlideComment(Guid ThreadId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [ThreadId];

    internal override OfficeDocument Apply(OfficeDocument document) => SlideComments.Update(document, ThreadId, _ => null);
}

internal static class SlideComments
{
    internal const int MaximumThreads = 4096, MaximumMessages = 8192, MaximumThreadMessages = 256;
    internal const int MaximumAuthor = 255, MaximumInitials = 255, MaximumLabel = 255, MaximumBody = 8192;
    internal const int MaximumCharacters = 4 * 1024 * 1024;

    internal static PresentationDocument Presentation(OfficeDocument document) => document as PresentationDocument
        ?? throw new InvalidOperationException("当前文档不是演示文稿。");

    internal static SlideCommentAnchor CaptureAnchor(PresentationDocument deck, Guid slideId, Guid? objectId,
        SlideCommentTextRange? textRange = null)
    {
        var slide = deck.Slides.FirstOrDefault(item => item.Id == slideId)
            ?? throw new EditConflictException("批注所在的幻灯片已变更。");
        var shape = objectId is { } id ? SlideObjectTree.Project(slide.Objects, includeGroups: true).FirstOrDefault(item => item.Id == id)
            ?? throw new EditConflictException("批注目标对象已变更。") : null;
        if (textRange is not null && (shape is null || !textRange.Matches(shape) || textRange.Length == 0))
            throw new EditConflictException("批注引用的文字已变更，请重新选择。");
        if (shape is null) return new(slideId, null, new(Math.Min(24, deck.Width), Math.Min(24, deck.Height)));
        return new(slideId, shape.Id, Position(deck, shape), Label(shape)) { TextRange = textRange };
    }

    internal static string Label(SlideObject shape)
    {
        string text = shape.Text.Length == 0 ? shape.AlternateText : shape.Text;
        int lineEnd = text.AsSpan().IndexOfAny('\r', '\n');
        string label = (lineEnd < 0 ? text : text[..lineEnd]).Trim();
        if (label.Length > MaximumLabel) label = label[..MaximumLabel].TrimEndHighSurrogate();
        return ValidText(label, MaximumLabel) ? label : "";
    }

    internal static SlideCommentPosition Position(PresentationDocument deck, SlideObject item) =>
        new(Math.Clamp(item.Bounds.X, 0, deck.Width), Math.Clamp(item.Bounds.Y, 0, deck.Height));

    internal static PresentationDocument With(PresentationDocument deck, ImmutableArray<SlideCommentThread> threads)
    {
        Validate(threads);
        return deck with { CommentThreads = threads };
    }

    internal static PresentationDocument Update(OfficeDocument document, Guid id, Func<SlideCommentThread, SlideCommentThread?> change)
    {
        var deck = Presentation(document);
        for (int index = 0; index < deck.CommentThreads.Length; index++)
        {
            var thread = deck.CommentThreads[index];
            if (thread.Id != id) continue;
            var updated = change(thread);
            if (ReferenceEquals(updated, thread)) return deck;
            return With(deck, updated is null ? deck.CommentThreads.RemoveAt(index) : deck.CommentThreads.SetItem(index, updated));
        }
        throw new EditConflictException("找不到批注线程。");
    }

    internal static void Validate(ImmutableArray<SlideCommentThread> threads)
    {
        if (threads.IsDefault || threads.Length > MaximumThreads) throw new InvalidDataException("幻灯片批注超出数量预算。");
        if (threads.IsEmpty) return;
        var ids = new HashSet<Guid>();
        int count = 0, characters = 0;
        foreach (var thread in threads)
        {
            if (thread?.Anchor is not { } anchor || thread.Id == Guid.Empty || !ids.Add(thread.Id) ||
                anchor.SlideId == Guid.Empty || anchor.ObjectId == Guid.Empty || anchor.OriginalPosition is not { } position ||
                !ValidPosition(position.X) || !ValidPosition(position.Y) || !ValidText(anchor.ObjectLabel, MaximumLabel) ||
                thread.Messages.IsDefaultOrEmpty || thread.Messages.Length > MaximumThreadMessages)
                throw new InvalidDataException("幻灯片批注的目标或线程无效。");
            if (anchor.TextRange is { } range &&
                (anchor.ObjectId is null || !range.IsValid || (characters += range.Length) > MaximumCharacters))
                throw new InvalidDataException("幻灯片批注的文字范围无效或超出预算。");
            var earlier = new HashSet<Guid>();
            foreach (var message in thread.Messages)
            {
                if (!ValidMessage(message) || !ids.Add(message.Id) ||
                    (earlier.Count == 0 ? message.ReplyTo is not null : message.ReplyTo is not { } reply || !earlier.Contains(reply)))
                    throw new InvalidDataException("幻灯片批注的作者、文字或回复关系无效。");
                earlier.Add(message.Id);
                if (++count > MaximumMessages || (characters += message.Author.Length + message.Body.Length + message.Initials.Length) > MaximumCharacters)
                    throw new InvalidDataException("幻灯片批注超出文字预算。");
            }
        }
    }

    internal static bool ValidPosition(double value) => double.IsFinite(value) && Math.Abs(value) <= 10_000_000;
    internal static bool ValidMessage(SlideCommentMessage? message) => message is { Id: var id } && id != Guid.Empty &&
        !string.IsNullOrWhiteSpace(message.Author) && ValidText(message.Author, MaximumAuthor) &&
        ValidText(message.Initials, MaximumInitials) && ValidText(message.Body, MaximumBody);

    internal static bool ValidText(string? value, int max)
    {
        if (value is null || value.Length > max) return false;
        try { XmlConvert.VerifyXmlChars(value); return true; }
        catch (XmlException) { return false; }
    }

    private static string TrimEndHighSurrogate(this string value) => char.IsHighSurrogate(value[^1]) ? value[..^1] : value;
}
