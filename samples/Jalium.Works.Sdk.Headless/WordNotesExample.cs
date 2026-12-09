using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

internal static class WordNotesExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        string source = string.Join('\n', Enumerable.Repeat("Reference passage", 12));
        var paragraph = TextParagraph.Create(source);
        await using var word = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], new(230, 240, 30, 25, 30, 25)));
        WordSdk.SetNoteSettings(word, new(new(TextNoteRestart.EachSection, Start: 3), new(Format: TextListFormat.LowerRoman)));
        Guid foot = WordSdk.AddNote(word, TextNoteKind.Footnote, paragraph.Id, source.Length,
            string.Join('\n', Enumerable.Repeat("Continuing footnote text", 32)));
        Guid end = WordSdk.AddNote(word, TextNoteKind.Endnote, paragraph.Id, 1, "Additional source at the end of the document.");

        using var output = new MemoryStream();
        await word.SaveCopyAsync(output, DocumentFormat.Docx, cancellationToken: token);
        output.Position = 0;
        await using var copy = await WordSdk.OpenAsync(output, new WorksOpenOptions("notes.docx"), token);
        var notes = WordSdk.GetNotes(copy);
        var first = await WordSdk.LocateNoteAsync(copy, foot, cancellationToken: token);
        var final = await WordSdk.LocateNoteAsync(copy, end, cancellationToken: token);
        var pdf = await DocumentOutput.RenderPdfAsync(copy.GetSnapshot(), "Word note proof", token);
        if (notes.Length != 2 || first is not { Label: "3" } || first.ReferencePage < 2 || first.ReferencePage != first.NotePage ||
            first.NoteTop <= first.ReferenceTop || final is not { Label: "i" } || final.NotePage < first.NotePage + 2 || pdf.PageCount != final.NotePage)
            throw new InvalidDataException("Native note markup, numbering, or fixed-page continuation did not round-trip.");

        using var odt = new MemoryStream();
        await copy.SaveCopyAsync(odt, DocumentFormat.Odt, cancellationToken: token);
        odt.Position = 0;
        await using var openDocument = await WordSdk.OpenAsync(odt, new WorksOpenOptions("notes.odt"), token);
        if (!WordSdk.GetNotes(openDocument).SequenceEqual(notes) ||
            await WordSdk.LocateNoteAsync(openDocument, foot, cancellationToken: token) != first ||
            await WordSdk.LocateNoteAsync(openDocument, end, cancellationToken: token) != final)
            throw new InvalidDataException("ODT notes changed their content, numbering, or position.");
        Console.WriteLine("Verified editable ODT footnotes and endnotes.");

        WordSdk.DeleteNote(copy, foot);
        if (WordSdk.GetNotes(copy).Single().Note.Id != end || !copy.Undo() || WordSdk.GetNotes(copy).Length != 2)
            throw new InvalidDataException("Deleting and restoring a note changed its neighbors or anchor.");
        Console.WriteLine("Verified native Word footnotes, endnotes, and linked pagination.");
    }
}
