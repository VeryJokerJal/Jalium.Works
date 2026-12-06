using System.Collections.Immutable;
using System.Text;

namespace Jalium.Works.Engine;

internal static partial class RichTextFormat
{
    private sealed partial class Reader
    {
        private readonly Dictionary<int, TextListStyle> _listStyles = [];
        private readonly Dictionary<Guid, TextListStyle> _listStylesById = [];
        private readonly Dictionary<int, TextListInstance> _lists = [];
        private readonly List<TextPictureBullet?> _listPictures = [];

        private void ReadLists(Group? table, Group? overrides)
        {
            ReadListPictures(table?.Find("listpicture"));
            foreach (var item in table?.Groups.Where(group => group.Destination == "list") ?? [])
            {
                if (item.Value("listid") is not { } number || _listStyles.ContainsKey(number)) continue;
                if (_listStyles.Count >= TextNumbering.DefinitionLimit) throw Invalid("编号定义数量");
                var levels = item.Groups.Where(group => group.Destination == "listlevel").Take(TextNumbering.LevelLimit)
                    .Select((level, index) => ReadLevel(level, index)).OfType<TextListLevel>().ToImmutableArray();
                if (levels.IsEmpty || item.Groups.Count(group => group.Destination == "listlevel") > TextNumbering.LevelLimit) continue;
                var name = item.Find("listname") is { } listName ? Plain(listName, CharacterState.Empty, limit: 512).Trim().TrimEnd(';') : "";
                var definition = new TextListStyle(_identities.Get("list-style:" + _listStyles.Count), levels,
                    name.Length is > 0 and <= 253 ? name : null);
                _listStyles.Add(number, definition);
                _listStylesById.Add(definition.Id, definition);
            }
            foreach (var item in overrides?.Groups.Where(group => group.Destination == "listoverride") ?? [])
            {
                if (item.Value("ls") is not { } index || item.Value("listid") is not { } style ||
                    !_listStyles.TryGetValue(style, out var defined) || _lists.ContainsKey(index)) continue;
                if (_lists.Count >= TextNumbering.DefinitionLimit) throw Invalid("编号实例数量");
                var changes = ImmutableArray.CreateBuilder<TextListLevelOverride>();
                int levelIndex = 0;
                foreach (var change in item.Groups.Where(group => group.Destination == "lfolevel").Take(TextNumbering.LevelLimit))
                {
                    var level = change.Find("listlevel");
                    int? start = change.Value("levelstartat") ??
                        (change.Has("listoverridestartat") ? level?.Value("levelstartat") : null);
                    var modified = level is null ? null : ReadLevel(level, levelIndex);
                    if (start is >= 0 and <= TextNumbering.StartLimit || modified is not null)
                        changes.Add(new(levelIndex, start is >= 0 and <= TextNumbering.StartLimit ? start : null, modified));
                    else if (change.Has("listoverridestartat") || level is not null)
                        Loss("RTF-LIST-OVERRIDE", "编号", "部分编号覆盖规则需要原件保留。");
                    levelIndex++;
                }
                _lists.Add(index, new(_identities.Get("list:" + _lists.Count), defined.Id, changes.ToImmutable()));
            }
        }

        private void ReadListPictures(Group? group)
        {
            foreach (var item in group?.Groups ?? [])
            {
                token.ThrowIfCancellationRequested();
                if (item.Destination is not ("shppict" or "pict")) continue;
                if (_listPictures.Count >= TextNumbering.DefinitionLimit) throw Invalid("图片项目符号数量");
                var source = item.Destination == "pict" ? item : item.Find("pict");
                var picture = source is null ? null : ReadRasterPicture(source, CharacterState.Empty, "列表图片");
                _listPictures.Add(picture is { } image ? new TextPictureBullet(image.Asset.Id, image.Width, image.Height,
                    image.Description is { Length: > 0 and <= 1024 } text && !text.Any(char.IsControl) ? text : null) : null);
            }
        }

