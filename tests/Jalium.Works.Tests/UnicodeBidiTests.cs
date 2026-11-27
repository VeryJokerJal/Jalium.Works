using Jalium.Works.Output;

namespace Jalium.Works.Tests;

public sealed class UnicodeBidiTests
{
    [Fact]
    public void WrappedLineResetsTrailingWhitespaceToTheParagraphLevel()
    {
        var paragraph = UnicodeBidi.Open("a א 12")!;
        Assert.Equal(new byte[] { 0, 0, 1, 1, 2, 2 }, paragraph.Levels);
        Assert.Equal(new UnicodeBidi.VisualRun[] { new(0, 2, false), new(2, 1, true), new(3, 1, false) },
            paragraph.LineRuns(0, 4));
        Assert.Equal(new UnicodeBidi.VisualRun[] { new(4, 2, false) }, paragraph.LineRuns(4, 6));
    }

    [Fact]
    public void NestedIsolatesPreserveLeftToRightSequencesInsideRightToLeftRuns()
    {
        var paragraph = UnicodeBidi.Open("a\u2067א\u2066ab\u2069ב\u2069z")!;
        Assert.Equal(new byte[] { 0, 0, 1, 1, 2, 2, 1, 1, 0, 0 }, paragraph.Levels);
        Assert.Equal(new UnicodeBidi.VisualRun[]
        {
            new(0, 2, false), new(6, 2, true), new(4, 2, false), new(2, 2, true), new(8, 2, false)
        }, paragraph.LineRuns(0, 10));
    }

    [Fact]
    public void SupplementaryRightToLeftLettersKeepTheirUtf16Extents()
    {
        string text = "A \U0001E900\U0001E901!";
        var paragraph = UnicodeBidi.Open(text)!;
        Assert.Equal(new byte[] { 0, 0, 1, 1, 1, 1, 0 }, paragraph.Levels);
        Assert.Equal(new UnicodeBidi.VisualRun[] { new(0, 2, false), new(2, 4, true), new(6, 1, false) },
            paragraph.LineRuns(0, text.Length));
        Assert.Equal(new UnicodeBidi.VisualRun[] { new(3, 2, true) }, paragraph.LineRuns(3, 5));
    }

    [Fact]
    public void ParagraphSeparatorsRestartBaseDirection()
    {
        var paragraphs = UnicodeBidi.Open("א A\nb א")!;
        Assert.Equal(new byte[] { 1, 1, 2, 1, 0, 0, 1 }, paragraphs.Levels);
        Assert.Equal(new UnicodeBidi.VisualRun[] { new(4, 2, false), new(6, 1, true) },
            paragraphs.LineRuns(4, 7));
    }
}
