using System.Collections.Immutable;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordTableFormulaTests
{
    [Fact]
    public async Task ReferencesAndPicturesUseTheDisplayedNumberAndContiguousValues()
    {
        var (document, table) = MakeTable(
            Row("Units", "", "", "") with { Header = true },
            Row("5", "", "", ""),
            Row("", "", "", ""),
            Row("7", "11", "", ""),
            Row("", "", "", ""),
            Row("", "", "", ""));
        await using var word = WordSdk.FromDocument(document);

        Set(0, 1, "=1.23456", "0.0", "1.2");
        Set(1, 1, "=B1*100", null, "120");
        Set(2, 1, "=0.125", "0.0%", "0.1%");
        Set(1, 2, "=B3*100", null, "0.1");
        Set(4, 0, "=SUM(ABOVE)", null, "7");
        Set(0, 2, "=SUM(A2:A4)", null, "12");
        Set(2, 2, "=COUNT(A2:A4)", null, "2");
        Set(3, 2, "=R4C2*2", null, "22");
        Set(4, 2, "=DEFINED(A3)+DEFINED(Q99)", null, "1");
        Set(5, 2, "=SUM(C1:C6)", null, "37.1");
        Set(0, 3, "=-2^2+2^3^2+INT(-2.9)+MOD(-7,3)", null, "513");
        Set(1, 3, "=ROUND(1.005,2)", "0.00", "1.01");
        Set(2, 3, "=IF(1,42,1/0)", null, "#DIV/0!");
        Set(3, 3, "=SUM(Q99:Q100)", null, "0");

        void Set(int row, int column, string formula, string? picture, string expected)
        {
            var address = new CellAddress(row, column);
            Assert.True(WordSdk.SetTableFormula(word, table.Id, address, formula, picture).Changed);
            var field = WordSdk.GetTableFormulas(word, table.Id).Single(item => item.Address == address);
            Assert.Equal(expected, field.CachedResult);
            Assert.Equal(formula, field.Formula);
            Assert.Equal(picture, field.NumberPicture);
            Assert.False(field.Field.Definition.Dirty);
        }
    }

    [Fact]
    public async Task SortAndNumericEditsRefreshFormulaIdentityInOneUndoAndExportItsResult()
    {
        var (document, table) = MakeTable(
            Row("Item", "Units", "Total") with { Header = true }, Row("Zulu", "3", ""), Row("Alpha", "7", ""));
        await using var word = WordSdk.FromDocument(document);
        var formula = new CellAddress(1, 2);
        Assert.Equal(1, WordSdk.SetTableFormula(word, table.Id, formula, "=B2*10", "#,##0.00").Revision);
        var initial = Assert.Single(WordSdk.GetTableFormulas(word, table.Id));
        Assert.Equal("30.00", initial.CachedResult);

        var sorted = WordSdk.SortTable(word, table.Id, new([new(0)]));
        Assert.Equal(2, sorted.Revision);
        var moved = Assert.Single(WordSdk.GetTableFormulas(word, table.Id));
        Assert.Equal(initial.Field.Id, moved.Field.Id);
        Assert.Equal(initial.CellId, moved.CellId);
        Assert.Equal(new CellAddress(2, 2), moved.Address);
        Assert.Equal("70.00", moved.CachedResult);
        Assert.True(word.Undo());
        Assert.Equal(initial, Assert.Single(WordSdk.GetTableFormulas(word, table.Id)));
        Assert.True(word.Redo());
        Assert.Equal(moved, Assert.Single(WordSdk.GetTableFormulas(word, table.Id)));

        var beforeEdit = word.GetSnapshot();
        Assert.Equal(beforeEdit.Revision + 1, WordSdk.SetTableCellText(word, table.Id, new(1, 1), "125").Revision);
        var changed = Assert.Single(WordSdk.GetTableFormulas(word, table.Id));
        Assert.Equal("1,250.00", changed.CachedResult);
        Assert.True(word.Undo());
        Assert.Equal(moved, Assert.Single(WordSdk.GetTableFormulas(word, table.Id)));
        Assert.True(word.Redo());
        Assert.Equal("REVISION_CONFLICT", Assert.Throws<WorksSdkException>(() =>
            WordSdk.SetTableFormula(word, table.Id, changed.Address, "=5", revision: beforeEdit.Revision)).Diagnostic.Code);

        foreach (var (format, file) in new[] { (Format.Docx, "total.docx"), (Format.Works, "total.jwork") })
        {
            using var data = new MemoryStream();
            await word.SaveCopyAsync(data, format);
            data.Position = 0;
            if (format == Format.Docx)
            {
                using var package = WordprocessingDocument.Open(data, false);
                Assert.Empty(new OpenXmlValidator().Validate(package));
            }
            data.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(data, new(file));
            var loaded = Assert.Single(WordSdk.GetTableFormulas(reopened, table.Id));
            Assert.Equal(changed with { Field = loaded.Field }, loaded);
            Assert.Equal((changed.Field.Id, changed.Field.Start, changed.Field.Length), (loaded.Field.Id, loaded.Field.Start, loaded.Field.Length));
            Assert.Equal(changed.Field.Definition, loaded.Field.Definition with { Arguments = changed.Field.Definition.Arguments });
            Assert.Empty(loaded.Field.Definition.Arguments);
            Assert.Empty(loaded.Field.ResultFields);
        }

        var pdf = await DocumentOutput.RenderPdfAsync(word.GetSnapshot(), "Calculated receipt");
        Assert.Contains("1,250.00", await DocumentOutput.ReadPdfTextAsync([.. pdf.Bytes], 1));
        Assert.True(WordSdk.RemoveTableFormula(word, table.Id, changed.Address).Changed);
        Assert.Empty(WordSdk.GetTableFormulas(word, table.Id));
        Assert.Equal("1,250.00", WordSdk.GetTable(word, table.Id).Rows[2].Cells[2].Paragraphs[0].Text);
        Assert.True(word.Undo());
        Assert.Equal(changed, Assert.Single(WordSdk.GetTableFormulas(word, table.Id)));
    }

    [Fact]
    public async Task ReopeningDocxRefreshesUnlockedKnownFieldsAndPreservesOtherNativeCodes()
    {
        var stale = Result("999", " =2^3 ", dirty: true);
        var locked = Result("100", " =5+1 ", locked: true);
        var unknown = Result("21", " =VendorCalculation(5) ");
        var advancedPicture = Result("0008", " =8 \\# \"0x\" ");
        var (document, table) = MakeTable(Row(stale, locked, unknown, advancedPicture));
        await using var word = WordSdk.FromDocument(document);
        using var bytes = new MemoryStream();
        await word.SaveCopyAsync(bytes, Format.Docx);
        bytes.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(bytes, new("stale-cache.docx"));

        var formulas = WordSdk.GetTableFormulas(reopened, table.Id);
        Assert.Equal(new[] { "8", "100", "21", "0008" }, formulas.Select(field => field.CachedResult));
        Assert.Equal(0, reopened.GetSnapshot().Revision);
        Assert.Equal(new[] { stale, locked, unknown, advancedPicture }.Select(paragraph => paragraph.Fields[0].Definition.Code),
            formulas.Select(info => info.Field.Definition.Code));
        Assert.True(formulas[1].Field.Definition.Locked);
        using var copy = new MemoryStream();
        await reopened.SaveCopyAsync(copy, Format.Docx);
        Assert.Equal(bytes.ToArray(), copy.ToArray());
    }

    [Fact]
    public async Task RefreshPreservesAnnotationsBetweenFieldsAndFollowsMergedAndBookmarkedCells()
    {
        var firstField = new TextField(Guid.NewGuid(), 0, 1, new(" =1000 ", Dirty: true));
        var lastField = new TextField(Guid.NewGuid(), 6, 1, new(" =20000 ", Dirty: true));
        var bookmark = new ParagraphBookmark(Guid.NewGuid(), "ReviewTarget", 2, 3);
        var paragraph = TextParagraph.Create() with
        {
            Runs = [new("1", new(Bold: true)), new(" tag "), new("2", new(Italic: true))],
            Fields = [firstField, lastField],
            Bookmarks = [bookmark]
        };
        var (document, table) = MakeTable(Row(paragraph, TextParagraph.Create(""), TextParagraph.Create("")));
        var rates = TextParagraph.Create("13") with { Bookmarks = [new(Guid.NewGuid(), "Rates", 0, 2)] };
        var second = new TextTable(Guid.NewGuid(), document.Paragraphs[0].Id, [120, 120],
            [Row(rates, TextParagraph.Create("5")), Row("", "")]);
        var note = new TextNote(Guid.NewGuid(), TextNoteKind.Footnote, paragraph.Id, 4, "Read together");
        var comment = new TextCommentThread(Guid.NewGuid(), new(paragraph.Id, 2, 3, "tag"),
            [new(Guid.NewGuid(), "Reviewer", "Check the label.")]);
        await using var word = WordSdk.FromDocument(document with { Tables = [table, second], Notes = [note], CommentThreads = [comment] });

        var updated = await WordSdk.UpdateFieldsAsync(word);
        Assert.Equal(2, updated.ChangedFields);
        var next = (TextDocument)word.GetSnapshot().Document;
        var nextParagraph = WordSdk.GetTable(word, table.Id).Rows[0].Cells[0].Paragraphs[0];
        Assert.Equal("1000 tag 20000", nextParagraph.Text);
        Assert.True(nextParagraph.Runs[0].Format.Bold);
        Assert.True(nextParagraph.Runs[^1].Format.Italic);
        Assert.Equal(bookmark with { Start = 5 }, Assert.Single(nextParagraph.Bookmarks));
        Assert.Equal(note with { Offset = 7 }, Assert.Single(next.Notes));
        Assert.Equal(comment.Anchor with { Start = 5 }, Assert.Single(next.CommentThreads).Anchor);
        Assert.False(WordSdk.UpdateTableFormulas(word).Changed);
        Assert.True(word.Undo());
        Assert.Equal(paragraph, WordSdk.GetTable(word, table.Id).Rows[0].Cells[0].Paragraphs[0]);
        Assert.True(word.Redo());

        WordSdk.MergeTableCells(word, second.Id, new(new(0, 0), new(1, 0)));
        WordSdk.SetTableFormula(word, table.Id, new(0, 1), "=SUM(Rates A1:A2)+Rates R1C2");
        Assert.Equal("18", WordSdk.GetTableFormulas(word, table.Id).Single(info => info.Address.Column == 1).CachedResult);
        WordSdk.SetTableFormula(word, table.Id, new(0, 2), "=Rates*2");
        Assert.Equal("26", WordSdk.GetTableFormulas(word, table.Id).Single(info => info.Address.Column == 2).CachedResult);
    }

    [Fact]
    public async Task CyclesAndInvalidAuthoringKeepRecoveryAtomicAndSupportLocalizedInputs()
    {
        var (document, table) = MakeTable(Row("", "", "", "Existing"));
        await using var word = WordSdk.FromDocument(document with { Proofing = new("de-DE") });
        WordSdk.SetTableFormula(word, table.Id, new(0, 0), "=B1");
        WordSdk.SetTableFormula(word, table.Id, new(0, 1), "=A1");
        Assert.All(WordSdk.GetTableFormulas(word, table.Id), field => Assert.Equal("#CYCLE!", field.CachedResult));
        Assert.True(word.Undo());
        Assert.Equal("0", Assert.Single(WordSdk.GetTableFormulas(word, table.Id)).CachedResult);
        WordSdk.SetTableFormula(word, table.Id, new(0, 1), "=SUM(1,25;2,5)", "0.00");
        Assert.Equal(new[] { "3,75", "3,75" }, WordSdk.GetTableFormulas(word, table.Id).Select(field => field.CachedResult));
        var source = word.GetSnapshot();
        Assert.Equal("INVALID_ARGUMENT", Assert.Throws<WorksSdkException>(() =>
            WordSdk.SetTableFormula(word, table.Id, new(0, 2), "=SUM(")).Diagnostic.Code);
        Assert.Equal("INVALID_ARGUMENT", Assert.Throws<WorksSdkException>(() =>
            WordSdk.SetTableFormula(word, table.Id, new(0, 3), "=1")).Diagnostic.Code);
        Assert.Equal(source, word.GetSnapshot());
    }

    private static TextParagraph Result(string cache, string code, bool locked = false, bool dirty = false) =>
        TextParagraph.Create(cache) with { Fields = [new(Guid.NewGuid(), 0, cache.Length, new(code, locked, dirty))] };

    private static TextTableRow Row(params string[] values) => Row(values.Select(value => TextParagraph.Create(value)).ToArray());

    private static TextTableRow Row(params TextParagraph[] paragraphs) =>
        new(Guid.NewGuid(), [.. paragraphs.Select(paragraph => new TextTableCell(Guid.NewGuid(), [paragraph]))]);

    private static (TextDocument Document, TextTable Table) MakeTable(params TextTableRow[] rows)
    {
        var body = TextParagraph.Create("Receipts");
        var table = new TextTable(Guid.NewGuid(), body.Id,
            Enumerable.Repeat(100d, rows[0].Cells.Length).ToImmutableArray(), [.. rows]);
        return (new TextDocument(Guid.NewGuid(), [body], new()) { Tables = [table] }, table);
    }
}
