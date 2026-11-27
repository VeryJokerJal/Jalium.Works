using System.Collections.Immutable;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

namespace Jalium.Works.Tests;

public sealed class WorksheetCleanupTests
{
    [Fact]
    public async Task SplitPreviewsOverwriteAndInferenceThenCommitsOneReplayableXlsxEdit()
    {
        var workbook = Create(("A1", new Cell("001;\"East; Ops\";03/04/2024;2024-03-04;42;TRUE;=1+1;1234567890123456")),
            ("A2", new Cell("002;9")), ("B1", new Cell("prior")));
        var sheet = workbook.Sheets[0];
        await using var session = ExcelSdk.FromDocument(workbook);
        var options = new WorksheetSplitOptions(';', WorksheetTextInference.SafeTypes);
        var preview = ExcelSdk.PreviewTextToColumns(session, sheet.Id, Range("A1", "A2"), Address("A1"), options);
        Assert.False(preview.CanApply);
        Assert.Equal(1, preview.Overwrites);
        Assert.Equal(4, preview.InferredValues);
        Assert.Equal(5, preview.AmbiguousValues);
        Assert.Contains(preview.Sample, field => field.After == "03/04/2024" && field.Note!.Contains("歧义", StringComparison.Ordinal));
        Assert.Same(workbook, session.GetSnapshot().Document);

        preview = ExcelSdk.PreviewTextToColumns(session, sheet.Id, Range("A1", "A2"), Address("A1"), options with { Overwrite = true });
        Assert.True(preview.CanApply);
        Assert.Equal("A1:H2", preview.AffectedRange.ToString());
        var key = Guid.NewGuid();
        var result = ExcelSdk.ApplyCleanup(session, preview, key, "cleanup-test");
        Assert.True(result.Changed);
        Assert.Equal(result, ExcelSdk.ApplyCleanup(session, preview, key, "cleanup-test"));
        Assert.Equal("REVISION_CONFLICT", Assert.Throws<WorksSdkException>(() =>
            ExcelSdk.ApplyCleanup(session, preview, Guid.NewGuid(), "cleanup-test")).Diagnostic.Code);

        Check(ExcelSdk.GetDocument(session).Sheets[0]);
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, Engine.DocumentFormat.Xlsx);
        output.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(output, new WorksOpenOptions("cleanup.xlsx"));
        Check(ExcelSdk.GetDocument(reopened).Sheets[0]);

        Assert.True(session.Undo());
        Assert.Same(workbook, session.GetSnapshot().Document);
        Assert.True(session.Redo());
        Check(ExcelSdk.GetDocument(session).Sheets[0]);

