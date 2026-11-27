using Jalium.Works.Pdf;
using Xunit;

namespace Jalium.Works.Tests;

public sealed class PdfOcrTests
{
    [Fact]
    public void CorrectedOcrTextIsSearchableAndKeepsSourceWordsAndBounds()
    {
        var source = new PdfAnnotationBox(.1, .2, .4, .25);
        var original = new PdfOcrPage(2, "en-US", PdfOcrRotation.None, null,
            [new("Review ltem", source, [new("ltem", source)])]);

        var corrected = original.CorrectLine(0, "Review Item");

        Assert.Equal(new[] { 0 }, corrected.FindLines("review item"));
        Assert.Empty(corrected.FindLines("ltem"));
        Assert.Equal(new[] { 0 }, original.FindLines("ltem"));
        Assert.Equal("Review ltem", corrected.Lines[0].RecognizedText);
        Assert.Equal(source, corrected.Lines[0].Bounds);
        Assert.Equal(original.Lines[0].Words, corrected.Lines[0].Words);
        Assert.Equal("Review ltem", corrected.CorrectLine(0, null).Lines[0].Text);
        Assert.Equal("", corrected.CorrectLine(0, "").Lines[0].Text);
        Assert.Throws<ArgumentOutOfRangeException>(() => original.CorrectLine(1, "extra"));
        Assert.Throws<ArgumentException>(() => original.CorrectLine(0, "one\ntwo"));
    }

    [Fact]
    public void FindsHanTextAcrossOcrTokenSpacingWithoutJoiningLatinWords()
    {
        var page = new PdfOcrPage(1, "zh-Hans-CN", PdfOcrRotation.None, null,
            [new("扫 描 文 字 𠀀 例", default, []), new("scan text", default, [])]);

        Assert.Equal(new[] { 0 }, page.FindLines("扫描文字"));
        Assert.Equal(new[] { 0 }, page.FindLines("字𠀀例"));
        Assert.Equal(new[] { 1 }, page.FindLines("scan text"));
        Assert.Empty(page.FindLines("scantext"));
        Assert.Equal("扫 描 文 字 𠀀 例", page.Lines[0].RecognizedText);
    }

    [Theory]
    [InlineData(PdfOcrRotation.None, .1, .25, .4, .5)]
    [InlineData(PdfOcrRotation.Clockwise90, .25, .6, .5, .9)]
    [InlineData(PdfOcrRotation.Clockwise180, .6, .5, .9, .75)]
    [InlineData(PdfOcrRotation.Clockwise270, .5, .1, .75, .4)]
    public void WordRectanglesMapBackToTheUnrotatedImage(PdfOcrRotation rotation,
        double left, double top, double right, double bottom)
    {
        var result = PdfOcrPage.MapToSource(new(.1, .25, .4, .5), rotation);
        Assert.Equal(left, result.Left, 10);
        Assert.Equal(top, result.Top, 10);
        Assert.Equal(right, result.Right, 10);
        Assert.Equal(bottom, result.Bottom, 10);
    }
}
