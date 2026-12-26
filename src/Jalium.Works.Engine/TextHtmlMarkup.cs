using System.Globalization;
using System.Net;
using System.Text;

namespace Jalium.Works.Engine;

internal static class TextHtmlMarkup
{
    private const int MaximumCharacters = 12_000_000;
    private const int MaximumNodes = 100_000;
    private const int MaximumDepth = 96;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static HtmlNode Read(string html, out bool localFormatting, out bool unsupported,
        HtmlDocumentMetadata? metadata = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(html);
        var styleSheets = metadata?.StyleSheets;
        if (html.Length > (styleSheets is null ? MaximumCharacters : TextHtmlFormat.MaximumCharacters))
            throw new InvalidDataException("HTML 内容超出容量。");
        html = html.TrimStart('\uFEFF').TrimEnd('\0');
        if (styleSheets is null) html = Fragment(html);
        var root = new HtmlNode("");
        var stack = new List<HtmlNode> { root };
        int position = 0, count = 0, styleCharacters = 0;
        localFormatting = false;
        unsupported = false;
        while (position < html.Length)
        {
            token.ThrowIfCancellationRequested();
            if (html[position] != '<')
            {
                int until = html.IndexOf('<', position);
                if (until < 0) until = html.Length;
                Add(new HtmlNode("", text: html[position..until]));
                position = until;
                continue;
            }
            if (html.AsSpan(position).StartsWith("<!--", StringComparison.Ordinal))
            {
                if (styleSheets is not null && html.AsSpan(position).StartsWith("<!--[if", StringComparison.OrdinalIgnoreCase))
                    unsupported = true;
                int end = html.IndexOf("-->", position + 4, StringComparison.Ordinal);
                position = end < 0 ? html.Length : end + 3;
                continue;
            }
            if (position + 1 < html.Length && html[position + 1] is '!' or '?')
            {
                int end = html.IndexOf('>', position + 2);
                position = end < 0 ? html.Length : end + 1;
                continue;
            }

            int cursor = position + 1;
            bool closing = cursor < html.Length && html[cursor] == '/';
            if (closing) cursor++;
            if (cursor == html.Length || !char.IsAsciiLetter(html[cursor]))
            {
                Add(new HtmlNode("", text: "<"));
                position++;
                continue;
            }
            int start = cursor++;
            while (cursor < html.Length && NameChar(html[cursor])) cursor++;
            string name = html[start..cursor].ToLowerInvariant();
            var attributes = ReadAttributes(html, ref cursor, out bool endTag, out bool selfClosing);
            if (!endTag)
                throw new InvalidDataException("HTML 标签未结束。");
            position = cursor;
            if (closing)
            {
                Close(name, boundary: null);
                continue;
            }

            if (name == "head") continue;
            if (name == "title")
            {
                position = AfterRawElement(html, position, name, out _);
                continue;
            }
            if (name is "style" or "script" or "iframe" or "object" or "svg" or "math" or "template" or "audio" or "video")
            {
                if (name != "style") unsupported = true;
                // HTML script and style still own their raw text when a producer writes a trailing slash.
                if (!selfClosing || name is "script" or "style")
                {
                    int startBody = position;
                    position = AfterRawElement(html, position, name, out int endBody);
                    if (name == "style")
                    {
                        if (styleSheets is not null && styleSheets.Count < 32 &&
                            endBody - startBody <= 262_144 - styleCharacters)
                        {
                            styleSheets.Add(html[startBody..endBody]);
                            styleCharacters += endBody - startBody;
                        }
                        else localFormatting = true;
                    }
                }
                continue;
            }
            if (name is "link" or "meta" or "base" or "input" or "embed" or "canvas")
            {
                if (metadata is not null && name == "meta" &&
                    string.Equals(attributes?.GetValueOrDefault("name"), "generator", StringComparison.OrdinalIgnoreCase) &&
                    attributes?.GetValueOrDefault("content")?.StartsWith("Microsoft Word", StringComparison.OrdinalIgnoreCase) == true)
                    metadata.FromWord = true;
                if (metadata is not null && name == "base" && attributes?.ContainsKey("href") == true)
                {
                    metadata.HasCustomBase = true;
                    unsupported = true;
                }
                if (name == "link" && (styleSheets is null || attributes?.GetValueOrDefault("rel")?.Contains("stylesheet", StringComparison.OrdinalIgnoreCase) == true))
                    localFormatting = true;
                if (name is "input" or "embed" or "canvas") unsupported = true;
                if (name == "canvas" && !selfClosing) position = AfterRawElement(html, position, name, out _);
                continue;
            }
            if (styleSheets is null && attributes?.ContainsKey("class") == true) localFormatting = true;
            if (styleSheets is not null && (name is "form" or "button" or "select" or "textarea" ||
                attributes?.Keys.Any(key => key.StartsWith("on", StringComparison.Ordinal)) == true))
                unsupported = true;

            if (name is "rp" or "rt" or "rb")
            {
                // Consecutive ruby annotations may omit their closing tags.
                Close("rp", "ruby");
                Close("rt", "ruby");
                Close("rb", "ruby");
            }
            if (name is "td" or "th")
            {
                Close("td", "tr");
                Close("th", "tr");
            }
            else if (name == "tr")
                Close("tr", "table");
            else if (name is "tbody" or "thead" or "tfoot")
            {
                Close("tr", "table");
                Close("tbody", "table");
                Close("thead", "table");
                Close("tfoot", "table");
            }
            else if (name == "li")
            {
                for (int index = stack.Count - 1; index > 0; index--)
                {
                    if (stack[index].Name is "ul" or "ol") break;
                    if (stack[index].Name == "li") { stack.RemoveRange(index, stack.Count - index); break; }
                }
            }
            if (IsBlock(name))
                Close("p", "td");

            var node = new HtmlNode(name, attributes);
            Add(node);
            if (!selfClosing && name is not ("img" or "br" or "hr" or "col" or "wbr" or "area" or "param" or "source"))
            {
                if (stack.Count >= MaximumDepth) throw new InvalidDataException("HTML 内容嵌套过深。");
                stack.Add(node);
            }
        }
        return root;

        void Add(HtmlNode node)
        {
            if (++count > MaximumNodes) throw new InvalidDataException("HTML 元素超出容量。");
            stack[^1].Children.Add(node);
        }

        void Close(string name, string? boundary)
        {
            for (int index = stack.Count - 1; index > 0; index--)
            {
                if (stack[index].Name == name)
                {
                    stack.RemoveRange(index, stack.Count - index);
                    return;
                }
                if (stack[index].Name == boundary) return;
            }
        }
    }

