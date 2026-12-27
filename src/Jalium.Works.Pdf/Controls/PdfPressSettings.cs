using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Pdf;

/// <summary>Lookless editor for an sRGB, grayscale or single-ink press proof. It never edits the document.</summary>
public class PdfPressSettings : Control
{
    private readonly Form _form;

    static PdfPressSettings() => DefaultStyleKeyProperty.OverrideMetadata(typeof(PdfPressSettings),
        new FrameworkPropertyMetadata(typeof(PdfPressSettings)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(Form))]
    public PdfPressSettings()
    {
        _form = new(this);
        GotKeyboardFocus += (_, args) =>
        {
            if (args.NewFocus is Control target && target != this)
                Dispatcher.BeginInvoke(() => { if (target.IsKeyboardFocused && target.IsVisible) target.BringIntoView(); });
        };
    }

    public event EventHandler? OptionsChanged;
    public bool CanPrepare => _form.Options is not null && _form.Error.Length == 0;

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_PressSurface") is FrameworkElement surface) surface.DataContext = _form;
    }

    public void Configure(DocumentSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _form.LoadColors(snapshot);
    }

    public bool TryPrepare([NotNullWhen(true)] out PdfPressOptions? options)
    {
        options = CanPrepare ? _form.Options : null;
        return options is not null;
    }

    public void ShowError(string? message)
    {
        _form.ShowError(message);
        Changed();
    }

    private void Changed() => OptionsChanged?.Invoke(this, EventArgs.Empty);

    private sealed class Form : Bindable
    {
        private readonly PdfPressSettings _owner;
        private readonly List<SrgbColor> _colors = [];
        private string _mode = "Rgb", _source = "#000000", _spot = "", _bleed = "0", _dpi = "300";
        private string _cyan = "", _magenta = "", _yellow = "", _black = "", _error = "";
        private bool _convert;
        private SrgbColor _before, _after;

        internal Form(PdfPressSettings owner)
        {
            _owner = owner;
            Mode = new(value =>
            {
                if (value is not string mode || mode is not ("Rgb" or "Gray" or "Spot" or "Process") || mode == _mode) return;
                _mode = mode;
                Refresh();
            });
            Next = new(() =>
            {
                int index = _colors.IndexOf(_before);
                Source = _colors[(index + 1) % _colors.Count].Hex;
            }, () => _colors.Count > 1 || _colors.Count == 1 && _colors[0] != _before);
            ConvertSpot = new(value =>
            {
                if (value is not ("Keep" or "Srgb")) return;
                _convert = value is "Srgb";
                Refresh();
            });
            Refresh();
        }

        internal PdfPressOptions? Options { get; private set; }
        public WorksCommand Mode { get; }
        public WorksCommand Next { get; }
        public WorksCommand ConvertSpot { get; }
        public bool Rgb => _mode == "Rgb";
        public bool Gray => _mode == "Gray";
        public bool Spot => _mode == "Spot";
        public bool Process => _mode == "Process";
        public bool Convert => _convert;
        public bool Keep => !_convert;
        public Visibility SpotVisibility => UiState.Visible(Spot);
        public Visibility ProcessVisibility => UiState.Visible(Process);
        public Visibility SampleVisibility => UiState.Visible(_colors.Count > 0);
        public string Source { get => _source; set { if (Set(ref _source, value)) Refresh(); } }
        public string SpotName { get => _spot; set { if (Set(ref _spot, value)) Refresh(); } }
        public string Bleed { get => _bleed; set { if (Set(ref _bleed, value)) Refresh(); } }
        public string Dpi { get => _dpi; set { if (Set(ref _dpi, value)) Refresh(); } }
        public string Cyan { get => _cyan; set { if (Set(ref _cyan, value)) Refresh(); } }
        public string Magenta { get => _magenta; set { if (Set(ref _magenta, value)) Refresh(); } }
        public string Yellow { get => _yellow; set { if (Set(ref _yellow, value)) Refresh(); } }
        public string Black { get => _black; set { if (Set(ref _black, value)) Refresh(); } }
        public string Error => _error;
        public Visibility ErrorVisibility => UiState.Visible(_error.Length > 0);
        public Visibility DescriptionVisibility => UiState.Visible(_error.Length == 0);
        public Brush SourceBrush => UiState.Brush(_before.Hex);
        public Brush OutputBrush => UiState.Brush(_after.Hex);
        public string OutputHex => Options is null ? "待填写" : _after.Hex;
        public string Comparison => Options is null ? "" : $"ΔE76  {_before.Compare(_after).DeltaE76:0.0}";
        public string SourceLabel => Process || Spot ? "匹配源色" : "取样色";
        public string Description => _mode switch
        {
            "Spot" => _convert ? "匹配的纯色转为 sRGB 替代色，不生成独立印版。" : "匹配的纯色单独分版。屏幕以源色预览，图片和渐变保留 sRGB。",
            "Process" => "仅替换匹配的纯色。下方输入印厂提供的墨量百分比，屏幕色为近似值。",
            "Gray" => "文字、图形和图片按同一灰度规则转换，保留透明度。",
            _ => "嵌入 sRGB 色彩配置。可切换文档中的颜色查看样本。"
        };

        internal void LoadColors(DocumentSnapshot snapshot)
        {
            _colors.Clear();
            _colors.AddRange(DocumentOutput.GetPressColorSamples(snapshot));
            if (_colors.Count != 0)
            {
                _source = _colors[0].Hex;
                Notify(nameof(Source));
            }
            Refresh();
        }

        internal void ShowError(string? message)
        {
            _error = message ?? "";
            Notify(nameof(Error));
            Notify(nameof(ErrorVisibility));
            Notify(nameof(DescriptionVisibility));
        }

        private void Refresh()
        {
            Options = null;
            ShowError(Validate());
            foreach (var name in new[] { nameof(Rgb), nameof(Gray), nameof(Spot), nameof(Process), nameof(SpotVisibility),
                nameof(ProcessVisibility), nameof(SampleVisibility), nameof(Convert), nameof(Keep),
                nameof(SourceBrush), nameof(OutputBrush), nameof(OutputHex), nameof(Comparison), nameof(SourceLabel), nameof(Description) })
                Notify(name);
            Next.Requery();
            _owner.Changed();
        }

        private string? Validate()
        {
            _before = _after = new(226, 232, 229);
            if (!SrgbColor.TryParse(Source, out var input) || input.Alpha != 255)
                return "源色请使用 #RRGGBB 格式。";
            _before = input;
            _after = Gray ? input.Grayscale() : input;
            if (!Number(Bleed, out double bleed) || bleed is < 0 or > 254) return "每边出血须为 0 到 254 毫米。";
            if (!int.TryParse(Dpi, NumberStyles.None, CultureInfo.InvariantCulture, out int dpi) || dpi is < 1 or > 4800)
                return "最低分辨率须为 1 到 4800 的整数。";
            var options = new PdfPressOptions { Bleed = PdfBleed.Millimeters(bleed), Grayscale = Gray, MinimumImageDpi = dpi };
            if (Spot)
            {
                if (string.IsNullOrWhiteSpace(SpotName)) return "请填写印厂使用的专色名称。";
                options = options with
                {
                    Inks = [new(input, SpotName: SpotName.Trim())],
                    SpotPolicy = _convert ? PdfSpotPolicy.ConvertToSrgb : PdfSpotPolicy.KeepSeparation
                };
            }
            else if (Process)
            {
                if (!Coverage(Cyan, out double c) || !Coverage(Magenta, out double m) ||
                    !Coverage(Yellow, out double y) || !Coverage(Black, out double k))
                    return "请分别填写 C、M、Y、K 墨量，范围为 0 到 100%。";
                var ink = new CmykInk(c, m, y, k);
                _after = ink.ApproximateSrgb();
                options = options with { Inks = [new(input, ink)] };
            }
            try { _ = new PdfPressJob(options); }
            catch (ArgumentException error) { return error.Message; }
            Options = options;
            return null;

            static bool Number(string value, out double result) =>
                double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.CurrentCulture, out result) ||
                double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out result);
            static bool Coverage(string text, out double ratio)
            {
                bool valid = Number(text, out ratio) && ratio is >= 0 and <= 100;
                ratio /= 100;
                return valid;
            }
        }
    }
}
