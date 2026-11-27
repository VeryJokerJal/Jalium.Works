using System.Text;
using MimeKit.Text;

namespace Jalium.Works.Mail;

internal static class MailHtmlPreview
{
    private static readonly HashSet<string> Hidden = new(StringComparer.OrdinalIgnoreCase)
    {
        "head", "script", "style", "title", "template", "iframe", "object", "embed", "svg", "canvas", "math",
        "audio", "video", "form", "button", "select", "textarea", "noscript"
    };
    private static readonly HashSet<string> Void = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr"
    };
    private static readonly HashSet<string> Blocks = new(StringComparer.OrdinalIgnoreCase)
    {
        "address", "article", "blockquote", "caption", "dd", "div", "dl", "dt", "footer", "h1", "h2", "h3", "h4",
        "h5", "h6", "header", "li", "main", "ol", "p", "pre", "section", "table", "tr", "ul"
    };

    internal static string Convert(string html)
    {
        if (html.Length > 4 * 1024 * 1024) throw new InvalidDataException("HTML 预览超出 4 MB 字符预算。");
        using var source = new StringReader(html);
        var tokenizer = new HtmlTokenizer(source) { DecodeCharacterReferences = true, IgnoreTruncatedTags = true };
        var open = new List<Element>();
        var text = new StringBuilder();
        int count = 0;
        while (tokenizer.ReadNextToken(out var token))
        {
            if (++count > 200_000) throw new InvalidDataException("HTML 预览结构超出预算。");
            var parent = open.Count == 0 ? default : open[^1];
            if (token is HtmlTagToken tag)
            {
                string name = tag.Name;
                if (tag.IsEndTag)
                {
                    int index = open.FindLastIndex(node => node.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                    if (index < 0) continue;
                    if (!open[index].Hidden) BreakAfter(name);
                    open.RemoveRange(index, open.Count - index);
                    continue;
                }
                bool hidden = parent.Hidden || Hidden.Contains(name) || tag.Attributes.Any(attribute =>
                    attribute.Name.Equals("hidden", StringComparison.OrdinalIgnoreCase) ||
                    attribute.Name.Equals("aria-hidden", StringComparison.OrdinalIgnoreCase) && attribute.Value == "true");
                if (!hidden)
                {
                    if (Blocks.Contains(name) || name.Equals("hr", StringComparison.OrdinalIgnoreCase)) Line();
                    if (name.Equals("br", StringComparison.OrdinalIgnoreCase)) Line(allowBlank: true);
                    if (name.Equals("li", StringComparison.OrdinalIgnoreCase)) text.Append("• ");
                }
                if (!tag.IsEmptyElement && !Void.Contains(name))
                {
                    if (open.Count >= 128) throw new InvalidDataException("HTML 预览嵌套超出预算。");
                    open.Add(new(name, hidden, parent.Preformatted || name.Equals("pre", StringComparison.OrdinalIgnoreCase)));
                }
            }
            else if (!parent.Hidden && token is HtmlDataToken { Kind: HtmlTokenKind.Data } data)
            {
                if (parent.Preformatted) text.Append(data.Data);
                else
                    foreach (char character in data.Data)
                    {
                        if (!char.IsWhiteSpace(character)) text.Append(character);
                        else if (text.Length > 0 && !char.IsWhiteSpace(text[^1])) text.Append(' ');
                    }
            }
            if (text.Length > MailMime.MaximumBodyCharacters * 2) break;
        }
        return text.ToString().Trim();

        void BreakAfter(string name)
        {
            if (Blocks.Contains(name)) Line();
            else if (name.Equals("td", StringComparison.OrdinalIgnoreCase) || name.Equals("th", StringComparison.OrdinalIgnoreCase)) text.Append(' ');
        }

        void Line(bool allowBlank = false)
        {
            while (text.Length > 0 && text[^1] == ' ') text.Length--;
            if (text.Length > 0 && (text[^1] != '\n' || allowBlank && text.Length >= 2 && text[^2] != '\n')) text.Append('\n');
        }
    }

    private readonly record struct Element(string Name, bool Hidden, bool Preformatted);
}
