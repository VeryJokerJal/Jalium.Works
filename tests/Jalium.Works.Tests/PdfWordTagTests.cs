using System.Collections.Immutable;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace Jalium.Works.Tests;

public class PdfWordTagTests
{
    [Fact]
    public void ManagedWriterKeepsResourceBytesAndBindsEveryMarkedFormToItsPageAndParent()
    {
        var paragraph = TextParagraph.Create("One semantic paragraph continues");
        var plan = PdfWordTagPlan.Create(new TextDocument(Guid.NewGuid(), [paragraph], new()));
        plan.Record(1, paragraph.Id, label: false);
        plan.Record(2, paragraph.Id, label: false);
        var source = LayeredPages();
        const string title = "Review <设备> & access";
        byte[] bytes = PdfWordTagWriter.Write(source, plan, title, "zh-CN", default);
        Assert.True(NativePdfStructure.TryReadUnencrypted(bytes, out var geometry));
        Assert.Equal(2, geometry!.Pages.Length);
        using var original = PdfReader.Open(new MemoryStream(source), PdfDocumentOpenMode.Import);
        using var tagged = PdfReader.Open(new MemoryStream(bytes), PdfDocumentOpenMode.Import);
        var catalog = tagged.Internals.Catalog;
        Assert.Equal(title, tagged.Info.Title);
        Assert.Equal("zh-CN", catalog.Language);
        Assert.True(catalog.Elements.GetDictionary("/ViewerPreferences")!.Elements.GetBoolean("/DisplayDocTitle"));
        Assert.True(catalog.Elements.GetDictionary("/MarkInfo")!.Elements.GetBoolean("/Marked"));
        Assert.Contains("<pdfuaid:part>1</pdfuaid:part>", Encoding.UTF8.GetString(catalog.Elements.GetDictionary("/Metadata")!.Stream!.UnfilteredValue));

        var root = catalog.Elements.GetDictionary("/StructTreeRoot")!;
        Assert.Equal(2, root.Elements.GetInteger("/ParentTreeNextKey"));
        var document = root.Elements.GetDictionary("/K")!;
        var owner = document.Elements.GetArray("/K")!.Elements.GetDictionary(0)!;
        Assert.Equal("/P", owner.Elements.GetName("/S"));
        var marks = owner.Elements.GetArray("/K")!.Elements;
        var parentNumbers = root.Elements.GetDictionary("/ParentTree")!.Elements.GetArray("/Nums")!.Elements;
        Assert.Equal(2, marks.Count);
        Assert.Equal(4, parentNumbers.Count);
        for (int index = 0; index < 2; index++)
        {
            var page = tagged.Pages[index];
            var group = Form(page);
            Assert.Equal("/S", page.Elements.GetName("/Tabs"));
            Assert.False(page.Elements.ContainsKey("/StructParents"));
            Assert.Equal(index, group.Elements.GetInteger("/StructParents"));
            Assert.StartsWith("/P << /MCID 0 >> BDC\n", Encoding.ASCII.GetString(group.Stream!.UnfilteredValue));
            Assert.Contains("EMC\n/X2 Do\n/Artifact BMC", Encoding.ASCII.GetString(page.Contents.CreateSingleContent().Stream!.UnfilteredValue));
            var mark = marks.GetDictionary(index)!;
            Assert.Equal("/MCR", mark.Elements.GetName("/Type"));
            Assert.Equal(page.Reference!.ObjectID, mark.Elements.GetReference("/Pg")!.ObjectID);
            Assert.Equal(group.Reference!.ObjectID, mark.Elements.GetReference("/Stm")!.ObjectID);
            Assert.Equal(owner.Reference!.ObjectID, parentNumbers.GetArray(2 * index + 1)!.Elements.GetReference(0)!.ObjectID);
            var oldImage = Image(Form(original.Pages[index]));
            var newImage = Image(group);
            Assert.Equal(oldImage.Reference!.ObjectID, newImage.Reference!.ObjectID);
            Assert.Equal(oldImage.Stream!.Value, newImage.Stream!.Value);
        }

        static PdfDictionary Form(PdfPage page) => page.Resources.Elements.GetDictionary("/XObject")!.Elements.GetDictionary("/X2")!;
        static PdfDictionary Image(PdfDictionary form) => form.Elements.GetDictionary("/Resources")!
            .Elements.GetDictionary("/XObject")!.Elements.GetDictionary("/Image")!;
    }

