using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;
using static ModernSlideReviewFixture;

namespace Jalium.Works.Tests;

public sealed class ModernSlideReviewTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CopiesAndInsertedSlidesRetainIndependentNativeReviewParts(bool mixed, bool removeIntermediate)
    {
        XNamespace p14 = "http://schemas.microsoft.com/office/powerpoint/2010/main";
        XNamespace a16 = "http://schemas.microsoft.com/office/drawing/2014/main";
        var drawingId = Guid.NewGuid().ToString("B").ToUpperInvariant();
        var target = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(12, 18, 120, 40), "Amount");
        var first = new Slide(Guid.NewGuid(), "#FFFFFF", [target]);
        string path = Path.Combine(Path.GetTempPath(), $"copy-modern-review-{Guid.NewGuid():N}.pptx");
        try
        {
            await using (var seed = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [first])))
            {
                if (mixed) PowerPointSdk.AddComment(seed, first.Id, null, "Editor", "Classic note");
                await seed.SaveAsync(path);
            }
            byte[] originalComments;
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
            {
                Attach(zip);
                var slide = Read(zip, SlidePart);
                var common = slide.Element(P + "cSld")!;
                var extensions = common.Element(P + "extLst");
                if (extensions is null) common.Add(extensions = new XElement(P + "extLst"));
                extensions.Add(new XElement(P + "ext", new XAttribute("uri", "{BB962C8B-B14F-4D97-AF65-F5344CB8AC3E}"),
                    new XElement(p14 + "creationId", new XAttribute("val", 417))));
                var properties = slide.Descendants(P + "sp").First().Descendants(P + "cNvPr").First();
                var drawingExtensions = properties.Element(A + "extLst");
                if (drawingExtensions is null) properties.Add(drawingExtensions = new XElement(A + "extLst"));
                drawingExtensions.Add(new XElement(A + "ext", new XAttribute("uri", "{FF2B5EF4-FFF2-40B4-BE49-F238E27FC236}"),
                    new XElement(a16 + "creationId", new XAttribute("id", drawingId))));
                Write(zip, SlidePart, slide);
                var comments = Read(zip, CommentsPart);
                comments.Descendants(Pc + "sldMk").Single().SetAttributeValue("cId", 417);
                comments.Descendants(Ac + "spMk").Single().SetAttributeValue("creationId", drawingId);
                comments.Element(Modern + "cm")!.Element(Modern + "txBody")!.Descendants(A + "r").Single()
                    .AddFirst(new XElement(A + "rPr", new XAttribute("b", 1)));
                Write(zip, CommentsPart, comments);
                originalComments = ReadBytes(zip, CommentsPart);
            }
            ValidatePresentation(path);

            await using var session = await PowerPointSdk.OpenAsync(path);
            var original = PowerPointSdk.GetCommentThreads(session).Single(thread => thread.Messages[0].Body == FirstBody);
            Guid duplicate = Guid.NewGuid();
            PowerPointSdk.DuplicateSlide(session, first.Id, duplicate);
            if (removeIntermediate)
            {
                Guid intermediate = duplicate;
                duplicate = Guid.NewGuid();
                PowerPointSdk.DuplicateSlide(session, intermediate, duplicate);
                foreach (var thread in PowerPointSdk.GetCommentThreads(session, intermediate))
                    PowerPointSdk.DeleteComment(session, thread.Id);
                var slides = PowerPointSdk.GetDocument(session).Slides;
                session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "test",
                    [new SetSlides(slides.RemoveAt(1))]));
            }
            var copied = PowerPointSdk.GetCommentThreads(session, duplicate).Single(item => item.Messages[0].Body == FirstBody);
            var copiedShape = PowerPointSdk.GetDocument(session).Slides[1].Objects.Single().Id;
            Assert.NotEqual(target.Id, copiedShape);
            Assert.Equal(copiedShape, copied.Anchor.ObjectId);
            Assert.NotEqual(original.Id, copied.Id);
            PowerPointSdk.SetCommentResolved(session, copied.Id, false);
            var reply = PowerPointSdk.ReplyToComment(session, copied.Id, "Lin", "Only on the copy", replyTo: copied.Messages[1].Id);
            var newTarget = target with { Id = Guid.NewGuid(), Text = "New analysis" };
            var inserted = new Slide(Guid.NewGuid(), "#FFFFFF", [newTarget]);
            PowerPointSdk.InsertSlide(session, 2, inserted);
            var added = PowerPointSdk.AddComment(session, inserted.Id, newTarget.Id, "Lin", "Check the new amount");
            var pageNote = PowerPointSdk.AddComment(session, inserted.Id, null, "Lin", "Review the new slide");
            Assert.Equal(SavePreflightState.PreservesSource, session.PreflightSave(path).State);
            var save = await session.SaveAsync(path);
            Assert.True(save.SourceCommitted);
            Assert.Contains(save.Preview.Notices, item => item.Code == "PPT-PACKAGE-NATIVE-SLIDE-COPY" &&
                item.Targets.Any(where => where.ContainerId == duplicate));
            string copiedPart;
            using (var zip = ZipFile.OpenRead(path))
            {
                Assert.Equal(originalComments, ReadBytes(zip, CommentsPart));
                var (slidePart, number) = NativeSlide(zip, 1);
                var slide = Read(zip, slidePart);
                copiedPart = ModernPart(zip, slidePart);
                Assert.NotEqual(CommentsPart, copiedPart);
                var comments = Read(zip, copiedPart);
                var native = Assert.Single(comments.Elements(Modern + "cm"));
                var firstReply = native.Descendants(Modern + "reply").First();
                Assert.NotEqual(NativeThreadId, (string?)native.Attribute("id"));
                Assert.NotEqual(NativeReplyId, (string?)firstReply.Attribute("id"));
                Assert.Equal(NativeAuthorId, (string?)native.Attribute("authorId"));
                Assert.Equal(NativeAuthorId, (string?)firstReply.Attribute("authorId"));
                Assert.Equal("active", (string?)native.Attribute("status"));
                Assert.Equal("1", (string?)native.Descendants(A + "rPr").Single().Attribute("b"));
                Assert.Equal("12700", (string?)native.Element(Modern + "pos")!.Attribute("x"));
                var pageMarker = native.Descendants(Pc + "sldMk").Single();
                Assert.Equal(number, (uint)pageMarker.Attribute("sldId")!);
                Assert.NotEqual(417u, (uint)pageMarker.Attribute("cId")!);
                Assert.Equal((uint)slide.Descendants(p14 + "creationId").Single().Attribute("val")!, (uint)pageMarker.Attribute("cId")!);
                var shapeMarker = native.Descendants(Ac + "spMk").Single();
                Assert.NotEqual(drawingId, (string?)shapeMarker.Attribute("creationId"));
                Assert.Equal((string?)slide.Descendants(a16 + "creationId").Single().Attribute("id"), (string?)shapeMarker.Attribute("creationId"));
                var (addedPart, addedNumber) = NativeSlide(zip, 2);
                var freshComments = Read(zip, ModernPart(zip, addedPart));
                Assert.Equal(2, freshComments.Elements(Modern + "cm").Count());
                Assert.Single(freshComments.Descendants(Pc + "sldMkLst"));
                Assert.Single(freshComments.Descendants(Ac + "deMkLst"));
                Assert.All(freshComments.Descendants(Pc + "sldMk"), item => Assert.Equal(addedNumber, (uint)item.Attribute("sldId")!));
                Assert.Equal(2, Read(zip, AuthorsPart).Elements(Modern + "author").Count());
                Assert.Equal(mixed, zip.GetEntry("ppt/commentAuthors.xml") is not null);
            }
            ValidatePresentation(path);
            await using (var opened = await PowerPointSdk.OpenAsync(path))
            {
                var threads = PowerPointSdk.GetCommentThreads(opened);
                Assert.Equal(PowerPointSdk.GetCommentThreads(session).Select(item => item.Id), threads.Select(item => item.Id));
                Assert.True(threads.Single(item => item.Id == original.Id).Resolved);
                Assert.Equal(mixed ? 2 : 0, threads.Count(item => item.Messages[0].Body == "Classic note"));
                var actual = threads.Single(item => item.Id == copied.Id);
                Assert.False(actual.Resolved);
                Assert.Equal(copiedShape, actual.Anchor.ObjectId);
                Assert.Equal(copied.Anchor.OriginalPosition, actual.Anchor.OriginalPosition);
                Assert.Equal(copied.Messages[1].Id, actual.Messages[2].ReplyTo);
                Assert.Equal(reply, actual.Messages[2].Id);
                Assert.Equal(newTarget.Id, threads.Single(item => item.Id == added).Anchor.ObjectId);
                Assert.Null(threads.Single(item => item.Id == pageNote).Anchor.ObjectId);
            }
            PowerPointSdk.DeleteComment(session, copied.Id);
            PowerPointSdk.SetCommentResolved(session, added, true);
            Assert.True((await session.SaveAsync(path)).SourceCommitted);
            using (var zip = ZipFile.OpenRead(path))
            {
                Assert.Null(zip.GetEntry(copiedPart));
                Assert.Empty(Read(zip, NativeSlide(zip, 1).Part).Descendants(Modern + "commentRel"));
                Assert.Equal(originalComments, ReadBytes(zip, CommentsPart));
            }
            ValidatePresentation(path);
            await using var final = await PowerPointSdk.OpenAsync(path);
            Assert.True(PowerPointSdk.GetCommentThreads(final).Single(item => item.Id == added).Resolved);
            Assert.DoesNotContain(PowerPointSdk.GetCommentThreads(final), item => item.Id == copied.Id);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovingOneSideOfACopyLeavesExactlyOneIndependentReview(bool removeSource)
    {
        using var bytes = await ModernFixtureAsync();
        await using var session = await PowerPointSdk.OpenAsync(bytes, new("independent-copy.pptx"));
        var original = Assert.Single(PowerPointSdk.GetCommentThreads(session));
        var copy = Guid.NewGuid();
        PowerPointSdk.ReplyToComment(session, original.Id, "Nori", "Added before duplicating", replyTo: original.Messages[1].Id);
        PowerPointSdk.DuplicateSlide(session, original.Anchor.SlideId, copy);
        var clone = Assert.Single(PowerPointSdk.GetCommentThreads(session, copy));
        PowerPointSdk.DeleteComment(session, removeSource ? original.Id : clone.Id);
        var survivor = Assert.Single(PowerPointSdk.GetCommentThreads(session));
        using var saved = new MemoryStream();
        await session.SaveCopyAsync(saved, Engine.DocumentFormat.Pptx);
        using (var zip = new ZipArchive(saved, ZipArchiveMode.Read, leaveOpen: true))
        {
            var pruned = NativeSlide(zip, removeSource ? 0 : 1).Part;
            Assert.Empty(Read(zip, pruned).Descendants(Modern + "commentRel"));
            var relations = Read(zip, "ppt/slides/_rels/" + Path.GetFileName(pruned) + ".rels");
            Assert.DoesNotContain(relations.Elements(), item => ((string?)item.Attribute("Type"))?.EndsWith("/comments", StringComparison.Ordinal) == true);
            Assert.Single(zip.Entries, item => item.FullName.StartsWith("ppt/comments/", StringComparison.Ordinal));
            Assert.Equal(removeSource, zip.GetEntry(CommentsPart) is null);
            var native = Read(zip, ModernPart(zip, NativeSlide(zip, removeSource ? 1 : 0).Part)).Element(Modern + "cm")!;
            Assert.Equal(NativeAuthorId, (string?)native.Attribute("authorId"));
            Assert.Equal(2, native.Descendants(Modern + "reply").Count());
        }
        saved.Position = 0;
        await using var opened = await PowerPointSdk.OpenAsync(saved, new("single-review.pptx"));
        var actual = Assert.Single(PowerPointSdk.GetCommentThreads(opened));
        Assert.Equal(survivor.Id, actual.Id);
        Assert.Equal(survivor.Anchor, actual.Anchor);
        Assert.Equal(survivor.Messages.ToArray(), actual.Messages.ToArray());
        Assert.Equal(actual.Messages[1].Id, actual.Messages[2].ReplyTo);
    }

    [Theory]
    [InlineData("anchor")]
    [InlineData("reply")]
    [InlineData("identity")]
    public async Task AmbiguousNativeReviewCannotBeSilentlyRemovedOrRegenerated(string defect)
    {
        using var bytes = await ModernFixtureAsync();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Update, leaveOpen: true))
        {
            if (defect == "identity")
            {
                const string path = "jalium/identities.xml";
                var identities = Read(zip, path);
                var slide = identities.Elements().Single(node => (string?)node.Attribute("key") == "slide:0");
                var slideId = Guid.Parse((string)slide.Attribute("id")!);
                var duplicate = Guid.NewGuid();
                foreach (var native in new[] { NativeThreadId, NativeReplyId })
                    identities.Add(new XElement(slide.Name, new XAttribute("key", $"ppt-review-modern:{slideId:N}:{Guid.Parse(native):N}:message"),
                        new XAttribute("id", duplicate)));
                Write(zip, path, identities);
            }
            else
            {
                var comments = Read(zip, CommentsPart);
                if (defect == "anchor") comments.Descendants(Ac + "spMk").Single()
                    .SetAttributeValue(XNamespace.Get("urn:test:review") + "opaque", "keep");
                else comments.Descendants(Modern + "replyLst").Single().Add(new XComment("keep"));
                Write(zip, CommentsPart, comments);
            }
        }
        bytes.Position = 0;
        await using var session = await PowerPointSdk.OpenAsync(bytes, new("ambiguous-review.pptx"));
        var thread = Assert.Single(PowerPointSdk.GetCommentThreads(session));
        Assert.Equal(defect == "identity" ? 1 : 2, thread.Messages.Length);
        PowerPointSdk.DeleteComment(session, thread.Id);
        Assert.Contains(session.PreflightSave(Engine.DocumentFormat.Pptx).Notices,
            item => item.Code == "PPT-PACKAGE-COMMENTS" && item.Location == CommentsPart);
        PowerPointSdk.DuplicateSlide(session, thread.Anchor.SlideId, Guid.NewGuid());
        var blocked = session.PreflightSave(Engine.DocumentFormat.Pptx);
        Assert.Contains(blocked.Notices, item => item.Code == "PPT-PACKAGE-COMMENTS" && item.Location == CommentsPart &&
            item.Targets.Single().ContainerId == thread.Anchor.SlideId);
    }

    [Fact]
    public async Task NativeTextSelectionCanBeAuthoredCopiedAndReopenedWithoutLosingContext()
    {
        using var bytes = await ModernFixtureAsync();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Update, leaveOpen: true))
        {
            var comments = Read(zip, CommentsPart);
            var anchor = comments.Descendants(Ac + "deMkLst").Single();
            anchor.ReplaceWith(new XElement(Ac + "txMkLst", anchor.Elements(),
                new XElement(Ac + "txMk", new XAttribute("cp", 1), new XAttribute("len", 3),
                    new XElement(Ac + "context", new XAttribute("len", 6), new XAttribute("hash", 391)))));
            Write(zip, CommentsPart, comments);
        }
        bytes.Position = 0;
        await using var session = await PowerPointSdk.OpenAsync(bytes, new("selected-text.pptx"));
        var original = Assert.Single(PowerPointSdk.GetCommentThreads(session));
        var expected = new SlideCommentTextRange(1, "mou");
        Assert.Equal(expected, original.Anchor.TextRange);
        var copy = Guid.NewGuid();
        PowerPointSdk.DuplicateSlide(session, original.Anchor.SlideId, copy);
        var copied = Assert.Single(PowerPointSdk.GetCommentThreads(session, copy));
        Assert.NotEqual(original.Anchor.ObjectId, copied.Anchor.ObjectId);
        Assert.Equal(expected, PowerPointSdk.LocateComment(session, copied.Id).TextRange);
        var thread = PowerPointSdk.AddTextComment(session, copy, copied.Anchor.ObjectId!.Value, 4, 2, "Editor", "Second range");
        PowerPointSdk.ReplyToComment(session, copied.Id, "Lin", "A reply");
        var pages = PowerPointSdk.GetDocument(session).Slides;
        var edited = pages[1].Objects[0] with { Text = "Amounts", RichText = null };
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "test",
            [new SetSlides([pages[0], pages[1] with { Objects = [edited] }])]));
        Assert.Contains(session.PreflightSave(Engine.DocumentFormat.Pptx).Notices, issue =>
            issue.Code == "PPT-PACKAGE-COMMENTS" && issue.Location == CommentsPart && issue.Targets.Single().ContainerId == copy);
        Assert.True(session.Undo());
        Assert.Equal(SavePreflightState.PreservesSource, session.PreflightSave(Engine.DocumentFormat.Pptx).State);
        using var saved = new MemoryStream();
        await session.SaveCopyAsync(saved, Engine.DocumentFormat.Pptx);
        saved.Position = 0;
        using (var document = Pptx.Open(saved, false))
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Microsoft365).Validate(document)
                .Select(error => $"{error.Part?.Uri} {error.Path?.XPath} {error.Description}"));
        using (var zip = new ZipArchive(saved, ZipArchiveMode.Read, leaveOpen: true))
        {
            var (part, number) = NativeSlide(zip, 1);
            var native = Read(zip, ModernPart(zip, part));
            Assert.Empty(native.Descendants(Ac + "deMkLst"));
            var lists = native.Descendants(Ac + "txMkLst").ToArray();
            Assert.Equal(2, lists.Length);
            Assert.All(lists, list => Assert.Equal(number, (uint)list.Element(Pc + "sldMk")!.Attribute("sldId")!));
            Assert.Equal("391", (string?)native.Descendants(Ac + "context").Single().Attribute("hash"));
            Assert.True(XNode.DeepEquals(Read(zip, CommentsPart).Descendants(Ac + "txMk").Single(),
                native.Descendants(Ac + "txMk").Single(node => node.HasElements)));
        }
        saved.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(saved, new("range-copy.pptx"));
        Assert.Equal(expected, PowerPointSdk.LocateComment(reopened, original.Id).TextRange);
        Assert.Equal(expected, PowerPointSdk.LocateComment(reopened, copied.Id).TextRange);
        Assert.Equal(new SlideCommentTextRange(4, "nt"), PowerPointSdk.LocateComment(reopened, thread).TextRange);
        Assert.Equal(3, PowerPointSdk.GetCommentThreads(reopened, copy).Single(item => item.Id == copied.Id).Messages.Length);
    }

    [Theory]
    [InlineData("negative")]
    [InlineData("overrun")]
    [InlineData("context")]
    [InlineData("extension")]
    [InlineData("duplicate")]
    public async Task UncertainNativeRangeDoesNotBecomeAnObjectCommentOnTheCopy(string defect)
    {
        using var stream = await ModernFixtureAsync();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
        {
            var comments = Read(zip, CommentsPart);
            var anchor = comments.Descendants(Ac + "deMkLst").Single();
            var marker = new XElement(Ac + "txMk", new XAttribute("cp", defect == "negative" ? -1 : 1),
                new XAttribute("len", defect == "overrun" ? int.MaxValue : 2));
            if (defect == "context") marker.Add(new XElement(Ac + "context", new XAttribute("len", 20), new XAttribute("hash", 391)));
            if (defect == "extension") marker.Add(new XElement(XNamespace.Get("urn:test:extra") + "evidence"));
            anchor.ReplaceWith(new XElement(Ac + "txMkLst", anchor.Elements(), marker, defect == "duplicate" ? new XElement(marker) : null));
            Write(zip, CommentsPart, comments);
        }
        stream.Position = 0;
        await using var session = await PowerPointSdk.OpenAsync(stream, new("range.pptx"));
        var source = Assert.Single(PowerPointSdk.GetCommentThreads(session));
        Assert.Null(source.Anchor.TextRange);
        PowerPointSdk.DuplicateSlide(session, source.Anchor.SlideId, Guid.NewGuid());
        Assert.Contains(session.PreflightSave(Engine.DocumentFormat.Pptx).Notices,
            issue => issue.Code == "PPT-PACKAGE-COMMENTS" && issue.Location == CommentsPart);
    }

    private static async Task<MemoryStream> ModernFixtureAsync()
    {
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(12, 18, 120, 40), "Amount");
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [shape]);
        var bytes = new MemoryStream();
        await using var seed = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]));
        await seed.SaveCopyAsync(bytes, Engine.DocumentFormat.Pptx);
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Update, leaveOpen: true)) Attach(zip);
        bytes.Position = 0;
        return bytes;
    }

    private static void ValidatePresentation(string path)
    {
        using var document = Pptx.Open(path, false);
        var errors = new OpenXmlValidator(FileFormatVersions.Microsoft365).Validate(document)
            .Select(item => $"{item.Part?.Uri} {item.Path?.XPath} {item.Description}").ToArray();
        if (errors.Length > 0) Assert.Fail(string.Join(Environment.NewLine, errors));
    }

    private static (string Part, uint Id) NativeSlide(ZipArchive zip, int index)
    {
        const string main = "ppt/presentation.xml";
        var slide = Read(zip, main).Element(P + "sldIdLst")!.Elements(P + "sldId").ElementAt(index);
        return (RelatedPart(zip, main, slide), (uint)slide.Attribute("id")!);
    }

    private static string ModernPart(ZipArchive zip, string slidePart) =>
        RelatedPart(zip, slidePart, Read(zip, slidePart).Descendants(Modern + "commentRel").Single());

    private static string RelatedPart(ZipArchive zip, string part, XElement element)
    {
        XNamespace r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        string id = (string)element.Attribute(r + "id")!;
        int offset = part.LastIndexOf('/') + 1;
        var relations = Read(zip, part[..offset] + "_rels/" + part[offset..] + ".rels");
        var edge = relations.Elements().Single(item => (string?)item.Attribute("Id") == id);
        return new Uri(new Uri("https://package.invalid/" + part), (string)edge.Attribute("Target")!).AbsolutePath.TrimStart('/');
    }

    [Fact]
    public async Task ModernAndClassicThreadsCanBeEditedTogetherWithoutRewritingOtherReviewData()
    {
        XNamespace reactions = "http://schemas.microsoft.com/office/powerpoint/2022/03/main";
        var when = new DateTimeOffset(2026, 11, 27, 14, 0, 0, TimeSpan.Zero);
        var target = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(12, 18, 120, 40), "Review target");
        var first = new Slide(Guid.NewGuid(), "#FFFFFF", [target]);
        var second = new Slide(Guid.NewGuid(), "#FFFFFF", []);
        string path = Path.Combine(Path.GetTempPath(), $"modern-review-{Guid.NewGuid():N}.pptx");
        try
        {
            await using (var source = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [first, second])))
            {
                PowerPointSdk.AddComment(source, first.Id, null, "Classic author", "A classic review", when);
                await source.SaveAsync(path);
            }
            string protectedId = Guid.NewGuid().ToString("B").ToUpperInvariant();
            string disposableId = Guid.NewGuid().ToString("B").ToUpperInvariant();
            XElement protectedThread;
            XElement originalReply;
            byte[] untouchedSlide;
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
            {
                Attach(zip);
                var list = Read(zip, CommentsPart);
                var imported = list.Element(Modern + "cm")!;
                originalReply = new(imported.Descendants(Modern + "reply").Single());
                protectedThread = new XElement(Modern + "cm", new XAttribute("id", protectedId),
                    new XAttribute("authorId", NativeAuthorId), new XAttribute("created", "2026-11-27T13:01:00Z"),
                    Text("Keep the review extension"));
                protectedThread.Add(new XElement(Modern + "extLst", new XElement(P + "ext",
                    new XElement(reactions + "reactions", new XElement(reactions + "rxn", new XAttribute("type", "like"),
                        new XElement(reactions + "instance", new XAttribute("authorId", NativeAuthorId),
                            new XAttribute("time", "2026-11-27T13:02:00Z")))))));
                list.Add(protectedThread, new XElement(Modern + "cm", new XAttribute("id", disposableId),
                    new XAttribute("authorId", NativeAuthorId), new XAttribute("created", "2026-11-27T13:02:00Z"), Text("Delete this review")));
                Write(zip, CommentsPart, list);
                protectedThread = Read(zip, CommentsPart).Elements(Modern + "cm").Single(item => (string?)item.Attribute("id") == protectedId);
                untouchedSlide = ReadBytes(zip, SlidePart);
            }

            await using var opened = await PowerPointSdk.OpenAsync(path);
            var threads = PowerPointSdk.GetCommentThreads(opened);
            var importedThread = threads.Single(item => item.Messages[0].Body == FirstBody);
            var classic = threads.Single(item => item.Messages[0].Body == "A classic review");
            Assert.Equal(target.Id, importedThread.Anchor.ObjectId);
            Assert.Equal(new SlideCommentPosition(13, 20), importedThread.Anchor.OriginalPosition);
            Assert.True(importedThread.Resolved);
            Assert.Equal(importedThread.Messages[0].Id, importedThread.Messages[1].ReplyTo);
            PowerPointSdk.SetCommentResolved(opened, importedThread.Id, false);
            PowerPointSdk.SetCommentResolved(opened, classic.Id, true);
            PowerPointSdk.DeleteComment(opened, threads.Single(item => item.Messages[0].Body == "Delete this review").Id);
            Guid nested = PowerPointSdk.ReplyToComment(opened, importedThread.Id, "Lin", "Follow the cited record.\n确认。", when,
                importedThread.Messages[1].Id);
            Guid objectThread = PowerPointSdk.AddComment(opened, first.Id, target.Id, "Lin", "Check the visible label", when);
            Guid newPageThread = PowerPointSdk.AddComment(opened, second.Id, null, "Lin", "Review the second slide", when);
            Assert.Equal(SavePreflightState.PreservesSource, opened.PreflightSave(path).State);
            Assert.True((await opened.SaveAsync(path)).SourceCommitted);

            string secondPart;
            using (var zip = ZipFile.OpenRead(path))
            {
                Assert.Equal(untouchedSlide, ReadBytes(zip, SlidePart));
                var list = Read(zip, CommentsPart);
                var root = list.Elements(Modern + "cm").Single(node => (string?)node.Attribute("id") == NativeThreadId);
                Assert.Equal("active", (string?)root.Attribute("status"));
                var replies = root.Element(Modern + "replyLst")!.Elements(Modern + "reply").ToArray();
                Assert.Equal(2, replies.Length);
                Assert.True(XNode.DeepEquals(originalReply, replies[0]));
                Assert.Equal(new[] { "Follow the cited record.", "确认。" }, replies[1].Descendants(A + "t").Select(item => item.Value));
                Assert.DoesNotContain(list.Elements(), item => (string?)item.Attribute("id") == disposableId);
                Assert.True(XNode.DeepEquals(protectedThread, list.Elements().Single(item => (string?)item.Attribute("id") == protectedId)));
                var roster = Read(zip, AuthorsPart).Elements(Modern + "author").ToArray();
                Assert.Equal(2, roster.Length);
                Assert.Equal(NativeAuthorId, (string?)roster[0].Attribute("id"));
                Assert.Equal("lin@example.invalid", (string?)roster[0].Attribute("userId"));
                Assert.Equal((string?)roster[1].Attribute("id"), (string?)replies[1].Attribute("authorId"));
                secondPart = Assert.Single(zip.Entries.Select(item => item.FullName), name =>
                    name.StartsWith("ppt/comments/modern-comment-works", StringComparison.Ordinal));
            }
            ValidatePresentation(path);
            await using (var reopened = await PowerPointSdk.OpenAsync(path))
            {
                var actual = PowerPointSdk.GetCommentThreads(reopened);
                Assert.Equal(PowerPointSdk.GetCommentThreads(opened).Select(item => item.Id), actual.Select(item => item.Id));
                Assert.True(actual.Single(item => item.Id == classic.Id).Resolved);
                Assert.Equal(target.Id, actual.Single(item => item.Id == objectThread).Anchor.ObjectId);
                var review = actual.Single(item => item.Id == importedThread.Id);
                Assert.False(review.Resolved);
                Assert.Equal(nested, review.Messages[2].Id);
                Assert.Equal(importedThread.Messages[1].Id, review.Messages[2].ReplyTo);
            }

            PowerPointSdk.DeleteComment(opened, newPageThread);
            PowerPointSdk.SetCommentResolved(opened, importedThread.Id, true);
            var changed = PowerPointSdk.GetDocument(opened).Slides;
            var appended = target with { Id = Guid.NewGuid(), Text = "Appended label", Bounds = new(12, 72, 120, 40) };
            opened.ApplyCommands(new(opened.DocumentId, opened.GetSnapshot().Revision, Guid.NewGuid(), "test",
                [new SetSlides(changed.SetItem(0, changed[0] with { Objects = changed[0].Objects.Add(appended) }))]));
            Guid appendedThread = PowerPointSdk.AddComment(opened, first.Id, appended.Id, "Lin", "Review the appended shape", when);
            Assert.True((await opened.SaveAsync(path)).SourceCommitted);
            using (var zip = ZipFile.OpenRead(path))
            {
                Assert.Null(zip.GetEntry(secondPart));
                Assert.Empty(Read(zip, "ppt/slides/slide2.xml").Descendants(Modern + "commentRel"));
                Assert.DoesNotContain(Read(zip, "[Content_Types].xml").Elements(), item => (string?)item.Attribute("PartName") == "/" + secondPart);
                Assert.Equal("resolved", (string?)Read(zip, CommentsPart).Elements(Modern + "cm")
                    .Single(node => (string?)node.Attribute("id") == NativeThreadId).Attribute("status"));
            }
            await using (var reopened = await PowerPointSdk.OpenAsync(path))
                Assert.Equal(appended.Id, PowerPointSdk.GetCommentThreads(reopened).Single(item => item.Id == appendedThread).Anchor.ObjectId);

            PowerPointSdk.DeleteComment(opened, threads.Single(item => item.Messages[0].Body == "Keep the review extension").Id);
            var blocked = opened.PreflightSave(path);
            Assert.Equal(SavePreflightState.RequiresNewDestination, blocked.State);
            Assert.Contains(blocked.Notices, item => item.Code == "PPT-PACKAGE-COMMENTS" && item.Location == CommentsPart);
        }
        finally { File.Delete(path); }

    }

    [Fact]
    public async Task TextRangeAnchorsProtectTheTargetAndPreserveUnrelatedTextEditsAndReplies()
    {
        var box = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(12, 18, 120, 40), "Check this text");
        var sibling = box with { Id = Guid.NewGuid(), Text = "Original sibling", Bounds = new(12, 60, 120, 40) };
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [box, sibling]);
        using var stream = new MemoryStream();
        await using (var seed = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide])))
            await seed.SaveCopyAsync(stream, Engine.DocumentFormat.Pptx);
        XElement textAnchor;
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
        {
            Attach(zip);
            var comments = Read(zip, CommentsPart);
            var anchor = comments.Descendants(Ac + "deMkLst").Single();
            textAnchor = new XElement(Ac + "txMkLst", anchor.Elements(), new XElement(Ac + "txMk", new XAttribute("cp", 0), new XAttribute("len", 5)));
            anchor.ReplaceWith(new XElement(textAnchor));
            Write(zip, CommentsPart, comments);
            textAnchor = Read(zip, CommentsPart).Descendants(Ac + "txMkLst").Single();
        }
        stream.Position = 0;
        await using var opened = await PowerPointSdk.OpenAsync(stream, new("text-review.pptx"));
        var imported = PowerPointSdk.GetDocument(opened).Slides[0];
        var thread = Assert.Single(PowerPointSdk.GetCommentThreads(opened));
        Assert.Equal(box.Id, thread.Anchor.ObjectId);
        ChangeText(opened, imported, 1, "Updated sibling");
        PowerPointSdk.ReplyToComment(opened, thread.Id, "Editor", "The range is still here.");
        using var saved = new MemoryStream();
        Assert.Equal(SavePreflightState.PreservesSource, opened.PreflightSave(Engine.DocumentFormat.Pptx).State);
        await opened.SaveCopyAsync(saved, Engine.DocumentFormat.Pptx);
        using (var zip = new ZipArchive(saved, ZipArchiveMode.Read, leaveOpen: true))
            Assert.True(XNode.DeepEquals(textAnchor, Read(zip, CommentsPart).Descendants(Ac + "txMkLst").Single()));
        ChangeText(opened, PowerPointSdk.GetDocument(opened).Slides[0], 0, "Text range changed");
        Assert.Contains(opened.PreflightSave(Engine.DocumentFormat.Pptx).Notices,
            item => item.Code == "PPT-PACKAGE-COMMENTS" && item.Location == CommentsPart && item.Targets.Single().ContainerId == slide.Id);
    }

    private static void ChangeText(WorksSession session, Slide slide, int index, string text)
    {
        var shape = slide.Objects[index] with { Text = text, RichText = null };
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "test",
            [new SetSlides([slide with { Objects = slide.Objects.SetItem(index, shape) }])]));
    }

    private static byte[] ReadBytes(ZipArchive package, string path)
    {
        using var source = package.GetEntry(path)!.Open();
        using var buffer = new MemoryStream();
        source.CopyTo(buffer);
        return buffer.ToArray();
    }
}
