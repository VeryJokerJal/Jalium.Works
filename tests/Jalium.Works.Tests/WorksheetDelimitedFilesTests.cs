using System.Collections.Immutable;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetDelimitedFilesTests
{
    private const string Source = "Code;Amount;Date;Literal;Formula;Memo\r\n" +
        "00123;1,50;31.12.2025;=9+9;=B2*2;\"comma, \"\"quote\"\"\r\nnext\"\r\n" +
        "12345678901234567;2,75;invalid;+SUM(A1);plain;end\r\n";

    private static readonly WorksheetDelimitedImportOptions Options = new(CultureName: "de-DE",
        DefaultType: WorksheetDelimitedColumnType.Automatic,
        Columns: [new(2, WorksheetDelimitedColumnType.Date), new(3, WorksheetDelimitedColumnType.Text),
            new(4, WorksheetDelimitedColumnType.Formula)]);

    [Fact]
    public async Task PreviewUsesBomAndRegionalTypesAndCommitsOneUndoableRecord()
    {
        byte[] source = [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(Source)];
        await using var session = ExcelSdk.Create();
        Guid sheetId = ExcelSdk.GetDocument(session).Sheets[0].Id;
        var preview = ExcelSdk.PreviewDelimitedImport(session, sheetId, Address("A1"), source, "selected/Import.csv", Options);
        Assert.Equal(0, session.GetSnapshot().Revision);
        Assert.True(preview.CanApply);
        Assert.Equal(WorksheetTextEncoding.Utf16LittleEndian, preview.Record.Encoding);
        Assert.True(preview.Record.HasBom);
        Assert.Equal(';', preview.Record.Delimiter);
        Assert.Equal(3, preview.Record.RowCount);
        Assert.Equal(6, preview.Record.ColumnCount);
        Assert.Equal(1, preview.Record.FormulaCount);
        Assert.Equal(4, preview.Record.KeptTextCount);
        Assert.Equal("Import.csv", preview.Record.SourceName);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(source)), preview.Record.Sha256);
        Assert.Equal("Amount", preview.Columns[1].Heading);
        Assert.Equal(WorksheetDelimitedColumnType.Automatic, preview.Columns[1].Type);

        Guid idempotencyKey = Guid.NewGuid();
        var done = ExcelSdk.ApplyDelimitedImport(session, preview, idempotencyKey, "text-import");
        Assert.Equal(1, done.Revision);
        Assert.Equal(done.Revision, ExcelSdk.ApplyDelimitedImport(session, preview, idempotencyKey, "text-import").Revision);
        var workbook = ExcelSdk.GetDocument(session);
        var sheet = workbook.Sheets[0];
        Assert.Equal(new Cell("00123", CellValueKind.Text), sheet.Cells[Address("A2")]);
        Assert.Equal(new Cell("12345678901234567", CellValueKind.Text), sheet.Cells[Address("A3")]);
        Assert.Equal(new Cell("1.5", CellValueKind.Number), sheet.Cells[Address("B2")]);
        Assert.Equal(CellNumberFormat.Date, sheet.Cells[Address("C2")].Style?.NumberFormat);
        Assert.Equal("invalid", sheet.Cells[Address("C3")].Input);
        Assert.Equal(new Cell("=9+9", CellValueKind.Text), sheet.Cells[Address("D2")]);
        Assert.Equal(3d, new WorkbookCalculation(workbook).Value(sheetId, Address("E2")).Number);
        Assert.Equal("comma, \"quote\"\r\nnext", sheet.Cells[Address("F2")].Input);
        Assert.Equal(preview.Record.Id, Assert.Single(ExcelSdk.GetDelimitedImports(session)).Id);

        Assert.True(session.Undo());
        Assert.Empty(ExcelSdk.GetDocument(session).Sheets[0].Cells);
        Assert.Empty(ExcelSdk.GetDelimitedImports(session));
        Assert.False(session.Undo());
        Assert.True(session.Redo());
        Assert.Single(ExcelSdk.GetDelimitedImports(session));
    }

    [Theory]
    [InlineData(WorksFormat.Xlsx)]
    [InlineData(WorksFormat.Works)]
    public async Task ImportChoicesSurviveSavingAndReopening(WorksFormat format)
    {
        await using var session = ExcelSdk.Create();
        var preview = ExcelSdk.PreviewDelimitedImport(session, ExcelSdk.GetDocument(session).Sheets[0].Id, Address("A1"),
            Encoding.UTF8.GetBytes(Source), "Import.csv", Options);
        ExcelSdk.ApplyDelimitedImport(session, preview, Guid.NewGuid(), "text-import");
        using var copy = new MemoryStream();
        await session.SaveCopyAsync(copy, format);
        copy.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(copy, new("typed" + DocumentStore.Extension(format)));
        var record = Assert.Single(ExcelSdk.GetDelimitedImports(reopened));
        Assert.Equal(preview.Record.Id, record.Id);
        Assert.Equal(preview.Record.Sha256, record.Sha256);
        Assert.Equal("de-DE", record.Options.CultureName);
        Assert.True(preview.Record.Options.Columns.SequenceEqual(record.Options.Columns));
        Assert.Equal("00123", ExcelSdk.GetDocument(reopened).Sheets[0].Cells[Address("A2")].Input);
        Assert.Empty(reopened.Compatibility);
    }

    [Fact]
    public async Task ImportPatchesTheOriginalWorkbookAndRetainsUnrelatedParts()
    {
        await using var template = ExcelSdk.Create();
        using var package = new MemoryStream();
        await template.SaveCopyAsync(package, WorksFormat.Xlsx);
        package.Position = 0;
        const string retained = "xl/untouched-part.bin";
        using (var zip = new ZipArchive(package, ZipArchiveMode.Update, leaveOpen: true))
        using (var stream = zip.CreateEntry(retained).Open())
            stream.Write([17, 21, 25]);
        package.Position = 0;
        await using var workbook = await ExcelSdk.OpenAsync(package, new("original.xlsx"));
        var sheet = ExcelSdk.GetDocument(workbook).Sheets[0];
        var preview = ExcelSdk.PreviewDelimitedImport(workbook, sheet.Id, Address("A1"), "ID,Value\n00123,2\n"u8.ToArray(),
            "records.csv", new(DefaultType: WorksheetDelimitedColumnType.Automatic));
        ExcelSdk.ApplyDelimitedImport(workbook, preview, Guid.NewGuid(), "text-import");

        using var written = new MemoryStream();
        await workbook.SaveCopyAsync(written, WorksFormat.Xlsx);
        written.Position = 0;
        using (var zip = new ZipArchive(written, ZipArchiveMode.Read, leaveOpen: true))
        using (var stream = zip.GetEntry(retained)!.Open())
        {
            using var content = new MemoryStream();
            stream.CopyTo(content);
            Assert.Equal(new byte[] { 17, 21, 25 }, content.ToArray());
        }

        written.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(written, new("updated.xlsx"));
        Assert.Equal(preview.Record.Id, Assert.Single(ExcelSdk.GetDelimitedImports(reopened)).Id);
        Assert.Equal(CellValueKind.Text, ExcelSdk.GetDocument(reopened).Sheets[0].Cells[Address("A2")].ValueKind);
    }

    [Fact]
    public async Task ExportUsesOnlyTheChosenSheetEncodingAndFormulaPolicy()
    {
        var first = new Worksheet(Guid.NewGuid(), "First", ImmutableDictionary<CellAddress, Cell>.Empty.Add(Address("A1"), new("exclude-me")));
        var second = new Worksheet(Guid.NewGuid(), "Second", ImmutableDictionary<CellAddress, Cell>.Empty
            .Add(Address("A1"), new Cell("1.5", CellValueKind.Number))
            .Add(Address("B1"), new Cell("=A1*2"))
            .Add(Address("C1"), new Cell(" =text", CellValueKind.Text))
            .Add(Address("D1"), new Cell("semi; \"quote\"\r\nnewline", CellValueKind.Text)));
        await using var workbook = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [first, second]));
        using var buffer = new MemoryStream();
        var export = new WorksheetDelimitedExportOptions(';', WorksheetTextEncoding.Utf16BigEndian, CultureName: "de-DE");
        await ExcelSdk.WriteDelimitedAsync(workbook, second.Id, buffer, export);
        byte[] bytes = buffer.ToArray();
        Assert.True(bytes.AsSpan().StartsWith(Encoding.BigEndianUnicode.GetPreamble()));
        string text = Encoding.BigEndianUnicode.GetString(bytes.AsSpan(2));
        Assert.DoesNotContain("exclude-me", text, StringComparison.Ordinal);
        Assert.Equal(new[] { "1,5", "3", "' =text", "semi; \"quote\"\r\nnewline" },
            DelimitedText.Read(text, ';').Select(field => field.Value));

        using var raw = new MemoryStream();
        await ExcelSdk.WriteDelimitedAsync(workbook, second.Id, raw, export with
        {
            Encoding = WorksheetTextEncoding.Utf8, WriteBom = false, WriteFormulas = true, ProtectFormulaLikeText = false
        });
        Assert.Equal(new[] { "1,5", "=A1*2", " =text", "semi; \"quote\"\r\nnewline" },
            DelimitedText.Read(Encoding.UTF8.GetString(raw.ToArray()), ';').Select(field => field.Value));
    }

    [Fact]
    public async Task InvalidSettingsAndStalePreviewsLeaveWorkbookAndHistoryUntouched()
    {
        await using var session = ExcelSdk.Create();
        var workbook = ExcelSdk.GetDocument(session);
        var sheet = workbook.Sheets[0];
        var source = Encoding.UTF8.GetBytes("0123,=8+9");
        Assert.Throws<ArgumentException>(() => ExcelSdk.PreviewDelimitedImport(session, sheet.Id, Address("A1"), source,
            "typed.csv", new(DefaultType: WorksheetDelimitedColumnType.Formula)));
        var preview = ExcelSdk.PreviewDelimitedImport(session, sheet.Id, Address("A1"), source, "typed.csv", new(FirstRowIsHeader: false));
        session.ApplyCommands(new(workbook.Id, 0, Guid.NewGuid(), "test", [new SetCells(sheet.Id,
            ImmutableDictionary<CellAddress, Cell?>.Empty.Add(Address("A1"), new Cell("preserve")))]));
        Assert.Equal("REVISION_CONFLICT", Assert.Throws<WorksSdkException>(() =>
            ExcelSdk.ApplyDelimitedImport(session, preview, Guid.NewGuid(), "text-import")).Diagnostic.Code);
        Assert.Empty(ExcelSdk.GetDelimitedImports(session));
        var protectedPlan = ExcelSdk.PreviewDelimitedImport(session, sheet.Id, Address("A1"), source, "typed.csv", new(FirstRowIsHeader: false));
        Assert.False(protectedPlan.CanApply);
        Assert.Equal(1, protectedPlan.Changes.Overwrites);
        Assert.Equal("preserve", ExcelSdk.GetDocument(session).Sheets[0].Cells[Address("A1")].Input);
    }

    [Fact]
    public async Task ImportsUseTheExistingEditableCellProtectionRules()
    {
        var opened = Worksheet.Create("Editable") with
        {
            Protection = new WorksheetProtection(),
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(Address("A1"), new Cell("", Style: new CellStyle { Locked = false }))
        };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [opened]));
        var options = new WorksheetDelimitedImportOptions(FirstRowIsHeader: false);
        var preview = ExcelSdk.PreviewDelimitedImport(session, opened.Id, Address("A1"), "00123"u8.ToArray(), "data.csv", options);
        Assert.True(ExcelSdk.ApplyDelimitedImport(session, preview, Guid.NewGuid(), "text-import").Changed);
        Assert.False(ExcelSdk.GetDocument(session).Sheets[0].Cells[Address("A1")].Style!.Locked);
        Assert.Throws<SpreadsheetProtectionException>(() => ExcelSdk.PreviewDelimitedImport(session, opened.Id, Address("B1"),
            "locked"u8.ToArray(), "data.csv", options));
        Assert.Single(ExcelSdk.GetDelimitedImports(session));
    }

    private static CellAddress Address(string address)
    {
        Assert.True(CellAddress.TryParse(address, out var parsed));
        return parsed;
    }
}
