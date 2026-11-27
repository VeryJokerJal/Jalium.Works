using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;

namespace Jalium.Works.Tests;

public sealed class SlideCommentTests
{
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace Pr = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly DateTimeOffset When = new(2026, 11, 27, 10, 14, 12, TimeSpan.FromHours(8));

    [Fact]
    public async Task NativePptxAndJworkRoundTripObjectThreadsAndRealOfficeComments()
    {
        var box = Shape("Confirm the diagram");
        var anchor = Slide(box);
        var second = Slide();
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [anchor, second]));
        var review = PowerPointSdk.AddComment(session, anchor.Id, box.Id, "Lin", "请核对数据。", When);
        var other = PowerPointSdk.AddComment(session, second.Id, null, "Mori", "Page review", When);
        var reply = PowerPointSdk.ReplyToComment(session, review, "Lin", "Verified values", When.AddMinutes(1));
        PowerPointSdk.SetCommentResolved(session, review, true);
        Assert.True(session.Undo());
        Assert.False(PowerPointSdk.GetCommentThreads(session)[0].Resolved);
        Assert.True(session.Redo());

        var relocated = anchor with { Objects = [box with { Bounds = new(135, 45, 120, 40) }] };
        Apply(session, [second, relocated]);
        var expected = PowerPointSdk.GetCommentThreads(session);
        Assert.Equal(new[] { review, other }, expected.Select(thread => thread.Id));
        Assert.Equal(reply, expected[0].Messages[1].Id);
        Assert.Equal(expected[0].Messages[0].Id, expected[0].Messages[1].ReplyTo);
        Assert.Equal(new SlideCommentPosition(12, 18), expected[0].Anchor.OriginalPosition);
        Assert.Equal(new SlideCommentLocation(anchor.Id, 2, box.Id, SlideCommentAnchorState.Object, new(135, 45)),
            PowerPointSdk.LocateComment(session, review));
        Assert.Equal(new SlideReviewState(anchor.Id, 2, 0, 1, 0), PowerPointSdk.GetSlideReviewState(session)[1]);

        foreach (var (format, name) in new[] { (Engine.DocumentFormat.Pptx, "review.pptx"), (Engine.DocumentFormat.Works, "review.jwork") })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            stream.Position = 0;
            if (format == Engine.DocumentFormat.Pptx)
            {
                CheckMarkup(stream);
                stream.Position = 0;
            }
            await using var reopened = await PowerPointSdk.OpenAsync(stream, new(name));
            Assert.Empty(reopened.Compatibility);
            var actual = PowerPointSdk.GetCommentThreads(reopened);
            Assert.Equal(expected.Select(thread => thread.Id), actual.Select(thread => thread.Id));
            for (int index = 0; index < expected.Length; index++)
            {
                Assert.Equal(expected[index].Anchor, actual[index].Anchor);
                Assert.Equal(expected[index].Resolved, actual[index].Resolved);
                Assert.Equal(expected[index].Messages.AsEnumerable(), actual[index].Messages);
            }
        }
    }

    [Fact]
    public async Task ClassicExternalCommentsWithoutWorksMetadataKeepAuthorDateAndPagePosition()
    {
        var slide = Slide();
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]));
        var message = new SlideCommentMessage(Guid.NewGuid(), "Lin Fang", "Imported classic comment", When, "LF");
        session.ApplyCommands(new(session.DocumentId, 0, Guid.NewGuid(), "test",
            [new AddSlideComment(Guid.NewGuid(), slide.Id, null, message)]));
        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, Engine.DocumentFormat.Pptx);
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
        {
            const string path = "ppt/comments/comment1.xml";
            var xml = Read(zip, path);
            var item = xml.Element(P + "cm")!;
            item.Element(P + "extLst")!.Remove();
            item.Element(P + "pos")!.SetAttributeValue("x", 127000);
            item.Element(P + "pos")!.SetAttributeValue("y", 254000);
            Write(zip, path, xml);
        }
        stream.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(stream, new("classic.pptx"));
        var thread = Assert.Single(PowerPointSdk.GetCommentThreads(reopened));
        Assert.Null(thread.Anchor.ObjectId);
        Assert.Equal(new SlideCommentPosition(10, 20), thread.Anchor.OriginalPosition);
        var imported = Assert.Single(thread.Messages);
        Assert.Equal(message.Author, imported.Author);
        Assert.Equal(message.Body, imported.Body);
        Assert.Equal(message.Initials, imported.Initials);
        Assert.True(When.EqualsExact(imported.CreatedAt!.Value));
    }

    [Fact]
    public async Task RemovedObjectsAndSlidesKeepEvidenceAndRequireAcknowledgementBeforeLossyExport()
    {
        var box = Shape("Original target");
        var slide = Slide(box);
        var other = Slide();
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide, other]));
        var review = PowerPointSdk.AddComment(session, slide.Id, box.Id, "Lin", "Keep target evidence", When);
        Apply(session, [slide with { Objects = [] }, other]);
        Assert.Equal(SlideCommentAnchorState.ObjectRemoved, PowerPointSdk.LocateComment(session, review).State);
        Assert.Equal(1, PowerPointSdk.GetSlideReviewState(session)[0].DetachedThreads);
        Apply(session, [other]);
        Assert.Equal(SlideCommentAnchorState.SlideRemoved, PowerPointSdk.LocateComment(session, review).State);
        Assert.Equal("Original target", PowerPointSdk.GetCommentThreads(session)[0].Anchor.ObjectLabel);

        using var destination = new MemoryStream();
        var refused = await Assert.ThrowsAsync<WorksSdkException>(() => session.SaveCopyAsync(destination, Engine.DocumentFormat.Pptx));
        Assert.Contains(refused.Notices, item => item.Code == "PPT-COMMENT-SLIDE-REMOVED");
        Assert.Equal(0, destination.Length);
        await session.SaveCopyAsync(destination, Engine.DocumentFormat.Works);
        destination.Position = 0;
        await using var copy = await PowerPointSdk.OpenAsync(destination, new("detached.jwork"));
        Assert.Equal(SlideCommentAnchorState.SlideRemoved, PowerPointSdk.LocateComment(copy, review).State);
        PowerPointSdk.DeleteComment(copy, review);
        Assert.Empty(PowerPointSdk.GetCommentThreads(copy));
        Assert.True(copy.Undo());
        Assert.Single(PowerPointSdk.GetCommentThreads(copy));
    }

    [Fact]
    public async Task RejectsStaleWritesAndReturnsBothPeerEditsWithTheCommonObject()
    {
        var shape = Shape("Original");
        var slide = Slide(shape);
        var deck = new PresentationDocument(Guid.NewGuid(), [slide]);
        await using var session = PowerPointSdk.FromDocument(deck);
        var a = shape with { Text = "Current" };
        var b = shape with { Text = "Incoming" };
        Apply(session, [slide with { Objects = [a] }]);
        var stale = Assert.Throws<WorksSdkException>(() => PowerPointSdk.AddComment(session, slide.Id, shape.Id, "Peer", "Stale", expectedRevision: 0));
        Assert.Equal("REVISION_CONFLICT", stale.Diagnostic.Code);
        Assert.Empty(PowerPointSdk.GetCommentThreads(session));
        var changed = Assert.Single(PowerPointSdk.CompareRevisions(session, 0, 1).Objects);
        Assert.Equal(a, changed.After!.Item);
        var conflicting = deck with { Slides = [slide with { Objects = [b] }] };
        var evidence = Assert.Single(PowerPointSdk.ReviewObjectMerge(session, 0, conflicting).Conflicts);
        Assert.Equal(shape.Id, evidence.ObjectId);
        Assert.Equal(shape, evidence.Baseline!.Item);
        Assert.Equal(a, evidence.Current!.Item);
        Assert.Equal(b, evidence.Incoming!.Item);
        Assert.Empty(PowerPointSdk.ReviewObjectMerge(session, 0, PowerPointSdk.GetDocument(session)).Conflicts);
        Assert.Equal(a, PowerPointSdk.GetDocument(session).Slides[0].Objects[0]);
    }

    [Fact]
    public async Task ModernCommentsAreDiagnosedAndTheirUneditedSourceCanStillBeCopied()
    {
        XNamespace modern = "http://schemas.microsoft.com/office/powerpoint/2018/8/main";
        const string modernPart = "ppt/comments/modern1.xml", relations = "ppt/slides/_rels/slide1.xml.rels";
        await using var session = PowerPointSdk.Create();
        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, Engine.DocumentFormat.Pptx);
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
        {
            var xml = Read(zip, relations);
            xml.Add(new XElement(Pr + "Relationship", new XAttribute("Id", "rIdModernComments"),
                new XAttribute("Type", "http://schemas.microsoft.com/office/2018/10/relationships/comments"),
                new XAttribute("Target", "../comments/modern1.xml")));
            Write(zip, relations, xml);
            Write(zip, modernPart, new XElement(modern + "cmLst"));
            var contentTypes = Read(zip, "[Content_Types].xml");
            contentTypes.Add(new XElement(contentTypes.Name.Namespace + "Override",
                new XAttribute("PartName", "/" + modernPart), new XAttribute("ContentType", "application/vnd.ms-powerpoint.comments+xml")));
            Write(zip, "[Content_Types].xml", contentTypes);
        }
        byte[] original = stream.ToArray();
        stream.Position = 0;
        await using var opened = await PowerPointSdk.OpenAsync(stream, new("modern.pptx"));
        Assert.Contains(opened.Compatibility, item => item.Code == "PPT-MODERN-COMMENTS");
        Assert.Empty(PowerPointSdk.GetCommentThreads(opened));
        using var untouched = new MemoryStream();
        await opened.SaveCopyAsync(untouched, Engine.DocumentFormat.Pptx);
        Assert.Equal(original, untouched.ToArray());
    }

    private static void CheckMarkup(Stream stream)
    {
        using (var read = Pptx.Open(stream, false))
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2010).Validate(read));
        stream.Position = 0;
        using var package = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        var authors = Read(package, "ppt/commentAuthors.xml").Elements(P + "cmAuthor").ToArray();
        Assert.Contains(authors, item => (string?)item.Attribute("name") == "Lin" && (string?)item.Attribute("lastIdx") == "2");
        var comments = Read(package, "ppt/comments/comment2.xml").Elements(P + "cm").ToArray();
        Assert.Equal(new[] { "请核对数据。", "Verified values" }, comments.Select(item => item.Element(P + "text")!.Value));
        Assert.Equal(new[] { "1", "2" }, comments.Select(item => (string?)item.Attribute("idx")));
        Assert.Equal("1714500", (string?)comments[0].Element(P + "pos")?.Attribute("x"));
        Assert.Equal("2026-11-27T10:14:12.0000000+08:00", (string?)comments[0].Attribute("dt"));
        var relationships = Read(package, "ppt/slides/_rels/slide2.xml.rels").Elements(Pr + "Relationship");
        Assert.Contains(relationships, item => ((string?)item.Attribute("Type"))!.EndsWith("/comments", StringComparison.Ordinal) &&
            (string?)item.Attribute("Target") == "../comments/comment2.xml");
    }

    private static void Apply(WorksSession session, System.Collections.Immutable.ImmutableArray<Slide> slides) =>
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "test", [new SetSlides(slides)]));
    private static SlideObject Shape(string text) => new(Guid.NewGuid(), SlideObjectKind.Text, new(12, 18, 120, 40), text);
    private static Slide Slide(params SlideObject[] shapes) => new(Guid.NewGuid(), "#FFFFFF", [.. shapes]);
    private static XElement Read(ZipArchive package, string part)
    {
        using var stream = package.GetEntry(part)!.Open();
        return XElement.Load(stream);
    }
    private static void Write(ZipArchive package, string part, XElement data)
    {
        package.GetEntry(part)?.Delete();
        using var stream = package.CreateEntry(part).Open();
        data.Save(stream);
    }
}
