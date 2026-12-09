using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordVersionReviewTests
{
    [Fact]
    public async Task SeparateDocxVersionsUseNativeParagraphIdentityAndEmitReviewableChanges()
    {
        var first = TextParagraph.Create("Original position") with { NativeParagraphId = 0x13570001 };
        var second = TextParagraph.Create("Design note in Roman") with { NativeParagraphId = 0x13570002 };
        var revisedSecond = new TextParagraph(Guid.NewGuid(), [new("Design note in "), new("Roman", new(Bold: true))])
            { NativeParagraphId = second.NativeParagraphId };
        var baseline = new TextDocument(Guid.NewGuid(), [first, second], new());
        var revised = new TextDocument(Guid.NewGuid(), [TextParagraph.Create("Inserted heading", ParagraphRole.Heading),
            TextParagraph.Create("Completely different") with { NativeParagraphId = first.NativeParagraphId }, revisedSecond], new());

        await using var oldSession = await RoundTrip(baseline);
        await using var newSession = await RoundTrip(revised);
        var result = WordSdk.CompareVersions(oldSession, newSession, new(IncomingAuthor: "Review office"));
        var text = result.Changes.Where(change => change.Part == WordReviewPart.Text).ToArray();
        Assert.NotEmpty(text);
        Assert.All(text, change =>
        {
            Assert.Equal(first.Id, change.Original!.Position!.ParagraphId);
            Assert.Equal(revised.Paragraphs[1].Id, change.Revised!.Position!.ParagraphId);
            Assert.True(change.HasRevision);
        });
        Assert.Equal(revisedSecond.Id, Assert.Single(result.Changes, change => change.Part == WordReviewPart.CharacterFormat)
            .Revised!.Position!.ParagraphId);
        Assert.Single(result.Changes, change => change is { Part: WordReviewPart.ParagraphStructure, Kind: DocumentChangeKind.Added });
        Assert.Equal(revised.Paragraphs.Select(paragraph => paragraph.Text), result.Review.Document.Paragraphs.Select(paragraph => paragraph.Text));
        Assert.All(result.Review.Document.Revisions, revision => Assert.Equal("Review office", revision.Author));

        await using var reviewed = await RoundTrip(result.Review.Document);
        var revisions = WordSdk.GetRevisions(reviewed);
        Assert.Contains(revisions, item => item.Kind == TextRevisionKind.Insertion);
        Assert.Contains(revisions, item => item.Kind == TextRevisionKind.Deletion);
        Assert.Contains(revisions, item => item.Kind == TextRevisionKind.Formatting);
        WordSdk.ReviewRevisions(reviewed, [.. revisions.Select(item => item.Id)], accept: false);
        Assert.Equal(first.Text, WordSdk.GetDocument(reviewed).Paragraphs[1].Text);
        Assert.Equal(second.Text, WordSdk.GetDocument(reviewed).Paragraphs[2].Text);
        Assert.All(WordSdk.GetDocument(reviewed).Paragraphs[2].Runs, run => Assert.False(run.Format.Bold));
        Assert.Empty(WordSdk.GetRevisions(newSession));
    }

    [Fact]
    public async Task ThreeWayReviewRetainsBothAuthorsAndDisjointTextChanges()
    {
        var paragraph = TextParagraph.Create("alpha remains omega");
        var model = new TextDocument(Guid.NewGuid(), [paragraph], new());
        await using var baseline = WordSdk.FromDocument(model);
        await using var local = WordSdk.FromDocument(model);
        await using var remote = WordSdk.FromDocument(model);
        var date = new DateTimeOffset(2025, 5, 6, 7, 8, 9, TimeSpan.Zero);

        WordSdk.ReviseText(local, paragraph.Id, 0, 5, [new("ALPHA")], "Wei", date);
        WordSdk.ReviseText(remote, paragraph.Id, "alpha remains ".Length, 5, [new("OMEGA")], "Mei", date.AddHours(1));
        var original = WordSdk.GetDocument(baseline);
        var ours = WordSdk.GetDocument(local);
        var theirs = WordSdk.GetDocument(remote);
        var plan = WordSdk.PrepareVersionMerge(baseline, local, remote);
        Assert.Empty(plan.Conflicts);
        var result = plan.Resolve();
        Assert.Equal("ALPHA remains OMEGA", Assert.Single(result.Merged.Document.Paragraphs).Text);
        Assert.Equal(new[] { "Mei", "Wei" }, result.Merged.Document.Revisions.Select(revision => revision.Author).Distinct().Order());
        Assert.All(result.Merged.Document.Revisions.Where(item => item.Author == "Mei"), item => Assert.Equal(date.AddHours(1), item.At));
        Assert.Empty(result.RetainedVersions);

        await using var file = await RoundTrip(result.Merged.Document);
        var revisions = WordSdk.GetRevisions(file);
        WordSdk.ReviewRevisions(file, [.. revisions.Select(revision => revision.Id)], accept: false);
        Assert.Equal(paragraph.Text, Assert.Single(WordSdk.GetDocument(file).Paragraphs).Text);
        Assert.Same(original, WordSdk.GetDocument(baseline));
        Assert.Same(ours, WordSdk.GetDocument(local));
        Assert.Same(theirs, WordSdk.GetDocument(remote));
    }

    [Fact]
    public async Task TableLayoutAndFormatConflictsCanBeLocatedAndBothVersionsRetained()
    {
        var title = TextParagraph.Create("Approved");
        var notes = TextParagraph.Create("Original wording remains here");
        var main = Table(title.Id, "Allocation", "Subtotal");
        var separate = Table(notes.Id, "Materials", "Unit price");
        var basisModel = new TextDocument(Guid.NewGuid(), [title, notes], new()) { Tables = [main, separate] };
        var leftTable = main with { Rows = main.Rows.Add(TextTableRow.Create(2)) };
        var rightTable = main with { ColumnWidths = [96, 96, 70], Rows = [main.Rows[0] with { Cells = main.Rows[0].Cells.Add(TextTableCell.Create()) }] };
        var leftFormat = ChangeFill(separate, "#E5ECFF");
        var rightFormat = ChangeFill(separate, "#D9F7EC");
        await using var baseline = WordSdk.FromDocument(basisModel);
        await using var current = WordSdk.FromDocument(basisModel with
        {
            Paragraphs = [title with { Runs = [new("Approved", new(Bold: true))] }, notes],
            Tables = [leftTable, leftFormat]
        });
        await using var incoming = WordSdk.FromDocument(basisModel with
        {
            Paragraphs = [title with { Runs = [new("Approved", new(Italic: true))] }, notes with { Runs = [new("Revised wording remains here")] }],
            Tables = [rightTable, rightFormat]
        });
        var plan = WordSdk.PrepareVersionMerge(baseline, current, incoming);
        var grid = Assert.Single(plan.Conflicts, conflict => conflict.Part == WordReviewPart.TableStructure);
        var format = Assert.Single(plan.Conflicts, conflict => conflict.Part == WordReviewPart.TableFormat);
        var characters = Assert.Single(plan.Conflicts, conflict => conflict.Part == WordReviewPart.CharacterFormat);
        Assert.Equal(leftTable.Rows[0].Cells[0].Paragraphs[0].Id, grid.Current!.Position!.ParagraphId);
        Assert.Equal(rightFormat.Rows[0].Cells[0].Paragraphs[0].Id, format.Incoming!.Position!.ParagraphId);
        Assert.Equal(title.Id, characters.Baseline!.Position!.ParagraphId);
        Assert.Throws<ArgumentException>(() => plan.Resolve());
        var result = plan.Resolve(new Dictionary<Guid, WordReviewDecision>
        {
            [grid.Id] = WordReviewDecision.KeepBoth,
            [format.Id] = WordReviewDecision.UseIncoming,
            [characters.Id] = WordReviewDecision.UseIncoming
        });
        Assert.Equal(2, result.RetainedVersions.Length);
        Assert.Equal(3, result.RetainedVersions[1].Document.Tables[0].ColumnWidths.Length);
        Assert.Equal(2, result.Merged.Document.Tables[0].Rows.Length);
        Assert.Equal("#D9F7EC", result.Merged.Document.Tables[1].Rows[0].Cells[0].Fill);
        Assert.True(result.Merged.Document.Paragraphs[0].Runs[0].Format.Italic);
        Assert.Equal("Revised wording remains here", result.Merged.Document.Paragraphs[1].Text);
        await using var reopened = await RoundTrip(result.Merged.Document);
        Assert.Equal(2, WordSdk.GetDocument(reopened).Tables[0].Rows.Length);
    }

    [Fact]
    public async Task UnrelatedTableLayoutEditsAndNewTablesCombineWithoutDiscardingBodyChanges()
    {
        var first = TextParagraph.Create("Summary");
        var last = TextParagraph.Create("Notes");
        var costs = Table(first.Id, "Cost", "Total");
        var amounts = Table(last.Id, "Amount", "Unit");
        var ancestor = new TextDocument(Guid.NewGuid(), [first, last], new()) { Tables = [costs, amounts] };
        var extra = Table(last.Id, "Reconciliation", "Balance");
        var left = ancestor with { Tables = [costs with { Rows = costs.Rows.Add(TextTableRow.Create(2)) }, amounts] };
        var right = ancestor with
        {
            Paragraphs = [first, last with { Runs = [new("Approval notes")] }],
            Tables = [costs, amounts with { ColumnWidths = [80, 110] }, extra]
        };
        await using var b = WordSdk.FromDocument(ancestor);
        await using var l = WordSdk.FromDocument(left);
        await using var r = WordSdk.FromDocument(right);
        var plan = WordSdk.PrepareVersionMerge(b, l, r);
        Assert.Empty(plan.Conflicts);
        var result = plan.Resolve().Merged.Document;
        Assert.Equal(3, result.Tables.Length);
        Assert.Equal(2, result.Tables[0].Rows.Length);
        Assert.Equal(new[] { 80d, 110d }, result.Tables[1].ColumnWidths);
        Assert.Equal("Reconciliation", result.Tables[2].Rows[0].Cells[0].Paragraphs[0].Text);
        Assert.Equal("Approval notes", result.Paragraphs[1].Text);
    }

    [Fact]
    public async Task IndependentRepliesAndAnchorsSurviveTheMergedText()
    {
        var paragraph = TextParagraph.Create("Check the balance before closing");
        var baseModel = new TextDocument(Guid.NewGuid(), [paragraph], new());
        await using var baseline = WordSdk.FromDocument(baseModel);
        var thread = Guid.NewGuid();
        var root = new TextCommentMessage(Guid.NewGuid(), "Editor", "Show the calculation.");
        baseline.GetEditorSession().Execute(new AddTextComment(thread, paragraph.Id, 10, 7, root));
        var reviewed = WordSdk.GetDocument(baseline);
        await using var local = WordSdk.FromDocument(reviewed);
        await using var remote = WordSdk.FromDocument(reviewed);
        local.GetEditorSession().Execute(new ReplyToTextComment(thread, new(Guid.NewGuid(), "Wei", "Checked.")));
        remote.GetEditorSession().Execute(new ReplyToTextComment(thread, new(Guid.NewGuid(), "Mei", "Confirmed.")));
        WordSdk.ReviseText(local, paragraph.Id, 0, 0, [new("Please ")], "Wei");
        var plan = WordSdk.PrepareVersionMerge(baseline, local, remote);
        Assert.Empty(plan.Conflicts);
        var copy = plan.Resolve().Merged.Document;
        var merged = Assert.Single(copy.CommentThreads);
        Assert.Equal(new[] { "Editor", "Wei", "Mei" }, merged.Messages.Select(message => message.Author));
        Assert.All(merged.Messages.Skip(1), message => Assert.Equal(root.Id, message.ReplyTo));
        Assert.True(merged.Anchor.CanLocate);
        Assert.Equal("balance", copy.Paragraphs[0].Text.Substring(merged.Anchor.Start, merged.Anchor.Length));
        await using var file = await RoundTrip(copy);
        Assert.Equal(3, Assert.Single(WordSdk.GetDocument(file).CommentThreads).Messages.Length);
    }

    [Fact]
    public async Task OverlappingTextConflictsLeaveIndependentEditsInTheResult()
    {
        var paragraph = TextParagraph.Create("blue item near the north wall");
        var basis = new TextDocument(Guid.NewGuid(), [paragraph], new());
        await using var baseline = WordSdk.FromDocument(basis);
        await using var local = WordSdk.FromDocument(basis);
        await using var remote = WordSdk.FromDocument(basis);
        WordSdk.ReviseText(local, paragraph.Id, "blue item near the ".Length, 5, [new("west")], "Wei");
        WordSdk.ReviseText(local, paragraph.Id, 0, 4, [new("red")], "Wei");
        WordSdk.ReviseText(remote, paragraph.Id, 0, 4, [new("green")], "Mei");
        var plan = WordSdk.PrepareVersionMerge(baseline, local, remote);
        var conflict = Assert.Single(plan.Conflicts, item => item.Part == WordReviewPart.Text);
        var result = plan.Resolve(new Dictionary<Guid, WordReviewDecision> { [conflict.Id] = WordReviewDecision.UseIncoming });
        Assert.Equal("green item near the west wall", Assert.Single(result.Merged.Document.Paragraphs).Text);
    }

    [Fact]
    public async Task IndependentListIdentifiersDoNotConflictWithAnAddedParagraph()
    {
        var item = TextParagraph.Create("Original item") with { NativeParagraphId = 0x75320011 };
        var baseModel = Numbered(item, "Original item");
        await using var baseline = WordSdk.FromDocument(baseModel);
        await using var current = WordSdk.FromDocument(Numbered(item with { Id = Guid.NewGuid() }, "Revised item"));
        var incomingModel = Numbered(item with { Id = Guid.NewGuid() }, "Original item");
        await using var incoming = WordSdk.FromDocument(incomingModel with
        {
            Paragraphs = [TextParagraph.Create("Inserted lead-in"), .. incomingModel.Paragraphs]
        });
        var result = WordSdk.PrepareVersionMerge(baseline, current, incoming).Resolve();
        Assert.Equal(new[] { "Inserted lead-in", "Revised item" }, result.Merged.Document.Paragraphs.Select(paragraph => paragraph.Text));
        Assert.Equal(incomingModel.Lists.Single().Id, result.Merged.Document.Paragraphs[1].Numbering!.ListId);

        static TextDocument Numbered(TextParagraph paragraph, string text)
        {
            var style = TextListStyle.Create(TextListFormat.Decimal);
            var instance = new TextListInstance(Guid.NewGuid(), style.Id, []);
            var model = paragraph with { Runs = [new(text)], Numbering = new(instance.Id, 0) };
            return new TextDocument(Guid.NewGuid(), [model], new()) { ListStyles = [style], Lists = [instance] };
        }
    }

    [Fact]
    public async Task TablePlacementAndIndependentCellFormattingCombine()
    {
        var first = TextParagraph.Create("Before table");
        var last = TextParagraph.Create("After table");
        var initial = Table(first.Id, "Total", "Rate");
        var old = new TextDocument(Guid.NewGuid(), [first, last], new()) { Tables = [initial] };
        await using var baseline = WordSdk.FromDocument(old);
        await using var current = WordSdk.FromDocument(old with { Tables = [ChangeFill(initial, "#E5ECFF")] });
        await using var incoming = WordSdk.FromDocument(old with { Tables = [initial with { AfterParagraphId = last.Id }] });
        var move = Assert.Single(WordSdk.CompareVersions(baseline, incoming).Changes);
        Assert.Equal(DocumentChangeKind.Moved, move.Kind);
        var resolved = WordSdk.PrepareVersionMerge(baseline, current, incoming).Resolve();
        var table = Assert.Single(resolved.Merged.Document.Tables);
        Assert.Equal(last.Id, table.AfterParagraphId);
        Assert.Equal("#E5ECFF", table.Rows[0].Cells[0].Fill);
    }

    [Fact]
    public async Task BothHalvesOfAnIndependentMoveRemainNativeInTheMergedDocument()
    {
        var first = TextParagraph.Create("Move this");
        var second = TextParagraph.Create("destination");
        var third = TextParagraph.Create("old status");
        var basis = new TextDocument(Guid.NewGuid(), [first, second, third], new());
        await using var baseline = WordSdk.FromDocument(basis);
        await using var current = WordSdk.FromDocument(basis);
        await using var incoming = WordSdk.FromDocument(basis);
        WordSdk.MoveText(current, first.Id, 0, first.Text.Length, second.Id, 0, "Mover");
        WordSdk.ReviseText(incoming, third.Id, 0, 3, [new("new")], "Editor");
        await using var merged = WordSdk.PrepareVersionMerge(baseline, current, incoming).Resolve().Merged.Open();
        var pair = WordSdk.GetRevisions(merged).Where(item => item.MoveId is not null).ToArray();
        Assert.Equal(2, pair.Length);
        Assert.Equal(pair[0].MoveId, pair[1].MoveId);
        WordSdk.ReviewRevisions(merged, [pair[0].Id], accept: false);
        Assert.Equal(new[] { first.Text, second.Text, "new status" }, WordSdk.GetDocument(merged).Paragraphs.Select(item => item.Text));
    }

    private static TextTable Table(Guid anchor, string first, string second) =>
        new(Guid.NewGuid(), anchor, [96, 96],
            [new(Guid.NewGuid(), [new(Guid.NewGuid(), [TextParagraph.Create(first)]), new(Guid.NewGuid(), [TextParagraph.Create(second)])])]);

    private static TextTable ChangeFill(TextTable table, string color)
    {
        var first = table.Rows[0];
        return table with { Rows = table.Rows.SetItem(0, first with { Cells = first.Cells.SetItem(0, first.Cells[0] with { Fill = color }) }) };
    }

    private static async Task<WorksSession> RoundTrip(TextDocument document)
    {
        await using var session = WordSdk.FromDocument(document);
        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, EngineFormat.Docx);
        using (var package = WordprocessingDocument.Open(new MemoryStream(bytes.ToArray()), false))
            Assert.Empty(new OpenXmlValidator().Validate(package));
        bytes.Position = 0;
        return await WordSdk.OpenAsync(bytes, new WorksOpenOptions("review.docx"));
    }
}
