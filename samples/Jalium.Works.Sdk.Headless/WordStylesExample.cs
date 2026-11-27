using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

internal static class WordStylesExample
{
    internal static async Task<int> RunAsync(string directory, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        var heading = TextParagraph.Create("Delivery review");
        var inherited = TextParagraph.Create("Launch approval depends on the final delivery review.");
        var direct = new TextParagraph(Guid.NewGuid(), [new TextRun("Direct format exception",
            new TextFormat(PointSize: 12, Color: "#A03732") { ExplicitOverrides = TextFormatOverride.Bold })])
        {
            ExplicitAlignment = true
        };
        var document = new TextDocument(Guid.NewGuid(), [heading, inherited, direct], new());
        string source = Path.Combine(directory, "word-styles.docx");
        await using (var session = WordSdk.FromDocument(document))
        {
            var normal = WordSdk.GetParagraphStyles(session).ParagraphStyles.Single(style => style.Id == "Normal");
            WordSdk.SetParagraphStyle(session, normal with
            {
                Name = "Review base",
                Properties = new(Font: "Arial", PointSize: 15, Color: "#194862", Bold: true, Alignment: ParagraphAlignment.Right)
            });
            WordSdk.SetParagraphStyle(session, new("ReviewSummary", "Review summary", "Normal",
                new(SpaceBefore: 8, SpaceAfter: 12)));
            WordSdk.ApplyParagraphStyle(session, heading.Id, "Heading1");
            WordSdk.ApplyParagraphStyle(session, inherited.Id, "ReviewSummary");
            WordSdk.ApplyParagraphStyle(session, direct.Id, "ReviewSummary");
            await using var output = File.Create(source);
            await session.SaveCopyAsync(output, DocumentFormat.Docx, cancellationToken: token);
        }

        string edited = Path.Combine(directory, "word-styles-edited.docx");
        await using (var session = await WordSdk.OpenAsync(source, token))
        {
            var normal = WordSdk.GetParagraphStyles(session).ParagraphStyles.Single(style => style.Id == "Normal");
            WordSdk.SetParagraphStyle(session, normal with
            {
                Properties = normal.Properties! with { PointSize = 24, Color = "#22694F", Alignment = ParagraphAlignment.Center }
            });
            Verify(session);
            await using var output = File.Create(edited);
            await session.SaveCopyAsync(output, DocumentFormat.Docx, cancellationToken: token);
        }

        await using var reopened = await WordSdk.OpenAsync(edited, token);
        Verify(reopened);
        await using (var pdf = File.Create(Path.Combine(directory, "word-styles.pdf")))
            await reopened.ExportAsync(pdf, "Delivery review", cancellationToken: token);
        Console.WriteLine("WORD_STYLES_OK");
        return 0;

        void Verify(WorksSession session)
        {
            var descendant = WordSdk.GetEffectiveRunFormat(session, inherited.Id, 0);
            var exception = WordSdk.GetEffectiveRunFormat(session, direct.Id, 0);
            if (!session.Compatibility.IsEmpty ||
                WordSdk.InspectParagraphStyle(session, inherited.Id).EffectiveAlignment != ParagraphAlignment.Center ||
                WordSdk.InspectParagraphStyle(session, direct.Id).EffectiveAlignment != ParagraphAlignment.Left ||
                descendant.PointSize != 24 || descendant.Color != "#22694F" || !descendant.Bold ||
                exception.PointSize != 12 || exception.Color != "#A03732" || exception.Bold)
                throw new InvalidDataException("The named style did not update the descendants while preserving the direct exception.");
        }
    }
}
