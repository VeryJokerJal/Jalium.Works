using System.Text;

namespace Jalium.Works.Engine;

internal sealed class TextHtmlCss
{
    private readonly Rule[] _rules;

    private TextHtmlCss(List<Rule> rules) => _rules = rules.OrderBy(rule => rule.Specificity).ToArray();

    internal static TextHtmlCss Read(IEnumerable<string> sheets, ref bool incomplete)
    {
        const int maximumRules = 512;
        List<Rule> rules = [];
        foreach (string source in sheets)
        {
            string sheet = RemoveComments(source);
            int cursor = 0;
            while (cursor < sheet.Length)
            {
                while (cursor < sheet.Length && char.IsWhiteSpace(sheet[cursor])) cursor++;
                if (cursor == sheet.Length) break;
                int open = sheet.IndexOf('{', cursor);
                if (sheet[cursor] == '@')
                {
                    incomplete = true;
                    int semicolon = sheet.IndexOf(';', cursor);
                    if (semicolon >= 0 && (open < 0 || semicolon < open))
                    {
                        cursor = semicolon + 1;
                        continue;
                    }
                }
                int close = open < 0 ? -1 : FindClose(sheet, open);
                if (close < 0)
                {
                    incomplete = true;
                    break;
                }
                if (sheet[cursor] != '@')
                {
                    string declarations = sheet[(open + 1)..close];
                    if (declarations.Length > 8192)
                    {
                        incomplete = true;
                        cursor = close + 1;
                        continue;
                    }
                    foreach (var selector in sheet[cursor..open].Split(','))
                    {
                        if (rules.Count == maximumRules)
                        {
                            incomplete = true;
                            return new(rules);
                        }
                        if (Rule.Parse(selector.Trim(), declarations) is { } rule) rules.Add(rule);
                        else incomplete = true;
                    }
                }
                cursor = close + 1;
            }
        }
        return new(rules);
    }

    internal string? ForNode(HtmlNode node, ref bool incomplete)
    {
        const int maximumEffectiveStyle = 32_768;
        string? inline = node.Attribute("style");
        if (inline?.Length > maximumEffectiveStyle)
        {
            incomplete = true;
            inline = null;
        }
        if (_rules.Length == 0) return inline;
        var classes = node.Attribute("class")?.Split([' ', '\t', '\r', '\n', '\f'], StringSplitOptions.RemoveEmptyEntries);
        var id = node.Attribute("id");
        StringBuilder? declarations = null;
        foreach (var rule in _rules)
        {
            if ((rule.Tag is null || rule.Tag == node.Name) && (rule.Id is null || rule.Id == id) &&
                (rule.Class is null || classes?.Contains(rule.Class, StringComparer.Ordinal) == true))
            {
                if ((declarations?.Length ?? 0) + rule.Declarations.Length + (inline?.Length ?? 0) + 1 > maximumEffectiveStyle)
                {
                    incomplete = true;
                    continue;
                }
                (declarations ??= new()).Append(rule.Declarations).Append(';');
            }
        }
        return declarations is null ? inline : declarations.Append(inline).ToString();
    }

    private static string RemoveComments(string source)
    {
        source = source.Trim();
        if (source.StartsWith("<!--", StringComparison.Ordinal) && source.EndsWith("-->", StringComparison.Ordinal))
            source = source[4..^3];
        var first = source.IndexOf("/*", StringComparison.Ordinal);
        if (first < 0) return source;
        var result = new StringBuilder(source.Length);
        int cursor = 0;
        while (first >= 0)
        {
            result.Append(source, cursor, first - cursor).Append(' ');
            int end = source.IndexOf("*/", first + 2, StringComparison.Ordinal);
            if (end < 0) return result.ToString();
            cursor = end + 2;
            first = source.IndexOf("/*", cursor, StringComparison.Ordinal);
        }
        return result.Append(source, cursor, source.Length - cursor).ToString();
    }

    private static int FindClose(string sheet, int open)
    {
        char quote = '\0';
        int depth = 1;
        for (int index = open + 1; index < sheet.Length; index++)
        {
            char c = sheet[index];
            if (c == '\\') { index++; continue; }
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                continue;
            }
            if (c is '"' or '\'') quote = c;
            else if (c == '{') depth++;
            else if (c == '}' && --depth == 0) return index;
        }
        return -1;
    }

    private sealed record Rule(string? Tag, string? Id, string? Class, string Declarations)
    {
        internal int Specificity => (Id is null ? 0 : 100) + (Class is null ? 0 : 10) + (Tag is null ? 0 : 1);

        internal static Rule? Parse(string selector, string declarations)
        {
            if (selector.Length is < 1 or > 160) return null;
            string? tag = null, id = null, @class = null;
            int cursor = 0;
            if (selector[0] == '*') cursor++;
            else if (char.IsAsciiLetter(selector[0])) tag = Name().ToLowerInvariant();
            while (cursor < selector.Length)
            {
                char prefix = selector[cursor++];
                var part = Name();
                if (part.Length == 0) return null;
                if (prefix == '.' && @class is null) @class = part;
                else if (prefix == '#' && id is null) id = part;
                else return null;
            }
            if (tag is null && id is null && @class is null && selector != "*") return null;
            return new(tag, id, @class, declarations);

            string Name()
            {
                int start = cursor;
                while (cursor < selector.Length && (char.IsAsciiLetterOrDigit(selector[cursor]) || selector[cursor] is '-' or '_'))
                    cursor++;
                return selector[start..cursor];
            }
        }
    }
}
