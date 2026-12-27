using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

internal static class ExcelPersonalViewExample
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var sheet = Worksheet.Create("发货") with { Cells = ImmutableDictionary<CellAddress, Cell>.Empty
            .Add(new(0, 0), new("仓库")).Add(new(1, 0), new("上海")).Add(new(2, 0), new("广州")) };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var prior = session.GetSnapshot();
        var view = ExcelSdk.CreatePersonalView(session, sheet.Id, "上海发货");
        var condition = new WorksheetFilter(new(new(0, 0), new(2, 1)), [new(0, new WorksheetValueFilter(["上海"]))]);
        view = ExcelSdk.SetPersonalFilter(session, view, condition);
        var rows = ExcelSdk.GetPersonalRows(session, view, cancellationToken: token);
        if (rows.IsVisible(2) || !rows.IsVisible(1) || !ReferenceEquals(prior, session.GetSnapshot()))
            throw new InvalidDataException("Personal filtering must be isolated from the workbook.");

        void Write(string actor, int row, string value) => session.ApplyCommands(new(session.DocumentId,
            session.GetSnapshot().Revision, Guid.NewGuid(), actor, [new SetCells(sheet.Id,
                ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(row, 1), new(value)))]));
        Write("operator-a", 1, "142");
        Write("operator-b", 2, "270");
        if (!ExcelSdk.UndoCellEdit(session, "operator-a", session.GetSnapshot().Revision, token))
            throw new InvalidDataException("Missing local cell transaction.");
        var remaining = ExcelSdk.GetDocument(session).Sheets[0].Cells;
        if (remaining.ContainsKey(new(1, 1)) || remaining[new(2, 1)].Input != "270")
            throw new InvalidDataException("Another user's value was affected.");
        if (!ExcelSdk.RedoCellEdit(session, "operator-a", session.GetSnapshot().Revision, token) ||
            ExcelSdk.GetDocument(session).Sheets[0].Cells[new(1, 1)].Input != "142")
            throw new InvalidDataException("Redo failed.");
        Console.WriteLine("WORKS_EXCEL_PERSONAL_VIEWS_OK");
    }
}
