using System.Collections.Immutable;
using System.Xml;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

internal static class SharedReviewComments
{
    internal const int PageSize = 12;
    private const int ExcerptLength = 180;
    internal const int MaximumBodyLength = 8192;

    internal static RemoteReviewPage Read(OfficeDocument document, long revision, int position, string? cell, int offset,
        CancellationToken token)
    {
        switch (document)
        {
            case TextDocument text:
            {
                int detached = text.CommentThreads.Count(thread => !thread.Anchor.CanLocate);
                var paragraphs = TextComments.Paragraphs(text).ToArray();
                if (paragraphs.Length == 0) return Empty(revision) with { DetachedThreadCount = detached };
                int page = Math.Min(position, paragraphs.Length);
                var paragraph = paragraphs[page - 1];
                string label = page <= text.Paragraphs.Length ? $"正文第 {page} 段" : $"表格段落 {page - text.Paragraphs.Length}";
                return Page(revision, page, paragraphs.Length, new(paragraph.Id, label, Excerpt(paragraph.Text)), offset,
                    text.CommentThreads.Where(thread => thread.Anchor.CanLocate && thread.Anchor.ParagraphId == paragraph.Id)
                        .SelectMany(TextMessages)) with { DetachedThreadCount = detached };
            }
            case WorkbookDocument workbook:
            {
                var sheets = ReviewSheets(workbook).ToArray();
                if (sheets.Length == 0) return Empty(revision);
                int page = Math.Min(position, sheets.Length);
                var sheet = sheets[page - 1];
                if (FindCell(workbook, sheet, cell, token) is not { } address)
                    return Page(revision, page, sheets.Length, new(sheet.Id, sheet.Name, "此工作表暂无可审阅的单元格。", CanPost: false), offset, []);
                var target = new RemoteReviewTarget(sheet.Id, sheet.Name,
                    sheet.Notes.ContainsKey(address) ? "此单元格保存有传统备注。" : null,
                    address.ToString(), !sheet.Notes.ContainsKey(address));
                if (!sheet.CommentThreads.TryGetValue(address, out var thread))
                    return Page(revision, page, sheets.Length, target, offset, []);
                return Page(revision, page, sheets.Length, target, offset, thread.Replies.Prepend(thread.Root)
                    .Select((message, index) => new RemoteReviewMessage(thread.Id, message.Id,
                        workbook.CommentPeople.GetValueOrDefault(message.PersonId)?.DisplayName ?? "未知作者",
                        message.Text, message.CreatedAt, index > 0, thread.IsResolved)));
            }
            case PresentationDocument deck:
            {
                var slides = deck.Slides.Where(slide => !slide.Hidden).ToArray();
                if (slides.Length == 0) return Empty(revision);
                int page = Math.Min(position, slides.Length);
                var slide = slides[page - 1];
                return Page(revision, page, slides.Length, new(slide.Id, $"幻灯片 {page}"), offset,
                    deck.CommentThreads.Where(thread => thread.Anchor.SlideId == slide.Id)
                        .SelectMany(thread => thread.Messages.Select((message, index) =>
                            new RemoteReviewMessage(thread.Id, message.Id, message.Author, message.Body,
                                message.CreatedAt, index > 0, thread.Resolved))));
            }
            default:
                throw Invalid("此文档类型不支持共享批注。");
        }
    }

    internal static RemoteReviewPage ReadDetached(OfficeDocument document, long revision, int position, int offset)
    {
        if (document is not TextDocument text) throw Invalid("仅文字文档支持查看失去定位的批注。");
        var detached = text.CommentThreads.Where(thread => !thread.Anchor.CanLocate).ToArray();
        if (detached.Length == 0) return Empty(revision) with { IsDetached = true };
        int page = Math.Min(position, detached.Length);
        var thread = detached[page - 1];
        string label = thread.Anchor.State switch
        {
            TextCommentAnchorState.ParagraphRemoved => "原段落已删除",
            TextCommentAnchorState.TextRemoved => "原文字已删除",
            TextCommentAnchorState.AmbiguousEdit => "编辑后无法确定原位置",
            _ => "原位置无法定位"
        };
        var target = new RemoteReviewTarget(thread.Id, label, thread.Anchor.OriginalQuote, CanPost: false);
        return Page(revision, page, detached.Length, target, offset, TextMessages(thread, canReply: false))
            with { IsDetached = true, DetachedThreadCount = detached.Length };
    }