    [Fact]
    public void ManagedWriterRejectsMismatchedFragmentCounts()
    {
        var paragraph = TextParagraph.Create("Plan records only the first page");
        var plan = PdfWordTagPlan.Create(new TextDocument(Guid.NewGuid(), [paragraph], new()));
        plan.Record(1, paragraph.Id, label: false);
        Assert.Throws<InvalidDataException>(() => PdfWordTagWriter.Write(LayeredPages(), plan, "Incomplete", "en-US", default));
    }

    [Fact]
    public async Task NativeExcerptOfTaggedOutputRequiresAndReportsLossOfTheDocumentTagTree()
    {
        var paragraph = TextParagraph.Create("Continuing document");
        var plan = PdfWordTagPlan.Create(new TextDocument(Guid.NewGuid(), [paragraph], new()));
        plan.Record(1, paragraph.Id, label: false);
        plan.Record(2, paragraph.Id, label: false);
        var source = new Jalium.Works.Engine.PdfDocument(Guid.NewGuid(),
            ImmutableArray.Create(PdfWordTagWriter.Write(LayeredPages(), plan, "Tagged", "en-US", default)));
        ImmutableArray<PdfPagePlacement> selection = [new(0, 2, 1)];
        var blocked = await Assert.ThrowsAsync<CompatibilityException>(() => PdfPageComposer.ComposeAsync([source], selection, "Excerpt"));
        Assert.Equal(new[] { "PDF-STRUCTURE", "PDF-XMP" }, blocked.Preview.Notices.Select(item => item.Code));
        Assert.True(NativePdfStructure.TryComposePages([source], selection, "Excerpt", out var managed, default, allowLoss: true));
        var result = await PdfPageComposer.ComposeAsync([source], selection, "Excerpt", allowLoss: true);
        Assert.True(managed!.Document.Bytes.AsSpan().SequenceEqual(result.Document.Bytes.AsSpan()));
        using var reopened = PdfReader.Open(new MemoryStream(result.Document.Bytes.ToArray()), PdfDocumentOpenMode.Import);
        Assert.False(reopened.Internals.Catalog.Elements.ContainsKey("/StructTreeRoot"));
        Assert.False(reopened.Internals.Catalog.Elements.ContainsKey("/Metadata"));
        Assert.Equal(90, reopened.Pages[0].Rotate);
    }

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

    private static byte[] LayeredPages()
    {
        using var stream = new MemoryStream();
        var output = new NativePdfObjects(stream, default);
        int root = output.Reserve(), pages = output.Reserve(), page1 = output.Reserve(), page2 = output.Reserve();
        int contents1 = output.Reserve(), contents2 = output.Reserve(), form1 = output.Reserve(), form2 = output.Reserve();
        int image = output.Reserve();
        _ = output.Reserve(); // A source object number can be free.
        output.Begin();
        output.Object(root, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        output.Object(pages, $"<< /Type /Pages /Kids [{page1} 0 R {page2} 0 R] /Count 2 /MediaBox [0 0 230 200] >>");
        output.Stream(image, "/Type /XObject /Subtype /Image /Width 1 /Height 1 /ColorSpace /DeviceRGB /BitsPerComponent 8",
            [17, 98, 153]);
        WritePage(page1, contents1, form1, 0);
        WritePage(page2, contents2, form2, 1);
        output.Finish(root, 0, allowFreeEntries: true);
        return stream.ToArray();

        void WritePage(int page, int contents, int form, int sourceParent)
        {
            output.Object(page,
                $"<< /Type /Page /Parent {pages} 0 R /Resources << /XObject << /X2 {form} 0 R >> >> /Contents {contents} 0 R /StructParents {sourceParent} >>");
            output.Stream(contents, "", "q\n30 0 0 30 25 30 cm\n/X2 Do\nQ\n"u8);
            output.Stream(form, $"/Type /XObject /Subtype /Form /BBox [0 0 1 1] /Resources << /XObject << /Image {image} 0 R >> >>", "/Image Do\n"u8);
        }
    }
}
