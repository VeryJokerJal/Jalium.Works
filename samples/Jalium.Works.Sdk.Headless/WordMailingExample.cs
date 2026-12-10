using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Word;

internal static class WordMailingExample
{
    internal static async Task<int> RunAsync(string? directory, CancellationToken token)
    {
        var stock = WordLabelStock.Avery5160;
        var labels = WordSdk.CreateAddressLabels(
            [new("RECIPIENT-01\n12 Cedar Road\n00123", 2), new("RECIPIENT-02\n3 Willow Lane\n00743", 3),
             new("RECIPIENT-03\n14 Lakeside Drive\n08004", 4)],
            new(stock, FirstLabel: 30, Offset: new(2.5, -3)), token);
        var calibration = WordSdk.CreateLabelCalibration(new(stock, Offset: new(2.5, -3)), token);
        var envelopes = WordSdk.CreateEnvelopes([new("DELIVERY-01\n19 Elm Street\n02000")],
            "RETURN-01\n45 Spruce Avenue", new(WordEnvelopeStock.Dl), token);

        if (directory is not null) Directory.CreateDirectory(directory);
        await SaveAndVerifyAsync(labels, "address-labels", (2, "RECIPIENT-03"), directory, token);
        await SaveAndVerifyAsync(calibration, "label-calibration", (1, "10 / 03"), directory, token);
        await SaveAndVerifyAsync(envelopes, "envelope", (1, "DELIVERY-01"), directory, token);
        Console.WriteLine("WORD_MAILING_LAYOUT_OK");
        return 0;
    }

    private static async Task SaveAndVerifyAsync(WordMailingDocument layout, string name, (int Page, string Text) expected,
        string? directory, CancellationToken token)
    {
        await using var session = WordSdk.FromDocument(layout.Document);
        using var output = new MemoryStream();
        string file = name + ".docx";
        await session.SaveCopyAsync(output, DocumentFormat.Docx, cancellationToken: token);
        output.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(output, new(file), token);
        var document = WordSdk.GetDocument(reopened);
        if (document.Tables.Length != layout.Placements.Length ||
            !document.Tables.Select(table => table.FloatingPosition).SequenceEqual(layout.Document.Tables.Select(table => table.FloatingPosition)))
            throw new InvalidDataException("The editable address positions changed after reopening DOCX.");
        var preview = await WordSdk.OpenPagePreviewAsync(reopened, cancellationToken: token);
        var pdf = await preview.RenderPdfAsync(name, token);
        if (pdf.PageCount != layout.PageCount || preview.PageCount != layout.PageCount ||
            !(await DocumentOutput.ReadPdfTextAsync([.. pdf.Bytes], expected.Page, token))
                .Contains(expected.Text, StringComparison.Ordinal))
            throw new InvalidDataException("The mailing document did not retain its address and page placement.");
        if (directory is null) return;
        await File.WriteAllBytesAsync(Path.Combine(directory, file), output.ToArray(), token);
        await File.WriteAllBytesAsync(Path.Combine(directory, name + ".pdf"), pdf.Bytes, token);
    }
}
