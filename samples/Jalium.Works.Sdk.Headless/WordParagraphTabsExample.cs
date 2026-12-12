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
        var mixed = TextParagraph.Create("Total\tערך 12.50") with
        {
            Layout = new() { Tabs = [new(156, TextTabAlignment.Decimal, TextTabLeader.Hyphen)] }
        };
        var wrapped = TextParagraph.Create("Due\t" + string.Concat(Enumerable.Repeat("Wide text ", 18)) + "end") with
        {
            Layout = new() { Tabs = [new(96, TextTabAlignment.Right)] }
        };
        var sales = TextParagraph.Create("ABC سعر 123") with
        {
            Layout = new(LeftIndent: 18, RightIndent: 9, FirstLineIndent: 6), Alignment = ParagraphAlignment.Start
        };
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [first, second, mixed, wrapped, sales], new()));
        var initial = await WordSdk.GetPageTextLayoutAsync(session, 1, cancellationToken: token);
        var start = initial.GetSelectionBounds(new(first.Id, 6), new(first.Id, 8)).Single();

        var stop = new TextTabStop(103.35, TextTabAlignment.Right, TextTabLeader.Dot);
        foreach (var paragraph in new[] { first, second })
        {
            long revision = session.GetSnapshot().Revision;
            if (!WordSdk.SetParagraphLayout(session, paragraph.Id, new() { Tabs = [stop] }, expectedRevision: revision).Changed)
                throw new InvalidDataException("The tab stop was not applied to the requested paragraph.");
        }

        if (!WordSdk.SetParagraphDirection(session, sales.Id, true, session.GetSnapshot().Revision).Changed ||
            !session.Undo() || WordSdk.GetEffectiveParagraphLayout(session, sales.Id).RightToLeft.HasValue || !session.Redo())
            throw new InvalidDataException("Changing paragraph direction did not create one reversible edit.");

        foreach (var format in new[] { DocumentFormat.Docx, DocumentFormat.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format, cancellationToken: token);
            stream.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(stream,
                new WorksOpenOptions("ruler-proof" + DocumentStore.Extension(format)), token);
            var document = WordSdk.GetDocument(reopened);
            var paragraphs = document.Paragraphs;
            if (paragraphs.Length != 5 || paragraphs.Take(2).Any(paragraph => paragraph.Layout?.Tabs.SequenceEqual([stop]) != true) ||
                paragraphs[2].Layout?.Tabs.SequenceEqual(mixed.Layout.Tabs) != true ||
                paragraphs[3].Layout?.Tabs.SequenceEqual(wrapped.Layout.Tabs) != true)
                throw new InvalidDataException("Reopening changed the tab stop or its leader.");

            var page = await WordSdk.GetPageTextLayoutAsync(reopened, 1, cancellationToken: token);
            var left = page.GetSelectionBounds(new(paragraphs[0].Id, 6), new(paragraphs[0].Id, 8)).Single();
            var right = page.GetSelectionBounds(new(paragraphs[1].Id, 6), new(paragraphs[1].Id, 8)).Single();
            if (left.X <= start.X + 5 || Math.Abs(left.X - right.X) > .05 ||
                Math.Abs(left.Width - right.Width) > .05 || left.Y >= right.Y)
                throw new InvalidDataException("Equal tab stops did not produce equal horizontal positions on the page.");

            var amount = paragraphs[2].Id;
            int point = mixed.Text.IndexOf('.');
            var separator = page.GetSelectionBounds(new(amount, point), new(amount, point + 1)).Single();
            if (Math.Abs(separator.X - document.Page.Left - 156) > .1 ||
                page.GetSelectionText(new(amount, 0), new(amount, mixed.Text.Length)) != mixed.Text)
                throw new InvalidDataException("The decimal separator or the logical order changed in the mixed-direction field.");
            var caret = page.GetCaret(new(amount, 7));
            if (caret is null || page.MoveCaret(caret, WordCaretMovement.Left) is not { } moved ||
                moved.Bounds.X >= caret.Bounds.X || page.GetSelectionText(caret.Position, moved.Position) != "ר" ||
                page.MoveCaret(moved, WordCaretMovement.Right)?.Position != caret.Position)
                throw new InvalidDataException("The visual movement in the right-to-left field lost the logical caret.");

            var longRow = paragraphs[3].Id;
            var gap = page.GetSelectionBounds(new(longRow, 3), new(longRow, 4)).Single();
            if (gap.Width > .15 || page.GetSelectionBounds(new(longRow, 0), new(longRow, wrapped.Text.Length)).Length < 2 ||
                page.GetSelectionText(new(longRow, 0), new(longRow, wrapped.Text.Length)) != wrapped.Text)
                throw new InvalidDataException("Wrapping changed a tab or the contents of its field.");

            var rtl = paragraphs[4].Id;
            var latin = page.GetSelectionBounds(new(rtl, 0), new(rtl, 3)).Single();
            var arabic = page.GetSelectionBounds(new(rtl, 4), new(rtl, 5)).Single();
            if (WordSdk.GetEffectiveParagraphLayout(reopened, rtl).RightToLeft != true ||
                paragraphs[4].Alignment != ParagraphAlignment.Start || latin.X <= arabic.Right ||
                Math.Abs(latin.Right - (document.Page.Width - document.Page.Right - 24)) > .1 ||
                page.GetSelectionText(new(rtl, sales.Text.Length), new(rtl, 0)) != sales.Text)
                throw new InvalidDataException("The RTL paragraph lost its direction, indentation or logical text.");
        }

        Console.WriteLine("WORKS_WORD_DIRECTION_OK");
        Console.WriteLine("WORKS_WORD_PARAGRAPH_TABS_OK");
    }
}
