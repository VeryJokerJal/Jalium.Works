using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

internal static class WordBibliographyExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var first = TextParagraph.Create("See ");
        var second = TextParagraph.Create("See also ");
        await using var authored = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [first, second], new()));
        var book = new WordBibliographySource("Chen2025", "Page layout in practice")
        {
            Authors = [new("Chen", "Wei")],
            Metadata = ImmutableDictionary<string, string>.Empty.Add("Year", "2025").Add("Publisher", "North Press")
        };
        await WordSdk.SetBibliographySourceAsync(authored, book, token);
        await WordSdk.SetCitationAsync(authored, new(first.Id, first.Text.Length), [new(book.Tag)], cancellationToken: token);
        await WordSdk.SetCitationAsync(authored, new(second.Id, second.Text.Length), [new(book.Tag) { Pages = "12" }], cancellationToken: token);
        await WordSdk.InsertBibliographyAsync(authored, second.Id, "References", cancellationToken: token);

        using var office = new MemoryStream();
        await authored.SaveCopyAsync(office, DocumentFormat.Docx, cancellationToken: token);
        office.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(office, new WorksOpenOptions("citations.docx"), token);
        var retained = WordSdk.GetBibliographySources(reopened).Single();
        var update = await WordSdk.SetBibliographySourceAsync(reopened, retained with { Metadata = retained.Metadata.SetItem("Year", "2026") }, token);
        if (update.ChangedFields != 3 || !reopened.PreviewSave(DocumentFormat.Docx).Notices.Any(notice => notice.Code == "DOC-PACKAGE-PRESERVED"))
            throw new InvalidDataException("The shared Word bibliography source did not refresh its native fields.");

        using var native = new MemoryStream();
        await reopened.SaveCopyAsync(native, DocumentFormat.Works, cancellationToken: token);
        native.Position = 0;
        await using var restored = await WordSdk.OpenAsync(native, new WorksOpenOptions("citations.jwork"), token);
        if (!WordSdk.GetCitations(restored).Select(citation => citation.CachedResult).SequenceEqual(["(Chen, 2026)", "(Chen, 2026, p. 12)"]) ||
            WordSdk.GetBibliographySources(restored).Single().Id != retained.Id ||
            !WordSdk.GetFields(restored).Single(field => field.ResultEnd is not null).CachedResult.Contains("(2026)", StringComparison.Ordinal))
            throw new InvalidDataException("The native Word citations or bibliography changed when reopened.");
        Console.WriteLine("Updated two native Word citations and a bibliography through their shared source and reopened the JWORK.");
    }
}
