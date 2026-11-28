using System.Collections.Immutable;

namespace Jalium.Works.Engine;

/// <summary>Sets a native formula in an empty or formula-only table cell. Null removes the field and retains its result.</summary>
public sealed record SetTextTableFormula(Guid TableId, CellAddress Address, string? Formula, string? NumberPicture = null) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [TableId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("当前文档不支持表格公式。");
        var table = text.Tables.FirstOrDefault(table => table.Id == TableId) ?? throw new ArgumentException("找不到指定表格。", nameof(TableId));
        var slot = new TextTableGrid(table).Resolve(Address);
        if (!TryTarget(text, slot.Cell, out var paragraph, out var existing))
            throw new ArgumentException("请选择空单元格或仅含一个可编辑公式的单元格。", nameof(Address));

        ImmutableArray<TextField> fields;
        if (Formula is null)
        {
            if (existing is null) return text;
            fields = [];
        }
        else
        {
            var definition = TextTableFormulaCode.Create(Formula, NumberPicture, TextTableFormulaCalculation.Culture(text, paragraph!));
            if (existing?.Definition.Code == definition.Code) return text;
            fields = existing is null ? [new(Guid.NewGuid(), 0, 0, definition)] :
                [existing with { Definition = definition with { HasResult = existing.Definition.HasResult } }];
        }

        var row = table.Rows[slot.Row];
        var updated = row with
        {
            Cells = row.Cells.SetItem(slot.Index, slot.Cell with { Paragraphs = [paragraph! with { Fields = fields }] })
        };
        return new ReplaceParagraphs(text.Paragraphs, text.Tables.Replace(table, table with { Rows = table.Rows.SetItem(slot.Row, updated) }),
            UseSuppliedFields: true, UseSuppliedNavigation: true).Apply(text);
    }

    internal static bool TryTarget(TextDocument document, TextTableCell cell, out TextParagraph? paragraph, out TextField? field)
    {
        field = null;
        paragraph = cell.Paragraphs.Length == 1 ? cell.Paragraphs[0] : null;
        if (paragraph is null || document.Tables.Any(table => table.ParentCellId == cell.Id) ||
            paragraph.Runs.Any(run => run.Picture is not null || run.Equation is not null || run.ContentControl is not null)) return false;
        if (paragraph.Fields.IsEmpty) return paragraph.Text.Length == 0;
        if (paragraph.Fields.Length != 1 || paragraph.Fields[0] is not { Start: 0 } current || current.Length != paragraph.Text.Length ||
            current.Definition.Locked || !current.Definition.Arguments.IsEmpty || !current.ResultFields.IsEmpty ||
            document.Revisions.Any(revision => revision.ParagraphId == cell.Paragraphs[0].Id && revision.Start < current.Length &&
                revision.Start + revision.Length > 0) ||
            !TextTableFormulaCode.IsFormula(current.Definition)) return false;
        field = current;
        return true;
    }
}

/// <summary>Updates the cached results of supported, unlocked native formulas throughout a text document.</summary>
public sealed record RefreshTextTableFormulas : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [];
    internal override OfficeDocument Apply(OfficeDocument document) => document is TextDocument text
        ? TextTableFormulaCalculation.Refresh(text) : throw new InvalidOperationException("当前文档不支持表格公式。");
}
