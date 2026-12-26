using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetReplaceTests
{
    [Fact]
    public async Task RegularExpressionsAndUnicodeWordBoundariesKeepCellAndSelectionOffsets()
    {
        const string label = "𐐀FY26 FY26Ⅵ _FY26 FY26A FY26预算 FY26\u0301 · FY26 / fy27 👩‍💻";
        var sheet = Worksheet.Create("预算") with
        {
            Cells = Cells(("A1", new(label)), ("A2", new("FY27")), ("B1", new("FY28")))
        };
        var next = Worksheet.Create("汇总") with { Cells = Cells(("C1", new("FY29"))) };
        await using var session = Open(sheet, next);
        var options = new ExcelSearchOptions(@"FY(2\d)") { UseRegularExpression = true, MatchWholeWord = true };
        var matches = await ExcelSdk.FindMatchesAsync(session, options);
        Assert.Equal(4, matches.Matches.Length);
        Assert.Equal(label.LastIndexOf("FY26", StringComparison.Ordinal), matches.Matches[0].FirstMatch);
        Assert.Equal(2, matches.Matches[0].Occurrences);
        Assert.Equal(3, (await ExcelSdk.FindMatchesAsync(session, options with { MatchWholeCell = true })).Matches.Length);
        Assert.Equal(2, (await ExcelSdk.FindMatchesAsync(session, options with { Query = "FY27|FY29", MatchWholeCell = true })).Matches.Length);
        var scope = options with { SheetId = sheet.Id, Selection = new(Address("A1"), Address("A2")) };
        var literal = scope with { Query = "FY26", UseRegularExpression = false };
        Assert.Equal(1, Assert.Single((await ExcelSdk.FindMatchesAsync(session, literal)).Matches).Occurrences);
        Assert.Equal(1, (await ExcelSdk.FindMatchesAsync(session, scope with { MatchCase = true })).Matches[0].Occurrences);
        Assert.Empty((await ExcelSdk.FindMatchesAsync(session, scope with { Query = "👩", MatchWholeWord = false })).Matches);
        Assert.Single((await ExcelSdk.FindMatchesAsync(session, scope with { Query = "👩‍💻" })).Matches);
        var preview = await ExcelSdk.PreviewReplaceAsync(session, scope, "$1");
        Assert.Equal(2, preview.ChangeCount);
        Assert.Equal(3, preview.OccurrenceCount);
        Assert.Equal(label.Replace("FY26 / fy27", "$1 / $1", StringComparison.Ordinal), preview.Replacements[0].After);
        Assert.True(ExcelSdk.ApplyReplace(session, preview).Changed);
        var changed = ExcelSdk.GetDocument(session);
        Assert.Equal("$1", changed.Sheets[0].Cells[Address("A2")].Input);
        Assert.Equal("FY28", changed.Sheets[0].Cells[Address("B1")].Input);
        Assert.Equal("FY29", changed.Sheets[1].Cells[Address("C1")].Input);
        Assert.True(session.Undo());
        Assert.Equal(label, ExcelSdk.GetDocument(session).Sheets[0].Cells[Address("A1")].Input);
        Assert.Throws<WorksSdkException>(() => ExcelSdk.ApplyReplace(session, preview));
    }

    [Fact]
    public async Task IdenticalSnapshotsInSeparateSessionsCannotSharePreviewsEvenWithTheSameRetryKey()
    {
        var sheet = Worksheet.Create("Plan") with { Cells = Cells(("A1", new("FY26"))) };
        var book = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        await using var first = ExcelSdk.FromDocument(book);
        await using var other = ExcelSdk.FromDocument(book);
        var unchanged = other.GetSnapshot();
        var plan = await ExcelSdk.PreviewReplaceAsync(first, new("FY26"), "FY27");
        var empty = await ExcelSdk.PreviewReplaceAsync(first, new("Other"), "FY27");
        var retry = Guid.NewGuid();
        Assert.Throws<EditConflictException>(() => ExcelSdk.ApplyReplace(other, empty));
        Assert.Throws<EditConflictException>(() => ExcelSdk.ApplyReplace(other, plan, retry));
        var applied = ExcelSdk.ApplyReplace(first, plan, retry);
        Assert.True(applied.Changed);
        Assert.Equal(applied, ExcelSdk.ApplyReplace(first, plan, retry));
        Assert.Throws<EditConflictException>(() => ExcelSdk.ApplyReplace(other, plan, retry));
        Assert.Same(unchanged, other.GetSnapshot());
        Assert.False(other.Undo());
        Assert.True(first.Undo());
        Assert.False(first.Undo());
    }

    [Fact]
    public async Task InvalidOrZeroLengthRegexNeverChangesWorkbookContentOrHistory()
    {
        await using var session = Open(Worksheet.Create("Input") with { Cells = Cells(("A1", new("Sum 1"))) });
        var snapshot = session.GetSnapshot();
        var options = new ExcelSearchOptions("^|$") { UseRegularExpression = true };
        Assert.Empty((await ExcelSdk.FindMatchesAsync(session, options)).Matches);
        var preview = await ExcelSdk.PreviewReplaceAsync(session, options, "$1");
        Assert.False(ExcelSdk.ApplyReplace(session, preview).Changed);
        foreach (var query in new[] { "(", "(?<=S)um", @"(S)\1" })
            await Assert.ThrowsAsync<ArgumentException>(() => ExcelSdk.FindMatchesAsync(session, options with { Query = query }));
        await Assert.ThrowsAsync<ArgumentException>(() => ExcelSdk.PreviewReplaceAsync(session, options with { Wildcards = true }, "ignored"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExcelSdk.FindMatchesAsync(session, options,
            cancellationToken: new CancellationToken(true)));
        Assert.Same(snapshot, session.GetSnapshot());
    }

    [Fact]
    public async Task MatchesRespectWorkbookOrderFormatCaseWildcardsSelectionAndVisibility()
    {
        var format = new CellStyle(Bold: true, Fill: "#DDECEE");
        var plan = Worksheet.Create("Plan") with
        {
            Cells = Cells(("A1", new("Plan-East?", Style: format)), ("B1", new("Plan-East?")),
                ("A2", new("PLAN-WEST?", Style: format)), ("A3", new("Plan-East? Notes", Style: format)),
                ("A4", new("Plan-East?", Style: format))),
            ManuallyHiddenRows = [3]
        };
        var report = Worksheet.Create("Report") with { Cells = Cells(("C2", new("Plan-East?", Style: format))) };
        await using var session = Open(plan, report);
        var options = new ExcelSearchOptions("Plan-*~?", MatchWholeCell: true, Wildcards: true, Format: format);
        var result = await ExcelSdk.FindMatchesAsync(session, options);
        Assert.Equal(new[] { (plan.Id, "A1"), (plan.Id, "A2"), (report.Id, "C2") },
            result.Matches.Select(hit => (hit.SheetId, hit.Address.ToString())));
        Assert.Single((await ExcelSdk.FindMatchesAsync(session, options with { MatchCase = true, SheetId = plan.Id })).Matches);
        var hidden = Assert.Single((await ExcelSdk.FindMatchesAsync(session, options with { VisibleOnly = false, SheetId = plan.Id,
            Selection = new(Address("A4"), Address("A4")) })).Matches);
        Assert.False(hidden.IsVisible);
        Assert.Equal(5, (await ExcelSdk.FindMatchesAsync(session, new(Format: format, VisibleOnly: false))).Matches.Length);
        Assert.Empty((await ExcelSdk.FindMatchesAsync(session, new("Plan-East?", MatchWholeCell: true,
            SheetId: plan.Id, Selection: new(Address("A3"), Address("A3"))))).Matches);
    }

    [Fact]
    public async Task CrossSheetFormulaReplacementValidatesTheFinalSnapshotAndRebuildsDependencies()
    {
        var rule = new WorksheetValidation(Guid.NewGuid(), new(Address("A2"), Address("A2")), WorksheetValidationKind.Custom)
        { FirstFormula = "=A2=Report!A2" };
        var plan = Worksheet.Create("Plan") with
        {
            Cells = Cells(("A2", new("=B1*2", ImportedCache: "4")), ("B1", new("2")), ("C1", new("5"))),
            Validations = [rule]
        };
        var report = Worksheet.Create("Report") with
        {
            Cells = Cells(("A2", new("=B1*2")), ("B1", new("2")), ("C1", new("5")), ("D2", new("=Plan!A2+A2")))
        };
        await using var session = Open(plan, report);
        var before = ExcelSdk.GetDocument(session);
        var priorCalculation = new WorkbookCalculation(before);
        Assert.Equal(8, priorCalculation.Value(report.Id, Address("D2")).Number);
        var options = new ExcelSearchOptions("=B1*2", ExcelSearchTarget.Formulas, MatchWholeCell: true);
        var preview = await ExcelSdk.PreviewReplaceAsync(session, options, "=C1*2");
        Assert.Null(preview.BatchError);
        Assert.Equal(2, preview.ChangeCount);
        Assert.All(preview.Replacements, row => Assert.Equal("=C1*2", row.After));
        Assert.Same(before, ExcelSdk.GetDocument(session));
        var key = Guid.NewGuid();
        var edit = ExcelSdk.ApplyReplace(session, preview, key);
        Assert.True(edit.Changed);
        Assert.Equal(edit, ExcelSdk.ApplyReplace(session, preview, key));
        Assert.Throws<WorksSdkException>(() => ExcelSdk.ApplyReplace(session, preview));
        var after = ExcelSdk.GetDocument(session);
        var recalculated = priorCalculation.WithDocument(after);
        Assert.Equal(20, recalculated.Value(report.Id, Address("D2")).Number);
        Assert.Null(after.Sheets[0].Cells[Address("A2")].ImportedCache);
        Assert.True(session.Undo());
        Assert.Same(before, ExcelSdk.GetDocument(session));
        Assert.True(session.Redo());
        Assert.Equal(20, new WorkbookCalculation(ExcelSdk.GetDocument(session)).Value(report.Id, Address("D2")).Number);
        Edit(session, new SetCells(report.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(Address("C1"), new Cell("7"))));
        Assert.Equal(24, recalculated.WithDocument(ExcelSdk.GetDocument(session)).Value(report.Id, Address("D2")).Number);
    }

    [Fact]
    public async Task BlocksInvalidSyntaxAndReportsAValidationFailureWithoutPartialWrites()
    {
        var rule = new WorksheetValidation(Guid.NewGuid(), new(Address("A1"), Address("A1")), WorksheetValidationKind.Whole,
            WorksheetValidationOperator.Less, 5);
        var plan = Worksheet.Create("Plan") with { Cells = Cells(("A1", new("=2+1"))), Validations = [rule] };
        var report = Worksheet.Create("Report") with { Cells = Cells(("B1", new("=2+1"))) };
        await using var session = Open(plan, report);
        var options = new ExcelSearchOptions("2+1", ExcelSearchTarget.Formulas);
        var syntax = await ExcelSdk.PreviewReplaceAsync(session, options, "SUM(");
        Assert.Equal(0, syntax.ChangeCount);
        Assert.All(syntax.Replacements, row => Assert.Contains("语法", row.BlockedReason));
        var invalid = await ExcelSdk.PreviewReplaceAsync(session, options, "7+1");
        Assert.NotNull(invalid.BatchError);
        Assert.All(invalid.Replacements, row => Assert.False(row.WillChange));
        Assert.NotNull(invalid.Replacements[0].BlockedReason);
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.ApplyReplace(session, invalid));
        Assert.Equal(0, session.GetSnapshot().Revision);
        Assert.Equal("=2+1", ExcelSdk.GetDocument(session).Sheets[1].Cells[Address("B1")].Input);
    }

    [Fact]
    public async Task FindsCalculatedAndFormattedValuesWhilePreservingTypedInputsAndProtectedFormulas()
    {
        var format = new CellStyle(NumberFormat: CellNumberFormat.Decimal) { NumberFormatCode = "0000" };
        var sheet = Worksheet.Create("Inventory") with
        {
            Cells = Cells(("A1", new("7", CellValueKind.Number, format)), ("A2", new("0017", CellValueKind.Text)),
                ("A3", new("=SEQUENCE(2,1,7,1)", Style: new CellStyle { HiddenFormula = true })),
                ("B1", new("7", Style: new CellStyle { Locked = false }))),
            Protection = new()
        };
        await using var locked = Open(sheet);
        Assert.Empty((await ExcelSdk.FindMatchesAsync(locked, new("SEQUENCE", ExcelSearchTarget.Formulas))).Matches);
        var calculated = Assert.Single((await ExcelSdk.FindMatchesAsync(locked, new("8", ExcelSearchTarget.Values, MatchWholeCell: true))).Matches);
        Assert.Equal(Address("A4"), calculated.Address);
        var lockedPreview = await ExcelSdk.PreviewReplaceAsync(locked, new("7", MatchWholeCell: true), "9");
        Assert.Equal(1, lockedPreview.ChangeCount);
        Assert.NotNull(lockedPreview.Replacements[0].BlockedReason);

        await using var editable = Open(sheet with { Protection = null });
        var partial = await ExcelSdk.PreviewReplaceAsync(editable, new("000", ExcelSearchTarget.Values), "9");
        Assert.NotNull(Assert.Single(partial.Replacements).BlockedReason);
        var displayed = await ExcelSdk.PreviewReplaceAsync(editable, new("0007", ExcelSearchTarget.Values, MatchWholeCell: true), "12");
        Assert.Equal("0012", Assert.Single(displayed.Replacements).After);
        ExcelSdk.ApplyReplace(editable, displayed);
        var text = await ExcelSdk.PreviewReplaceAsync(editable, new("0017", MatchWholeCell: true), "=UNTOUCHED");
        ExcelSdk.ApplyReplace(editable, text);
        var cells = ExcelSdk.GetDocument(editable).Sheets[0].Cells;
        Assert.Equal(new Cell("12", CellValueKind.Number, format), cells[Address("A1")]);
        Assert.Equal(new Cell("=UNTOUCHED", CellValueKind.Text), cells[Address("A2")]);
    }

    [Fact]
    public async Task RenamingATableHeaderReportsStructuredReferenceUpdatesWithoutRewritingStringLiterals()
    {
        var source = Worksheet.Create("Data");
        var report = Worksheet.Create("Report");
        var table = new WorkbookTable(Guid.NewGuid(), "Orders", new(Address("A1"), Address("A2")), [new("Old")]);
        await using var session = Open(source, report);
        Edit(session, new SetWorkbookTable(source.Id, table),
            new SetCells(report.Id, Cells(("A1", new("=SUM(Orders[Old])")), ("A2", new("=\"Old\"")))
                .ToImmutableDictionary(pair => pair.Key, pair => (Cell?)pair.Value)));
        var preview = await ExcelSdk.PreviewReplaceAsync(session, new("Old", ExcelSearchTarget.Values, SheetId: source.Id,
            MatchWholeCell: true), "Current");
        Assert.Equal(1, preview.ChangeCount);
        Assert.Equal(1, preview.RelatedCellChanges);
        ExcelSdk.ApplyReplace(session, preview);
        var book = ExcelSdk.GetDocument(session);
        Assert.Equal("Current", book.Sheets[0].Tables[0].Columns[0].Title);
        Assert.Equal("=SUM(Orders[Current])", book.Sheets[1].Cells[Address("A1")].Input);
        Assert.Equal("=\"Old\"", book.Sheets[1].Cells[Address("A2")].Input);
    }

    [Fact]
    public async Task LocalizedFormulaAndNotesRetainNativeWorkbookStorageAndIdentity()
    {
        var note = new WorksheetNote(Guid.NewGuid(), "Lin", "FY? Draft", IsPinned: true);
        var first = Worksheet.Create("Budget") with
        { Cells = Cells(("B1", new("=SUM(2,3)"))), Notes = ImmutableDictionary<CellAddress, WorksheetNote>.Empty.Add(Address("A20"), note) };
        var second = Worksheet.Create("Staffing") with
        { Notes = ImmutableDictionary<CellAddress, WorksheetNote>.Empty.Add(Address("D9"), note with { Id = Guid.NewGuid() }) };
        await using var session = Open(first, second);
        var formula = await ExcelSdk.PreviewReplaceAsync(session, new("SUMME(2;3)", ExcelSearchTarget.Formulas,
            FormulaLocale: WorksheetFormulaLocale.DeDe), "SUMME(5;3)");
        Assert.Equal(1, formula.ChangeCount);
        ExcelSdk.ApplyReplace(session, formula);
        Assert.Equal("=SUM(5,3)", ExcelSdk.GetDocument(session).Sheets[0].Cells[Address("B1")].Input);
        var notes = await ExcelSdk.PreviewReplaceAsync(session, new("FY~?", ExcelSearchTarget.Notes, Wildcards: true), "Published");
        Assert.Equal(2, notes.ChangeCount);
        ExcelSdk.ApplyReplace(session, notes);
        foreach (var format in new[] { Format.Xlsx, Format.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            stream.Position = 0;
            if (format == Format.Xlsx)
            {
                using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
                using var sheet = archive.GetEntry("xl/worksheets/sheet1.xml")!.Open();
                var data = XElement.Load(sheet);
                Assert.Contains(data.Descendants(), item => item.Name.LocalName == "f" && item.Value == "SUM(5,3)");
            }
            stream.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(stream, new WorksOpenOptions("budget" + DocumentStore.Extension(format)));
            var book = ExcelSdk.GetDocument(reopened);
            Assert.Equal(note with { Text = "Published Draft" }, book.Sheets[0].Notes[Address("A20")]);
            Assert.Equal(2, (await ExcelSdk.FindMatchesAsync(reopened, new("Published", ExcelSearchTarget.Notes))).Matches.Length);
            Assert.Equal(8, new WorkbookCalculation(book).Value(book.Sheets[0].Id, Address("B1")).Number);
        }
        Assert.True(session.Undo());
        Assert.Equal(note, ExcelSdk.GetDocument(session).Sheets[0].Notes[Address("A20")]);
    }

    private static WorksSession Open(params Worksheet[] sheets) => ExcelSdk.FromDocument(new(Guid.NewGuid(), [.. sheets]));
    private static CellAddress Address(string value) => CellAddress.TryParse(value, out var address)
        ? address : throw new ArgumentException("Invalid test cell address.", nameof(value));
    private static ImmutableDictionary<CellAddress, Cell> Cells(params (string Address, Cell Cell)[] values) =>
        values.ToImmutableDictionary(item => Address(item.Address), item => item.Cell);
    private static EditResult Edit(WorksSession session, params DocumentEdit[] edits) => session.ApplyCommands(new(session.DocumentId,
        session.GetSnapshot().Revision, Guid.NewGuid(), "test", [.. edits]));
}