    private static IEnumerable<RemoteReviewMessage> TextMessages(TextCommentThread thread) => TextMessages(thread, canReply: true);

    private static IEnumerable<RemoteReviewMessage> TextMessages(TextCommentThread thread, bool canReply) =>
        thread.Messages.Select((message, index) => new RemoteReviewMessage(thread.Id, message.Id, message.Author, message.Body,
            message.CreatedAt, index > 0, thread.Resolved) { CanReply = canReply });

    internal static void Validate(RemoteReviewResolution update)
    {
        ValidateThreadEdit(update.BaseRevision, update.IdempotencyKey, update.TargetId, update.ThreadId);
        if (update.Cell is { Length: > 24 }) throw Invalid("单元格地址过长。");
    }

    internal static void Validate(RemoteReviewAnchorRepair repair)
    {
        ValidateThreadEdit(repair.BaseRevision, repair.IdempotencyKey, repair.TargetId, repair.ThreadId);
        if (repair.Quote is { Length: > TextComments.MaximumQuoteLength }) throw Invalid("引用文字过长。");
        try
        {
            if (repair.Quote is { Length: > 0 }) _ = XmlConvert.VerifyXmlChars(repair.Quote);
        }
        catch (XmlException) { throw Invalid("引用包含无法保存的字符。"); }
    }

    private static void ValidateThreadEdit(long revision, Guid key, Guid target, Guid thread)
    {
        if (revision < 0 || key == Guid.Empty || target == Guid.Empty || thread == Guid.Empty)
            throw Invalid("请检查批注位置、线程和修订。");
    }

    internal static DocumentEdit CreateResolution(OfficeDocument document, RemoteReviewResolution update, string author,
        CancellationToken token)
    {
        if (document is not WorkbookDocument && !string.IsNullOrWhiteSpace(update.Cell))
            throw Invalid("只有工作表批注需要单元格地址。");
        switch (document)
        {
            case TextDocument text when text.CommentThreads.Any(thread => thread.Id == update.ThreadId &&
                thread.Anchor.CanLocate && thread.Anchor.ParagraphId == update.TargetId):
                return new SetTextCommentResolved(update.ThreadId, new(Guid.NewGuid(), author, DateTimeOffset.UtcNow, update.Resolved));

            case WorkbookDocument workbook when ReviewSheets(workbook).FirstOrDefault(sheet => sheet.Id == update.TargetId) is { } sheet:
                if (string.IsNullOrWhiteSpace(update.Cell) || FindCell(workbook, sheet, update.Cell, token) is not { } address)
                    throw Invalid("请输入可见的单元格地址。");
                if (sheet.CommentThreads.GetValueOrDefault(address) is not { } thread || thread.Id != update.ThreadId)
                    throw Stale();
                return new SetWorksheetCommentThread(sheet.Id, address, thread with
                {
                    Root = thread.Root with { Resolved = update.Resolved }
                });

            case PresentationDocument deck when deck.Slides.Any(slide => slide.Id == update.TargetId && !slide.Hidden) &&
                deck.CommentThreads.Any(thread => thread.Id == update.ThreadId && thread.Anchor.SlideId == update.TargetId):
                return new SetSlideCommentResolved(update.ThreadId, update.Resolved);

            case PdfDocument:
                throw Invalid("PDF 批注不支持设置解决状态。");

            default:
                throw Stale();
        }
    }

