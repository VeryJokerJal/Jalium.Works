using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

public static partial class WorksClipboard
{
    internal const int MaximumRtfClipboardBytes = 24_000_000;

    /// <summary>Reads RTF clipboard bytes as editable text, tables and embedded PNG/JPEG images.</summary>
    public static WorksRichClipboard ReadRtf(ReadOnlyMemory<byte> rtf, CancellationToken cancellationToken = default)
    {
        if (rtf.Length > MaximumRtfClipboardBytes)
            throw new InvalidDataException("RTF 剪贴板数据超出容量。");
        var (document, diagnostics) = RichTextFormat.Read(rtf.ToArray(), cancellationToken);
        var hierarchy = new TextTableHierarchy(document.Tables);
        var styles = new TextStyleResolver(document.Styles);
        var markers = TextNumbering.Resolve(document);
        var notices = diagnostics.Where(notice => notice.Code != "RTF-METADATA")
            .DistinctBy(notice => notice.Code)
            .Select(notice => new WorksPasteNotice(notice.Code, notice.Message)).ToImmutableArray().ToBuilder();
        var blocks = ImmutableArray.CreateBuilder<WorksRichBlock>();
        bool listLabels = false, localNavigation = false, styledTables = false;

        AddTables(null);
        foreach (var paragraph in document.Paragraphs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (document.Paragraphs.Length > 1 || paragraph.Runs.Any(run => run.Text.Length > 0 || run.Picture is not null))
                AddBlock(new WorksRichParagraph(Project(paragraph)));
            AddTables(paragraph.Id);
        }
        if (listLabels) notices.Add(new("RTF-PASTE-LIST", "列表标记会保留为可编辑文字。"));
        if (localNavigation) notices.Add(new("RTF-PASTE-NAVIGATION", "文档内书签、内部链接和域保留显示文字。"));
        if (document.Tables.Any(table => table.ParentCellId.HasValue))
            notices.Add(new("RTF-PASTE-NESTING", "单元格内的嵌套表格会按阅读顺序展开为文字和图片。"));
        if (styledTables)
            notices.Add(new("RTF-PASTE-TABLE-STYLE", "表格保留可编辑单元格与合并。部分边框、边距与垂直对齐随原文件保留。"));
        return new(blocks.ToImmutable(), document.Assets, notices.ToImmutable());

        void AddBlock(WorksRichBlock block)
        {
            if (blocks.Count >= 12_000) throw new InvalidDataException("RTF 剪贴板的段落或表格超出容量。");
            blocks.Add(block);
        }

        void AddTables(Guid? anchor)
        {
            foreach (var table in hierarchy.At(null, anchor))
            {
                var grid = new TextTableGrid(table);
                var spans = ImmutableDictionary.CreateBuilder<Guid, int>();
                var rows = ImmutableArray.CreateBuilder<TextTableRow>(table.Rows.Length);
                for (int index = 0; index < table.Rows.Length; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var row = table.Rows[index];
                    var cells = ImmutableArray.CreateBuilder<TextTableCell>(row.Cells.Length);
                    foreach (var slot in grid.Row(index))
                    {
                        var cell = slot.Cell;
                        styledTables |= row.Borders is not null || row.CellMargins is not null || cell.Borders is not null ||
                            cell.Margins is not null || cell.VerticalAlignment != TextTableVerticalAlignment.Top;
                        if (slot.IsOwner)
                        {
                            if (slot.Range.Bottom > slot.Range.Top) spans.Add(cell.Id, slot.Range.Bottom - slot.Range.Top + 1);
                            cell = cell with { Paragraphs = [.. hierarchy.CellParagraphs(cell).Select(Project)] };
                        }
                        cells.Add(cell);
                    }
                    rows.Add(row with { Cells = cells.MoveToImmutable() });
                }
                AddBlock(new WorksRichTable(table with { Rows = rows.MoveToImmutable() }, spans.ToImmutable()));
            }
        }

        TextParagraph Project(TextParagraph paragraph)
        {
            var inherited = styles.ForParagraph(paragraph);
            var marker = markers.GetValueOrDefault(paragraph.Id);
            var runs = ImmutableArray.CreateBuilder<TextRun>();
            int prefix = 0;
            if (marker is { Text.Length: > 0 })
            {
                listLabels = true;
                string label = marker.Text + (marker.Suffix switch
                {
                    TextListSuffix.Tab => "\t", TextListSuffix.Space => " ", _ => ""
                });
                prefix = label.Length;
                var markerFormat = styles.EffectiveRun(new TextFormat(Font: marker.Font), inherited);
                runs.Add(new TextRun(label, markerFormat with { CharacterStyleId = null }));
            }
            int offset = 0;
            foreach (var run in paragraph.Runs)
            {
                bool linked = paragraph.Links.Any(link => link.Start <= offset && offset < link.Start + link.Length);
                var format = styles.EffectiveRun(run.Format, inherited, linked);
                runs.Add(run with { Format = format with { CharacterStyleId = null } });
                offset += run.Text.Length;
            }
            localNavigation |= !paragraph.Bookmarks.IsEmpty || !paragraph.Fields.IsEmpty ||
                paragraph.Links.Any(link => link.Kind == TextLinkKind.Bookmark);
            var alignment = TextStyleResolver.Alignment(paragraph, inherited, marker);
            return paragraph with
            {
                StyleId = null, Runs = runs.ToImmutable(), Numbering = null, Bookmarks = [], Fields = [],
                Alignment = alignment, ExplicitAlignment = paragraph.ExplicitAlignment || inherited.Alignment is not null,
                Layout = TextStyleResolver.Layout(paragraph, inherited, marker),
                Pagination = TextStyleResolver.Pagination(paragraph, inherited),
                Links = [.. paragraph.Links.Where(link => link.Kind == TextLinkKind.External)
                    .Select(link => link with { Start = link.Start + prefix })]
            };
        }
    }
}
