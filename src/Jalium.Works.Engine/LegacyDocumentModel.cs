using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal static class LegacyDocumentModel
{
    // Older writers omitted collections introduced after their first release. Keep required content
    // intact so normal validation still rejects a missing worksheet, paragraph body, or slide tree.
    internal static OfficeDocument Upgrade(OfficeDocument document) => document switch
    {
        TextDocument text => text with
        {
            Paragraphs = Rewrite(text.Paragraphs, Paragraph),
            Tables = Rewrite(Empty(text.Tables), Table),
            Assets = text.Assets ?? ImmutableDictionary<Guid, RasterAsset>.Empty,
            CommentThreads = Empty(text.CommentThreads),
            Notes = Empty(text.Notes),
            Revisions = Empty(text.Revisions),
            EditableRanges = Empty(text.EditableRanges),
            ListStyles = Empty(text.ListStyles),
            Lists = Empty(text.Lists),
            NumberingStyles = Empty(text.NumberingStyles),
            SectionBreaks = Empty(text.SectionBreaks),
            CustomXmlItems = Empty(text.CustomXmlItems)
        },
        WorkbookDocument workbook => workbook with
        {
            Sheets = Rewrite(workbook.Sheets, Sheet),
            DefinedNames = Empty(workbook.DefinedNames)
        },
        PresentationDocument presentation => presentation with
        {
            Slides = Rewrite(presentation.Slides, SlidePage),
            Assets = presentation.Assets ?? ImmutableDictionary<Guid, RasterAsset>.Empty,
            MediaAssets = presentation.MediaAssets ?? ImmutableDictionary<Guid, SlideMediaAsset>.Empty,
            VisualAssets = presentation.VisualAssets ?? ImmutableDictionary<Guid, SlideVisualAsset>.Empty,
            CommentThreads = Empty(presentation.CommentThreads)
        },
        _ => throw new InvalidDataException("旧版文档类型不受迁移支持。")
    };

    private static Worksheet Sheet(Worksheet sheet) => sheet with
    {
        Notes = sheet.Notes ?? ImmutableDictionary<CellAddress, WorksheetNote>.Empty,
        Validations = Empty(sheet.Validations),
        Merges = Empty(sheet.Merges),
        Tables = Empty(sheet.Tables),
        ArrayFormulas = Empty(sheet.ArrayFormulas),
        PivotTables = Empty(sheet.PivotTables),
        Charts = Empty(sheet.Charts),
        Drawings = Empty(sheet.Drawings),
        DrawingPassthrough = Empty(sheet.DrawingPassthrough),
        EmbeddedObjects = Empty(sheet.EmbeddedObjects),
        SparklineGroups = Empty(sheet.SparklineGroups),
        RowHeights = sheet.RowHeights ?? ImmutableDictionary<int, double>.Empty,
        ConditionalFormats = Empty(sheet.ConditionalFormats),
        EditableRanges = Empty(sheet.EditableRanges),
        ManuallyHiddenRows = Empty(sheet.ManuallyHiddenRows),
        ManuallyHiddenColumns = Empty(sheet.ManuallyHiddenColumns)
    };

    private static Slide SlidePage(Slide slide) => slide.Animations.IsDefault || slide.ReadingOrder.IsDefault
        ? slide with { Animations = Empty(slide.Animations), ReadingOrder = Empty(slide.ReadingOrder) } : slide;

    private static TextParagraph Paragraph(TextParagraph paragraph) => paragraph.Links.IsDefault || paragraph.Bookmarks.IsDefault || paragraph.Fields.IsDefault
        ? paragraph with { Links = Empty(paragraph.Links), Bookmarks = Empty(paragraph.Bookmarks), Fields = Empty(paragraph.Fields) } : paragraph;

    private static TextTable Table(TextTable table)
    {
        var rows = Rewrite(table.Rows, Row);
        return rows == table.Rows ? table : table with { Rows = rows };
    }

    private static TextTableRow Row(TextTableRow row)
    {
        var cells = Rewrite(row.Cells, Cell);
        return cells == row.Cells ? row : row with { Cells = cells };
    }

    private static TextTableCell Cell(TextTableCell cell)
    {
        var paragraphs = Rewrite(cell.Paragraphs, Paragraph);
        return paragraphs == cell.Paragraphs ? cell : cell with { Paragraphs = paragraphs };
    }

    private static ImmutableArray<T> Empty<T>(ImmutableArray<T> values) => values.IsDefault ? [] : values;

    private static ImmutableArray<T> Rewrite<T>(ImmutableArray<T> values, Func<T, T> map) where T : class
    {
        if (values.IsDefaultOrEmpty) return values;
        ImmutableArray<T>.Builder? updated = null;
        for (int i = 0; i < values.Length; i++)
        {
            var previous = values[i];
            if (previous is null) continue;
            var next = map(previous);
            if (ReferenceEquals(previous, next)) continue;
            updated ??= values.ToBuilder();
            updated[i] = next;
        }
        return updated?.ToImmutable() ?? values;
    }
}
