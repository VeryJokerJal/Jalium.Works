using System.Text;
using System.Text.RegularExpressions;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class RichTextSectionTests
{
    [Fact]
    public async Task NativeSectionDescriptorsKeepSeparateBreaksOverridesAndLinkedStories()
    {
        using var source = Rtf("""
            {\rtf1\ansi\paperw12000\paperh16000\margl1000\margr1200\margt1440\margb1440\facingp
            \sectd\titlepg\headery400\footery440
            {\headerr\pard{\b Regular}\tab{\ul\chpgn}\par}{\headerl\pard Even\par}
            {\headerf\pard Opening\par}{\footerr\pard Shared footer\par}
            \pard Section one\sect
            \sectd\sbknone\cols2\colsx400\linebetcol\colno1\colw4000\colsr400\colno2\colw5400
            \linemod2\linestarts5\linerestart\linex240
            \pard\noline Section two\sect
            \sbkcol\pard Next column\sect
            \sectd\sbkodd\lndscpsxn\pgwsxn16000\pghsxn12000\marglsxn1260\headery560\titlepg\pgnrestart\pgnstarts9
            {\headerr\pard{\b Changed}\par}{\footerr\pard\par}
            \pard Chapter four\sect
            \sectd\sbkeven\pard Final chapter\par}
            """);
        await using var session = await WordSdk.OpenAsync(source, new("native.rtf"));
        Assert.Empty(session.Compatibility);
        var document = WordSdk.GetDocument(session);
        Assert.Equal(new[] { "Section one", "Section two", "Next column", "Chapter four", "Final chapter" }, document.Paragraphs.Select(p => p.Text));
        Assert.True(document.Paragraphs[1].SuppressLineNumbering);
        Assert.False(document.Paragraphs[2].SuppressLineNumbering);
        var layout = document.GetSectionLayouts();
        Assert.Equal(new[] { TextSectionStart.NextPage, TextSectionStart.Continuous, TextSectionStart.NextColumn,
            TextSectionStart.OddPage, TextSectionStart.EvenPage }, layout.Select(section => section.Start));
        Assert.Equal(new[] { new TextColumn(200, 20), new TextColumn(270) }, layout[1].Columns.GetColumns(layout[1].Page));
        Assert.True(layout[1].Columns.Separator);
        Assert.Same(layout[1].Columns, layout[2].Columns);
        Assert.Equal(new TextLineNumbering(5, 2, 12, TextLineNumberRestart.Section), layout[2].LineNumbering);
        Assert.Null(document.SectionBreaks[1].Columns);
        Assert.Null(document.SectionBreaks[1].Page);
        Assert.NotSame(layout[2].Columns, layout[3].Columns);
        Assert.Equal(800, layout[3].Page.Width);
        Assert.Equal(600, layout[3].Page.Height);
        Assert.Equal(63, layout[3].Page.Left);
        Assert.Equal(20, layout[0].HeaderFooter!.HeaderDistance);
        Assert.Equal(36, layout[1].HeaderFooter!.HeaderDistance);
        Assert.Equal(28, layout[3].HeaderFooter!.HeaderDistance);
        Assert.Equal(9, layout[3].PageNumberStart);
        Assert.Equal(600, layout[4].Page.Width);
        Assert.Null(layout[4].PageNumberStart);
        Assert.Null(layout[4].LineNumbering);
        Assert.False(layout[2].HeaderFooter!.DifferentFirstPage);
        Assert.True(layout[3].HeaderFooter!.DifferentFirstPage);
        Assert.True(layout[4].HeaderFooter!.DifferentEvenPages);
        Assert.Equal("Regular\t3", layout[1].HeaderFooter!.Header!.Resolve(3, 7));
        Assert.Equal("Opening", layout[3].HeaderFooter!.FirstHeader!.Template);
        Assert.True(WordSdk.GetPageBand(session, document.Paragraphs[2].Id, true, TextPageVariant.First).IsLinked);
        var blank = WordSdk.GetPageBand(session, document.Paragraphs[2].Id, false, TextPageVariant.Regular);
        Assert.False(blank.IsLinked);
        Assert.Equal("", blank.Content!.Template);
        Assert.Equal(new(new RunningPageText(""), 4, IsLinked: true),
            WordSdk.GetPageBand(session, document.Paragraphs[3].Id, false, TextPageVariant.Regular));

        Assert.True(WordSdk.RemoveSectionBreak(session, document.Paragraphs[2].Id).Changed);
        var afterRemoval = WordSdk.GetDocument(session).GetSectionLayouts();
        Assert.Equal(layout[3].Page, afterRemoval[2].Page);
        Assert.Equal(9, afterRemoval[2].PageNumberStart);
        Assert.True(session.Undo());
        await using var export = WordSdk.FromDocument(WordSdk.GetDocument(session));
        using var copy = new MemoryStream();
        await export.SaveCopyAsync(copy, Format.Rtf);
        string[] sections = Regex.Split(Encoding.ASCII.GetString(copy.ToArray()), @"\\sect(?![a-z])");
        Assert.Equal(5, sections.Length);
        Assert.Contains(@"\sbkcol", sections[2], StringComparison.Ordinal);
        Assert.DoesNotContain(@"{\headerr", sections[2], StringComparison.Ordinal);
        Assert.Contains(@"{\footerr", sections[3], StringComparison.Ordinal);
        Assert.Contains(@"\pgnrestart \pgnstarts9", sections[3], StringComparison.Ordinal);
        Assert.Contains(@"\sectd \sbkeven", sections[4], StringComparison.Ordinal);
        Assert.Contains(@"\pgncont", sections[4], StringComparison.Ordinal);
        copy.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(copy, new("written.rtf"));
        var restored = WordSdk.GetDocument(reopened);
        Assert.Equal(document.Paragraphs.Select(p => p.Id), restored.Paragraphs.Select(p => p.Id));
        Assert.Equal(document.SectionBreaks.Select(s => s.AfterParagraphId), restored.SectionBreaks.Select(s => s.AfterParagraphId));
        Assert.Null(restored.SectionBreaks[1].Page);
        Assert.Null(restored.SectionBreaks[1].Columns);
        Assert.Equal<TextColumn>(layout[2].Columns.CustomColumns, restored.GetSectionLayouts()[2].Columns.CustomColumns);
        Assert.Equal(layout[4].Page, restored.GetSectionLayouts()[4].Page);
        Assert.Equal(blank, WordSdk.GetPageBand(reopened, document.Paragraphs[2].Id, false, TextPageVariant.Regular));
    }

    [Fact]
    public async Task SectionMarksBetweenTablesUseDistinctBodyParagraphsAndPreserveTableOrder()
    {
        using var source = Rtf("""
            {\rtf1\ansi\sectd\pard Before\par
            \trowd\cellx2000\pard\intbl Previous table\cell\row
            \pard\sect
            \sectd\sbkpage
            \trowd\cellx2000\pard\intbl Next table\cell\row
            \pard Later\par\pard\sect
            \sectd\sbkpage\pard End\par}
            """);
        await using var session = await WordSdk.OpenAsync(source, new("tables-between-sections.rtf"));
        var document = WordSdk.GetDocument(session);
        Assert.Equal(new[] { "Before", "", "Later", "", "End" }, document.Paragraphs.Select(p => p.Text));
        Assert.Equal(new[] { document.Paragraphs[1].Id, document.Paragraphs[3].Id }, document.SectionBreaks.Select(s => s.AfterParagraphId));
        Assert.Equal(new[] { (Guid?)document.Paragraphs[0].Id, document.Paragraphs[1].Id }, document.Tables.Select(t => t.AfterParagraphId));
        await using var export = WordSdk.FromDocument(document);
        using var output = new MemoryStream();
        await export.SaveCopyAsync(output, Format.Rtf);
        output.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(output, new("saved-tables.rtf"));
        var saved = WordSdk.GetDocument(reopened);
        Assert.Equal(document.Paragraphs.Select(p => p.Id), saved.Paragraphs.Select(p => p.Id));
        Assert.Equal(document.Tables.Select(t => (t.Id, t.AfterParagraphId)), saved.Tables.Select(t => (t.Id, t.AfterParagraphId)));
        Assert.Equal(document.SectionBreaks.Select(s => s.AfterParagraphId), saved.SectionBreaks.Select(s => s.AfterParagraphId));
    }

    [Fact]
    public async Task ChangingFromCustomToEqualColumnsClearsInheritedNativeWidths()
    {
        using var source = Rtf("""
            {\rtf1\ansi\paperw10800\paperh14400\margl720\margr960
            \sectd\cols2\colsx360\linebetcol\colno1\colw3500\colsr360\colno2\colw5260\pard Custom columns\sect
            \sbkpage\pgwsxn15200\pghsxn10400\lndscpsxn\cols2\colsx480\pard Wider page\par}
            """);
        await using var session = await WordSdk.OpenAsync(source, new("column-inheritance.rtf"));
        var document = WordSdk.GetDocument(session);
        var layout = document.GetSectionLayouts();
        Assert.Equal<TextColumn>(layout[0].Columns.CustomColumns, layout[1].Columns.CustomColumns);
        Assert.Equal(new[] { new TextColumn(175, 18), new TextColumn(263) }, layout[1].Columns.GetColumns(layout[1].Page));
        Assert.True(WordSdk.SetSectionBreak(session, document.SectionBreaks[0] with { Columns = new(2, 24) }).Changed);
        using var copy = new MemoryStream();
        await session.SaveCopyAsync(copy, Format.Rtf);
        string[] sections = Regex.Split(Encoding.ASCII.GetString(copy.ToArray()), @"\\sect(?![a-z])");
        Assert.Contains(@"\sectd \sbkpage \lndscpsxn", sections[1], StringComparison.Ordinal);
        Assert.DoesNotContain(@"\colno", sections[1], StringComparison.Ordinal);
        copy.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(copy, new("equal-columns.rtf"));
        var result = WordSdk.GetDocument(reopened).GetSectionLayouts()[1];
        Assert.Equal(layout[1].Page, result.Page);
        Assert.Equal(new TextColumnLayout(2, 24), result.Columns);
        Assert.Equal(new[] { new TextColumn(326, 24), new TextColumn(326) }, result.Columns.GetColumns(result.Page));
    }

    [Fact]
    public async Task RtfSavePreviewReportsActualLossesInLaterSections()
    {
        var first = TextParagraph.Create("First");
        var before = new TextDocument(Guid.NewGuid(), [first, TextParagraph.Create("Second")], new())
        {
            SectionBreaks =
            [
                new(first.Id, TextSectionStart.NextPage, new PageSetup() { Gutter = 12, GutterOnRight = true },
                    new(Header: RunningPageText.FromParagraphs([
                        new([new(RunningField.Text, "Spacing") { Format = new() { CharacterSpacing = 1 } }])
                    ])))
                {
                    DocumentGrid = new(), LineNumbering = new(Distance: 0)
                }
            ]
        };
        await using var session = WordSdk.FromDocument(before);
        var preview = session.PreviewSave(Format.Rtf);
        Assert.True(preview.RequiresConfirmation);
        Assert.Contains(preview.Notices, notice => notice.Code == "EXPORT-RTF-PAGE");
        Assert.Contains(preview.Notices, notice => notice.Code == "EXPORT-RTF-GUTTER-SIDE");
        Assert.Contains(preview.Notices, notice => notice.Code == "EXPORT-RTF-LINE-DISTANCE");
        Assert.Contains(preview.Notices, notice => notice.Code == "EXPORT-RTF-BAND-FORMAT");
    }

    private static MemoryStream Rtf(string content) => new(Encoding.ASCII.GetBytes(content));
}
