using Jalium.Works.PowerPoint;

namespace Jalium.Works.Tests;

public sealed class SlideShowInkTests
{
    [Fact]
    public void ASlideChangeFinishesTheStrokeOnItsOwnPage()
    {
        var ink = new SlideShowInk();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        ink.Visit(first);
        ink.Begin(new(40, 60), 3);
        Assert.False(ink.Append(new(40.1, 60), 1));
        Assert.True(ink.Append(new(85, 110), 1));

        ink.Visit(second);
        Assert.Empty(ink.Strokes);
        Assert.Empty(ink.Draft);
        ink.Begin(new(5, 10), 2);
        Assert.True(ink.Finish());
        Assert.True(ink.Clear());

        ink.Visit(first);
        var stroke = Assert.Single(ink.Strokes);
        Assert.Collection(stroke.Points, point => Assert.Equal(new(40, 60), point), point => Assert.Equal(new(85, 110), point));
        Assert.Equal(3, stroke.Width);
        Assert.True(ink.RemoveLast());
        Assert.False(ink.RemoveLast());
    }

    [Fact]
    public void AQuickEraserSweepRemovesCrossedStrokesAndLeavesOtherMarks()
    {
        var ink = new SlideShowInk();
        ink.Visit(Guid.NewGuid());
        ink.Begin(new(100, 25), 4);
        ink.Append(new(100, 200), 1);
        ink.Finish();
        ink.Begin(new(35, 210), 4);
        ink.Finish();
        ink.Begin(new(140, 180), 4);
        ink.Finish();

        Assert.True(ink.Erase(new(5, 100), new(200, 100), 5));
        Assert.Equal(2, ink.Strokes.Count);
        Assert.True(ink.Erase(new(41, 210), new(41, 210), 5));
        Assert.Equal(new SlideShowInkPoint(140, 180), Assert.Single(Assert.Single(ink.Strokes).Points));
    }

    [Fact]
    public void RemovingAnActiveStrokeLeavesCommittedMarksIntact()
    {
        var ink = new SlideShowInk();
        ink.Visit(Guid.NewGuid());
        ink.Begin(new(10, 20), 3);
        ink.Finish();
        ink.Begin(new(15, 30), 3);

        Assert.True(ink.RemoveLast());
        Assert.Empty(ink.Draft);
        Assert.False(ink.Finish());
        Assert.Equal(new SlideShowInkPoint(10, 20), Assert.Single(Assert.Single(ink.Strokes).Points));
    }
}
