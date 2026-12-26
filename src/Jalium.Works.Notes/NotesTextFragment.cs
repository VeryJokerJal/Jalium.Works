using System.Collections.Immutable;
using System.Net;
using System.Text;

namespace Jalium.Works.Notes;

/// <summary>Two representations of an editable card. Both omit its position, tags and unrelated page assets.</summary>
public sealed record NotesTextFragment(string Text, string Html);

public static partial class NotesSdk
{
    /// <summary>Read common list, task, heading, link and fenced code conventions from a plain-text paste.</summary>
    public static NotesText ParseTextFragment(NotesSnapshot snapshot, string text)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > NotesValidation.MaximumTotalText) throw new InvalidDataException("粘贴的文字过长。");
        var result = ImmutableArray.CreateBuilder<NotesBlock>();
        string? fence = null;
        var code = new StringBuilder();
        bool hasLine = false;
        var normalized = text.ReplaceLineEndings("\n");
        foreach (var span in normalized.AsSpan().Split('\n'))
        {
            var line = normalized[span];
            if (fence is not null)
            {
                if (line == fence)
                {
                    Add(new(code.ToString(), NotesBlockKind.Code));
                    fence = null;
                    code.Clear();
                    hasLine = false;
                }
                else
                {
                    if (hasLine) code.Append('\n');
                    code.Append(line);
                    hasLine = true;
                    if (code.Length > 60_000) throw new InvalidDataException("代码块超过 60,000 个字符。");
                }
                continue;
            }
            if (line is "```" or "~~~") { fence = line; continue; }
            var (kind, skip, done) = Prefix(line);
            string body = line[skip..];
            int split = body.StartsWith('[') && body.EndsWith(')') ? body.LastIndexOf("](", StringComparison.Ordinal) : -1;
            if (split > 1)
            {
                var address = body[(split + 2)..^1];
                if (NotesSdk.ResolveLink(snapshot, address) is { } target)
                { Add(new(body[1..split], kind, done, target)); continue; }
                if (NotesValidation.Link(address))
                { Add(new(body[1..split], kind, done, Url: address)); continue; }
            }
            Add(new(body, kind, done));
        }
        if (fence is not null) Add(new(fence + (hasLine ? "\n" + code : "")));
        return new(result.ToImmutable());

        void Add(NotesBlock block)
        {
            if (result.Count >= 1024 || block.Text.Length > 60_000)
                throw new InvalidDataException("每张文字卡最多 1024 段，每段最多 60,000 个字符。");
            result.Add(block);
        }
    }

    internal static (NotesBlockKind Kind, int Skip, bool Done) Prefix(string line)
    {
        if (line.StartsWith("# ", StringComparison.Ordinal)) return (NotesBlockKind.Heading, 2, false);
        if (line.StartsWith("- [x] ", StringComparison.OrdinalIgnoreCase)) return (NotesBlockKind.Task, 6, true);
        if (line.StartsWith("- [ ] ", StringComparison.Ordinal)) return (NotesBlockKind.Task, 6, false);
        if (line.StartsWith("[x] ", StringComparison.OrdinalIgnoreCase)) return (NotesBlockKind.Task, 4, true);
        if (line.StartsWith("[ ] ", StringComparison.Ordinal)) return (NotesBlockKind.Task, 4, false);
        if (line.Length >= 2 && line[1] == ' ' && line[0] is '-' or '*' or '•')
            return (NotesBlockKind.Bullet, 2, false);
        int n = 0;
        while (n < line.Length && n < 4 && char.IsAsciiDigit(line[n])) n++;
        if (n > 0 && n + 1 < line.Length && line[n] == '.' && line[n + 1] == ' ')
            return (NotesBlockKind.Numbered, n + 2, false);
        return (NotesBlockKind.Paragraph, 0, false);
    }

    /// <summary>Copies just one text card or table. Line breaks and lists remain editable on plain-text hosts.</summary>
    public static NotesTextFragment ExportTextFragment(NotesSnapshot snapshot, Guid objectId)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var item = NotesEdits.Object(snapshot, objectId);
        RequirePage(snapshot, item.PageId);
        var plain = new StringBuilder();
        var html = new StringBuilder();
        switch (item.Content)
        {
            case NotesText text:
                WriteBlocks(text.Blocks);
                break;
            case NotesTable table:
                html.Append("<table>");
                for (int row = 0; row < table.Rows.Length; row++)
                {
                    if (row != 0) plain.AppendLine();
                    html.Append("<tr>");
                    string tag = row == 0 ? "th" : "td";
                    for (int col = 0; col < table.Rows[row].Length; col++)
                    {
                        if (col != 0) plain.Append('\t');
                        var cell = table.Rows[row][col];
                        if (cell.AsSpan().IndexOfAny("\t\n\r\"") >= 0)
                            plain.Append('"').Append(cell.Replace("\"", "\"\"")).Append('"');
                        else plain.Append(cell);
                        html.Append('<').Append(tag).Append('>').Append(Escape(cell)).Append("</").Append(tag).Append('>');
                    }
                    html.Append("</tr>");
                }
                html.Append("</table>");
                break;
            default:
                throw new ArgumentException("请选择文字或表格卡片。", nameof(objectId));
        }
        return new(plain.ToString(), html.ToString());

        static string Escape(string value) => WebUtility.HtmlEncode(value).ReplaceLineEndings("<br>");

        void WriteBlocks(ImmutableArray<NotesBlock> blocks)
        {
            int ordinal = 0;
            string? list = null;
            for (int i = 0; i < blocks.Length; i++)
            {
                if (i > 0) plain.AppendLine();
                var block = blocks[i];
                string? group = block.Kind switch
                {
                    NotesBlockKind.Bullet => "ul", NotesBlockKind.Numbered => "ol", _ => null
                };
                if (group != list)
                {
                    if (list is not null) html.Append("</").Append(list).Append('>');
                    if (group is not null) html.Append('<').Append(group).Append('>');
                    list = group;
                }
                if (block.Kind != NotesBlockKind.Numbered) ordinal = 0;
                string tag = block.Kind switch
                {
                    NotesBlockKind.Heading => "h2", NotesBlockKind.Code => "pre",
                    NotesBlockKind.Bullet or NotesBlockKind.Numbered => "li", _ => "p"
                };
                html.Append('<').Append(tag).Append('>');
                switch (block.Kind)
                {
                    case NotesBlockKind.Bullet: plain.Append("- "); break;
                    case NotesBlockKind.Numbered: plain.Append(++ordinal).Append(". "); break;
                    case NotesBlockKind.Task:
                        plain.Append(block.Checked ? "- [x] " : "- [ ] ");
                        html.Append(block.Checked ? "☑ " : "☐ ");
                        break;
                }
                string? address = block.Url;
                if (block.Target is { } target && ResolveTarget(snapshot, target) is not null)
                    address = CreateLink(snapshot, target);
                if (address is not null) html.Append("<a href=\"").Append(WebUtility.HtmlEncode(address)).Append("\">");
                html.Append(block.Kind == NotesBlockKind.Code ? WebUtility.HtmlEncode(block.Text) : Escape(block.Text));
                plain.Append(block.Text);
                if (address is not null)
                {
                    html.Append("</a>");
                    plain.Append(" (").Append(address).Append(')');
                }
                html.Append("</").Append(tag).Append('>');
            }
            if (list is not null) html.Append("</").Append(list).Append('>');
        }
    }
}
