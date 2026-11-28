using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public sealed record WordTableFormulaInfo(Guid TableId, Guid CellId, CellAddress Address, Guid ParagraphId, TextField Field,
    string CachedResult, string? Formula, string? NumberPicture);

public static partial class WordSdk
{
    /// <summary>Returns native formula definitions and their current display text, including locked and imported fields.</summary>
    public static ImmutableArray<WordTableFormulaInfo> GetTableFormulas(WorksSession session, Guid tableId, long? revision = null)
    {
        var document = GetDocument(session, revision);
        var result = ImmutableArray.CreateBuilder<WordTableFormulaInfo>();
        foreach (var slot in new TextTableGrid(FindTable(document, tableId)).Owners())
            foreach (var paragraph in slot.Cell.Paragraphs)
            {
                var culture = TextTableFormulaCalculation.Culture(document, paragraph);
                foreach (var field in TextFields.Visible(paragraph.Fields))
                {
                    if (!TextTableFormulaCode.IsFormula(field.Definition)) continue;
                    var code = TextTableFormulaCode.Parse(field.Definition, culture);
                    result.Add(new(tableId, slot.Cell.Id, slot.Range.Start, paragraph.Id, field,
                        paragraph.Text.Substring(field.Start, field.Length), code?.Formula, code?.NumberPicture));
                }
            }
        return result.ToImmutable();
    }

    /// <summary>Writes a native formula into an empty or formula-only cell and recalculates dependent fields.</summary>
    public static EditResult SetTableFormula(WorksSession session, Guid tableId, CellAddress address, string formula,
        string? numberPicture = null, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(formula);
        return EditTableFormula(session, new SetTextTableFormula(tableId, address, formula, numberPicture), revision);
    }

    /// <summary>Removes the formula field while keeping the cached result as editable text.</summary>
    public static EditResult RemoveTableFormula(WorksSession session, Guid tableId, CellAddress address, long? revision = null) =>
        EditTableFormula(session, new SetTextTableFormula(tableId, address, null), revision);

    /// <summary>Refreshes supported table formulas in one undoable edit.</summary>
    public static EditResult UpdateTableFormulas(WorksSession session, long? revision = null) =>
        EditTableFormula(session, new RefreshTextTableFormulas(), revision);

    private static EditResult EditTableFormula(WorksSession session, DocumentEdit edit, long? revision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        return session.ApplyCommands(new(snapshot.Document.Id, snapshot.Revision, Guid.NewGuid(), "word.table.formula", [edit]));
    }
}
