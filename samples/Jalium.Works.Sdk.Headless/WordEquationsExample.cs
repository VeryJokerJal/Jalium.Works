using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

internal static class WordEquationsExample
{
    internal static async Task<int> RunAsync(string directory, CancellationToken token)
    {
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        var heading = TextParagraph.Create("Calibration equations", ParagraphRole.Heading);
        var line = TextParagraph.Create("Use  for the estimated value.");
        var equation = TextEquation.Create(LinearMath.Parse(@"\frac{x_i^2}{\sqrt[3]{y+1}}"));
        var display = TextEquation.Create(LinearMath.Parse(@"A=\bmatrix{a&b\\c&d}+\limits{∑}{i=1}{n}"), display: true);
        Guid displayParagraph = Guid.NewGuid();
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [heading, line], new PageSetup(390, 280, 42, 44, 42, 44)));
        WordSdk.SetEquation(session, line.Id, equation, offset: 4);
        WordSdk.InsertDisplayEquation(session, line.Id, displayParagraph, display);
        var revised = equation with { Expression = LinearMath.Parse(@"\frac{x_i^2+1}{\sqrt[3]{y+1}}") };
        WordSdk.SetEquation(session, line.Id, revised, expectedRevision: session.GetSnapshot().Revision);
        foreach (var format in new[] { DocumentFormat.Docx, DocumentFormat.Works })
        {
            string path = Path.Combine(directory, "calibration-equations" + DocumentStore.Extension(format));
            await using (var file = File.Create(path)) await session.SaveCopyAsync(file, format, cancellationToken: token);
            await using var reopened = await WordSdk.OpenAsync(path, token);
            var actual = WordSdk.GetDocument(reopened);
            var kept = actual.Paragraphs.SelectMany(paragraph => paragraph.Runs).Select(run => run.Equation).OfType<TextEquation>().ToArray();
            if (kept.Length != 2 || kept[0].Id != revised.Id || !kept[1].Display || kept[0].Expression is not MathFraction ||
                LinearMath.Format(kept[0].Expression) != LinearMath.Format(revised.Expression) ||
                LinearMath.Format(kept[1].Expression) != LinearMath.Format(display.Expression) || !reopened.Compatibility.IsEmpty)
                throw new InvalidDataException($"The {format} file did not preserve the editable formulas.");
        }

        var pdf = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Calibration equations", token);
        if (pdf.PageCount != 1) throw new InvalidDataException("Expected formulas on one page.");
        await File.WriteAllBytesAsync(Path.Combine(directory, "calibration-equations.pdf"), pdf.Bytes, token);
        await using (var image = File.Create(Path.Combine(directory, "calibration-equations.png")))
            await session.RenderPagePngAsync(image, new PngPageOptions(PageNumber: 1, Dpi: 144), cancellationToken: token);
        Console.WriteLine("WORD_EQUATIONS_OK");
        return 0;
    }
}
