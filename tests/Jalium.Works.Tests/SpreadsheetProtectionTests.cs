using System.Collections.Immutable;
using System.IO.Compression;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class SpreadsheetProtectionTests
{
    [Fact]
    public async Task ProtectedWritesFillAndClearShareTheTransactionalBoundary()
    {
        var book = Workbook();
        var sheet = book.Sheets[0];
        await using var session = ExcelSdk.FromDocument(book);
        var locked = new CellAddress(0, 0);
        var open = new CellAddress(0, 1);
        var editableRegion = new CellAddress(2, 0);
        VerifyDenied(new SetCells(sheet.Id, Cells((open, new("new")), (locked, new("replace")))));
        VerifyDenied(new FillRange(sheet.Id, new(locked, new(1, 0)), FillDirection.Down));
        VerifyDenied(new SetCells(sheet.Id, Cells((locked, null))));
        VerifyDenied(new SetCells(sheet.Id, Cells((new(1, 1), new("credential-only range")))));
        VerifyDenied(new SetCells(sheet.Id, Cells((open, new("different", Style: new CellStyle(Bold: true))))));
        VerifyDenied(new SetWorksheetEditableRanges(sheet.Id, []));
        VerifyDenied(new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Row, 0, 1));
        VerifyDenied(new SortRows(sheet.Id, new(locked, open), [new(0)]));
        Assert.Same(book, session.GetSnapshot().Document);

        var applied = session.ApplyCommands(new(session.DocumentId, 0, Guid.NewGuid(), "owner",
            [new SetCells(sheet.Id, Cells((open, null), (editableRegion, new("saved"))))]));
        var current = ExcelSdk.GetDocument(session).Sheets[0];
        Assert.Equal(1, applied.Revision);
        Assert.Equal(false, current.Cells[open].Style?.Locked);
        Assert.Equal("", current.Cells[open].Input);
        Assert.Equal("saved", current.Cells[editableRegion].Input);
        Assert.True(WorksheetProtectionPolicy.CanWriteCell(current, open));

        void VerifyDenied(DocumentEdit edit) =>
            Assert.Equal("WORKSHEET_PROTECTED", Assert.Throws<WorksSdkException>(() =>
                session.ApplyCommands(new(session.DocumentId, 0, Guid.NewGuid(), "editor", [edit]))).Diagnostic.Code);
    }

    [Fact]
    public async Task VerifiersRoundTripWithoutPasswordsAndUnlockOnlyAfterVerification()
    {
        const string synthetic = "works-protection-probe-星";
        var book = Workbook();
        var key = SpreadsheetProtectionKey.Create(synthetic);
        book = book with
        {
            Protection = new(new SpreadsheetProtectionKey(LegacyHash: "83AF")),
            Sheets = [book.Sheets[0] with { Protection = new(key, AllowSort: true) }]
        };
        await using var created = ExcelSdk.FromDocument(book);
        foreach (var format in new[] { EngineFormat.Xlsx, EngineFormat.Works })
        {
            using var buffer = new MemoryStream();
            await created.SaveCopyAsync(buffer, format);
            if (format == EngineFormat.Xlsx)
            {
                using var copy = new MemoryStream(buffer.ToArray());
                using (var file = SpreadsheetDocument.Open(copy, false)) Assert.Empty(new OpenXmlValidator().Validate(file));
                copy.Position = 0;
                using var archive = new ZipArchive(copy, ZipArchiveMode.Read);
                using var text = new StreamReader(archive.GetEntry("xl/worksheets/sheet1.xml")!.Open());
                Assert.DoesNotContain(synthetic, text.ReadToEnd());
            }
            buffer.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(buffer, new WorksOpenOptions("protection" + DocumentStore.Extension(format)));
            var sheet = ExcelSdk.GetDocument(reopened).Sheets[0];
            Assert.Equal(key, sheet.Protection?.Key);
            Assert.True(sheet.Protection?.AllowSort);
            Assert.False(WorksheetProtectionPolicy.CanShowFormula(sheet, default));
            Assert.Equal(2, sheet.EditableRanges.Length);
            Assert.Empty(reopened.Compatibility);
            var blocked = Assert.Throws<WorksSdkException>(() => reopened.ApplyCommands(new(reopened.DocumentId, 0, Guid.NewGuid(), "editor",
                [new SetWorkbookProtection(null), new RenameWorksheet(sheet.Id, "New")])));
            Assert.Equal("WORKSHEET_PROTECTED", blocked.Diagnostic.Code);
            Assert.Equal("WORKSHEET_PROTECTED", (await Assert.ThrowsAsync<WorksSdkException>(() =>
                ExcelSdk.RemoveWorksheetProtectionAsync(reopened, sheet.Id, "incorrect"))).Diagnostic.Code);
            Assert.Equal(0, reopened.GetSnapshot().Revision);
            Assert.True((await ExcelSdk.RemoveWorksheetProtectionAsync(reopened, sheet.Id, synthetic)).Changed);
            Assert.True((await ExcelSdk.RemoveWorkbookProtectionAsync(reopened, "password")).Changed);
            var accepted = reopened.ApplyCommands(new(reopened.DocumentId, 2, Guid.NewGuid(), "owner", [new RenameWorksheet(sheet.Id, "New")]));
            Assert.Equal(3, accepted.Revision);
        }
    }

    [Fact]
    public async Task AnEditableRegionTracksStructuralChangesAndProtectedCommandsDoNotRelaxIt()
    {
        var book = Workbook();
        var sheet = book.Sheets[0];
        await using var session = ExcelSdk.FromDocument(book with { Sheets = [sheet with { Protection = null }] });
        var committed = session.ApplyCommands(new(session.DocumentId, 0, Guid.NewGuid(), "owner",
            [new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Row, 0, 1), new SetWorksheetProtection(sheet.Id, new())]));
        Assert.Equal(1, committed.Revision);
        var updated = ExcelSdk.GetDocument(session).Sheets[0];
        Assert.Equal("A4:B4", updated.EditableRanges[0].Areas[0].ToString());
        Assert.False(WorksheetProtectionPolicy.CanWriteCell(updated, new(2, 0)));
        Assert.True(WorksheetProtectionPolicy.CanWriteCell(updated, new(3, 0)));
    }

    [Fact]
    public void UndoCannotCrossAnEditProtectionChange()
    {
        var book = Workbook();
        var editable = book.Sheets[0] with { Protection = null };
        var session = DocumentSession.FromDocument(book with { Sheets = [editable] });
        session.Execute(new SetCells(editable.Id, Cells((default, new("prior edit")))));
        session.Execute(new SetWorksheetProtection(editable.Id, new(new SpreadsheetProtectionKey(LegacyHash: "83AF"))));

        Assert.False(session.Undo());
        Assert.False(session.Redo());
        Assert.Throws<SpreadsheetProtectionException>(() => session.Execute(new SetWorksheetProtection(editable.Id, null)));
        Assert.Throws<SpreadsheetProtectionException>(() => session.Execute(new SetCells(editable.Id, Cells((default, new("denied"))))));
        session.RemoveSpreadsheetProtection(editable.Id, "password");
        Assert.False(session.Redo());
        Assert.False(session.Undo());

        var temporary = Worksheet.Create("Temporary");
        var reordered = DocumentSession.FromDocument(book with { Sheets = [temporary, editable] });
        reordered.Execute(new EditBatch([new DeleteWorksheet(temporary.Id), new AddWorksheet(Worksheet.Create("Replacement")),
            new SetWorksheetProtection(editable.Id, new(new SpreadsheetProtectionKey(LegacyHash: "83AF")))]));
        Assert.False(reordered.Undo());
    }

    private static WorkbookDocument Workbook()
    {
        var sheet = Worksheet.Create("Inputs") with
        {
            Cells = Cells((default, new("=2+2", Style: new CellStyle { HiddenFormula = true })),
                (new(0, 1), new("editable", Style: new CellStyle { Locked = false })))
                .ToImmutableDictionary(item => item.Key, item => item.Value!),
            Protection = new(),
            EditableRanges =
            [
                new("Entry", [new(new(2, 0), new(2, 1))]),
                new("Access restricted", [new(new(1, 1), new(1, 1))], new SpreadsheetProtectionKey(LegacyHash: "83AF"))
            ]
        };
        return new WorkbookDocument(Guid.NewGuid(), [sheet]);
    }

    private static ImmutableDictionary<CellAddress, Cell?> Cells(params (CellAddress Address, Cell? Cell)[] items) =>
        items.ToImmutableDictionary(item => item.Address, item => item.Cell);
}
