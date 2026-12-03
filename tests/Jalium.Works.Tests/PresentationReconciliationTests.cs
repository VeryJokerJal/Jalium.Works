using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

namespace Jalium.Works.Tests;

public sealed class PresentationReconciliationTests
{
    [Fact]
    public async Task MergesPositionWithFormattedTextAfterReopeningBothCopies()
    {
        var (ancestor, original, other) = Create();
        var text = new SlideRichText([new SlideRichParagraph([new("Forecast", new SlideRunStyle(Bold: true))])]);
        var moved = original with { Bounds = original.Bounds with { X = 136, Y = 89 }, Fill = "#F6F4FF" };
        var edited = original.WithRichText(text) with { AlternateText = "Forecast total" };
        var draft = await Reopen(WithObjects(ancestor, edited, other));
        var head = await Reopen(WithObjects(ancestor, moved, other));

        var result = PresentationReconciliation.Merge(await Reopen(ancestor), draft, head);
        var reverse = PresentationReconciliation.Merge(await Reopen(ancestor), head, draft);

        Assert.True(PresentationReconciliation.EqualModel(result, reverse));
        var merged = result.Slides[0].Objects[0];
        Assert.Equal(original.Id, merged.Id);
        Assert.Equal(moved.Bounds, merged.Bounds);
        Assert.Equal(moved.Fill, merged.Fill);
        Assert.Equal("Forecast", merged.Text);
        Assert.True(merged.RichText!.Paragraphs[0].Runs[0].Style!.Bold);
        Assert.Equal("Forecast total", merged.AlternateText);
    }

    [Fact]
    public void AnEditAndDeletionOfTheSameObjectConflictInEitherDirection()
    {
        var (ancestor, first, second) = Create();
        var removed = WithObjects(ancestor, second);
        var edited = WithObjects(ancestor, first with { Text = "Changed" }, second);

        Assert.Throws<EditConflictException>(() => PresentationReconciliation.Merge(ancestor, edited, removed));
        Assert.Throws<EditConflictException>(() => PresentationReconciliation.Merge(ancestor, removed, edited));
        Assert.Equal("Changed", edited.Slides[0].Objects[0].Text);
        Assert.Equal(second.Id, Assert.Single(removed.Slides[0].Objects).Id);
    }

    [Fact]
    public void RemovesAnUntouchedObjectAndKeepsAnIndependentEdit()
    {
        var (ancestor, first, second) = Create();
        var removed = WithObjects(ancestor, second);
        var edited = WithObjects(ancestor, first, second with { Text = "Changed independently" });

        var result = PresentationReconciliation.Merge(ancestor, edited, removed);
        var survivor = Assert.Single(result.Slides[0].Objects);
        Assert.Equal(second.Id, survivor.Id);
        Assert.Equal("Changed independently", survivor.Text);
    }

    [Fact]
    public void AGroupCanMoveWhileTextInAChildChanges()
    {
        var (ancestor, first, second) = Create();
        var frame = SlideObjectTree.Frame([first, second]);
        var group = new SlideObject(Guid.NewGuid(), SlideObjectKind.Group, frame)
        {
            Group = new("People and results", frame, [first, second])
        };
        var basis = WithObjects(ancestor, group);
        var moved = WithObjects(basis, group with { Bounds = frame with { Y = frame.Y + 50 } });
        var edited = WithObjects(basis, group with { Group = group.Group! with { Children = [second, first with { Text = "Results" }] } });

        var result = PresentationReconciliation.Merge(basis, edited, moved);
        var mergedGroup = Assert.Single(result.Slides[0].Objects);
        Assert.Equal(frame.Y + 50, mergedGroup.Bounds.Y);
        Assert.Equal(second.Id, mergedGroup.Group!.Children[0].Id);
        var member = mergedGroup.Group.Children[1];
        Assert.Equal("Results", member.Text);
        Assert.Equal(first.Bounds, member.Bounds);
        Assert.Equal(first.Bounds.Y + 50, SlideObjectTree.Place(mergedGroup, member).Bounds.Y);
    }

    [Fact]
    public void SameSlotDivergenceAndDeletedSlideAreRecoverableConflicts()
    {
        var (basis, first, second) = Create();
        var a = WithObjects(basis, first with { Text = "Alpha" }, second);
        var b = WithObjects(basis, first with { Text = "Beta" }, second);
        Assert.Throws<EditConflictException>(() => PresentationReconciliation.Merge(basis, a, b));

        var secondSlide = new Slide(Guid.NewGuid(), null, []);
        basis = basis with { Slides = basis.Slides.Add(secondSlide) };
        a = a with { Slides = a.Slides.Add(secondSlide) };
        var deletion = basis with { Slides = [secondSlide] };
        Assert.Throws<EditConflictException>(() => PresentationReconciliation.Merge(basis, a, deletion));
    }

    [Fact]
    public async Task ReviewReportsOnlyIncompatibleObjectEdits()
    {
        var (basis, first, second) = Create();
        await using var session = PowerPointSdk.FromDocument(basis);
        var active = WithObjects(basis, first with { Bounds = first.Bounds with { X = 180 } }, second);
        var snapshot = session.GetSnapshot();
        session.ApplyCommands(new ApplyRequest(basis.Id, snapshot.Revision, Guid.NewGuid(), "Editor", [new SetSlides(active.Slides)]));
        var text = WithObjects(basis, first with { Text = "Forecast" }, second);
        Assert.Empty(PowerPointSdk.ReviewObjectMerge(session, 0, text).Conflicts);
        var otherMove = WithObjects(basis, first with { Bounds = first.Bounds with { X = 200 } }, second);
        Assert.Equal(first.Id, Assert.Single(PowerPointSdk.ReviewObjectMerge(session, 0, otherMove).Conflicts).ObjectId);
    }

    private static (PresentationDocument Document, SlideObject First, SlideObject Second) Create()
    {
        var first = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(15, 25, 260, 55), "Budget");
        var second = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(60, 135, 100, 55), "Second");
        return (new(Guid.NewGuid(), [new(Guid.NewGuid(), "#FFFFFF", [first, second])]), first, second);
    }

    private static PresentationDocument WithObjects(PresentationDocument deck, params ImmutableArray<SlideObject> objects) =>
        deck with { Slides = deck.Slides.SetItem(0, deck.Slides[0] with { Objects = objects }) };

    private static async Task<PresentationDocument> Reopen(PresentationDocument model)
    {
        using var content = new MemoryStream();
        await DocumentStore.WriteCopyAsync(DocumentSession.FromDocument(model), content, Jalium.Works.Engine.DocumentFormat.Works);
        content.Position = 0;
        return (PresentationDocument)(await DocumentStore.OpenAsync(content, "presentation.jwork")).Snapshot.Document;
    }
}
