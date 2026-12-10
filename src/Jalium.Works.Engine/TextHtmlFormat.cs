using System.Collections.Immutable;
using System.Text;

namespace Jalium.Works.Engine;

internal static partial class TextHtmlFormat
{
    internal const int MaximumCharacters = 48 * 1024 * 1024;
    internal const int MaximumImageBytes = 32 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static bool Matches(ReadOnlySpan<byte> bytes)
    {
        var data = bytes[..Math.Min(8192, bytes.Length)];
        string prefix = data.StartsWith(Encoding.Unicode.Preamble) ? Encoding.Unicode.GetString(data[..(data.Length & ~1)]) :
            data.StartsWith(Encoding.BigEndianUnicode.Preamble) ? Encoding.BigEndianUnicode.GetString(data[..(data.Length & ~1)]) :
            Encoding.Latin1.GetString(data.StartsWith(Encoding.UTF8.Preamble) ? data[3..] : data);
        var content = prefix.AsSpan().TrimStart('\uFEFF').TrimStart();
        while (content.StartsWith("<!--", StringComparison.Ordinal) || content.StartsWith("<?xml ", StringComparison.OrdinalIgnoreCase))
        {
            string delimiter = content[1] == '!' ? "-->" : "?>";
            int end = content.IndexOf(delimiter, StringComparison.Ordinal);
            if (end < 0) return false;
            content = content[(end + delimiter.Length)..].TrimStart();
        }
        if (content.StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase))
            return HasName(content[9..].TrimStart(), "html");
        if (content.Length < 2 || content[0] != '<') return false;
        foreach (var name in new[] { "html", "head", "title", "meta", "body", "style", "main", "article", "section", "p", "div",
            "h1", "h2", "h3", "h4", "h5", "h6", "table", "ol", "ul", "blockquote", "pre", "span", "img", "strong", "a" })
            if (HasName(content[1..], name)) return true;
        return false;

