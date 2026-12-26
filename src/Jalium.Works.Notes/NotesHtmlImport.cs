using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Notes;

public static partial class NotesSdk
{
    private static NotesImportPreview ReadPageHtml(string title, byte[] bytes, CancellationToken token)
    {
        if (!TextHtmlFormat.Matches(bytes)) throw new InvalidDataException("文件与 HTML 格式不符。");
        // Supplying no base path prevents resolving links against a local folder.
        var (document, warnings) = TextHtmlFormat.Read(bytes, title, null, token);
        var messages = new HashSet<string>(StringComparer.Ordinal)
        {
            "转换为可编辑笔记。按阅读顺序重排文字、表格与内嵌图片。不会执行脚本或下载外部资源。",
            "网页样式、笔迹、浮动位置和复杂链接可能丢失。原文件不会更改。"
        };
        foreach (var warning in warnings.Take(4)) messages.Add(warning.Message);
        var id = Guid.NewGuid();
        var cards = ImmutableArray.CreateBuilder<NotesObject>();
        var images = new Dictionary<Guid, NotesAsset>();
        var paragraphs = new List<NotesBlock>();
        var tables = document.Tables.ToLookup(t => t.AfterParagraphId);
        int lines = 0;
        double top = 40;
        AddTables(null);
        foreach (var p in document.Paragraphs)
        {
            token.ThrowIfCancellationRequested();
            string value = p.Text.TrimEnd();
            if (!string.IsNullOrWhiteSpace(value))
            {
                if (value.Length > 59_900) throw new InvalidDataException("网页包含超长段落，请先将其拆分。");
                var role = p.Role is ParagraphRole.Heading or ParagraphRole.Subheading or ParagraphRole.Title
                    ? NotesBlockKind.Heading : p.Numbering is null ? NotesBlockKind.Paragraph : NotesBlockKind.Bullet;
                bool done = value.StartsWith("[x] ", StringComparison.OrdinalIgnoreCase);
                if (done || value.StartsWith("[ ] ", StringComparison.Ordinal))
                {
                    role = NotesBlockKind.Task;
                    value = value[4..];
                }
                else if (value.StartsWith("• ", StringComparison.Ordinal))
                {
                    role = NotesBlockKind.Bullet;
                    value = value[2..];
                }
                int count = value.Split('\n').Sum(x => Math.Max(1, (x.Length + 33) / 34)) + (role == NotesBlockKind.Heading ? 1 : 0);
                if (count + lines > 24) Flush();
                paragraphs.Add(new(value, role, done));
                lines += count;
            }
            foreach (var run in p.Runs)
            {
                if (run.Picture is not { } picture || !document.Assets.TryGetValue(picture.AssetId, out var image)) continue;
                Flush();
                if (!images.TryGetValue(image.Id, out var file))
                {
                    bool png = image.Format == RasterFormat.Png;
                    file = NotesAsset.Create($"image-{images.Count + 1}." + (png ? "png" : "jpg"),
                        png ? "image/png" : "image/jpeg", image.Bytes.AsSpan());
                    images.Add(image.Id, file);
                }
                Add(new NotesImage(file.Id, picture.AlternateText), ImageBounds(image, top));
            }
            AddTables(p.Id);
        }
        Flush();
        if (cards.Count == 0) throw new InvalidDataException("网页中没有可导入的笔记内容。");
        return new(NotesFormat.Html, title, id, cards.ToImmutable(), [.. images.Values], [.. messages]);

        void AddTables(Guid? anchor)
        {
            foreach (var table in tables[anchor])
            {
                Flush();
                if (table.Rows.Length is < 1 or > 64 || table.ColumnWidths.Length is < 1 or > 16)
                    throw new InvalidDataException("网页表格超过 64 行或 16 列，请先拆分。");
                var rows = ImmutableArray.CreateBuilder<ImmutableArray<string>>();
                foreach (var row in table.Rows)
                {
                    var values = ImmutableArray.CreateBuilder<string>();
                    foreach (var cell in row.Cells)
                    {
                        values.Add(string.Join(" ", cell.Paragraphs.Select(p => p.Text.ReplaceLineEndings(" ").Replace('\t', ' '))));
                        if (cell.ColumnSpan > 1)
                        {
                            if (cell.ColumnSpan > 16) throw new InvalidDataException("网页表格跨列超出范围。");
                            messages.Add("合并单元格的文字放在第一列，其余位置补空。");
                            for (int i = 1; i < cell.ColumnSpan; i++) values.Add("");
                        }
                    }
                    while (values.Count < table.ColumnWidths.Length) values.Add("");
                    rows.Add(values.ToImmutable());
                }
                Add(new NotesTable(rows.ToImmutable()), new(42, top, Math.Max(610, 110 * table.ColumnWidths.Length),
                    Math.Max(125, rows.Count * 33 + 64)));
            }
        }

        void Flush()
        {
            if (paragraphs.Count == 0) return;
            Add(new NotesText([.. paragraphs]), new(42, top, 610, Math.Clamp(82 + lines * 23, 132, 760)));
            paragraphs.Clear();
            lines = 0;
        }

        void Add(NotesContent content, NotesBounds bounds)
        {
            top += bounds.Height + 16;
            if (top > NotesValidation.CoordinateLimit) throw new InvalidDataException("网页太长，请拆分后分别导入。");
            cards.Add(new(Guid.NewGuid(), id, bounds, content));
        }
    }
}
