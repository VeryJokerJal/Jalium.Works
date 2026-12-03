using System.Buffers;
using System.Collections.Immutable;
using System.Text;
using System.Xml;

namespace Jalium.Works.Engine;

internal static partial class RichTextFormat
{
    private sealed partial class Reader
    {
        private readonly Dictionary<string, BookmarkPosition> _bookmarkStarts = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<(string Name, BookmarkPosition Start, BookmarkPosition End)> _bookmarks = [];
        private readonly HashSet<string> _bookmarkNames = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<Guid> _bookmarkParagraphIds = [];
        private int _fieldIndex;

        private void ReadField(Group group, State state, int descriptorDepth)
        {
            string code = group.Find("fldinst") is { } control ? Plain(control, state.Character).Trim() : "";
            var result = group.Find("fldrslt");
            if (result is null) return;
            MoveToParagraph(state);
            var paragraph = _current;
            int start = paragraph.Length, fields = paragraph.Fields.Count;
            Visit(result, state, descriptorDepth);
            if (!ReferenceEquals(paragraph, _current))
            {
                Loss("RTF-FIELD", "正文", "跨段落的域仅保留其显示内容。");
                return;
            }
            int length = paragraph.Length - start;
            var tokens = FieldTokens(code);
            if (tokens.FirstOrDefault()?.Equals("HYPERLINK", StringComparison.OrdinalIgnoreCase) == true)
            {
                string? address = null, tip = null, anchor = null;
                for (int i = 1; i < tokens.Count; i++)
                {
                    if (tokens[i] == "\\l" && i + 1 < tokens.Count) anchor = tokens[++i];
                    else if (tokens[i] == "\\o" && i + 1 < tokens.Count) tip = tokens[++i];
                    else if (!tokens[i].StartsWith('\\')) address ??= tokens[i];
                }
                var kind = address is null ? TextLinkKind.Bookmark : TextLinkKind.External;
                string? destination = address ?? anchor;
                if (destination is not null && length > 0 && paragraph.Links.Count < TextNavigation.MaximumPerParagraph &&
                    TextNavigation.ValidTarget(kind, destination, address is null ? null : anchor, tip))
                    paragraph.Links.Add(new(_identities.Get("link:" + _linkIndex++), start, length, kind, destination,
                        tip, address is null ? null : anchor));
                else Loss("RTF-LINK", "超链接", "无法映射的链接保留显示文字。");
                return;
            }
            if (fields == paragraph.Fields.Count && SafeFieldCode(code) && fields < TextFields.MaximumPerParagraph)
                paragraph.Fields.Add(new(_identities.Get("field:" + _fieldIndex++), start, length,
                    new(code, group.Has("fldlock"), group.Has("flddirty"))));
            else Loss("RTF-FIELD", "正文", "未映射的域只保留其显示内容。");
        }

        private void ReadBookmark(Group group, State state, bool start)
        {
            if (start && _bookmarkNames.Count >= TextNavigation.MaximumBookmarkCount)
                throw Invalid("书签数量");
            string name = Plain(group, state.Character, limit: 512).Trim();
            if (!TextNavigation.IsBookmarkName(name))
            {
                Loss("RTF-BOOKMARK", "书签", "此书签名称无法映射。");
                return;
            }
            MoveToParagraph(state);
            _current.HasBookmark = true;
            var point = new BookmarkPosition(_current, _current.Length);
            if (start)
            {
                if (_bookmarkNames.Add(name)) _bookmarkStarts.Add(name, point);
                else
                    Loss("RTF-BOOKMARK", name, "重名的书签需要原件保留。");
            }
            else if (_bookmarkStarts.Remove(name, out var previous)) _bookmarks.Add((name, previous, point));
            else Loss("RTF-BOOKMARK", name, "此书签缺少起始位置。");
        }

        private void SealBookmarks()
        {
            foreach (var (name, start) in _bookmarkStarts)
            {
                _bookmarks.Add((name, start, start));
                Loss("RTF-BOOKMARK", name, "缺少结束位置的书签按单点书签读取。");
            }
            if (_bookmarks.Count == 0) return;
            var group = _bookmarks.Where(item => item.Start.Paragraph.Id != Guid.Empty && item.End.Paragraph.Id != Guid.Empty)
                .Select(item =>
                {
                    int begin = item.Start.Offset + item.Start.Paragraph.MarkerLength;
                    int end = item.End.Offset + item.End.Paragraph.MarkerLength;
                    bool same = ReferenceEquals(item.Start.Paragraph, item.End.Paragraph);
                    return (item.Start.Paragraph.Id, Bookmark: new ParagraphBookmark(_identities.Get(BookmarkKey(item.Name)),
                        item.Name, begin, same ? Math.Max(0, end - begin) : 0)
                    {
                        End = same ? null : new TextRangePoint(item.End.Paragraph.Id, end)
                    });
                }).ToLookup(item => item.Id, item => item.Bookmark);
            for (int i = 0; i < _body.Count; i++) _body[i] = Add(_body[i]);
            for (int i = 0; i < _tables.Count; i++)
                _tables[i] = _tables[i] with
                {
                    Rows = [.. _tables[i].Rows.Select(row => row with
                        { Cells = [.. row.Cells.Select(cell => cell with { Paragraphs = [.. cell.Paragraphs.Select(Add)] })] })]
                };
            TextParagraph Add(TextParagraph paragraph) => paragraph with
                { Bookmarks = group[paragraph.Id].OrderBy(item => item.Start).ToImmutableArray() };
        }

