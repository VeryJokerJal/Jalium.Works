using System.Globalization;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    private sealed class ListMarkerFields(Action? changed = null) : Bindable
    {
        private const string TextValue = "随正文";
        private static readonly string[] SchemeLabels = Enum.GetValues<SlideNumberingScheme>().Select(scheme => scheme switch
        {
            SlideNumberingScheme.SimplifiedChinesePeriod or SlideNumberingScheme.SimplifiedChinesePlain =>
                $"简体中文  {SlideNumbering.Format(1, scheme)}",
            SlideNumberingScheme.TraditionalChinesePeriod or SlideNumberingScheme.TraditionalChinesePlain =>
                $"繁体中文  {SlideNumbering.Format(1, scheme)}",
            SlideNumberingScheme.JapaneseDoubleBytePeriod or SlideNumberingScheme.JapaneseKoreanPeriod or SlideNumberingScheme.JapaneseKoreanPlain =>
                $"日文 / 韩文  {SlideNumbering.Format(1, scheme)}",
            SlideNumberingScheme.ArabicAlphabetMinus => "阿拉伯字母  أ-",
            SlideNumberingScheme.ArabicAbjadMinus => "阿拉伯传统字母  أ-",
            _ => $"{SlideNumbering.Format(1, scheme)}   {SlideNumbering.Format(2, scheme)}"
        }).ToArray();
        private static readonly string[] LevelLabels = Enumerable.Range(1, 9).Select(level => $"第 {level} 级").ToArray();

        private SlideBulletAppearance? _loaded;
        private bool _loading, _readOnly;
        private int _scheme, _level;
        private string _character = "•", _start = "", _color = "", _size = "", _font = "";

        public string[] Schemes => SchemeLabels;
        public string[] Levels => LevelLabels;
        public bool IsReadOnly { get => _readOnly; private set => Set(ref _readOnly, value); }
        public int Scheme { get => _scheme; set => Edit(ref _scheme, value); }
        public int Level { get => _level; set => Edit(ref _level, value); }
        public string Character { get => _character; set => Edit(ref _character, value ?? ""); }
        public string Start { get => _start; set => Edit(ref _start, value ?? ""); }
        public string Color { get => _color; set => Edit(ref _color, value ?? ""); }
        public string Size { get => _size; set => Edit(ref _size, value ?? ""); }
        public string Font { get => _font; set => Edit(ref _font, value ?? ""); }

        internal void Load(SlideParagraphBullet? bullet, SlideBulletAppearance? appearance, int level, bool readOnly)
        {
            _loading = true;
            _loaded = appearance;
            IsReadOnly = readOnly;
            Scheme = (int)(bullet?.Numbering ?? SlideNumberingScheme.ArabicPeriod);
            Level = level;
            Character = bullet?.Character ?? "•";
            Start = bullet?.StartAt?.ToString(CultureInfo.CurrentCulture) ?? "";
            Color = ColorText(appearance?.Color);
            Size = SizeText(appearance?.Size);
            Font = FontText(appearance?.Font);
            _loading = false;
        }

        internal SlideParagraphBullet ReadBullet(SlideBulletKind kind)
        {
            if ((uint)Scheme >= SchemeLabels.Length || (uint)Level >= LevelLabels.Length)
                throw new InvalidDataException("请选择有效的编号样式和列表级别。");
            if (kind == SlideBulletKind.None) return new(kind);
            if (kind == SlideBulletKind.Character)
            {
                string character = Character;
                if (character.Length > 16 || character.Any(char.IsControl))
                    throw new InvalidDataException("项目符号字符最多可输入 16 个字符。");
                return new(kind, character.Length == 0 ? "•" : character);
            }
            int? start = null;
            if (Start.Trim().Length != 0)
            {
                if (!int.TryParse(Start, NumberStyles.Integer, CultureInfo.CurrentCulture, out int parsed) || parsed is < 1 or > 32_767)
                    throw new InvalidDataException("起始编号必须在 1–32767 之间。");
                start = parsed;
            }
            return new(kind, StartAt: start) { Numbering = (SlideNumberingScheme)Scheme };
        }

        internal SlideBulletAppearance? ReadAppearance()
        {
            string color = Color.Trim(), size = Size.Trim(), font = Font.Trim();
            var paint = color == ColorText(_loaded?.Color) ? _loaded?.Color : color.Length == 0 ? null :
                color == TextValue ? new SlideBulletColor() : new(new(color.StartsWith('#') ? color.ToUpperInvariant() : color,
                    FromTheme: !color.StartsWith('#')));
            var width = size == SizeText(_loaded?.Size) ? _loaded?.Size : ParseSize(size);
            var family = font == FontText(_loaded?.Font) ? _loaded?.Font : font.Length == 0 ? null :
                new SlideBulletFont(font == TextValue ? null : font);
            var result = new SlideBulletAppearance(paint, width, family);
            result.Validate();
            return result == SlideBulletAppearance.Empty ? null : result;
        }

        private static SlideBulletSize? ParseSize(string value)
        {
            if (value.Length == 0) return null;
            if (value == TextValue) return new();
            bool relative = value.EndsWith('%');
            if (!InspectorNumber(relative ? value[..^1].Trim() : value, out double size))
                throw new InvalidDataException("输入项目符号的磅值、百分比或「随正文」。");
            return relative ? new(Ratio: size / 100) : new(Points: size);
        }

        private static string ColorText(SlideBulletColor? value) => value is null ? "" : value.Paint?.Value ?? TextValue;
        private static string FontText(SlideBulletFont? value) => value is null ? "" : value.Family ?? TextValue;
        private static string SizeText(SlideBulletSize? value) => value is null ? "" :
            value.Points?.ToString("G", CultureInfo.CurrentCulture) ??
            (value.Ratio is { } ratio ? (100 * ratio).ToString("G", CultureInfo.CurrentCulture) + "%" : TextValue);

        private void Edit<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
        {
            if (Set(ref field, value, name) && !_loading) changed?.Invoke();
        }
    }
}
