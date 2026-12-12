using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using SkiaSharp;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;
using PdfDocument = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class WordParagraphLayoutTests
{
    [Fact]
    public void TextTabsSkipDecorationsClearsAndListStopsAndResumeTheDocumentGrid()
    {
        var center = new TextTabStop(60, TextTabAlignment.Center);
        var amount = new TextTabStop(120, TextTabAlignment.Decimal, TextTabLeader.Hyphen);
        ImmutableArray<TextTabStop> stops = [amount, new(10, TextTabAlignment.Bar), new(20, TextTabAlignment.Clear),
            new(30, TextTabAlignment.Number), center];
        Assert.Equal(center, TextTabStop.Next(stops, 0, 30));
        Assert.Equal(amount, TextTabStop.Next(stops, 59.99, 30));
        Assert.Equal(new TextTabStop(150), TextTabStop.Next(stops, 119.99, 30));
        Assert.Equal(new TextTabStop(180), TextTabStop.Next(stops, 150, 30));
        Assert.Equal(18, center.FieldOffset(36, 14));
        Assert.Equal(14, amount.FieldOffset(36, 14));
        Assert.Equal(36, amount.FieldOffset(36, null));
        Assert.Equal(36, new TextTabStop(60, TextTabAlignment.Right).FieldOffset(36, 14));
        Assert.Equal(0, new TextTabStop(60).FieldOffset(36, 14));
        Assert.Equal(",", TextTabStop.DecimalSymbol("de-DE"));
        Assert.Equal(".", TextTabStop.DecimalSymbol(null));
        Assert.Equal(".", TextTabStop.DecimalSymbol("invalid!"));
    }

    [Fact]
    public void LeadersLeaveSpaceForTheAdjacentGlyphsEvenWhenTheFieldIsCrowded()
    {
        Assert.Empty(DocumentOutput.TabLeaderMarks(TextTabLeader.None, 11, 20, 40, 60));
        foreach (var leader in Enum.GetValues<TextTabLeader>().Where(value => value != TextTabLeader.None))
        {
            Assert.Empty(DocumentOutput.TabLeaderMarks(leader, 11, 20, 1, 60));
            var marks = DocumentOutput.TabLeaderMarks(leader, 11, 20, 40, 60).ToArray();
            Assert.NotEmpty(marks);
            Assert.All(marks, mark => Assert.True(mark.Left > 20 && mark.Right < 60 && mark.Width > 0 && mark.Height > 0));
            Assert.True(marks.Zip(marks.Skip(1)).All(pair => pair.First.Right <= pair.Second.Left));
        }
    }

    [Fact]
    public void TabDraftAddsMovesAndRemovesStopsWithoutChangingItsSource()
    {
        var inheritedStop = new TextTabStop(72, TextTabAlignment.Center, TextTabLeader.Dot);
        var localStop = new TextTabStop(96, TextTabAlignment.Right, TextTabLeader.Hyphen);
        ImmutableArray<TextTabStop> inherited = [inheritedStop];
        ImmutableArray<TextTabStop> original = [localStop];
        var newStop = new TextTabStop(140, TextTabAlignment.Bar);
        var added = WordParagraphTabs.Set(original, inherited, newStop, requireVacant: true);
        Assert.Equal(WordParagraphTabError.None, added.Error);
        Assert.Equal(new[] { inheritedStop, localStop, newStop }, WordParagraphTabs.Visible(added.Stops, inherited).AsEnumerable());

        var samePosition = WordParagraphTabs.Move(added.Stops, inherited, 96, 96.01);
        Assert.Equal(WordParagraphTabError.None, samePosition.Error);
        Assert.Equal(added.Stops.AsEnumerable(), samePosition.Stops.AsEnumerable());
        var occupied = WordParagraphTabs.Move(added.Stops, inherited, 96, 72.01);
        Assert.Equal(WordParagraphTabError.Occupied, occupied.Error);
        Assert.Equal(added.Stops.AsEnumerable(), occupied.Stops.AsEnumerable());

        var movedStop = inheritedStop with { Position = 80 };
        var clear = new TextTabStop(72, TextTabAlignment.Clear);
        var moved = WordParagraphTabs.Move(added.Stops, inherited, 72, 80);
        Assert.Equal(WordParagraphTabError.None, moved.Error);
        Assert.Equal(new[] { clear, movedStop, localStop, newStop }, moved.Stops.AsEnumerable());
        Assert.Equal(new[] { movedStop, localStop, newStop }, WordParagraphTabs.Visible(moved.Stops, inherited).AsEnumerable());

        var removed = WordParagraphTabs.Remove(moved.Stops, inherited, 80);
        Assert.Equal(WordParagraphTabError.None, removed.Error);
        Assert.Equal(new[] { clear, localStop, newStop }, removed.Stops.AsEnumerable());
        var removedInherited = WordParagraphTabs.Remove(added.Stops, inherited, 72);
        Assert.Equal(WordParagraphTabError.None, removedInherited.Error);
        Assert.Equal(removed.Stops.AsEnumerable(), removedInherited.Stops.AsEnumerable());
        var overridden = WordParagraphTabs.Set(added.Stops, inherited, inheritedStop with { Alignment = TextTabAlignment.Left });
        Assert.Equal(WordParagraphTabError.None, overridden.Error);
        var removedOverride = WordParagraphTabs.Remove(overridden.Stops, inherited, 72.01);
        Assert.Equal(WordParagraphTabError.None, removedOverride.Error);
        Assert.Equal(removed.Stops.AsEnumerable(), removedOverride.Stops.AsEnumerable());
        Assert.Equal(localStop, Assert.Single(original));
        Assert.Equal(inheritedStop, Assert.Single(inherited));
    }

    [Fact]
    public void ListNumberStopsRetainTheirAlignmentAndUseTheListLevelPositionRange()
    {
        var marker = new TextTabStop(72, TextTabAlignment.Number);
        var separate = new TextTabStop(156, TextTabAlignment.Right, TextTabLeader.Underline);
        ImmutableArray<TextTabStop> original = [marker, separate];

        var body = WordParagraphTabs.Move(original, [], 72, 1800);
        Assert.Equal(WordParagraphTabError.Invalid, body.Error);
        Assert.Equal(original.AsEnumerable(), body.Stops.AsEnumerable());

        var moved = WordParagraphTabs.Move(original, [], 72, 1800, forListLevel: true);
        Assert.Equal(WordParagraphTabError.None, moved.Error);
        Assert.Equal(new[] { separate, marker with { Position = 1800 } }, moved.Stops.AsEnumerable());
    }

    [Fact]
    public void FullDraftAllowsMovingOrReplacingAnExistingStopWithoutGrowing()
    {
        const int limit = 64;
        var full = Enumerable.Range(1, limit).Select(index => new TextTabStop(index * 5)).ToImmutableArray();
        var extra = WordParagraphTabs.Set(full, [], new TextTabStop(330), requireVacant: true);
        Assert.Equal(WordParagraphTabError.Limit, extra.Error);
        Assert.Equal(full.AsEnumerable(), extra.Stops.AsEnumerable());

        var replacement = new TextTabStop(5, TextTabAlignment.Decimal, TextTabLeader.Dot);
        var replaced = WordParagraphTabs.Set(full, [], replacement);
        Assert.Equal(WordParagraphTabError.None, replaced.Error);
        Assert.Equal(limit, replaced.Stops.Length);
        Assert.Equal(replacement, replaced.Stops[0]);
        var moved = WordParagraphTabs.Move(replaced.Stops, [], 5, 330);
        Assert.Equal(WordParagraphTabError.None, moved.Error);
        Assert.Equal(limit, moved.Stops.Length);
        Assert.Equal(replacement with { Position = 330 }, moved.Stops[^1]);
    }

    [Fact]
    public async Task NativeFormatsPreserveDirectLayoutStyleInheritanceAndTabClears()
    {
        var baseTab = new TextTabStop(72, TextTabAlignment.Center);
        var subsectionTab = new TextTabStop(164, TextTabAlignment.Right, TextTabLeader.Hyphen);
        var paragraph = TextParagraph.Create("Price\t120.25") with { StyleId = "Price" };
        var cellText = TextParagraph.Create("Rate\tValue");
        var table = new TextTable(Guid.NewGuid(), paragraph.Id, [220],
            [new TextTableRow(Guid.NewGuid(), [new TextTableCell(Guid.NewGuid(), [cellText])])]);
        var document = Document(paragraph) with
        {
            Styles = new([new("Normal", "Normal", Properties: new() { ParagraphLayout = new() { Tabs = [baseTab] } }),
                new("Price", "Price", "Normal", new(SpaceBefore: 9) { ParagraphLayout = new(RightIndent: 12) { Tabs = [subsectionTab] } })], "Normal"),
            Tables = [table]
        };
        var decimalTab = new TextTabStop(120, TextTabAlignment.Decimal, TextTabLeader.Dot);
        var clearTab = new TextTabStop(72, TextTabAlignment.Clear);
        ImmutableArray<TextTabStop> inherited = [baseTab, subsectionTab];
        var moved = WordParagraphTabs.Move([], inherited, baseTab.Position, decimalTab.Position);
        Assert.Equal(WordParagraphTabError.None, moved.Error);
        var changed = WordParagraphTabs.Set(moved.Stops, inherited, decimalTab);
        Assert.Equal(WordParagraphTabError.None, changed.Error);
        var direct = new TextParagraphLayout(LeftIndent: 30, FirstLineIndent: -12, SpaceAfter: 7,
            LineSpacing: new(TextLineSpacingRule.Exact, 23)) { Tabs = changed.Stops };
        await using var session = WordSdk.FromDocument(document);
        Assert.True(WordSdk.SetParagraphLayout(session, paragraph.Id, direct, ParagraphAlignment.Left).Changed);
        Assert.True(WordSdk.SetParagraphLayout(session, cellText.Id, new(LeftIndent: 11, LineSpacing: new(TextLineSpacingRule.AtLeast, 20))).Changed);
        Assert.True(WordSdk.SetDefaultTabWidth(session, 30).Changed);
        Assert.True(session.Undo());
        Assert.Null(WordSdk.GetDocument(session).DefaultTabWidth);
        Assert.True(session.Redo());

        foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            if (format == EngineFormat.Docx)
            {
                using var package = WordprocessingDocument.Open(new MemoryStream(stream.ToArray()), false);
                Assert.Empty(new OpenXmlValidator().Validate(package));
                stream.Position = 0;
                using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
                using var body = zip.GetEntry("word/document.xml")!.Open();
                var xml = XDocument.Load(body);
                var ns = xml.Root!.Name.Namespace;
                var space = xml.Descendants(ns + "spacing").First();
                Assert.Equal("460", (string?)space.Attribute(ns + "line"));
                Assert.Equal("exact", (string?)space.Attribute(ns + "lineRule"));
                Assert.Equal("240", (string?)xml.Descendants(ns + "ind").First().Attribute(ns + "hanging"));
                Assert.Equal(new[] { "clear", "decimal" }, xml.Descendants(ns + "tab").Where(tab => tab.Parent?.Name == ns + "tabs")
                    .Select(tab => (string?)tab.Attribute(ns + "val")));
            }
            stream.Position = 0;
            await using var opened = await WordSdk.OpenAsync(stream, new WorksOpenOptions("paragraphs" + DocumentStore.Extension(format)));
            Assert.Empty(opened.Compatibility);
            var loaded = WordSdk.GetDocument(opened);
            var bodyModel = Assert.Single(loaded.Paragraphs);
            var cell = Assert.Single(loaded.Tables[0].Rows[0].Cells[0].Paragraphs);
            Assert.Equal(30, loaded.DefaultTabWidth);
            Assert.True(bodyModel.ExplicitAlignment);
            Assert.Equal(direct.LineSpacing, bodyModel.Layout?.LineSpacing);
            Assert.Equal(-12, bodyModel.Layout?.FirstLineIndent);
            Assert.Equal("Price\t120.25", bodyModel.Text);
            var effective = WordSdk.GetEffectiveParagraphLayout(opened, bodyModel.Id);
            Assert.Equal(12, effective.RightIndent);
            Assert.Equal(9, effective.SpaceBefore);
            Assert.Equal(new[] { clearTab, decimalTab, subsectionTab }, effective.Tabs.AsEnumerable());
            Assert.Equal(11, WordSdk.GetEffectiveParagraphLayout(opened, cell.Id).LeftIndent);

            var output = await DocumentOutput.RenderPdfAsync(opened.GetSnapshot(), "Reopened tab positions");
            using var pdf = PdfDocument.Open(output.Bytes);
            var radix = Assert.Single(pdf.GetPage(1).Letters, letter => letter.Value == ".");
            Assert.InRange(radix.StartBaseLine.X, 155.5, 156.5);
        }
    }

    [Fact]
    public async Task DirectionOverridesInheritIndependentlyOfAlignmentAndSurviveBothNativeFormats()
    {
        var inherited = TextParagraph.Create("ABC שלום 12") with { StyleId = "Report" };
        var ltr = TextParagraph.Create(inherited.Text) with
        {
            StyleId = "Report", Layout = new(SpaceBefore: 6) { Tabs = [new(80)] }
        };
        var cell = TextParagraph.Create("ABC سعر 42");
        var source = Document(inherited, ltr) with
        {
            Styles = new([new("Normal", "Normal"), new("Base", "RTL", "Normal",
                new(Alignment: ParagraphAlignment.Start) { ParagraphLayout = new(LeftIndent: 18) { RightToLeft = true } }),
                new("Report", "Report", "Base", new() { ParagraphLayout = new(FirstLineIndent: 6) })], "Normal"),
            Tables = [new(Guid.NewGuid(), ltr.Id, [210], [new(Guid.NewGuid(), [new(Guid.NewGuid(), [cell])])])]
        };
        await using var session = WordSdk.FromDocument(source);
        long revision = session.GetSnapshot().Revision;
        Assert.True(WordSdk.GetEffectiveParagraphLayout(session, inherited.Id).RightToLeft);
        Assert.True(WordSdk.SetParagraphDirection(session, ltr.Id, false, revision).Changed);
        Assert.Throws<WorksSdkException>(() => WordSdk.SetParagraphDirection(session, cell.Id, true, revision));
        Assert.False(WordSdk.SetParagraphDirection(session, ltr.Id, false).Changed);
        Assert.True(WordSdk.SetParagraphDirection(session, ltr.Id, null).Changed);
        Assert.True(WordSdk.GetEffectiveParagraphLayout(session, ltr.Id).RightToLeft);
        Assert.Equal(ltr.Layout, WordSdk.GetDocument(session).Paragraphs[1].Layout);
        Assert.True(session.Undo());
        Assert.False(WordSdk.GetEffectiveParagraphLayout(session, ltr.Id).RightToLeft);
        Assert.True(WordSdk.SetParagraphDirection(session, cell.Id, true).Changed);
        foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            if (format == EngineFormat.Docx)
            {
                using var file = WordprocessingDocument.Open(new MemoryStream(stream.ToArray()), false);
                Assert.Empty(new OpenXmlValidator(global::DocumentFormat.OpenXml.FileFormatVersions.Office2019).Validate(file));
                stream.Position = 0;
                using var package = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
                using var body = package.GetEntry("word/document.xml")!.Open();
                var xml = XDocument.Load(body);
                var ns = xml.Root!.Name.Namespace;
                Assert.Equal(new[] { "0", "1" }, xml.Descendants(ns + "bidi").Select(e => (string?)e.Attribute(ns + "val")));
            }
            stream.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(stream, new WorksOpenOptions("directions" + DocumentStore.Extension(format)));
            Assert.Empty(reopened.Compatibility);
            var document = WordSdk.GetDocument(reopened);
            var first = document.Paragraphs[0];
            var second = document.Paragraphs[1];
            var inCell = document.Tables[0].Rows[0].Cells[0].Paragraphs[0];
            Assert.Null(first.Layout?.RightToLeft);
            Assert.True(WordSdk.GetEffectiveParagraphLayout(reopened, first.Id).RightToLeft);
            Assert.False(WordSdk.GetEffectiveParagraphLayout(reopened, second.Id).RightToLeft);
            Assert.Equal(6, second.Layout?.SpaceBefore);
            Assert.Equal(80, Assert.Single(second.Layout!.Tabs).Position);
            Assert.True(inCell.Layout?.RightToLeft);
            var page = await WordSdk.GetPageTextLayoutAsync(reopened, 1);
            var left = Assert.Single(page.GetSelectionBounds(new(second.Id, 0), new(second.Id, 1)));
            var right = Assert.Single(page.GetSelectionBounds(new(first.Id, 0), new(first.Id, 3)));
            Assert.InRange(left.X, 59.9, 60.1);
            Assert.InRange(right.Right, 299.9, 300.1);
            Assert.True(right.X > Assert.Single(page.GetSelectionBounds(new(first.Id, 4), new(first.Id, 5))).Right);
            Assert.True(Assert.Single(page.GetSelectionBounds(new(inCell.Id, 0), new(inCell.Id, 1))).X >
                Assert.Single(page.GetSelectionBounds(new(inCell.Id, 4), new(inCell.Id, 5))).X);
            Assert.Equal(inherited.Text, page.GetSelectionText(new(first.Id, first.Text.Length), new(first.Id, 0)));
        }
    }

    [Theory]
    [InlineData(ParagraphAlignment.Start, true)]
    [InlineData(ParagraphAlignment.End, false)]
    [InlineData(ParagraphAlignment.Left, false)]
    [InlineData(ParagraphAlignment.Right, true)]
    [InlineData(ParagraphAlignment.Justify, true)]
    public async Task RightToLeftParagraphResolvesPhysicalAndLogicalEdgesOnEveryLine(ParagraphAlignment alignment, bool onRight)
    {
        var row = TextParagraph.Create("ABC 123\nABC 123") with
        {
            Layout = new(LeftIndent: 20, RightIndent: 8, FirstLineIndent: 12) { RightToLeft = true },
            Alignment = alignment, ExplicitAlignment = alignment == ParagraphAlignment.Left
        };
        await using var session = WordSdk.FromDocument(Document(row));
        var page = await WordSdk.GetPageTextLayoutAsync(session, 1);
        var first = Assert.Single(page.GetSelectionBounds(new(row.Id, 0), new(row.Id, 7)));
        var second = Assert.Single(page.GetSelectionBounds(new(row.Id, 8), new(row.Id, 15)));
        Assert.InRange(Math.Abs(onRight ? first.Right - 292 : first.X - 44), 0, .1);
        Assert.InRange(Math.Abs(onRight ? second.Right - 304 : second.X - 44), 0, .1);
        Assert.True(first.Y < second.Y);
    }

    [Fact]
    public async Task RtlDecimalTabMeasuresTheSeparatorFromTheRightEdgeAndKeepsTheSourceNumbers()
    {
        var row = TextParagraph.Create("سعر\t123.50") with
        {
            Layout = new(LeftIndent: 12) { RightToLeft = true, Tabs = [new(136, TextTabAlignment.Decimal, TextTabLeader.Dot)] }
        };
        await using var session = WordSdk.FromDocument(Document(row));
        var page = await WordSdk.GetPageTextLayoutAsync(session, 1);
        var dot = Assert.Single(page.GetSelectionBounds(new(row.Id, 7), new(row.Id, 8)));
        Assert.InRange(dot.X, 187.9, 188.1);
        var label = Assert.Single(page.GetSelectionBounds(new(row.Id, 0), new(row.Id, 3)));
        Assert.InRange(label.Right, 311.9, 312.1);
        Assert.Equal(row.Text, page.GetSelectionText(new(row.Id, 0), new(row.Id, row.Text.Length)));
        var output = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "RTL amount");
        using var pdf = PdfDocument.Open(output.Bytes);
        Assert.InRange(Assert.Single(pdf.GetPage(1).Letters, glyph => glyph.Value == ".").StartBaseLine.X, 187.5, 188.5);
    }

    [Fact]
    public async Task ListDirectionAppliesOnlyToTheChosenInstanceAndCanBeOverriddenInTheBody()
    {
        var level = new TextListLevel(0, TextListFormat.Decimal, "%1.");
        var style = new TextListStyle(Guid.NewGuid(), [level]);
        var list = new TextListInstance(Guid.NewGuid(), style.Id, []);
        var other = new TextListInstance(Guid.NewGuid(), style.Id, []);
        var first = TextParagraph.Create("Revenue 123") with { Numbering = new(list.Id, 0) };
        var second = TextParagraph.Create("Expenses 45") with
            { Numbering = new(list.Id, 0), Layout = new() { RightToLeft = false } };
        var peer = TextParagraph.Create("Unrelated") with { Numbering = new(other.Id, 0) };
        await using var session = WordSdk.FromDocument(Document(first, second, peer) with
            { ListStyles = [style], Lists = [list, other], IgnoreHangingIndentForNumberingTab = true });
        var geometry = new TextParagraphLayout(LeftIndent: 42, FirstLineIndent: -24)
            { RightToLeft = true, Tabs = [new(54, TextTabAlignment.Number)] };
        Assert.True(WordSdk.SetListLevelLayout(session, list.Id, 0, geometry, ParagraphAlignment.Start).Changed);
        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, EngineFormat.Docx);
        stream.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(stream, new WorksOpenOptions("direction-list.docx"));
        Assert.Empty(reopened.Compatibility);
        var rows = WordSdk.GetDocument(reopened).Paragraphs;
        Assert.True(WordSdk.GetEffectiveParagraphLayout(reopened, rows[0].Id).RightToLeft);
        Assert.False(WordSdk.GetEffectiveParagraphLayout(reopened, rows[1].Id).RightToLeft);
        Assert.Null(WordSdk.GetEffectiveParagraphLayout(reopened, rows[2].Id).RightToLeft);
        var page = await WordSdk.GetPageTextLayoutAsync(reopened, 1);
        var right = Assert.Single(page.GetSelectionBounds(new(rows[0].Id, 0), new(rows[0].Id, rows[0].Text.Length)));
        var left = Assert.Single(page.GetSelectionBounds(new(rows[1].Id, 0), new(rows[1].Id, 1)));
        Assert.InRange(right.Right, 269.9, 270.1);
        Assert.InRange(left.X, 89.9, 90.1);
        Assert.True(WordSdk.SetParagraphDirection(reopened, rows[1].Id, null).Changed);
        Assert.True(WordSdk.GetEffectiveParagraphLayout(reopened, rows[1].Id).RightToLeft);
    }

    [Theory]
    [InlineData(EngineFormat.Html)]
    [InlineData(EngineFormat.Rtf)]
    [InlineData(EngineFormat.Odt)]
    public async Task InterchangeFormatsKeepOppositeDirectionsAndAsymmetricMargins(EngineFormat format)
    {
        var first = TextParagraph.Create("ABC שלום 12") with
        {
            Alignment = ParagraphAlignment.Start,
            Layout = new(LeftIndent: 22, RightIndent: 9, FirstLineIndent: 3) { RightToLeft = true }
        };
        var second = TextParagraph.Create("سعر 34 XYZ") with
        {
            Alignment = ParagraphAlignment.Start,
            Layout = new(LeftIndent: 13, RightIndent: 7) { RightToLeft = false }
        };
        await using var session = WordSdk.FromDocument(Document(first, second));
        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, format, allowLoss: true);
        stream.Position = 0;
        await using var opened = await WordSdk.OpenAsync(stream, new WorksOpenOptions("direction" + DocumentStore.Extension(format)));
        var document = WordSdk.GetDocument(opened);
        var rows = document.Paragraphs;
        Assert.Equal(new[] { first.Text, second.Text }, rows.Select(p => p.Text));
        var rtl = WordSdk.GetEffectiveParagraphLayout(opened, rows[0].Id);
        var ltr = WordSdk.GetEffectiveParagraphLayout(opened, rows[1].Id);
        Assert.True(rtl.RightToLeft);
        Assert.False(ltr.RightToLeft);
        Assert.Equal(22, rtl.LeftIndent);
        Assert.Equal(9, rtl.RightIndent);
        Assert.Equal(13, ltr.LeftIndent);
        Assert.Equal(7, ltr.RightIndent);
        var page = await WordSdk.GetPageTextLayoutAsync(opened, 1);
        double right = document.Page.Width - document.Page.Right - 25;
        var edge = Assert.Single(page.GetSelectionBounds(new(rows[0].Id, 0), new(rows[0].Id, 3)));
        Assert.InRange(Math.Abs(edge.Right - right), 0, .1);
        Assert.Equal(rows[1].Text, page.GetSelectionText(new(rows[1].Id, rows[1].Text.Length), new(rows[1].Id, 0)));
    }

    [Fact]
    public async Task HtmlResolvesNestedDirectionAndPhysicalMarginsAfterTheFullDeclaration()
    {
        const string html = """
            <!doctype html><html><body><div dir="rtl">
              <p style="margin-left:3pt; margin-right:15pt">ABC שלום</p>
              <p style="margin-right:7pt; margin-left:20pt; direction:ltr; text-align:end">RTL override</p>
              <p dir="auto">Natural text</p>
            </div></body></html>
            """;
        using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(html));
        await using var word = await WordSdk.OpenAsync(input, new WorksOpenOptions("mixed.html"));
        var rows = WordSdk.GetDocument(word).Paragraphs;
        Assert.Equal(3, rows.Length);
        Assert.True(rows[0].Layout?.RightToLeft);
        Assert.Equal(15, rows[0].Layout?.LeftIndent);
        Assert.Equal(3, rows[0].Layout?.RightIndent);
        Assert.False(rows[1].Layout?.RightToLeft);
        Assert.Equal(20, rows[1].Layout?.LeftIndent);
        Assert.Equal(7, rows[1].Layout?.RightIndent);
        Assert.Equal(ParagraphAlignment.End, rows[1].Alignment);
        Assert.Null(rows[2].Layout?.RightToLeft);
    }

    [Fact]
    public async Task HangingIndentAndExactLeadingPositionEachLine()
    {
        var body = TextParagraph.Create("LINE\nLINE") with
        {
            Layout = new(LeftIndent: 46, RightIndent: 24, FirstLineIndent: -14, SpaceBefore: 0, SpaceAfter: 13,
                LineSpacing: new(TextLineSpacingRule.Exact, 28))
        };
        var next = TextParagraph.Create("LINE") with
        {
            Layout = new(LeftIndent: 0, SpaceBefore: 20, SpaceAfter: 0, LineSpacing: new(TextLineSpacingRule.Exact, 28))
        };
        await using var session = WordSdk.FromDocument(Document(body, next));
        var output = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Measured paragraphs");
        using var pdf = PdfDocument.Open(output.Bytes);
        var lines = pdf.GetPage(1).GetWords().Where(word => word.Text == "LINE").ToArray();
        Assert.Equal(3, lines.Length);
        Assert.InRange(lines[0].BoundingBox.Left, 67.5, 69);
        Assert.InRange(lines[1].BoundingBox.Left, 81.5, 83);
        Assert.InRange(lines[2].BoundingBox.Left, 35.5, 37);
        Assert.InRange(lines[0].BoundingBox.Bottom - lines[1].BoundingBox.Bottom, 27.7, 28.3);
        Assert.InRange(lines[1].BoundingBox.Bottom - lines[2].BoundingBox.Bottom, 47.7, 48.3);
    }

    [Fact]
    public async Task DecimalStopsUseShapedFieldWidthsAndLeadersStayOutOfTheExtractedText()
    {
        var paragraph = TextParagraph.Create("Cost\t2.70\nRevised cost\t120.11") with
        {
            Layout = new() { Tabs = [new(120, TextTabAlignment.Decimal, TextTabLeader.Dot), new(220, TextTabAlignment.Bar)] }
        };
        var automatic = TextParagraph.Create("Key\tVALUE");
        await using var session = WordSdk.FromDocument(Document(paragraph, automatic) with { DefaultTabWidth = 42 });
        var output = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Measured tabs");
        using var pdf = PdfDocument.Open(output.Bytes);
        var first = pdf.GetPage(1);
        var dots = first.Letters.Where(letter => letter.Value == ".").ToArray();
        Assert.Equal(2, dots.Length);
        Assert.All(dots, dot => Assert.InRange(dot.StartBaseLine.X, 155.5, 156.5));
        var value = Assert.Single(first.GetWords(), word => word.Text == "VALUE");
        Assert.InRange(value.BoundingBox.Left, 77.5, 79);

        using var png = new MemoryStream();
        await session.RenderPagePngAsync(png, new PngPageOptions(PageNumber: 1, Dpi: 72));
        using var pixels = SKBitmap.Decode(png.ToArray());
        int baseline = (int)Math.Round(first.Height - dots[0].StartBaseLine.Y);
        Assert.Contains(Enumerable.Range(85, 43), x =>
            Enumerable.Range(baseline - 4, 7).Any(y => pixels.GetPixel(x, y).Red < 220));
        Assert.Contains(Enumerable.Range(baseline - 9, 11), y =>
            Enumerable.Range(255, 3).Any(x => pixels.GetPixel(x, y).Red < 225));
    }

    [Theory]
    [InlineData("ערך ")]
    [InlineData("سعر ")]
    public async Task DecimalStopsMeasureTheVisualPrefixButRetainLogicalSelectionAndCaretAffinity(string label)
    {
        var paragraph = new TextParagraph(Guid.NewGuid(), [new TextRun("Line\t" + label), new TextRun("12.50", new TextFormat(Bold: true))])
        {
            Layout = new() { Tabs = [new(156, TextTabAlignment.Decimal, TextTabLeader.Dot)] }
        };
        await using var session = WordSdk.FromDocument(Document(paragraph));
        var page = await WordSdk.GetPageTextLayoutAsync(session, 1);
        int point = paragraph.Text.IndexOf('.');
        var separator = Assert.Single(page.GetSelectionBounds(new(paragraph.Id, point), new(paragraph.Id, point + 1)));
        var rtl = Assert.Single(page.GetSelectionBounds(new(paragraph.Id, 5), new(paragraph.Id, 6)));
        Assert.InRange(separator.X, 191.9, 192.1);
        Assert.True(rtl.X > separator.Right);
        var hit = page.HitTest(new(rtl.X + rtl.Width * .25, rtl.Y + rtl.Height / 2));
        Assert.Equal(new TextRangePoint(paragraph.Id, 6), hit?.Position);
        Assert.Equal(WordCaretAffinity.Upstream, hit?.Affinity);
        var interior = Assert.IsType<WordPageCaret>(page.GetCaret(new(paragraph.Id, 6)));
        var moved = Assert.IsType<WordPageCaret>(page.MoveCaret(interior, WordCaretMovement.Left));
        Assert.Equal(new TextRangePoint(paragraph.Id, 7), moved.Position);
        Assert.True(moved.Bounds.X < interior.Bounds.X);
        Assert.Equal(interior.Position, page.MoveCaret(moved, WordCaretMovement.Right)?.Position);
        Assert.Equal(label[1..2], page.GetSelectionText(moved.Position, interior.Position));
        Assert.Equal(paragraph.Text, page.GetSelectionText(new(paragraph.Id, paragraph.Text.Length), new(paragraph.Id, 0)));

        var output = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Mixed-direction tab stop");
        using var pdf = PdfDocument.Open(output.Bytes);
        var dot = Assert.Single(pdf.GetPage(1).Letters, glyph => glyph.Value == ".");
        Assert.InRange(dot.StartBaseLine.X, 191.5, 192.5);
    }

    [Theory]
    [InlineData(TextTabAlignment.Right)]
    [InlineData(TextTabAlignment.Center)]
    [InlineData(TextTabAlignment.Decimal)]
    public async Task WrappedFieldDoesNotPushTheFirstWordOrLoseItsTabs(TextTabAlignment alignment)
    {
        string value = "Due\t" + string.Concat(Enumerable.Repeat("Wide text ", 12)) + "end";
        var paragraph = TextParagraph.Create(value) with
        {
            Layout = new() { Tabs = [new(96, alignment, TextTabLeader.Hyphen)] }
        };
        await using var session = WordSdk.FromDocument(Document(paragraph));
        var page = await WordSdk.GetPageTextLayoutAsync(session, 1);
        var tab = Assert.Single(page.GetSelectionBounds(new(paragraph.Id, 3), new(paragraph.Id, 4)));
        var word = Assert.Single(page.GetSelectionBounds(new(paragraph.Id, 4), new(paragraph.Id, 8)));
        Assert.InRange(tab.Width, .001, .15);
        Assert.InRange(Math.Abs(word.X - tab.Right), 0, .1);
        Assert.True(page.GetSelectionBounds(new(paragraph.Id, 0), new(paragraph.Id, value.Length)).Length > 1);
        Assert.Equal(value, page.GetSelectionText(new(paragraph.Id, 0), new(paragraph.Id, value.Length)));
    }

    private static TextDocument Document(params TextParagraph[] paragraphs) => new(Guid.NewGuid(),
        [.. paragraphs], new(360, 280, 36, 36, 36, 36));
}
