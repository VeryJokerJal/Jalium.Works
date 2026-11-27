using System.IO;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed class PageBandTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private readonly WorksheetPageBand?[] _bands = new WorksheetPageBand?[6];
        private int _variant, _generation;
        private bool _expanded, _differentFirst, _differentEven, _alignMargins = true, _scale = true;
        private string _status = "";

        internal PageBandTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(() =>
            {
                if (Set(ref _expanded, !_expanded)) Notify(nameof(Visibility));
            });
            Attach = new(value =>
            {
                if (Slot(value) is { } slot) _ = AttachAsync(slot);
            }, _ => owner.CanEdit);
            Remove = new(value => { if (Slot(value) is { } slot) SetImage(slot, null); },
                value => owner.CanEdit && Slot(value) is { } slot && ImageAt(slot) is not null);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand Attach { get; }
        public WorksCommand Remove { get; }
        public Visibility Visibility => UiState.Visible(_expanded);
        public int Variant
        {
            get => _variant;
            set { if (value is >= 0 and < 6 && Set(ref _variant, value)) ChangedBand(); }
        }
        public bool DifferentFirst { get => _differentFirst; set => Set(ref _differentFirst, value); }
        public bool DifferentEven { get => _differentEven; set => Set(ref _differentEven, value); }
        public bool AlignMargins { get => _alignMargins; set => Set(ref _alignMargins, value); }
        public bool Scale { get => _scale; set => Set(ref _scale, value); }
        public string Left { get => Current.Left; set => WriteBand(Current with { Left = value }); }
        public string Center { get => Current.Center; set => WriteBand(Current with { Center = value }); }
        public string Right { get => Current.Right; set => WriteBand(Current with { Right = value }); }
        public string LeftImageLabel => Current.LeftImage is null ? "插图" : "更换";
        public string CenterImageLabel => Current.CenterImage is null ? "插图" : "更换";
        public string RightImageLabel => Current.RightImage is null ? "插图" : "更换";
        public Visibility LeftImageVisibility => UiState.Visible(Current.LeftImage is not null);
        public Visibility CenterImageVisibility => UiState.Visible(Current.CenterImage is not null);
        public Visibility RightImageVisibility => UiState.Visible(Current.RightImage is not null);
        public string Status { get => _status; private set => Set(ref _status, value); }

        private WorksheetPageBand Current => _bands[_variant] ?? new();

        internal void Load(WorksheetPageBands? bands)
        {
            _generation++;
            _bands[0] = bands?.Header;
            _bands[1] = bands?.Footer;
            _bands[2] = bands?.EvenHeader;
            _bands[3] = bands?.EvenFooter;
            _bands[4] = bands?.FirstHeader;
            _bands[5] = bands?.FirstFooter;
            DifferentFirst = bands?.DifferentFirst == true;
            DifferentEven = bands?.DifferentOddEven == true;
            AlignMargins = bands?.AlignWithMargins ?? true;
            Scale = bands?.ScaleWithDocument ?? true;
            Status = "";
            ChangedBand();
        }

        internal WorksheetPageBands? Build()
        {
            var bands = new WorksheetPageBands
            {
                Header = _bands[0], Footer = _bands[1], EvenHeader = _bands[2], EvenFooter = _bands[3],
                FirstHeader = _bands[4], FirstFooter = _bands[5], DifferentFirst = DifferentFirst,
                DifferentOddEven = DifferentEven, AlignWithMargins = AlignMargins, ScaleWithDocument = Scale
            };
            return bands == new WorksheetPageBands() ? null : bands;
        }

        private void WriteBand(WorksheetPageBand band)
        {
            if (band == Current) return;
            _bands[_variant] = band;
            ChangedBand();
        }

        private void ChangedBand()
        {
            Notify(nameof(Left)); Notify(nameof(Center)); Notify(nameof(Right));
            Notify(nameof(LeftImageLabel)); Notify(nameof(CenterImageLabel)); Notify(nameof(RightImageLabel));
            Notify(nameof(LeftImageVisibility)); Notify(nameof(CenterImageVisibility)); Notify(nameof(RightImageVisibility));
            Attach.Requery();
            Remove.Requery();
        }

        private async Task AttachAsync(int slot)
        {
            if (Window.GetWindow(_owner) is not { } window || _owner.Session is not { } session) return;
            int generation = _generation, variant = Variant;
            var picker = new Microsoft.Win32.OpenFileDialog { Title = "选择页眉页脚图片", Filter = "PNG 和 JPEG|*.png;*.jpg;*.jpeg" };
            if (picker.ShowDialog(window) != true) return;
            try
            {
                var asset = await RasterAsset.OpenAsync(picker.FileName);
                if (_generation != generation || Variant != variant || _owner.Session != session || !_owner.CanEdit) return;
                double scale = Math.Min(.75, Math.Min(110d / asset.PixelWidth, 24d / asset.PixelHeight));
                SetImage(slot, new WorksheetPageBandImage(asset, Math.Max(1, asset.PixelWidth * scale), Math.Max(1, asset.PixelHeight * scale)));
                Status = Path.GetFileName(picker.FileName);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
            {
                if (_generation == generation) Status = "无法打开图片。请选择有效的 PNG 或 JPEG。";
            }
        }

        private WorksheetPageBandImage? ImageAt(int slot) => slot switch { 0 => Current.LeftImage, 1 => Current.CenterImage, _ => Current.RightImage };

        private void SetImage(int slot, WorksheetPageBandImage? image)
        {
            var current = Current;
            WriteBand(slot switch
            {
                0 => current with { Left = Code(current.Left), LeftImage = image },
                1 => current with { Center = Code(current.Center), CenterImage = image },
                _ => current with { Right = Code(current.Right), RightImage = image }
            });
            if (image is null) Status = "已移除此位置的图片。";

            string Code(string source) => image is null ? WorksheetPageBandCodes.WithoutPictures(source) :
                WorksheetPageBandCodes.HasPicture(source) ? source : source + "&G";
        }

        private static int? Slot(object? value) => (value as string) switch { "0" => 0, "1" => 1, "2" => 2, _ => null };
    }
}
