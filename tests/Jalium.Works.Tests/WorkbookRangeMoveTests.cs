using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorkbookRangeMoveTests
{
    [Fact]
    public async Task BothWorkbooksFollowReferencesAndRetainXlsxLinks()
    {
        var source = Sheet("Items", ("A1", N(11)), ("B1", N(22)), ("C1", N(7)), ("B2", F("=A1+$B$1+C1+'Later Phase'!D5+PickCell+PickOutside")),
            ("F1", F("=SUM(A1:B1)")), ("F2", F("=SUM(B1:C1)")), ("F3", F("=$A$1+ABS(A2)")), ("F4", F("=SUM(A:A)+SUM(A1:C3)")));
        var other = Sheet("Later Phase", ("D5", N(5)), ("H1", F("=Items!A1")));
        var named = new WorkbookDefinedName(Guid.NewGuid(), "PickCell", null, "=Items!$A$1");
        var outside = new WorkbookDefinedName(Guid.NewGuid(), "PickOutside", null, "=Items!$C$1");
        string sourcePath = TestPath("Source.xlsx"), destinationPath = TestPath("Target.xlsx");
        var target = Sheet("Items", ("H1", F("='[1]Items'!A1")), ("H2", F("=SUM([1]Items!B1:C1)")));
        await using var left = new WorksSession(new DocumentSession(new WorkbookDocument(Guid.NewGuid(), [source, other])
        {
            DefinedNames = [named, outside]
        }, sourcePath));
        await using var right = new WorksSession(new DocumentSession(new WorkbookDocument(Guid.NewGuid(), [target])
        {
            DefinedNames = [new(Guid.NewGuid(), "PickCell", null, "=900")],
            ExternalLinks = [new(Guid.NewGuid(), new Uri(sourcePath).AbsoluteUri, [])]
        }, destinationPath));

        var command = Move(source, "A1", "B2", target, "D5");
        var result = ExcelSdk.MoveCells(left, right, command, 0, 0);
        Assert.True(result.Changed);
        Assert.Equal(result, ExcelSdk.MoveCells(left, right, command, 0, 0));
        var from = Book(left);
        var to = Book(right);
        Assert.Equal("=SUM('[1]Items'!D5:E5)", Input(from, source, "F1"));
        Assert.Equal("=SUM(C1:C1)", Input(from, source, "F2"));
        Assert.Equal("='[1]Items'!$D$5+ABS('[1]Items'!D6)", Input(from, source, "F3"));
        Assert.Equal("=SUM(A:A)+SUM(A1:C3)", Input(from, source, "F4"));
        Assert.Equal("='[1]Items'!D5", Input(from, other, "H1"));
        Assert.Equal("=Items!D5", Input(to, target, "H1"));
        Assert.Equal("=SUM([1]Items!C1:C1)", Input(to, target, "H2"));
        Assert.Equal("=D5+$E$5+'[1]Items'!C1+'[1]Later Phase'!D5+PickCell_cut2+PickOutside", Input(to, target, "E6"));
        Assert.Equal("='[1]Items'!$D$5", from.DefinedNames.Single(item => item.Id == named.Id).Formula);
        Assert.Equal("=Items!$D$5", to.DefinedNames.Single(item => item.Name == "PickCell_cut2").Formula);
        Assert.Equal("=900", to.DefinedNames.Single(item => item.Name == named.Name).Formula);
        Assert.Equal("='[1]Items'!$C$1", to.DefinedNames.Single(item => item.Name == outside.Name).Formula);
        Assert.Null(Input(from, source, "A1"));
        Assert.Null(Input(from, source, "B2"));
        CheckValues(from, source, ("F1", 33), ("F2", 7));
        CheckValues(to, target, ("E6", 63), ("H1", 11), ("H2", 7));
        Assert.Equal(new Uri(destinationPath).AbsoluteUri, Assert.Single(from.ExternalLinks).Target);
        Assert.Equal(new Uri(sourcePath).AbsoluteUri, Assert.Single(to.ExternalLinks).Target);

        foreach (var format in new[] { WorksFormat.Xlsx, WorksFormat.Works })
        {
            using var bytes = new MemoryStream();
            await right.SaveCopyAsync(bytes, format);
            bytes.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("moved" + DocumentStore.Extension(format)));
            CheckValues(Book(reopened), target, ("E6", 63), ("H1", 11), ("H2", 7));
            Assert.Equal(Input(to, target, "E6"), Input(Book(reopened), target, "E6"));
        }
    }

    [Fact]
    public async Task OverwriteUndoRedoAndRevisionConflictsApplyToBothOrNeither()
    {
        var from = Sheet("Sheet1", ("A1", N(16)), ("B1", F("=A1*2")));
        // Two copies of the same workbook can carry identical document and sheet identifiers.
        var to = Sheet("Sheet1", ("E3", N(88))) with { Id = from.Id };
        var id = Guid.NewGuid();
        var initialSource = new WorkbookDocument(id, [from]);
        var initialDestination = new WorkbookDocument(id, [to]);
        await using var source = ExcelSdk.FromDocument(initialSource);
        await using var destination = ExcelSdk.FromDocument(initialDestination);
        var command = Move(from, "A1", "B1", to, "E3");
        Assert.True(ExcelSdk.PreviewMoveCells(source, destination, command, 0, 0).RequiresConfirmation);
        Assert.Equal("RANGE_MOVE_OVERWRITE", Assert.Throws<WorksSdkException>(() => ExcelSdk.MoveCells(source, destination, command, 0, 0)).Diagnostic.Code);
        Assert.Same(initialSource, Book(source));
        Assert.Same(initialDestination, Book(destination));

        command = command with { AllowOverwrite = true };
        var moved = ExcelSdk.MoveCells(source, destination, command, 0, 0);
        Assert.Equal(1L, moved.SourceRevision);
        Assert.Equal(1L, moved.DestinationRevision);
        Assert.Equal("=E3*2", Input(Book(destination), to, "F3"));
        Assert.Empty(Book(source).ExternalLinks);
        Assert.Empty(Book(destination).ExternalLinks);

        Set(destination, to, "B4", N(19));
        Assert.False(source.Undo());
        Assert.Null(Input(Book(source), from, "A1"));
        Assert.Equal("16", Input(Book(destination), to, "E3"));
        Assert.True(destination.Undo());
        Assert.True(source.Undo());
        Assert.Same(initialSource, Book(source));
        Assert.Same(initialDestination, Book(destination));
        Assert.Equal(moved, ExcelSdk.MoveCells(source, destination, command, 0, 0));
        Assert.Same(initialSource, Book(source));
        Assert.True(destination.Redo());
        Assert.Null(Input(Book(source), from, "A1"));
        Assert.Equal("=E3*2", Input(Book(destination), to, "F3"));
        await destination.DisposeAsync();
        Assert.False(source.Undo());
    }

    [Fact]
    public void ReferencesRequiringUnsavedWorkbooksAndStaleMovesAreRejectedBeforeEitherCommit()
    {
        var from = Sheet("Source", ("A1", N(7)), ("B1", F("=A1")));
        var to = Sheet("Target");
        var beforeSource = new WorkbookDocument(Guid.NewGuid(), [from]);
        var beforeTarget = new WorkbookDocument(Guid.NewGuid(), [to]);
        var source = DocumentSession.FromDocument(beforeSource);
        var destination = DocumentSession.FromDocument(beforeTarget);
        var move = Move(from, "A1", "A1", to, "C3");

        Assert.Throws<InvalidOperationException>(() => move.Apply(source, destination, 0, 0));
        Assert.Same(beforeSource, source.Snapshot.Document);
        Assert.Same(beforeTarget, destination.Snapshot.Document);
        Assert.False(source.CanUndo);
        Assert.False(destination.CanUndo);
        source.Execute(new SetCells(from.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A("A1"), N(21))));
        Assert.Throws<EditConflictException>(() => move.Apply(source, destination, 0, 0));
        Assert.Same(beforeTarget, destination.Snapshot.Document);
        Assert.Equal("21", Input((WorkbookDocument)source.Snapshot.Document, from, "A1"));
    }

    [Fact]
    public void DirectStylesMergesNotesAndValidationMoveToTheDestination()
    {
        var note = new WorksheetNote(Guid.NewGuid(), "Editor", "Travel together");
        var merge = new WorksheetMerge(Guid.NewGuid(), R("A1", "B1"));
        var validation = new WorksheetValidation(Guid.NewGuid(), R("A2", "B2"), WorksheetValidationKind.List) { Choices = ["Open", "Closed"] };
        var cell = N(45) with { Style = new CellStyle(Bold: true, Fill: "#DCBFEA", NumberFormat: CellNumberFormat.Decimal) };
        var from = Sheet("Source", ("A1", cell), ("A2", new Cell("Open"))) with
        {
            Notes = ImmutableDictionary<CellAddress, WorksheetNote>.Empty.Add(A("A1"), note),
            Merges = [merge],
            Validations = [validation]
        };
        var to = Sheet("Target");
        var source = DocumentSession.FromDocument(new WorkbookDocument(Guid.NewGuid(), [from]));
        var destination = DocumentSession.FromDocument(new WorkbookDocument(Guid.NewGuid(), [to]));
        Assert.Throws<WorksheetMergeException>(() => Move(from, "A1", "A2", to, "D5").Apply(source, destination, 0, 0));
        Move(from, "A1", "B2", to, "D5").Apply(source, destination, 0, 0);
        var sourceSheet = Assert.Single(((WorkbookDocument)source.Snapshot.Document).Sheets);
        Assert.Empty(sourceSheet.Merges);
        Assert.Empty(sourceSheet.Notes);
        Assert.Empty(sourceSheet.Validations);
        var targetSheet = Assert.Single(((WorkbookDocument)destination.Snapshot.Document).Sheets);
        Assert.Equal(cell, targetSheet.Cells[A("D5")]);
        Assert.Equal(note, targetSheet.Notes[A("D5")]);
        Assert.Equal(R("D5", "E5"), Assert.Single(targetSheet.Merges).Range);
        var rule = Assert.Single(targetSheet.Validations);
        Assert.Equal(R("D6", "E6"), rule.Range);
        Assert.Equal(validation.Choices, rule.Choices);
    }

    [Fact]
    public async Task ExistingXlsxFilesSaveTheTwoNewLinkPartsInPlace()
    {
        var directory = Directory.CreateTempSubdirectory("Jalium.Works.CrossCut-");
        try
        {
            var from = Sheet("Items", ("A1", N(3)), ("B1", N(5)), ("A2", F("=A1+B1")), ("D1", F("=A1")));
            var to = Sheet("Other");
            string sourcePath = Path.Combine(directory.FullName, "Original Source.xlsx");
            string targetPath = Path.Combine(directory.FullName, "Original Target.xlsx");
            await DocumentStore.SaveAsync(DocumentSession.FromDocument(new WorkbookDocument(Guid.NewGuid(), [from])), sourcePath);
            await DocumentStore.SaveAsync(DocumentSession.FromDocument(new WorkbookDocument(Guid.NewGuid(), [to])), targetPath);
            var source = await DocumentStore.OpenAsync(sourcePath);
            var destination = await DocumentStore.OpenAsync(targetPath);
            from = Assert.Single(((WorkbookDocument)source.Snapshot.Document).Sheets);
            to = Assert.Single(((WorkbookDocument)destination.Snapshot.Document).Sheets);
            Move(from, "A1", "A2", to, "G7").Apply(source, destination, source.Snapshot.Revision, destination.Snapshot.Revision);
            await DocumentStore.SaveAsync(source, sourcePath);
            await DocumentStore.SaveAsync(destination, targetPath);
            var updatedSource = (WorkbookDocument)(await DocumentStore.OpenAsync(sourcePath)).Snapshot.Document;
            var updatedDestination = (WorkbookDocument)(await DocumentStore.OpenAsync(targetPath)).Snapshot.Document;
            CheckValues(updatedSource, from, ("D1", 3));
            CheckValues(updatedDestination, to, ("G7", 3), ("G8", 8));
            Assert.Single(updatedSource.ExternalLinks);
            Assert.Single(updatedDestination.ExternalLinks);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void PeerCacheEvaluatesTheNewExclusionBeforeSavingEitherWorkbook()
    {
        var from = Sheet("Source", ("B1", N(4)), ("C1", N(8)), ("D1", F("=SUM(B1:C1)")), ("B2", F("=D1+1")));
        var to = Sheet("Target");
        var before = new WorkbookDocument(Guid.NewGuid(), [from]);
        var source = new DocumentSession(before, TestPath("Source.xlsx"));
        var destination = new DocumentSession(new WorkbookDocument(Guid.NewGuid(), [to]), TestPath("Target.xlsx"));
        Move(from, "B1", "B2", to, "E5").Apply(source, destination, 0, 0);
        CheckValues((WorkbookDocument)destination.Snapshot.Document, to, ("E6", 9));
        CheckValues((WorkbookDocument)source.Snapshot.Document, from, ("D1", 8));
    }

    private static void Set(WorksSession session, Worksheet sheet, string address, Cell value)
    {
        var snapshot = session.GetSnapshot();
        session.ApplyCommands(new(snapshot.Document.Id, snapshot.Revision, Guid.NewGuid(), "test",
            [new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A(address), value))]));
    }

    private static void CheckValues(WorkbookDocument book, Worksheet sheet, params (string Address, double Value)[] expected)
    {
        var calculation = new WorkbookCalculation(book);
        var loaded = book.Sheets.Single(item => item.Name == sheet.Name);
        foreach (var (address, value) in expected)
            Assert.Equal(FormulaValue.Numeric(value), calculation.Value(loaded.Id, A(address)));
    }

    private static string TestPath(string file) => Path.Combine(Path.GetTempPath(), "Jalium.Works.WorkbookMoveTests", file);
    private static WorkbookDocument Book(WorksSession session) => (WorkbookDocument)session.GetSnapshot().Document;
    private static Worksheet Sheet(string name, params (string Address, Cell Value)[] cells) =>
        Worksheet.Create(name) with { Cells = cells.ToImmutableDictionary(item => A(item.Address), item => item.Value) };
    private static MoveWorkbookRange Move(Worksheet source, string first, string last, Worksheet destination, string anchor) =>
        new(source.Id, R(first, last), destination.Id, A(anchor), Guid.NewGuid());
    private static string? Input(WorkbookDocument book, Worksheet sheet, string address) =>
        book.Sheets.Single(item => item.Name == sheet.Name).Cells.GetValueOrDefault(A(address))?.Input;
    private static CellAddress A(string cell) => CellAddress.TryParse(cell, out var value) ? value : throw new ArgumentException(cell);
    private static CellRange R(string first, string last) => new(A(first), A(last));
    private static Cell N(int value) => new(value.ToString(System.Globalization.CultureInfo.InvariantCulture), CellValueKind.Number);
    private static Cell F(string formula) => new(formula);
}
