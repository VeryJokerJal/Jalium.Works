using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Tests;

public class PdfWordTagTests
{
    [Fact]
    public void BuildsTheTreeInBodyOrderAndBindsContinuationPagesToTheSameTag()
    {
        var title = TextParagraph.Create("Inspection", ParagraphRole.Title);
        var body = TextParagraph.Create("A continued paragraph");
        var style = TextListStyle.Create(TextListFormat.Decimal);
        var numbering = new TextListInstance(Guid.NewGuid(), style.Id, []);
        var item = TextParagraph.Create("Read the values") with { Numbering = new(numbering.Id, 0) };
        var headingCell = TextParagraph.Create("Result");
        var table = new TextTable(Guid.NewGuid(), item.Id, [80],
            [new(Guid.NewGuid(), [new(Guid.NewGuid(), [headingCell])], Header: true)]);
        var document = new TextDocument(Guid.NewGuid(), [title, body, item], new PageSetup())
        { Tables = [table], ListStyles = [style], Lists = [numbering] };
        var plan = PdfWordTagPlan.Create(document);
        plan.Record(1, title.Id, label: false);
        plan.Record(1, body.Id, label: false);
        plan.Record(2, body.Id, label: false);
        plan.Record(2, item.Id, label: true);
        plan.Record(2, item.Id, label: false);
        plan.Record(2, headingCell.Id, label: false);

        Assert.Equal(new[] { "/H1", "/P", "/L", "/Table" }, plan.Document.Children.Select(node => node.Role));
        var pageTwo = plan.Fragments(2);
        Assert.Equal(new[] { "/P", "/Lbl", "/P", "/P" }, pageTwo.Select(node => node.Role));
        Assert.Same(plan.Fragments(1)[1], pageTwo[0]);
        Assert.Equal(2, pageTwo[0].FragmentCount);
        var list = plan.Document.Children[2];
        Assert.Equal("/Decimal", list.ListNumbering);
        var listItem = Assert.Single(list.Children);
        Assert.Equal(new[] { "/Lbl", "/LBody" }, listItem.Children.Select(node => node.Role));
        var row = Assert.Single(plan.Document.Children[3].Children);
        Assert.Equal("/TH", Assert.Single(row.Children).Role);
    }

    [Fact]
    public void RefusesToFlattenRealStructureIntoNominalAccessibility()
    {
        var heading = TextParagraph.Create("Inspection", ParagraphRole.Title);
        var jump = TextParagraph.Create("Missing ancestor", ParagraphRole.Heading) with { OutlineLevel = 3 };
        var baseDocument = new TextDocument(Guid.NewGuid(), [heading, jump], new PageSetup());
        Assert.Throws<NotSupportedException>(() => PdfWordTagPlan.Create(baseDocument));
        var noHeaders = new TextTable(Guid.NewGuid(), heading.Id, [100], [TextTableRow.Create(1)]);
        Assert.Throws<NotSupportedException>(() => PdfWordTagPlan.Create(baseDocument with { Paragraphs = [heading], Tables = [noHeaders] }));
        var photo = TextRun.FromPicture(new TextPicture(Guid.NewGuid(), Guid.NewGuid(), 20, 20));
        Assert.Throws<NotSupportedException>(() => PdfWordTagPlan.Create(baseDocument with
            { Paragraphs = [heading, new(Guid.NewGuid(), [photo])] }));
    }

    [Fact]
    public async Task UnsupportedWordLayoutLeavesAnExistingDestinationIntact()
    {
        var document = new TextDocument(Guid.NewGuid(), [TextParagraph.Create("Level 3 only", ParagraphRole.Heading) with { OutlineLevel = 3 }], new PageSetup());
        var directory = Directory.CreateTempSubdirectory("works-tagged-test-");
        try
        {
            string path = Path.Combine(directory.FullName, "target.pdf");
            await File.WriteAllTextAsync(path, "existing output");
            await Assert.ThrowsAsync<NotSupportedException>(() => DocumentOutput.ExportTaggedPdfAsync(new(0, document), "Example", path,
                "en-US", new PdfValidationOptions("unused.jar"), overwrite: true));
            Assert.Equal("existing output", await File.ReadAllTextAsync(path));
        }
        finally { directory.Delete(recursive: true); }
    }
}