        private bool AppendPicture(Group group, State state)
        {
            RasterFormat? format = group.Has("pngblip") ? RasterFormat.Png : group.Has("jpegblip") ? RasterFormat.Jpeg : null;
            if (format is null)
            {
                Loss("RTF-PICTURE", "正文图片", "图元文件或其他图像格式需要原件保留。");
                return false;
            }
            var data = new ArrayBufferWriter<byte>();
            int high = -1;
            foreach (var item in group.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (item.Kind == TokenKind.Binary)
                {
                    if (high != -1 || data.WrittenCount + item.Bytes.Length > RasterAsset.MaximumImageBytes) throw Invalid("图片字节");
                    item.Bytes.Span.CopyTo(data.GetSpan(item.Bytes.Length));
                    data.Advance(item.Bytes.Length);
                }
                else if (item.Kind == TokenKind.Text)
                    foreach (byte character in item.Bytes.Span)
                    {
                        if (character is 9 or 10 or 13 or 32) continue;
                        int digit = HexDigit(character);
                        if (digit < 0) throw Invalid("图片十六进制数据");
                        if (high < 0) high = digit;
                        else
                        {
                            if (data.WrittenCount == RasterAsset.MaximumImageBytes) throw Invalid("图片字节");
                            data.GetSpan(1)[0] = (byte)(high * 16 + digit);
                            data.Advance(1);
                            high = -1;
                        }
                    }
            }
            if (high != -1) throw Invalid("图片十六进制数据");
            var asset = RasterAsset.Read(data.WrittenSpan);
            if (asset.Format != format) throw Invalid("图片媒体类型");
            if (_assets.TryAdd(asset.Id, asset) && (_assetBytes += asset.Bytes.Length) > RasterAsset.MaximumTotalBytes) throw Invalid("图片总大小");
            if (_pictureIndex >= TextPictures.MaximumPictures) throw Invalid("图片数量");
            double width = Size("picwgoal", "picscalex", asset.PixelWidth);
            double height = Size("pichgoal", "picscaley", asset.PixelHeight);
            string description = "";
            if (group.Find("picprop") is { } properties)
                foreach (var property in properties.Groups.Where(item => item.Destination == "sp"))
                    if (property.Find("sn") is { } key && Plain(key, state.Character).Trim() == "wzDescription" && property.Find("sv") is { } value)
                        description = Plain(value, state.Character, limit: 4096);
            if (group.Entries.Any(item => item.Word is "piccropl" or "piccropr" or "piccropt" or "piccropb" && item.Number is not (null or 0)))
                Loss("RTF-PICTURE", "正文图片", "图片的裁剪参数需要原件保留。");
            MoveToParagraph(state);
            _current.Add(new TextPicture(_identities.Get("picture:" + _pictureIndex++), asset.Id, width, height,
                AlternateText: description));
            return true;

            double Size(string goal, string scale, int pixels) =>
                Math.Clamp((group.Value(goal) is > 0 and var extent ? Points(extent) : pixels * .75) *
                    Math.Clamp(group.Value(scale) ?? 100, 1, 10_000) / 100, .05, 14_400);
        }

        private readonly record struct BookmarkPosition(ParagraphContent Paragraph, int Offset);
    }

    private static bool SafeFieldCode(string code)
    {
        try { XmlConvert.VerifyXmlChars(code); }
        catch (XmlException) { return false; }
        string? operation = FieldTokens(code).FirstOrDefault()?.ToUpperInvariant();
        return operation is "PAGE" or "NUMPAGES" or "REF" or "PAGEREF" or "SEQ";
    }

    private static List<string> FieldTokens(string code)
    {
        var tokens = new List<string>();
        for (int index = 0; index < code.Length;)
        {
            while (index < code.Length && char.IsWhiteSpace(code[index])) index++;
            if (index >= code.Length) break;
            bool quoted = code[index] == '"';
            if (quoted) index++;
            var value = new StringBuilder();
            while (index < code.Length)
            {
                char current = code[index];
                if (quoted && current == '"' || !quoted && char.IsWhiteSpace(current)) break;
                if (quoted && current == '\\' && index + 1 < code.Length && code[index + 1] is '"' or '\\')
                    current = code[++index];
                value.Append(current);
                index++;
            }
            if (quoted && index < code.Length) index++;
            tokens.Add(value.ToString());
        }
        return tokens;
    }
}
