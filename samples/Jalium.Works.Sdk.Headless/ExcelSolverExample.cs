using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

internal static class ExcelSolverExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var sheet = Worksheet.Create("Production") with
        {
            Cells = new Dictionary<CellAddress, Cell>
            {
                [new(0, 0)] = new("0"), [new(0, 1)] = new("0"),
                [new(1, 0)] = new("5"), [new(1, 1)] = new("4"),
                [new(0, 2)] = new("=SUMPRODUCT(A1:B1,A2:B2)"),
                [new(1, 2)] = new("=6*A1+4*B1"), [new(2, 2)] = new("=A1+2*B1"),
                [new(1, 3)] = new("24"), [new(2, 3)] = new("6")
            }.ToImmutableDictionary()
        };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        WorksheetFormulaCell At(int row, int column) => new(sheet.Id, new(row, column));
        var plan = new WorkbookSolverRequest(At(0, 2), WorkbookSolverObjective.Maximize,
            [new(At(0, 0), WorkbookSolverDomain.Integer), new(At(0, 1), WorkbookSolverDomain.Integer)],
            [new(At(1, 2), WorkbookSolverRelation.LessOrEqual, Right: At(1, 3)),
             new(At(2, 2), WorkbookSolverRelation.LessOrEqual, Right: At(2, 3))], Options: new(IncludeReport: true));
        var preview = await ExcelSdk.PreviewSolverAsync(session, plan, cancellationToken: token);
        if (!preview.CanApply || !preview.Result.ProvenOptimal || preview.Result.Objective != 20 ||
            preview.Result.BestBound != 20 || preview.Result.Nodes < 2 || session.GetSnapshot().Revision != 0)
            throw new InvalidDataException($"The integer plan was not certified. {preview.Result.Message}");
        ExcelSdk.ApplySolver(session, preview);
        using var copy = new MemoryStream();
        await session.SaveCopyAsync(copy, Format.Xlsx, cancellationToken: token);
        copy.Position = 0;
        await using var restored = await ExcelSdk.OpenAsync(copy, new WorksOpenOptions("Production.xlsx"), token);
        var book = ExcelSdk.GetDocument(restored);
        var calc = new WorkbookCalculation(book);
        if (book.Sheets.Length != 2 || calc.Value(book.Sheets[0].Id, new(0, 2)) != FormulaValue.Numeric(20) ||
            calc.Value(book.Sheets[1].Id, new(5, 3)) != FormulaValue.Numeric(20) ||
            !session.Undo() || session.Undo() || ExcelSdk.GetDocument(session).Sheets.Length != 1 ||
            ExcelSdk.GetDocument(session).Sheets[0].Cells[new(0, 0)].Input != "0")
            throw new InvalidDataException("Solver assignments, formula or grouped undo did not survive verification.");
        Console.WriteLine("Verified Excel integer Solver, objective bound, XLSX report and one-step undo.");
    }
}
