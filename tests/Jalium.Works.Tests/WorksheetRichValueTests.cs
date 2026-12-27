using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetRichValueTests
{
    private static readonly CellAddress A1 = new(0, 0), B1 = new(0, 1), C1 = new(0, 2), D1 = new(0, 3);
    private static readonly RasterAsset Icon = RasterAsset.Read(Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a5ioAAAAASUVORK5CYII="));

    private static WorksheetRichValue Product(int version = 1, bool native = false) => new("春茶", "商品",
        [new("Price", FormulaValue.Numeric(version * 12.5)), new("在售", FormulaValue.Boolean(true)),
         new("批号\"A", FormulaValue.String("=2026+1 _x000A_"))],
        new("test-shop", "ref-17", $"v{version}", new(2026, 10, 7, 18, 45, 22, TimeSpan.FromHours(8)),
            native ? 7 : null, "zh-CN"), Icon, "茶园");

    private static Worksheet Sheet() => Worksheet.Create("产品清单") with
    {
        Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(A1, new Cell("", Style: new(Bold: true)).WithRichValue(Product()))
            .Add(B1, new("=FIELDVALUE(A1,\"price\")")).Add(C1, new("=B1*2")).Add(D1, new("=FIELDVALUE(A1,\"在售\")"))
    };

    [Fact]
    public async Task FieldReadIsTypedTrackedAndIndependentOfServices()
    {
        var sheet = Sheet();
        var detail = Worksheet.Create("详情") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(A1, new("=FIELDVALUE('产品清单'!A1,\"Price\")"))
                .Add(B1, new("=FIELDVALUE(A1,\"unknown\")")).Add(C1, new("=FIELDVALUE('产品清单'!A1:B1,\"Price\")"))
                .Add(D1, new("=FIELDVALUE('产品清单'!A1,\"unknown\")"))
        };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet, detail]));
        var calc = new WorkbookCalculation(ExcelSdk.GetDocument(session));
        Assert.Equal(FormulaValue.Numeric(12.5), calc.Value(detail.Id, A1));
        Assert.Equal(FormulaValue.Boolean(true), calc.Value(sheet.Id, D1));
        Assert.Equal(FormulaValue.Error("#FIELD!"), calc.Value(detail.Id, B1));
        Assert.Equal(FormulaValue.Error("#VALUE!"), calc.Value(detail.Id, C1));
        Assert.Equal(FormulaValue.Error("#FIELD!"), calc.Value(detail.Id, D1));
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.InsertRichValueField(session, sheet.Id, A1, "Price", B1));
        CellAddress target = new(1, 1);
        ExcelSdk.InsertRichValueField(session, sheet.Id, A1, "批号\"A", target);
        Assert.Equal(FormulaValue.String("=2026+1 _x000A_"), new WorkbookCalculation(ExcelSdk.GetDocument(session)).Value(sheet.Id, target));
        Assert.Empty(session.SourceAccess.GetHistory());
    }

    [Fact]
    public async Task PreviewNeverModifiesTheCacheAndStaleResultsCannotCommit()
    {
        var sheet = Sheet();
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var offline = new Provider(() => throw new IOException("unavailable"));
        var fallback = await ExcelSdk.PrepareRichValueRefreshAsync(session, sheet.Id, A1, offline);
        Assert.Null(fallback.Replacement);
        Assert.Equal(Product(), fallback.Cached);
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.ApplyRichValueRefresh(session, fallback));
        Assert.Equal(WorksSourceStatus.Failed, Assert.Single(session.SourceAccess.GetHistory()).Status);
        var provider = new Provider(() => Product(2));
        var preview = await ExcelSdk.PrepareRichValueRefreshAsync(session, sheet.Id, A1, provider);
        Assert.True(preview.HasChanges);
        Assert.Equal(0, session.GetSnapshot().Revision);
        Assert.Equal(1, ExcelSdk.ApplyRichValueRefresh(session, preview).Revision);
        Assert.Throws<WorksSdkException>(() => ExcelSdk.ApplyRichValueRefresh(session, preview));
        Assert.Equal(50, new WorkbookCalculation(ExcelSdk.GetDocument(session)).Value(sheet.Id, C1).Number);
        Assert.True(ExcelSdk.GetDocument(session).Sheets[0].Cells[A1].Style!.Bold);
        Assert.True(session.Undo());
        Assert.Equal(Product(), ExcelSdk.GetDataCard(session, sheet.Id, A1));
        Assert.True(session.Redo());
        Assert.Equal(Product(2), ExcelSdk.GetDataCard(session, sheet.Id, A1));
        ExcelSdk.SetRichValue(session, sheet.Id, A1, null);
        Assert.Equal(FormulaValue.Error("#FIELD!"), new WorkbookCalculation(ExcelSdk.GetDocument(session)).Value(sheet.Id, B1));
        Assert.Single(ExcelSdk.GetDocument(session).Sheets);
    }

    [Fact]
    public async Task HostPolicyIdentityVersionCancellationAndReadOnlyStateGuardTheResolver()
    {
        var sheet = Sheet();
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var provider = new Provider(() => Product(2));
        session.SourceAccess.AuthorizeAsync = (request, _) => new(request.Record.Kind != WorksSourceKind.RichValue);
        await Assert.ThrowsAsync<WorksSdkException>(() => ExcelSdk.PrepareRichValueRefreshAsync(session, sheet.Id, A1, provider));
        Assert.Equal(0, provider.Calls);
        session.SourceAccess.AuthorizeAsync = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExcelSdk.PrepareRichValueRefreshAsync(session,
            sheet.Id, A1, provider, cancellationToken: new(true)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ExcelSdk.PrepareRichValueRefreshAsync(session,
            sheet.Id, A1, provider with { ProviderName = "wrong" }));
        Assert.Equal(0, provider.Calls);
        foreach (var mismatch in new[]
        {
            Product(2) with { Source = Product().Source },
            Product(2) with { Source = Product(2).Source! with { EntityId = "other" } },
            Product(2) with { Source = Product(2).Source! with { CapturedAt = DateTimeOffset.UnixEpoch } },
            Product(2) with { TypeName = "other" }
        })
            await Assert.ThrowsAsync<InvalidDataException>(() => ExcelSdk.PrepareRichValueRefreshAsync(session, sheet.Id, A1,
                new Provider(() => mismatch)));
        using var file = await Save(session, Format.Works);
        await using var locked = await ExcelSdk.OpenAsync(file, new("test.jwork", ReadOnly: true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ExcelSdk.PrepareRichValueRefreshAsync(locked, sheet.Id, A1, provider));
        Assert.Equal(0, provider.Calls);
        Assert.Equal(0, session.GetSnapshot().Revision);
    }

    [Theory]
    [InlineData(Format.Xlsx)]
    [InlineData(Format.Works)]
    public async Task ValuesImagesAndDynamicArraysShareThePackageAndSurviveRebuild(Format format)
    {
        var sheet = Sheet();
        sheet = sheet with { Cells = sheet.Cells
            .Add(new(1, 0), new Cell("").WithRichValue(WorksheetRichValue.Image(Icon, "缩略图")))
            .Add(new(2, 0), new Cell("").WithRichValue(Product(2, true))).Add(new(3, 0), new("=SEQUENCE(2)")) };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        using var stream = await Save(session, format);
        if (format == Format.Xlsx)
        {
            using var native = SpreadsheetDocument.Open(stream, false);
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2021).Validate(native).Select(issue => issue.Description));
        }
        stream.Position = 0;
        await using var opened = await ExcelSdk.OpenAsync(stream, new("test" + DocumentStore.Extension(format)));
        var first = ExcelSdk.GetDocument(opened).Sheets[0];
        Assert.Equal(Product(), first.Cells[A1].RichValue);
        Assert.Equal(Product(2, true), first.Cells[new(2, 0)].RichValue);
        Assert.Equal(WorksheetRichValue.Image(Icon, "缩略图"), first.Cells[new(1, 0)].RichValue);
        var calc = new WorkbookCalculation(ExcelSdk.GetDocument(opened));
        Assert.Equal(2, calc.Value(first.Id, new(4, 0)).Number);
        Assert.Equal(12.5, calc.Value(first.Id, B1).Number);
        Assert.Empty(opened.SourceAccess.GetHistory());
        ExcelSdk.SetRichValue(opened, first.Id, A1, Product(3));
        var preview = opened.PreviewSave(format);
        Assert.False(preview.RequiresConfirmation, string.Join("\n", preview.Notices.Select(item => item.Code + " " + item.Message)));
        using var result = await Save(opened, format);
        await using var final = await ExcelSdk.OpenAsync(result, new("second" + DocumentStore.Extension(format)));
        var doc = ExcelSdk.GetDocument(final);
        Assert.Equal(Product(3), doc.Sheets[0].Cells[A1].RichValue);
        Assert.Equal(75, new WorkbookCalculation(doc).Value(doc.Sheets[0].Id, C1).Number);
    }

    [Theory]
    [InlineData(Format.Ods)]
    [InlineData(Format.Csv)]
    [InlineData(Format.Tsv)]
    public async Task FlatExportsDistinguishLabelFieldsAndImageLoss(Format format)
    {
        var sheet = Sheet();
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var preview = session.PreviewSave(format);
        Assert.True(preview.RequiresConfirmation);
        foreach (string suffix in new[] { "ENTITY", "FIELDS", "IMAGE" })
            Assert.Contains(preview.Notices, item => item.Code == "XLS-RICHVALUE-" + suffix);
        using var stream = await Save(session, format, true);
        await using var opened = await ExcelSdk.OpenAsync(stream, new("values" + DocumentStore.Extension(format)));
        var result = ExcelSdk.GetDocument(opened).Sheets[0];
        Assert.Equal("春茶", result.Cells[A1].Input);
        Assert.Null(result.Cells[A1].RichValue);
        Assert.False(result.Cells[B1].IsFormula);
        Assert.Equal("12.5", result.Cells[B1].Input);
    }

    [Fact]
    public void RejectsDuplicateFieldsNonFiniteNumbersInvalidTypesAndInconsistentCells()
    {
        var product = Product();
        Assert.Throws<InvalidDataException>(() => (product with { Fields = [product.Fields[0], new("price", FormulaValue.Numeric(1))] }).Validate());
        Assert.Throws<InvalidDataException>(() => (product with { Fields = [new("field", FormulaValue.Numeric(double.NaN))] }).Validate());
        Assert.Throws<InvalidDataException>(() => (product with { Fields = default }).Validate());
        Assert.Throws<InvalidDataException>(() => (product with { DisplayName = " " }).Validate());
        Assert.Throws<InvalidDataException>(() => (product with { TypeName = "_linkedentity" }).Validate());
        Assert.Throws<InvalidDataException>(() => (product with { Source = product.Source! with { Version = "" } }).Validate());
        var literal = new Cell("=1+2").WithRichValue(product with { DisplayName = "=1+2" });
        Assert.False(literal.IsFormula);
        Assert.Null(literal.WithRichText(WorksheetRichText.FromPlainText("=1+2")).RichValue);
        Assert.Throws<InvalidDataException>(() => DocumentValidation.Cell(A1, literal with { Input = "stale" }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExternalLinkedEntitiesUseRecordIndirectionAndNeverFollowProviderLinks(bool broken)
    {
        var sheet = Sheet();
        await using var original = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        using var package = await Save(original, Format.Xlsx);
        using (var zip = new ZipArchive(package, ZipArchiveMode.Update, leaveOpen: true))
        {
            const string ns = "http://schemas.microsoft.com/office/spreadsheetml/2017/richdata";
            Replace(zip, "xl/richData/rdrichvaluestructure.xml", XElement.Parse($"""
                <rvStructures xmlns="{ns}" count="2">
                  <s t="_linkedentitycore">
                    <k n="%EntityCulture" t="s"/><k n="%EntityId" t="s"/><k n="%EntityServiceId" t="i"/>
                    <k n="%ProviderInfo" t="s"/><k n="%DataProviderExternalLink" t="s"/>
                  </s>
                  <s t="_linkedentity"><k n="%cvi" t="r"/><k n="_DisplayString" t="s"/><k n="Price"/></s>
                </rvStructures>
                """));
            Replace(zip, "xl/richData/rdrichvalue.xml", XElement.Parse($"""
                <rvData xmlns="{ns}" count="2">
                  <rv s="0"><v>zh-CN</v><v>001</v><v>8</v><v>示例供应商</v><v>https://invalid.invalid/</v></rv>
                  <rv s="1"><v>{(broken ? 1 : 0)}</v><v>明前茶</v><v>31.5</v></rv>
                </rvData>
                """));
            Replace(zip, "xl/metadata.xml", XElement.Parse("""
                <metadata xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"
                          xmlns:rv="http://schemas.microsoft.com/office/spreadsheetml/2017/richdata">
                  <metadataTypes count="1"><metadataType name="XLRICHVALUE" minSupportedVersion="120000"/></metadataTypes>
                  <futureMetadata name="XLRICHVALUE" count="2">
                    <bk><extLst><ext uri="{3E2802C4-A4D2-4D8B-9148-E3BE6C30E623}"><rv:rvb i="0"/></ext></extLst></bk>
                    <bk><extLst><ext uri="{3E2802C4-A4D2-4D8B-9148-E3BE6C30E623}"><rv:rvb i="1"/></ext></extLst></bk>
                  </futureMetadata>
                  <valueMetadata count="1"><bk><rc t="1" v="1"/></bk></valueMetadata>
                </metadata>
                """));
        }
        package.Position = 0;
        await using var opened = await ExcelSdk.OpenAsync(package, new("external.xlsx"));
        var result = ExcelSdk.GetDocument(opened);
        var cached = result.Sheets[0].Cells[A1];
        Assert.Equal(broken ? "春茶" : "明前茶", cached.Input);
        if (broken) Assert.Null(cached.RichValue);
        else
        {
            Assert.Equal(31.5, new WorkbookCalculation(result).Value(result.Sheets[0].Id, B1).Number);
            Assert.Equal("示例供应商", cached.RichValue!.Source!.Provider);
            Assert.StartsWith("snapshot-", cached.RichValue.Source.Version);
            Assert.Null(cached.RichValue.Source.CapturedAt);
        }
        Assert.Contains(opened.Compatibility, notice => notice.Code == "XLS-RICHVALUE-PRESERVE");
        Assert.Empty(opened.SourceAccess.GetHistory());
        var before = ReadBytes(package, "xl/richData/rdrichvalue.xml");
        opened.ApplyCommands(new(opened.DocumentId, 0, Guid.NewGuid(), "patch-label",
            [new SetCells(result.Sheets[0].Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(5, 5), new("相邻编辑")))]));
        using var saved = await Save(opened, Format.Xlsx);
        Assert.Equal(before, ReadBytes(saved, "xl/richData/rdrichvalue.xml"));
    }

    [Fact]
    public void ReconciliationTreatsSameCaptionDifferentFieldsAsContent()
    {
        var sheet = Sheet();
        var basis = WorkbookCoordinateHistory.Initialize(new(Guid.NewGuid(), [sheet]), new string('E', 64));
        var draft = Write(sheet.Cells[A1].WithRichValue(Product(2)));
        var head = Write(sheet.Cells[A1] with { Style = new(Italic: true) });
        var merged = WorkbookCellReconciliation.Merge(basis, draft, head).Sheets[0].Cells[A1];
        Assert.Equal(Product(2), merged.RichValue);
        Assert.True(merged.Style!.Italic);
        Assert.Throws<EditConflictException>(() => WorkbookCellReconciliation.Merge(basis, draft, Write(sheet.Cells[A1].WithRichValue(Product(3)))));

        WorkbookDocument Write(Cell cell)
        {
            var session = DocumentSession.FromDocument(basis);
            session.Execute(EditCommand.Create(session.Snapshot,
                new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A1, cell))));
            return (WorkbookDocument)session.Snapshot.Document;
        }
    }

    private static void Replace(ZipArchive zip, string name, XElement root)
    {
        zip.GetEntry(name)!.Delete();
        using var stream = zip.CreateEntry(name).Open();
        root.Save(stream, System.Xml.Linq.SaveOptions.DisableFormatting);
    }

    private static byte[] ReadBytes(Stream package, string name)
    {
        package.Position = 0;
        using var zip = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
        using var stream = zip.GetEntry(name)!.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    [Fact]
    public async Task CardCaptureFreezesTypedResultsAndBulkTextOperationsSkipMetadata()
    {
        var sheet = Sheet();
        sheet = sheet with { Cells = sheet.Cells
            .Add(new(1, 0), new("品名")).Add(new(1, 1), new("单价")).Add(new(2, 0), new("茉莉"))
            .Add(new(2, 1), new("=B1+5")) };
        var book = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        var local = ExcelSdk.CaptureDataCard(book, sheet.Id, new(new(1, 0), new(2, 1)), "本地茶品");
        Assert.Equal("茉莉", local.DisplayName);
        Assert.Equal(FormulaValue.Numeric(17.5), local.FindField("单价")!.Value);
        Assert.Null(local.Source);
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.CaptureDataCard(book, sheet.Id, new(A1, B1)));
        await using var session = ExcelSdk.FromDocument(book);
        var objects = session.GetObjects();
        var target = Assert.Single(objects.ReadCells(sheet.Id, new(A1, A1)));
        Assert.Equal("DataCard", target.Role);
        Assert.True(target.IsRestricted);
        Assert.Throws<WorksSdkException>(() => session.PrepareObjects(objects,
            [WorksObjectEdit.SetText(target, "新茶")], Guid.NewGuid(), "test"));
        var change = await ExcelSdk.PreviewReplaceAsync(session, new("春茶"), "新茶");
        Assert.Equal(1, change.MatchCount);
        Assert.Equal(0, change.ChangeCount);
        Assert.Equal(Product(), ExcelSdk.GetDataCard(session, sheet.Id, A1));
    }

    [Fact]
    public async Task InlineImageKeepsAspectRatioInRasterAndFixedPageOutput()
    {
        byte[] pixels = new byte[40 * 20 * 4];
        for (int i = 0; i < pixels.Length; i += 4)
            (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = (208, 37, 93, 255);
        var image = WorksheetRichValue.Image(RasterAsset.Read(PngPageWriter.EncodeCompactPicture(
            new(40, 20, pixels, false), 8192, default)!), "Demo image");
        Assert.Equal((60d, 30d), image.FitPicture(100, 30));
        Assert.Equal((30d, 15d), image.FitPicture(30, 100));
        var sheet = Worksheet.Create("图像") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(A1, new Cell("").WithRichValue(image)),
            RowHeights = ImmutableDictionary<int, double>.Empty.Add(0, 68),
            ColumnWidths = ImmutableDictionary<int, double>.Empty.Add(0, 28)
        };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        using var buffer = new MemoryStream();
        await session.RenderPagePngAsync(buffer, new(Dpi: 96));
        var raster = RasterAssetDecoder.Decode(RasterAsset.Read(buffer.ToArray()));
        int left = raster.Width, top = raster.Height, right = -1, bottom = -1;
        for (int offset = 0; offset < raster.Pixels.Length; offset += 4)
        {
            if (raster.Pixels[offset] != 208 || raster.Pixels[offset + 1] != 37 || raster.Pixels[offset + 2] != 93) continue;
            int x = offset / 4 % raster.Width, y = offset / 4 / raster.Width;
            left = Math.Min(left, x);
            right = Math.Max(right, x);
            top = Math.Min(top, y);
            bottom = Math.Max(bottom, y);
        }
        Assert.True(right > left && bottom > top);
        Assert.InRange((double)(right - left + 1) / (bottom - top + 1), 1.92, 2.08);
        var pdf = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Photo");
        using var check = UglyToad.PdfPig.PdfDocument.Open(pdf.Bytes);
        var page = check.GetPage(1);
        Assert.Single(page.GetImages());
        Assert.DoesNotContain("Demo image", page.Text);
    }

    private sealed record Provider(Func<WorksheetRichValue?> Read) : IExcelRichValueProvider
    {
        public int Calls { get; private set; }
        public string ProviderName { get; init; } = "test-shop";
        string IExcelRichValueProvider.Provider => ProviderName;
        public Task<WorksheetRichValue?> FetchAsync(WorksheetValueSource source, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(Read());
        }
    }

    private static async Task<MemoryStream> Save(WorksSession session, Format format, bool allowLoss = false)
    {
        var output = new MemoryStream();
        await session.SaveCopyAsync(output, format, allowLoss);
        output.Position = 0;
        return output;
    }
}