        static bool HasName(ReadOnlySpan<char> input, string name) => input.StartsWith(name, StringComparison.OrdinalIgnoreCase) &&
            input.Length > name.Length && (TextHtmlMarkup.Space(input[name.Length]) || input[name.Length] is '>' or '/');
    }

    internal static (TextDocument Document, ImmutableArray<CompatibilityNotice> Notices) Read(byte[] bytes, string identity,
        string? localPath, CancellationToken token)
    {
        string decoded = Decode(bytes, out bool legacyDefault);
        if (decoded.IndexOf('\0') >= 0) throw new InvalidDataException("HTML 文件的文字编码无效。");
        var metadata = new HtmlDocumentMetadata();
        var root = TextHtmlMarkup.Read(decoded, out bool styleLoss, out bool unsupported, metadata, token);
        var css = TextHtmlCss.Read(metadata.StyleSheets, ref styleLoss);
        var document = new HtmlDocumentInput(identity, metadata.HasCustomBase ? null : localPath, css, metadata.FromWord, token);
        var projected = new TextHtmlProjection(styleLoss, unsupported, document).Project(root);
        var notices = projected.Notices;
        if (legacyDefault) notices = notices.Add(new("HTML-ENCODING", "HTML", CompatibilityImpact.Limited,
            "文件缺少编码声明，已按 Windows-1252 解码。保存 HTML 时采用 UTF-8。"));
        return (document.Build(projected), notices);
    }

    private static string Decode(ReadOnlySpan<byte> bytes, out bool legacyDefault)
    {
        legacyDefault = false;
        try
        {
            if (bytes.StartsWith(Encoding.UTF8.Preamble)) return StrictUtf8.GetString(bytes[3..]);
            if (bytes.StartsWith(Encoding.Unicode.Preamble)) return new UnicodeEncoding(false, true, true).GetString(bytes[2..]);
            if (bytes.StartsWith(Encoding.BigEndianUnicode.Preamble)) return new UnicodeEncoding(true, true, true).GetString(bytes[2..]);
            if (DeclaredCharset(bytes) is { } charset)
            {
                charset = charset.ToLowerInvariant();
                if (charset is "utf-8" or "utf8") return StrictUtf8.GetString(bytes);
                charset = charset switch
                {
                    "iso-8859-1" or "latin1" or "us-ascii" => "windows-1252",
                    "gb2312" or "gbk" or "x-gbk" or "gb_2312-80" => "gb18030",
                    _ => charset
                };
                var declared = CodePagesEncodingProvider.Instance.GetEncoding(charset);
                if (declared is null) throw new NotSupportedException($"HTML 声明的字符编码「{charset}」不受支持。");
                var strict = (Encoding)declared.Clone();
                strict.DecoderFallback = charset == "gb18030" ? new HtmlGbEuroFallback() : DecoderFallback.ExceptionFallback;
                return strict.GetString(bytes);
            }
            try { return StrictUtf8.GetString(bytes); }
            catch (DecoderFallbackException)
            {
                legacyDefault = true;
                return CodePagesEncodingProvider.Instance.GetEncoding(1252)!.GetString(bytes);
            }
        }
        catch (DecoderFallbackException error) { throw new InvalidDataException("HTML 文件的文字字节与声明编码不符。", error); }
    }

    // The web decoder accepts a standalone 0x80 as U+20AC, which the .NET GB18030 decoder rejects.
    private sealed class HtmlGbEuroFallback : DecoderFallback
    {
        public override int MaxCharCount => 1;
        public override DecoderFallbackBuffer CreateFallbackBuffer() => new Buffer();

        private sealed class Buffer : DecoderFallbackBuffer
        {
            private bool _available, _read;
            public override int Remaining => _available ? 1 : 0;

            public override bool Fallback(byte[] bytesUnknown, int index)
            {
                if (_available || bytesUnknown is not [0x80])
                    throw new DecoderFallbackException("HTML 的 GB18030 字节序列无效。", bytesUnknown, index);
                _available = true;
                _read = false;
                return true;
            }

            public override char GetNextChar()
            {
                if (!_available) return '\0';
                _available = false;
                _read = true;
                return '\u20AC';
            }

            public override bool MovePrevious()
            {
                if (!_read || _available) return false;
                _available = true;
                _read = false;
                return true;
            }

            public override void Reset() { _available = _read = false; base.Reset(); }
        }
    }

    private static string? DeclaredCharset(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<char> prefix = Encoding.Latin1.GetString(bytes[..Math.Min(8192, bytes.Length)]);
        while (prefix.IndexOf("<meta", StringComparison.OrdinalIgnoreCase) is >= 0 and var start)
        {
            prefix = prefix[(start + 5)..];
            if (prefix.IndexOf('>') is not (>= 0 and var end)) break;
            var tag = prefix[..end];
            prefix = prefix[(end + 1)..];
            if (tag.IsEmpty || !TextHtmlMarkup.Space(tag[0]) || tag.IndexOf("charset", StringComparison.OrdinalIgnoreCase) is not (>= 0 and var charset)) continue;
            var declaration = tag[(charset + 7)..].TrimStart();
            if (declaration.IsEmpty || declaration[0] != '=') continue;
            declaration = declaration[1..].TrimStart().TrimStart('"').TrimStart('\'');
            int length = 0;
            while (length < declaration.Length && (char.IsAsciiLetterOrDigit(declaration[length]) || declaration[length] is '-' or '_')) length++;
            if (length is > 0 and <= 64) return declaration[..length].ToString();
        }
        return null;
    }

    internal static bool CanUseExternalLink(string target)
    {
        if (!TextNavigation.ValidTarget(TextLinkKind.External, target, null, null)) return false;
        if (TextNavigation.TryBrowserAddress(target, out _)) return true;
        if (target.StartsWith("//", StringComparison.Ordinal) || target.StartsWith('\\') || target.Contains('\\')) return false;
        if (Uri.TryCreate(target, UriKind.Absolute, out var absolute)) return absolute.IsFile && !absolute.IsUnc;
        return Uri.TryCreate(target, UriKind.Relative, out _) && target.AsSpan(0, target.IndexOfAny(['/', '#', '?']) is >= 0 and var end
            ? end : target.Length).IndexOf(':') < 0;
    }
}

internal sealed class HtmlDocumentInput(string identity, string? path, TextHtmlCss css, bool fromWord, CancellationToken token)
{
    private readonly Dictionary<string, string> _anchorNames = new(StringComparer.Ordinal);
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _emitted = new(StringComparer.Ordinal);
    private readonly List<TextTable> _nested = [];
    private readonly Dictionary<(int Level, TextListFormat Format, string Pattern), TextListStyle> _listStyles = [];
    private readonly List<TextListInstance> _lists = [];
    private int _ordinal;

    internal TextHtmlCss Css { get; } = css;
    internal bool FromWord { get; } = fromWord;
    internal CancellationToken Token { get; } = token;
    internal string? Background { get; set; }
    internal Guid Id(string kind) => StableIds.From(identity, $"{kind}:{++_ordinal}");

    internal string? Anchor(string? original) => Name(original) is { } name && _emitted.Add(name) ? name : null;

