using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public enum WordTableStylePreset { Grove, Harbor, Clay }

public sealed record WordTableCellStyleInspection(string? Fill, TextStyleProperties? Text);

public static partial class WordSdk
{
    /// <summary>Gets the document's named table styles at the requested revision.</summary>
    public static TextTableStyleSheet? GetTableStyles(WorksSession session, long? revision = null) =>
        StyleDocument(session, revision).TableStyles;

    /// <summary>Creates or updates a named table style. Tables and derived styles follow the updated definition.</summary>
    public static EditResult SetTableStyle(WorksSession session, TextTableStyle style, long? revision = null) =>
        ApplyStyleEdit(session, new SetTextTableStyle(style), revision);

    /// <summary>Assigns a named style. A null identifier follows the document's default table style.</summary>
    public static EditResult ApplyTableStyle(WorksSession session, Guid tableId, string? styleId, long? revision = null) =>
        EditTable(session, tableId, revision, (_, table) => WordTableStyling.ChangeDesign(table, design => design with { StyleId = styleId }));

    /// <summary>Applies a built-in palette as a native named style in one undoable edit.</summary>
    public static EditResult ApplyTableStylePreset(WorksSession session, Guid tableId, WordTableStylePreset preset, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        if (snapshot.Document is not TextDocument document) throw new ArgumentException("表格样式需要正文会话。", nameof(session));
        var table = FindTable(document, tableId);
        return session.ApplyCommands(new(document.Id, snapshot.Revision, Guid.NewGuid(), "word.tableStyle",
            [WordTableStyling.ApplyPreset(document, table, preset, "Works SDK")]));
    }

    public static EditResult SetTableLook(WorksSession session, Guid tableId, TextTableLook? look, long? revision = null) =>
        EditTable(session, tableId, revision, (_, table) => WordTableStyling.ChangeDesign(table, design => design with { Look = look }));

    public static EditResult SetTableBandSizes(WorksSession session, Guid tableId, int? rows, int? columns, long? revision = null) =>
        EditTable(session, tableId, revision, (_, table) => WordTableStyling.ChangeDesign(table,
            design => design with { RowBandSize = rows, ColumnBandSize = columns }));

    public static EditResult SetTableShading(WorksSession session, Guid tableId, string? fill, long? revision = null) =>
        EditTable(session, tableId, revision, (_, table) => WordTableStyling.ChangeDesign(table, design => design with { Fill = fill }));

    /// <summary>Sets a direct cell fill in RGB hexadecimal. Null inherits, and "auto" clears the shading.</summary>
    public static EditResult SetTableCellShading(WorksSession session, Guid tableId, CellRange cells, string? fill, long? revision = null) =>
        EditTable(session, tableId, revision, (_, table) => WordTableStyling.SetShading(table, cells, fill));

    /// <summary>Resolves the fill and inherited style of a cell, including cells inside a merge.</summary>
    public static WordTableCellStyleInspection InspectTableCellStyle(WorksSession session, Guid tableId, CellAddress cell, long? revision = null)
    {
        var document = StyleDocument(session, revision);
        var table = FindTable(document, tableId);
        var appearance = new TextTableStyleResolver(document.TableStyles).ForTable(table).Resolve(new TextTableGrid(table).Resolve(cell));
        return new(appearance.Fill, appearance.Text);
    }
}

internal static class WordTableStyling
{
    internal const TextTableLook PresetLook = TextTableLook.FirstRow | TextTableLook.BandedRows;
    internal static ImmutableArray<TextTableStyle> Presets { get; } =
    [
        Palette("WorksTableGrove", "林青", "#285648", "#EEF5F0", "#DEEDE3", "#193D33", "#E4F0E8"),
        Palette("WorksTableHarbor", "海蓝", "#2D506D", "#EEF3F9", "#E1ECF5", "#203F59", "#E6EFF6"),
        Palette("WorksTableClay", "暖岩", "#754A3C", "#F8F1EC", "#F0E3DB", "#5A372D", "#F2E8E1")
    ];

    internal static TextTable ChangeDesign(TextTable table, Func<TextTableDesign, TextTableDesign> change)
    {
        var design = change(table.Design ?? new());
        TextTableDesign? next = design.IsEmpty ? null : design;
        return next == table.Design ? table : table with { Design = next };
    }

    internal static TextTable SetShading(TextTable table, CellRange cells, string? fill)
    {
        if (!TextTableStyleResolver.ValidFill(fill))
            throw new ArgumentException("底纹应使用 RGB 十六进制颜色。", nameof(fill));
        return WordTablePagination.UpdateCells(table, cells, cell => cell with { Fill = fill });
    }

    internal static DocumentEdit ApplyPreset(TextDocument document, TextTable table, WordTableStylePreset preset, string author)
    {
        if ((uint)preset >= (uint)Presets.Length) throw new ArgumentOutOfRangeException(nameof(preset));
        var definition = Presets[(int)preset];
        var existing = document.TableStyles?.Styles ?? [];
        string stem = definition.Id;
        var byId = existing.ToDictionary(style => style.Id, StringComparer.Ordinal);
        var paragraphIds = document.Styles?.ParagraphStyles.Select(style => style.Id).ToHashSet(StringComparer.Ordinal);
        TextTableStyle? replacement;
        for (int suffix = 1;; suffix++)
        {
            string id = suffix == 1 ? stem : stem + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
            definition = definition with { Id = id };
            replacement = byId.GetValueOrDefault(id);
            if (paragraphIds?.Contains(id) != true && (replacement is null || SameDefinition(replacement, definition))) break;
        }

        var styled = ChangeDesign(table, design => design with { StyleId = definition.Id, Look = design.Look ?? PresetLook });
        var edit = new ReplaceParagraphs(document.Paragraphs, WordTableStructure.ReplaceTable(document, table, styled),
            RevisionAuthor: author, RevisionTime: DateTimeOffset.UtcNow);
        return replacement is null ? new EditBatch([new SetTextTableStyle(definition), edit]) : edit;

    }

    internal static bool MatchesPreset(TextTableStyle style, int index)
    {
        var preset = Presets[index];
        return style.Id.StartsWith(preset.Id, StringComparison.Ordinal) && SameDefinition(style, preset with { Id = style.Id });
    }

    private static bool SameDefinition(TextTableStyle left, TextTableStyle right) =>
        (left with { Overrides = [] }) == (right with { Overrides = [] }) && left.Overrides.SequenceEqual(right.Overrides);

    private static TextTableStyle Palette(string id, string name, string header, string stripe, string total, string ink, string column) =>
        new(id, name, Properties: new(CellFill: "#FFFFFF", Text: new(Color: ink)),
            RowBandSize: TextTableStyleResolver.DefaultBandSize, ColumnBandSize: TextTableStyleResolver.DefaultBandSize)
        {
            Overrides =
            [
                new(TextTableStyleRegion.OddRows, new(CellFill: stripe)),
                new(TextTableStyleRegion.OddColumns, new(CellFill: column)),
                new(TextTableStyleRegion.FirstColumn, new(Text: new(Bold: true))),
                new(TextTableStyleRegion.LastColumn, new(Text: new(Bold: true))),
                new(TextTableStyleRegion.FirstRow, new(CellFill: header, Text: new(Color: "#FFFFFF", Bold: true))),
                new(TextTableStyleRegion.LastRow, new(CellFill: total, Text: new(Bold: true)))
            ]
        };
}
