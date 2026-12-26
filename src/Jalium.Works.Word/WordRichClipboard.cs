using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

/// <summary>A review bound to the document revision and original UTF-16 selection.</summary>
public sealed class WordRichPastePreview
{
    internal WordRichPastePreview(DocumentSnapshot snapshot, TextRangePoint start, TextRangePoint end, int first, int last,
        WorksRichClipboard source, ImmutableArray<WorksPasteNotice> notices)
    {
        Snapshot = snapshot;
        Start = start;
        End = end;
        _first = first;
        _last = last;
        Source = source;
        Notices = notices;
    }

    private readonly int _first;
    private readonly int _last;
    public Guid DocumentId => Snapshot.Document.Id;
    public long Revision => Snapshot.Revision;
    public TextRangePoint Start { get; }
    public TextRangePoint End { get; }
    public WorksRichClipboard Source { get; }
    public ImmutableArray<WorksPasteNotice> Notices { get; }
    public bool ReplacesSelection => Start != End;
    public bool RequiresConfirmation => ReplacesSelection || !Notices.IsEmpty;
    internal DocumentSnapshot Snapshot { get; }

    internal (ReplaceParagraphs Edit, TextRangePoint Caret) Prepare(WorksPasteFormatting formatting, bool acceptChanges, string revisionAuthor)
    {
        if (!Enum.IsDefined(formatting)) throw new ArgumentOutOfRangeException(nameof(formatting));
        if (RequiresConfirmation && !acceptChanges) throw new InvalidOperationException("请先确认正文粘贴预览。");
        var document = (TextDocument)Snapshot.Document;
        if (document.TrackTextRevisions && !TextRevisions.IsAuthor(revisionAuthor))
            throw new ArgumentException("请输入有效的修订作者。", nameof(revisionAuthor));
        var originalFirst = document.Paragraphs[_first];
        var originalLast = document.Paragraphs[_last];
        bool sameParagraph = _first == _last;
        var left = Trim(originalFirst, 0, Start.Offset, prefix: true);
        var right = Trim(originalLast, End.Offset, originalLast.Text.Length, prefix: false);
        if (sameParagraph)
            right = right with { Id = Guid.NewGuid(), Links = right.Links.Select(link => link with { Id = Guid.NewGuid() }).ToImmutableArray() };

        var targetFormat = left.Runs.LastOrDefault(run => run.Text.Length > 0)?.Format ??
            originalFirst.Runs.FirstOrDefault(run => run.Text.Length > 0)?.Format ?? new TextFormat();
        bool retain = formatting == WorksPasteFormatting.KeepSource;
        var replacement = new List<TextParagraph> { left };
        var incomingTables = ImmutableArray.CreateBuilder<TextTable>();
        bool firstBlock = true, endsWithTable = false;
        var page = document.GetFirstPageGeometry();
        double width = page.Width - page.Left - page.Right;
        foreach (var block in Source.Blocks)
        {
            if (block is WorksRichParagraph source)
            {
                var added = Remint(source.Paragraph);
                if (firstBlock)
                {
                    var head = replacement[0];
                    if (retain && head.Runs.IsEmpty && (!sameParagraph || End.Offset == originalFirst.Text.Length) &&
                        head.Numbering is null && head.StyleId is null && head.Role == ParagraphRole.Body)
                        head = head with
                        {
                            Role = added.Role, Alignment = added.Alignment, ExplicitAlignment = added.ExplicitAlignment,
                            Layout = added.Layout ?? head.Layout, Pagination = added.Pagination ?? head.Pagination,
                            OutlineLevel = added.OutlineLevel
                        };
                    replacement[0] = Join(head, added);
                }
                else replacement.Add(added);
                endsWithTable = false;
            }
            else if (block is WorksRichTable table)
            {
                double scale = Math.Min(1, width / table.Table.ColumnWidths.Sum());
                incomingTables.Add(new(Guid.NewGuid(), replacement[^1].Id,
                    table.Table.ColumnWidths.Select(value => Math.Max(1, value * scale)).ToImmutableArray(),
                    table.Table.Rows.Select(row => new TextTableRow(Guid.NewGuid(), row.Cells.Select(cell =>
                        new TextTableCell(Guid.NewGuid(), cell.Paragraphs.Select(para => Remint(para, inTable: true)).ToImmutableArray(),
                            cell.ColumnSpan, retain ? cell.Fill : null)).ToImmutableArray(), row.Header)).ToImmutableArray())
                {
                    VerticalMerges = table.Table.VerticalMerges
                });
                endsWithTable = true;
            }
            firstBlock = false;
        }

        TextRangePoint caret;
        if (endsWithTable || !sameParagraph)
        {
            replacement.Add(right);
            caret = endsWithTable ? new(right.Id, 0) : new(replacement[^2].Id, replacement[^2].Text.Length);
        }
        else
        {
            caret = new(replacement[^1].Id, replacement[^1].Text.Length);
            replacement[^1] = Join(replacement[^1], right);
        }

        var affected = document.Paragraphs.Skip(_first).Take(_last - _first + 1).Select(item => item.Id).ToHashSet();
        var past = replacement[^1].Id;
        incomingTables.AddRange(document.Tables.Select(table => table.AfterParagraphId is { } id && affected.Contains(id)
            ? table with { AfterParagraphId = past } : table));
        var paragraphs = document.Paragraphs.Take(_first)
            .Concat(replacement.Select(item => item.Runs.IsEmpty ? item with { Runs = [new TextRun("")] } : item))
            .Concat(document.Paragraphs.Skip(_last + 1)).ToImmutableArray();
        var projected = document with { Paragraphs = paragraphs, Tables = incomingTables.ToImmutable() };
        var updated = sameParagraph && replacement.Count == 1
            ? TextNavigation.RemapBookmarkEdit(document, projected, Start.ParagraphId, Start.Offset,
                End.Offset - Start.Offset, caret.Offset - Start.Offset)
            : TextNavigation.RemapBookmarks(document, projected, spanningOnly: true);
        var edit = new ReplaceParagraphs(updated.Paragraphs, updated.Tables, UseSuppliedPictures: true,
            UseSuppliedFields: true, UseSuppliedNavigation: true, RevisionAuthor: revisionAuthor, RevisionTime: DateTimeOffset.UtcNow)
        {
            AddAssets = Source.Assets.IsEmpty ? default : Source.Assets.Values.ToImmutableArray()
        };
        return (edit, caret);

        TextParagraph Remint(TextParagraph paragraph, bool inTable = false)
        {
            var runs = paragraph.Runs.Select(run =>
            {
                if (run.Picture is not { } picture) return retain ? run : run with { Format = inTable ? new() : targetFormat };
                double factor = Math.Min(1, width / picture.Width);
                return TextRun.FromPicture(picture with { Id = Guid.NewGuid(), Width = picture.Width * factor, Height = picture.Height * factor });
            }).ToImmutableArray();
            return paragraph with
            {
                Id = Guid.NewGuid(), Runs = runs,
                Links = paragraph.Links.Select(link => link with { Id = Guid.NewGuid() }).ToImmutableArray(),
                Role = retain ? paragraph.Role : ParagraphRole.Body,
                StyleId = retain || inTable ? null : originalFirst.StyleId,
                Alignment = retain ? paragraph.Alignment : inTable ? ParagraphAlignment.Left : originalFirst.Alignment,
                ExplicitAlignment = retain ? paragraph.ExplicitAlignment : !inTable && originalFirst.ExplicitAlignment,
                OutlineLevel = retain ? paragraph.OutlineLevel : inTable ? null : originalFirst.OutlineLevel,
                Layout = retain ? paragraph.Layout : inTable ? null : originalFirst.Layout,
                Pagination = retain ? paragraph.Pagination : inTable ? null : originalFirst.Pagination
            };
        }
    }

