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
            var definition = Assert.Single(xml.Descendants(Style + "style"), style =>
                (string?)style.Attribute(Style + "name") == (string?)ruby.Attribute(Text + "style-name"));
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

    [Theory]
    [InlineData(TextPhoneticAlignment.Left)]
    [InlineData(TextPhoneticAlignment.Right)]
    [InlineData(TextPhoneticAlignment.Center)]
    [InlineData(TextPhoneticAlignment.DistributeLetter)]
    [InlineData(TextPhoneticAlignment.DistributeSpace)]
    public async Task HtmlSeparatesReadingsFromVisibleTextAndPreservesBaseFormatting(TextPhoneticAlignment alignment)
    {
        var guide = new TextPhoneticGuide(1, 2, "chóng & qìng <1>", "zh-CN", 7.5, alignment);
        var paragraph = new TextParagraph(Guid.NewGuid(), [new("到"), new("重", new(Bold: true)), new("庆去")])
            { PhoneticGuides = [guide] };
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        using var data = new MemoryStream();
        bool right = alignment == TextPhoneticAlignment.Right;
        if (right) Assert.Contains(word.PreviewSave(Format.Html).Notices, issue => issue.Code == "EXPORT-HTML-RUBY");
        await word.SaveCopyAsync(data, Format.Html, allowLoss: right);
        var html = System.Text.Encoding.UTF8.GetString(data.ToArray());
        Assert.Contains("<ruby ", html);
        Assert.Contains("<rt lang=\"zh-CN\"", html);
        Assert.Contains("&amp;", html);
        Assert.Contains("&lt;1&gt;", html);
        data.Position = 0;
        await using var copy = await WordSdk.OpenAsync(data, new WorksOpenOptions("railway.html"));
        var row = Assert.Single(WordSdk.GetDocument(copy).Paragraphs);
        Assert.Equal(paragraph.Text, row.Text);
        Assert.Contains(row.Runs, run => run.Text == "重" && run.Format.Bold);
        Assert.Equal(guide, Assert.Single(row.PhoneticGuides));
    }

    [Fact]
    public async Task HtmlDoesNotExposeAReadingWhenPartOfItsBasisIsHidden()
    {
        var paragraph = new TextParagraph(Guid.NewGuid(), [new("重"), new("庆", new() { Hidden = true }), new("駅")])
            { PhoneticGuides = [new(0, 2, "secret"), new(2, 1, "eki", "ja-JP")] };
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        using var data = new MemoryStream();
        Assert.Contains(word.PreviewSave(Format.Html).Notices, issue => issue.Code == "EXPORT-HTML-TEXT");
        await word.SaveCopyAsync(data, Format.Html, allowLoss: true);
        var html = System.Text.Encoding.UTF8.GetString(data.ToArray());
        Assert.DoesNotContain("secret", html);
        Assert.Contains("eki", html);
        data.Position = 0;
        await using var copy = await WordSdk.OpenAsync(data, new WorksOpenOptions("visible.html"));
        var row = Assert.Single(WordSdk.GetDocument(copy).Paragraphs);
        Assert.Equal("重駅", row.Text);
        Assert.Equal(new TextPhoneticGuide(1, 1, "eki", "ja-JP"), Assert.Single(row.PhoneticGuides));
    }

    [Fact]
    public async Task ExternalHtmlWithMultipleReadingsExcludesParenthesesAndHiddenAnnotations()
    {
        const string html = """
            <html><body><p>To <ruby lang="ja-JP"><rb>東</rb><rp>(</rp><rt>とう</rt><rp>)</rp>京<rt>きょう</rt></ruby>駅<ruby>前<rt hidden>secret</rt></ruby></p></body></html>
            """;
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(html));
        await using var word = await WordSdk.OpenAsync(stream, new WorksOpenOptions("incoming.html"));
        var row = Assert.Single(WordSdk.GetDocument(word).Paragraphs);
        Assert.Equal("To 東京駅前", row.Text);
        Assert.Equal<TextPhoneticGuide>([new(3, 1, "とう", "ja-JP"), new(4, 1, "きょう", "ja-JP")], row.PhoneticGuides);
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
        await Assert.ThrowsAsync<WorksSdkException>(() => word.SaveCopyAsync(data, Format.Odt));
        Assert.Equal(0, data.Length);
        await word.SaveCopyAsync(data, Format.Odt, allowLoss: true);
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
