using System.Collections.Immutable;
using System.Numerics;
using System.Xml;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

/// <summary>Only the explicitly selected strokes are passed to the host's recognizer. No document text is sent.</summary>
public sealed record WordInkRecognitionRequest(Guid DocumentId, long Revision, ImmutableArray<TextFigure> Strokes);

public interface IWordInkRecognizer
{
    ValueTask<string?> RecognizeAsync(WordInkRecognitionRequest request, CancellationToken cancellationToken);
}

/// <summary>A reviewable transcription, bound to the originating snapshot. Recognition itself does not edit the document.</summary>
public sealed class WordInkRecognition
{
    internal WordInkRecognition(DocumentSnapshot source, WordInkRecognitionRequest request, string? value)
    {
        Source = source;
        Request = request;
        Value = value;
    }

    internal DocumentSnapshot Source { get; }
    public WordInkRecognitionRequest Request { get; }
    public string? Value { get; }
}

public static partial class WordSdk
{
    public static ImmutableArray<TextFigure> GetInk(WorksSession session, long? revision = null) =>
        [.. GetFigures(session, revision).Where(item => item.Root.Ink is not null)];

    /// <summary>Adds one undoable stroke. All coordinates and pen widths are page points, independent of display zoom.</summary>
    public static Guid AddInk(WorksSession session, Guid anchorParagraphId, ImmutableArray<TextInkPoint> samples,
        string color = "#23334E", double width = 2, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        var figure = WordInkEdits.NewFigure(snapshot, anchorParagraphId, samples, color, width);
        ApplyInk(session, snapshot, [new SetTextFigure(figure)]);
        return figure.Root.Id;
    }

    /// <summary>Moves, uniformly scales and rotates the selection around its common center. Original samples never change.</summary>
    public static EditResult TransformInk(WorksSession session, ImmutableArray<Guid> strokeIds, double deltaX, double deltaY,
        double scale = 1, double rotation = 0, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        return ApplyInk(session, snapshot, WordInkEdits.Transform(snapshot, strokeIds, deltaX, deltaY, scale, rotation));
    }

    /// <summary>Whole-stroke eraser. Text comments remain in the review history.</summary>
    public static EditResult EraseInk(WorksSession session, ImmutableArray<Guid> strokeIds, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        return ApplyInk(session, snapshot, WordInkEdits.Erase(snapshot, strokeIds));
    }

    /// <summary>Attaches a standard point comment to the selection, or replies to its existing discussion.</summary>
    public static Guid AnnotateInk(WorksSession session, ImmutableArray<Guid> strokeIds, string author, string body,
        DateTimeOffset? at = null, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        var edits = WordInkEdits.Annotate(snapshot, strokeIds, CreateCommentMessage(author, body, at), out var threadId);
        ApplyInk(session, snapshot, edits);
        return threadId;
    }

    public static Task<WordInkRecognition> RecognizeInkAsync(WorksSession session, ImmutableArray<Guid> strokeIds,
        IWordInkRecognizer recognizer, long? revision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return WordInkEdits.RecognizeAsync(session.GetSnapshot(revision), strokeIds, recognizer, cancellationToken);
    }

    /// <summary>Inserts the reviewed result at a caret, preserving source strokes and any adjacent text.</summary>
    public static WordTextEditResult InsertInkText(WorksSession session, WordInkRecognition preview, TextRangePoint caret,
        string? reviewedText = null, string revisionAuthor = "Works SDK")
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preview);
        if (!ReferenceEquals(session.GetSnapshot(), preview.Source))
            throw new EditConflictException("文档已变更，请重新选择墨迹并识别。");
        string value = WordInkEdits.ValidateText(reviewedText ?? preview.Value);
        return ReplaceText(session, caret, caret, value, preview.Source.Revision, revisionAuthor);
    }

    private static EditResult ApplyInk(WorksSession session, DocumentSnapshot snapshot, ImmutableArray<DocumentEdit> edits) =>
        session.ApplyCommands(new(snapshot.Document.Id, snapshot.Revision, Guid.NewGuid(), "word.ink", edits));
}

public sealed partial class WordPageTextLayout
{
    /// <summary>Frontmost stroke whose pressure outline intersects the pointer, with a tolerance in page points.</summary>
    public Guid? HitTestInk(double x, double y, double tolerance = 3)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || tolerance is not (>= 0 and <= 96) ||
            x < 0 || y < 0 || x > Bounds.Width || y > Bounds.Height) return null;
        foreach (var placed in Ink.Reverse().OrderBy(item => item.Figure.Anchor.Wrap == TextPictureWrap.BehindText)
            .ThenByDescending(item => item.Figure.Anchor.ZOrder))
        {
            var node = placed.Figure.Root;
            var transform = TextFigureGeometry.NodeTransform(node, Matrix3x2.CreateTranslation((float)placed.X, (float)placed.Y));
            if (Matrix3x2.Invert(transform, out var inverse) &&
                TextInk.Hit(node, Vector2.Transform(new((float)x, (float)y), inverse), (float)tolerance))
                return node.Id;
        }
        return null;
    }
}

internal static class WordInkEdits
{
    internal const int MaximumSelection = 256;
    internal const int MaximumText = 16_384;

    internal static TextFigure NewFigure(DocumentSnapshot source, Guid anchorParagraphId, ImmutableArray<TextInkPoint> points,
        string color, double width)
    {
        var text = TextFigures.Document(source.Document);
        uint highest = text.Figures.Select(item => item.Anchor.ZOrder).DefaultIfEmpty().Max();
        return TextInk.Create(Guid.NewGuid(), anchorParagraphId, points, color, width, Math.Min(highest, uint.MaxValue - 2) + 1);
    }