    internal static bool IsBlock(string name) => name is "address" or "article" or "aside" or "blockquote" or "caption" or
        "div" or "dl" or "dt" or "dd" or "figcaption" or "figure" or "footer" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or
        "header" or "hr" or "li" or "main" or "nav" or "ol" or "p" or "pre" or "section" or "table" or "ul";

    private static Dictionary<string, string>? ReadAttributes(string html, ref int position, out bool ended, out bool selfClosing)
    {
        Dictionary<string, string>? values = null;
        ended = selfClosing = false;
        while (position < html.Length)
        {
            SkipSpace(html, ref position);
            if (position >= html.Length) break;
            if (html[position] == '>') { position++; ended = true; break; }
            if (html[position] == '/' && position + 1 < html.Length && html[position + 1] == '>')
            { position += 2; ended = selfClosing = true; break; }
            int start = position;
            while (position < html.Length && NameChar(html[position])) position++;
            if (position == start) { position++; continue; }
            string name = html[start..position].ToLowerInvariant();
            SkipSpace(html, ref position);
            string value = "";
            if (position < html.Length && html[position] == '=')
            {
                position++;
                SkipSpace(html, ref position);
                if (position < html.Length && html[position] is '"' or '\'')
                {
                    char quote = html[position++];
                    int end = html.IndexOf(quote, position);
                    if (end < 0) break;
                    value = html[position..end];
                    position = end + 1;
                }
                else
                {
                    int end = position;
                    while (end < html.Length && !Space(html[end]) && html[end] != '>') end++;
                    value = html[position..end];
                    position = end;
                }
            }
            if ((values?.Count ?? 0) >= 96)
                throw new InvalidDataException("HTML 标签的属性超出容量。");
            (values ??= new(StringComparer.Ordinal)).TryAdd(name, WebUtility.HtmlDecode(value));
        }
        return values;
    }