    internal static TextParagraph Trim(TextParagraph source, int start, int end, bool prefix)
    {
        int cut = prefix ? end : start;
        var pieces = TextRevisions.Partition(source.Runs, cut, cut);
        var runs = prefix ? pieces.Before : pieces.After;
        var links = source.Links.Select(link =>
        {
            int from = Math.Max(start, link.Start), to = Math.Min(end, link.Start + link.Length);
            return link with { Start = from - start, Length = to - from };
        }).Where(link => link.Length > 0).ToImmutableArray();
        var bookmarks = source.Bookmarks.Where(bookmark => bookmark.End is null && bookmark.Start >= start &&
            (prefix ? bookmark.Start < end : bookmark.Start <= end)).Select(bookmark =>
                bookmark with { Start = bookmark.Start - start, Length = Math.Min(bookmark.Length, end - bookmark.Start) }).ToImmutableArray();
        var fields = source.Fields.Where(field => field.Start >= start && field.Start < end &&
            field.Start + field.Length <= end).Select(field => field with { Start = field.Start - start }).ToImmutableArray();
        return source with
        {
            Runs = runs, Links = links, Bookmarks = bookmarks, Fields = fields,
            PhoneticGuides = TextPhoneticGuides.Slice(source, start, end)
        };
    }

    internal static TextParagraph Join(TextParagraph first, TextParagraph second)
    {
        int at = first.Text.Length;
        return first with
        {
            Runs = first.Runs.AddRange(second.Runs),
            Links = first.Links.AddRange(second.Links.Select(link => link with { Start = at + link.Start })),
            Bookmarks = first.Bookmarks.AddRange(second.Bookmarks.Select(bookmark => bookmark with { Start = at + bookmark.Start })),
            Fields = first.Fields.AddRange(second.Fields.Select(field => field with { Start = at + field.Start })),
            PhoneticGuides = first.PhoneticGuides.AddRange(second.PhoneticGuides.Select(guide => guide with { Start = at + guide.Start }))
        };
    }
}

