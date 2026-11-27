using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordRevisionTests
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly DateTimeOffset When = new(2026, 9, 14, 10, 15, 0, TimeSpan.Zero);

    [Fact]
    public async Task MixedNativeRevisionsPreserveAdjacentCommentLinkAndFieldAndReviewAtomically()
    {
        var paragraph = TextParagraph.Create("old text link 1 move!") with
        {
            Links = [new(Guid.NewGuid(), 9, 4, TextLinkKind.External, "https://example.test")],
            Fields = [new(Guid.NewGuid(), 14, 1, new TextFieldDefinition(" PAGE ", Locked: true))]
        };
        var destination = TextParagraph.Create("Send here.");
        await using var session = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph, destination], new PageSetup()));
        Guid comment = WordSdk.AddComment(session, paragraph.Id, 4, 4, "Reader", "Comment on text", When);
        WordSdk.SetRevisionTracking(session, true);
        WordSdk.ReviseText(session, paragraph.Id, 0, 3, [new TextRun("newer")], "Writer", When);
        WordSdk.ReviseText(session, paragraph.Id, 6, 4, [new TextRun("text", new TextFormat(Bold: true, Color: "#123456"))], "Editor", When.AddMinutes(1));
        WordSdk.MoveText(session, paragraph.Id, 18, 4, destination.Id, 5, "Editor", When.AddMinutes(2));
        var final = WordSdk.GetDocument(session);
        var move = Assert.Single(final.Revisions.Where(item => item.Kind == TextRevisionKind.MoveTo));

        using var native = new MemoryStream();
        await session.SaveCopyAsync(native, EngineFormat.Docx);
        using (var package = WordprocessingDocument.Open(new MemoryStream(native.ToArray()), false))
        {
            var errors = new OpenXmlValidator(FileFormatVersions.Office2013).Validate(package).Select(error => error.Description).ToArray();
            Assert.Empty(errors);
        }
        using (var archive = new ZipArchive(native, ZipArchiveMode.Read, leaveOpen: true))
        {
            var body = Read(archive, "word/document.xml");
            Assert.Equal("old", Assert.Single(body.Descendants(W + "delText")).Value);
            Assert.Equal("newer", Assert.Single(body.Descendants(W + "ins")).Value);
            Assert.Equal("move", Assert.Single(body.Descendants(W + "moveFrom")).Value);
            Assert.Equal("move", Assert.Single(body.Descendants(W + "moveTo")).Value);
            Assert.Equal(Assert.Single(body.Descendants(W + "moveFromRangeStart")).Attribute(W + "name")!.Value,
                Assert.Single(body.Descendants(W + "moveToRangeStart")).Attribute(W + "name")!.Value);
            Assert.Empty(Assert.Single(body.Descendants(W + "rPrChange")).Element(W + "rPr")!.Elements());
            Assert.Single(Read(archive, "word/settings.xml").Descendants(W + "trackRevisions"));
        }

        native.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(native, new WorksOpenOptions("review.docx"));
        Assert.Empty(reopened.Compatibility);
        var reopenedDocument = WordSdk.GetDocument(reopened);
        Assert.True(reopenedDocument.TrackTextRevisions);
        Assert.Equal(final.Revisions.Select(item => item.Id).Order(), reopenedDocument.Revisions.Select(item => item.Id).Order());
        Assert.Equal(final.Paragraphs.Select(item => item.Text), reopenedDocument.Paragraphs.Select(item => item.Text));
        Assert.Equal(When.AddMinutes(2), (await WordSdk.LocateRevisionAsync(reopened, move.Id))!.Revision.At);
        Assert.Equal(6, (await WordSdk.LocateCommentAsync(reopened, comment))!.Anchor.Start);

        long prior = reopened.GetSnapshot().Revision;
        var error = Assert.Throws<WorksSdkException>(() => WordSdk.ReviewRevisions(reopened, [move.Id, Guid.NewGuid()], accept: false));
        Assert.IsType<EditConflictException>(error.InnerException);
        Assert.Equal(prior, reopened.GetSnapshot().Revision);
        WordSdk.ReviewRevisions(reopened, [move.Id], accept: true);
        Assert.Equal(3, WordSdk.GetRevisions(reopened).Length);
        Assert.Equal(final.Paragraphs.Select(item => item.Text), WordSdk.GetDocument(reopened).Paragraphs.Select(item => item.Text));
        Assert.True(reopened.Undo());
        WordSdk.ReviewRevisions(reopened, WordSdk.GetRevisions(reopened).Select(item => item.Id).ToImmutableArray(), accept: false);
        var original = WordSdk.GetDocument(reopened);
        Assert.Empty(original.Revisions);
        Assert.Equal(new[] { paragraph.Text, destination.Text }, original.Paragraphs.Select(item => item.Text));
        Assert.All(original.Paragraphs[0].Runs, run => Assert.False(run.Format.Bold));
        Assert.Equal(paragraph.Links, original.Paragraphs[0].Links.AsEnumerable());
        var field = Assert.Single(original.Paragraphs[0].Fields);
        Assert.Equal(14, field.Start);
        Assert.Equal(" PAGE ", field.Definition.Code);
        Assert.Equal(4, (await WordSdk.LocateCommentAsync(reopened, comment))!.Anchor.Start);
        Assert.True(reopened.Undo());
        Assert.Equal(5, WordSdk.GetRevisions(reopened).Length);
        Assert.True(reopened.Redo());
        Assert.Empty(WordSdk.GetRevisions(reopened));
    }

    [Fact]
    public async Task ConsecutiveTypingAndBackspaceCoalesceWithoutLosingASeparateRevision()
    {
        var paragraph = TextParagraph.Create("Start end");
        await using var session = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new PageSetup()));
        WordSdk.SetRevisionTracking(session, true);
        Project("Start Aend", When);
        Project("Start ABend", When.AddSeconds(1));
        Project("Start Aend", When.AddSeconds(2));
        Assert.Equal(1, Assert.Single(WordSdk.GetRevisions(session)).Length);
        Project("Start Aend!", When.AddSeconds(4));
        Assert.Equal(2, WordSdk.GetRevisions(session).Length);
        WordSdk.ReviewRevisions(session, [WordSdk.GetRevisions(session)[0].Id], accept: false);
        Assert.Equal("Start end!", WordSdk.GetDocument(session).Paragraphs[0].Text);
        Assert.Equal(9, Assert.Single(WordSdk.GetRevisions(session)).Start);

        void Project(string text, DateTimeOffset at)
        {
            var current = WordSdk.GetDocument(session).Paragraphs[0];
            session.ApplyCommands(new ApplyRequest(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "test",
                [new ReplaceParagraphs([current with { Runs = [new TextRun(text)] }], RevisionAuthor: "Writer", RevisionTime: at)]));
        }
    }

    [Fact]
    public async Task AdjacentDeletionsKeepOriginalOrderWhenOneIsRejectedAfterNativeReopen()
    {
        var paragraph = TextParagraph.Create("AB CD");
        await using var session = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new PageSetup()));
        WordSdk.ReviseText(session, paragraph.Id, 1, 1, [], "Writer", When);
        WordSdk.ReviseText(session, paragraph.Id, 0, 1, [], "Editor", When.AddSeconds(3));
        using var docx = new MemoryStream();
        await session.SaveCopyAsync(docx, EngineFormat.Docx);
        docx.Position = 0;
        await using var copy = await WordSdk.OpenAsync(docx, new WorksOpenOptions("deletions.docx"));
        var deleted = WordSdk.GetRevisions(copy);
        Assert.Equal(new[] { "A", "B" }, deleted.Select(item => Assert.Single(item.PreviousRuns).Text));
        WordSdk.ReviewRevisions(copy, [deleted[0].Id], accept: false);
        Assert.Equal("A CD", WordSdk.GetDocument(copy).Paragraphs[0].Text);
        Assert.Equal(1, Assert.Single(WordSdk.GetRevisions(copy)).Start);
        WordSdk.ReviewRevisions(copy, [deleted[1].Id], accept: false);
        Assert.Equal("AB CD", WordSdk.GetDocument(copy).Paragraphs[0].Text);
    }

    private static XElement Read(ZipArchive archive, string path)
    {
        using var stream = archive.GetEntry(path)!.Open();
        return XElement.Load(stream);
    }
}
