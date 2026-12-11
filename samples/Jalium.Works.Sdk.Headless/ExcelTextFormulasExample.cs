using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

internal static class ExcelTextFormulasExample
{
    private static readonly CellAddress Source = new(0, 0);
    private static readonly CellAddress Split = new(0, 4);

    internal static async Task VerifyAsync(CancellationToken token)
    {
        await using var session = ExcelSdk.Create();
        var sheet = ExcelSdk.GetDocument(session).Sheets[0].Id;
        Apply(session, sheet, new Dictionary<CellAddress, Cell?>
        {
            [Source] = new("北,西;南,东", CellValueKind.Text),
            [new(0, 1)] = new("=TEXTBEFORE(A1,\";\")"),
            [new(0, 2)] = new("=TEXTAFTER(A1,\";\")"),
            [Split] = new("=TEXTSPLIT(A1,\",\",\";\")"),
            [new(0, 7)] = new("=TEXTJOIN(\"/\",TRUE,E1#)")
        });
        await VerifyValuesAsync(session, ["北", "西", "南", "东"], token);

        Apply(session, sheet, new Dictionary<CellAddress, Cell?> { [Source] = new("甲,乙;丙,丁", CellValueKind.Text) });
        string[] updated = ["甲", "乙", "丙", "丁"];
        await VerifyValuesAsync(session, updated, token);

        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, DocumentFormat.Xlsx, cancellationToken: token);
        output.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(output, new WorksOpenOptions("text-formulas.xlsx"), token);
        await VerifyValuesAsync(reopened, updated, token);
        Console.WriteLine("WORKS_EXCEL_TEXT_FORMULAS_OK");
    }

    private static void Apply(WorksSession session, Guid sheet, Dictionary<CellAddress, Cell?> values) =>
        session.ApplyCommands(new ApplyRequest(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(),
            "text-formulas-sample", [new SetCells(sheet, values.ToImmutableDictionary())]));

    private static async Task VerifyValuesAsync(WorksSession session, string[] text, CancellationToken token)
    {
        var sheet = ExcelSdk.GetDocument(session).Sheets[0].Id;
        var range = new CellRange(Split, new(1, 5));
        if (ExcelSdk.GetSpill(session, sheet, Split) is not { IsBlocked: false, Rows: 2, Columns: 2 } spill || spill.Range != range)
            throw new InvalidDataException("TEXTSPLIT did not produce its two-dimensional spill.");

        var calculation = await session.CalculateAsync(sheet, new(new(0, 1), new(1, 7)), cancellationToken: token);
        var values = calculation.Cells.ToDictionary(cell => cell.Address, cell => cell.Value);
        CellAddress[] addresses = [new(0, 1), new(0, 2), Split, new(0, 5), new(1, 4), new(1, 5), new(0, 7)];
        string[] expected = [$"{text[0]},{text[1]}", $"{text[2]},{text[3]}", .. text, string.Join("/", text)];
        if (!addresses.Select(address => values.GetValueOrDefault(address)).SequenceEqual(expected.Select(FormulaValue.String)))
            throw new InvalidDataException("Text extraction, splitting or joining did not calculate the expected text.");
    }
}
