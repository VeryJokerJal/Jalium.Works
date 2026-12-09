using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

internal static class WordRevisionsExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var source = TextParagraph.Create("First move last.");
        var target = TextParagraph.Create("Review here.");
        var time = new DateTimeOffset(2026, 9, 14, 10, 15, 0, TimeSpan.Zero);
        await using var word = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [source, target], new PageSetup()));
        WordSdk.SetRevisionTracking(word, true);
        WordSdk.ReviseText(word, source.Id, 0, 5, [new TextRun("Final")], "Writer", time);
        WordSdk.ReviseText(word, source.Id, 11, 4, [new TextRun("last", new TextFormat(Bold: true))], "Editor", time.AddMinutes(1));
        WordSdk.MoveText(word, source.Id, 6, 5, target.Id, 7, "Editor", time.AddMinutes(2));

        using var output = new MemoryStream();
        await word.SaveCopyAsync(output, DocumentFormat.Docx, cancellationToken: token);
        output.Position = 0;
        await using var copy = await WordSdk.OpenAsync(output, new WorksOpenOptions("revisions.docx"), token);
        var revisions = WordSdk.GetRevisions(copy);
        var move = revisions.Single(item => item.Kind == TextRevisionKind.MoveTo);
        var insertion = revisions.Single(item => item.Kind == TextRevisionKind.Insertion);
        var location = await WordSdk.LocateRevisionAsync(copy, move.Id, cancellationToken: token);
        if (!WordSdk.GetDocument(copy).TrackTextRevisions || revisions.Length != 5 || move.Author != "Editor" ||
            move.At != time.AddMinutes(2) || insertion.Author != "Writer" || location is not { PageNumber: 1 } ||
            move.MoveId != revisions.Single(item => item.Kind == TextRevisionKind.MoveFrom).MoveId)
            throw new InvalidDataException("The native DOCX did not retain the expected text revisions.");

        WordSdk.ReviewRevisions(copy, [move.Id], accept: false);
        if (!WordSdk.GetDocument(copy).Paragraphs.Select(item => item.Text).SequenceEqual(new[] { "Final move last.", "Review here." }) ||
            WordSdk.GetRevisions(copy).Length != 3 || !copy.Undo() || WordSdk.GetRevisions(copy).Length != 5)
            throw new InvalidDataException("Rejecting the move and undoing the review did not restore the expected document.");

        WordSdk.ReviewRevisions(copy, revisions.Select(item => item.Id).ToImmutableArray(), accept: false);
        if (!WordSdk.GetRevisions(copy).IsEmpty || !WordSdk.GetDocument(copy).Paragraphs.Select(item => item.Text).SequenceEqual(new[] { source.Text, target.Text }))
            throw new InvalidDataException("Rejecting all revisions did not restore the original text.");
        Console.WriteLine("Verified DOCX text revisions and undoable review.");
        await VerifyStructureAsync(token);
        await VerifyParagraphMarksAsync(token);
        await VerifySectionFormatsAsync(token);
        await VerifySectionBreaksAsync(token);
    }

    private static async Task VerifySectionBreaksAsync(CancellationToken token)
    {
        var start = TextParagraph.Create("Original chapter.");
        var next = TextParagraph.Create("Section two.");
        var paper = new PageSetup(610, 780, 54, 56, 54, 56);
        var chapter = new TextSectionBreak(start.Id, Page: paper with { Top = 71 }, HeaderFooter: new(Header: new("Chapter two")));
        var document = new TextDocument(Guid.NewGuid(), [start, next], paper) { SectionBreaks = [chapter] };
        await using var word = WordSdk.FromDocument(document);
        WordSdk.SetRevisionTracking(word, true);
        WordSdk.RemoveSectionBreak(word, start.Id, "Structure reviewer");
        var deletion = WordSdk.GetStructureRevisions(word).OfType<TextSectionBreakRevision>().Single();

        foreach (var format in new[] { DocumentFormat.Docx, DocumentFormat.Works })
        {
            using var output = new MemoryStream();
            await word.SaveCopyAsync(output, format, cancellationToken: token);
            output.Position = 0;
            await using var copy = await WordSdk.OpenAsync(output, new WorksOpenOptions("section-review" + DocumentStore.Extension(format)), token);
            var pending = WordSdk.GetDocument(copy);
            if (!pending.SectionBreaks.IsEmpty || pending.Page.Top != 71 || pending.StructureRevisions.Single().Id != deletion.Id)
                throw new InvalidDataException("The marked section break did not retain the live layout and its review record.");
            WordSdk.ReviewRevisions(copy, [deletion.Id], accept: false);
            var restored = WordSdk.GetDocument(copy);
            if (restored.Page != paper || restored.SectionBreaks.Single() != chapter)
                throw new InvalidDataException("Rejecting the section break deletion did not restore the two section layouts.");
        }

        WordSdk.ReviewRevisions(word, [deletion.Id], accept: false);
        WordSdk.InsertSectionBreak(word, next.Id, 8, TextSectionStart.Continuous, "Structure reviewer");
        var insertion = WordSdk.GetStructureRevisions(word).OfType<TextSectionBreakRevision>().Single();
        if (WordSdk.GetDocument(word).Paragraphs.Length != 3 || insertion.FollowingParagraphId != next.Id)
            throw new InvalidDataException("The section break did not split the text at the caret.");
        WordSdk.ReviewRevisions(word, [insertion.Id], accept: false);
        if (!WordSdk.GetDocument(word).Paragraphs.Select(item => item.Text).SequenceEqual(new[] { start.Text, next.Text }))
            throw new InvalidDataException("Rejecting the inserted section break did not join the text.");
        Console.WriteLine("Verified native Word section break revisions and their original layouts.");
    }

    private static async Task VerifySectionFormatsAsync(CancellationToken token)
    {
        var heading = TextParagraph.Create("First section.");
        var chapter = TextParagraph.Create("Second section.");
        var section = new TextSectionBreak(heading.Id);
        var original = new TextDocument(Guid.NewGuid(), [heading, chapter], new PageSetup())
        {
            SectionBreaks = [section]
        };
        await using var word = WordSdk.FromDocument(original);
        WordSdk.SetRevisionTracking(word, true);
        WordSdk.SetSectionColumns(word, new TextColumnLayout(2, 24), heading.Id);
        WordSdk.SetPageSetup(word, original.Page with { Top = 60 }, heading.Id);

        using var output = new MemoryStream();
        await word.SaveCopyAsync(output, DocumentFormat.Docx, cancellationToken: token);
        output.Position = 0;
        await using var copy = await WordSdk.OpenAsync(output, new WorksOpenOptions("section-revisions.docx"), token);
        if (WordSdk.GetStructureRevisions(copy).Single() is not TextSectionFormatRevision entry ||
            entry.AfterParagraphId != heading.Id || entry.Previous.Page is not null || entry.Previous.Columns is not null ||
            WordSdk.GetDocument(copy).SectionBreaks[0] is not { Page.Top: 60, Columns.Count: 2 })
            throw new InvalidDataException("DOCX did not retain the live and previous section formatting.");

        WordSdk.ReviewRevisions(copy, [entry.Id], accept: false);
        if (WordSdk.GetDocument(copy).SectionBreaks[0] != section || !copy.Undo() ||
            WordSdk.GetStructureRevisions(copy).Single().Id != entry.Id)
            throw new InvalidDataException("Rejecting a section formatting revision and undoing the review did not restore the expected layout.");
        Console.WriteLine("Verified native Word section formatting revisions.");
    }

    private static async Task VerifyStructureAsync(CancellationToken token)
    {
        var title = TextParagraph.Create("Paragraph layout") with { Layout = new(16) };
        TextTableRow Row(string text) => new(Guid.NewGuid(), [new(Guid.NewGuid(), [TextParagraph.Create(text)])]);
        var table = new TextTable(Guid.NewGuid(), title.Id, [120], [Row("Heading"), Row("Restore"), Row("Keep")]);
        var original = new TextDocument(Guid.NewGuid(), [title], new()) { Tables = [table] };
        await using var word = WordSdk.FromDocument(original);
        WordSdk.SetRevisionTracking(word, true);
        WordSdk.SetParagraphLayout(word, title.Id, new(36), ParagraphAlignment.Center);
        WordSdk.DeleteTableRow(word, table.Id, 1);
        WordSdk.InsertTableRow(word, table.Id, 2);
        WordSdk.SetTableCellText(word, table.Id, new(2, 0), "New");

        using var native = new MemoryStream();
        await word.SaveCopyAsync(native, DocumentFormat.Docx, cancellationToken: token);
        native.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(native, new WorksOpenOptions("structure.docx"), token);
        var revisions = WordSdk.GetStructureRevisions(reopened);
        var deletion = revisions.OfType<TextTableRowRevision>().Single(item => item.Removed is not null);
        if (revisions.Length != 3 || !Labels(WordSdk.GetDocument(reopened)).SequenceEqual(new[] { "Heading", "Keep", "New" }) ||
            (await WordSdk.LocateStructureRevisionAsync(reopened, deletion.Id, cancellationToken: token))?.PageNumber != 1)
            throw new InvalidDataException("The native DOCX did not retain structural revisions and their final view.");

        using var project = new MemoryStream();
        await reopened.SaveCopyAsync(project, DocumentFormat.Works, cancellationToken: token);
        project.Position = 0;
        await using var copy = await WordSdk.OpenAsync(project, new WorksOpenOptions("structure.jwork"), token);
        var ids = WordSdk.GetStructureRevisions(copy).Select(item => item.Id)
            .Concat(WordSdk.GetRevisions(copy).Select(item => item.Id)).ToImmutableArray();
        WordSdk.ReviewRevisions(copy, ids, accept: false);
        var rejected = WordSdk.GetDocument(copy);
        if (!Labels(rejected).SequenceEqual(Labels(original)) || rejected.Paragraphs[0].Layout?.LeftIndent != 16 ||
            rejected.Paragraphs[0].Alignment != ParagraphAlignment.Left || !rejected.StructureRevisions.IsEmpty || !copy.Undo())
            throw new InvalidDataException("Review did not restore the original table rows and paragraph layout.");
        WordSdk.ReviewRevisions(copy, ids, accept: true);
        if (!Labels(WordSdk.GetDocument(copy)).SequenceEqual(new[] { "Heading", "Keep", "New" }) ||
            WordSdk.GetDocument(copy).Paragraphs[0].Layout?.LeftIndent != 36 || !WordSdk.GetStructureRevisions(copy).IsEmpty)
            throw new InvalidDataException("Accepted structural revisions did not retain the final table and layout.");
        Console.WriteLine("Verified native table row and paragraph layout revisions through DOCX and JWORK.");

        static IEnumerable<string> Labels(TextDocument document) => document.Tables[0].Rows.Select(row => row.Cells[0].Paragraphs[0].Text);
    }

    private static async Task VerifyParagraphMarksAsync(CancellationToken token)
    {
        var first = TextParagraph.Create("Opening") with { Layout = new(12) };
        var second = TextParagraph.Create("Closing") with { Layout = new(30) };
        var original = new TextDocument(Guid.NewGuid(), [first, second], new());
        await using var word = WordSdk.FromDocument(original);
        WordSdk.SetRevisionTracking(word, true);
        WordSdk.ReplaceText(word, new(first.Id, 0), new(second.Id, 0), "New\nDraft", revisionAuthor: "Paragraph reviewer");
        var revised = WordSdk.GetDocument(word);
        if (!revised.Paragraphs.Select(item => item.Text).SequenceEqual(new[] { "New", "DraftClosing" }))
            throw new InvalidDataException("Tracked replacement did not apply to the final paragraph layout.");

        using var docx = new MemoryStream();
        await word.SaveCopyAsync(docx, DocumentFormat.Docx, cancellationToken: token);
        docx.Position = 0;
        await using var copy = await WordSdk.OpenAsync(docx, new WorksOpenOptions("paragraph-marks.docx"), token);
        var marks = WordSdk.GetStructureRevisions(copy).OfType<TextParagraphBoundaryRevision>().ToArray();
        if (marks.Length != 2 || marks.Count(item => item.IsDeletion) != 1 ||
            !WordSdk.GetRevisions(copy).Any(item => item.Kind == TextRevisionKind.Deletion && item.PartitionId == first.Id))
            throw new InvalidDataException("DOCX did not retain both paragraph marks and the hidden opening text.");
        var ids = marks.Select(item => item.Id).Concat(WordSdk.GetRevisions(copy).Select(item => item.Id)).ToImmutableArray();
        WordSdk.ReviewRevisions(copy, ids, accept: false);
        var restored = WordSdk.GetDocument(copy);
        if (!restored.Paragraphs.Select(item => item.Text).SequenceEqual(new[] { "Opening", "Closing" }) ||
            !restored.Paragraphs.Select(item => item.Layout?.LeftIndent).SequenceEqual(new double?[] { 12, 30 }) || !copy.Undo())
            throw new InvalidDataException("Rejecting the paragraph revisions did not restore both paragraphs.");
        WordSdk.ReviewRevisions(copy, ids, accept: true);
        if (!WordSdk.GetDocument(copy).Paragraphs.Select(item => item.Text).SequenceEqual(new[] { "New", "DraftClosing" }) ||
            !WordSdk.GetStructureRevisions(copy).IsEmpty)
            throw new InvalidDataException("Accepting the paragraph revisions did not preserve the final text.");
        Console.WriteLine("Verified native paragraph marks and cross-paragraph review.");
    }
}
