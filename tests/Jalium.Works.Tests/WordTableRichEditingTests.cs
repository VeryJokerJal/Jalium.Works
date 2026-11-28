using Jalium.Works.Engine;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordTableRichEditingTests
{
    [Fact]
    public async Task ACellParagraphEditKeepsMergedOwnershipChildAnchorsAndUndo()
    {
        var body = TextParagraph.Create("Intake record");
        var styled = new TextParagraph(Guid.NewGuid(), [
            new TextRun("Control", new TextFormat(Color: "#386C60", Bold: true)),
            new TextRun(" pending", new TextFormat(Italic: true))
        ]);
        var owner = new TextTableCell(Guid.NewGuid(), [styled]);
        var table = new TextTable(Guid.NewGuid(), body.Id, [140, 90], [
            new(Guid.NewGuid(), [owner, TextTableCell.Create()]),
            new(Guid.NewGuid(), [TextTableCell.Create(), TextTableCell.Create()])
        ]) { VerticalMerges = [new(new(0, 0), new(1, 0))] };
        var child = new TextTable(Guid.NewGuid(), styled.Id, [80],
            [new(Guid.NewGuid(), [new TextTableCell(Guid.NewGuid(), [TextParagraph.Create("Attached record")])])])
        {
            ParentCellId = owner.Id
        };
        var document = new TextDocument(Guid.NewGuid(), [body], new()) { Tables = [table, child] };
        await using var session = WordSdk.FromDocument(document);

        var changed = styled with { Runs = styled.Runs.SetItem(1, styled.Runs[1] with { Text = " cleared" }) };
        var additional = TextParagraph.Create("Filed for review");
        var edit = WordSdk.SetTableCellParagraphs(session, table.Id, new(1, 0), [changed, additional]);
        Assert.True(edit.Changed);
        Assert.Equal(1, edit.Revision);
        var current = WordSdk.GetTable(session, table.Id);
        Assert.Equal(owner.Id, current.Rows[0].Cells[0].Id);
        Assert.Equal(new[] { changed, additional }, current.Rows[0].Cells[0].Paragraphs);
        Assert.Equal(styled.Id, Assert.Single(WordSdk.GetNestedTables(session, table.Id, new(1, 0))).AfterParagraphId);
        Assert.Equal(table.VerticalMerges, current.VerticalMerges);
        Assert.True(session.Undo());
        Assert.Equal(styled, Assert.Single(WordSdk.GetTable(session, table.Id).Rows[0].Cells[0].Paragraphs));
        Assert.True(session.Redo());

        using var copy = new MemoryStream();
        await session.SaveCopyAsync(copy, Format.Docx);
        copy.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(copy, new("cell-paragraphs.docx"));
        var read = WordSdk.GetTable(reopened, table.Id).Rows[0].Cells[0].Paragraphs;
        Assert.Equal(new[] { styled.Id, additional.Id }, read.Select(paragraph => paragraph.Id));
        Assert.Equal("Control cleared", read[0].Text);
        Assert.True(read[0].Runs[0].Format.Bold);
        Assert.True(read[0].Runs[^1].Format.Italic);
        Assert.Equal(child.Id, Assert.Single(WordSdk.GetNestedTables(reopened, table.Id, new(1, 0))).Id);
    }

    [Fact]
    public async Task ACellTextChangeParticipatesInDocumentRevisionTracking()
    {
        var body = TextParagraph.Create("Receipt");
        var text = TextParagraph.Create("Already signed");
        var table = new TextTable(Guid.NewGuid(), body.Id, [120],
            [new(Guid.NewGuid(), [new TextTableCell(Guid.NewGuid(), [text])])]);
        var document = new TextDocument(Guid.NewGuid(), [body], new()) { Tables = [table], TrackTextRevisions = true };
        await using var session = WordSdk.FromDocument(document);

        var edit = WordSdk.SetTableCellParagraphs(session, table.Id, new(0, 0), [text with { Runs = [new TextRun("Already signed today")] }]);
        Assert.True(edit.Changed);
        var revision = Assert.Single(WordSdk.GetDocument(session).Revisions);
        Assert.Equal(text.Id, revision.ParagraphId);
        Assert.Equal(TextRevisionKind.Insertion, revision.Kind);
        Assert.Equal(14, revision.Start);
        Assert.Equal(6, revision.Length);
    }
}
