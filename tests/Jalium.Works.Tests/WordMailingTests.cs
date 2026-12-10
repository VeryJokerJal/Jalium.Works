using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

namespace Jalium.Works.Tests;

public sealed class WordMailingTests
{
    [Fact]
    public async Task PlacesDistinctAddressesOnTheNextSheetAndPreservesThemInDocx()
    {
        var stock = WordLabelStock.Avery5160;
        var addresses = new WordMailingAddress[]
        {
            new("First recipient\n00910 Willow Road", 2),
            new("第二位收件人\n01234 梧桐路", 3),
            new("Third recipient\n11 Creek Lane", 4)
        };
        var labels = WordSdk.CreateAddressLabels(addresses, new(stock, FirstLabel: 30,
            Offset: new WordMailingOffset(2.5, -3)));
        Assert.Equal(2, labels.PageCount);
        Assert.Equal([(1, 30), (2, 1), (2, 2)], labels.Placements.Select(placement => (placement.Page, placement.Position)));
        Assert.Equal(418, labels.Placements[0].PrintableArea.X, 4);
        Assert.Equal(687, labels.Placements[0].PrintableArea.Y, 4);

        await using var session = WordSdk.FromDocument(labels.Document);
        await AssertPrintableAreas(session, labels);
        foreach (var format in new[] { Engine.DocumentFormat.Docx, Engine.DocumentFormat.Works })
        {
            using var package = new MemoryStream();
            await session.SaveCopyAsync(package, format);
            if (format == Engine.DocumentFormat.Docx)
            {
                using var wordPackage = WordprocessingDocument.Open(new MemoryStream(package.ToArray()), false);
                Assert.Empty(new OpenXmlValidator().Validate(wordPackage));
            }
            package.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(package, new WorksOpenOptions("labels" + DocumentStore.Extension(format)));
            var document = WordSdk.GetDocument(reopened);
            Assert.Equal(addresses.SelectMany(address => address.Text.Split('\n')),
                document.Tables.SelectMany(table => table.Rows[0].Cells[0].Paragraphs.Select(paragraph => paragraph.Text)));
            await AssertPrintableAreas(reopened, labels);
        }
    }

    [Fact]
    public async Task CalibrationTilesAndEnvelopesUseTheSameFixedPageLayout()
    {
        var calibration = WordSdk.CreateLabelCalibration(new(WordLabelStock.Avery5160, Offset: new(3, -2)));
        Assert.Equal(30, calibration.Placements.Length);
        Assert.Equal((22.5, 40.0), (calibration.Placements[0].PrintableArea.X, calibration.Placements[0].PrintableArea.Y));
        await using var proof = WordSdk.FromDocument(calibration.Document);
        await AssertPrintableAreas(proof, calibration);

        var envelopes = WordSdk.CreateEnvelopes([new("First recipient\nAddress 1"), new("Second recipient\nAddress 2")],
            "Works office\nSender address", new(WordEnvelopeStock.Dl, Offset: new(-2, 4)));
        Assert.Equal(2, envelopes.PageCount);
        Assert.Equal(4, envelopes.Placements.Length);
        await using var session = WordSdk.FromDocument(envelopes.Document);
        await AssertPrintableAreas(session, envelopes);
        var preview = await WordSdk.OpenPagePreviewAsync(session);
        Assert.Equal(WordSdk.MailingPoints(220), preview.GetPageBounds(1).Width, .03);
        Assert.Equal(WordSdk.MailingPoints(110), preview.GetPageBounds(1).Height, .03);
        var print = preview.CreatePrintJob();
        Assert.Equal(2, print.SideCount);
        Assert.All(print.Sides, side =>
        {
            Assert.Equal(623.6, side.Paper.Width, 2);
            Assert.Equal(311.8, side.Paper.Height, 2);
        });
        Assert.Equal(2, (await print.RenderPdfAsync("DL envelopes")).PageCount);
    }

    [Fact]
    public void RejectsOverflowAndPreservesDataRowInTheDiagnostic()
    {
        var invalid = WordLabelStock.Avery5160 with { HorizontalPitch = 190, LabelWidth = 200 };
        Assert.Throws<InvalidDataException>(() => WordSdk.CreateRepeatedAddressLabels("Address", 1, new(invalid)));
        Assert.Throws<InvalidDataException>(() => WordSdk.CreateRepeatedAddressLabels("Address", 1,
            new(WordLabelStock.Avery5160, Offset: new(72, 0))));
        var overflow = Assert.Throws<InvalidDataException>(() => WordSdk.CreateAddressLabels(
            [new(string.Join("\n", Enumerable.Repeat("An address line", 12)), 15)], new(WordLabelStock.Avery5160)));
        Assert.Contains("15", overflow.Message);
        var narrow = WordLabelStock.FourBySix with { LabelWidth = 28 };
        Assert.Throws<InvalidDataException>(() => WordSdk.CreateRepeatedAddressLabels("W", 1, new(narrow, FontSize: 36)));
        var custom = WordLabelStock.FourBySix with { Left = 12, Top = 9, LabelWidth = 260, LabelHeight = 409 };
        var duplicate = WordSdk.CreateRepeatedAddressLabels("Same recipient", 2, new(custom, Offset: new(-3, 2)));
        Assert.Equal(2, duplicate.PageCount);
        Assert.All(duplicate.Placements, placement => Assert.Equal(15, placement.PrintableArea.X, 4));
    }

    [Fact]
    public void AddressColumnsKeepSourceOrderTextAndSourceRow()
    {
        var source = new WordMergeSource("addresses.csv", null, ["Name", "Postal", "Street"],
            [new(2, ["Alice", "00109", "3 East Road"]), new(5, ["Bob", "92816", ""])]);
        var addresses = WordSdk.GetMailingAddresses(source, ["name", "Street", "postal"]);
        Assert.Equal(new WordMailingAddress("Alice\n3 East Road\n00109", 2), addresses[0]);
        Assert.Equal(new WordMailingAddress("Bob\n92816", 5), addresses[1]);
        Assert.Throws<InvalidDataException>(() => WordSdk.GetMailingAddresses(source, ["City"]));
        Assert.Contains("5", Assert.Throws<InvalidDataException>(() => WordSdk.GetMailingAddresses(source, ["Street"])).Message);
    }

    private static async Task AssertPrintableAreas(WorksSession session, WordMailingDocument expected)
    {
        var preview = await WordSdk.OpenPagePreviewAsync(session);
        Assert.Equal(expected.PageCount, preview.PageCount);
        var document = WordSdk.GetDocument(session);
        for (int page = 1; page <= preview.PageCount; page++)
        {
            var geometry = await WordSdk.GetPageTextLayoutAsync(session, page);
            foreach (var placement in expected.Placements.Where(placement => placement.Page == page))
            foreach (var id in placement.Paragraphs)
            {
                var paragraph = Assert.Single(document.Tables.SelectMany(table => table.Rows[0].Cells[0].Paragraphs), item => item.Id == id);
                var lines = geometry.GetSelectionBounds(new(id, 0), new(id, paragraph.Text.Length));
                Assert.NotEmpty(lines);
                foreach (var line in lines)
                {
                    Assert.InRange(line.X, placement.PrintableArea.X - .01, placement.PrintableArea.Right);
                    Assert.InRange(line.Right, placement.PrintableArea.X, placement.PrintableArea.Right + .01);
                    Assert.InRange(line.Y, placement.PrintableArea.Y - .01, placement.PrintableArea.Bottom);
                    Assert.InRange(line.Bottom, placement.PrintableArea.Y, placement.PrintableArea.Bottom + .01);
                }
            }
        }
    }
}
