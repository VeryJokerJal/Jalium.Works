using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordPhoneticGuideTests
{
    [Fact]
    public async Task ReadingsAreIndependentOfTextAndFollowTheSourceAcrossEdits()
    {
        var paragraph = TextParagraph.Create("到重庆看长江");
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        var river = new TextPhoneticGuide(4, 2, "cháng jiāng", PointSize: 7.5);
        var city = new TextPhoneticGuide(1, 2, "chóng qìng");
        Assert.True(WordSdk.SetPhoneticGuide(word, paragraph.Id, river).Changed);
        Assert.True(WordSdk.SetPhoneticGuide(word, paragraph.Id, city, 1).Changed);
        Assert.False(WordSdk.SetPhoneticGuide(word, paragraph.Id, city).Changed);
        Assert.Throws<EditConflictException>(() => WordSdk.ClearPhoneticGuide(word, paragraph.Id, 1, 2, 1));
        Assert.Equal<TextPhoneticGuide>([city, river], WordSdk.GetPhoneticGuides(word, paragraph.Id));
        var layout = await WordSdk.GetPageTextLayoutAsync(word, 1);
        Assert.Equal(paragraph.Text, layout.GetSelectionText(new(paragraph.Id, 0), new(paragraph.Id, paragraph.Text.Length)));
        Assert.Equal("重庆", layout.GetSelectionText(new(paragraph.Id, 1), new(paragraph.Id, 3)));

        WordSdk.ReplaceText(word, new(paragraph.Id, 0), new(paragraph.Id, 0), "一起");
        var moved = WordSdk.GetPhoneticGuides(word, paragraph.Id);
        Assert.Equal<TextPhoneticGuide>([city with { Start = 3 }, river with { Start = 6 }], moved);
        WordSdk.ReplaceText(word, new(paragraph.Id, 3), new(paragraph.Id, 4), "大");
        Assert.Equal<TextPhoneticGuide>([river with { Start = 6 }], WordSdk.GetPhoneticGuides(word, paragraph.Id));
        Assert.True(word.Undo());
        Assert.Equal<TextPhoneticGuide>(moved, WordSdk.GetPhoneticGuides(word, paragraph.Id));
        Assert.True(WordSdk.ClearPhoneticGuide(word, paragraph.Id, 3, 2).Changed);
        Assert.Equal("一起到重庆看长江", WordSdk.GetDocument(word).Paragraphs[0].Text);
        Assert.True(word.Undo());
        Assert.Equal<TextPhoneticGuide>(moved, WordSdk.GetPhoneticGuides(word, paragraph.Id));
    }

    [Fact]
    public async Task SplitAndRejoinPreserveCompleteReadingsAndTheirOffsets()
    {
        var paragraph = TextParagraph.Create("東京と京都");
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        var first = new TextPhoneticGuide(0, 2, "とうきょう", "ja-JP");
        var last = new TextPhoneticGuide(3, 2, "きょうと", "ja-JP");
        WordSdk.SetPhoneticGuide(word, paragraph.Id, first);
        WordSdk.SetPhoneticGuide(word, paragraph.Id, last);
        var cut = new TextRangePoint(paragraph.Id, 3);
        WordSdk.ReplaceText(word, cut, cut, "\n");
        var split = WordSdk.GetDocument(word).Paragraphs;
        Assert.Equal(2, split.Length);
        Assert.Equal(first, Assert.Single(split[0].PhoneticGuides));
        Assert.Equal(last with { Start = 0 }, Assert.Single(split[1].PhoneticGuides));
        WordSdk.ReplaceText(word, new(split[0].Id, 3), new(split[1].Id, 0), "");
        var row = Assert.Single(WordSdk.GetDocument(word).Paragraphs);
        Assert.Equal(paragraph.Text, row.Text);
        Assert.Equal<TextPhoneticGuide>([first, last], row.PhoneticGuides);
    }

    [Fact]
    public async Task RejectsPartialGraphemesInvalidReadingsAndOverlapsBeforeChangingTheRevision()
    {
        var paragraph = TextParagraph.Create("e\u0301重庆𠀀");
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        var guide = new TextPhoneticGuide(2, 2, "chóng qìng");
        WordSdk.SetPhoneticGuide(word, paragraph.Id, guide);
        Assert.Throws<InvalidDataException>(() => Set(new(0, 1, "e")));
        Assert.Throws<ArgumentOutOfRangeException>(() => Set(new(4, 1, "hē")));
        Assert.Throws<InvalidOperationException>(() => Set(new(0, 3, "a")));
        Assert.Throws<InvalidOperationException>(() => WordSdk.ClearPhoneticGuide(word, paragraph.Id, 2, 1));
        Assert.Throws<InvalidDataException>(() => Set(guide with { Reading = "  " }));
        Assert.Throws<InvalidDataException>(() => Set(guide with { Reading = "a\nb" }));
        Assert.Throws<InvalidDataException>(() => Set(guide with { Reading = new string('a', 257) }));
        Assert.Throws<InvalidDataException>(() => Set(guide with { PointSize = double.NaN }));
        Assert.Throws<InvalidDataException>(() => Set(guide with { Language = "wrong tag" }));
        Assert.Equal(1, word.GetSnapshot().Revision);
        Set(new(0, 2, "é", "fr"));
        Assert.Equal(2, WordSdk.GetPhoneticGuides(word, paragraph.Id).Length);

        void Set(TextPhoneticGuide item) => WordSdk.SetPhoneticGuide(word, paragraph.Id, item);
    }

    [Fact]
    public async Task EditableNativeDocumentRetainsBaseRunsAndGuideSettings()
    {
        var guide = new TextPhoneticGuide(0, 2, "chóng qìng", "zh-CN", 7.5, TextPhoneticAlignment.DistributeSpace)
            { BasePointSize = 16, Raise = 16 };
        var paragraph = new TextParagraph(Guid.NewGuid(), [new("重", new(Bold: true)), new("庆见")])
            { PhoneticGuides = [guide] };
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        using var data = new MemoryStream();
        await word.SaveCopyAsync(data, Format.Works);
        data.Position = 0;
        await using var copy = await WordSdk.OpenAsync(data, new WorksOpenOptions("pronunciation.jwork"));
        var row = Assert.Single(WordSdk.GetDocument(copy).Paragraphs);
        Assert.Equal("重庆见", row.Text);
        Assert.True(row.Runs[0].Format.Bold);
        Assert.Equal(guide, Assert.Single(row.PhoneticGuides));
        Assert.True(WordSdk.SetPhoneticGuide(copy, row.Id, guide with { Reading = "Chóngqìng" }).Changed);
        Assert.True(copy.Undo());
        Assert.Equal(guide, Assert.Single(WordSdk.GetPhoneticGuides(copy, row.Id)));
    }
}
