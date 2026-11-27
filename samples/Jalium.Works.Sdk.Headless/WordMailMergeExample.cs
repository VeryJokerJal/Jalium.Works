using Jalium.Works.Engine;
using Jalium.Works.Word;

internal static class WordMailMergeExample
{
    internal static async Task<int> RunAsync(string directory, CancellationToken token)
    {
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        string dataFile = Path.Combine(directory, "dispatch-recipients.csv");
        await File.WriteAllTextAsync(dataFile,
            "Recipient,Depot,Priority\nMaya Chen,North,Express\nOmar Diaz,South,Standard\nIncomplete,South,Standard,Extra\n", token);
        var source = (await WordSdk.ReadMailMergeSourceAsync(dataFile, cancellationToken: token)) with { GroupBy = "Depot" };
        var title = TextParagraph.Create("Workshop dispatch", ParagraphRole.Heading);
        var greeting = TextParagraph.Create("Prepared for ", ParagraphRole.Body);
        var note = TextParagraph.Create("Handling: ");
        await using var template = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [title, greeting, note], new PageSetup()));
        WordSdk.BindMailMergeSource(template, source);
        WordSdk.InsertMailMergeField(template, greeting.Id, greeting.Text.Length, new("Recipient"));
        WordSdk.InsertMailMergeField(template, note.Id, note.Text.Length,
            new("Priority", new(WordMergeTest.Equal, "Express", "Priority pickup", "Scheduled pickup")));
        string path = Path.Combine(directory, "dispatch-template.docx");
        await using (var file = File.Create(path))
            await template.SaveCopyAsync(file, DocumentFormat.Docx, cancellationToken: token);
        await using var reopenedTemplate = await WordSdk.OpenAsync(path, token);
        var example = WordSdk.PreviewMailMerge(reopenedTemplate, 2);
        if (example.Group != "North" || example.Document?.Paragraphs[1].Text != "Prepared for Maya Chen" ||
            example.Document.Paragraphs[2].Text != "Handling: Priority pickup")
            throw new InvalidDataException("The mail merge preview did not resolve the right recipient and condition.");
        string destination = Path.Combine(directory, "dispatch-results");
        var report = await WordSdk.ExportMailMergeAsync(reopenedTemplate, destination, cancellationToken: token);
        if (report.Files.Length != 2 || report.Problems.Single().SourceRow != 4 || report.Files[0].Group != "North")
            throw new InvalidDataException("The batch did not report and skip the malformed record.");
        await using var result = await WordSdk.OpenAsync(report.Files[0].Path, token);
        if (WordSdk.GetMailMergeSource(result) is not null ||
            !WordSdk.GetDocument(result).Paragraphs.Select(item => item.Text).SequenceEqual(example.Document.Paragraphs.Select(item => item.Text)) ||
            WordSdk.GetFields(result).Length != 0)
            throw new InvalidDataException("The independent result differed from the preview or retained the recipient list.");
        Console.WriteLine("WORD_MAIL_MERGE_OK");
        return 0;
    }
}
