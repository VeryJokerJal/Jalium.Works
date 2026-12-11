using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using static Jalium.Works.Tests.OfficeRoundTripTests;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorkbookCalculationModeTests
{
    [Fact]
    public async Task ManualResultsStayVisibleAndOnlyRequestedSheetIsRefreshed()
    {
        var inputs = Sheet("Inputs", ("A1", "3"), ("B1", "=A1*2"));
        var totals = Sheet("Totals", ("A1", "=Inputs!B1+1"));
        await using var work = ExcelSdk.FromDocument(new(Guid.NewGuid(), [inputs, totals]));
        await ExcelSdk.SetCalculationModeAsync(work, WorkbookCalculationMode.Manual);
        AssertResult(work, inputs.Id, "B1", 6, false);
        AssertResult(work, totals.Id, "A1", 7, false);
        Write(work, inputs.Id, ("A1", new("11")), ("C1", new("=A1")));
        AssertResult(work, inputs.Id, "B1", 6, true);
        AssertResult(work, totals.Id, "A1", 7, true);
        var pending = Read(work, inputs.Id, "C1");
        Assert.Equal(FormulaValueKind.Blank, pending.Value.Kind);
        Assert.True(pending.NeedsRecalculation);

        await ExcelSdk.RecalculateAsync(work, totals.Id);
        AssertResult(work, inputs.Id, "B1", 6, true);
        AssertResult(work, totals.Id, "A1", 23, false);

        using var bytes = new MemoryStream();
        await work.SaveCopyAsync(bytes, Format.Works);
        bytes.Position = 0;
        await using var restored = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("Manual.jwork"));
        Assert.Equal(WorkbookCalculationMode.Manual, ExcelSdk.GetDocument(restored).CalculationMode);
        AssertResult(restored, inputs.Id, "B1", 6, true);
        AssertResult(restored, totals.Id, "A1", 23, false);
        Assert.Equal(WorkbookFormulaResultOrigin.Calculated, Read(restored, totals.Id, "A1").ResultOrigin);

        await ExcelSdk.SetCalculationModeAsync(restored, WorkbookCalculationMode.Automatic);
        AssertResult(restored, inputs.Id, "B1", 22, false);
    }

    [Theory]
    [InlineData(Format.Works)]
    [InlineData(Format.Xlsx)]
    public async Task ManualSpillKeepsShapeAndValuesThroughRoundTrip(Format format)
    {
        var sheet = Sheet("Output", ("A1", "2"), ("B1", "=SEQUENCE(A1,2)"));
        await using var work = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        await ExcelSdk.SetCalculationModeAsync(work, WorkbookCalculationMode.Manual);
        Write(work, sheet.Id, ("A1", new("3")));
        AssertResult(work, sheet.Id, "C2", 4, true);
        Assert.Equal(FormulaValueKind.Blank, Read(work, sheet.Id, "C3").Value.Kind);

        using var bytes = new MemoryStream();
        await work.SaveCopyAsync(bytes, format);
        bytes.Position = 0;
        await using var restored = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("Spill" + DocumentStore.Extension(format)));
        AssertResult(restored, sheet.Id, "C2", 4, true);
        Assert.Null(ExcelSdk.GetSpill(restored, sheet.Id, Address("C3")));
        await ExcelSdk.RecalculateAsync(restored, sheet.Id);
        AssertResult(restored, sheet.Id, "C3", 6, false);
        Assert.Equal(WorkbookFormulaResultOrigin.Calculated, Read(restored, sheet.Id, "C3").ResultOrigin);
    }

    [Fact]
    public async Task UnsupportedFormulaKeepsImportedEvidenceAfterRecalculation()
    {
        var sheet = Sheet("Legacy", ("A1", "5"));
        var stored = new Cell("=Unsupported(A1)", ImportedCache: "17") { ImportedCacheKind = CellValueKind.Number };
        sheet = sheet with { Cells = sheet.Cells.Add(Address("B1"), stored) };
        await using var work = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]) { CalculationMode = WorkbookCalculationMode.Manual });
        Assert.False(Read(work, sheet.Id, "B1").NeedsRecalculation);
        await ExcelSdk.RecalculateAsync(work);
        var reading = Read(work, sheet.Id, "B1");
        Assert.Equal(17, reading.DisplayValue.Number);
        Assert.True(reading.NeedsRecalculation);
        Assert.Equal(WorkbookFormulaResultOrigin.Imported, reading.ResultOrigin);
        Assert.Null(ExcelSdk.GetDocument(work).Sheets[0].Cells[Address("B1")].CalculatedCache);
    }

    [Fact]
    public async Task CancelledAndConflictingRecalculationsDoNotPublishPreparedResults()
    {
        var sheet = Sheet("Inputs", ("A1", "3"), ("B1", "=A1*2"));
        await using var work = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        await ExcelSdk.SetCalculationModeAsync(work, WorkbookCalculationMode.Manual);
        using var cancel = new CancellationTokenSource();
        var before = work.GetSnapshot();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ExcelSdk.RecalculateAsync(work, cancellationToken: cancel.Token, progress: new InlineProgress(_ => cancel.Cancel())));
        Assert.Same(before.Document, work.GetSnapshot().Document);

        await Assert.ThrowsAsync<EditConflictException>(() =>
            ExcelSdk.RecalculateAsync(work, progress: new InlineProgress(progress =>
            {
                if (progress.Completed == progress.Total) Write(work, sheet.Id, ("A1", new("9")));
            })));
        AssertResult(work, sheet.Id, "B1", 6, true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingFromCalculationProgressCancelsWithoutPublishing(bool changeMode)
    {
        var sheet = Sheet("Inputs", ("A1", "3"), ("B1", "=A1*2"));
        await using var work = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var engine = work.GetEditorSession();
        var before = engine.Snapshot;
        var timeout = TimeSpan.FromSeconds(10);
        Task? close = null;
        var progress = new InlineProgress(update =>
        {
            if (update.Completed != 0) return;
            Assert.Equal(1, update.Total);
            close = work.DisposeAsync().AsTask();
            Assert.Equal(WorksSessionState.Closing, work.State);
            Assert.False(close.IsCompleted);
            Assert.Equal("SESSION_CLOSED", Assert.Throws<WorksSdkException>(() => work.GetSnapshot()).Diagnostic.Code);
        });

        var operation = changeMode
            ? ExcelSdk.SetCalculationModeAsync(work, WorkbookCalculationMode.Manual, progress: progress)
            : ExcelSdk.RecalculateAsync(work, sheet.Id, progress: progress);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(timeout));
        Assert.NotNull(close);
        await close.WaitAsync(timeout);
        Assert.Equal(WorksSessionState.Closed, work.State);
        Assert.Same(before, engine.Snapshot);
    }

    [Fact]
    public async Task IndependentWorksheetsUseTheSameDeterministicClockAndRandomSeed()
    {
        var first = Sheet("First", ("A1", "=NOW()"), ("A2", "=RAND()"), ("A3", "=RAND()+RAND()"));
        var second = Sheet("Second", ("A1", "=NOW()"), ("A2", "=RAND()"));
        first = first with { Cells = first.Cells.AddRange(Enumerable.Range(0, 68).Select(row =>
            KeyValuePair.Create(new CellAddress(row, 1), new Cell("=A2+1")))) };
        second = second with { Cells = second.Cells.AddRange(Enumerable.Range(0, 68).Select(row =>
            KeyValuePair.Create(new CellAddress(row, 1), new Cell("=A2+RAND()")))) };
        var workbook = new WorkbookDocument(Guid.NewGuid(), [first, second]) { CalculationMode = WorkbookCalculationMode.Manual };
        await using var one = ExcelSdk.FromDocument(workbook);
        await using var two = ExcelSdk.FromDocument(workbook);
        var time = new FixedClock(new DateTimeOffset(2026, 12, 7, 12, 30, 0, TimeSpan.Zero));
        var progress = new List<WorkbookRecalculationProgress>();
        await ExcelSdk.RecalculateAsync(one, timeProvider: time, progress: new InlineProgress(progress.Add));
        await ExcelSdk.RecalculateAsync(two, timeProvider: time);
        foreach (var sheet in workbook.Sheets)
            foreach (var address in sheet.Cells.Keys)
                Assert.Equal(Read(one, sheet.Id, address.ToString()), Read(two, sheet.Id, address.ToString()));
        Assert.Equal(Read(one, first.Id, "A1").Value, Read(one, second.Id, "A1").Value);
        Assert.InRange(Read(one, first.Id, "A2").Value.Number, 0, 1);
        Assert.NotEqual(Read(one, first.Id, "A2").Value, Read(one, second.Id, "A2").Value);
        Assert.Equal(new WorkbookRecalculationProgress(141, 141), progress[^1]);
        Assert.True(progress.Select(item => item.Completed).SequenceEqual(progress.Select(item => item.Completed).Order()));
    }

    [Fact]
    public async Task AutomaticExceptDataTablesRoundTripsCalculationMode()
    {
        var sheet = Sheet("Inputs", ("A1", "3"), ("B1", "=A1*2"));
        await using var work = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        await ExcelSdk.SetCalculationModeAsync(work, WorkbookCalculationMode.AutomaticExceptDataTables);
        using var bytes = new MemoryStream();
        await work.SaveCopyAsync(bytes, Format.Xlsx);
        bytes.Position = 0;
        await using var restored = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("AutoNoTable.xlsx"));
        Assert.Equal(WorkbookCalculationMode.AutomaticExceptDataTables, ExcelSdk.GetDocument(restored).CalculationMode);
        Write(restored, sheet.Id, ("A1", new("9")));
        AssertResult(restored, sheet.Id, "B1", 18, false);
    }

    private static Worksheet Sheet(string name, params (string Address, string Input)[] cells) =>
        Worksheet.Create(name) with { Cells = cells.ToImmutableDictionary(item => Address(item.Address), item => new Cell(item.Input)) };

    private static FormulaInspection Read(WorksSession session, Guid sheet, string address) =>
        new WorkbookCalculation(ExcelSdk.GetDocument(session)).Inspect(sheet, Address(address));

    private static void AssertResult(WorksSession session, Guid sheet, string address, double value, bool pending)
    {
        var result = Read(session, sheet, address);
        Assert.Equal(FormulaValue.Numeric(value), result.DisplayValue);
        Assert.Equal(pending, result.NeedsRecalculation);
    }

    private static void Write(WorksSession session, Guid sheet, params (string Address, Cell Cell)[] cells) =>
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "test",
            [new SetCells(sheet, cells.ToImmutableDictionary(item => Address(item.Address), item => (Cell?)item.Cell))]));

    private sealed class InlineProgress(Action<WorkbookRecalculationProgress> handle) : IProgress<WorkbookRecalculationProgress>
    {
        public void Report(WorkbookRecalculationProgress value) => handle(value);
    }

    private sealed class FixedClock(DateTimeOffset value) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => value;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}
