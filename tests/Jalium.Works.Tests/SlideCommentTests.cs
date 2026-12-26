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
    private static readonly XNamespace P15 = "http://schemas.microsoft.com/office/powerpoint/2012/main";
    private static readonly DateTimeOffset When = new(2026, 11, 27, 10, 14, 12, TimeSpan.FromHours(8));

    [Fact]
    public async Task TextCommentKeepsItsExactUnicodeSelectionAndNeverRetargetsAnotherOccurrence()
    {
        const string quote = "计划🌐\n预算";
        var box = Shape(quote + " · " + quote + " e\u0301 👩‍💻");
        int start = box.Text.LastIndexOf(quote, StringComparison.Ordinal);
        var page = Slide(box);
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [page]));
        var initial = session.GetSnapshot();
        Assert.Throws<ArgumentOutOfRangeException>(() => PowerPointSdk.AddTextComment(session, page.Id, box.Id, 3, 1, "Lin", "Split"));
        Assert.Throws<ArgumentOutOfRangeException>(() => PowerPointSdk.AddTextComment(session, page.Id, box.Id, 2, 1, "Lin", "Split"));
        Assert.Throws<ArgumentOutOfRangeException>(() => PowerPointSdk.AddTextComment(session, page.Id, box.Id, 0, int.MaxValue, "Lin", "Overflow"));
        Assert.Throws<ArgumentOutOfRangeException>(() => PowerPointSdk.AddTextComment(session, page.Id, box.Id, 1, 0, "Lin", "Empty"));
        int accent = box.Text.IndexOf('e');
        Assert.Throws<ArgumentOutOfRangeException>(() => PowerPointSdk.AddTextComment(session, page.Id, box.Id, accent, 1, "Lin", "Accent"));
        Assert.Throws<ArgumentOutOfRangeException>(() => PowerPointSdk.AddTextComment(session, page.Id, box.Id, accent + 1, 1, "Lin", "Combining"));
        Assert.Throws<ArgumentOutOfRangeException>(() => PowerPointSdk.AddTextComment(session, page.Id, box.Id, box.Text.Length - 2, 2, "Lin", "Joined"));
        Assert.Same(initial, session.GetSnapshot());
        var threadId = PowerPointSdk.AddTextComment(session, page.Id, box.Id, start, quote.Length, "Lin", "这里", When, initial.Revision);
        var stale = Assert.Throws<WorksSdkException>(() => PowerPointSdk.AddTextComment(session, page.Id, box.Id, 0, 2, "Lin", "Old",
            expectedRevision: initial.Revision));
        Assert.Equal("REVISION_CONFLICT", stale.Diagnostic.Code);
        var expected = new SlideCommentTextRange(start, quote);
        Assert.Equal(expected, PowerPointSdk.LocateComment(session, threadId).TextRange);
        Assert.True(session.Undo());
        Assert.Empty(PowerPointSdk.GetCommentThreads(session));
        Assert.True(session.Redo());
        foreach (var (format, name) in new[] { (Engine.DocumentFormat.Pptx, "range.pptx"), (Engine.DocumentFormat.Works, "range.jwork") })
        {
            using var buffer = new MemoryStream();
            await session.SaveCopyAsync(buffer, format);
            buffer.Position = 0;
            await using var loaded = await PowerPointSdk.OpenAsync(buffer, new(name));
            Assert.Equal(expected, PowerPointSdk.LocateComment(loaded, threadId).TextRange);
            Assert.Equal(expected, Assert.Single(PowerPointSdk.GetCommentThreads(loaded)).Anchor.TextRange);
        }
        Apply(session, [page with { Objects = [box with { Text = quote }] }]);
        Assert.Null(PowerPointSdk.LocateComment(session, threadId).TextRange);
        Assert.Equal(expected, Assert.Single(PowerPointSdk.GetCommentThreads(session)).Anchor.TextRange);
        Assert.True(session.Undo());
        Assert.Equal(expected, PowerPointSdk.LocateComment(session, threadId).TextRange);
        Apply(session, [page with { Objects = [] }]);
        var missing = Assert.Throws<WorksSdkException>(() => PowerPointSdk.AddTextComment(session, page.Id, box.Id, 0, 1, "Lin", "Gone"));
        Assert.Equal("REVISION_CONFLICT", missing.Diagnostic.Code);
        var copy = Guid.NewGuid();
        PowerPointSdk.DuplicateSlide(session, page.Id, copy);
        var detached = Assert.Single(PowerPointSdk.GetCommentThreads(session, copy));
        Assert.Equal(expected, detached.Anchor.TextRange);
        Assert.NotEqual(box.Id, detached.Anchor.ObjectId);
        var location = PowerPointSdk.LocateComment(session, detached.Id);
        Assert.Equal(SlideCommentAnchorState.ObjectRemoved, location.State);
        Assert.Null(location.TextRange);
    }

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
    public async Task OriginalPptxReviewEditsPreserveLegacyThreadsOpaqueSiblingsAndAuthorIndices()
    {
        XNamespace vendor = "urn:example:pptx-review";
        const string firstPart = "ppt/comments/comment1.xml";
        const string secondPart = "ppt/comments/comment2.xml";
        const string authorsPart = "ppt/commentAuthors.xml";
        string path = Path.Combine(Path.GetTempPath(), $"works-review-{Guid.NewGuid():N}.pptx");
        var first = Slide(Shape("Quarterly report"));
        var second = Slide();
        var third = Slide();
        try
        {
            await using (var source = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [first, second, third])))
            {
                var thread = PowerPointSdk.AddComment(source, first.Id, null, "Lin", "Native discussion", When);
                PowerPointSdk.ReplyToComment(source, thread, "Mori", "First answer", When.AddMinutes(1));
                PowerPointSdk.AddComment(source, first.Id, null, "Lin", "Delete this thread", When);
                PowerPointSdk.AddComment(source, first.Id, null, "Lin", "Keep the extension", When);
                PowerPointSdk.AddComment(source, second.Id, null, "Lin", "Unrelated slide", When);
                await source.SaveAsync(path);
            }
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
            {
                var comments = Read(zip, firstPart);
                foreach (var ext in comments.Descendants(P + "ext").Where(ext => ext.Elements().Any(child =>
                    child.Name.NamespaceName == "urn:jalium:works:presentation:review:1")).ToArray())
                    ext.Remove();
                var reply = comments.Elements(P + "cm").Single(item => item.Element(P + "text")?.Value == "First answer");
                reply.Remove();
                comments.AddFirst(reply);
                var opaque = comments.Elements(P + "cm").Single(item => item.Element(P + "text")?.Value == "Keep the extension");
                opaque.Element(P + "extLst")!.Add(new XElement(P + "ext", new XAttribute("uri", vendor.NamespaceName),
                    new XElement(vendor + "review", new XAttribute("status", "preserve"))));
                Write(zip, firstPart, comments);
                var authors = Read(zip, authorsPart);
                authors.Elements(P + "cmAuthor").Single(item => (string?)item.Attribute("name") == "Lin").SetAttributeValue("lastIdx", 1);
                Write(zip, authorsPart, authors);
            }
            var original = Parts(path);
            await using var opened = await PowerPointSdk.OpenAsync(path);
            var threads = PowerPointSdk.GetCommentThreads(opened);
            var native = threads.Single(thread => thread.Messages[0].Body == "Native discussion");
            Assert.Equal(native.Messages[0].Id, native.Messages[1].ReplyTo);
            Assert.Equal("First answer", native.Messages[1].Body);
            var unwanted = threads.Single(thread => thread.Messages[0].Body == "Delete this thread");
            var opaqueThread = threads.Single(thread => thread.Messages[0].Body == "Keep the extension");
            PowerPointSdk.DeleteComment(opened, unwanted.Id);
            PowerPointSdk.SetCommentResolved(opened, native.Id, true);
            Guid replyId = PowerPointSdk.ReplyToComment(opened, native.Id, "Lin", "Checked against the source", When.AddMinutes(2),
                native.Messages[1].Id);
            Guid added = PowerPointSdk.AddComment(opened, third.Id, null, "Lin", "Review on the third page", When);
            var preview = opened.PreflightSave(path);
            Assert.Equal(SavePreflightState.PreservesSource, preview.State);
            Assert.Contains(preview.Notices, notice => notice.Code == "PPT-PACKAGE-COMMENTS-UPDATED" && notice.Location == firstPart);
            Assert.True((await opened.SaveAsync(path)).SourceCommitted);

            var saved = Parts(path);
            foreach (string part in new[] { "ppt/presentation.xml", "ppt/slides/slide1.xml", "ppt/slides/slide2.xml", "ppt/slides/slide3.xml", secondPart })
                Assert.Equal(original[part], saved[part]);
            var beforeOpaque = Parse(original[firstPart]).Descendants(vendor + "review").Single().Ancestors(P + "cm").Single();
            var afterOpaque = Parse(saved[firstPart]).Descendants(vendor + "review").Single().Ancestors(P + "cm").Single();
            Assert.True(XNode.DeepEquals(beforeOpaque, afterOpaque));
            var newNativeReply = Parse(saved[firstPart]).Elements(P + "cm")
                .Single(item => item.Element(P + "text")?.Value == "Checked against the source");
            var parent = newNativeReply.Descendants(P15 + "parentCm").Single();
            Assert.Equal("1", (string?)parent.Attribute("authorId"));
            Assert.Equal("1", (string?)parent.Attribute("idx"));
            Assert.Equal("5", (string?)newNativeReply.Attribute("idx"));
            Assert.Equal("6", (string?)Parse(saved[authorsPart]).Elements(P + "cmAuthor")
                .Single(item => (string?)item.Attribute("name") == "Lin").Attribute("lastIdx"));
            string newPart = Assert.Single(saved.Keys.Except(original.Keys), item => item.StartsWith("ppt/comments/", StringComparison.Ordinal));
            await using (var reopened = await PowerPointSdk.OpenAsync(path))
            {
                var roundTrip = PowerPointSdk.GetCommentThreads(reopened);
                Assert.Equal(PowerPointSdk.GetCommentThreads(opened).Select(thread => thread.Id), roundTrip.Select(thread => thread.Id));
                Assert.Contains(roundTrip, thread => thread.Id == opaqueThread.Id && thread.Messages[0].Id == opaqueThread.Messages[0].Id);
                var actual = Assert.Single(roundTrip, thread => thread.Id == native.Id);
                Assert.True(actual.Resolved);
                Assert.Equal(replyId, actual.Messages[2].Id);
                Assert.Equal(native.Messages[1].Id, actual.Messages[2].ReplyTo);
            }

            PowerPointSdk.DeleteComment(opened, added);
            PowerPointSdk.SetCommentResolved(opened, native.Id, false);
            Assert.Equal(SavePreflightState.PreservesSource, opened.PreflightSave(path).State);
            Assert.True((await opened.SaveAsync(path)).SourceCommitted);
            var reopenedParts = Parts(path);
            Assert.DoesNotContain(newPart, reopenedParts.Keys);
            Assert.Equal(saved[authorsPart], reopenedParts[authorsPart]);
        await using (var checkedAgain = await PowerPointSdk.OpenAsync(path))
            Assert.False(PowerPointSdk.GetCommentThreads(checkedAgain).Single(thread => thread.Id == native.Id).Resolved);
            PowerPointSdk.DeleteComment(opened, opaqueThread.Id);
            var blocked = opened.PreflightSave(path);
            Assert.Equal(SavePreflightState.RequiresNewDestination, blocked.State);
            Assert.Contains(blocked.Notices, item => item.Code == "PPT-PACKAGE-COMMENTS" && item.Location == firstPart);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ReviewAndSlideInsertionShareTheSameNativeAuthorList()
    {
        var first = Slide();
        await using var source = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [first]));
        using var original = new MemoryStream();
        await source.SaveCopyAsync(original, Engine.DocumentFormat.Pptx);
        original.Position = 0;
        await using var opened = await PowerPointSdk.OpenAsync(original, new("insert-and-review.pptx"));
        var inserted = Slide();
        PowerPointSdk.InsertSlide(opened, 1, inserted);
        Guid primary = PowerPointSdk.AddComment(opened, first.Id, null, "Lin", "Original slide review", When);
        Guid secondary = PowerPointSdk.AddComment(opened, inserted.Id, null, "Mei", "Inserted slide review", When);
        Guid reply = PowerPointSdk.ReplyToComment(opened, secondary, "Mei", "Native reply", When.AddMinutes(1));

        using var updated = new MemoryStream();
        var saved = await opened.SaveCopyAsync(updated, Engine.DocumentFormat.Pptx);
        Assert.Contains(saved.Preview.Notices, item => item.Code == "PPT-PACKAGE-COMMENTS-UPDATED");
        updated.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(updated, new("saved.pptx"));
        var comments = PowerPointSdk.GetCommentThreads(reopened);
        Assert.Equal(new[] { primary, secondary }, comments.Select(item => item.Id));
        Assert.Equal(reply, comments[1].Messages[1].Id);
        Assert.Equal(comments[1].Messages[0].Id, comments[1].Messages[1].ReplyTo);
        Assert.Equal("Mei", comments[1].Messages[1].Author);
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
        Guid slide = PowerPointSdk.GetDocument(opened).Slides[0].Id;
        PowerPointSdk.AddComment(opened, slide, null, "Lin", "A new classic comment", When);
        Assert.Contains(opened.PreflightSave(Engine.DocumentFormat.Pptx).Notices,
            item => item.Code == "PPT-PACKAGE-COMMENTS" && item.Targets.Any(target => target.ContainerId == slide));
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
    private static XElement Parse(byte[] contents) => XElement.Load(new MemoryStream(contents), LoadOptions.PreserveWhitespace);
    private static Dictionary<string, byte[]> Parts(string path)
    {
        using var package = ZipFile.OpenRead(path);
        return package.Entries.ToDictionary(entry => entry.FullName, entry =>
        {
            using var input = entry.Open();
            using var output = new MemoryStream();
            input.CopyTo(output);
            return output.ToArray();
        }, StringComparer.OrdinalIgnoreCase);
    }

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