public static partial class WordSdk
{
    public static WordRichPastePreview PreviewPasteRich(WorksSession session, TextRangePoint start, TextRangePoint end,
        WorksRichClipboard source, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        return PreviewPasteRich(session.GetSnapshot(revision), start, end, source);
    }

    public static EditResult PasteRich(WorksSession session, WordRichPastePreview preview, WorksPasteFormatting formatting,
        bool acceptChanges = false, string revisionAuthor = "Works SDK")
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preview);
        var (edit, _) = preview.Prepare(formatting, acceptChanges, revisionAuthor);
        return session.ApplyCommands(new(preview.DocumentId, preview.Revision, Guid.NewGuid(), "word.clipboard", [edit]));
    }

    internal static WordRichPastePreview PreviewPasteRich(DocumentSnapshot snapshot, TextRangePoint start, TextRangePoint end, WorksRichClipboard source)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(end);
        ArgumentNullException.ThrowIfNull(source);
        if (snapshot.Document is not TextDocument document) throw new ArgumentException("粘贴目标需要是正文。", nameof(snapshot));
        if (source.Blocks.IsEmpty) throw new InvalidDataException("剪贴板中没有可粘贴的正文内容。");
        int first = DocumentValidation.FindIndex(document.Paragraphs, paragraph => paragraph.Id == start.ParagraphId);
        int last = DocumentValidation.FindIndex(document.Paragraphs, paragraph => paragraph.Id == end.ParagraphId);
        if (first < 0 || last < first || first == last && end.Offset < start.Offset ||
            !Boundary(document.Paragraphs[first], start.Offset) || !Boundary(document.Paragraphs[last], end.Offset))
            throw new ArgumentException("正文选区已失效。");
        if (document.TrackTextRevisions && (first != last || source.Blocks.Length != 1 || source.Blocks[0] is not WorksRichParagraph ||
            !source.Assets.IsEmpty))
            throw new InvalidOperationException("追踪修订期间支持段内文字粘贴。请先结束追踪再粘贴图片、表格或多个段落。");

        var notices = source.Notices.ToBuilder();
        var before = document.Paragraphs[first];
        if (source.Blocks[0] is WorksRichParagraph leading &&
            (start.Offset != 0 || first == last && end.Offset != before.Text.Length || before.StyleId is not null ||
                before.Numbering is not null || before.Role != ParagraphRole.Body) &&
            (leading.Paragraph.Role != ParagraphRole.Body || leading.Paragraph.ExplicitAlignment) &&
            (before.Role != leading.Paragraph.Role || before.Alignment != leading.Paragraph.Alignment))
            notices.Add(new("WORD-HTML-PARAGRAPH", "与现有文字共用的段落会沿用该段的标题级别和对齐方式。"));
        if (document.Paragraphs.Skip(first).Take(last - first + 1).Any(item => !item.Fields.IsEmpty))
            notices.Add(new("WORD-HTML-FIELDS", "与选区边界交叠的正文域会保留显示文字。"));
        return new(snapshot, start, end, first, last, source, notices.ToImmutable());

        static bool Boundary(TextParagraph paragraph, int offset) =>
            offset >= 0 && offset <= paragraph.Text.Length && TextNavigation.Boundary(paragraph.Text, offset);
    }
}