    internal static ImmutableArray<TextFigure> Selection(DocumentSnapshot source, ImmutableArray<Guid> ids)
    {
        if (ids.IsDefaultOrEmpty || ids.Length > MaximumSelection || ids.Distinct().Count() != ids.Length)
            throw new ArgumentException($"请选取 1 到 {MaximumSelection} 条不同的墨迹。", nameof(ids));
        var requested = ids.ToHashSet();
        var strokes = TextFigures.Document(source.Document).Figures
            .Where(item => item.Root.Ink is not null && requested.Contains(item.Root.Id)).ToImmutableArray();
        if (strokes.Length != ids.Length) throw new EditConflictException("部分笔迹已被移除，请重新选择。");
        return strokes;
    }

    internal static ImmutableArray<DocumentEdit> Erase(DocumentSnapshot source, ImmutableArray<Guid> ids) =>
        [.. Selection(source, ids).Select(item => new RemoveTextFigure(item.Root.Id))];

    internal static ImmutableArray<DocumentEdit> Transform(DocumentSnapshot source, ImmutableArray<Guid> ids,
        double dx, double dy, double scale, double rotation)
    {
        if (!double.IsFinite(dx) || !double.IsFinite(dy) || scale is not (>= .01 and <= 100) || !double.IsFinite(rotation))
            throw new ArgumentException("请输入有效的平移距离、缩放比例和旋转角度。");
        var strokes = Selection(source, ids);
        if (strokes.Any(item => item.AnchorParagraphId != strokes[0].AnchorParagraphId ||
            item.Anchor is not { Horizontal: TextPictureHorizontalReference.Page, Vertical: TextPictureVerticalReference.Page,
                HorizontalAlignment: TextPictureAlignment.Offset, VerticalAlignment: TextPictureAlignment.Offset }))
            throw new InvalidOperationException("请选择锚定在同一段落、按页面坐标定位的墨迹。");
        var bounds = TextFigureGeometry.Enclosing(strokes.Select(item =>
            TextFigureGeometry.Bounds(item.Root, item.Anchor.X, item.Anchor.Y)));
        double cx = bounds.X + bounds.Width / 2, cy = bounds.Y + bounds.Height / 2;
        var (sin, cos) = Math.SinCos(rotation % 360 * Math.PI / 180);
        var edits = ImmutableArray.CreateBuilder<DocumentEdit>(strokes.Length);
        foreach (var item in strokes)
        {
            var frame = item.Root.Frame;
            double x = item.Anchor.X + frame.Width / 2 - cx, y = item.Anchor.Y + frame.Height / 2 - cy;
            var resized = frame with { Width = frame.Width * scale, Height = frame.Height * scale };
            var anchor = item.Anchor with
            {
                X = cx + dx + scale * (x * cos - y * sin) - resized.Width / 2,
                Y = cy + dy + scale * (x * sin + y * cos) - resized.Height / 2
            };
            edits.Add(new SetTextFigure(item with { Anchor = anchor,
                Root = item.Root with { Frame = resized, Rotation = (item.Root.Rotation + rotation % 360) % 360 } }));
        }
        return edits.MoveToImmutable();
    }

    internal static ImmutableArray<DocumentEdit> Annotate(DocumentSnapshot source, ImmutableArray<Guid> ids,
        TextCommentMessage message, out Guid threadId)
    {
        var strokes = Selection(source, ids);
        if (strokes.Any(item => item.AnchorParagraphId != strokes[0].AnchorParagraphId))
            throw new InvalidOperationException("请选取同一锚点下的墨迹添加批注。");
        var existing = strokes.Select(item => item.Root.Ink!.CommentThreadId).OfType<Guid>().Distinct().ToArray();
        if (existing.Length > 1) throw new InvalidOperationException("选区已有多条讨论，请分别回复。");
        var edits = ImmutableArray.CreateBuilder<DocumentEdit>();
        if (existing.Length == 1 && TextFigures.Document(source.Document).CommentThreads.Any(item => item.Id == existing[0]))
            edits.Add(new ReplyToTextComment(threadId = existing[0], message));
        else
            edits.Add(new AddTextComment(threadId = Guid.NewGuid(), strokes[0].AnchorParagraphId, 0, 0, message));
        foreach (var item in strokes)
        {
            if (item.Root.Ink!.CommentThreadId == threadId) continue;
            var ink = item.Root.Ink with { CommentThreadId = threadId };
            edits.Add(new SetTextFigure(item with { Root = item.Root with { Ink = ink } }));
        }
        return edits.ToImmutable();
    }

    internal static async Task<WordInkRecognition> RecognizeAsync(DocumentSnapshot source, ImmutableArray<Guid> ids,
        IWordInkRecognizer recognizer, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(recognizer);
        token.ThrowIfCancellationRequested();
        var request = new WordInkRecognitionRequest(source.Document.Id, source.Revision, Selection(source, ids));
        string? text = await recognizer.RecognizeAsync(request, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return new(source, request, string.IsNullOrWhiteSpace(text) ? null : ValidateText(text));
    }

    internal static string ValidateText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaximumText)
            throw new InvalidDataException($"请输入 1 到 {MaximumText} 个字符的转写文字。");
        return XmlConvert.VerifyXmlChars(value.ReplaceLineEndings("\n"));
    }
}
