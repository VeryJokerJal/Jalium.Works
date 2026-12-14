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
            using (var document = Pptx.Open(path, false))
            {
                var errors = new OpenXmlValidator(FileFormatVersions.Microsoft365).Validate(document)
                    .Select(item => $"{item.Part?.Uri} {item.Path?.XPath} {item.Description}");
                Assert.Empty(errors);
            }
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
