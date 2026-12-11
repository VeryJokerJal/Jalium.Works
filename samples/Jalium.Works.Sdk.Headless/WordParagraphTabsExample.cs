using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

internal static class WordParagraphTabsExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var first = TextParagraph.Create("Price\t42") with
        {
            Layout = new() { Tabs = [new(48, TextTabAlignment.Right, TextTabLeader.Dot)] }
        };
        var second = TextParagraph.Create(first.Text);
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [first, second], new()));
        var initial = await WordSdk.GetPageTextLayoutAsync(session, 1, cancellationToken: token);
        var start = initial.GetSelectionBounds(new(first.Id, 6), new(first.Id, 8)).Single();

        var stop = new TextTabStop(103.35, TextTabAlignment.Right, TextTabLeader.Dot);
        foreach (var paragraph in new[] { first, second })
        {
            long revision = session.GetSnapshot().Revision;
            if (!WordSdk.SetParagraphLayout(session, paragraph.Id, new() { Tabs = [stop] }, expectedRevision: revision).Changed)
                throw new InvalidDataException("The tab stop was not applied to the requested paragraph.");
        }

        foreach (var format in new[] { DocumentFormat.Docx, DocumentFormat.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format, cancellationToken: token);
            stream.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(stream,
                new WorksOpenOptions("ruler-proof" + DocumentStore.Extension(format)), token);
            var paragraphs = WordSdk.GetDocument(reopened).Paragraphs;
            if (paragraphs.Length != 2 || paragraphs.Any(paragraph => paragraph.Layout?.Tabs.SequenceEqual([stop]) != true))
                throw new InvalidDataException("Reopening changed the tab stop or its leader.");

            var page = await WordSdk.GetPageTextLayoutAsync(reopened, 1, cancellationToken: token);
            var left = page.GetSelectionBounds(new(paragraphs[0].Id, 6), new(paragraphs[0].Id, 8)).Single();
            var right = page.GetSelectionBounds(new(paragraphs[1].Id, 6), new(paragraphs[1].Id, 8)).Single();
            if (left.X <= start.X + 5 || Math.Abs(left.X - right.X) > .05 ||
                Math.Abs(left.Width - right.Width) > .05 || left.Y >= right.Y)
                throw new InvalidDataException("Equal tab stops did not produce equal horizontal positions on the page.");
        }

        Console.WriteLine("WORKS_WORD_PARAGRAPH_TABS_OK");
    }
}
