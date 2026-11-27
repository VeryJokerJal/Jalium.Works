using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;

internal static class WorksheetGoalSeekExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var input = new CellAddress(0, 0);
        var target = new CellAddress(0, 1);
        var step = new CellAddress(0, 2);
        var sheet = Worksheet.Create("Goal Seek") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(input, new("2"))
                .Add(target, new("=A1*A1")).Add(step, new("=IF(A1<0,-1,1)"))
        };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var request = new WorkbookGoalSeekRequest(new(sheet.Id, target), 49, new(sheet.Id, input));
        var canceled = await ExcelSdk.PreviewGoalSeekAsync(session, request, cancellationToken: token);
        if (!canceled.CanApply || !canceled.Cancel() || session.GetSnapshot().Revision != 0 || CurrentInput() != 2)
            throw new InvalidDataException("Canceling Goal Seek changed the workbook or lost a valid preview.");
        var invalid = await ExcelSdk.PreviewGoalSeekAsync(session, request with
        {
            Target = new(sheet.Id, step), ExpectedResult = 0
        }, cancellationToken: token);
        if (invalid.CanApply || session.GetSnapshot().Revision != 0)
            throw new InvalidDataException("A discontinuous formula incorrectly offered an input.");

        var verified = await ExcelSdk.PreviewGoalSeekAsync(session, request, cancellationToken: token);
        var applied = ExcelSdk.ApplyGoalSeek(session, verified);
        var result = new WorkbookCalculation(ExcelSdk.GetDocument(session)).Value(sheet.Id, target);
        if (!applied.Changed || applied.Revision != 1 || Math.Abs(result.Number - 49) > 1e-9 ||
            !session.Undo() || CurrentInput() != 2)
            throw new InvalidDataException("Goal Seek did not commit and undo as one workbook edit.");
        Console.WriteLine("Verified isolated Excel Goal Seek previews, failed discontinuous search, and atomic apply and undo.");

        double CurrentInput() => new WorkbookCalculation(ExcelSdk.GetDocument(session)).Value(sheet.Id, input).Number;
    }
}
