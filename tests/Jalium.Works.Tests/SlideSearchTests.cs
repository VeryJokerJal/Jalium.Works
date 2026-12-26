using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class SlideSearchTests
{
    [Fact]
    public async Task ReviewSearchDistinguishesNestedMessagesAndHonorsSelectionAndRevision()
    {
        var (deck, _, group, child, table, _) = CreateDeck();
        await using var session = PowerPointSdk.FromDocument(deck);
        var slide = deck.Slides[0];
        var root = PowerPointSdk.AddComment(session, slide.Id, child.Id, "Robin", "Verify Plan");
        var reply = PowerPointSdk.ReplyToComment(session, root, "Lin", "Plan updated");
        var nested = PowerPointSdk.ReplyToComment(session, root, "Mei", "📄 plan confirmed", replyTo: reply);
        var revision = session.GetSnapshot().Revision;
        PowerPointSdk.SetCommentResolved(session, root, true);
        PowerPointSdk.AddComment(session, slide.Id, null, "Lee", "Plan for this page");
        PowerPointSdk.AddComment(session, slide.Id, table.Id, "Tao", "Plan by region");
        PowerPointSdk.AddComment(session, deck.Slides[1].Id, null, "Jo", "Plan after review");
        var query = new SlideSearchOptions("plan", Content: SlideSearchContent.Comments);
        var results = PowerPointSdk.Find(session, query).Matches;
        Assert.Equal(6, results.Length);
        var hit = Assert.Single(results, item => item.Location.Comment?.MessageId == nested);
        Assert.Equal(3, hit.Start);
        Assert.Equal(SlideTextStory.Comment, hit.Location.Story);
        Assert.Equal(child.Id, hit.Location.ObjectId);
        Assert.Equal(group.Id, hit.Location.RootObjectId);
        Assert.Equal(new SlideSearchComment(root, nested, reply, "Mei", true, SlideCommentAnchorState.Object), hit.Location.Comment);
        Assert.Equal(3, PowerPointSdk.Find(session, query with { Selection = new(slide.Id, [group.Id]) }).Matches.Length);
        Assert.Single(PowerPointSdk.Find(session, query with { Selection = new(slide.Id, [table.Id]) }).Matches);
        Assert.Empty(PowerPointSdk.Find(session, query with { Selection = new(slide.Id, [table.Id], new(0, 0, 0, 0)) }).Matches);
        Assert.Empty(PowerPointSdk.Find(session, query with { Format = new(Bold: true) }).Matches);
        Assert.Equal(5, PowerPointSdk.Find(session, query with { SlideId = slide.Id }).Matches.Length);
        Assert.Equal(hit, Assert.Single(PowerPointSdk.Find(session, query with { MatchCase = true }).Matches));
        Assert.Equal(hit, Assert.Single(PowerPointSdk.Find(session, query with
        {
            Pattern = SlideSearchPattern.RegularExpression, Query = @"plan(?=\s+confirmed)"
        }).Matches));
        var earlier = PowerPointSdk.Find(session, query, revision);
        Assert.Equal(revision, earlier.Revision);
        Assert.Equal(3, earlier.Matches.Length);
        Assert.All(earlier.Matches, item => Assert.False(item.Location.Comment!.Resolved));
    }

    [Fact]
    public async Task ReplaceAllProtectsReviewHistoryAndFindsOrphanedMessagesWithoutRetargeting()
    {
        var (deck, shape, _, _, _, _) = CreateDeck();
        await using var session = PowerPointSdk.FromDocument(deck);
        var id = deck.Slides[0].Id;
        var thread = PowerPointSdk.AddComment(session, id, shape.Id, "Jia", "Plan history");
        var reply = PowerPointSdk.ReplyToComment(session, thread, "Kai", "Review Plan");
        var original = PowerPointSdk.GetCommentThreads(session);
        var search = new SlideSearchOptions("plan");
        var plan = PowerPointSdk.PreviewReplace(session, search, "Proposal");
        Assert.Equal(8, plan.ChangeCount);
        Assert.Equal(2, plan.Replacements.Count(row => row.BlockedReason?.Contains("批注", StringComparison.Ordinal) == true));
        Assert.True(PowerPointSdk.ApplyReplace(session, plan).Changed);
        Assert.Equal(original.ToArray(), PowerPointSdk.GetCommentThreads(session).ToArray());
        var reviewOnly = PowerPointSdk.PreviewReplace(session, search, "Revision");
        Assert.Equal(0, reviewOnly.ChangeCount);
        Assert.False(PowerPointSdk.ApplyReplace(session, reviewOnly).Changed);
        var slides = PowerPointSdk.GetDocument(session).Slides;
        var removed = slides.SetItem(0, slides[0] with { Objects = slides[0].Objects.RemoveAt(0) });
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "test", [new SetSlides(removed)]));
        var hits = PowerPointSdk.Find(session, search).Matches;
        Assert.Equal(2, hits.Length);
        Assert.All(hits, item =>
        {
            Assert.Equal(SlideCommentAnchorState.ObjectRemoved, item.Location.Comment!.AnchorState);
            Assert.Equal(shape.Id, item.Location.ObjectId);
            Assert.Null(item.Location.RootObjectId);
        });
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "test", [new SetSlides([removed[1]])]));
        var orphan = Assert.Single(PowerPointSdk.Find(session, search).Matches, hit => hit.Location.Comment?.MessageId == reply);
        Assert.Equal(SlideCommentAnchorState.SlideRemoved, orphan.Location.Comment!.AnchorState);
        Assert.Equal(id, orphan.Location.SlideId);
        Assert.Equal(0, orphan.Location.SlideNumber);
        Assert.Empty(PowerPointSdk.Find(session, search with { SlideId = removed[1].Id }).Matches);
        Assert.Empty(PowerPointSdk.Find(session, search with { Selection = new(id, [shape.Id]) }).Matches);
    }

    [Fact]
    public async Task WholeWordsHandleSupplementaryLettersCombiningMarksAndNonWordSeparators()
    {
        var (deck, _, _, _, _, _) = CreateDeck();
        await using var session = PowerPointSdk.FromDocument(deck);
        PowerPointSdk.AddComment(session, deck.Slides[0].Id, null, "林晓",
            "plan plan2 _plan plan_ plan\u0301 plan中 中plan \U00010400plan plan\U00010400 🙂plan🙂 方案，方案外 新方案 Plan");
        var query = new SlideSearchOptions("plan", Content: SlideSearchContent.Comments) { MatchWholeWord = true };
        Assert.Equal(new[] { "plan", "plan", "Plan" }, PowerPointSdk.Find(session, query).Matches.Select(match => match.Text));
        Assert.Equal(2, PowerPointSdk.Find(session, query with { MatchCase = true }).Matches.Length);
        Assert.Single(PowerPointSdk.Find(session, query with { Query = "方案" }).Matches);
        Assert.Single(PowerPointSdk.Find(session, query with { Query = "方案", Pattern = SlideSearchPattern.RegularExpression }).Matches);
        Assert.Throws<OperationCanceledException>(() => PowerPointSdk.Find(session, query, cancellationToken: new(true)));
    }

    [Fact]
    public async Task SearchAddressesNativeStoriesAndRestrictsMergedCellAndGroupSelections()
    {
        var (deck, shape, group, child, table, chart) = CreateDeck();
        await using var session = PowerPointSdk.FromDocument(deck);
        var slide = deck.Slides[0];

        var found = PowerPointSdk.Find(session, new("plan"));
        Assert.Equal(deck.Id, found.DocumentId);
        Assert.Equal(0, found.Revision);
        Assert.Equal(8, found.Matches.Length);
        Assert.Single(found.Matches, match => match.Location.Story == SlideTextStory.SpeakerNotes);
        Assert.Single(found.Matches, match => match.Location.Story == SlideTextStory.ChartTitle && match.Location.ObjectId == chart.Id);
        Assert.Single(found.Matches, match => match.Location.Story == SlideTextStory.AlternativeText);
        Assert.Single(found.Matches, match => match.Location.SlideId == deck.Slides[1].Id && match.Location.SlideNumber == 2);
        Assert.Equal(2, PowerPointSdk.Find(session, new("plan", MatchCase: true)).Matches.Length);

        var grouped = Assert.Single(PowerPointSdk.Find(session,
            new("plan", Selection: new(slide.Id, [group.Id]))).Matches);
        Assert.Equal(child.Id, grouped.Location.ObjectId);
        Assert.Equal(group.Id, grouped.Location.RootObjectId);
        Assert.Equal("Plan", grouped.Text);

        var merged = Assert.Single(PowerPointSdk.Find(session,
            new("plan", Selection: new(slide.Id, [table.Id], new(0, 1, 0, 1)))).Matches);
        Assert.Equal(SlideTextStory.TableCell, merged.Location.Story);
        Assert.Equal(0, merged.Location.Column);
        Assert.Equal(0, merged.Location.Row);

        Assert.Single(PowerPointSdk.Find(session,
            new("plan", SlideId: deck.Slides[1].Id)).Matches);
        var formatted = PowerPointSdk.Find(session, new("plan", Format: new(Bold: true)));
        Assert.Equal(2, formatted.Matches.Length);
        var bold = Assert.Single(PowerPointSdk.Find(session,
            new(Selection: new(slide.Id, [shape.Id]), Format: new(Bold: true))).Matches);
        Assert.Equal("Plan", bold.Text);
        Assert.Equal(7, bold.Start);
    }

    [Theory]
    [InlineData(WorksFormat.Pptx)]
    [InlineData(WorksFormat.Works)]
    public async Task BatchReplaceRoundTripsWithNativeFormattingAndOneUndo(WorksFormat format)
    {
        var (deck, shape, _, _, table, _) = CreateDeck();
        await using var session = PowerPointSdk.FromDocument(deck);
        var preview = PowerPointSdk.PreviewReplace(session, new("plan"), "Roadmap");
        Assert.Equal(8, preview.ChangeCount);
        Assert.Equal(0, session.GetSnapshot().Revision);
        Assert.All(preview.Replacements, row => Assert.True(row.WillChange));

        Assert.Equal(1, PowerPointSdk.ApplyReplace(session, preview).Revision);
        var updated = PowerPointSdk.GetDocument(session).Slides[0];
        var text = Assert.IsType<SlideRichText>(updated.Objects[0].RichText);
        Assert.Equal("Before Roadmap after", text.PlainText);
        Assert.Equal(new SlideTextRun("Roadmap", new(Color: "#2849B3", Bold: true)), text.Paragraphs[0].Runs[1]);
        Assert.Equal("Roadmap", PowerPointSdk.GetDocument(session).Slides[0].Objects[2].Table!.Rows[0].Cells[0].Text);
        Assert.Single(PowerPointSdk.GetDocument(session).Slides[0].Objects[2].Table!.Merges);
        Assert.Equal("Roadmap in notes", updated.Notes);
        Assert.Empty(PowerPointSdk.Find(session, new("plan", MatchCase: true)).Matches);

        using var file = new MemoryStream();
        await session.SaveCopyAsync(file, format);
        file.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(file, new("search" + DocumentStore.Extension(format)));
        Assert.Equal(8, PowerPointSdk.Find(reopened, new("Roadmap", MatchCase: true)).Matches.Length);
        Assert.Equal("Before Roadmap after", PowerPointSdk.GetRichText(reopened, updated.Id, shape.Id).PlainText);
        Assert.Single(PowerPointSdk.GetDocument(reopened).Slides[0].Objects.Single(item => item.Id == table.Id).Table!.Merges);

        Assert.True(session.Undo());
        Assert.Equal(8, PowerPointSdk.Find(session, new("plan")).Matches.Length);
        Assert.False(session.Undo());
        Assert.True(session.Redo());
        Assert.Equal(8, PowerPointSdk.Find(session, new("Roadmap", MatchCase: true)).Matches.Length);
    }

    [Fact]
    public async Task RegexChangesCrossParagraphsAndLeavesEquationsAndGraphemesIntact()
    {
        var equation = SlideTextRun.FromEquation(LinearMath.Parse("k^2"), new(PointSize: 15));
        var strong = new SlideRunStyle(Bold: true, PointSize: 20);
        var rich = new SlideRichText([
            new([new("Warm "), new("finish", strong)], SpaceAfter: 8),
            new([new("start "), equation, new(" 🙂 e\u0301")], LeftIndent: 9),
            new([new("Last")], LeftIndent: 12)
        ]);
        var item = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(20, 20, 500, 180)).WithRichText(rich);
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [item]);
        await using var session = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [slide]));

        var options = new SlideSearchOptions(@"finish\s+start", SlideSearchPattern.RegularExpression);
        var match = Assert.Single(PowerPointSdk.Find(session, options).Matches);
        Assert.Equal("finish\nstart", match.Text);
        Assert.Empty(PowerPointSdk.Find(session, new("\u0301")).Matches);
        Assert.Empty(PowerPointSdk.Find(session, new("(?=Last)", SlideSearchPattern.RegularExpression)).Matches);
        Assert.Throws<ArgumentException>(() => PowerPointSdk.Find(session, new("(", SlideSearchPattern.RegularExpression)));

        var locked = PowerPointSdk.PreviewReplace(session, new(LinearMath.Format(equation.Equation!)), "formula");
        Assert.NotNull(Assert.Single(locked.Replacements).BlockedReason);
        Assert.False(PowerPointSdk.ApplyReplace(session, locked).Changed);

        var replacement = PowerPointSdk.PreviewReplace(session, options, "$1");
        Assert.True(PowerPointSdk.ApplyReplace(session, replacement).Changed);
        var updated = PowerPointSdk.GetRichText(session, slide.Id, item.Id);
        Assert.Equal(2, updated.Paragraphs.Length);
        Assert.Equal(8, updated.Paragraphs[0].SpaceAfter);
        Assert.Equal(12, updated.Paragraphs[1].LeftIndent);
        Assert.Contains(new SlideTextRun("$1", strong), updated.Paragraphs[0].Runs);
        Assert.Contains(equation, updated.Paragraphs[0].Runs);
        Assert.EndsWith(" 🙂 e\u0301", updated.Paragraphs[0].PlainText);
    }

    [Fact]
    public async Task PreviewRejectsForeignAndStaleSessionsAndExplainsIncompatibleTargets()
    {
        var (deck, _, _, _, _, _) = CreateDeck();
        await using var session = PowerPointSdk.FromDocument(deck);
        await using var foreign = PowerPointSdk.FromDocument(deck);
        var options = new SlideSearchOptions("plan");
        var preview = PowerPointSdk.PreviewReplace(session, options, "Split\nTitle");
        var chart = Assert.Single(preview.Replacements, row => row.Match.Location.Story == SlideTextStory.ChartTitle);
        Assert.NotNull(chart.BlockedReason);
        Assert.Equal(7, preview.ChangeCount);
        Assert.Throws<ArgumentException>(() => PowerPointSdk.ApplyReplace(foreign, preview));

        var second = PowerPointSdk.PreviewReplace(session, options, "Agenda");
        Assert.True(PowerPointSdk.ApplyReplace(session, second).Changed);
        Assert.Throws<EditConflictException>(() => PowerPointSdk.ApplyReplace(session, preview));
        Assert.Equal(8, PowerPointSdk.Find(session, new("Agenda")).Matches.Length);
    }

    private static (PresentationDocument Deck, SlideObject Shape, SlideObject Group, SlideObject Child, SlideObject Table, SlideObject Chart) CreateDeck()
    {
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(12, 12, 300, 48))
            .WithRichText(new([new([new("Before "), new("Plan", new(Color: "#2849B3", Bold: true)), new(" after")])]));
        var child = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(12, 70, 180, 42), "Plan");
        var frame = new LogicalBounds(12, 70, 200, 80);
        var group = new SlideObject(Guid.NewGuid(), SlideObjectKind.Group, frame)
        {
            Group = new("Brand", frame, [child, new(Guid.NewGuid(), SlideObjectKind.Rectangle, new(13, 110, 100, 22))])
        };
        var table = new SlideObject(Guid.NewGuid(), SlideObjectKind.Table, new(12, 180, 240, 90), AlternateText: "Plan table")
        {
            Table = SlideTable.Create(2, 2, 240, 90).Merge(new(0, 0, 0, 1))
                .WithCell(0, 0, new("Plan", Bold: true)).WithCell(1, 1, new("plan"))
        };
        var chart = new SlideObject(Guid.NewGuid(), SlideObjectKind.Chart, new(335, 75, 300, 150))
        {
            Chart = new(WorksheetChartKind.Column, "Plan chart", ["A", "B"], [new("Data", [1, 2])])
        };
        return (new(Guid.NewGuid(),
        [
            new(Guid.NewGuid(), "#FFFFFF", [shape, group, table, chart], "Plan in notes"),
            new(Guid.NewGuid(), "#FFFFFF", [new(Guid.NewGuid(), SlideObjectKind.Text, new(15, 18, 180, 50), "plan")], Hidden: true)
        ]), shape, group, child, table, chart);
    }
}
