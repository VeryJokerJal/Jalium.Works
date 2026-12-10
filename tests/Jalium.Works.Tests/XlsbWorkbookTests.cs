using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;
using static System.Buffers.Binary.BinaryPrimitives;
using static Jalium.Works.Engine.XlsbRecords;

namespace Jalium.Works.Tests;

public sealed class XlsbWorkbookTests
{
    [Fact]
    public async Task RecognizesRenamedBinaryPackageAndPreservesUnrelatedBytesDuringEdits()
    {
        var bytes = Fixture(opaque: true);
        using var input = new MemoryStream(bytes);
        await using var session = await ExcelSdk.OpenAsync(input, new("wrong-extension.xlsx"));
        Assert.Equal(Format.Xlsb, session.SourceFormat);
        var book = ExcelSdk.GetDocument(session);
        var sheet = Assert.Single(book.Sheets);
        Assert.Equal("001来源", sheet.Cells[new(0, 1)].Input);
        var formula = new WorkbookCalculation(book).Inspect(sheet.Id, new(0, 2));
        Assert.Equal(25, formula.Value.Number);
        var unhandled = new WorkbookCalculation(book).Inspect(sheet.Id, new(0, 3));
        Assert.True(unhandled.NeedsRecalculation);
        Assert.Equal(99, unhandled.ImportedStaleValue?.Number);
        using var untouched = new MemoryStream();
        await session.SaveCopyAsync(untouched, Format.Xlsb);
        Assert.Equal(bytes, untouched.ToArray());

        Change(session, sheet.Id, new(0, 0), new("50", CellValueKind.Number));
        Change(session, sheet.Id, new(0, 1), new("00025 中文地址", CellValueKind.Text));
        Assert.Contains(session.PreviewSave(Format.Xlsb).Notices, item => item.Code == "XLSB-PACKAGE-PRESERVED");
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, Format.Xlsb);
        var updated = output.ToArray();
        Assert.Equal(Part(bytes, "xl/foreign.bin"), Part(updated, "xl/foreign.bin"));
        var beforeSheet = XlsbRecords.Read(Part(bytes, "xl/worksheets/sheet1.bin"), default).Where(item => item.Type == FormulaNumber).ToArray();
        var afterSheet = XlsbRecords.Read(Part(updated, "xl/worksheets/sheet1.bin"), default).Where(item => item.Type == FormulaNumber).ToArray();
        Assert.Equal(beforeSheet.Select(item => Convert.ToHexString(item.Data.Span)), afterSheet.Select(item => Convert.ToHexString(item.Data.Span)));
        var shared = Assert.Single(XlsbRecords.Read(Part(updated, "xl/sharedStrings.bin"), default), item => item.Type == BeginSharedStrings);
        Assert.Equal(0u, U32(shared.Data.Span, 0));
        Assert.Equal(1u, U32(shared.Data.Span, 4));
        output.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(output, new("edited.xlsb"));
        var newBook = ExcelSdk.GetDocument(reopened);
        var newSheet = Assert.Single(newBook.Sheets);
        Assert.Equal("00025 中文地址", newSheet.Cells[new(0, 1)].Input);
        Assert.Equal(100, new WorkbookCalculation(newBook).Inspect(newSheet.Id, new(0, 2)).Value.Number);
        Assert.Equal(99, new WorkbookCalculation(newBook).Inspect(newSheet.Id, new(0, 3)).ImportedStaleValue?.Number);
    }

    [Fact]
    public async Task RejectsNativeStructuralAndFormulaChangesWithoutWritingOutput()
    {
        await using var session = await ExcelSdk.OpenAsync(new MemoryStream(Fixture(opaque: true)), new("grid.xlsb"));
        var id = ExcelSdk.GetDocument(session).Sheets[0].Id;
        Change(session, id, new(0, 2), new("=A1*3"));
        Assert.True(session.PreviewSave(Format.Xlsb).RequiresNewDestination);
        using var rejected = new MemoryStream();
        await Assert.ThrowsAsync<WorksSdkException>(() => session.SaveCopyAsync(rejected, Format.Xlsb, allowLoss: true));
        Assert.Equal(0, rejected.Length);
        var preview = session.PreviewSave(Format.Xlsx);
        Assert.Contains(preview.Notices, notice => notice.Code == "XLSB-CACHED-VALUES");
        using var migrated = new MemoryStream();
        await session.SaveCopyAsync(migrated, Format.Xlsx, allowLoss: true);
        migrated.Position = 0;
        await using var exported = await ExcelSdk.OpenAsync(migrated, new("migrated.xlsx"));
        var sheet = ExcelSdk.GetDocument(exported).Sheets[0];
        Assert.Equal("=A1*3", sheet.Cells[new(0, 2)].Input);
        Assert.Equal(new Cell("99", CellValueKind.Number), sheet.Cells[new(0, 3)]);
    }

    [Fact]
    public async Task RetainsManualModeAndBlocksEditsOnAProtectedSheet()
    {
        await using var manual = await ExcelSdk.OpenAsync(new MemoryStream(Fixture(manual: true)), new("manual.xlsb"));
        var model = ExcelSdk.GetDocument(manual);
        Assert.Equal(WorkbookCalculationMode.Manual, model.CalculationMode);
        Change(manual, model.Sheets[0].Id, new(0, 0), new("100", CellValueKind.Number));
        using var saved = new MemoryStream();
        await manual.SaveCopyAsync(saved, Format.Xlsb);
        saved.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(saved, new("manual.xlsb"));
        var book = ExcelSdk.GetDocument(reopened);
        Assert.Equal(WorkbookCalculationMode.Manual, book.CalculationMode);
        var result = new WorkbookCalculation(book).Inspect(book.Sheets[0].Id, new(0, 2));
        Assert.True(result.NeedsRecalculation);
        Assert.Equal(25, result.DisplayValue.Number);

        await using var locked = await ExcelSdk.OpenAsync(new MemoryStream(Fixture(locked: true)), new("protected.xlsb"));
        Assert.Throws<WorksSdkException>(() => Change(locked, ExcelSdk.GetDocument(locked).Sheets[0].Id, new(0, 0), new("90")));
    }

    [Fact]
    public void EnforcesRecordAndStringBounds()
    {
        Assert.Throws<InvalidDataException>(() => XlsbRecords.Read(new byte[] { 0x83, 0x01, 0x7f }, default).ToArray());
        Assert.Throws<InvalidDataException>(() => XlsbRecords.Read(new byte[] { 0xff, 0xff, 0x01, 0 }, default).ToArray());
        Assert.Throws<InvalidDataException>(() => XlsbRecords.Range(new byte[15]));
    }

    [Fact]
    public void FormulaReferencesUseTheFullWidthOfBinaryWorkbookCoordinates()
    {
        byte[] lastCell = [0x44, 0xff, 0xff, 0x0f, 0x00, 0xff, 0x3f];
        Assert.Equal("$XFD$1048576", BiffFormula.Read(lastCell, new(0, 0), _ => null, _ => null, xlsb: true));
        byte[] previousCell = [0x4c, 0xff, 0xff, 0x0f, 0x00, 0xff, 0xff];
        Assert.Equal("B2", BiffFormula.Read(previousCell, new(2, 2), _ => null, _ => null, xlsb: true));
        lastCell[4] = 1;
        Assert.Null(BiffFormula.Read(lastCell, new(0, 0), _ => null, _ => null, xlsb: true));
    }

    private static void Change(WorksSession session, Guid sheet, CellAddress address, Cell cell) =>
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "test",
            [new SetCells(sheet, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(address, cell))]));

    private static byte[] Fixture(bool opaque = false, bool manual = false, bool locked = false)
    {
        using var target = new MemoryStream();
        using (var zip = new ZipArchive(target, ZipArchiveMode.Create, leaveOpen: true))
        {
            const string relationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/";
            const string package = "http://schemas.openxmlformats.org/package/2006";
            Add(zip, "[Content_Types].xml", Encoding.UTF8.GetBytes($"""
                <Types xmlns="{package}/content-types">
                  <Default Extension="rels" ContentType="{package}/relationships+xml"/>
                  <Default Extension="bin" ContentType="application/octet-stream"/>
                  <Override PartName="/xl/workbook.bin" ContentType="{OpenXmlFormat.XlsbContentType}"/>
                  <Override PartName="/xl/worksheets/sheet1.bin" ContentType="application/vnd.ms-excel.worksheet"/>
                </Types>
                """));
            Add(zip, "_rels/.rels", Encoding.UTF8.GetBytes($"""
                <Relationships xmlns="{package}/relationships"><Relationship Id="rId1" Type="{relationships}officeDocument" Target="xl/workbook.bin"/></Relationships>
                """));
            Add(zip, "xl/_rels/workbook.bin.rels", Encoding.UTF8.GetBytes($"""
                <Relationships xmlns="{package}/relationships">
                  <Relationship Id="rId1" Type="{relationships}worksheet" Target="worksheets/sheet1.bin"/>
                  <Relationship Id="rId2" Type="{relationships}sharedStrings" Target="sharedStrings.bin"/>
                </Relationships>
                """));
            var calc = new byte[26];
            WriteUInt32LittleEndian(calc.AsSpan(4), manual ? 0u : 1u);
            WriteUInt16LittleEndian(calc.AsSpan(24), 10);
            Add(zip, "xl/workbook.bin", Records((BeginBook, []), (143, []),
                (BundleSheet, [0, 0, 0, 0, 1, 0, 0, 0, .. WriteString("rId1"), .. WriteString("Data")]),
                (144, []), (Calculation, calc), (EndBook, [])));
            var row = new byte[25];
            WriteUInt32LittleEndian(row.AsSpan(13), 1);
            WriteUInt32LittleEndian(row.AsSpan(21), 3);
            var number = new byte[16];
            WriteDoubleLittleEndian(number.AsSpan(8), 12.5);
            var features = new List<(int, byte[])>
            {
                (BeginSheet, []), (Dimension, [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 3, 0, 0, 0]),
                (BeginSheetData, []), (Row, row), (Real, number), (SharedString, [1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]),
                (FormulaNumber, Formula(2, 25, [0x44, 0, 0, 0, 0, 0, 0xc0, 0x1e, 2, 0, 5]))
            };
            if (opaque) features.Add((FormulaNumber, Formula(3, 99, [0x01, 0, 0, 0, 0])));
            features.Add((EndSheetData, []));
            if (locked)
            {
                var protection = new byte[66];
                WriteUInt32LittleEndian(protection.AsSpan(2), 1);
                features.Add((SheetProtection, protection));
            }
            features.Add((EndSheet, []));
            Add(zip, "xl/worksheets/sheet1.bin", Records([.. features]));
            Add(zip, "xl/sharedStrings.bin", Records((BeginSharedStrings, [1, 0, 0, 0, 1, 0, 0, 0]),
                (SharedStringItem, [0, .. WriteString("001来源")]), (EndSharedStrings, [])));
            Add(zip, "xl/foreign.bin", [1, 4, 16, 64]);
        }
        return target.ToArray();
    }

    private static byte[] Formula(byte column, double cache, byte[] tokens)
    {
        var result = new byte[26 + tokens.Length];
        result[0] = column;
        WriteDoubleLittleEndian(result.AsSpan(8), cache);
        WriteUInt32LittleEndian(result.AsSpan(18), (uint)tokens.Length);
        tokens.CopyTo(result.AsSpan(22));
        return result;
    }

    private static byte[] Records(params (int Type, byte[] Payload)[] records)
    {
        using var target = new MemoryStream();
        foreach (var (type, payload) in records) XlsbRecords.Write(target, type, payload);
        return target.ToArray();
    }

    private static void Add(ZipArchive zip, string name, byte[] data)
    {
        using var output = zip.CreateEntry(name).Open();
        output.Write(data);
    }

    private static byte[] Part(byte[] source, string name)
    {
        using var zip = new ZipArchive(new MemoryStream(source));
        using var input = zip.GetEntry(name)!.Open();
        using var output = new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
    }
}
