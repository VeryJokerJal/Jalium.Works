namespace Jalium.Works.Engine;

internal static partial class RichTextFormat
{
    private sealed partial class Writer
    {
        private void WriteInlines(TextParagraph paragraph)
        {
            var ranges = paragraph.Links.Select(link => new InlineRange(link.Start, link.Start + link.Length, link, null))
                .Concat(paragraph.Fields.Where(field => CanWriteField(field, paragraph.Links))
                    .Select(field => new InlineRange(field.Start, field.Start + field.Length, null, field)))
                .OrderBy(range => range.Start).ThenByDescending(range => range.End).ToArray();
            var starts = paragraph.Bookmarks.OrderBy(bookmark => bookmark.Start).ToArray();
            var ends = _bookmarkEnds[paragraph.Id].Where(item => item.Bookmark.Length > 0 || item.Bookmark.End is not null)
                .OrderBy(item => item.Offset).ToArray();
            var active = new Stack<InlineRange>(2);
            var inherited = _resolver.ForParagraph(paragraph);
            int offset = 0, nextRange = 0, nextStart = 0, nextEnd = 0;
            foreach (var run in paragraph.Runs)
            {
                Boundary();
                if (run.Picture is { } picture)
                {
                    WritePicture(picture);
                    continue;
                }
                if (run.ContentControl?.Picture is { } controlPicture)
                {
                    WritePicture(controlPicture);
                    offset += run.Text.Length;
                    continue;
                }
                int start = offset, end = start + run.Text.Length;
                while (offset < end)
                {
                    Boundary();
                    int limit = end;
                    if (nextRange < ranges.Length) limit = Math.Min(limit, ranges[nextRange].Start);
                    if (nextStart < starts.Length) limit = Math.Min(limit, starts[nextStart].Start);
                    if (nextEnd < ends.Length) limit = Math.Min(limit, ends[nextEnd].Offset);
                    if (active.TryPeek(out var current)) limit = Math.Min(limit, current.End);
                    string? replacement = run.ContentControl?.DisplayText() ??
                        (run.Equation is { } equation ? LinearMath.Format(equation.Expression) : null);
                    _output.Append('{');
                    var format = run.Format;
                    if (format.ThemeColor is not null || format.Fonts is not null)
                    {
                        var resolved = _resolver.EffectiveRun(format, inherited);
                        format = format with { Color = format.Color ?? resolved.Color, Font = format.Font ?? resolved.Font };
                    }
                    WriteFormat(format);
                    if (replacement is not null) Text(_output, replacement);
                    else Text(_output, run.Text.AsSpan(offset - start, limit - offset));
                    _output.Append('}');
                    offset = limit;
                    CheckSize();
                }
            }
            Boundary();

            void Boundary()
            {
                while (active.TryPeek(out var range) && range.End <= offset)
                {
                    _output.Append("}}");
                    active.Pop();
                }
                while (nextEnd < ends.Length && ends[nextEnd].Offset <= offset)
                    Bookmark("bkmkend", ends[nextEnd++].Bookmark.Name);
                while (nextStart < starts.Length && starts[nextStart].Start <= offset)
                {
                    var bookmark = starts[nextStart++];
                    Identity(BookmarkKey(bookmark.Name), bookmark.Id);
                    Bookmark("bkmkstart", bookmark.Name);
                    if (bookmark.TableColumns is not null || bookmark.End is null && bookmark.Length == 0) Bookmark("bkmkend", bookmark.Name);
                }
                while (nextRange < ranges.Length && ranges[nextRange].Start <= offset)
                {
                    var item = ranges[nextRange++];
                    if (item.Link is { } link)
                    {
                        Identity("link:" + _linkIndex++, link.Id);
                        BeginField(HyperlinkCode(link));
                    }
                    else if (item.Field is { } field)
                    {
                        Identity("field:" + _fieldIndex++, field.Id);
                        BeginField(field.Definition.Code, field.Definition.Locked, field.Definition.Dirty);
                    }
                    if (item.End <= offset) _output.Append("}}");
                    else active.Push(item);
                }
            }
        }

        private void Bookmark(string command, string name)
        {
            _output.Append(@"{\*");
            Word(_output, command);
            Text(_output, name);
            _output.Append('}');
        }

        private void BeginField(string code, bool locked = false, bool dirty = false)
        {
            _output.Append(@"{\field ");
            if (locked) Word(_output, "fldlock");
            if (dirty) Word(_output, "flddirty");
            _output.Append(@"{\*\fldinst ");
            Text(_output, code);
            _output.Append(@"}{\fldrslt ");
        }

        private void WritePicture(TextPicture picture)
        {
            if (!_document.Assets.TryGetValue(picture.AssetId, out var asset))
            {
                Text(_output, picture.AlternateText.Length == 0 ? "[图片]" : picture.AlternateText);
                return;
            }
            Identity("picture:" + _pictureIndex++, picture.Id);
            WriteRasterPicture(asset, picture.Width, picture.Height, picture.AlternateText);
        }

        private void WriteRasterPicture(RasterAsset asset, double width, double height, string alternateText)
        {
            CheckSize(asset.Bytes.Length * 2L + alternateText.Length * 9L + 200);
            _output.Append(@"{\pict ");
            if (alternateText.Length > 0)
            {
                _output.Append(@"{\*\picprop{\sp{\sn wzDescription}{\sv ");
                Text(_output, alternateText);
                _output.Append("}}}");
            }
            Word(_output, asset.Format == RasterFormat.Png ? "pngblip" : "jpegblip");
            Word(_output, "picw", asset.PixelWidth);
            Word(_output, "pich", asset.PixelHeight);
            Measure("picwgoal", width);
            Measure("pichgoal", height);
            _output.Append(Convert.ToHexString(asset.Bytes.AsSpan())).Append('}');
        }

        private readonly record struct InlineRange(int Start, int End, ParagraphLink? Link, TextField? Field);
    }

    private static bool CanWriteField(TextField field, IEnumerable<ParagraphLink> links) =>
        TextFields.SafeInstruction(field.Definition.Code) && field.Definition.Arguments.IsEmpty && field.ResultFields.IsEmpty &&
        !links.Any(link =>
        {
            int linkEnd = link.Start + link.Length, fieldEnd = field.Start + field.Length;
            return field.Start < link.Start && link.Start < fieldEnd && fieldEnd < linkEnd ||
                link.Start < field.Start && field.Start < linkEnd && linkEnd < fieldEnd;
        });

    private static string HyperlinkCode(ParagraphLink link)
    {
        string target = link.Kind == TextLinkKind.Bookmark ? @"\l " + Quote(link.Target) : Quote(link.Target);
        string? anchor = link.Kind == TextLinkKind.External ? link.TargetAnchor : null;
        return "HYPERLINK " + target + (anchor is null ? "" : @" \l " + Quote(anchor)) +
            (link.ScreenTip is { } tip ? @" \o " + Quote(tip) : "");

        static string Quote(string value) => '"' + value.Replace(@"\", @"\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal) + '"';
    }
}
