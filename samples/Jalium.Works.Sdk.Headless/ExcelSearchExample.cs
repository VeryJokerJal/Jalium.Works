using Jalium.Works.Engine;
using Jalium.Works.Excel;

internal static class ExcelSearchExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        await using var book = ExcelSdk.Create();
        var sheet = ExcelSdk.GetDocument(book).Sheets[0].Id;
        var address = new CellAddress(0, 0);
        ExcelSdk.SetLocalizedFormula(book, sheet, address, "=SUM(3,1.25)", WorksheetFormulaLocale.EnUs);
        var query = new ExcelSearchOptions("s[uU]m", ExcelSearchTarget.Formulas, sheet)
        {
            UseRegularExpression = true, MatchWholeWord = true
        };
        var hits = await ExcelSdk.FindMatchesAsync(book, query, cancellationToken: token);
        var preview = await ExcelSdk.PreviewReplaceAsync(book, query, "MAX", revision: hits.Revision, cancellationToken: token);
        if (hits.Matches.Single().Address != address || preview.ChangeCount != 1 || !ExcelSdk.ApplyReplace(book, preview).Changed ||
            (await book.CalculateAsync(sheet, new(address, address), cancellationToken: token)).Cells.Single().Value.Number != 3 ||
            !book.Undo() ||
            (await book.CalculateAsync(sheet, new(address, address), cancellationToken: token)).Cells.Single().Value.Number != 4.25)
            throw new InvalidDataException("Regular expression search did not preserve formula calculation and undo.");
        Console.WriteLine("WORKS_EXCEL_REGEX_SEARCH_SDK_OK");
    }
}
