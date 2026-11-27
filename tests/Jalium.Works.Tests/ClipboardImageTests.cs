using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class ClipboardImageTests
{
    [Fact]
    public void PaddedBgraKeepsColorAndStraightAlphaInTheVersionedImage()
    {
        var image = Sample();
        var decoded = RasterAssetDecoder.Decode(image.Asset);
        Assert.Equal(2, decoded.Width);
        Assert.Equal(2, decoded.Height);
        Assert.True(decoded.HasAlpha);
        Assert.Equal(new byte[] { 19, 11, 3, 128, 23, 17, 7, 255, 39, 31, 13, 64, 91, 41, 21, 0 }, decoded.Pixels);
        var roundTrip = WorksClipboard.DecodeImage(WorksClipboard.EncodeImage(image));
        AssertImage(image, roundTrip);
        Assert.Throws<ArgumentException>(() => WorksClipboard.ReadBgra32(new byte[7], 2, 1, 8));
        Assert.Throws<ArgumentException>(() => WorksClipboard.ReadBgra32(new byte[16], 2, 2, 7));
        Assert.Throws<InvalidDataException>(() => WorksClipboard.EncodeImage(image with { Asset = image.Asset with { Id = Guid.NewGuid() } }));
        Assert.Throws<InvalidDataException>(() => WorksClipboard.DecodeImage("{\"Asset\":null}"u8));
    }

    [Fact]
    public async Task WordInlinePictureBatchKeepsUtf16PlacementAndNativeDocxParts()
    {
        var document = (TextDocument)DocumentFactory.Create(DocumentKind.Text);
        var paragraph = document.Paragraphs[0] with { Runs = [new("中文𠮷完成")] };
        await using var word = WordSdk.FromDocument(document with { Paragraphs = [paragraph] });
        var pictures = new[] { Sample(), Jpeg() }.ToImmutableArray();
        Assert.Throws<ArgumentOutOfRangeException>(() => WordSdk.PasteImages(word, new(paragraph.Id, 3), pictures));
        var edit = WordSdk.PasteImages(word, new(paragraph.Id, 4), pictures);
        Assert.Equal(1, edit.Revision);
        var wordBody = WordSdk.GetDocument(word).Paragraphs[0];
        Assert.Equal("中文𠮷", wordBody.Runs.First().Text);
        Assert.Equal("完成", wordBody.Runs.Last().Text);
        Assert.Equal(pictures.Select(picture => picture.Asset.Id), wordBody.Runs.Where(run => run.Picture is not null).Select(run => run.Picture!.AssetId));

        using var output = new MemoryStream();
        await word.SaveCopyAsync(output, Format.Docx);
        output.Position = 0;
        await using var file = await WordSdk.OpenAsync(output, new("pictures.docx"));
        var reopened = WordSdk.GetDocument(file);
        var runs = reopened.Paragraphs[0].Runs.Select(run => run.Picture).OfType<TextPicture>().ToArray();
        Assert.Equal(2, runs.Length);
        for (int index = 0; index < runs.Length; index++)
        {
            var model = runs[index];
            AssertImage(pictures[index], new(reopened.Assets[model.AssetId], model.AlternateText, model.Crop, model.Rotation));
        }
        Assert.True(word.Undo());
        Assert.Empty(WordSdk.GetDocument(word).Assets);
        Assert.Equal(paragraph.Text, WordSdk.GetDocument(word).Paragraphs[0].Text);
    }

    [Fact]
    public async Task ExcelPastesEditableDrawingsWithoutEditingExistingCells()
    {
        var anchor = new CellAddress(4, 6);
        var sheet = Worksheet.Create("来源") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(anchor, new("=2+3")),
            ManuallyHiddenRows = [7]
        };
        await using var excel = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var source = Sample();
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.PasteImages(excel, sheet.Id, new(7, 6), [source]));
        Assert.Equal(0, excel.GetSnapshot().Revision);
        Assert.Equal(1, ExcelSdk.PasteImages(excel, sheet.Id, anchor, [source]).Revision);
        Assert.Equal("=2+3", ExcelSdk.GetDocument(excel).Sheets[0].Cells[anchor].Input);
        using var output = new MemoryStream();
        await excel.SaveCopyAsync(output, Format.Xlsx);
        output.Position = 0;
        await using var file = await ExcelSdk.OpenAsync(output, new("pictures.xlsx"));
        var picture = Assert.Single(ExcelSdk.GetDrawings(file, sheet.Id));
        Assert.Equal(anchor, picture.Anchor.From.Cell);
        Assert.Equal(WorksheetChartAnchorKind.OneCell, picture.Anchor.Kind);
        AssertImage(source, new(picture.Picture!, picture.AlternateText!, picture.Crop, picture.Rotation));
        Assert.True(excel.Undo());
        Assert.Empty(ExcelSdk.GetDrawings(excel, sheet.Id));
    }

    [Fact]
    public async Task PowerPointPastesImagesAtomicallyAndPreservesPptxPictureProperties()
    {
        await using var deck = PowerPointSdk.Create();
        var slide = PowerPointSdk.GetDocument(deck).Slides[0];
        var images = new[] { Jpeg(), Sample() }.ToImmutableArray();
        var stale = deck.GetSnapshot().Revision;
        var edited = PowerPointSdk.PasteImages(deck, slide.Id, images);
        Assert.Equal(1, edited.Revision);
        Assert.Equal("REVISION_CONFLICT", Assert.Throws<WorksSdkException>(() =>
            PowerPointSdk.PasteImages(deck, slide.Id, images, revision: stale)).Diagnostic.Code);
        var objects = PowerPointSdk.GetDocument(deck).Slides[0].Objects;
        Assert.True(objects[0].Bounds.X < objects[1].Bounds.X);
        Assert.True(objects[0].Bounds.X + objects[0].Bounds.Width < objects[1].Bounds.X);
        using var output = new MemoryStream();
        await deck.SaveCopyAsync(output, Format.Pptx);
        output.Position = 0;
        await using var file = await PowerPointSdk.OpenAsync(output, new("pictures.pptx"));
        var reopened = PowerPointSdk.GetDocument(file);
        Assert.Equal(2, reopened.Slides[0].Objects.Length);
        for (int index = 0; index < reopened.Slides[0].Objects.Length; index++)
        {
            var item = reopened.Slides[0].Objects[index];
            Assert.Equal(SlideObjectKind.Image, item.Kind);
            AssertImage(images[index], new(reopened.Assets[item.AssetId!.Value], item.AlternateText, item.Crop, item.Rotation));
        }
        Assert.True(deck.Undo());
        Assert.Empty(PowerPointSdk.GetDocument(deck).Slides[0].Objects);
        Assert.Empty(PowerPointSdk.GetDocument(deck).Assets);
    }

    private static WorksClipboardImage Sample() => WorksClipboard.ReadBgra32(
        [3, 11, 19, 128, 7, 17, 23, 255, 200, 201, 202, 203, 13, 31, 39, 64, 21, 41, 91, 0],
        2, 2, 12, "半透明图片") with { Crop = new(.125, 0, .25, 0), Rotation = 90 };

    private static WorksClipboardImage Jpeg() => WorksClipboard.ReadImage(Convert.FromBase64String(NativeRasterDecoderTests.ProgressiveRgb), "JPEG 原图");

    private static void AssertImage(WorksClipboardImage expected, WorksClipboardImage actual)
    {
        Assert.Equal(expected.Asset.Id, actual.Asset.Id);
        Assert.Equal(expected.Asset.Format, actual.Asset.Format);
        Assert.True(expected.Asset.Bytes.AsSpan().SequenceEqual(actual.Asset.Bytes.AsSpan()));
        Assert.Equal(expected.AlternateText, actual.AlternateText);
        Assert.Equal(expected.Crop, actual.Crop);
        Assert.Equal(expected.Rotation, actual.Rotation);
    }
}
