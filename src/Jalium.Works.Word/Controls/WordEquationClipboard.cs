using System.Text.Json;
using Jalium.UI;
using Jalium.UI.Input;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private const string EquationClipboardFormat = "Jalium Works Equation Tree";

    private static void CopyEquation(TextEquation equation)
    {
        var data = new DataObject();
        data.SetData(DataFormats.UnicodeText, LinearMath.Format(equation.Expression));
        data.SetData(EquationClipboardFormat, JsonSerializer.SerializeToUtf8Bytes(equation, DocumentJson.Default.TextEquation));
        Clipboard.SetDataObject(data, copy: true);
    }

    private static TextEquation? ReadEquationClipboard()
    {
        var payload = Clipboard.GetData(EquationClipboardFormat);
        if (payload is not byte[] { Length: > 0 and <= 1_000_000 } bytes) return null;
        var equation = JsonSerializer.Deserialize(bytes, DocumentJson.Default.TextEquation);
        if (equation is not null) TextEquations.Validate(equation.Expression);
        return equation;
    }

    private bool HandleEquationClipboard(KeyEventArgs e)
    {
        if (e.Key is not (Key.C or Key.X or Key.V) || Keyboard.Modifiers != ModifierKeys.Control ||
            Session?.Snapshot.Document is not TextDocument document || ReadNavigationRange(document) is not { } selection) return false;
        try
        {
            if (e.Key == Key.V)
            {
                if (!CanEdit || ReadEquationClipboard() is not { } source) return false;
                if (selection.Length != 0)
                {
                    Report?.Invoke("请折叠选区后粘贴公式对象。");
                    return true;
                }
                var equation = source with { Id = Guid.NewGuid(), Display = false };
                if (Execute(new SetParagraphEquation(selection.ParagraphId, equation, selection.Start))) NavigateTo(selection.ParagraphId, selection.Start, 1);
            }
            else
            {
                if (selection.Length != 1) return false;
                var paragraph = document.Paragraphs.First(item => item.Id == selection.ParagraphId);
                if (TextNavigation.Segments(paragraph).FirstOrDefault(item => item.Offset == selection.Start && item.Run.Equation is not null).Run?.Equation is not { } equation)
                    return false;
                CopyEquation(equation);
                if (e.Key == Key.X && CanEdit) Execute(new DeleteParagraphEquation(selection.ParagraphId, equation.Id));
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Report?.Invoke(error.Message);
        }
        return true;
    }
}
