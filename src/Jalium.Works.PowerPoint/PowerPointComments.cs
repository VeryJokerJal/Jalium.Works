using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public enum SlideCommentAnchorState { Slide, Object, ObjectRemoved, SlideRemoved }

public sealed record SlideCommentLocation(Guid SlideId, int? SlideNumber, Guid? ObjectId, SlideCommentAnchorState State,
    SlideCommentPosition Position)
{
    /// <summary>The current selection, only when the same quote still occurs at the saved position on the same shape.</summary>
    public SlideCommentTextRange? TextRange { get; init; }
}

public sealed record SlideReviewState(Guid SlideId, int SlideNumber, int OpenThreads, int ResolvedThreads, int DetachedThreads);

public static partial class PowerPointSdk
{
    public static ImmutableArray<SlideCommentThread> GetCommentThreads(WorksSession session, Guid? slideId = null, long? revision = null)
    {
        var threads = GetDocument(session, revision).CommentThreads;
        return slideId is { } id ? threads.Where(item => item.Anchor.SlideId == id).ToImmutableArray() : threads;
    }

    public static ImmutableArray<SlideReviewState> GetSlideReviewState(WorksSession session, long? revision = null)
    {
        var deck = GetDocument(session, revision);
        var threads = deck.CommentThreads.ToLookup(thread => thread.Anchor.SlideId);
        return deck.Slides.Select((slide, index) =>
        {
            int open = 0, resolved = 0, detached = 0;
            var objects = SlideObjectTree.All(slide.Objects).Select(item => item.Id).ToHashSet();
            foreach (var thread in threads[slide.Id])
            {
                if (thread.Resolved) resolved++;
                else open++;
                if (thread.Anchor.ObjectId is { } target && !objects.Contains(target)) detached++;
            }
            return new SlideReviewState(slide.Id, index + 1, open, resolved, detached);
        }).ToImmutableArray();
    }

    public static SlideCommentLocation LocateComment(WorksSession session, Guid threadId, long? revision = null)
    {
        var deck = GetDocument(session, revision);
        var thread = deck.CommentThreads.FirstOrDefault(item => item.Id == threadId)
            ?? throw new ArgumentException("找不到批注线程。", nameof(threadId));
        return LocateComment(deck, thread.Anchor);
    }

    public static Guid AddComment(WorksSession session, Guid slideId, Guid? objectId, string author, string body,
        DateTimeOffset? at = null, long? expectedRevision = null)
    {
        var id = Guid.NewGuid();
        ApplyComment(session, new AddSlideComment(id, slideId, objectId, CommentMessage(author, body, at)), expectedRevision);
        return id;
    }

    /// <summary>Attaches a comment to a non-empty UTF-16 span in a text box, rectangle or ellipse.</summary>
    public static Guid AddTextComment(WorksSession session, Guid slideId, Guid objectId, int start, int length,
        string author, string body, DateTimeOffset? at = null, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        var deck = SlideComments.Presentation(snapshot.Document);
        var slide = deck.Slides.FirstOrDefault(item => item.Id == slideId);
        if (slide is null || SlideObjectTree.All(slide.Objects).FirstOrDefault(item => item.Id == objectId) is not { } shape)
            throw WorksSdk.Error("REVISION_CONFLICT", "powerpoint.comments", "批注所在的幻灯片或目标对象已变更。", "请重新选择文字。", true);
        if (start < 0 || start >= shape.Text.Length || char.IsLowSurrogate(shape.Text[start]))
            throw new ArgumentOutOfRangeException(nameof(start));
        if (length <= 0 || SlideCommentTextRange.Capture(shape, start, length) is not { } range)
            throw new ArgumentOutOfRangeException(nameof(length), "请在文本框、矩形或椭圆中选择完整文字，最多 8192 个 UTF-16 代码单元。");
        var id = Guid.NewGuid();
        ApplyComment(session, new AddSlideComment(id, slideId, objectId, CommentMessage(author, body, at)) { TextRange = range },
            snapshot.Revision);
        return id;
    }

    public static Guid ReplyToComment(WorksSession session, Guid threadId, string author, string body,
        DateTimeOffset? at = null, Guid? replyTo = null, long? expectedRevision = null)
    {
        var message = CommentMessage(author, body, at) with { ReplyTo = replyTo };
        ApplyComment(session, new ReplyToSlideComment(threadId, message), expectedRevision);
        return message.Id;
    }

    public static EditResult SetCommentResolved(WorksSession session, Guid threadId, bool resolved, long? expectedRevision = null) =>
        ApplyComment(session, new SetSlideCommentResolved(threadId, resolved), expectedRevision);

    public static EditResult DeleteComment(WorksSession session, Guid threadId, long? expectedRevision = null) =>
        ApplyComment(session, new DeleteSlideComment(threadId), expectedRevision);

    internal static SlideCommentMessage CommentMessage(string author, string body, DateTimeOffset? at = null)
    {
        ArgumentNullException.ThrowIfNull(author);
        ArgumentNullException.ThrowIfNull(body);
        return new(Guid.NewGuid(), author.Trim(), body.ReplaceLineEndings("\n").Trim(), at ?? DateTimeOffset.UtcNow);
    }

    internal static SlideCommentLocation LocateComment(PresentationDocument deck, SlideCommentAnchor anchor)
    {
        for (int index = 0; index < deck.Slides.Length; index++)
        {
            var slide = deck.Slides[index];
            if (slide.Id != anchor.SlideId) continue;
            if (anchor.ObjectId is not { } id)
                return new(slide.Id, index + 1, null, SlideCommentAnchorState.Slide, anchor.OriginalPosition);
            var item = SlideObjectTree.Project(slide.Objects, includeGroups: true).FirstOrDefault(value => value.Id == id);
            return item is null ? new(slide.Id, index + 1, id, SlideCommentAnchorState.ObjectRemoved, anchor.OriginalPosition)
                : new(slide.Id, index + 1, id, SlideCommentAnchorState.Object, SlideComments.Position(deck, item))
                {
                    TextRange = anchor.TextRange is { } range && range.Matches(item) ? range : null
                };
        }
        return new(anchor.SlideId, null, anchor.ObjectId, SlideCommentAnchorState.SlideRemoved, anchor.OriginalPosition);
    }

    private static EditResult ApplyComment(WorksSession session, DocumentEdit edit, long? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not PresentationDocument)
            throw new ArgumentException("仅演示文稿支持幻灯片批注。", nameof(session));
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "powerpoint.comments", [edit]));
    }
}
