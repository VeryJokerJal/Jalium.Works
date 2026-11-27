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

public sealed class WordEditingProtectionTests
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    [Fact]
    public async Task EveryoneRangeGatesCommandsAndProjectionAndSurvivesNativeAndWorksReopen()
    {
        var first = TextParagraph.Create("Protected title");
        var second = TextParagraph.Create("Name: Ivy. Locked");
        const int start = 6, length = 3;
        await using var session = Open(first, second);
        var everyone = new TextEditableRange(Guid.NewGuid(), new(second.Id, start), new(second.Id, start + length));
        var named = new TextEditableRange(Guid.NewGuid(), new(first.Id, 0), new(first.Id, first.Text.Length), Group: null, Editor: "Guest");
        WordSdk.SetEditableRanges(session, [named, everyone]);
        WordSdk.ReplaceEditableText(session, first.Id, 0, 0, [new("A ")], "Guest");
        WordSdk.SetEditingProtection(session, new(TextEditingMode.ReadOnly));
        Assert.False(session.Undo());
        Denied(() => WordSdk.ReviseText(session, first.Id, 0, 1, [new("B")], "Guest"));
        Denied(() => WordSdk.ReviseText(session, second.Id, start - 1, length + 1, [new(" Kim")], "Guest"));
        Denied(() => WordSdk.SetEditableRanges(session, []));
        Assert.True(WordSdk.ReplaceEditableText(session, second.Id, start, length, [new("Celeste")], "Guest").Changed);
        Assert.Empty(WordSdk.GetRevisions(session));
        Assert.Equal(start + 7, WordSdk.GetEditableRanges(session).Single(range => range.Id == everyone.Id).End.Offset);
        Assert.True(session.Undo());
        Assert.Equal(second.Text, WordSdk.GetDocument(session).Paragraphs[1].Text);
        Assert.True(session.Redo());
        var project = WordSdk.GetDocument(session).Paragraphs;
        Denied(() => Apply(session, new ReplaceParagraphs(project.SetItem(1, project[1] with { Alignment = ParagraphAlignment.Center }))));
        Denied(() => Apply(session, new ReplaceParagraphs(project.SetItem(0, project[0] with { Runs = [new("Changed title")] }))));
        Assert.True(Apply(session, new ReplaceParagraphs(project.SetItem(1, project[1] with { Runs = [new("Name: Reva. Locked")] }),
            UseSuppliedPictures: true)).Changed);

        foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Works })
        {
            using var bytes = new MemoryStream();
            await session.SaveCopyAsync(bytes, format);
            if (format == EngineFormat.Docx)
            {
                using var validator = WordprocessingDocument.Open(new MemoryStream(bytes.ToArray()), false);
                Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2013).Validate(validator));
            }
            bytes.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(bytes, new WorksOpenOptions("ranges" + DocumentStore.Extension(format)));
            Assert.Equal(TextEditingMode.ReadOnly, WordSdk.GetEditingProtection(reopened)?.Mode);
            var targets = WordSdk.GetEditingTargets(reopened);
            Assert.Equal([named.Id, everyone.Id], targets.Select(target => target.Id));
            Assert.False(targets[0].CanEdit);
            Assert.True(targets[1].CanEdit);
            Assert.Equal(new TextRangePoint(second.Id, start + 4), targets[1].End);
            Assert.True(WordSdk.ReviseText(reopened, second.Id, start, 4, [new("Leo")], "Guest").Changed);
            Denied(() => WordSdk.ReviseText(reopened, first.Id, 1, 0, [new("Unauthorized")], "Guest"));
        }
    }

    [Fact]
    public async Task FormsModeAllowsFieldValuesAndKeepsDefinitionsAndBoundLockedFieldsProtected()
    {
        var first = TextParagraph.Create("Recipient: ");
        var second = TextParagraph.Create("Locked mirror: ");
        var third = TextParagraph.Create("Confirmed: ");
        await using var session = Open(first, second, third);
        Guid store = Guid.NewGuid();
        WordSdk.SetCustomXmlItem(session, new(store, "<form><name>Original</name></form>"));
        var binding = new TextControlBinding(store, "/form/name");
        var client = new TextContentControl(Guid.NewGuid(), TextControlKind.PlainText, "Recipient")
            { Text = "Original", Binding = binding, Required = true, Lock = TextControlLock.Control };
        var mirror = client with { Id = Guid.NewGuid(), Title = "Mirror", Lock = TextControlLock.Content };
        var check = new TextContentControl(Guid.NewGuid(), TextControlKind.CheckBox, "Confirm") { Checked = false };
        WordSdk.SetContentControl(session, first.Id, client, first.Text.Length);
        WordSdk.SetContentControl(session, second.Id, mirror, second.Text.Length);
        WordSdk.SetContentControl(session, third.Id, check, third.Text.Length);
        WordSdk.SetEditingProtection(session, new(TextEditingMode.FillForms));
        long revision = session.GetSnapshot().Revision;
        Denied(() => WordSdk.RemoveContentControl(session, first.Id, client.Id));
        Denied(() => WordSdk.SetContentControl(session, first.Id, client with { Title = "Changed" }));
        Denied(() => WordSdk.SetCustomXmlItem(session, new(store, "<form><name>Override</name></form>")));
        Denied(() => WordSdk.ReviseText(session, first.Id, 0, 0, [new("Changed label")], "Guest"));
        var failed = Assert.Throws<WorksSdkException>(() => WordSdk.FillContentControl(session, first.Id, client.Id, new(Text: "Visitor")));
        Assert.Contains("锁", failed.InnerException?.Message);
        Assert.Equal(revision, session.GetSnapshot().Revision);
        Assert.True(WordSdk.FillContentControl(session, third.Id, check.Id, new(Checked: true)).Changed);
        var fields = WordSdk.GetEditingTargets(session);
        Assert.Equal(3, fields.Length);
        Assert.False(fields[1].CanEdit);
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, EngineFormat.Docx);
        using (var docx = WordprocessingDocument.Open(new MemoryStream(output.ToArray()), false))
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2013).Validate(docx));
        output.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(output, new WorksOpenOptions("forms.docx"));
        Assert.Equal(TextEditingMode.FillForms, WordSdk.GetEditingProtection(reopened)?.Mode);
        Assert.True(WordSdk.FillContentControl(reopened, third.Id, check.Id, new(Checked: false)).Changed);
        Assert.Equal(client, WordSdk.GetDocument(session).Paragraphs[0].Runs.Single(run => run.ContentControl is not null).ContentControl);
    }

    [Fact]
    public async Task CommentAndRevisionModesRejectPlainEditsAndNoPartOfRejectedBatchCommits()
    {
        var paragraph = TextParagraph.Create("Review draft");
        await using var session = Open(paragraph);
        WordSdk.SetEditingProtection(session, new(TextEditingMode.Comments));
        Guid id = Guid.NewGuid();
        var comment = new AddTextComment(id, paragraph.Id, 0, 6, new(Guid.NewGuid(), "Guest", "Check the title."));
        var prohibited = new ReplaceParagraphs([paragraph with { Runs = [new("Unchecked")] }]);
        Denied(() => Apply(session, new EditBatch([comment, prohibited])));
        Assert.Empty(WordSdk.GetDocument(session).CommentThreads);
        Assert.True(Apply(session, comment).Changed);
        Assert.Single(WordSdk.GetDocument(session).CommentThreads);
        WordSdk.SetEditingProtection(session, null);
        WordSdk.SetEditingProtection(session, new(TextEditingMode.TrackedChanges));
        Assert.True(WordSdk.GetDocument(session).TrackTextRevisions);
        Assert.False(session.Undo());
        Denied(() => Apply(session, prohibited));
        Denied(() => WordSdk.SetRevisionTracking(session, false));
        Assert.True(WordSdk.ReviseText(session, paragraph.Id, 7, 5, [new("final")], "Guest").Changed);
        Assert.True(session.Undo());
        Assert.True(session.Redo());
        var revisions = WordSdk.GetRevisions(session);
        Assert.Equal(2, revisions.Length);
        Denied(() => WordSdk.ReviewRevisions(session, revisions.Select(revision => revision.Id).ToImmutableArray(), true));
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, EngineFormat.Docx);
        output.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(output, new WorksOpenOptions("tracking.docx"));
        Assert.Equal(TextEditingMode.TrackedChanges, WordSdk.GetEditingProtection(reopened)?.Mode);
        Assert.True(WordSdk.GetDocument(reopened).TrackTextRevisions);
        Assert.Equal(2, WordSdk.GetRevisions(reopened).Length);
    }

    [Theory]
    [InlineData("readOnly", TextEditingMode.ReadOnly)]
    [InlineData("futureMode", TextEditingMode.Unsupported)]
    public async Task NativeVerifierAndUnknownProtectionArePreservedAndCannotBeCleared(string nativeMode, TextEditingMode expected)
    {
        var paragraph = TextParagraph.Create("Confidential draft");
        await using var session = Open(paragraph);
        WordSdk.SetEditingProtection(session, new(TextEditingMode.ReadOnly));
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, EngineFormat.Docx);
        using (var archive = new ZipArchive(output, ZipArchiveMode.Update, leaveOpen: true))
        {
            var settings = archive.GetEntry("word/settings.xml")!;
            XElement root;
            using (var input = settings.Open()) root = XElement.Load(input);
            settings.Delete();
            var protection = root.Element(W + "documentProtection")!;
            protection.SetAttributeValue(W + "edit", nativeMode);
            protection.SetAttributeValue(W + "hash", "AAAAAA==");
            using var target = archive.CreateEntry("word/settings.xml").Open();
            root.Save(target);
        }
        output.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(output, new WorksOpenOptions("native.docx"));
        Assert.Equal(expected, WordSdk.GetEditingProtection(reopened)?.Mode);
        Assert.True(WordSdk.GetEditingProtection(reopened)?.RequiresNativeUnlock);
        Assert.Contains(reopened.Compatibility, notice => notice.Code is "DOC-EDIT-PROTECTION-NATIVE" or "DOC-EDIT-PROTECTION-PASSWORD");
        Denied(() => WordSdk.SetEditingProtection(reopened, null));
        Denied(() => WordSdk.SetEditingProtection(reopened, new(TextEditingMode.Comments)));
        Denied(() => WordSdk.ReviseText(reopened, paragraph.Id, 0, 1, [new("X")], "Guest"));
        using var work = new MemoryStream();
        await reopened.SaveCopyAsync(work, EngineFormat.Works);
        work.Position = 0;
        await using var saved = await WordSdk.OpenAsync(work, new WorksOpenOptions("native.jwork"));
        using var nativeAgain = new MemoryStream();
        await saved.SaveCopyAsync(nativeAgain, EngineFormat.Docx);
        nativeAgain.Position = 0;
        using var package = new ZipArchive(nativeAgain, ZipArchiveMode.Read);
        using var native = package.GetEntry("word/settings.xml")!.Open();
        var properties = XElement.Load(native).Element(W + "documentProtection")!;
        Assert.Equal(nativeMode, properties.Attribute(W + "edit")?.Value);
        Assert.Equal("AAAAAA==", properties.Attribute(W + "hash")?.Value);
    }

    private static WorksSession Open(params TextParagraph[] paragraphs) =>
        WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), paragraphs.ToImmutableArray(), new PageSetup()));

    private static EditResult Apply(WorksSession session, DocumentEdit edit) =>
        session.ApplyCommands(new ApplyRequest(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "Guest", [edit]));

    private static void Denied(Action edit) =>
        Assert.Equal("PERMISSION_DENIED", Assert.Throws<WorksSdkException>(edit).Diagnostic.Code);
}
