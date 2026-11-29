using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class PresentationSectionTests
{
    [Fact]
    public async Task SectionEditsReorderIntactBlocksAndKeepSlidesWhenRemovingABreak()
    {
        var original = Deck();
        var slides = original.Slides;
        Guid content = Guid.NewGuid(), summary = Guid.NewGuid(), appendix = Guid.NewGuid();
        await using var session = PowerPointSdk.FromDocument(original);
        PowerPointSdk.AddSection(session, content, "内容", slides[2].Id);
        PowerPointSdk.AddSection(session, summary, "总结", slides[4].Id);
        PowerPointSdk.AddSection(session, appendix, "附录");
        Assert.Equal(new[] { "默认节", "内容", "总结", "附录" }, Current(session).Sections.Select(section => section.Name));
        Assert.Equal(new[] { 2, 2, 1, 0 }, Current(session).Sections.Select(section => section.SlideIds.Length));

        Assert.True(PowerPointSdk.RenameSection(session, content, "业务进展").Changed);
        Assert.False(PowerPointSdk.RenameSection(session, content, "业务进展").Changed);
        Assert.True(PowerPointSdk.MoveSection(session, summary, 0).Changed);
        Assert.Equal(new[] { "Page 5", "Page 1", "Page 2", "Page 3", "Page 4" }, Current(session).Slides.Select(slide => slide.Label));
        PowerPointSdk.MoveSlide(session, slides[1].Id, 4);
        Assert.Equal(new[] { slides[2].Id, slides[3].Id, slides[1].Id }, Current(session).Sections.Single(section => section.Id == content).SlideIds);
        PowerPointSdk.MoveSlideToSection(session, slides[0].Id, appendix);
        var before = Current(session);
        Assert.Equal(new[] { "Page 5", "Page 3", "Page 4", "Page 2", "Page 1" }, before.Slides.Select(slide => slide.Label));

        Assert.True(PowerPointSdk.RemoveSection(session, summary).Changed);
        Assert.Equal(before.Slides, Current(session).Slides);
        Assert.Equal(slides[4].Id, Assert.Single(Current(session).Sections[0].SlideIds));
        Assert.True(session.Undo());
        Assert.Same(before, Current(session));
        Assert.True(session.Redo());
        Assert.DoesNotContain(Current(session).Sections, section => section.Id == summary);
    }

    [Fact]
    public async Task CreatingBreakAtFirstSlideOfAnExistingSectionLeavesAnEmptySection()
    {
        var original = Deck();
        var inserted = new PresentationSection(Guid.NewGuid(), "开始", []);
        await using var session = PowerPointSdk.FromDocument(original);
        PowerPointSdk.AddSection(session, inserted.Id, "开始", original.Slides[0].Id);
        Guid split = Guid.NewGuid();
        PowerPointSdk.AddSection(session, split, "新标题", original.Slides[0].Id);
        Assert.Equal(2, Current(session).Sections.Length);
        Assert.Equal(inserted.Id, Current(session).Sections[0].Id);
        Assert.Empty(Current(session).Sections[0].SlideIds);
        Assert.Equal(original.Slides.Select(slide => slide.Id), Current(session).Sections[1].SlideIds);

        PowerPointSdk.RemoveSection(session, inserted.Id);
        PowerPointSdk.RemoveSection(session, split);
        Assert.Empty(Current(session).Sections);
        Assert.Equal(original.Slides, Current(session).Slides);
    }

    [Fact]
    public async Task DuplicationKeepsHiddenStatusAndRekeysObjectsAnimationsAndReviewThreads()
    {
        var original = Deck();
        var slide = original.Slides[1];
        var item = slide.Objects[0];
        var animation = new SlideAnimation(Guid.NewGuid(), item.Id, SlideAnimationKind.Appear, SlideAnimationTrigger.OnClick, DurationMilliseconds: 1);
        slide = slide with
        {
            Hidden = true, Notes = "Notes for the presenter", Animations = [animation], ReadingOrder = [item.Id]
        };
        var message = new SlideCommentMessage(Guid.NewGuid(), "Owner", "Proofread this heading");
        var reply = new SlideCommentMessage(Guid.NewGuid(), "Reviewer", "Checked", ReplyTo: message.Id);
        var thread = new SlideCommentThread(Guid.NewGuid(), new(slide.Id, item.Id, new(45, 70), item.Text), [message, reply], true);
        Guid sectionId = Guid.NewGuid();
        original = original with
        {
            Slides = original.Slides.SetItem(1, slide),
            CommentThreads = [thread],
            Sections = [new(sectionId, "正文", [.. original.Slides.Select(value => value.Id)])]
        };
        await using var session = PowerPointSdk.FromDocument(original);
        Guid copyId = Guid.NewGuid();
        var command = new ApplyRequest(original.Id, 0, Guid.NewGuid(), "presentation.copy",
            [new DuplicatePresentationSlide(slide.Id, copyId)]);
        var applied = session.ApplyCommands(command);
        Assert.Equal(applied, session.ApplyCommands(command));

        var deck = Current(session);
        var copy = deck.Slides[2];
        Assert.Equal(copyId, copy.Id);
        Assert.True(copy.Hidden);
        Assert.Equal(slide.Notes, copy.Notes);
        Assert.Equal(slide.Objects[0].Text, copy.Objects[0].Text);
        Assert.NotEqual(item.Id, copy.Objects[0].Id);
        Assert.Equal(copy.Objects[0].Id, Assert.Single(copy.ReadingOrder));
        Assert.Equal(copy.Objects[0].Id, Assert.Single(copy.Animations).ObjectId);
        Assert.NotEqual(animation.Id, copy.Animations[0].Id);
        Assert.Equal(copy.Id, deck.Sections[0].SlideIds[2]);
        var copiedThread = deck.CommentThreads.Single(comment => comment.Anchor.SlideId == copyId);
        Assert.Equal(copy.Objects[0].Id, copiedThread.Anchor.ObjectId);
        Assert.NotEqual(thread.Id, copiedThread.Id);
        Assert.NotEqual(message.Id, copiedThread.Messages[0].Id);
        Assert.NotEqual(reply.Id, copiedThread.Messages[1].Id);
        Assert.Equal(copiedThread.Messages[0].Id, copiedThread.Messages[1].ReplyTo);
        Assert.True(copiedThread.Resolved);
        Assert.True(session.Undo());
        Assert.Same(original, Current(session));
    }

    [Fact]
    public async Task PptxAndJworkRoundTripPreservesSectionIdsEmptyGroupsAndNonSequentialNativeAddresses()
    {
        var original = Deck();
        await using var session = PowerPointSdk.FromDocument(original);
        Guid body = Guid.NewGuid(), notes = Guid.NewGuid();
        PowerPointSdk.AddSection(session, body, "成果展示", original.Slides[2].Id);
        PowerPointSdk.AddSection(session, notes, "补充资料");
        PowerPointSdk.MoveSection(session, body, 0);
        var moved = Current(session);
        foreach (var format in new[] { WorksFormat.Pptx, WorksFormat.Works })
        {
            using var file = new MemoryStream();
            await session.SaveCopyAsync(file, format);
            file.Position = 0;
            if (format == WorksFormat.Pptx) RenumberNativeSlides(file);
            file.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(file, new WorksOpenOptions("report" + DocumentStore.Extension(format)));
            var read = Current(reopened);
            Assert.Equal(moved.Slides.Select(slide => slide.Label), read.Slides.Select(slide => slide.Label));
            Assert.Equal(moved.Sections.Select(section => section.Id), read.Sections.Select(section => section.Id));
            Assert.Equal(moved.Sections.Select(section => section.Name), read.Sections.Select(section => section.Name));
            Assert.Equal(new[] { 3, 2, 0 }, read.Sections.Select(section => section.SlideIds.Length));
            Assert.Equal(read.Slides.Select(slide => slide.Id), read.Sections.SelectMany(section => section.SlideIds));
        }
    }

    [Fact]
    public async Task FlatSlideCommandsPreserveSectionMembershipAndIncompletePartitionsFailAtomically()
    {
        var deck = Deck();
        await using var session = PowerPointSdk.FromDocument(deck);
        PowerPointSdk.AddSection(session, Guid.NewGuid(), "正文", deck.Slides[2].Id);
        var before = Current(session);
        var blank = DocumentFactory.CreateSlide();
        long revision = session.GetSnapshot().Revision;
        var updated = before.Slides.RemoveAt(3).Insert(2, blank);
        session.ApplyCommands(new(deck.Id, revision, Guid.NewGuid(), "slides", [new SetSlides(updated)]));
        var result = Current(session);
        Assert.Equal(new[] { before.Slides[0].Id, before.Slides[1].Id, blank.Id }, result.Sections[0].SlideIds);
        Assert.DoesNotContain(before.Slides[3].Id, result.Sections.SelectMany(section => section.SlideIds));
        var invalid = result.Sections.SetItem(1, result.Sections[1] with { SlideIds = [blank.Id] });
        long current = session.GetSnapshot().Revision;
        Assert.Throws<WorksSdkException>(() => session.ApplyCommands(new(deck.Id, current, Guid.NewGuid(), "slides",
            [new SetPresentationSections(invalid)])));
        Assert.Same(result, Current(session));
        Assert.Equal(current, session.GetSnapshot().Revision);
    }

    private static PresentationDocument Deck() => new(Guid.NewGuid(), [.. Enumerable.Range(1, 5).Select(number => new Slide(Guid.NewGuid(), "#FFFFFF",
        [new(Guid.NewGuid(), SlideObjectKind.Text, new(45, 70, 390, 45), $"Page {number}")]))]);

    private static PresentationDocument Current(WorksSession session) => PowerPointSdk.GetDocument(session);

    private static void RenumberNativeSlides(MemoryStream stream)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true);
        var entry = archive.GetEntry("ppt/presentation.xml")!;
        XDocument main;
        using (var source = entry.Open()) main = XDocument.Load(source);
        XNamespace p = "http://schemas.openxmlformats.org/presentationml/2006/main";
        XNamespace p14 = "http://schemas.microsoft.com/office/powerpoint/2010/main";
        int[] numbers = [377, 295, 812, 460, 523];
        var entries = main.Root!.Element(p + "sldIdLst")!.Elements(p + "sldId").ToArray();
        var mapping = new Dictionary<string, int>();
        for (int index = 0; index < entries.Length; index++)
        {
            var node = entries[index];
            mapping.Add((string)node.Attribute("id")!, numbers[index]);
            node.Attribute("id")!.Remove();
            node.Add(new XAttribute("id", numbers[index]));
        }
        foreach (var node in main.Descendants(p14 + "sldId"))
            node.SetAttributeValue("id", mapping[(string)node.Attribute("id")!]);
        entry.Delete();
        using var output = archive.CreateEntry("ppt/presentation.xml").Open();
        main.Save(output);
    }
}