    internal string? Link(string original)
    {
        if (original.StartsWith('#'))
            return Name(Uri.UnescapeDataString(original[1..])) is { } name ? "#" + name : null;
        if (!TextHtmlFormat.CanUseExternalLink(original)) return null;
        if (path is not null && !Uri.TryCreate(original, UriKind.Absolute, out _) &&
            Uri.TryCreate(new Uri(path), original, out var resolved) && resolved.IsFile && !resolved.IsUnc)
            return resolved.AbsoluteUri;
        return original;
    }

    private string? Name(string? original)
    {
        if (original is not { Length: > 0 and <= 1024 } || original.Any(char.IsControl)) return null;
        if (_anchorNames.TryGetValue(original, out string? found)) return found;
        if (_anchorNames.Count == TextNavigation.MaximumBookmarkCount) return null;
        string sample = TextNavigation.IsBookmarkName(original) ? original :
            "Html_" + new string(original.Take(32).Select(character => char.IsLetterOrDigit(character) ? character : '_').ToArray());
        string candidate = sample;
        for (int duplicate = 2; !_names.Add(candidate); duplicate++)
            candidate = sample[..Math.Min(sample.Length, 34)] + "_" + duplicate.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _anchorNames.Add(original, candidate);
        return candidate;
    }

    internal TextListAssignment NewList(int level, TextListFormat format, string pattern, int start)
    {
        if (_lists.Count == TextNumbering.DefinitionLimit) throw new InvalidDataException("HTML 列表数量超出容量。");
        if (!_listStyles.TryGetValue((level, format, pattern), out var style))
        {
            style = new(Id("list-style"), [new(level, format, pattern, TextIndent: 32 + 18 * level, HangingIndent: 24)]);
            _listStyles.Add((level, format, pattern), style);
        }
        var instance = new TextListInstance(Id("list"), style.Id, start == 1 ? [] : [new(level, start)]);
        _lists.Add(instance);
        return new(instance.Id, level);
    }

    internal void AddNested(TextTable table)
    {
        if (_nested.Count >= TextTableHierarchy.MaximumTables) throw new InvalidDataException("HTML 表格数量超出容量。");
        _nested.Add(table);
    }

    internal RasterAsset? ReadImage(string? source, out bool animated)
    {
        animated = false;
        if (path is null || source is not { Length: > 0 and <= 4096 } || source.IndexOfAny(['?', '#', ':']) >= 0 ||
            Path.IsPathRooted(source)) return null;
        Token.ThrowIfCancellationRequested();
        string decoded = Uri.UnescapeDataString(source).Replace('\\', '/');
        var components = decoded.Split('/');
        if (components.Any(component => component.Length == 0 || component == ".." ||
            OperatingSystem.IsWindows() && component != "." && (component.EndsWith(' ') || component.EndsWith('.')) ||
            component.Any(character => character == ':' || char.IsControl(character))))
            return null;
        if (Path.GetExtension(decoded).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg" or ".gif")) return null;
        try
        {
            string root = Path.GetDirectoryName(path)!;
            string full = Path.GetFullPath(Path.Combine(root, decoded));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!full.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, comparison))
                return null;
            if (File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint)) return null;
            string current = root;
            foreach (var component in components)
            {
                current = Path.Combine(current, component);
                if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint)) return null;
            }
            using var input = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length is <= 0 or > RasterAsset.MaximumImageBytes) return null;
            byte[] bytes = GC.AllocateUninitializedArray<byte>((int)input.Length);
            input.ReadExactly(bytes);
            Token.ThrowIfCancellationRequested();
            return RasterGifFrame.Matches(bytes) ? RasterGifFrame.Read(bytes, Token, out animated) : RasterAsset.Read(bytes);
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    internal TextDocument Build(HtmlTextFragment fragment)
    {
        var paragraphs = ImmutableArray.CreateBuilder<TextParagraph>();
        var tables = ImmutableArray.CreateBuilder<TextTable>();
        foreach (var block in fragment.Blocks)
            if (block is HtmlTextParagraph paragraph) paragraphs.Add(paragraph.Paragraph);
            else if (block is HtmlTextTable table)
                tables.Add(table.Table with { AfterParagraphId = paragraphs.Count == 0 ? null : paragraphs[^1].Id });
        if (paragraphs.Count == 0) paragraphs.Add(new(Id("paragraph"), [new TextRun("")]));
        tables.AddRange(_nested);
        return new(StableIds.From("html", identity), paragraphs.ToImmutable(), new())
        {
            Tables = tables.ToImmutable(), ListStyles = [.. _listStyles.Values], Lists = [.. _lists],
            Assets = fragment.Assets, PageBackgroundColor = Background
        };
    }
}
