using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordBibliographyTests
{
    private static readonly XNamespace B = TextBibliography.Namespace;
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    [Fact]
    public async Task CitationsReuseOneSourceAndRefreshAtomicallyWithItsBibliography()
    {
        await using var session = await CreateDocumentAsync();
        var sources = WordSdk.GetBibliographySources(session);
        var book = Assert.Single(sources, source => source.Tag == "Chen2025");
        var citations = WordSdk.GetCitations(session);
        Assert.Equal(2, citations.Length);
        Assert.All(citations, citation => Assert.Equal(book.Tag, citation.Sources[0].Tag));
        Assert.Equal("(Chen, 2025)", citations[0].CachedResult);
        Assert.Equal("(see Chen, 2025, pp. 22-25 (revised); Avery, 2024)", citations[1].CachedResult);
        var paragraphs = WordSdk.GetDocument(session).Paragraphs;
        var chen = Assert.Single(paragraphs, paragraph => paragraph.Text.StartsWith("Chen, W. ", StringComparison.Ordinal));
        Assert.Equal("Chen, W. (2025). Page layout in practice. Ottawa: North Press.", chen.Text);
        Assert.Equal("Page layout in practice.", Assert.Single(chen.Runs, run => run.Format.Italic).Text);
        Assert.True(paragraphs.First(paragraph => paragraph.Text.StartsWith("Avery, ", StringComparison.Ordinal)).Layout!.FirstLineIndent < 0);

        var modified = book with
        {
            Tag = "chen2025",
            Authors = [new("Liu", "Wei")],
            Metadata = book.Metadata.SetItem("Year", "2026")
        };
        Assert.Equal(3, (await WordSdk.SetBibliographySourceAsync(session, modified)).ChangedFields);
        var updated = Assert.Single(WordSdk.GetBibliographySources(session), source => source.Id == book.Id);
        Assert.Equal("Chen2025", updated.Tag);
        Assert.Equal(2, WordSdk.GetBibliographySources(session).Length);
        Assert.Equal("(Liu, 2026)", WordSdk.GetCitations(session)[0].CachedResult);
        Assert.Equal(0, (await WordSdk.UpdateFieldsAsync(session)).ChangedFields);
        await Assert.ThrowsAsync<InvalidOperationException>(() => WordSdk.RemoveBibliographySourceAsync(session, book.Tag));
        Assert.True(session.Undo());
        Assert.Equal("(Chen, 2025)", WordSdk.GetCitations(session)[0].CachedResult);
        Assert.Equal("2025", Assert.Single(WordSdk.GetBibliographySources(session), source => source.Id == book.Id).Metadata["Year"]);
    }

    [Fact]
    public async Task NativeCitationControlsAndTheBibliographySurviveDocxAndJwork()
    {
        await using var session = await CreateDocumentAsync();
        foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Works })
        {
            using var bytes = new MemoryStream();
            await session.SaveCopyAsync(bytes, format);
            if (format == EngineFormat.Docx)
            {
                Validate(bytes);
                using var package = new ZipArchive(bytes, ZipArchiveMode.Read, leaveOpen: true);
                var xml = Read(package, "word/document.xml");
                Assert.Equal(2, xml.Descendants(W + "citation").Count());
                Assert.All(xml.Descendants(W + "instrText").Where(instruction => TextBibliography.IsCitation(instruction.Value)), node =>
                    Assert.Equal(W + "sdtContent", node.Parent!.Parent!.Name));
                var native = Read(package, "customXml/item1.xml");
                Assert.Equal(@"\APASixthEditionOfficeOnline.xsl", (string?)native.Root!.Attribute("SelectedStyle"));
                Assert.Equal(2, native.Descendants(B + "Source").Count());
            }
            bytes.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(bytes, new WorksOpenOptions("bibliography" + DocumentStore.Extension(format)));
            Assert.DoesNotContain(reopened.Compatibility, notice => notice.Code is "DOC-FIELD" or "DOC-SDT");
            Assert.Equal(WordSdk.GetCitations(session).Select(citation => citation.Id), WordSdk.GetCitations(reopened).Select(citation => citation.Id));
            var bibliography = Assert.Single(WordSdk.GetFields(reopened), field => field.ResultEnd is not null);
            Assert.Contains("Avery, M. (2024). Reading at scale.", bibliography.CachedResult);
            Assert.Contains("Chen, W. (2025). Page layout in practice.", bibliography.CachedResult);
            Assert.Equal(0, (await WordSdk.UpdateFieldsAsync(reopened)).ChangedFields);
        }
    }

    [Fact]
    public async Task SourceEditsAndCitationCachesCanBePatchedInTheOriginalOfficePackage()
    {
        await using var authored = await CreateDocumentAsync();
        using var original = new MemoryStream();
        await authored.SaveCopyAsync(original, EngineFormat.Docx);
        original.Position = 0;
        await using var session = await WordSdk.OpenAsync(original, new WorksOpenOptions("source.docx"));
        var book = WordSdk.GetBibliographySources(session)[0];
        var citations = WordSdk.GetCitations(session);
        var position = citations[0].Position;
        Assert.Equal(1, (await WordSdk.SetCitationAsync(session, position, [new(book.Tag) { Pages = "42" }], citations[0].Id)).ChangedFields);
        await WordSdk.SetBibliographySourceAsync(session, book with { Title = "Revised title", Metadata = book.Metadata.SetItem("Year", "2027") });
        var preview = session.PreviewSave(EngineFormat.Docx);
        Assert.Contains(preview.Notices, notice => notice.Code == "DOC-PACKAGE-PRESERVED");
        using var saved = new MemoryStream();
        await session.SaveCopyAsync(saved, EngineFormat.Docx);
        Validate(saved);
        using (var previousPackage = new ZipArchive(original, ZipArchiveMode.Read, leaveOpen: true))
        using (var updatedPackage = new ZipArchive(saved, ZipArchiveMode.Read, leaveOpen: true))
        {
            foreach (string part in new[] { "word/styles.xml", "word/_rels/document.xml.rels", "customXml/itemProps1.xml" })
                Assert.True(XNode.DeepEquals(Read(previousPackage, part), Read(updatedPackage, part)), part);
            Assert.Contains(Read(updatedPackage, "customXml/item1.xml").Descendants(B + "Title"), node => node.Value == "Revised title");
        }
        saved.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(saved, new WorksOpenOptions("saved.docx"));
        Assert.Equal("(Chen, 2027, p. 42)", WordSdk.GetCitations(reopened)[0].CachedResult);
        Assert.Contains("Revised title", Assert.Single(WordSdk.GetFields(reopened), field => field.ResultEnd is not null).CachedResult);
        Assert.Equal(0, (await WordSdk.UpdateFieldsAsync(reopened)).ChangedFields);
    }

    [Fact]
    public async Task FirstSourceAndCitationsCanBeAddedToAnExistingPackage()
    {
        var paragraph = TextParagraph.Create("Before and after");
        using var original = new MemoryStream();
        await using (var seed = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], new())))
            await seed.SaveCopyAsync(original, EngineFormat.Docx);
        original.Position = 0;
        await using var session = await WordSdk.OpenAsync(original, new WorksOpenOptions("original.docx"));
        var book = Book("Chen2025", "Page layout in practice", "Chen", "Wei", "2025");
        await WordSdk.SetBibliographySourceAsync(session, book);
        await WordSdk.SetCitationAsync(session, new(paragraph.Id, "Before".Length), [new("chen2025")]);
        await WordSdk.SetCitationAsync(session, new(paragraph.Id, WordSdk.GetDocument(session).Paragraphs[0].Text.Length), [new(book.Tag)]);
        Assert.Contains(session.PreviewSave(EngineFormat.Docx).Notices, notice => notice.Code == "DOC-PACKAGE-PRESERVED");
        using var edited = new MemoryStream();
        await session.SaveCopyAsync(edited, EngineFormat.Docx);
        Validate(edited);
        edited.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(edited, new WorksOpenOptions("edited.docx"));
        Assert.Equal("Before(Chen, 2025) and after(Chen, 2025)", WordSdk.GetDocument(reopened).Paragraphs[0].Text);
        Assert.Equal(book.Tag, Assert.Single(WordSdk.GetBibliographySources(reopened)).Tag);
        Assert.All(WordSdk.GetCitations(reopened), citation => Assert.Equal(book.Tag, citation.Sources.Single().Tag));
    }

    [Fact]
    public async Task UnsupportedStylesAndOpaqueSourceDataRemainAttached()
    {
        await using var session = await CreateDocumentAsync();
        var model = WordSdk.GetDocument(session);
        var item = Assert.Single(model.CustomXmlItems);
        var xml = XElement.Parse(item.Xml);
        xml.SetAttributeValue("SelectedStyle", @"\UniversityStyle.xsl");
        xml.SetAttributeValue("StyleName", "University publications");
        XNamespace custom = "urn:sample:catalog";
        xml.Elements(B + "Source").First().Add(new XElement(custom + "catalogNumber", "AR-109"));
        await using var edited = WordSdk.FromDocument(model with { CustomXmlItems = [item with { Xml = xml.ToString() }] });
        Assert.Null(WordSdk.GetBibliographyStyle(edited).BuiltIn);
        Assert.Equal("University publications", WordSdk.GetBibliographyStyle(edited).Name);
        Assert.Equal(0, (await WordSdk.UpdateFieldsAsync(edited)).ChangedFields);
        var book = WordSdk.GetBibliographySources(edited)[0];
        Assert.Equal(0, (await WordSdk.SetBibliographySourceAsync(edited, book with { Title = "Catalog title" })).ChangedFields);
        using var copy = new MemoryStream();
        await edited.SaveCopyAsync(copy, EngineFormat.Works);
        copy.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(copy, new WorksOpenOptions("custom.jwork"));
        var native = XElement.Parse(Assert.Single(WordSdk.GetDocument(reopened).CustomXmlItems).Xml);
        Assert.Equal(@"\UniversityStyle.xsl", (string?)native.Attribute("SelectedStyle"));
        Assert.Equal("AR-109", native.Descendants(custom + "catalogNumber").Single().Value);
        Assert.Equal("(Chen, 2025)", WordSdk.GetCitations(reopened)[0].CachedResult);
        Assert.Contains("Page layout in practice", Assert.Single(WordSdk.GetFields(reopened), field => field.ResultEnd is not null).CachedResult);
    }

    [Fact]
    public async Task NumberedCitationsAndSourceFilteredBibliographiesUseStableDocumentOrder()
    {
        await using var session = await CreateDocumentAsync();
        await WordSdk.SetBibliographyStyleAsync(session, WordBibliographyStyle.Ieee);
        Assert.Equal(new[] { "[1]", "[1, pp. 22-25, 2]" }, WordSdk.GetCitations(session).Select(citation => citation.CachedResult));
        var document = WordSdk.GetDocument(session);
        await WordSdk.InsertBibliographyAsync(session, document.Paragraphs[^1].Id, tags: ["Avery2024"]);
        var bibliography = WordSdk.GetFields(session).Last(field => field.ResultEnd is not null);
        Assert.StartsWith("[2]\tM. Avery, Reading at scale", bibliography.CachedResult);
        Assert.DoesNotContain("Chen", bibliography.CachedResult);
        Assert.Equal(0, (await WordSdk.UpdateFieldsAsync(session)).ChangedFields);
    }

    private static async Task<WorksSession> CreateDocumentAsync()
    {
        var first = TextParagraph.Create("First citation: ");
        var second = TextParagraph.Create("Second citation: ");
        var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [first, second], new()));
        try
        {
            await WordSdk.SetBibliographySourceAsync(session, Book("Chen2025", "Page layout in practice", "Chen", "Wei", "2025"));
            await WordSdk.SetBibliographySourceAsync(session, Book("Avery2024", "Reading at scale", "Avery", "Mina", "2024"));
            await WordSdk.SetCitationAsync(session, new(first.Id, first.Text.Length), [new("Chen2025")]);
            await WordSdk.SetCitationAsync(session, new(second.Id, second.Text.Length),
                [new("Chen2025") { Pages = "22-25", Prefix = "see ", Suffix = " (revised)" }, new("Avery2024")]);
            await WordSdk.InsertBibliographyAsync(session, second.Id, "References");
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    private static WordBibliographySource Book(string tag, string title, string surname, string given, string year) => new(tag, title)
    {
        Authors = [new(surname, given)],
        Metadata = ImmutableDictionary<string, string>.Empty.Add("Year", year).Add("Publisher", "North Press").Add("City", "Ottawa")
    };

    private static void Validate(MemoryStream bytes)
    {
        using var file = WordprocessingDocument.Open(new MemoryStream(bytes.ToArray()), false);
        Assert.Empty(new OpenXmlValidator().Validate(file));
    }

    private static XDocument Read(ZipArchive package, string name)
    {
        var entry = package.GetEntry(name);
        Assert.NotNull(entry);
        using var stream = entry.Open();
        return XDocument.Load(stream);
    }
}
