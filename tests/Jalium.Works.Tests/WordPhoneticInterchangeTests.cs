using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordPhoneticInterchangeTests
{
    private static readonly XNamespace Text = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";
    private static readonly XNamespace Style = "urn:oasis:names:tc:opendocument:xmlns:style:1.0";

    [Theory]
    [InlineData(TextPhoneticAlignment.Center, "center")]
    [InlineData(TextPhoneticAlignment.Left, "left")]
    [InlineData(TextPhoneticAlignment.Right, "right")]
    [InlineData(TextPhoneticAlignment.DistributeLetter, "distribute-letter")]
    [InlineData(TextPhoneticAlignment.DistributeSpace, "distribute-space")]
    public async Task OdtUsesNativeRubyForAdjacentRangesAcrossRuns(TextPhoneticAlignment alignment, string native)
    {
        var city = new TextPhoneticGuide(2, 2, "chóng qìng", "zh-Hans-CN", 7.5, alignment);
        var station = new TextPhoneticGuide(4, 2, "えきまえ", "ja-JP", 8);
        var paragraph = new TextParagraph(Guid.NewGuid(), [new("到 "), new("重", new(Bold: true)), new("庆駅前。")])
        {
            PhoneticGuides = [city, station],
            Bookmarks = [new(Guid.NewGuid(), "within", 3)],
            Links = [new(Guid.NewGuid(), 2, 2, TextLinkKind.External, "https://example.org/city")]
        };
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        using var data = new MemoryStream();
        await word.SaveCopyAsync(data, Format.Odt);
        using (var archive = new ZipArchive(new MemoryStream(data.ToArray()), ZipArchiveMode.Read))
        {
            using var content = archive.GetEntry("content.xml")!.Open();
            var xml = XDocument.Load(content);
            var ruby = Assert.Single(xml.Descendants(Text + "a").Descendants(Text + "ruby"));
            Assert.Equal("重庆", ruby.Element(Text + "ruby-base")!.Value);
            Assert.Equal(city.Reading, ruby.Element(Text + "ruby-text")!.Value);
            var definition = Assert.Single(xml.Descendants(Style + "style").Where(style =>
                (string?)style.Attribute(Style + "name") == (string?)ruby.Attribute(Text + "style-name")));
            Assert.Equal(native, (string?)definition.Element(Style + "ruby-properties")!.Attribute(Style + "ruby-align"));
        }
        data.Position = 0;
        await using var copy = await WordSdk.OpenAsync(data, new WorksOpenOptions("railway.odt"));
        var row = Assert.Single(WordSdk.GetDocument(copy).Paragraphs);
        Assert.Equal(paragraph.Text, row.Text);
        Assert.Equal<TextPhoneticGuide>([city, station], row.PhoneticGuides);
        Assert.Contains(row.Runs, run => run.Text == "重" && run.Format.Bold);
        Assert.Equal(3, Assert.Single(row.Bookmarks).Start);
        Assert.Equal(2, Assert.Single(row.Links).Length);
    }

    [Fact]
    public async Task InvalidOdtReadingPreservesItsBasisWithoutAddingAnnotationTextToTheStory()
    {
        var paragraph = new TextParagraph(Guid.NewGuid(), [new("到重庆站")])
            { PhoneticGuides = [new(1, 2, "chóng qìng") { Raise = 18 }] };
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        Assert.Contains(word.PreviewSave(Format.Odt).Notices, item => item.Code == "EXPORT-ODT-RUBY");
        Assert.Contains(word.PreviewSave(Format.Rtf).Notices, item => item.Code == "EXPORT-RTF-RUBY");
        using var data = new MemoryStream();
        await word.SaveCopyAsync(data, Format.Odt);
        data.Position = 0;
        using (var archive = new ZipArchive(data, ZipArchiveMode.Update, leaveOpen: true))
        {
            using var stream = archive.GetEntry("content.xml")!.Open();
            var xml = XDocument.Load(stream);
            Assert.Single(xml.Descendants(Text + "ruby-text")).Value = new string('a', 257);
            stream.Position = 0;
            stream.SetLength(0);
            xml.Save(stream, System.Xml.Linq.SaveOptions.DisableFormatting);
        }
        data.Position = 0;
        await using var copy = await WordSdk.OpenAsync(data, new WorksOpenOptions("invalid-reading.odt"));
        var row = Assert.Single(WordSdk.GetDocument(copy).Paragraphs);
        Assert.Equal(paragraph.Text, row.Text);
        Assert.Empty(row.PhoneticGuides);
        Assert.Contains(copy.Compatibility, item => item.Code == "ODT-RUBY");
    }
}