        static void Check(Worksheet actual)
        {
            Assert.Equal(new Cell("001", CellValueKind.Text), actual.Cells[Address("A1")]);
            Assert.Equal("East; Ops", actual.Cells[Address("B1")].Input);
            Assert.Equal(new Cell("03/04/2024", CellValueKind.Text), actual.Cells[Address("C1")]);
            Assert.Equal(CellNumberFormat.Date, actual.Cells[Address("D1")].Style!.NumberFormat);
            Assert.Equal(CellValueKind.Number, actual.Cells[Address("E1")].ValueKind);
            Assert.Equal(CellValueKind.Boolean, actual.Cells[Address("F1")].ValueKind);
            Assert.Equal(new Cell("=1+1", CellValueKind.Text), actual.Cells[Address("G1")]);
            Assert.Equal(new Cell("1234567890123456", CellValueKind.Text), actual.Cells[Address("H1")]);
        }
    }

    [Fact]
    public void EncodedInputIsStrictAndQuotedFieldsPreserveLeadingZeroes()
    {
        var workbook = Create();
        var sheet = workbook.Sheets[0];
        var snapshot = new DocumentSnapshot(0, workbook);
        var options = new WorksheetSplitOptions('\t', WorksheetTextInference.SafeTypes);
        byte[] bytes = [0xd6, 0xd0, 0xce, 0xc4, 9, 48, 48, 49];
        var plan = WorksheetCleanup.PreviewDelimitedBytes(snapshot, sheet.Id, Address("B4"), bytes, WorksheetTextEncoding.Gb18030, options);
        var changes = Assert.IsType<SetCells>(plan.Command).Values;
        Assert.Equal(new Cell("中文", CellValueKind.Text), changes[Address("B4")]);
        Assert.Equal(new Cell("001", CellValueKind.Text), changes[Address("C4")]);
        Assert.Throws<DecoderFallbackException>(() => WorksheetCleanup.PreviewDelimitedBytes(snapshot, sheet.Id, Address("B4"),
            bytes, WorksheetTextEncoding.Utf8, options));
        byte[] littleEndian = [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("\"a\tb\"\t002")];
        Assert.Throws<InvalidDataException>(() => WorksheetCleanup.PreviewDelimitedBytes(snapshot, sheet.Id, Address("B4"),
            littleEndian, WorksheetTextEncoding.Utf16BigEndian, options));
        var unicode = WorksheetCleanup.PreviewDelimitedBytes(snapshot, sheet.Id, Address("B4"), littleEndian,
            WorksheetTextEncoding.Utf16LittleEndian, options);
        Assert.Equal("a\tb", unicode.Command!.Values[Address("B4")]!.Input);
        Assert.Equal("002", unicode.Command.Values[Address("C4")]!.Input);
        Assert.Throws<InvalidDataException>(() => WorksheetCleanup.PreviewDelimitedBytes(snapshot, sheet.Id, Address("B4"),
            Encoding.UTF8.GetBytes("\"open"), WorksheetTextEncoding.Utf8, options));
    }

    [Fact]
    public async Task FindDoesNotEditAndDedupMovesOnlySelectedRecordsWithRecalculatedFormulas()
    {
        var workbook = Create(("A1", new Cell("Key")), ("B1", new Cell("Measurement")), ("C1", new Cell("5")),
            ("A2", new Cell("Alpha")), ("A3", new Cell("alpha")), ("A4", new Cell("Beta")), ("A5", new Cell("BETA")),
            ("B2", new Cell("kept")), ("B3", new Cell("discarded")), ("B5", new Cell("also discarded")),
            ("B4", new Cell("=LEN(A4)+$C$1", Style: new CellStyle(Bold: true), ImportedCache: "999") { ImportedCacheKind = CellValueKind.Number }),
            ("C3", new Cell("outside")));
        var sheet = workbook.Sheets[0];
        await using var session = ExcelSdk.FromDocument(workbook);
        var range = Range("A1", "B5");
        var options = new WorksheetDuplicateOptions([0]);
        var found = ExcelSdk.PreviewRemoveDuplicates(session, sheet.Id, range, options with { FindOnly = true });
        Assert.Equal([2, 4], found.DuplicateRows.ToArray());
        Assert.False(found.CanApply);
        Assert.Empty(ExcelSdk.PreviewRemoveDuplicates(session, sheet.Id, range, options with { MatchCase = true }).DuplicateRows);
        var preview = ExcelSdk.PreviewRemoveDuplicates(session, sheet.Id, range, options);
        Assert.Equal([2, 4], preview.DuplicateRows.ToArray());
        Assert.Same(workbook, session.GetSnapshot().Document);
        ExcelSdk.ApplyCleanup(session, preview, Guid.NewGuid(), "cleanup-test");
        var actual = ExcelSdk.GetDocument(session);
        var cells = actual.Sheets[0].Cells;
        Assert.Equal("Key", cells[Address("A1")].Input);
        Assert.Equal("Alpha", cells[Address("A2")].Input);
        Assert.Equal("Beta", cells[Address("A3")].Input);
        Assert.Equal("=LEN(A3)+$C$1", cells[Address("B3")].Input);
        Assert.True(cells[Address("B3")].Style!.Bold);
        Assert.Null(cells[Address("B3")].ImportedCache);
        Assert.Null(cells[Address("B3")].ImportedCacheKind);
        Assert.Equal(9d, new WorkbookCalculation(actual).Value(sheet.Id, Address("B3")).Number);
        Assert.Equal("outside", cells[Address("C3")].Input);
        Assert.DoesNotContain(cells.Keys, address => address.Row >= 3 && address.Column < 2);
        Assert.True(session.Undo());
        Assert.Same(workbook, session.GetSnapshot().Document);
    }

    [Fact]
    public void ProtectionValidationAndHiddenRowsLeaveTheTransactionUntouched()
    {
        var workbook = Create(("A1", new Cell("001,40", Style: new CellStyle { Locked = false })));
        var sheet = workbook.Sheets[0];
        var protectedBook = workbook with { Sheets = [sheet with { Protection = new WorksheetProtection() }] };
        var session = DocumentSession.FromDocument(protectedBook);
        var options = new WorksheetSplitOptions(Inference: WorksheetTextInference.SafeTypes);
        Assert.Throws<SpreadsheetProtectionException>(() => WorksheetCleanup.PreviewTextToColumns(session.Snapshot,
            sheet.Id, Range("A1", "A1"), Address("A1"), options));
        Assert.Equal(0, session.Snapshot.Revision);
        var unlocked = protectedBook.Sheets[0] with
        {
            Cells = sheet.Cells.Add(Address("B1"), new Cell("", Style: new CellStyle { Locked = false }))
        };
        var allowed = WorksheetCleanup.PreviewTextToColumns(new DocumentSnapshot(0, protectedBook with { Sheets = [unlocked] }),
            sheet.Id, Range("A1", "A1"), Address("A1"), options);
        Assert.False(allowed.Command!.Values[Address("B1")]!.Style!.Locked);
        var validated = sheet with
        {
            Validations = [new WorksheetValidation(Guid.NewGuid(), Range("B1", "B1"), WorksheetValidationKind.Whole,
                WorksheetValidationOperator.Less, 10)]
        };
        Assert.Throws<WorksheetValidationException>(() => WorksheetCleanup.PreviewTextToColumns(
            new DocumentSnapshot(0, workbook with { Sheets = [validated] }), sheet.Id, Range("A1", "A1"), Address("A1"), options));
        Assert.Throws<InvalidOperationException>(() => WorksheetCleanup.PreviewRemoveDuplicates(
            new DocumentSnapshot(0, workbook with { Sheets = [sheet with { ManuallyHiddenRows = [1] }] }),
            sheet.Id, Range("A1", "A2"), new WorksheetDuplicateOptions()));
    }

    private static WorkbookDocument Create(params (string Address, Cell Cell)[] entries) => new(Guid.NewGuid(),
        [Worksheet.Create("Cleanup") with { Cells = entries.ToImmutableDictionary(item => Address(item.Address), item => item.Cell) }]);

    private static CellRange Range(string first, string last) => new(Address(first), Address(last));
    private static CellAddress Address(string value)
    {
        Assert.True(CellAddress.TryParse(value, out var address));
        return address;
    }
}
