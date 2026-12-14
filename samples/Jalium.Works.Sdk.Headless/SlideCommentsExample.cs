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
