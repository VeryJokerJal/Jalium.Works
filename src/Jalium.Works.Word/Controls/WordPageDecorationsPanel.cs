using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public enum WordDecorationActionKind { Apply, UsePreviousSection, ChooseImage, FollowCaret, Preview }

public sealed record WordDecorationAction(WordDecorationActionKind Kind, int SectionIndex,
    TextPageDecorations? Decorations = null, string? Background = null, RasterAsset? Image = null,
    bool? DifferentFirst = null, bool? DifferentEven = null);

/// <summary>A lookless panel for section artwork and page decoration settings.</summary>
public sealed class WordPageDecorationsPanel : Control
{
    private readonly DecorationModel _model;

    static WordPageDecorationsPanel() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WordPageDecorationsPanel), new FrameworkPropertyMetadata(typeof(WordPageDecorationsPanel)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DecorationModel))]
    public WordPageDecorationsPanel() => _model = new(this);

    public static readonly DependencyProperty DocumentProperty = DependencyProperty.Register(nameof(Document), typeof(TextDocument),
        typeof(WordPageDecorationsPanel), new PropertyMetadata(null, (owner, _) => ((WordPageDecorationsPanel)owner)._model.Refresh()));
    public static readonly DependencyProperty SectionIndexProperty = DependencyProperty.Register(nameof(SectionIndex), typeof(int),
        typeof(WordPageDecorationsPanel), new PropertyMetadata(0, (owner, _) => ((WordPageDecorationsPanel)owner)._model.Reload()));
    public static readonly DependencyProperty CanModifyProperty = DependencyProperty.Register(nameof(CanModify), typeof(bool),
        typeof(WordPageDecorationsPanel), new PropertyMetadata(false, (owner, _) => ((WordPageDecorationsPanel)owner)._model.Requery()));

    public TextDocument? Document { get => (TextDocument?)GetValue(DocumentProperty); set => SetValue(DocumentProperty, value); }
    public int SectionIndex { get => (int)GetValue(SectionIndexProperty)!; set => SetValue(SectionIndexProperty, value); }
    public bool CanModify { get => (bool)GetValue(CanModifyProperty)!; set => SetValue(CanModifyProperty, value); }
    public event EventHandler<WordDecorationAction>? ActionRequested;
    public event EventHandler? Dismissed;

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_DecorationSurface") is FrameworkElement surface) surface.DataContext = _model;
    }

    internal void SetImage(RasterAsset image, string name) => _model.SetImage(image, name);
    internal string Status { set => _model.Status = value; }

    private sealed class DecorationModel : Bindable
    {
        private readonly WordPageDecorationsPanel _owner;
        private TextPageDecorations _effective = new();
        private TextPageVariant _variant;
        private RasterAsset? _image;
        private int _kind, _borderStyle, _borderPages;
        private bool _borderEnabled, _first, _even, _offsetFromText;
        private string _text = "", _font = "", _imageName = "", _background = "", _status = "";
        private string _width = "", _height = "", _opacity = "", _angle = "", _color = "";
        private string _borderColor = "", _borderWidth = "", _borderDistance = "";

        internal DecorationModel(WordPageDecorationsPanel owner)
        {
            _owner = owner;
            Close = new(() => owner.Dismissed?.Invoke(owner, EventArgs.Empty));
            Previous = new(() => owner.SectionIndex--, () => owner.SectionIndex > 0);
            Next = new(() => owner.SectionIndex++, () => owner.SectionIndex < (owner.Document?.SectionBreaks.Length ?? 0));
            Follow = new(() => Send(WordDecorationActionKind.FollowCaret), () => owner.Document is not null);
            Switch = new(value => { if (value is string name && Enum.TryParse(name, out TextPageVariant variant)) { _variant = variant; LoadWatermark(); } });
            ChooseImage = new(() => Send(WordDecorationActionKind.ChooseImage), () => owner.CanModify && Kind == 2);
            Apply = new(Commit, () => owner.CanModify && owner.Document is not null);
            Inherit = new(() => Send(WordDecorationActionKind.UsePreviousSection), () => owner.CanModify && owner.SectionIndex > 0);
            Preview = new(() => Send(WordDecorationActionKind.Preview), () => owner.Document is not null);
        }

        public WorksCommand Close { get; }
        public WorksCommand Previous { get; }
        public WorksCommand Next { get; }
        public WorksCommand Follow { get; }
        public WorksCommand Switch { get; }
        public WorksCommand ChooseImage { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Inherit { get; }
        public WorksCommand Preview { get; }
        public IReadOnlyList<string> Kinds { get; } = ["无水印", "文字水印", "图片水印"];
        public IReadOnlyList<string> BorderStyles { get; } = ["实线", "虚线", "点线", "双线"];
        public IReadOnlyList<string> BorderPages { get; } = ["本节所有页", "仅本节首页", "本节除首页外"];
        public string Section => $"第 {_owner.SectionIndex + 1} / {(_owner.Document?.SectionBreaks.Length ?? 0) + 1} 节";
        public bool RegularActive => _variant == TextPageVariant.Regular;
        public bool FirstActive => _variant == TextPageVariant.First;
        public bool EvenActive => _variant == TextPageVariant.Even;
        public bool CanModify => _owner.CanModify;
        public Visibility InheritVisible => UiState.Visible(_owner.SectionIndex > 0);
        public Visibility TextVisible => UiState.Visible(Kind == 1);
        public Visibility ImageVisible => UiState.Visible(Kind == 2);
        public Visibility OptionsVisible => UiState.Visible(Kind > 0);
        public Visibility BorderVisible => UiState.Visible(BorderEnabled);
        public Visibility StatusVisible => UiState.Visible(Status.Length > 0);
        public string Status { get => _status; set { if (Set(ref _status, value)) Notify(nameof(StatusVisible)); } }
        public string ImageName { get => _imageName; private set => Set(ref _imageName, value); }
        public int Kind { get => _kind; set { if (Set(ref _kind, value)) { Notify(nameof(TextVisible)); Notify(nameof(ImageVisible)); Notify(nameof(OptionsVisible)); ChooseImage.Requery(); } } }
        public int BorderStyle { get => _borderStyle; set => Set(ref _borderStyle, value); }
        public int BorderPage { get => _borderPages; set => Set(ref _borderPages, value); }
        public bool BorderEnabled { get => _borderEnabled; set { if (Set(ref _borderEnabled, value)) Notify(nameof(BorderVisible)); } }
        public bool DifferentFirst { get => _first; set => Set(ref _first, value); }
        public bool DifferentEven { get => _even; set => Set(ref _even, value); }
        public bool OffsetFromText { get => _offsetFromText; set => Set(ref _offsetFromText, value); }
        public string Text { get => _text; set => Set(ref _text, value); }
        public string Font { get => _font; set => Set(ref _font, value); }
        public string Width { get => _width; set => Set(ref _width, value); }
        public string Height { get => _height; set => Set(ref _height, value); }
        public string Opacity { get => _opacity; set => Set(ref _opacity, value); }
        public string Angle { get => _angle; set => Set(ref _angle, value); }
        public string Color { get => _color; set => Set(ref _color, value); }
        public string BorderColor { get => _borderColor; set => Set(ref _borderColor, value); }
        public string BorderWidth { get => _borderWidth; set => Set(ref _borderWidth, value); }
        public string BorderDistance { get => _borderDistance; set => Set(ref _borderDistance, value); }
        public string Background { get => _background; set => Set(ref _background, value); }

        internal void Refresh()
        {
            int last = _owner.Document?.SectionBreaks.Length ?? 0;
            if (_owner.SectionIndex > last) _owner.SectionIndex = last;
            else Reload();
        }

        internal void Reload()
        {
            var layout = _owner.Document?.GetSectionLayouts().ElementAtOrDefault(_owner.SectionIndex);
            _effective = layout?.Decorations ?? new();
            DifferentFirst = layout?.HeaderFooter?.DifferentFirstPage == true;
            DifferentEven = layout?.HeaderFooter?.DifferentEvenPages == true;
            Background = _owner.Document?.PageBackgroundColor ?? "";
            var border = _effective.Border ?? new TextPageBorder();
            BorderEnabled = _effective.Border is not null;
            BorderColor = border.Color;
            BorderWidth = Format(border.Width);
            BorderDistance = Format(border.Distance);
            BorderStyle = (int)border.Style;
            BorderPage = (int)border.Pages;
            OffsetFromText = border.OffsetFromText;
            LoadWatermark();
            Notify(nameof(Section)); Notify(nameof(InheritVisible));
            Requery();
        }

        internal void SetImage(RasterAsset image, string name)
        {
            _image = image;
            ImageName = name;
            var page = _owner.Document?.GetSectionLayouts().ElementAtOrDefault(_owner.SectionIndex)?.Page;
            double width = Math.Min(280, (page?.Width ?? 560) / 2), height = width * image.PixelHeight / image.PixelWidth;
            if (height > 120) { width *= 120 / height; height = 120; }
            Width = Format(Math.Max(1, width));
            Height = Format(Math.Max(1, height));
        }

        internal void Requery()
        {
            Previous.Requery(); Next.Requery(); Follow.Requery(); ChooseImage.Requery(); Apply.Requery(); Inherit.Requery(); Preview.Requery();
            Notify(nameof(CanModify));
        }

        private void LoadWatermark()
        {
            var watermark = _effective.ForVariant(_variant);
            Kind = watermark?.AssetId is not null ? 2 : watermark is not null ? 1 : 0;
            Text = watermark?.Text ?? "";
            Font = watermark?.Font ?? "";
            Width = Format(watermark?.Width ?? 300);
            Height = Format(watermark?.Height ?? 64);
            Opacity = Format((watermark?.Opacity ?? .17) * 100);
            Angle = Format(watermark?.Rotation ?? -35);
            Color = watermark?.Color ?? "#52645C";
            ImageName = watermark?.AssetId is not null ? "已嵌入图片" : "";
            _image = null;
            Status = "";
            Notify(nameof(RegularActive)); Notify(nameof(FirstActive)); Notify(nameof(EvenActive));
        }

        private void Commit()
        {
            try
            {
                if (Kind is < 0 or > 2) throw new InvalidDataException("请选择水印类型。");
                var watermark = Kind switch
                {
                    1 => new TextPageWatermark(Text.Trim(), Color: Color.Trim(), Font: Optional(Font), Width: Number(Width),
                        Height: Number(Height), Opacity: Number(Opacity) / 100, Rotation: Number(Angle)),
                    2 => new TextPageWatermark(AssetId: _image?.Id ?? _effective.ForVariant(_variant)?.AssetId ??
                        throw new InvalidDataException("请选择水印图片。"), Width: Number(Width), Height: Number(Height),
                        Opacity: Number(Opacity) / 100, Rotation: Number(Angle)),
                    _ => null
                };
                TextPageBorder? border = BorderEnabled ? new(BorderColor.Trim(), Number(BorderWidth),
                    int.TryParse(BorderDistance, NumberStyles.Integer, CultureInfo.CurrentCulture, out int distance) ? distance :
                        throw new InvalidDataException("边框距离需为整数。"), (TextPageBorderStyle)BorderStyle, (TextPageBorderPages)BorderPage, OffsetFromText) : null;
                var result = _variant switch
                {
                    TextPageVariant.First => _effective with { First = watermark, Border = border },
                    TextPageVariant.Even => _effective with { Even = watermark, Border = border },
                    _ => _effective with { Regular = watermark, Border = border }
                };
                _owner.ActionRequested?.Invoke(_owner, new(WordDecorationActionKind.Apply, _owner.SectionIndex,
                    result, Optional(Background), Kind == 2 ? _image : null, DifferentFirst, DifferentEven));
            }
            catch (InvalidDataException error) { Status = error.Message; }
        }

        private void Send(WordDecorationActionKind kind) => _owner.ActionRequested?.Invoke(_owner, new(kind, _owner.SectionIndex));
        private static string? Optional(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        private static string Format(double value) => value.ToString("0.##", CultureInfo.CurrentCulture);
        private static double Number(string value) => double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out double result) && double.IsFinite(result)
            ? result : throw new InvalidDataException("请输入有效的尺寸、透明度和角度。");
    }
}
