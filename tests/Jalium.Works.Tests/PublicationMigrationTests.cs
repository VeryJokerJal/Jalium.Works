using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Publisher;
using Jalium.Works.Sdk;
using static System.Buffers.Binary.BinaryPrimitives;
using static Jalium.Works.Tests.PublicationBinaryFixture;

namespace Jalium.Works.Tests;

public class PublicationMigrationTests
{
    [Fact]
    public async Task SourceThumbnailAndRebuiltPagesNeverSubstituteForEachOther()
    {
        var bytes = Build(active: true);
        var before = bytes.ToArray();
        var plan = PublisherSdk.PreviewMigration(bytes);
        Assert.Equal(PublicationImportFormat.OfficeArt2C, plan.Format);
        Assert.True(plan.CanExport);
        Assert.True(plan.RequiresConfirmation);
        Assert.Equal(1, plan.PageCount);
        Assert.Equal(1, plan.TextBoxCount);
        Assert.Equal(1, plan.PictureCount);
        var thumbnail = Assert.IsType<RasterAsset>(plan.OriginalThumbnail);
        var data = RasterAssetDecoder.Decode(thumbnail);
        Assert.Equal(2, data.Width);
        Assert.Equal(2, data.Height);
        Assert.Equal(new byte[] { 255, 0, 0, 255, 255, 255, 255, 255, 0, 0, 255, 255, 0, 255, 0, 255 }, data.Pixels);
        Assert.Contains(plan.Issues, item => item.Code == "PUB-STORAGE");
        Assert.Contains(plan.Issues, item => item is { Code: "PUB-UNSUPPORTED", Location: "对象 5", Page: 1 });
        Assert.Contains(plan.Issues, item => item is { Code: "PUB-HIDDEN", Location: "对象 6" });
        Assert.DoesNotContain(Title, plan.GetReport());
        Assert.DoesNotContain(Private, plan.GetReport());
        Assert.DoesNotContain("inert", plan.GetReport());
        Assert.Throws<InvalidOperationException>(() => plan.CreatePresentation());
        Assert.Throws<InvalidOperationException>(() => plan.CreateEditableCopy());
        await Assert.ThrowsAsync<InvalidOperationException>(() => plan.RenderPdfAsync());
        var copy = plan.CreatePresentation(acceptLoss: true);
        Assert.Null(copy.VbaProject);
        Assert.NotEqual(copy.Id, plan.CreatePresentation(acceptLoss: true).Id);
        Assert.Equal(120, copy.Width * 25.4 / 72, 4);
        Assert.Equal(160, copy.Height * 25.4 / 72, 4);
        var objects = Assert.Single(copy.Slides).Objects;
        Assert.Equal(2, objects.Length);
        Assert.Equal(Title, objects[0].Text);
        Assert.Equal(10, objects[0].Bounds.X * 25.4 / 72, 4);
        Assert.Equal(15, objects[0].Bounds.Y * 25.4 / 72, 4);
        Assert.DoesNotContain(thumbnail.Id, copy.Assets.Keys);
        Assert.Equal(1, Assert.Single(copy.Assets).Value.PixelWidth);
        using var png = new MemoryStream();
        await plan.RenderPreviewAsync(png);
        Assert.True(RasterAsset.Read(png.ToArray()).PixelWidth > 300);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => plan.RenderPreviewAsync(png, 2));
        var pdf = await plan.RenderPdfAsync(acceptLoss: true);
        Assert.Equal(1, pdf.Pdf.PageCount);
        Assert.True(pdf.Pdf.Bytes.AsSpan().StartsWith("%PDF"u8));
        Assert.Equal(before, bytes);
    }

    [Fact]
    public async Task PolygonOnlyWmfBecomesCleanVectorWithRasterPreviewAndRoundTrips()
    {
        var plan = PublisherSdk.PreviewMigration(Build(Picture.Wmf));
        var deck = plan.CreatePresentation(true);
        Assert.Single(deck.Assets);
        var vector = Assert.Single(deck.VisualAssets).Value;
        Assert.Equal(SlideVisualKind.Svg, vector.Kind);
        var picture = Assert.Single(deck.Slides.Single().Objects, item => item.Kind == SlideObjectKind.Image);
        Assert.Equal(vector.Id, picture.Visual?.AssetId);
        Assert.Equal(deck.Assets.Single().Key, picture.AssetId);
        var xml = System.Text.Encoding.UTF8.GetString(vector.Bytes.AsSpan());
        Assert.Contains("polygon", xml);
        Assert.Contains("#306020", xml);
        await using var copy = plan.CreateEditableCopy(true);
        using var stream = new MemoryStream();
        await copy.SaveCopyAsync(stream, Jalium.Works.Engine.DocumentFormat.Pptx);
        stream.Position = 0;
        await using var reopened = await WorksSdk.OpenAsync(stream, new("import.pptx"));
        var saved = Assert.IsType<PresentationDocument>(reopened.GetSnapshot().Document);
        Assert.Single(saved.VisualAssets);
        Assert.Contains(saved.Slides[0].Objects, shape => shape.Text == Title);
        Assert.DoesNotContain(saved.Slides[0].Objects, shape => shape.Text.Contains(Private));
    }

    [Theory]
    [InlineData((int)Picture.Unsupported)]
    [InlineData((int)Picture.Corrupt)]
    public void UnsupportedPicturesLeaveExplicitLossAndRetainOnlyOriginalThumbnail(int picture)
    {
        var result = PublisherSdk.PreviewMigration(Build((Picture)picture));
        Assert.NotNull(result.OriginalThumbnail);
        Assert.Contains(result.Issues, item => item is { Code: "PUB-IMAGE", Location: "对象 4", Page: 1 });
        Assert.Empty(result.CreatePresentation(true).Assets);
        Assert.Equal(0, result.PictureCount);
        Assert.Equal(1, result.TextBoxCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void BrokenStoryDataNeverSilentlyBindsToAnotherBox(int kind)
    {
        var plan = PublisherSdk.PreviewMigration(Build(alterQuill: data =>
        {
            switch (kind)
            {
                case 0: WriteInt32LittleEndian(data.AsSpan(28), 24); break;
                case 1: WriteInt32LittleEndian(data.AsSpan(48), 32); break;
                case 2: WriteInt32LittleEndian(data.AsSpan(52), 123456); break;
                case 3: WriteInt32LittleEndian(data.AsSpan(data.Length - 4), 12); break;
                case 4: WriteUInt16LittleEndian(data.AsSpan(512), 0xD800); break;
            }
        }));
        Assert.Contains(plan.Issues, item => item.Code == "PUB-QUILL");
        Assert.NotNull(plan.OriginalThumbnail);
        Assert.Equal(0, plan.TextBoxCount);
        Assert.Single(plan.CreatePresentation(true).Assets);
    }

    [Fact]
    public void UnrecognizedOrProtectedSourcesCannotCreateACopyEvenWithConsent()
    {
        var older = PublisherSdk.PreviewMigration(Build(version: 0x19));
        Assert.NotNull(older.OriginalThumbnail);
        Assert.Equal(PublicationImportFormat.Unrecognized, older.Format);
        var protectedPlan = PublisherSdk.PreviewMigration(Build(protectedFile: true));
        Assert.Null(protectedPlan.OriginalThumbnail);
        Assert.Contains(protectedPlan.Issues, issue => issue.Code == "PUB-PROTECTED");
        foreach (var result in new[] { older, protectedPlan, PublisherSdk.PreviewMigration("other"u8.ToArray()),
                     PublisherSdk.PreviewMigration(Build(alterLayout: data => data[8]++)),
                     PublisherSdk.PreviewMigration(Build().AsMemory(0, 640)) })
        {
            Assert.False(result.CanExport);
            Assert.Contains(result.Issues, item => item.Severity == PublicationImportSeverity.Blocked);
            Assert.Throws<InvalidOperationException>(() => result.CreatePresentation(true));
            Assert.Throws<InvalidOperationException>(() => result.CreateEditableCopy(true));
        }
    }

    [Fact]
    public void InvalidThumbnailIsDroppedAndOlderVersionsWarnAboutUnpositionedText()
    {
        var result = PublisherSdk.PreviewMigration(Build(version: 0x22, alterSummary: data => data[44] = 1));
        Assert.Null(result.OriginalThumbnail);
        Assert.Equal(PublicationImportFormat.Legacy22, result.Format);
        Assert.Equal(0, result.PictureCount);
        Assert.Contains(result.Issues, item => item.Code == "PUB-PREVIEW");
        Assert.Contains(result.Issues, item => item.Code == "PUB-ORDER");
        Assert.Contains(result.Issues, item => item.Code == "PUB-LEGACY");
        Assert.True(result.RequiresConfirmation);
        Assert.Contains(Title + "\n\n" + Private, result.CreatePresentation(true).Slides[0].Objects[0].Text);
    }

    [Fact]
    public async Task MergedCellsFollowIndexedStoryOffsetsAndRoundTrip()
    {
        var result = PublisherSdk.PreviewMigration(Build(layout: Layout.Table));
        Assert.Equal(1, result.TableCount);
        Assert.Contains(result.Issues, issue => issue is { Code: "PUB-TABLE", Page: 1 });
        Assert.DoesNotContain(result.Issues, issue => issue is { Code: "PUB-UNASSIGNED", Location: "正文 40" });
        Assert.DoesNotContain("春分", result.GetReport());
        using var stream = new MemoryStream();
        await using var session = result.CreateEditableCopy(true);
        await session.SaveCopyAsync(stream, Jalium.Works.Engine.DocumentFormat.Pptx);
        stream.Position = 0;
        await using var reopened = await WorksSdk.OpenAsync(stream, new("table.pptx"));
        foreach (var deck in new[] { result.CreatePresentation(true), (PresentationDocument)reopened.GetSnapshot().Document })
        {
            var table = Assert.Single(deck.Slides[0].Objects, item => item.Table is not null).Table!;
            Assert.Equal(new SlideTableRange(0, 0, 0, 1), Assert.Single(table.Merges));
            Assert.Equal("四季\n展期", table.Rows[0].Cells[0].Text);
            Assert.Equal("春分", table.Rows[1].Cells[0].Text);
            Assert.Equal("0042", table.Rows[1].Cells[1].Text);
            Assert.Equal(1.5, table.ColumnWidths[0] / table.ColumnWidths[1], 4);
        }
        var pdf = await result.RenderPdfAsync(true);
        Assert.Equal(1, pdf.Pdf.PageCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AmbiguousTableBoundariesExcludeTheCellsAndKeepThePage(bool overlap)
    {
        byte[] source = overlap ? Build(layout: Layout.Overlap) :
            Build(layout: Layout.Table, alterQuill: data => WriteInt32LittleEndian(data.AsSpan(data.Length - 8), 7));
        var result = PublisherSdk.PreviewMigration(source);
        Assert.Equal(0, result.TableCount);
        Assert.Contains(result.Omitted, issue => issue is { Code: "PUB-UNSUPPORTED", Location: "对象 5" });
        Assert.Contains(result.Omitted, issue => issue is { Code: "PUB-UNASSIGNED", Location: "正文 40" });
        var objects = Assert.Single(result.CreatePresentation(true).Slides).Objects;
        Assert.Contains(objects, item => item.Text == Title);
        Assert.DoesNotContain(objects, item => item.Text.Contains("春分"));
    }

    [Fact]
    public void UnsupportedObjectCanCarryAnInertPreviewWithoutLeakingToTheOutput()
    {
        var plan = PublisherSdk.PreviewMigration(Build(Picture.Wmf, layout: Layout.PreviewOnly));
        var preview = Assert.Single(plan.Omitted, issue => issue.Preview is not null);
        Assert.Equal("对象 5", preview.Location);
        Assert.Equal("PUB-UNSUPPORTED", preview.Code);
        Assert.True(RasterAssetDecoder.Decode(preview.Preview!).Width > 1);
        Assert.DoesNotContain(plan.Issues, issue => issue.Code == "PUB-HIDDEN" && issue.Preview is not null);
        Assert.Contains("内嵌图", plan.GetReport());
        Assert.Empty(plan.CreatePresentation(true).Assets);
        Assert.Empty(plan.CreatePresentation(true).VisualAssets);
    }

    [Fact]
    public void SequentialRecoveryLocatesTheActualPageContainingTheNextStory()
    {
        var result = PublisherSdk.PreviewMigration(Build(version: 0x22, text: string.Concat(Enumerable.Repeat("甲乙丙丁。\n", 90))));
        Assert.True(result.PageCount > 1);
        var item = Assert.Single(result.Issues, issue => issue is { Code: "PUB-TEXT", Location: "正文 30" });
        var deck = result.CreatePresentation(true);
        Assert.True(item.Page > 1);
        Assert.Contains(Private, deck.Slides[item.Page!.Value - 1].Objects[0].Text);
    }

    [Fact]
    public void GroupCoordinatesAreMappedFromTheParentOnce()
    {
        var review = PublisherSdk.PreviewMigration(Build(layout: Layout.Group));
        var item = review.CreatePresentation(true).Slides.Single().Objects.Single(shape => shape.Text == Title);
        Assert.Equal(20, item.Bounds.X * 25.4 / 72, 4);
        Assert.Equal(80, item.Bounds.Width * 25.4 / 72, 4);
        Assert.Contains(review.Issues, issue => issue is { Code: "PUB-GROUP", Page: 1 });
        Assert.DoesNotContain(review.Issues, issue => issue.Code == "PUB-DETACHED");
    }

    [Theory]
    [InlineData((int)Layout.Linked)]
    [InlineData((int)Layout.Broken)]
    public void ColumnsRequireReciprocalLinksAndNeverDuplicateAStory(int value)
    {
        var layout = (Layout)value;
        string text = string.Concat(Enumerable.Repeat("潮水从北岸涌来。", 24));
        var review = PublisherSdk.PreviewMigration(Build(text: text, layout: layout));
        var deck = review.CreatePresentation(true);
        var parts = deck.Slides.SelectMany(page => page.Objects).Where(item => item.Kind == SlideObjectKind.Text).ToArray();
        Assert.Equal(text, string.Concat(parts.Select(item => item.Text)));
        if (layout == Layout.Linked)
        {
            Assert.Single(deck.Slides);
            Assert.Equal(2, parts.Length);
            Assert.True(parts[1].Bounds.X > parts[0].Bounds.X);
            Assert.Equal(2, review.Issues.Count(issue => issue.Code == "PUB-COLUMNS"));
        }
        else
        {
            Assert.Contains(review.Issues, issue => issue.Code == "PUB-LINK");
            Assert.DoesNotContain(review.Issues, issue => issue.Code == "PUB-COLUMNS");
        }
    }

    [Fact]
    public void ReflowAcrossThePictureKeepsAllCharactersInNonIntersectingFrames()
    {
        string text = string.Concat(Enumerable.Repeat("南岸的回声和潮汐。", 33));
        var review = PublisherSdk.PreviewMigration(Build(text: text, layout: Layout.Wrap));
        var page = Assert.Single(review.CreatePresentation(true).Slides);
        var photo = page.Objects.Single(item => item.Kind == SlideObjectKind.Image).Bounds;
        var frames = page.Objects.Where(item => item.Kind == SlideObjectKind.Text).ToArray();
        Assert.Contains(review.Issues, issue => issue.Code == "PUB-WRAP");
        Assert.True(frames.Length > 1);
        Assert.Equal(text, string.Concat(frames.Select(item => item.Text)));
        Assert.All(frames, item =>
        {
            var r = item.Bounds;
            Assert.True(r.X + r.Width <= photo.X || r.X >= photo.X + photo.Width ||
                r.Y + r.Height <= photo.Y || r.Y >= photo.Y + photo.Height);
        });
    }

    [Fact]
    public async Task ReportAndFileOperationsHonorCancellationAndNeverOverwrite()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => PublisherSdk.PreviewMigration(Build(), cancel.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PublisherSdk.PreviewMigrationAsync("not-a-file.pub", cancel.Token));
        await Assert.ThrowsAsync<ArgumentException>(() => PublisherSdk.PreviewMigrationAsync("new.jpub"));
        var path = Path.Combine(Path.GetTempPath(), "works-publication-" + Guid.NewGuid().ToString("N") + ".pub");
        string report = Path.ChangeExtension(path, ".txt");
        try
        {
            byte[] input = Build();
            await File.WriteAllBytesAsync(path, input);
            var plan = await PublisherSdk.PreviewMigrationAsync(path);
            await Assert.ThrowsAsync<ArgumentException>(() => plan.SaveReportAsync(path));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => plan.SaveReportAsync(report, cancel.Token));
            Assert.False(File.Exists(report));
            await plan.SaveReportAsync(report);
            await Assert.ThrowsAsync<IOException>(() => plan.SaveReportAsync(report));
            Assert.Equal(plan.GetReport(), await File.ReadAllTextAsync(report));
            Assert.Equal(input, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            File.Delete(path);
            File.Delete(report);
        }
    }
}
