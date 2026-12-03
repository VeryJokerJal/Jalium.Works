using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class RichTextFormatTests
{
    [Fact]
    public async Task ReadsAndSavesRtfByContentWithStableEditableObjects()
    {
        string path = Path.Combine(Path.GetTempPath(), $"works-rtf-{Guid.NewGuid():N}.rtf");
        try
        {
            byte[] fixture = Fixture();
            await File.WriteAllBytesAsync(path, fixture);
            await using var session = await WordSdk.OpenAsync(path);
            Assert.Equal(Format.Rtf, session.SourceFormat);
            Assert.Equal(".rtf", DocumentStore.Extension(Format.Rtf));
            var source = WordSdk.GetDocument(session);
            Assert.Equal("Operations", source.Paragraphs[0].Text);
            Assert.Equal(ParagraphRole.Heading, source.Paragraphs[0].Role);
            var text = source.Paragraphs[1];
            Assert.Equal("Quarterly budget 审批 😀", text.Text);
            var resolver = new TextStyleResolver(source.Styles);
            Assert.True(resolver.EffectiveRun(text.Runs[0].Format, resolver.ForParagraph(text)).Bold);
            Assert.Contains(text.Runs, run => run.Text == "budget" && run.Format is { Italic: true, Color: "#187857" });
            Assert.Equal("https://example.test/source", Assert.Single(source.Paragraphs[2].Links).Target);
            var bookmark = Assert.Single(text.Bookmarks);
            Assert.Equal(new TextRangePoint(source.Paragraphs[2].Id, 6), bookmark.End);
            Assert.Equal(63, source.Page.Top);
            Assert.Equal("Page 4", source.HeaderFooter!.Header!.Resolve(4, 12));
            Assert.Equal(4, source.FirstPageNumber);
            var markers = TextNumbering.Resolve(source);
            Assert.Equal("1.", markers[source.Paragraphs[3].Id].Text);
            Assert.Equal("2.", markers[source.Paragraphs[4].Id].Text);
            var outer = source.Tables.Single(table => table.ParentCellId is null);
            var inner = source.Tables.Single(table => table.ParentCellId is not null);
            Assert.Equal(2, outer.Rows[0].Cells[0].ColumnSpan);
            Assert.Equal(new CellRange(new(1, 0), new(2, 0)), Assert.Single(outer.VerticalMerges));
            Assert.Equal(outer.Rows[1].Cells[1].Id, inner.ParentCellId);
            Assert.Equal("May", inner.Rows[0].Cells[1].Paragraphs[0].Text);
            var picture = source.Paragraphs.SelectMany(item => item.Runs).Single(run => run.Picture is not null).Picture!;
            Assert.Equal("Budget chart", picture.AlternateText);
            Assert.Contains(session.Compatibility, item => item.Code == "RTF-METADATA");

            using var unchanged = new MemoryStream();
            await session.SaveCopyAsync(unchanged, Format.Rtf);
            Assert.Equal(fixture, unchanged.ToArray());
            Assert.True(WordSdk.ApplyReplace(session, WordSdk.PreviewReplace(session, new("budget"), "forecast")).Changed);
            Assert.True(WordSdk.SetTableCellText(session, inner.Id, new(0, 1), "June").Changed);
            Assert.False(session.PreviewSave(path).RequiresConfirmation);
            await session.SaveAsync(path);
            Assert.False(session.PreviewSave(path).RequiresConfirmation);
            Assert.Contains(session.PreviewSave(Format.Docx).Notices, item => item.Code == "RTF-METADATA");

            byte[] saved = await File.ReadAllBytesAsync(path);
            Assert.Contains("Synthetic operations", Encoding.ASCII.GetString(saved), StringComparison.Ordinal);
            using var encoded = new MemoryStream(saved);
            await using var reloaded = await WordSdk.OpenAsync(encoded, new WorksOpenOptions("renamed.docx"));
            Assert.Equal(Format.Rtf, reloaded.SourceFormat);
            var result = WordSdk.GetDocument(reloaded);
            Assert.Equal(source.Id, result.Id);
            Assert.Equal(source.Paragraphs.Select(item => item.Id), result.Paragraphs.Select(item => item.Id));
            Assert.Equal(source.Tables.Select(item => item.Id), result.Tables.Select(item => item.Id));
            Assert.Equal("Quarterly forecast 审批 😀", result.Paragraphs[1].Text);
            Assert.Equal(bookmark.Id, Assert.Single(result.Paragraphs[1].Bookmarks).Id);
            Assert.Equal("June", WordSdk.GetTable(reloaded, inner.Id).Rows[0].Cells[1].Paragraphs[0].Text);
            Assert.Equal("2.", TextNumbering.Resolve(result)[result.Paragraphs[4].Id].Text);
            Assert.Equal(source.Assets[picture.AssetId].Bytes.ToArray(), result.Assets[picture.AssetId].Bytes.ToArray());
            Assert.Equal("Page 4", result.HeaderFooter!.Header!.Resolve(4, 12));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task UnknownRtfObjectsRequireAnEditedCopyAndTruncatedBinaryIsRejected()
    {
        byte[] malformed = Encoding.ASCII.GetBytes(@"{\rtf1\ansi {\pict\pngblip\bin20 ab}}");
        Assert.Throws<InvalidDataException>(() => WorksClipboard.ReadRtf(malformed));
        const string fragment = @"{\rtf1\ansi Budget{\*\object {\*\objdata AABBCC}}\par}";
        byte[] original = Encoding.ASCII.GetBytes(fragment);
        string path = Path.Combine(Path.GetTempPath(), $"works-rtf-object-{Guid.NewGuid():N}.rtf");
        try
        {
            await File.WriteAllBytesAsync(path, original);
            await using var session = await WordSdk.OpenAsync(path);
            Assert.Contains(session.Compatibility, item => item.Code == "RTF-OBJECT");
            Assert.True(WordSdk.ApplyReplace(session, WordSdk.PreviewReplace(session, new("Budget"), "Forecast")).Changed);
            Assert.True(session.PreviewSave(path).RequiresConfirmation);
            await Assert.ThrowsAsync<WorksSdkException>(() => session.SaveAsync(path, new SaveOptions(AllowLoss: true)));
            Assert.Equal(original, await File.ReadAllBytesAsync(path));
            using var copy = new MemoryStream();
            await session.SaveCopyAsync(copy, Format.Rtf, allowLoss: true);
            copy.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(copy, new("copy.rtf"));
            Assert.Equal("Forecast", WordSdk.GetDocument(reopened).Paragraphs[0].Text);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task RtfClipboardCarriesEditableTextAndTableToAllThreeEditors()
    {
        byte[] fixture = Encoding.ASCII.GetBytes("""
            {\rtf1\ansi\uc1\pard\qr{\b \u20013?\u25991?}\par
            \trowd\cellx1600\cellx3200
            \pard\intbl A\cell 0012\cell\row
            \pard\plain tail\par}
            """);
        var source = WorksClipboard.ReadRtf(fixture);
        var first = Assert.IsType<WorksRichParagraph>(source.Blocks[0]).Paragraph;
        Assert.Equal("中文", first.Text);
        Assert.True(Assert.Single(first.Runs).Format.Bold);
        Assert.Equal(ParagraphAlignment.Right, first.Alignment);

        await using var word = WordSdk.Create();
        var point = new TextRangePoint(WordSdk.GetDocument(word).Paragraphs[0].Id, 0);
        var wordPreview = WordSdk.PreviewPasteRich(word, point, point, source);
        Assert.True(WordSdk.PasteRich(word, wordPreview, WorksPasteFormatting.KeepSource, acceptChanges: true).Changed);
        Assert.Equal("0012", Assert.Single(WordSdk.GetDocument(word).Tables).Rows[0].Cells[1].Paragraphs[0].Text);

        await using var excel = ExcelSdk.Create();
        var sheet = Assert.Single(ExcelSdk.GetDocument(excel).Sheets);
        var excelPreview = ExcelSdk.PreviewPasteRich(excel, sheet.Id, new(0, 0), source);
        Assert.True(ExcelSdk.PasteTable(excel, excelPreview, WorksPasteFormatting.KeepSource, acceptChanges: true).Changed);
        Assert.Equal("0012", ExcelSdk.GetDocument(excel).Sheets[0].Cells[new(1, 1)].Input);

        await using var deck = PowerPointSdk.Create();
        var slide = Assert.Single(PowerPointSdk.GetDocument(deck).Slides);
        var slidePreview = PowerPointSdk.PreviewPasteRich(deck, slide.Id, source);
        Assert.True(PowerPointSdk.PasteRich(deck, slidePreview, WorksPasteFormatting.KeepSource, acceptChanges: true).Changed);
        Assert.Contains(PowerPointSdk.GetDocument(deck).Slides[0].Objects, item => item.Kind == SlideObjectKind.Table);
    }

    private static byte[] Fixture()
    {
        var image = WorksClipboard.ReadBgra32([12, 52, 81, 255], 1, 1, 4).Asset;
        const string content = """
            {\rtf1\ansi\ansicpg1252\deff0\uc1
            {\fonttbl{\f0\fnil Calibri;}{\f1\fnil\fcharset134 SimSun;}}
            {\colortbl;\red24\green120\blue87;}
            {\stylesheet{\s0 Normal;}{\s1\sbasedon0\outlinelevel0\b Review;}{\*\cs20\i Note;}}
            {\*\listtable{\list\listtemplateid100\listsimple1
            {\listlevel\levelnfc0\leveljc0\levelfollow0\levelstartat1{\leveltext\'02\'00.;}{\levelnumbers\'01;}\fi-360\li720}\listid10}}
            {\*\listoverridetable{\listoverride\listid10\listoverridecount0\ls1}}
            {\info{\title Synthetic operations}{\author Test fixture}}
            {\upr{\*\fchars !)}{\*\ud\uc0{\*\fchars \u65281)}}}
            \paperw11906\paperh16838\margl1080\margt1260\margr1160\margb1340\pgnstart4
            \sectd\pgnstarts4
            {\header\pard\qc Page {\field{\*\fldinst PAGE}{\fldrslt 1}}\par}
            \pard\plain\s1 Operations\par
            \pard\plain{\*\bkmkstart ReviewRange}{\b Quarterly} {\i\cf1 budget} {\f1 \'c9\'f3\'c5\'fa} \u-10179?\u-8704?\par
            \pard\plain{\field{\*\fldinst HYPERLINK "https://example.test/source"}{\fldrslt Source}}{\*\bkmkend ReviewRange}\par
            \pard\plain\ls1\ilvl0 First milestone\par
            \pard\plain\ls1\ilvl0 Second milestone\par
            \trowd\trhdr\cellx6000\cellx9000
            \pard\plain\intbl Summary\cell Status\cell
            \trowd\trhdr\cellx6000\cellx9000\row
            \trowd\clvmgf\cellx3000\cellx6000\cellx9000
            \pard\plain\intbl Draft\cell Evidence\par
            \pard\plain\intbl\itap2 April\nestcell{\nonesttables\par}
            \pard\plain\intbl\itap2 May\nestcell{\nonesttables\par}
            {\*\nesttableprops\trowd\lastrow\cellx1000\cellx2000\nestrow}
            \pard\plain\intbl\itap1\cell End\cell
            \trowd\clvmgf\cellx3000\cellx6000\cellx9000\row
            \trowd\clvmrg\cellx3000\cellx6000\cellx9000
            \pard\plain\intbl\cell Detail\cell Done\cell
            \trowd\lastrow\clvmrg\cellx3000\cellx6000\cellx9000\row
            \pard\plain{\pict{\*\picprop{\sp{\sn wzDescription}{\sv Budget chart}}}
            \pngblip\picw1\pich1\picwgoal480\pichgoal480 %PNG%}\par}
            """;
        return Encoding.ASCII.GetBytes(content.Replace("%PNG%", Convert.ToHexString(image.Bytes.AsSpan()), StringComparison.Ordinal));
    }
}
