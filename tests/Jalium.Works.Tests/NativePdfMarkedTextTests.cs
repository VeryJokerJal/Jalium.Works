using Jalium.Works.Output;

namespace Jalium.Works.Tests;

public sealed class NativePdfMarkedTextTests
{
    [Theory]
    [InlineData(@"(C\050\051)", "C()", false)]
    [InlineData("<FEFF004300AD03A90029>", "CΩ)", false)]
    [InlineData(@"(C\050\051)", "C()", true)]
    [InlineData("<FEFF004300AD03A90029>", "CΩ)", true)]
    public async Task ReadsActualTextWithinTaggedTextObjectsAndRetainsPhysicalSearchBounds(
        string property, string replacement, bool named)
    {
        string dictionary = $"<< /ActualText {property} >>";
        string operand = named ? "/Alternate" : dictionary;
        byte[] bytes = NativePdfExternalTextTests.CompositeFixture(textProgram: $$"""
            /P << /MCID 0 >> BDC
            /Span BMC
            BT /F1 12 Tf 15 170 Td
            <00010002> Tj
            /Span {{operand}} BDC
            [<00030004>] TJ
            EMC ET EMC EMC
            /Artifact << /Type /Pagination /Subtype /Header >> BDC
            BT /F1 12 Tf 15 140 Td <00040003> Tj ET
            EMC
            """, namedProperties: named ? dictionary : null);
        string expected = "AB" + replacement + Environment.NewLine + "DC";
        Assert.True(NativePdfStructure.TryReadPageText(bytes, 1, out var text, default));
        Assert.Equal(expected, text);
        Assert.Equal(await LegacyPdfOracle.ReadAsync([.. bytes], 1, default), text);
        Assert.True(NativePdfStructure.TryReadSearchPages(bytes, 500, out var pages, default));
        var glyphs = Assert.Single(pages).Glyphs.ToArray();
        Assert.Equal(new[] { "A", "B", replacement, "D", "C" }, glyphs.Select(glyph => glyph.Value));
        Assert.Equal(31.2, glyphs[2].Start.X, 6);
        var native = await DocumentOutput.SearchPdfTextAsync([.. bytes], replacement);
        var previous = await LegacyPdfOracle.SearchAsync([.. bytes], replacement, default);
        var nativeHit = Assert.Single(Assert.Single(native.Hits).Occurrences);
        var previousHit = Assert.Single(Assert.Single(previous.Hits).Occurrences);
        Assert.Equal(previousHit.Preview, nativeHit.Preview);
        var bounds = Assert.Single(nativeHit.Bounds);
        var oracle = Assert.Single(previousHit.Bounds);
        Assert.Equal(oracle.X, bounds.X, 6);
        Assert.Equal(oracle.Y, bounds.Y, 6);
        Assert.Equal(oracle.Width, bounds.Width, 6);
        Assert.Equal(oracle.Height, bounds.Height, 6);
    }

    [Theory]
    [InlineData("/OC << /MCID 0 >> BDC", "EMC")]
    [InlineData("/Span /Alternate BDC", "EMC")]
    [InlineData("/P << /MCID -1 >> BDC", "EMC")]
    [InlineData("/P << /MCID 0 >> BDC", "")]
    [InlineData("/Span << /ActualText <FEFFD800> >> BDC", "EMC")]
    [InlineData("/Span << /ActualText (outer) >> BDC /Span BMC", "EMC EMC")]
    [InlineData("", "EMC")]
    public void LeavesUnprovenVisibilityAndUnbalancedMarksToTheCompatibilityReader(string begin, string end)
    {
        byte[] bytes = NativePdfExternalTextTests.CompositeFixture(textProgram:
            begin + "\nBT /F1 12 Tf 15 170 Td <00010002> Tj ET\n" + end);
        Assert.True(NativePdfStructure.TryReadUnencrypted(bytes, out _));
        Assert.False(NativePdfStructure.TryReadPageText(bytes, 1, out var text, default));
        Assert.Null(text);
        Assert.False(NativePdfStructure.TryReadSearchPages(bytes, 500, out var pages, default));
        Assert.True(pages.IsDefault);
    }
}
