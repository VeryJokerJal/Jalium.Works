using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    private sealed class PageSizeTools : Bindable
    {
        private const double PointsPerCentimeter = 72d / 2.54;
        private const int CustomPreset = 2;
        private static readonly PresentationPageSize[] PresetSizes = [new(960, 540), new(720, 540)];
        private readonly PowerPointEditor _owner;
        private PresentationPageSize _source;
        private PresentationPageSize _reference;
        private Slide? _slide;
        private bool _open;
        private int _presetIndex = CustomPreset;
        private PresentationResizeMode _mode;
        private string _widthText = "", _heightText = "", _message = "";
        private Slide? _preview;
        private PresentationPageSize _previewSize = new(960, 540);

        internal PageSizeTools(PowerPointEditor owner)
        {
            _owner = owner;
            Toggle = new(ToggleForm, () => owner.CurrentSlide is not null);
            Cancel = new(Close);
            Swap = new(SwapDimensions, () => owner.CanEdit && TryReadDraft(out _));
            SetMode = new(SetResizeMode, _ => owner.CanEdit);
            Apply = new(ApplySize, () => owner.CanEdit && HasChange);
        }

        public ImmutableArray<string> PresetNames { get; } = ["宽屏 · 16:9", "标准 · 4:3", "自定义"];
        public bool IsOpen => _open;
        public Visibility PanelVisibility => UiState.Visible(_open);
        public bool CanEdit => _owner.CanEdit;
        public bool IsReadOnly => !CanEdit;
        public WorksCommand Toggle { get; }
        public WorksCommand Cancel { get; }
        public WorksCommand Swap { get; }
        public WorksCommand SetMode { get; }
        public WorksCommand Apply { get; }

        public int PresetIndex
        {
            get => _presetIndex;
            set
            {
                if (value is < 0 or > CustomPreset || !Set(ref _presetIndex, value) || value == CustomPreset) return;
                LoadDraft(PresetSizes[value]);
            }
        }

        public string WidthText { get => _widthText; set { if (Set(ref _widthText, value)) DraftChanged(); } }
        public string HeightText { get => _heightText; set { if (Set(ref _heightText, value)) DraftChanged(); } }
        public bool FitsContent => _mode == PresentationResizeMode.Fit;
        public bool FillsPage => _mode == PresentationResizeMode.Fill;
        public bool KeepsPositions => _mode == PresentationResizeMode.CanvasOnly;
        public string Message => _message;
        public Visibility MessageVisibility => UiState.Visible(_message.Length != 0);
        public Slide? Preview => _preview;
        public double SceneWidth => _previewSize.Width;
        public double SceneHeight => _previewSize.Height;
        public double PreviewWidth => Math.Max(1, _previewSize.Width * PreviewScale);
        public double PreviewHeight => Math.Max(1, _previewSize.Height * PreviewScale);
        public RasterImageStore Images => _owner._images;
        public IReadOnlyDictionary<Guid, SlideVisualAsset>? VisualAssets => _owner._document?.VisualAssets;

        private double PreviewScale => Math.Min(150 / _previewSize.Width, 83 / _previewSize.Height);
        private bool HasChange => TryReadDraft(out var size) && size != _source;

        internal void Refresh(PresentationDocument deck, Slide slide)
        {
            var size = new PresentationPageSize(deck.Width, deck.Height);
            _slide = slide;
            if (_source != size)
            {
                _source = size;
                if (_open) LoadDraft(size);
            }
            else if (_open) UpdatePreview();
            Notify(nameof(CanEdit));
            Notify(nameof(IsReadOnly));
            Toggle.Requery();
            Swap.Requery();
            SetMode.Requery();
            Apply.Requery();
        }

        internal void Close()
        {
            if (!_open) return;
            _open = false;
            _preview = null;
            Notify(nameof(IsOpen));
            Notify(nameof(PanelVisibility));
            Notify(nameof(Preview));
        }

        private void ToggleForm()
        {
            if (_open) { Close(); return; }
            if (_owner.CurrentSlide is null) return;
            _owner._tools.Protection.Close();
            _open = true;
            _mode = PresentationResizeMode.Fit;
            LoadDraft(_source);
            Notify(nameof(IsOpen));
            Notify(nameof(PanelVisibility));
            NotifyModes();
        }

        private void SetResizeMode(object? value)
        {
            if (value is not string name || !Enum.TryParse<PresentationResizeMode>(name, out var mode) || !Enum.IsDefined(mode) || _mode == mode) return;
            _mode = mode;
            NotifyModes();
            DraftChanged();
        }

        private void SwapDimensions()
        {
            if (TryReadDraft(out var size)) LoadDraft(new(size.Height, size.Width));
        }

        private void LoadDraft(PresentationPageSize size)
        {
            _reference = size;
            Set(ref _widthText, Format(size.Width), nameof(WidthText));
            Set(ref _heightText, Format(size.Height), nameof(HeightText));
            DraftChanged();
        }

        private void DraftChanged()
        {
            bool valid = TryReadDraft(out var size);
            int preset = valid ? Array.IndexOf(PresetSizes, size) : -1;
            Set(ref _presetIndex, preset < 0 ? CustomPreset : preset, nameof(PresetIndex));
            SetMessage(valid ? "" : "宽度和高度须在 2.54 至 142.24 厘米之间。");
            UpdatePreview();
            Swap.Requery();
            Apply.Requery();
        }

        private bool TryReadDraft(out PresentationPageSize size)
        {
            size = new(ReadPoints(_widthText, _reference.Width), ReadPoints(_heightText, _reference.Height));
            if (!size.IsValid) return false;
            size = size.Normalize();
            return true;
        }

        private void UpdatePreview()
        {
            if (!_open || _slide is null) return;
            _preview = _slide;
            _previewSize = _source;
            if (TryReadDraft(out var size) && size != _source)
            {
                try
                {
                    var transform = SlidePageTransform.Create(_source, size, _mode);
                    _previewSize = size;
                    if (!transform.IsIdentity)
                        _preview = _slide with
                        {
                            Objects = _slide.Objects.Select(transform.Resize).ToImmutableArray(),
                            InheritedArtwork = _slide.InheritedArtwork.Select(transform.Resize).ToImmutableArray()
                        };
                }
                catch (InvalidDataException error) { SetMessage(error.Message); }
            }
            Notify(nameof(Preview));
            Notify(nameof(SceneWidth));
            Notify(nameof(SceneHeight));
            Notify(nameof(PreviewWidth));
            Notify(nameof(PreviewHeight));
            Notify(nameof(VisualAssets));
        }

        private void ApplySize()
        {
            if (!TryReadDraft(out var size) || !_owner.TryCommitInput()) return;
            if (_owner.Execute(new SetPresentationPageSize(size.Width, size.Height, _mode))) Close();
            else SetMessage("无法应用此尺寸。请检查缩放方式或页面上的对象。");
        }

        private void SetMessage(string value)
        {
            if (Set(ref _message, value, nameof(Message))) Notify(nameof(MessageVisibility));
        }

        private void NotifyModes()
        {
            Notify(nameof(FitsContent));
            Notify(nameof(FillsPage));
            Notify(nameof(KeepsPositions));
        }

        private static string Format(double points) => (points / PointsPerCentimeter).ToString("0.####", CultureInfo.CurrentCulture);

        private static double ReadPoints(string input, double exact)
        {
            if (input == Format(exact)) return exact;
            const NumberStyles numeric = NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite | NumberStyles.AllowDecimalPoint;
            return double.TryParse(input, numeric, CultureInfo.CurrentCulture, out double centimeters) ||
                double.TryParse(input, numeric, CultureInfo.InvariantCulture, out centimeters) ? centimeters * PointsPerCentimeter : double.NaN;
        }
    }
}
