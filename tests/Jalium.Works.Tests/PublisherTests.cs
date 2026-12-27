using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Publisher;
using Jalium.Works.Sdk;

namespace Jalium.Works.Tests;

public sealed class PublisherTests
{
    private static PublicationTemplate Card => PublisherSdk.CreateTemplate(PublicationKind.BusinessCard);
    private static PublicationTemplate Book => PublisherSdk.CreateTemplate(PublicationKind.Booklet);
    private static PublicationRecord Change(PublicationRecord record, string field, string text) =>
        new(record.Values.SetItem(field, text));

    [Theory]
    [InlineData(PublicationKind.Flyer, 148, 210, 1)]
    [InlineData(PublicationKind.Booklet, 105, 148, 4)]
    [InlineData(PublicationKind.Label, 76, 50, 1)]
    [InlineData(PublicationKind.BusinessCard, 90, 54, 1)]
    [InlineData(PublicationKind.Envelope, 220, 110, 1)]
    public async Task TemplateProducesEditablePagesWithCorrectTrimAndBleed(PublicationKind kind, int width, int height, int pages)
    {
        var template = PublisherSdk.CreateTemplate(kind) with { CropMarks = true };
        var proof = PublisherSdk.Compose(template, [PublisherSdk.SampleRecord(template)]);
        Assert.True(proof.CanExport, string.Join(", ", proof.Issues.Select(issue => issue.Message)));
        Assert.Equal(pages, proof.Pages.Length);
        var result = await proof.RenderPressPdfAsync();
        Assert.Equal(pages, result.Report.Pages.Length);
        Assert.All(result.Report.Pages, page =>
        {
            Assert.Equal((width + 6) * 72 / 25.4, page.MediaWidth, 3);
            Assert.Equal((height + 6) * 72 / 25.4, page.MediaHeight, 3);
            Assert.Equal(width * 72 / 25.4, page.TrimWidth, 3);
            Assert.Equal(height * 72 / 25.4, page.TrimHeight, 3);
        });
        Assert.NotEmpty(result.Report.Fonts);
        Assert.All(proof.Document.Slides, slide =>
        {
            Assert.Equal(8, slide.Objects.Count(item => item.Name == "裁切标记" && item.IsDecorative));
            Assert.All(slide.Objects, item => Assert.DoesNotContain("{{", item.Text));
            Assert.Contains(slide.Objects, item => item.Kind == SlideObjectKind.Text);
            Assert.Equal(slide.Objects.Where(item => !item.IsDecorative).Select(item => item.Id), slide.ReadingOrder);
        });
        using var output = new MemoryStream();
        await using var session = proof.CreateEditableCopy();
        Assert.NotEqual(session.DocumentId, proof.Document.Id);
        await session.SaveCopyAsync(output, Jalium.Works.Engine.DocumentFormat.Pptx);
        output.Position = 0;
        await using var saved = await WorksSdk.OpenAsync(output, new("出版物.pptx"));
        var restored = Assert.IsType<PresentationDocument>(saved.GetSnapshot().Document);
        Assert.Equal(proof.Document.Width, restored.Width, 3);
        Assert.Equal(proof.Document.Height, restored.Height, 3);
        Assert.Equal(proof.Document.Slides.SelectMany(Text), restored.Slides.SelectMany(Text));
        static IEnumerable<string> Text(Slide page) => SlideReadingOrder.Resolve(page)
            .Where(item => item.Kind == SlideObjectKind.Text).Select(item => item.Text);
    }

    [Fact]
    public void FieldsAreBoundOnceByColumnNameAndNeverFromAnotherRecord()
    {
        var template = Card;
        var original = template.Pages[0].Frames.Single(frame => frame.Id == "姓名");
        var records = PublisherSdk.ReadRecords("\uFEFF邮箱,机构,姓名,联系地址,职务,内部备注\r\na@example.com,初冬,阿青,\"春街,2号\",摄影,私密字段\r\nb@example.com,九月,{{职务}},环湖路,主编,另一字段", ',');
        var proof = PublisherSdk.Compose(template, records);
        Assert.True(proof.CanExport);
        Assert.Equal(2, proof.Pages.Length);
        Assert.Equal(2, proof.Pages[1].RecordNumber);
        Assert.Contains(proof.Document.Slides[0].Objects, item => item.Text == "春街,2号");
        Assert.Contains(proof.Document.Slides[0].Objects, item => item.Text == "阿青");
        Assert.Contains(proof.Document.Slides[1].Objects, item => item.Text == "{{职务}}");
        Assert.DoesNotContain(proof.Document.Slides[1].Objects, item => item.Text == "阿青");
        Assert.DoesNotContain(proof.Document.Slides.SelectMany(slide => slide.Objects), item => item.Text.Contains("字段"));
        Assert.Equal("{{姓名}}", original.Text);
        Assert.Same(original, template.Pages[0].Frames.Single(frame => frame.Id == "姓名"));
        Assert.NotEqual(proof.Document.Id, PublisherSdk.Compose(template, records).Document.Id);
    }