    internal static DocumentEdit CreateAnchorRepair(OfficeDocument document, RemoteReviewAnchorRepair repair)
    {
        if (document is not TextDocument text) throw Invalid("仅文字文档支持重新定位失去定位的批注。");
        if (!text.CommentThreads.Any(thread => thread.Id == repair.ThreadId && !thread.Anchor.CanLocate) ||
            TextComments.Paragraphs(text).FirstOrDefault(paragraph => paragraph.Id == repair.TargetId) is not { } target)
            throw Stale();
        var (start, length) = QuoteRange(target.Text, repair.Quote);
        return new ReanchorTextComment(repair.ThreadId, target.Id, start, length);
    }

    internal static void Validate(RemoteReviewPost post)
    {
        bool needsBody = post.ThreadId.HasValue || post.PdfPlacement?.Kind is null or RemotePdfReviewKind.Note;
        if (!post.MentionedSubjects.IsDefaultOrEmpty &&
            (post.MentionedSubjects.Length > RemoteReviewPost.MaximumMentionedSubjects || post.MentionedSubjects.Contains(Guid.Empty) ||
                post.MentionedSubjects.Distinct().Count() != post.MentionedSubjects.Length))
            throw Invalid("请最多选择八位不同的批注接收者。");
        if (post.BaseRevision < 0 || post.IdempotencyKey == Guid.Empty || post.TargetId == Guid.Empty ||
            post.ThreadId == Guid.Empty || post.Body is null || post.Body.Length > MaximumBodyLength ||
            needsBody && string.IsNullOrWhiteSpace(post.Body) ||
            post.Cell is { Length: > 24 } || post.Quote is { Length: > TextComments.MaximumQuoteLength })
            throw Invalid("请检查批注位置、修订和内容长度。");
        try
        {
            _ = XmlConvert.VerifyXmlChars(post.Body);
            if (post.Quote is { Length: > 0 }) _ = XmlConvert.VerifyXmlChars(post.Quote);
        }
        catch (XmlException) { throw Invalid("批注或引用包含无法保存的字符。"); }
    }

    internal static DocumentEdit CreateEdit(OfficeDocument document, RemoteReviewPost post, Guid authorId,
        string author, CancellationToken token)
    {
        if (post.PdfPlacement is not null) throw Invalid("PDF 批注位置只适用于 PDF 文档。");
        var now = DateTimeOffset.UtcNow;
        Guid messageId = Guid.NewGuid();
        Guid? reply = post.ThreadId;
        if ((document is not TextDocument || reply.HasValue) && !string.IsNullOrEmpty(post.Quote))
            throw Invalid("引用文字适用于新建文字段落批注。");
        switch (document)
        {
            case TextDocument text when TextComments.Paragraphs(text).FirstOrDefault(paragraph => paragraph.Id == post.TargetId) is { } paragraph:
            {
                string body = post.Body;
                var message = new TextCommentMessage(messageId, author, body, now) { Mentions = TextComments.FindMentions(body) };
                if (reply is { } id)
                {
                    if (!text.CommentThreads.Any(thread => thread.Id == id && thread.Anchor.CanLocate && thread.Anchor.ParagraphId == paragraph.Id))
                        throw Stale();
                    return new ReplyToTextComment(id, message);
                }
                var range = QuoteRange(paragraph.Text, post.Quote);
                return new AddTextComment(Guid.NewGuid(), paragraph.Id, range.Start, range.Length, message);
            }
            case WorkbookDocument workbook when ReviewSheets(workbook).FirstOrDefault(sheet => sheet.Id == post.TargetId) is { } sheet:
            {
                if (string.IsNullOrWhiteSpace(post.Cell) || FindCell(workbook, sheet, post.Cell, token) is not { } address)
                    throw Invalid("请输入可见的单元格地址。");
                if (sheet.Notes.ContainsKey(address)) throw Invalid("此单元格已有传统备注，请选择其他单元格。");
                var existing = sheet.CommentThreads.GetValueOrDefault(address);
                if (existing?.Id != reply) throw Stale();
                var message = new WorksheetCommentMessage(messageId, authorId, post.Body, now, existing?.Root.Id);
                WorksheetCommentThread updated = existing is null ? new(message) : existing with { Replies = existing.Replies.Add(message) };
                return new SetWorksheetCommentThread(sheet.Id, address, updated,
                    workbook.CommentPeople.ContainsKey(authorId) ? [] : [new(authorId, author)]);
            }
            case PresentationDocument deck when deck.Slides.Any(slide => slide.Id == post.TargetId && !slide.Hidden):
            {
                var message = new SlideCommentMessage(messageId, author, post.Body, now);
                if (reply is not { } id) return new AddSlideComment(Guid.NewGuid(), post.TargetId, null, message);
                if (!deck.CommentThreads.Any(thread => thread.Id == id && thread.Anchor.SlideId == post.TargetId)) throw Stale();
                return new ReplyToSlideComment(id, message);
            }
            default:
                throw Stale();
        }
    }

