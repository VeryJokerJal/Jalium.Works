using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

internal static class SlideCommentsExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(36, 48, 200, 72), "Review the source totals");
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [shape]);
        var original = new PresentationDocument(Guid.NewGuid(), [slide]);
        await using var session = PowerPointSdk.FromDocument(original);
        var at = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
        Guid threadId = PowerPointSdk.AddComment(session, slide.Id, shape.Id, "Lin", "Check the slide total.", at);
        Guid reply = PowerPointSdk.ReplyToComment(session, threadId, "Mori", "Confirmed against the source.", at.AddMinutes(1));
        PowerPointSdk.SetCommentResolved(session, threadId, true);
        var latest = session.GetSnapshot().Revision;
        var current = shape with { Text = "Current totals" };
        var incoming = shape with { Text = "Incoming totals" };
        session.ApplyCommands(new(session.DocumentId, latest, Guid.NewGuid(), "sdk-sample",
            [new SetSlides([slide with { Objects = [current] }])]));
        var review = PowerPointSdk.ReviewObjectMerge(session, 0, original with { Slides = [slide with { Objects = [incoming] }] });
        if (review.Conflicts.Length != 1 || review.Conflicts[0].Baseline?.Item != shape ||
            review.Conflicts[0].Current?.Item != current || review.Conflicts[0].Incoming?.Item != incoming ||
            PowerPointSdk.CompareRevisions(session, 0).Objects.Single().After?.Item != current)
            throw new InvalidDataException("Presentation comparison did not retain both object edits and their baseline.");

        foreach (var (format, name) in new[] { (DocumentFormat.Pptx, "comments.pptx"), (DocumentFormat.Works, "comments.jwork") })
        {
            using var copy = new MemoryStream();
            await session.SaveCopyAsync(copy, format, cancellationToken: token);
            copy.Position = 0;
            if (format == DocumentFormat.Pptx)
            {
                CheckNativeComments(copy);
                copy.Position = 0;
            }
            await using var reopened = await PowerPointSdk.OpenAsync(copy, new WorksOpenOptions(name), token);
            var thread = PowerPointSdk.GetCommentThreads(reopened, slide.Id).Single();
            if (thread.Id != threadId || thread.Anchor.ObjectId != shape.Id || !thread.Resolved ||
                thread.Messages[0].Author != "Lin" || thread.Messages[0].CreatedAt != at || thread.Messages[1].Id != reply ||
                thread.Messages[1].ReplyTo != thread.Messages[0].Id || PowerPointSdk.LocateComment(reopened, threadId).State != SlideCommentAnchorState.Object)
                throw new InvalidDataException($"The review thread changed its object, author, time, reply or resolution in {name}.");
        }
        Console.WriteLine("Reopened object comments in native PPTX and JWORK and retained both versions of a conflicting slide edit.");

        using var source = new MemoryStream();
        await session.SaveCopyAsync(source, DocumentFormat.Pptx, cancellationToken: token);
        source.Position = 0;
        await using var opened = await PowerPointSdk.OpenAsync(source, new("source-review.pptx"), token);
        Guid added = PowerPointSdk.ReplyToComment(opened, threadId, "Lin", "Recorded the correction.", at.AddMinutes(2), reply);
        PowerPointSdk.SetCommentResolved(opened, threadId, false);
        using var revised = new MemoryStream();
        var write = await opened.SaveCopyAsync(revised, DocumentFormat.Pptx, cancellationToken: token);
        if (!write.Preview.Notices.Any(notice => notice.Code == "PPT-PACKAGE-COMMENTS-UPDATED"))
            throw new InvalidDataException("Saving the review did not use the original presentation package.");
        revised.Position = 0;
        await using var reopenedSource = await PowerPointSdk.OpenAsync(revised, new("revised-review.pptx"), token);
        var actual = PowerPointSdk.GetCommentThreads(reopenedSource).Single();
        if (actual.Id != threadId || actual.Resolved || actual.Messages.Length != 3 ||
            actual.Messages[2].Id != added || actual.Messages[2].ReplyTo != reply || actual.Anchor.ObjectId != shape.Id)
            throw new InvalidDataException("An original-package review update lost the reply hierarchy, anchor or state.");
        revised.Position = 0;
        using (var package = new ZipArchive(revised, ZipArchiveMode.Read, leaveOpen: true))
        using (var comments = package.GetEntry("ppt/comments/comment1.xml")!.Open())
        {
            XNamespace legacy = "http://schemas.microsoft.com/office/powerpoint/2012/main";
            if (XElement.Load(comments).Descendants(legacy + "parentCm").Count() != 2)
                throw new InvalidDataException("The original package lost the native parent links for the replies.");
        }
        Console.WriteLine("WORKS_NATIVE_PRESENTATION_REVIEW_SDK_OK");
        await VerifyModernAsync(original, token);
    }

    private static async Task VerifyModernAsync(PresentationDocument original, CancellationToken token)
    {
        using var bytes = new MemoryStream();
        await using (var source = PowerPointSdk.FromDocument(original))
            await source.SaveCopyAsync(bytes, DocumentFormat.Pptx, cancellationToken: token);
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Update, leaveOpen: true)) ModernSlideReviewFixture.Attach(zip);
        bytes.Position = 0;
        await using var imported = await PowerPointSdk.OpenAsync(bytes, new("modern-review.pptx"), token);
        var thread = PowerPointSdk.GetCommentThreads(imported).Single();
        if (!thread.Resolved || thread.Anchor.ObjectId != original.Slides[0].Objects[0].Id || thread.Messages[1].ReplyTo != thread.Messages[0].Id)
            throw new InvalidDataException("The modern review lost its original state, shape or reply on import.");
        var reply = PowerPointSdk.ReplyToComment(imported, thread.Id, "Mori", "已核对。", replyTo: thread.Messages[1].Id);
        PowerPointSdk.SetCommentResolved(imported, thread.Id, false);
        using var saved = new MemoryStream();
        var update = await imported.SaveCopyAsync(saved, DocumentFormat.Pptx, cancellationToken: token);
        if (!update.Preview.Notices.Any(notice => notice.Code == "PPT-PACKAGE-COMMENTS-UPDATED" && notice.Location == ModernSlideReviewFixture.CommentsPart))
            throw new InvalidDataException("The modern thread did not save through the original package.");
        saved.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(saved, new("updated-modern-review.pptx"), token);
        var changed = PowerPointSdk.GetCommentThreads(reopened).Single();
        if (changed.Id != thread.Id || changed.Resolved || changed.Messages[2].Id != reply || changed.Messages[2].ReplyTo != thread.Messages[1].Id)
            throw new InvalidDataException("The modern thread lost its added reply or its reopened state.");
        using var zipRead = new ZipArchive(saved, ZipArchiveMode.Read, leaveOpen: true);
        var ns = ModernSlideReviewFixture.Modern;
        var native = ModernSlideReviewFixture.Read(zipRead, ModernSlideReviewFixture.CommentsPart).Element(ns + "cm")!;
        if ((string?)native.Attribute("status") != "active" || native.Element(ns + "replyLst")?.Elements(ns + "reply").Count() != 2)
            throw new InvalidDataException("The package did not retain its modern comment markup.");
        Console.WriteLine("WORKS_NATIVE_MODERN_PRESENTATION_REVIEW_SDK_OK");
        await VerifyModernCopiesAsync(reopened, changed, token);
    }

    private static async Task VerifyModernCopiesAsync(WorksSession session, SlideCommentThread source, CancellationToken token)
    {
        Guid copy = Guid.NewGuid();
        PowerPointSdk.DuplicateSlide(session, source.Anchor.SlideId, copy);
        var thread = PowerPointSdk.GetCommentThreads(session, copy).Single();
        PowerPointSdk.SetCommentResolved(session, thread.Id, true);
        var added = new Slide(Guid.NewGuid(), null, []);
        PowerPointSdk.InsertSlide(session, 2, added);
        var note = PowerPointSdk.AddComment(session, added.Id, null, "Mori", "Review this page separately.");
        using var saved = new MemoryStream();
        var result = await session.SaveCopyAsync(saved, DocumentFormat.Pptx, cancellationToken: token);
        if (!result.Preview.Notices.Any(notice => notice.Code == "PPT-PACKAGE-NATIVE-SLIDE-COPY"))
            throw new InvalidDataException("The reviewed slide was not duplicated inside its original PPTX.");
        using (var zip = new ZipArchive(saved, ZipArchiveMode.Read, leaveOpen: true))
        {
            if (zip.GetEntry("ppt/commentAuthors.xml") is not null ||
                zip.Entries.Count(entry => entry.FullName.StartsWith("ppt/comments/modern-comment-works", StringComparison.Ordinal)) != 2)
                throw new InvalidDataException("An inserted or copied slide lost its native modern review part.");
        }
        saved.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(saved, new("copied-modern-review.pptx"), token);
        var actual = PowerPointSdk.GetCommentThreads(reopened, copy).Single();
        if (actual.Id != thread.Id || actual.Id == source.Id || !actual.Resolved ||
            actual.Anchor.ObjectId != PowerPointSdk.GetDocument(reopened).Slides[1].Objects.Single().Id ||
            actual.Anchor.ObjectId == source.Anchor.ObjectId || actual.Messages[2].ReplyTo != thread.Messages[1].Id ||
            PowerPointSdk.GetCommentThreads(reopened, source.Anchor.SlideId).Single().Resolved ||
            PowerPointSdk.GetCommentThreads(reopened, added.Id).Single().Id != note)
            throw new InvalidDataException("The new or copied review changed its identity, target, hierarchy or resolution.");
        Console.WriteLine("WORKS_NATIVE_MODERN_REVIEW_COPY_SDK_OK");
        var query = new SlideSearchOptions("已核对", Content: SlideSearchContent.Comments,
            Selection: new(copy, [actual.Anchor.ObjectId!.Value]));
        var match = PowerPointSdk.Find(reopened, query, cancellationToken: token).Matches.Single();
        var preview = PowerPointSdk.PreviewReplace(reopened, query, "不可写入", cancellationToken: token);
        if (match.Location.Comment is not { Resolved: true, AnchorState: SlideCommentAnchorState.Object } located ||
            located.ThreadId != thread.Id || located.MessageId != thread.Messages[2].Id || located.ReplyTo != thread.Messages[1].Id ||
            preview.ChangeCount != 0 ||
            preview.Replacements.Single().BlockedReason is null || PowerPointSdk.ApplyReplace(reopened, preview).Changed)
            throw new InvalidDataException("Presentation search did not locate and protect the copied review message.");
        Console.WriteLine("WORKS_PRESENTATION_REVIEW_SEARCH_SDK_OK");
        var textId = PowerPointSdk.AddTextComment(reopened, copy, actual.Anchor.ObjectId!.Value, 11, 6, "Mori", "Review this word.");
        using var selected = new MemoryStream();
        await reopened.SaveCopyAsync(selected, DocumentFormat.Pptx, cancellationToken: token);
        selected.Position = 0;
        await using var ranged = await PowerPointSdk.OpenAsync(selected, new("selected-review.pptx"), token);
        var expected = new SlideCommentTextRange(11, "source");
        if (PowerPointSdk.LocateComment(ranged, textId).TextRange != expected)
            throw new InvalidDataException("The native selection no longer identifies the quoted source word.");
        var next = Guid.NewGuid();
        PowerPointSdk.DuplicateSlide(ranged, copy, next);
        using var duplicate = new MemoryStream();
        await ranged.SaveCopyAsync(duplicate, DocumentFormat.Pptx, cancellationToken: token);
        duplicate.Position = 0;
        await using var checkedCopy = await PowerPointSdk.OpenAsync(duplicate, new("selected-copy.pptx"), token);
        var anchor = PowerPointSdk.GetCommentThreads(checkedCopy, next).Single(item => item.Anchor.TextRange is not null).Anchor;
        if (anchor.ObjectId == actual.Anchor.ObjectId || anchor.TextRange != expected)
            throw new InvalidDataException("The selected source word did not move to the duplicated shape.");
        Console.WriteLine("WORKS_PRESENTATION_TEXT_RANGE_SDK_OK");
    }

    private static void CheckNativeComments(Stream copy)
    {
        using var package = new ZipArchive(copy, ZipArchiveMode.Read, leaveOpen: true);
        XNamespace p = "http://schemas.openxmlformats.org/presentationml/2006/main";
        using var authors = package.GetEntry("ppt/commentAuthors.xml")!.Open();
        using var comments = package.GetEntry("ppt/comments/comment1.xml")!.Open();
        if (XElement.Load(authors).Elements(p + "cmAuthor").Count() != 2 ||
            !XElement.Load(comments).Elements(p + "cm").Select(item => item.Element(p + "text")?.Value)
                .SequenceEqual(["Check the slide total.", "Confirmed against the source."]))
            throw new InvalidDataException("The PPTX package lacks the native comment authors and comment text.");
    }
}