        private TextListLevel? ReadLevel(Group level, int index)
        {
            var format = FromListCode(level.Value("levelnfc") ?? level.Value("levelnfcn") ?? 0);
            TextPictureBullet? picture = null;
            if (level.Value("levelpicture") is { } reference)
            {
                if (reference >= 0 && reference < _listPictures.Count) picture = _listPictures[reference];
                if (picture is null) Loss("RTF-LIST-PICTURE", "编号", "找不到可用的列表图片，使用文字项目符号。");
                format = TextListFormat.Bullet;
            }
            if (format is null) return null;
            var font = level.Value("f");
            string raw = level.Find("leveltext") is { } text ? Plain(text, CharacterState.Empty with { Font = font }, limit: 512) : "";
            string pattern;
            if (raw.Length >= 2 && raw[0] <= raw.Length - 1)
            {
                int length = raw[0];
                var builder = new StringBuilder(length + 8);
                for (int i = 1; i <= length; i++)
                {
                    char part = raw[i];
                    if (part < TextNumbering.LevelLimit && format != TextListFormat.Bullet)
                        builder.Append('%').Append(part + 1);
                    else builder.Append(part);
                }
                pattern = builder.ToString().Replace("\uf0b7", "•", StringComparison.Ordinal);
            }
            else pattern = format == TextListFormat.Bullet ? "•" : format == TextListFormat.None ? "" : $"%{index + 1}.";
            var properties = Properties(level, false);
            var layout = properties.ParagraphLayout;
            var left = layout?.LeftIndent ?? 36;
            var hanging = -(Math.Min(0, layout?.FirstLineIndent ?? -18));
            var start = Math.Clamp(level.Value("levelstartat") ?? 1, 0, TextNumbering.StartLimit);
            var result = new TextListLevel(index, format.Value, pattern, start, level.Has("levelnorestart") ? -1 : null,
                left, hanging, (level.Value("levelfollow") ?? 0) switch
                {
                    1 => TextListSuffix.Space, 2 => TextListSuffix.None, _ => TextListSuffix.Tab
                }, (level.Value("leveljc") ?? level.Value("leveljcn") ?? 0) switch
                {
                    1 => TextListAlignment.Center, 2 => TextListAlignment.Right, _ => TextListAlignment.Left
                }, font is { } fontId ? _fonts.GetValueOrDefault(fontId)?.Family : null,
                ParagraphStyleId: level.Value("s") is { } style ? _paragraphStyles.GetValueOrDefault(style)?.Id : null,
                UseLegalNumbers: level.Has("levellegal"))
            {
                Layout = layout?.IsValidForNumberingLevel == true ? layout : null,
                ParagraphAlignment = properties.Alignment,
                PictureBullet = picture
            };
            return TextNumbering.Valid(result) ? result : null;
        }

        private TextListAssignment? AssignList(ParagraphState state)
        {
            if (state.List is not { } identity) return null;
            if (_lists.TryGetValue(identity, out var assigned))
            {
                var definition = _listStylesById.GetValueOrDefault(assigned.StyleId);
                if (definition?.Levels.Any(level => level.Level == state.Level) == true ||
                    assigned.Overrides.Any(level => level.Level == state.Level && level.Definition is not null))
                    return new TextListAssignment(assigned.Id, state.Level);
            }
            Loss("RTF-LIST", "编号", "无法映射的编号按源文件的显示标记读取。");
            return null;
        }

        private ImmutableArray<TextListStyle> ListStyles() => _listStyles.Values.ToImmutableArray();
        private ImmutableArray<TextListInstance> Lists() => _lists.Values.ToImmutableArray();
    }

    private static TextListFormat? FromListCode(int number) => number switch
    {
        0 => TextListFormat.Decimal, 1 => TextListFormat.UpperRoman, 2 => TextListFormat.LowerRoman,
        3 => TextListFormat.UpperLetter, 4 => TextListFormat.LowerLetter, 22 => TextListFormat.DecimalZero,
        23 => TextListFormat.Bullet, 255 => TextListFormat.None, _ => null
    };

    private static int ListCode(TextListFormat format) => format switch
    {
        TextListFormat.UpperRoman => 1, TextListFormat.LowerRoman => 2, TextListFormat.UpperLetter => 3,
        TextListFormat.LowerLetter => 4, TextListFormat.DecimalZero => 22, TextListFormat.Bullet => 23,
        TextListFormat.None => 255, _ => 0
    };
}