    private static RemoteReviewPage Empty(long revision) => new(revision, 0, 0, null, 0, 0, []);

    internal static RemoteReviewPage Page(long revision, int position, int count, RemoteReviewTarget target, int requested,
        IEnumerable<RemoteReviewMessage> messages)
    {
        var items = messages.ToArray();
        int offset = items.Length == 0 ? 0 : Math.Min(requested / PageSize, (items.Length - 1) / PageSize) * PageSize;
        return new(revision, position, count, target, offset, items.Length, [.. items.Skip(offset).Take(PageSize)]);
    }

    private static IEnumerable<Worksheet> ReviewSheets(WorkbookDocument workbook) =>
        workbook.Sheets.Where(sheet => sheet.IsVisible && !sheet.IsChartSheet);

    private static CellAddress? FindCell(WorkbookDocument workbook, Worksheet sheet, string? cell, CancellationToken token)
    {
        var calculation = new WorkbookCalculation(workbook);
        var rows = calculation.GetRowVisibility(sheet.Id, token);
        var columns = calculation.GetColumnVisibility(sheet.Id);
        if (!rows.IsComplete || rows.Hidden.Length >= CellAddress.RowCount || columns.Hidden.Length >= CellAddress.ColumnCount)
            return null;
        if (string.IsNullOrWhiteSpace(cell)) return new(rows.RowAt(0), columns.ColumnAt(0));
        if (cell.Length > 24 || !CellAddress.TryParse(cell, out var address) ||
            !rows.IsVisible(address.Row) || !columns.IsVisible(address.Column))
            throw Invalid("请输入当前工作表中可见的单元格地址。");
        return address;
    }

    private static string Excerpt(string value)
    {
        if (value.Length <= ExcerptLength) return value;
        int end = char.IsHighSurrogate(value[ExcerptLength - 1]) ? ExcerptLength - 1 : ExcerptLength;
        return value[..end] + "…";
    }

    private static (int Start, int Length) QuoteRange(string text, string? quote)
    {
        if (string.IsNullOrEmpty(quote)) return (0, text.Length);
        int start = text.IndexOf(quote, StringComparison.Ordinal);
        if (start < 0 || text.LastIndexOf(quote, StringComparison.Ordinal) != start ||
            !TextComments.ValidRange(text, start, quote.Length))
            throw Invalid("引用文字需要在当前段落中完整匹配一处。");
        return (start, quote.Length);
    }

    private static WorksSdkException Stale() => WorksSdk.Error("REVISION_CONFLICT", "shared-review",
        "批注位置或线程已更新。", "刷新审阅内容后确认位置。", retryable: true);
    private static WorksSdkException Invalid(string message) =>
        WorksSdk.Error("INVALID_ARGUMENT", "shared-review", message, "检查当前批注内容与位置。");
}
