using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Desktop;

[TemplatePart(Name = "PART_PngFields", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_PngResolution", Type = typeof(TextBox))]
internal sealed class PngExportSetup : Control
{
    private readonly Form _form;
    private FrameworkElement? _fields;
    private TextBox? _resolution;

    static PngExportSetup() => DefaultStyleKeyProperty.OverrideMetadata(typeof(PngExportSetup),
        new FrameworkPropertyMetadata(typeof(PngExportSetup)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(Form))]
    internal PngExportSetup(long revision, PngPageOptions initial, double pageWidth, double pageHeight)
    {
        ArgumentNullException.ThrowIfNull(initial);
        if (!double.IsFinite(pageWidth) || pageWidth <= 0) throw new ArgumentOutOfRangeException(nameof(pageWidth));
        if (!double.IsFinite(pageHeight) || pageHeight <= 0) throw new ArgumentOutOfRangeException(nameof(pageHeight));
        _form = new(revision, initial, pageWidth, pageHeight, () => OptionsChanged?.Invoke(this, EventArgs.Empty));
    }

    internal event EventHandler? OptionsChanged;

    public override void OnApplyTemplate()
    {
        _fields?.ClearValue(DataContextProperty);
        base.OnApplyTemplate();
        _fields = GetTemplateChild("PART_PngFields") as FrameworkElement;
        _resolution = GetTemplateChild("PART_PngResolution") as TextBox;
        if (_fields is not null) _fields.DataContext = _form;
    }

    internal void FocusResolution()
    {
        ApplyTemplate();
        if (_resolution is not { } resolution) return;
        resolution.Focus();
        resolution.SelectAll();
    }

    internal bool TryPrepare([NotNullWhen(true)] out PngPageOptions? options)
    {
        options = _form.Options;
        return options is not null;
    }

    internal void ShowPreflightError(string? error) => _form.ShowPreflightError(error);

    private sealed class Form : Bindable
    {
        private readonly CultureInfo _culture = CultureInfo.CurrentCulture;
        private readonly long _revision;
        private readonly PngPageOptions _initial;
        private readonly double _pageWidth, _pageHeight, _diagramScale;
        private readonly Action _optionsChanged;
        private string _resolution, _left, _top, _right, _bottom;
        private int _backgroundIndex;
        private bool _crop;
        private LogicalBounds? _region;
        private PngPageReceipt? _receipt;
        private string? _inputError, _preflightError;
        private string _status = "";
        private bool _hasError;

        internal Form(long revision, PngPageOptions initial, double pageWidth, double pageHeight, Action optionsChanged)
        {
            _revision = revision;
            _initial = initial;
            _pageWidth = pageWidth;
            _pageHeight = pageHeight;
            _diagramScale = Math.Min(136 / pageWidth, 150 / pageHeight);
            _optionsChanged = optionsChanged;
            _resolution = Format(initial.Dpi);
            _backgroundIndex = Enum.IsDefined(initial.Background) ? (int)initial.Background : (int)PngBackground.Document;
            _crop = initial.Clip is not null;
            _left = Format(initial.Clip?.X ?? 0);
            _top = Format(initial.Clip?.Y ?? 0);
            _right = Format(initial.Clip is { } clipX ? Math.Max(0, pageWidth - clipX.X - clipX.Width) : 0);
            _bottom = Format(initial.Clip is { } clipY ? Math.Max(0, pageHeight - clipY.Y - clipY.Height) : 0);
            PageLabel = $"第 {initial.PageNumber.ToString("N0", _culture)} 页";
            const double millimetersPerPoint = 25.4 / 72;
            PaperLabel = string.Format(_culture, "{0:0.##} × {1:0.##} mm", pageWidth * millimetersPerPoint, pageHeight * millimetersPerPoint);
            ResetCrop = new(ResetInsets);
            Refresh();
        }

        internal PngPageOptions? Options { get; private set; }
        public string PageLabel { get; }
        public string PaperLabel { get; }
        public double DiagramWidth => _pageWidth * _diagramScale;
        public double DiagramHeight => _pageHeight * _diagramScale;
        public double SelectionLeft => (_region?.X ?? 0) * _diagramScale;
        public double SelectionTop => (_region?.Y ?? 0) * _diagramScale;
        public double SelectionWidth => (_region?.Width ?? 0) * _diagramScale;
        public double SelectionHeight => (_region?.Height ?? 0) * _diagramScale;
        public Visibility SelectionVisibility => UiState.Visible(_region is not null);

        public IReadOnlyList<string> BackgroundChoices { get; } = ["页面原色", "白色", "透明"];
        public string Resolution { get => _resolution; set => SetDraft(ref _resolution, value); }
        public string Left { get => _left; set => SetDraft(ref _left, value); }
        public string Top { get => _top; set => SetDraft(ref _top, value); }
        public string Right { get => _right; set => SetDraft(ref _right, value); }
        public string Bottom { get => _bottom; set => SetDraft(ref _bottom, value); }
        public WorksCommand ResetCrop { get; }
        public Visibility CropVisibility => UiState.Visible(_crop);
        public string Status { get => _status; private set => Set(ref _status, value); }
        public bool HasError { get => _hasError; private set => Set(ref _hasError, value); }

        public int BackgroundIndex
        {
            get => _backgroundIndex;
            set
            {
                if ((uint)value < BackgroundChoices.Count && Set(ref _backgroundIndex, value)) DraftChanged();
            }
        }

        public bool FullPageSelected
        {
            get => !_crop;
            set { if (value) SelectCrop(false); }
        }

        public bool CropSelected
        {
            get => _crop;
            set { if (value) SelectCrop(true); }
        }

        internal void ShowPreflightError(string? error)
        {
            _preflightError = string.IsNullOrWhiteSpace(error) ? null : error;
            UpdateStatus();
        }

        private void SetDraft(ref string storage, string? value, [CallerMemberName] string? property = null)
        {
            if (Set(ref storage, value ?? "", property)) DraftChanged();
        }

        private void SelectCrop(bool selected)
        {
            if (!Set(ref _crop, selected, nameof(CropSelected))) return;
            Notify(nameof(FullPageSelected));
            Notify(nameof(CropVisibility));
            DraftChanged();
        }

        private void ResetInsets()
        {
            Set(ref _left, "0", nameof(Left));
            Set(ref _top, "0", nameof(Top));
            Set(ref _right, "0", nameof(Right));
            Set(ref _bottom, "0", nameof(Bottom));
            DraftChanged();
        }

        private void DraftChanged()
        {
            _preflightError = null;
            Refresh();
            _optionsChanged();
        }

        private void Refresh()
        {
            _region = ReadRegion(out var cropError);
            Options = null;
            _receipt = null;
            if (!TryNumber(_resolution, out var dpi) || dpi is < 36 or > 600)
                _inputError = "分辨率须在 36 至 600 DPI 之间。";
            else if (cropError is not null)
                _inputError = cropError;
            else
            {
                _inputError = null;
                var options = _initial with { Dpi = dpi, Background = (PngBackground)_backgroundIndex, Clip = _crop ? _region : null };
                try
                {
                    PngPageWriter.ValidateOptions(options);
                    var receipt = PngPageWriter.Prepare(_revision, options, _pageWidth, _pageHeight);
                    PngPageWriter.ValidateRasterGrid(receipt);
                    _receipt = receipt;
                    Options = options;
                }
                catch (Exception error) when (error is ArgumentException or InvalidDataException)
                {
                    _inputError = error.Message;
                }
            }

            Notify(nameof(SelectionLeft));
            Notify(nameof(SelectionTop));
            Notify(nameof(SelectionWidth));
            Notify(nameof(SelectionHeight));
            Notify(nameof(SelectionVisibility));
            UpdateStatus();
        }

        private LogicalBounds? ReadRegion(out string? error)
        {
            error = null;
            if (!_crop) return new(0, 0, _pageWidth, _pageHeight);
            if (!TryNumber(_left, out double left) || !TryNumber(_top, out double top) ||
                !TryNumber(_right, out double right) || !TryNumber(_bottom, out double bottom) ||
                left < 0 || top < 0 || right < 0 || bottom < 0)
            {
                error = "裁剪边距须为零或正数。";
                return null;
            }

            double width = _pageWidth - left - right;
            double height = _pageHeight - top - bottom;
            if (width <= 0 || height <= 0)
            {
                error = "左右边距须小于纸宽，上下边距须小于纸高。";
                return null;
            }
            return new(left, top, width, height);
        }

        private void UpdateStatus()
        {
            string? error = _inputError ?? _preflightError;
            HasError = error is not null;
            Status = error ?? (_receipt is { } image
                ? string.Format(_culture, "{0:N0} × {1:N0} 像素 · {2}", image.PixelWidth, image.PixelHeight, image.ColorSpace)
                : "");
        }

        private bool TryNumber(string text, out double value) =>
            (double.TryParse(text, NumberStyles.Float, _culture, out value) ||
                double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) && double.IsFinite(value);

        private string Format(double value) => value.ToString("G", _culture);
    }
}
