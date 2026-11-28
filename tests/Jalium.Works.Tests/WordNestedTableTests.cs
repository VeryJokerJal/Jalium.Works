using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordNestedTableTests
{
    [Fact]
    public async Task NativeDocxAndJworkKeepNestedTablesAndParagraphAnchorsInOrder()
    {
        var (document, root) = Example();
        var address = new CellAddress(1, 0);
        var owner = root.Rows[1].Cells[0];
        await using var word = WordSdk.FromDocument(document);
        var first = WordSdk.InsertNestedTable(word, root.Id, address, 2, 2, owner.Paragraphs[0].Id);
        var sibling = WordSdk.InsertNestedTable(word, root.Id, address, 1, 1, owner.Paragraphs[0].Id);
        var child = WordSdk.GetTable(word, first.TableId);
        var grandchild = WordSdk.InsertNestedTable(word, first.TableId, new(0, 0), 1, 1);
        WordSdk.SetTableCellText(word, grandchild.TableId, new(0, 0), "Deep inventory");
        WordSdk.SetTableCellText(word, sibling.TableId, new(0, 0), "Related details");
        Assert.True(first.Edit.Changed);
        var pdf = await DocumentOutput.RenderPdfAsync(word.GetSnapshot(), "Three nested levels");
        Assert.Equal(1, Assert.Single(await DocumentOutput.FindPdfAsync(ImmutableArray.Create(pdf.Bytes), "Deep")).Count);

        foreach (var (format, name) in new[] { (Format.Docx, "nested.docx"), (Format.Works, "nested.jwork") })
        {
            using var stream = new MemoryStream();
            await word.SaveCopyAsync(stream, format);
            stream.Position = 0;
            if (format == Format.Docx)
            {
                using (var native = WordprocessingDocument.Open(stream, false))
                {
                    var errors = new OpenXmlValidator().Validate(native).Select(error => $"{error.Path?.XPath} {error.Description}").ToArray();
                    Assert.True(errors.Length == 0, string.Join('\n', errors));
                }
                stream.Position = 0;
                using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
                using var part = zip.GetEntry("word/document.xml")!.Open();
                var xml = XDocument.Load(part);
                var ns = xml.Root!.Name.Namespace;
                var bodyTable = xml.Descendants(ns + "body").Single().Elements(ns + "tbl").Single();
                var firstCell = bodyTable.Elements(ns + "tr").ElementAt(1).Elements(ns + "tc").First();
                Assert.Equal(new[] { "tcPr", "p", "tbl", "p", "tbl", "p" }, firstCell.Elements().Select(element => element.Name.LocalName));
                Assert.Single(firstCell.Elements(ns + "tbl").First().Descendants(ns + "tbl"));
            }
            stream.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(stream, new(name));
            var read = WordSdk.GetDocument(reopened);
            Assert.Equal(4, read.Tables.Length);
            Assert.Equal(root.Id, Assert.Single(read.Tables, table => table.ParentCellId is null).Id);
            var restoredOwner = WordSdk.GetTable(reopened, root.Id).Rows[1].Cells[0];
            Assert.Equal(owner.Paragraphs.Select(paragraph => paragraph.Id), restoredOwner.Paragraphs.Select(paragraph => paragraph.Id));
            var siblings = WordSdk.GetNestedTables(reopened, root.Id, address);
            Assert.Equal(new[] { first.TableId, sibling.TableId }, siblings.Select(table => table.Id));
            Assert.All(siblings, table => Assert.Equal(owner.Paragraphs[0].Id, table.AfterParagraphId));
            Assert.Equal(child.Rows[0].Cells[0].Id, WordSdk.GetTable(reopened, grandchild.TableId).ParentCellId);
            Assert.Equal("Deep inventory", Assert.Single(WordSdk.GetTable(reopened, grandchild.TableId).Rows[0].Cells[0].Paragraphs).Text);
            Assert.DoesNotContain(reopened.Compatibility, notice => notice.Code == "DOC-TABLE-LAYOUT");
        }
    }

    [Fact]
    public async Task AnExternalNestedTableInAMergedContinuationMovesToTheVisibleOwner()
    {
        using var input = new MemoryStream();
        using (var package = WordprocessingDocument.Create(input, global::DocumentFormat.OpenXml.WordprocessingDocumentType.Document))
        {
            var main = package.AddMainDocumentPart();
            using var xml = new MemoryStream(Encoding.UTF8.GetBytes("""
                <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body>
                  <w:p><w:r><w:t>Review</w:t></w:r></w:p>
                  <w:tbl><w:tblGrid><w:gridCol w:w="3200"/></w:tblGrid>
                    <w:tr><w:tc><w:tcPr><w:vMerge w:val="restart"/></w:tcPr><w:p><w:r><w:t>First</w:t></w:r></w:p></w:tc></w:tr>
                    <w:tr><w:tc><w:tcPr><w:vMerge/></w:tcPr>
                      <w:tbl><w:tblGrid><w:gridCol w:w="1600"/></w:tblGrid>
                        <w:tr><w:tc><w:p><w:r><w:t>InnerContents</w:t></w:r></w:p></w:tc></w:tr>
                      </w:tbl>
                      <w:p><w:r><w:t>Last</w:t></w:r></w:p>
                    </w:tc></w:tr>
                  </w:tbl><w:sectPr/>
                </w:body></w:document>
                """));
            main.FeedData(xml);
        }
        input.Position = 0;
        await using var word = await WordSdk.OpenAsync(input, new("external-nested.docx"));
        var document = WordSdk.GetDocument(word);
        var root = Assert.Single(document.Tables, table => table.ParentCellId is null);
        var cell = root.Rows[0].Cells[0];
        var child = Assert.Single(WordSdk.GetNestedTables(word, root.Id, new(1, 0)));
        Assert.Equal(cell.Id, child.ParentCellId);
        Assert.Equal(cell.Paragraphs[0].Id, child.AfterParagraphId);
        Assert.Equal(new[] { "First", "Last" }, cell.Paragraphs.Select(paragraph => paragraph.Text));
        Assert.Equal("InnerContents", child.Rows[0].Cells[0].Paragraphs[0].Text);
        Assert.Contains(word.Compatibility, notice => notice.Code == "DOC-TABLE-MERGED-CONTENT");
    }

    [Fact]
    public async Task GridEditsMoveNestedContentWithItsLogicalOwnerAndUndoDeletion()
    {
        var (document, root) = Example();
        await using var word = WordSdk.FromDocument(document);
        var cell = root.Rows[1].Cells[0];
        var child = WordSdk.InsertNestedTable(word, root.Id, new(1, 0), 1, 2, cell.Paragraphs[^1].Id);
        var grandchild = WordSdk.InsertNestedTable(word, child.TableId, new(0, 0), 1, 1);
        WordSdk.SetTableCellText(word, grandchild.TableId, new(0, 0), "Protected data");

        WordSdk.SetTableCellText(word, root.Id, new(1, 0), "Retained owner text");
        Assert.Equal(cell.Paragraphs[0].Id, WordSdk.GetTable(word, child.TableId).AfterParagraphId);
        WordSdk.MergeTableCells(word, root.Id, new(new(0, 0), new(1, 1)));
        var retained = root.Rows[0].Cells[0].Id;
        Assert.Equal(retained, Assert.Single(WordSdk.GetNestedTables(word, root.Id, new(1, 1))).ParentCellId);
        WordSdk.DeleteTableRow(word, root.Id, 0);
        WordSdk.SplitTableCell(word, root.Id, new(0, 1));
        Assert.Equal(retained, WordSdk.GetTable(word, child.TableId).ParentCellId);
        var clipboard = WordSdk.CopyTable(word, root.Id);
        Assert.Contains("Protected data", clipboard.Rows[0].Cells[0].Text);
        Assert.Contains(clipboard.Notices, notice => notice.Code == "TABLE-NESTED");

        WordSdk.DeleteTableColumn(word, root.Id, 0);
        Assert.Single(WordSdk.GetDocument(word).Tables);
        Assert.True(word.Undo());
        Assert.Equal("Protected data", Assert.Single(WordSdk.GetTable(word, grandchild.TableId).Rows[0].Cells[0].Paragraphs).Text);
        Assert.True(WordSdk.DeleteTable(word, child.TableId).Changed);
        Assert.Single(WordSdk.GetDocument(word).Tables);
    }

    [Fact]
    public async Task NestedTableFillsItsCellAndRepeatsHeadersWithoutDuplicatingPdfText()
    {
        var (document, root) = Example();
        var owner = root.Rows[1].Cells[0];
        var child = new TextTable(Guid.NewGuid(), owner.Paragraphs[0].Id, [80, 50], [
            Row(true, Cell("NestedKey", "#F4DDA3"), Cell("Units")),
            .. Enumerable.Range(1, 15).Select(index => Row(false, Cell($"Batch{index:000}"), Cell($"{index}")))])
        {
            ParentCellId = owner.Id, Layout = TextTableLayout.AutoFit, PreferredWidth = new(TextTableWidthUnit.Percent, 100)
        };
        document = document with { Tables = [root, child] };
        await using var word = WordSdk.FromDocument(document);
        var widths = await WordSdk.GetTableColumnWidthsAsync(word, child.Id);
        Assert.Equal(136, widths.Sum(), 4);
        var pdf = await DocumentOutput.RenderPdfAsync(word.GetSnapshot(), "Nested inventory");
        Assert.True(pdf.PageCount >= 3);
        var bytes = ImmutableArray.Create(pdf.Bytes);
        var heading = Assert.Single(await DocumentOutput.FindPdfAsync(bytes, "NestedKey"));
        Assert.Equal(1, heading.Count);
        double x = Assert.Single(Assert.Single(heading.Occurrences).Bounds).X * document.Page.Width;
        Assert.InRange(x, 40, 45);
        for (int index = 1; index <= 15; index++)
            Assert.Equal(1, Assert.Single(await DocumentOutput.FindPdfAsync(bytes, $"Batch{index:000}")).Count);

        using var png = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(word.GetSnapshot(), png, new PngPageOptions(PageNumber: heading.PageNumber + 1, Dpi: 72));
        var raster = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
        Assert.Contains(Enumerable.Range(24, 110), y => raster.Pixels.AsSpan((y * raster.Width + 38) * 4, 4)
            .SequenceEqual(new byte[] { 244, 221, 163, 255 }));
        Assert.DoesNotContain("NestedKey", await DocumentOutput.ReadPdfTextAsync(bytes, heading.PageNumber + 1));

        var outer = Assert.Single(PdfWordTagPlan.Create(document).Document.Children, node => node.Role == "/Table");
        var inner = Assert.Single(outer.Children[1].Children[0].Children, node => node.Role == "/Table");
        Assert.Equal("/TH", inner.Children[0].Children[0].Role);
        if (PdfValidationOptions.FromEnvironment() is { } validator)
        {
            var directory = Directory.CreateTempSubdirectory("works-nested-table-");
            try
            {
                string path = Path.Combine(directory.FullName, "nested.pdf");
                var result = await DocumentOutput.ExportTaggedPdfAsync(word.GetSnapshot(), "Nested inventory", path, "en-US", validator);
                Assert.True(result.Validation.IsCompliant, string.Join('\n', result.Validation.Failures.Select(failure => failure.Description)));
                var tagged = ImmutableArray.Create(await File.ReadAllBytesAsync(path));
                Assert.Equal(1, Assert.Single(await DocumentOutput.FindPdfAsync(tagged, "NestedKey")).Count);
            }
            finally { directory.Delete(recursive: true); }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeepTableHeadersFollowTheBodyAcrossPhysicalPages(bool twoColumns)
    {
        var (document, root) = Example();
        var owner = root.Rows[1].Cells[0];
        var shipment = Cell("Shipment");
        var bridge = new TextTable(Guid.NewGuid(), owner.Paragraphs[0].Id, [130], [Row(true, Cell("Shipments")), Row(false, shipment)])
        { ParentCellId = owner.Id };
        var records = Cell("Records");
        var section = new TextTable(Guid.NewGuid(), shipment.Paragraphs[0].Id, [120],
            [Row(true, Cell("SectionKey", "#D3EAF5")), Row(false, records)]) { ParentCellId = shipment.Id };
        var items = Enumerable.Range(1, twoColumns ? 42 : 21).Select(index => $"Record{index:000}").ToArray();
        var details = new TextTable(Guid.NewGuid(), records.Paragraphs[0].Id, [110],
            [Row(true, Cell("RecordKey", "#F4DDA3")), .. items.Select(text => Row(false, Cell(text)))])
        { ParentCellId = records.Id };
        document = document with
        {
            Page = document.Page with { Height = 244, Width = twoColumns ? 630 : document.Page.Width },
            Columns = twoColumns ? new(2, 18) : null,
            Tables = [root, bridge, section, details]
        };
        var snapshot = new DocumentSnapshot(0, document);
        var pdf = await DocumentOutput.RenderPdfAsync(snapshot, "Deep records");
        var bytes = ImmutableArray.Create(pdf.Bytes);
        var sectionHeading = Assert.Single(await DocumentOutput.FindPdfAsync(bytes, "SectionKey"));
        var recordHeading = Assert.Single(await DocumentOutput.FindPdfAsync(bytes, "RecordKey"));
        Assert.Equal(1, sectionHeading.Count);
        Assert.Equal(1, recordHeading.Count);

        var bodyPages = new SortedSet<int>();
        foreach (string item in items)
        {
            var match = Assert.Single(await DocumentOutput.FindPdfAsync(bytes, item));
            Assert.Equal(1, match.Count);
            bodyPages.Add(match.PageNumber);
        }
        int[] continuations = bodyPages.Where(page => page > Math.Max(sectionHeading.PageNumber, recordHeading.PageNumber)).ToArray();
        Assert.True(continuations.Length >= 2);
        foreach (int page in continuations)
        {
            using var png = new MemoryStream();
            await DocumentOutput.RenderPagePngAsync(snapshot, png, new PngPageOptions(PageNumber: page, Dpi: 72));
            var raster = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
            Assert.True(HasColor(raster, [211, 234, 245, 255]), $"Section header is missing on page {page}.");
            Assert.True(HasColor(raster, [244, 221, 163, 255]), $"Record header is missing on page {page}.");
            if (twoColumns)
            {
                Assert.False(HasColor(raster, [211, 234, 245, 255], raster.Width / 2));
                Assert.False(HasColor(raster, [244, 221, 163, 255], raster.Width / 2));
            }
        }

        if (!twoColumns && PdfValidationOptions.FromEnvironment() is { } validator)
        {
            var directory = Directory.CreateTempSubdirectory("works-deep-table-");
            try
            {
                string path = Path.Combine(directory.FullName, "nested.pdf");
                var result = await DocumentOutput.ExportTaggedPdfAsync(snapshot, "Deep records", path, "en-US", validator);
                Assert.True(result.Validation.IsCompliant, string.Join('\n', result.Validation.Failures.Select(failure => failure.Description)));
                var tagged = ImmutableArray.Create(await File.ReadAllBytesAsync(path));
                Assert.Equal(1, Assert.Single(await DocumentOutput.FindPdfAsync(tagged, "SectionKey")).Count);
                Assert.Equal(1, Assert.Single(await DocumentOutput.FindPdfAsync(tagged, "RecordKey")).Count);
            }
            finally { directory.Delete(recursive: true); }
        }

        static bool HasColor(DecodedRaster image, ReadOnlySpan<byte> color, int startX = 0)
        {
            for (int y = 0; y < image.Height; y++)
                for (int x = startX; x < image.Width; x++)
                    if (image.Pixels.AsSpan((y * image.Width + x) * 4, 4).SequenceEqual(color)) return true;
            return false;
        }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public async Task NestedRowPaginationHonorsTheSettingAtThePhysicalColumn(int depth, bool oversized)
    {
        var introduction = new[] { "Context", "Scope", "Owner", "Revision", "Period" }.Select(Paragraph).ToImmutableArray();
        var owner = Cell("Outer caption");
        var root = new TextTable(Guid.NewGuid(), introduction[^1].Id, [220], [Row(false, owner) with { KeepTogether = false }]);
        var tables = new List<TextTable> { root };
        for (int level = 1; level < depth; level++)
        {
            var cell = Cell($"Group {level}");
            tables.Add(new(Guid.NewGuid(), owner.Paragraphs[0].Id, [200 - level * 12], [Row(false, cell) with { KeepTogether = false }])
            { ParentCellId = owner.Id });
            owner = cell;
        }
        string[] labels = Enumerable.Range(1, oversized ? 29 : 7).Select(index => $"Entry{index:000}").ToArray();
        var row = Row(false, new TextTableCell(Guid.NewGuid(), labels.Select(Paragraph).ToImmutableArray()));
        var nested = new TextTable(Guid.NewGuid(), owner.Paragraphs[0].Id, [145], [row]) { ParentCellId = owner.Id };
        tables.Add(nested);
        var document = new TextDocument(Guid.NewGuid(), introduction, new(320, depth == 1 ? 244 : 276, 24, 24, 24, 24))
        { Tables = [.. tables] };
        await using var word = WordSdk.FromDocument(document);

        await Verify(null, oversized ? 1 : 2, oversized);
        await Verify(false, 1, multiplePages: true);
        await Verify(true, 2, oversized);

        async Task Verify(bool? keepTogether, int firstPage, bool multiplePages)
        {
            WordSdk.SetTableRowKeepTogether(word, nested.Id, 0, 0, keepTogether);
            var pdf = await DocumentOutput.RenderPdfAsync(word.GetSnapshot(), "Nested row pagination");
            var bytes = ImmutableArray.Create(pdf.Bytes);
            int previous = firstPage;
            for (int index = 0; index < labels.Length; index++)
            {
                var hit = Assert.Single(await DocumentOutput.FindPdfAsync(bytes, labels[index]));
                Assert.Equal(1, hit.Count);
                Assert.InRange(hit.PageNumber, previous, pdf.PageCount);
                if (index == 0) Assert.Equal(firstPage, hit.PageNumber);
                previous = hit.PageNumber;
            }
            Assert.Equal(multiplePages, previous > firstPage);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KeptNestedRowAndFootnoteUseTheNewPageWhenHeadersWouldSplitThem(bool reopenDocx)
    {
        var anchor = Paragraph("Inventory");
        var owner = TextTableCell.Create();
        var root = new TextTable(Guid.NewGuid(), anchor.Id, [225],
            [
                Row(true, Cell("Warehouse")),
                Row(true, Cell("Inventory date")),
                Row(false, owner) with { KeepTogether = false }
            ]);
        var container = TextTableCell.Create();
        var bridge = new TextTable(Guid.NewGuid(), null, [180], [Row(false, container) with { KeepTogether = false }])
        { ParentCellId = owner.Id };
        var entries = Enumerable.Range(1, 10).Select(index => Paragraph($"Reserved{index:000}")).ToImmutableArray();
        var nested = new TextTable(Guid.NewGuid(), null, [155],
            [
                Row(true, Cell("Stock code")),
                Row(false, Cell("EarlierEntry")),
                Row(false, new TextTableCell(Guid.NewGuid(), entries)) with { KeepTogether = true }
            ])
        { ParentCellId = container.Id };
        var note = new TextNote(Guid.NewGuid(), TextNoteKind.Footnote, entries[^1].Id, 0, "Count checked");
        var document = new TextDocument(Guid.NewGuid(), [anchor], new(320, 256, 24, 24, 24, 24))
        {
            Tables = [root, bridge, nested],
            Notes = [note]
        };
        if (reopenDocx)
        {
            using var input = new MemoryStream();
            await using var source = WordSdk.FromDocument(document);
            await source.SaveCopyAsync(input, Format.Docx);
            input.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(input, new("nested-row-note.docx"));
            Assert.True(WordSdk.GetTable(reopened, nested.Id).Rows[2].KeepTogether);
            document = WordSdk.GetDocument(reopened);
        }
        var pdf = await DocumentOutput.RenderPdfAsync(new(0, document), "Inventory with footnote");
        var bytes = ImmutableArray.Create(pdf.Bytes);
        Assert.Equal(1, Assert.Single(await DocumentOutput.FindPdfAsync(bytes, "EarlierEntry")).PageNumber);
        double bodyBottom = 0;
        foreach (var entry in entries)
        {
            var match = Assert.Single(await DocumentOutput.FindPdfAsync(bytes, entry.Text));
            Assert.Equal(1, match.Count);
            Assert.True(match.PageNumber == 2, $"{entry.Text} is on page {match.PageNumber}.");
            bodyBottom = Math.Max(bodyBottom, match.Occurrences.SelectMany(occurrence => occurrence.Bounds).Max(box => box.Y + box.Height));
        }
        var noteMatch = Assert.Single(await DocumentOutput.FindPdfAsync(bytes, note.Body));
        Assert.Equal(2, noteMatch.PageNumber);
        Assert.Equal(1, noteMatch.Count);
        Assert.All(Assert.Single(noteMatch.Occurrences).Bounds, box => Assert.True(box.Y > bodyBottom));
    }

    [Fact]
    public async Task AnOversizedInnerRowFlowsThroughTheOuterCellAndRetainsNotes()
    {
        var (document, root) = Example();
        var paragraphs = Enumerable.Range(1, 27).Select(index => Paragraph($"Item{index:000}")).ToImmutableArray();
        var parent = root.Rows[1].Cells[0];
        var child = new TextTable(Guid.NewGuid(), parent.Paragraphs[0].Id, [110],
            [new(Guid.NewGuid(), [new(Guid.NewGuid(), paragraphs)])]) { ParentCellId = parent.Id };
        var note = new TextNote(Guid.NewGuid(), TextNoteKind.Footnote, paragraphs[8].Id, 0, "Inner audit note");
        var snapshot = new DocumentSnapshot(0, document with { Tables = [root, child], Notes = [note] });
        var pdf = await DocumentOutput.RenderPdfAsync(snapshot, "Inner rows");
        Assert.True(pdf.PageCount > 2);
        var bytes = ImmutableArray.Create(pdf.Bytes);
        foreach (var paragraph in paragraphs)
            Assert.Equal(1, Assert.Single(await DocumentOutput.FindPdfAsync(bytes, paragraph.Text)).Count);
        Assert.Equal(1, Assert.Single(await DocumentOutput.FindPdfAsync(bytes, "Inner audit note")).Count);
    }

    [Fact]
    public async Task DeepCellAndFootnoteStayCompleteWhenTheContainingRowsMerge()
    {
        var (document, root) = Example();
        root = root with
        {
            Rows = root.Rows.Add(Row(false, Cell("EndMarker"), TextTableCell.Create())),
            VerticalMerges = [new(new(1, 1), new(2, 1))]
        };
        var owner = root.Rows[1].Cells[0];
        var shipment = Cell("Shipment");
        var bridge = new TextTable(Guid.NewGuid(), owner.Paragraphs[0].Id, [130], [Row(false, shipment)])
        { ParentCellId = owner.Id };
        var records = Cell("Records");
        var section = new TextTable(Guid.NewGuid(), shipment.Paragraphs[0].Id, [120],
            [Row(true, Cell("SectionKey")), Row(false, records)]) { ParentCellId = shipment.Id };
        var items = Enumerable.Range(1, 27).Select(index => Paragraph($"Line{index:000}")).ToImmutableArray();
        var details = new TextTable(Guid.NewGuid(), records.Paragraphs[0].Id, [110],
            [Row(true, Cell("RecordKey")), Row(false, new TextTableCell(Guid.NewGuid(), items)) with { KeepTogether = true }])
        { ParentCellId = records.Id };
        var note = new TextNote(Guid.NewGuid(), TextNoteKind.Footnote, items[10].Id, 0, "Deep audit note");
        var snapshot = new DocumentSnapshot(0, document with
        {
            Page = document.Page with { Height = 244 }, Tables = [root, bridge, section, details], Notes = [note]
        });
        var pdf = await DocumentOutput.RenderPdfAsync(snapshot, "Nested merge with footnote");
        Assert.True(pdf.PageCount > 2);
        var bytes = ImmutableArray.Create(pdf.Bytes);
        int previous = 1, referencePage = 0;
        foreach (var item in items)
        {
            var match = Assert.Single(await DocumentOutput.FindPdfAsync(bytes, item.Text));
            Assert.Equal(1, match.Count);
            Assert.InRange(match.PageNumber, previous, pdf.PageCount);
            if (item.Id == note.ParagraphId) referencePage = match.PageNumber;
            previous = match.PageNumber;
        }
        var noteMatch = Assert.Single(await DocumentOutput.FindPdfAsync(bytes, note.Body));
        Assert.Equal(1, noteMatch.Count);
        Assert.Equal(referencePage, noteMatch.PageNumber);
        var endMarker = Assert.Single(await DocumentOutput.FindPdfAsync(bytes, "EndMarker"));
        Assert.Equal(1, endMarker.Count);
        Assert.InRange(endMarker.PageNumber, previous, pdf.PageCount);
        Assert.Equal(1, Assert.Single(await DocumentOutput.FindPdfAsync(bytes, "Tracked")).Count);
    }

    [Fact]
    public void NestedOwnershipRejectsCyclesAndForeignAnchors()
    {
        var (document, root) = Example();
        var childCell = Cell("Child");
        var child = new TextTable(Guid.NewGuid(), document.Paragraphs[0].Id, [80], [Row(false, childCell)])
        { ParentCellId = root.Rows[1].Cells[0].Id };
        Assert.Throws<InvalidDataException>(() => WordSdk.FromDocument(document with { Tables = [root, child] }));
        Assert.Throws<InvalidDataException>(() => WordSdk.FromDocument(document with
        {
            Tables = [root with { ParentCellId = childCell.Id, AfterParagraphId = null }, child with { AfterParagraphId = null }]
        }));
    }

    [Fact]
    public async Task DeeplyNestedDocxKeepsEveryTableIdentityWithinThePackageKeyBudget()
    {
        var (document, root) = Example();
        await using var word = WordSdk.FromDocument(document);
        var lineage = new List<Guid> { root.Id };
        var address = new CellAddress(0, 0);
        for (int depth = 1; depth < 32; depth++) lineage.Add(WordSdk.InsertNestedTable(word, lineage[^1], address, 1, 1).TableId);
        Assert.Throws<InvalidOperationException>(() => WordSdk.InsertNestedTable(word, lineage[^1], address, 1, 1));
        using var file = new MemoryStream();
        await word.SaveCopyAsync(file, Format.Docx);
        file.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(file, new("nested-max.docx"));
        for (int level = 1; level < lineage.Count; level++)
            Assert.Equal(lineage[level], Assert.Single(WordSdk.GetNestedTables(reopened, lineage[level - 1], address)).Id);
    }

    private static (TextDocument Document, TextTable Table) Example()
    {
        var anchor = Paragraph("Inventory report");
        var root = new TextTable(Guid.NewGuid(), anchor.Id, [160, 85], [Row(true, Cell("Inventory"), Cell("Status")),
            Row(false, new(Guid.NewGuid(), [Paragraph("Before details"), Paragraph("After details")]) { Margins = new(Left: 12, Right: 12) }, Cell("Tracked"))]);
        return (new TextDocument(Guid.NewGuid(), [anchor], new(320, 190, 24, 24, 24, 24)) { Tables = [root] }, root);
    }

    private static TextTableRow Row(bool header, params TextTableCell[] cells) => new(Guid.NewGuid(), [.. cells], header);
    private static TextTableCell Cell(string text, string? fill = null) => new(Guid.NewGuid(), [Paragraph(text)], Fill: fill);
    private static TextParagraph Paragraph(string text) => new(Guid.NewGuid(),
        [new(text, new(OperatingSystem.IsWindows() ? "Arial" : "DejaVu Sans", 10.5))]);
}