    private static string Fragment(string html)
    {
        if (html.StartsWith("Version:", StringComparison.OrdinalIgnoreCase))
        {
            int headerEnd = html.IndexOf('<');
            var header = html.AsSpan(0, headerEnd < 0 ? Math.Min(html.Length, 4096) : Math.Min(headerEnd, 4096));
            int start = ReadOffset(header, "StartFragment:"), end = ReadOffset(header, "EndFragment:");
            if (start >= 0 && end >= start)
            {
                try
                {
                    byte[] bytes = Utf8.GetBytes(html);
                    if (end <= bytes.Length) return Utf8.GetString(bytes.AsSpan(start, end - start));
                }
                catch (EncoderFallbackException error) { throw new InvalidDataException("HTML 剪贴板编码无效。", error); }
                catch (DecoderFallbackException error) { throw new InvalidDataException("HTML 剪贴板片段的字节边界无效。", error); }
            }
            if (FindMarkers(html) is { } markers) return markers;
            throw new InvalidDataException("HTML 剪贴板缺少有效的片段边界。");
        }
        return FindMarkers(html) ?? html;
    }

    private static int ReadOffset(ReadOnlySpan<char> header, string name)
    {
        foreach (var range in header.Split('\n'))
        {
            var line = header[range].Trim();
            if (line.StartsWith(name, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(line[name.Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int offset))
                return offset;
        }
        return -1;
    }

    private static string? FindMarkers(string html)
    {
        const string first = "<!--StartFragment", last = "<!--EndFragment";
        int start = html.IndexOf(first, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return null;
        int body = html.IndexOf("-->", start + first.Length, StringComparison.Ordinal);
        if (body < 0 || !html.AsSpan(start + first.Length, body - start - first.Length).Trim().IsEmpty) return null;
        int end = html.IndexOf(last, body + 3, StringComparison.OrdinalIgnoreCase);
        return end >= body + 3 ? html[(body + 3)..end] : null;
    }

    private static int AfterRawElement(string html, int position, string name, out int contentEnd)
    {
        string token = "</" + name;
        while (position < html.Length)
        {
            int match = html.IndexOf(token, position, StringComparison.OrdinalIgnoreCase);
            if (match < 0) break;
            position = match + token.Length;
            if (position < html.Length && (Space(html[position]) || html[position] == '>'))
            {
                contentEnd = match;
                int end = html.IndexOf('>', position);
                return end < 0 ? html.Length : end + 1;
            }
        }
        contentEnd = html.Length;
        return html.Length;
    }

    private static bool NameChar(char value) => char.IsAsciiLetterOrDigit(value) || value is '-' or ':' or '_';
    internal static bool Space(char value) => value is ' ' or '\r' or '\n' or '\t' or '\f';
    private static void SkipSpace(string html, ref int position)
    {
        while (position < html.Length && Space(html[position])) position++;
    }
}

internal sealed class HtmlDocumentMetadata
{
    internal List<string> StyleSheets { get; } = [];
    internal bool FromWord { get; set; }
    internal bool HasCustomBase { get; set; }
}

internal sealed class HtmlNode(string name, Dictionary<string, string>? attributes = null, string? text = null)
{
    internal string Name { get; } = name;
    internal string? Text { get; } = text;
    internal List<HtmlNode> Children { get; } = [];
    internal string? Attribute(string name) => attributes?.GetValueOrDefault(name);
}
