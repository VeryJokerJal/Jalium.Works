using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordEditPreflightTests
{
    [Fact]
    public async Task ProtectedFillPreflightChecksLinkedLocksThroughDifferentXPathSelectors()
    {
        var recipient = TextParagraph.Create("Recipient: ");
        var mirror = TextParagraph.Create("Locked mirror: ");
        var office = TextParagraph.Create("Office: ");
        await using var session = WordSdk.FromDocument(new(Guid.NewGuid(), [recipient, mirror, office], new()));
        Guid storeId = Guid.NewGuid();
        const string xml = "<form><name id='recipient'>Original</name><office>HQ</office></form>";
        WordSdk.SetCustomXmlItem(session, new(storeId, xml));

        var nameField = new TextContentControl(Guid.NewGuid(), TextControlKind.PlainText, "Recipient")
        {
            Text = "Original", Binding = new(storeId, "/form/name"), Lock = TextControlLock.Control
        };
        var lockedField = nameField with
        {
            Id = Guid.NewGuid(), Title = "Mirror", Binding = new(storeId, "/form/name[@id='recipient']"), Lock = TextControlLock.Content
        };
        var officeField = nameField with { Id = Guid.NewGuid(), Title = "Office", Text = "HQ", Binding = new(storeId, "/form/office") };
        WordSdk.SetContentControl(session, recipient.Id, nameField, recipient.Text.Length);
        WordSdk.SetContentControl(session, mirror.Id, lockedField, mirror.Text.Length);
        WordSdk.SetContentControl(session, office.Id, officeField, office.Text.Length);
        WordSdk.SetEditingProtection(session, new(TextEditingMode.FillForms));
        var before = session.GetSnapshot();

        Assert.True(WordSdk.GetEditingTargets(session).Single(target => target.Id == nameField.Id).CanEdit);
        var blocked = await WordSdk.PreflightFillContentControlAsync(session, recipient.Id, nameField.Id, new(Text: "Visitor"));
        Assert.Equal(WordEditPreflightStatus.Blocked, blocked.Status);
        Assert.False(blocked.IsReady);
        Assert.Equal("WORD_LINKED_FIELD_LOCKED", blocked.Diagnostic?.Code);
        Assert.Equal(lockedField.Id, blocked.ConflictTargetId);
        Assert.Equal("WORD_LINKED_FIELD_LOCKED",
            Assert.Throws<WorksSdkException>(() => WordSdk.ApplyEditWithPreflight(session, blocked)).Diagnostic.Code);
        Assert.Same(before, session.GetSnapshot());
        Assert.False(session.Undo());

        var approved = await WordSdk.PreflightFillContentControlAsync(session, office.Id, officeField.Id, new(Text: "Remote"));
        Assert.Equal(WordEditPreflightStatus.Ready, approved.Status);
        Assert.True(approved.IsReady);
        Assert.Null(approved.Diagnostic);
        Assert.Equal((session.DocumentId, before.Revision), (approved.DocumentId, approved.Revision));
        Assert.Contains(office.Id, approved.Targets);
        Assert.Contains(officeField.Id, approved.Targets);
        Assert.Same(before, session.GetSnapshot());

        Guid requestId = Guid.NewGuid();
        var applied = WordSdk.ApplyEditWithPreflight(session, approved, requestId);
        Assert.True(applied.Changed);
        Assert.Equal(before.Revision + 1, applied.Revision);
        var after = session.GetSnapshot();
        Assert.Equal(applied, WordSdk.ApplyEditWithPreflight(session, approved, requestId));
        Assert.Same(after, session.GetSnapshot());

        var document = WordSdk.GetDocument(session);
        Assert.Equal(nameField, FieldIn(document.Paragraphs[0]));
        Assert.Equal(lockedField, FieldIn(document.Paragraphs[1]));
        Assert.Equal(officeField with { Text = "Remote" }, FieldIn(document.Paragraphs[2]));
        var data = XElement.Parse(Assert.Single(document.CustomXmlItems).Xml);
        Assert.Equal("Original", (string?)data.Element("name"));
        Assert.Equal("Remote", (string?)data.Element("office"));
        Assert.True(session.Undo());
        Assert.Same(before.Document, session.GetSnapshot().Document);
        Assert.False(session.Undo());
    }

    [Fact]
    public async Task ProtectedTextPreflightRespectsTheExactRangeAndRebasesItsEditableBoundary()
    {
        var title = TextParagraph.Create("Restricted title");
        var paragraph = TextParagraph.Create("Name: Ivy. Locked");
        await using var session = WordSdk.FromDocument(new(Guid.NewGuid(), [title, paragraph], new()));
        const int start = 6, length = 3;
        var everyone = new TextEditableRange(Guid.NewGuid(), new(paragraph.Id, start), new(paragraph.Id, start + length));
        var named = new TextEditableRange(Guid.NewGuid(), new(title.Id, 0), new(title.Id, title.Text.Length), Group: null, Editor: "Guest");
        WordSdk.SetEditableRanges(session, [named, everyone]);
        WordSdk.SetEditingProtection(session, new(TextEditingMode.ReadOnly));
        var before = session.GetSnapshot();

        var outside = await WordSdk.PreflightReplaceEditableTextAsync(session, paragraph.Id, start - 1, length + 1, [new(" Kim")], "Guest");
        var namedOnly = await WordSdk.PreflightReplaceEditableTextAsync(session, title.Id, 0, 1, [new("G")], "Guest");
        Assert.Equal(WordEditPreflightStatus.Blocked, outside.Status);
        Assert.Equal(WordEditPreflightStatus.Blocked, namedOnly.Status);
        Assert.False(outside.IsReady);
        Assert.False(namedOnly.IsReady);

        var approved = await WordSdk.PreflightReplaceEditableTextAsync(session, paragraph.Id, start, length, [new("Celeste")], "Guest");
        Assert.True(approved.IsReady);
        Assert.Contains(paragraph.Id, approved.Targets);
        Assert.Same(before, session.GetSnapshot());
        Assert.False(session.Undo());

        var applied = WordSdk.ApplyEditWithPreflight(session, approved);
        Assert.True(applied.Changed);
        Assert.Equal(before.Revision + 1, applied.Revision);
        Assert.Equal(["Restricted title", "Name: Celeste. Locked"], WordSdk.GetDocument(session).Paragraphs.Select(item => item.Text));
        Assert.Equal(new TextRangePoint(paragraph.Id, start + "Celeste".Length),
            WordSdk.GetEditableRanges(session).Single(range => range.Id == everyone.Id).End);
        Assert.Empty(WordSdk.GetRevisions(session));

        var next = await WordSdk.PreflightReplaceEditableTextAsync(session, paragraph.Id, start, "Celeste".Length, [new("Leo")], "Guest");
        Assert.True(next.IsReady);
        Assert.Equal(applied.Revision, next.Revision);
        Assert.True(WordSdk.ApplyEditWithPreflight(session, next).Changed);
        Assert.Equal("Name: Leo. Locked", WordSdk.GetDocument(session).Paragraphs[1].Text);
    }

    [Fact]
    public async Task ApprovalCannotMoveBetweenSessionsOrSurviveAnInterveningEdit()
    {
        var paragraph = TextParagraph.Create("Shared draft");
        var document = new TextDocument(Guid.NewGuid(), [paragraph], new());
        await using var session = WordSdk.FromDocument(document);
        await using var foreign = WordSdk.FromDocument(document);
        var before = session.GetSnapshot();
        var foreignBefore = foreign.GetSnapshot();
        var approval = await WordSdk.PreflightReplaceEditableTextAsync(session, paragraph.Id, 0, 6, [new("Final")], "Guest");
        Assert.True(approval.IsReady);

        Assert.Equal("REVISION_CONFLICT",
            Assert.Throws<WorksSdkException>(() => WordSdk.ApplyEditWithPreflight(foreign, approval)).Diagnostic.Code);
        Assert.Same(foreignBefore, foreign.GetSnapshot());
        Assert.False(foreign.Undo());
        Assert.Same(before, session.GetSnapshot());

        Assert.True(WordSdk.ReplaceEditableText(session, paragraph.Id, 0, 0, [new("New ")], "Owner").Changed);
        var edited = session.GetSnapshot();
        Assert.Equal("REVISION_CONFLICT",
            Assert.Throws<WorksSdkException>(() => WordSdk.ApplyEditWithPreflight(session, approval)).Diagnostic.Code);
        Assert.Same(edited, session.GetSnapshot());
        Assert.Equal("New Shared draft", WordSdk.GetDocument(session).Paragraphs[0].Text);

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WordSdk.PreflightReplaceEditableTextAsync(session, paragraph.Id, 0, 0, [new("Canceled ")], "Guest",
                cancellationToken: canceled.Token));
        Assert.Same(edited, session.GetSnapshot());
    }

    [Fact]
    public async Task FillPreflightReportsReadOnlyInvalidAndUnchangedRequests()
    {
        var paragraph = TextParagraph.Create("Confirm: ");
        var field = new TextContentControl(Guid.NewGuid(), TextControlKind.CheckBox, "Confirm") { Checked = false };
        await using var session = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        WordSdk.SetContentControl(session, paragraph.Id, field, paragraph.Text.Length);
        WordSdk.SetEditingProtection(session, new(TextEditingMode.FillForms));
        var before = session.GetSnapshot();

        var invalid = await WordSdk.PreflightFillContentControlAsync(session, paragraph.Id, field.Id, new(Text: "true"));
        Assert.Equal(WordEditPreflightStatus.Blocked, invalid.Status);
        Assert.Equal("WORD_EDIT_INVALID_VALUE", invalid.Diagnostic?.Code);
        var unchanged = await WordSdk.PreflightFillContentControlAsync(session, paragraph.Id, field.Id, new(Checked: false));
        Assert.Equal(WordEditPreflightStatus.NoChanges, unchanged.Status);
        Assert.False(unchanged.IsReady);
        Assert.Equal("WORD_EDIT_NO_CHANGES", unchanged.Diagnostic?.Code);
        Assert.Same(before, session.GetSnapshot());
        Assert.False(session.Undo());

        using var package = new MemoryStream();
        await session.SaveCopyAsync(package, EngineFormat.Works);
        package.Position = 0;
        await using var readOnly = await WordSdk.OpenAsync(package, new WorksOpenOptions("form.jwork", ReadOnly: true));
        var reopened = readOnly.GetSnapshot();
        var denied = await WordSdk.PreflightFillContentControlAsync(readOnly, paragraph.Id, field.Id, new(Checked: true));
        Assert.Equal(WordEditPreflightStatus.ReadOnly, denied.Status);
        Assert.False(denied.IsReady);
        Assert.Equal("PERMISSION_DENIED", denied.Diagnostic?.Code);
        Assert.Equal("PERMISSION_DENIED",
            Assert.Throws<WorksSdkException>(() => WordSdk.ApplyEditWithPreflight(readOnly, denied)).Diagnostic.Code);
        Assert.Same(reopened, readOnly.GetSnapshot());
    }

    [Fact]
    public async Task TrackedReplacementKeepsTheCheckedAuthorAndRejectsASplitSurrogate()
    {
        var paragraph = TextParagraph.Create("A😀 rough");
        await using var session = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        WordSdk.SetEditingProtection(session, new(TextEditingMode.TrackedChanges));
        var before = session.GetSnapshot();

        var split = await WordSdk.PreflightReplaceEditableTextAsync(session, paragraph.Id, 2, 0, [new("X")], "Reviewer");
        Assert.Equal("WORD_EDIT_INVALID_VALUE", split.Diagnostic?.Code);
        int start = paragraph.Text.IndexOf("rough", StringComparison.Ordinal);
        var ready = await WordSdk.PreflightReplaceEditableTextAsync(session, paragraph.Id, start, "rough".Length,
            [new("final")], "  Reviewer  ");
        Assert.True(ready.IsReady);
        Assert.Same(before, session.GetSnapshot());
        Assert.Empty(WordSdk.GetRevisions(session));

        Guid requestId = Guid.NewGuid();
        var applied = WordSdk.ApplyEditWithPreflight(session, ready, requestId);
        Assert.True(applied.Changed);
        Assert.Equal("A😀 final", WordSdk.GetDocument(session).Paragraphs[0].Text);
        var revisions = WordSdk.GetRevisions(session);
        Assert.Equal(2, revisions.Length);
        Assert.All(revisions, revision => Assert.Equal("Reviewer", revision.Author));
        Assert.Single(revisions, revision => revision.Kind == TextRevisionKind.Insertion);
        Assert.Single(revisions, revision => revision.Kind == TextRevisionKind.Deletion);
        Assert.Equal(applied, WordSdk.ApplyEditWithPreflight(session, ready, requestId));
        Assert.Equal(revisions, WordSdk.GetRevisions(session));
    }

    private static TextContentControl FieldIn(TextParagraph paragraph) =>
        Assert.Single(paragraph.Runs.Select(run => run.ContentControl).OfType<TextContentControl>());
}
