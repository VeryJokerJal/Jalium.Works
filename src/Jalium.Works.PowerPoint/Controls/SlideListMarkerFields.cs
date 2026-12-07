using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Media.Imaging;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    private sealed class ListMarkerFields : Bindable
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
        private readonly PowerPointEditor _owner;
        private readonly Func<bool> _canChoose;
        private readonly Action<string> _report;
        private readonly Action? _changed;
        private readonly RasterImageStore _preview = new();
        private SlidePictureBullet? _picture;
        private BitmapSource? _thumbnail;
        private bool _choosing;
        private int _loadVersion;
        private bool _loading, _readOnly;
        private int _scheme, _level;
        private string _pictureLabel = "";
        private string _character = "•", _start = "", _color = "", _size = "", _font = "";

        internal ListMarkerFields(PowerPointEditor owner, Func<bool> canChoose, Action<string> report, Action? changed = null)
        {
            _owner = owner;
            _canChoose = canChoose;
            _report = report;
            _changed = changed;
            ChoosePicture = new(() => _ = ChoosePictureAsync(), () => !_choosing && _canChoose());
        }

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
        public WorksCommand ChoosePicture { get; }
        public BitmapSource? Thumbnail
        {
            get => _thumbnail;
            private set { if (Set(ref _thumbnail, value)) Notify(nameof(PictureGlyphVisibility)); }
        }
        public Visibility PictureGlyphVisibility => UiState.Visible(Thumbnail is null);
        public string PictureLabel { get => _pictureLabel; private set => Set(ref _pictureLabel, value); }
        public string PictureAction => _picture is null ? "选择图片" : "更换图片";
        internal RasterAsset? DraftAsset { get; private set; }

        internal void Load(SlideParagraphBullet? bullet, SlideBulletAppearance? appearance, int level, bool readOnly)
        {
            _loading = true;
            _loadVersion++;
            _loaded = appearance;
            IsReadOnly = readOnly;
            Scheme = (int)(bullet?.Numbering ?? SlideNumberingScheme.ArabicPeriod);
            Level = level;
            Character = bullet?.Character ?? "•";
            Start = bullet?.StartAt?.ToString(CultureInfo.CurrentCulture) ?? "";
            Color = ColorText(appearance?.Color);
            Size = SizeText(appearance?.Size);
            Font = FontText(appearance?.Font);
            DraftAsset = null;
            _picture = bullet?.PictureBullet;
            var image = _picture is { } marker ? _owner._document?.Assets.GetValueOrDefault(marker.AssetId) : null;
            ShowPicture(image, image is null ? "PNG 或 JPEG" : $"{image.PixelWidth} × {image.PixelHeight} 像素");
            _loading = false;
            ChoosePicture.Requery();
        }

        private async Task ChoosePictureAsync()
        {
            if (!_canChoose() || Window.GetWindow(_owner) is not { } window) return;
            int version = _loadVersion;
            _choosing = true;
            ChoosePicture.Requery();
            try
            {
                var picker = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "选择项目符号图片", Filter = "图片（PNG、JPEG）|*.png;*.jpg;*.jpeg"
                };
                if (picker.ShowDialog(window) != true) return;
                var asset = await RasterAsset.OpenAsync(picker.FileName);
                if (_loadVersion != version || !_canChoose()) return;
                DraftAsset = asset;
                _picture = SlidePictureBullet.FromAsset(asset);
                ShowPicture(asset, Path.GetFileName(picker.FileName));
                _changed?.Invoke();
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
            {
                _report(error.Message);
            }
            finally
            {
                _choosing = false;
                ChoosePicture.Requery();
            }
        }

        private void ShowPicture(RasterAsset? asset, string label)
        {
            Thumbnail = null;
            var assets = ImmutableDictionary<Guid, RasterAsset>.Empty;
            _preview.Update(asset is null ? assets : assets.Add(asset.Id, asset));
            if (asset is not null) Thumbnail = _preview.Get(asset.Id);
            PictureLabel = label;
            Notify(nameof(PictureAction));
        }

        internal SlideParagraphBullet ReadBullet(SlideBulletKind kind)
        {
            if ((uint)Scheme >= SchemeLabels.Length || (uint)Level >= LevelLabels.Length)
                throw new InvalidDataException("请选择有效的编号样式和列表级别。");
            if (kind == SlideBulletKind.None) return new(kind);
            if (kind == SlideBulletKind.Picture)
                return new(kind) { PictureBullet = _picture ?? throw new InvalidDataException("请选择项目符号图片。") };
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

        internal SlideBulletAppearance? ReadAppearance(bool picture = false)
        {
            string color = Color.Trim(), size = Size.Trim(), font = Font.Trim();
            var paint = color == ColorText(_loaded?.Color) ? _loaded?.Color : color.Length == 0 ? null :
                color == TextValue ? new SlideBulletColor() : new(new(color.StartsWith('#') ? color.ToUpperInvariant() : color,
                    FromTheme: !color.StartsWith('#')));
            var width = size == SizeText(_loaded?.Size) ? _loaded?.Size : ParseSize(size);
            var family = font == FontText(_loaded?.Font) ? _loaded?.Font : font.Length == 0 ? null :
                new SlideBulletFont(font == TextValue ? null : font);
            var result = new SlideBulletAppearance(picture ? _loaded?.Color : paint, width, picture ? _loaded?.Font : family);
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
            if (Set(ref field, value, name) && !_loading) _changed?.Invoke();
        }
    }
}