    [Fact]
    public void DelimitedTextRetainsEmbeddedLinesLiteralExpressionsAndZeroes()
    {
        var item = Assert.Single(PublisherSdk.ReadRecords("编号\t地址\t备注\n00013\t\"小街\n2号\"\t=1+2"));
        Assert.Equal("00013", item.Values["编号"]);
        Assert.Equal("小街\n2号", item.Values["地址"]);
        Assert.Equal("=1+2", item.Values["备注"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("姓名")]
    [InlineData("姓名, 姓名\n小鱼,小满")]
    [InlineData("姓名,部门\n小鱼")]
    [InlineData("姓名\n小鱼,小满")]
    [InlineData("姓名\n\"小鱼")]
    [InlineData("姓名\n\n小满")]
    [InlineData("姓名\n\u0001")]
    public void RejectInvalidRecords(string input) =>
        Assert.Throws<InvalidDataException>(() => PublisherSdk.ReadRecords(input, ','));

    [Fact]
    public void MissingValuesAreNotReplacedWithExamplesAndBlankRecordsDoNotSilentlyShiftLabels()
    {
        var data = PublisherSdk.SampleRecord(Card);
        var missing = new PublicationRecord(data.Values.Remove("姓名"));
        var proof = PublisherSdk.Compose(Card, [data, missing, Change(data, "姓名", "  ")]);
        Assert.False(proof.CanExport);
        Assert.Equal(new int?[] { 2, 3 }, proof.Issues.Where(item => item.Code == "PUB-FIELD").Select(item => item.RecordNumber));
        Assert.DoesNotContain(proof.Document.Slides[1].Objects, shape => shape.Text.Contains(data.Values["姓名"]));
        Assert.Throws<InvalidOperationException>(() => proof.CreatePresentation());
    }

    [Fact]
    public void MissingFieldsLocateTheFirstAffectedFrameOnTheCorrectCopy()
    {
        var data = PublisherSdk.SampleRecord(Book);
        var missing = new PublicationRecord(data.Values.Remove("机构").Remove("展期").Remove("导言"));
        var proof = PublisherSdk.Compose(Book, [data, missing]);
        var issues = proof.Issues.Where(item => item.Code == "PUB-FIELD").ToArray();
        Assert.Equal(3, issues.Length);
        Assert.All(issues, item => Assert.Equal(2, item.RecordNumber));
        Assert.Contains(issues, item => item is { PageNumber: 5, FrameId: "刊眉" });
        Assert.Contains(issues, item => item is { PageNumber: 6, FrameId: "开篇" });
        Assert.Contains(issues, item => item is { PageNumber: 8, FrameId: "展期" });
        Assert.False(proof.CanExport);
    }

    [Fact]
    public void BookletMergesInRecordOrderAndKeepsStoriesContiguous()
    {
        var first = PublisherSdk.SampleRecord(Book);
        var second = Change(first, "读者", "若雨");
        var proof = PublisherSdk.Compose(Book, [first, second]);
        Assert.True(proof.CanExport);
        Assert.Equal(Enumerable.Range(1, 8), proof.Pages.Select(page => page.PageNumber));
        Assert.Equal(new[] { 1, 1, 1, 1, 2, 2, 2, 2 }, proof.Pages.Select(page => page.RecordNumber).ToArray());
        Assert.Contains(proof.Document.Slides[4].Objects, shape => shape.Text.Contains("若雨"));
        var ids = new HashSet<Guid>();
        foreach (var slide in proof.Document.Slides)
        {
            Assert.True(ids.Add(slide.Id));
            Assert.Contains(slide.Objects, item => item.Name == "刊眉" && item.Text == first.Values["机构"]);
            Assert.All(slide.Objects, shape => Assert.True(ids.Add(shape.Id)));
        }
        foreach (var record in new[] { 1, 2 })
        {
            var runs = proof.TextRuns.Where(run => run.RecordNumber == record && run.StoryId == "开篇").ToArray();
            Assert.Equal(2, runs.Length);
            Assert.True(runs[0].Remaining > 0);
            Assert.Equal(runs[0].Length, runs[1].Start);
            Assert.Equal(0, runs[1].Remaining);
            string joined = string.Concat(runs.Select(run => proof.Document.Slides[run.PageNumber - 1].Objects
                .Single(shape => shape.Id == run.ObjectId).Text));
            Assert.Equal(first.Values["导言"], joined);
        }
        var left = proof.Document.Slides[1].Objects.Single(item => item.Name == "跨页波光");
        var right = proof.Document.Slides[2].Objects.Single(item => item.Name == "跨页波光");
        Assert.Equal(proof.Document.Width, left.Bounds.X + left.Bounds.Width, 6);
        Assert.Equal(0, right.Bounds.X, 6);
        Assert.Equal((123 + 2 * Book.Bleed) * 72 / 25.4, left.Bounds.Width + right.Bounds.Width, 6);
    }

    [Fact]
    public async Task OverflowIsLocatedAndCannotProduceAnApprovedCopy()
    {
        var data = PublisherSdk.SampleRecord(Card);
        var proof = PublisherSdk.Compose(Card, [data, Change(data, "姓名", new string('长', 150))]);
        var issue = Assert.Single(proof.Issues, item => item.Code == "PUB-OVERFLOW");
        Assert.Equal(2, issue.RecordNumber);
        Assert.Equal(2, issue.PageNumber);
        Assert.Equal("姓名", issue.FrameId);
        Assert.True(proof.TextRuns.Single(run => run.RecordNumber == 2 && run.FrameId == "姓名").Remaining > 0);
        Assert.Throws<InvalidOperationException>(() => proof.CreateEditableCopy());
        await Assert.ThrowsAsync<InvalidOperationException>(() => proof.RenderPressPdfAsync());
    }

    [Fact]
    public void BadLinksAndUnknownFieldsAreRejectedBeforeRendering()
    {
        var first = new PublicationFrame("开篇", PublicationFrameKind.Text, 4, 4, 60, 15) { Text = "{{姓名}}", NextFrame = "续文" };
        var next = first with { Id = "续文", Text = "", NextFrame = null };
        PublicationTemplate Use(params PublicationFrame[] frames) => Card with { Pages = [new("正面", [.. frames])] };
        PublisherSdk.Validate(Use(first, next));
        Assert.Throws<InvalidDataException>(() => PublisherSdk.Validate(Use(first)));
        Assert.Throws<InvalidDataException>(() => PublisherSdk.Validate(Use(first, next with { NextFrame = "开篇" })));
        Assert.Throws<InvalidDataException>(() => PublisherSdk.Validate(Use(first, next with { Text = "不能替换" })));
        Assert.Throws<InvalidDataException>(() => PublisherSdk.Validate(Use(first, first with { Id = "其它" }, next)));
        Assert.Throws<InvalidDataException>(() => PublisherSdk.Validate(Use(next with { Text = "{{私人备注}}" })));
        Assert.Throws<InvalidDataException>(() => PublisherSdk.Validate(Use(next with { Text = "{{姓名" })));
        Assert.Throws<InvalidDataException>(() => PublisherSdk.Validate(Use(next with { X = double.NaN })));
    }

    [Fact]
    public void InvalidGeometryAndTooManyPagesFailBeforeMerging()
    {
        Assert.Throws<InvalidDataException>(() => PublisherSdk.Validate(Card with { Width = double.PositiveInfinity }));
        Assert.Throws<InvalidDataException>(() => PublisherSdk.Validate(Card with { Bleed = 1, CropMarks = true }));
        Assert.Throws<InvalidDataException>(() => PublisherSdk.Compose(Book, [.. Enumerable.Repeat(PublisherSdk.SampleRecord(Book), 126)]));
        Assert.Throws<InvalidDataException>(() => PublisherSdk.Compose(Card, []));
        Assert.Throws<InvalidDataException>(() => PublisherSdk.ReadRecords(new string('长', PublisherSdk.MaximumDataLength + 1)));
        var cancelled = new CancellationToken(canceled: true);
        Assert.ThrowsAny<OperationCanceledException>(() => PublisherSdk.ReadRecords("姓名\n夏语", token: cancelled));
        Assert.ThrowsAny<OperationCanceledException>(() => PublisherSdk.Compose(Card, [PublisherSdk.SampleRecord(Card)], cancelled));
    }

    [Fact]
    public void DraftRoundTripPreservesSingleAndBatchWithoutRenderingPrivateFields()
    {
        var draft = PublicationDraft.Create(PublicationKind.Label) with { Mode = PublicationDataMode.CommaSeparated, CropMarks = true };
        draft = draft with { List = draft.GetListHeader() + "\n绿茶,杭州,20g,00021\n红茶,武夷山,30g,00030" };
        var bytes = PublisherSdk.SerializeDraft(draft);
        var copy = PublisherSdk.ReadDraft(bytes);
        Assert.Equal(draft.List, copy.List);
        Assert.Equal(draft.Single.Values["茶名"], copy.Single.Values["茶名"]);
        var proof = copy.Compose();
        Assert.Equal(2, proof.Pages.Length);
        Assert.Contains(proof.Document.Slides[1].Objects, shape => shape.Text.EndsWith("00030"));
        Assert.DoesNotContain(proof.Document.Slides.SelectMany(page => page.Objects), shape => shape.Text.Contains("春山白茶"));
        Assert.Throws<InvalidDataException>(() => PublisherSdk.ReadDraft(bytes.AsSpan(0, bytes.Length - 3)));
        Assert.Throws<InvalidDataException>(() => PublisherSdk.ReadDraft("{\"Kind\":1,\"Kind\":2}"u8));
        Assert.Throws<InvalidDataException>(() => PublisherSdk.SerializeDraft(copy with { Version = 2 }));
        Assert.Throws<InvalidDataException>(() => PublisherSdk.SerializeDraft(copy with { List = "\uD800" }));
        Assert.Throws<InvalidDataException>(() => PublisherSdk.SerializeDraft(copy with { List = "控制\u0000符" }));
        var longText = copy with { List = new string('甲', 40_000) };
        Assert.Equal(longText.List, PublisherSdk.ReadDraft(PublisherSdk.SerializeDraft(longText)).List);
    }

    [Fact]
    public void LineBreaksKeepChinesePunctuationWithItsText()
    {
        var frame = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(0, 0, 4, 200));
        var text = SlideRichText.FromPlainText("南岸晨光，我们在《海风》里相遇。");
        var layout = SlideRichTextLayout.Layout<string>(frame, new(), text, (runs, _) =>
        {
            var line = string.Concat(runs.Select(run => run.Text));
            return new(line, line.Length, .8, 1);
        });
        Assert.Equal(text.PlainText, string.Concat(layout.Lines.Select(line => line.Measure.Content)));
        Assert.All(layout.Lines, line =>
        {
            Assert.False(line.Measure.Content.StartsWith('，') || line.Measure.Content.StartsWith('》') ||
                         line.Measure.Content.StartsWith('。') || line.Measure.Content.EndsWith('《'));
        });
    }

    [Fact]
    public async Task CrossPageImageIsCroppedOnBothPagesAndMissingPicturesBlockPrinting()
    {
        var picture = RasterAsset.Read(Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
        var image = new PublicationFrame("双页图", PublicationFrameKind.Image, 52, 106, 106, 12)
            { AssetId = picture.Id, AlternateText = "跨页图片" };
        var template = Book with { Spreads = [new(2, image)] };
        var missing = PublisherSdk.Compose(template, [PublisherSdk.SampleRecord(template)]);
        Assert.Equal(2, missing.Issues.Count(issue => issue.Code == "PUB-MISSING-IMAGE"));
        Assert.False(missing.CanExport);
        template = template with { Images = template.Images.Add(picture.Id, picture) };
        var proof = PublisherSdk.Compose(template, [PublisherSdk.SampleRecord(template)]);
        Assert.True(proof.CanExport, string.Join(",", proof.Issues.Select(issue => issue.Message)));
        var two = proof.Document.Slides.SelectMany(page => page.Objects).Where(item => item.Name == image.Id).ToArray();
        Assert.Equal(2, two.Length);
        Assert.Equal(0, two[0].Crop!.Left);
        Assert.Equal(0, two[1].Crop!.Right);
        Assert.Equal(50d / 106, two[0].Crop!.Right, 6);
        Assert.Equal(50d / 106, two[1].Crop!.Left, 6);
        Assert.Equal(2, proof.Issues.Count(issue => issue.Code == "PUB-DPI"));
        await Assert.ThrowsAsync<ArgumentException>(() => proof.RenderPressPdfAsync(new() { Bleed = PdfBleed.Millimeters(8) }));
        var result = await proof.RenderPressPdfAsync();
        Assert.Equal(2, result.Report.ImagePlacements);
    }
}
