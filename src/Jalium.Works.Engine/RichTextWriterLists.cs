namespace Jalium.Works.Engine;

internal static partial class RichTextFormat
{
    private const int MaximumNativeLists = 2_000;

    private sealed partial class Writer
    {
        private readonly Dictionary<TextPictureBullet, int> _listPictures = [];

        private void WriteLists()
        {
            if (_listStyles.Count == 0) return;
            var multilevel = _document.Lists.Where(list => list.Overrides.Any(level => level.Level != 0))
                .Select(list => list.StyleId).ToHashSet();
            var sizes = new Dictionary<Guid, int>();
            var templates = new TextListDefinitions(_document);
            _output.AppendLine(@"{\*\listtable");
            WriteListPictures();
            foreach (var style in _document.ListStyles)
            {
                _token.ThrowIfCancellationRequested();
                int id = _listStyles[style.Id];
                var definitions = templates.ForStyle(style.Id)!;
                int levels = definitions.Skip(1).Any(level => level is not null) || multilevel.Contains(style.Id) ? TextNumbering.LevelLimit : 1;
                sizes.Add(style.Id, levels);
                Identity("list-style:" + (id - 1), style.Id);
                _output.Append(@"{\list ");
                Word(_output, "listtemplateid", id + 10_000);
                if (levels == 1) Word(_output, "listsimple", 1);
                else Word(_output, "listhybrid");
                for (int index = 0; index < levels; index++)
                    WriteListLevel(definitions[index] ?? new(index, TextListFormat.None, ""));
                _output.Append(@"{\listname ");
                if (style.Name is { } name) Text(_output, name);
                _output.Append(";}");
                Word(_output, "listid", id);
                _output.AppendLine("}");
                CheckSize();
            }
            _output.AppendLine("}");
            if (_lists.Count == 0) return;
            _output.AppendLine(@"{\*\listoverridetable");
            foreach (var list in _document.Lists.Take(MaximumNativeLists))
            {
                _token.ThrowIfCancellationRequested();
                int id = _lists[list.Id], count = list.Overrides.IsEmpty ? 0 : sizes[list.StyleId];
                Identity("list:" + (id - 1), list.Id);
                _output.Append(@"{\listoverride ");
                Word(_output, "listid", _listStyles[list.StyleId]);
                Word(_output, "listoverridecount", count);
                Word(_output, "ls", id);
                var overrides = list.Overrides.ToDictionary(item => item.Level);
                for (int level = 0; level < count; level++)
                {
                    _output.Append(@"{\lfolevel ");
                    if (overrides.TryGetValue(level, out var item))
                    {
                        if (item.Start.HasValue) Word(_output, "listoverridestartat");
                        if (item.Definition is { } definition)
                        {
                            Word(_output, "listoverrideformat", count);
                            WriteListLevel(definition with { Start = item.Start ?? definition.Start });
                        }
                        else if (item.Start is { } start) Word(_output, "levelstartat", start);
                    }
                    _output.Append('}');
                }
                _output.AppendLine("}");
                CheckSize();
            }
            _output.AppendLine("}");
        }

        private void WriteListPictures()
        {
            var bullets = TextNumbering.Pictures(_document).Distinct().ToArray();
            if (bullets.Length == 0) return;
            _output.Append(@"{\*\listpicture");
            foreach (var bullet in bullets)
            {
                _token.ThrowIfCancellationRequested();
                _listPictures.Add(bullet, _listPictures.Count);
                _output.Append(@"{\*\shppict");
                WriteRasterPicture(_document.Assets[bullet.AssetId], bullet.Width, bullet.Height, bullet.AlternateText ?? "");
                _output.Append('}');
            }
            _output.AppendLine("}");
        }

        private void WriteListLevel(TextListLevel level)
        {
            _output.Append(@"{\listlevel ");
            Word(_output, "levelnfc", ListCode(level.Format));
            Word(_output, "levelnfcn", ListCode(level.Format));
            Word(_output, "leveljc", (int)level.MarkerAlignment);
            Word(_output, "leveljcn", (int)level.MarkerAlignment);
            Word(_output, "levelfollow", (int)level.Suffix);
            Word(_output, "levelstartat", level.Start);
            if (level.UseLegalNumbers) Word(_output, "levellegal", 1);
            if (level.RestartAfterLevel == -1) Word(_output, "levelnorestart", 1);
            if (level.PictureBullet is { } bullet)
            {
                Word(_output, "levelpicture", _listPictures[bullet]);
                Word(_output, "levelpicturenosize");
            }
            if (level.ParagraphStyleId is { } style && _paragraphStyles.TryGetValue(style, out int id))
                Word(_output, "s", id);
            WriteLevelText(level);
            if (level.MarkerFont is { Length: > 0 } font) Word(_output, "f", Font(font));
            if (level.ParagraphAlignment is { } alignment) Word(_output, AlignmentCode(alignment, level.Layout?.RightToLeft));
            WriteLayout(TextNumbering.LevelLayout(level), null);
            _output.Append('}');
        }

        private void WriteLevelText(TextListLevel level)
        {
            var positions = new List<int>();
            var text = new System.Text.StringBuilder();
            for (int i = 0; i < level.Pattern.Length; i++)
            {
                char ch = level.Pattern[i];
                if (level.Format != TextListFormat.Bullet && ch == '%' && i + 1 < level.Pattern.Length &&
                    level.Pattern[i + 1] is >= '1' and <= '9')
                {
                    positions.Add(text.Length + 1);
                    text.Append((char)(level.Pattern[++i] - '1'));
                }
                else text.Append(ch);
            }
            _output.Append(@"{\leveltext ");
            Hex(text.Length);
            foreach (char item in text.ToString())
            {
                if (item < TextNumbering.LevelLimit) Hex(item);
                else Text(_output, item.ToString());
            }
            _output.Append(@";}{\levelnumbers ");
            foreach (int position in positions) Hex(position);
            _output.Append(";}");

            void Hex(int number) => _output.Append(@"\'").Append(number.ToString("x2", Invariant));
        }
    }
}
