using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.PowerPoint;

/// <summary>A replaceable template for configuring slides, notes pages, and handouts.</summary>
[TemplatePart(Name = "PART_PrintFields", Type = typeof(FrameworkElement))]
public sealed class PresentationPrintSetup : Control
{
    private const double PointsPerMillimeter = 72 / 25.4;
    private Form? _form;
    private FrameworkElement? _fields;

    static PresentationPrintSetup() => DefaultStyleKeyProperty.OverrideMetadata(typeof(PresentationPrintSetup),
        new FrameworkPropertyMetadata(typeof(PresentationPrintSetup)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(Form))]
    public void Configure(DocumentSnapshot snapshot, PresentationPrintOptions? initial = null, double dpi = 300)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Document is not PresentationDocument deck)
            throw new ArgumentException("请选择演示文稿。", nameof(snapshot));
        initial ??= deck.HandoutMaster is { HandoutFrames.IsEmpty: false } handout
            ? new PresentationPrintOptions
            {
                SlidesPerHandout = handout.HandoutFrames.Length,
                HandoutOrder = handout.HandoutFrames.SequenceEqual(handout.OrderedHandoutFrames(columns: true)) &&
                    !handout.HandoutFrames.SequenceEqual(handout.OrderedHandoutFrames(columns: false))
                    ? PresentationHandoutOrder.Columns : PresentationHandoutOrder.Rows
            }
            : new();
        _form = new Form(snapshot, deck, initial, dpi);
        if (_fields is not null) _fields.DataContext = _form;
    }

    public override void OnApplyTemplate()
    {
        _fields?.ClearValue(DataContextProperty);
        base.OnApplyTemplate();
        _fields = GetTemplateChild("PART_PrintFields") as FrameworkElement;
        if (_fields is not null) _fields.DataContext = _form;
    }

    /// <summary>Validates the current fields and prepares a frozen print job.</summary>
    public bool TryPrepare([NotNullWhen(true)] out PresentationPrintJob? job, out double dpi)
    {
        job = null;
        dpi = 0;
        return _form is { } form && form.TryPrepare(out job, out dpi);
    }

    private sealed class Form : Bindable
    {
        private static readonly int[] HandoutSizes = [1, 2, 3, 4, 6, 9];
        private readonly DocumentSnapshot _snapshot;
        private readonly PresentationDocument _deck;
        private string _message = "";
        private int _paper;
        private int _layout;
        private int _handoutSize;

        internal Form(DocumentSnapshot snapshot, PresentationDocument deck, PresentationPrintOptions initial, double dpi)
        {
            _snapshot = snapshot;
            _deck = deck;
            MarginLeft = Millimeters(initial.Margins.Left);
            MarginTop = Millimeters(initial.Margins.Top);
            MarginRight = Millimeters(initial.Margins.Right);
            MarginBottom = Millimeters(initial.Margins.Bottom);
            if (initial.SlideCrop is { } crop)
            {
                CropLeft = Millimeters(crop.X);
                CropTop = Millimeters(crop.Y);
                CropRight = Millimeters(Math.Max(0, deck.Width - crop.X - crop.Width));
                CropBottom = Millimeters(Math.Max(0, deck.Height - crop.Y - crop.Height));
                UseCrop = true;
            }
            _layout = (int)initial.Layout;
            _handoutSize = Math.Max(0, Array.IndexOf(HandoutSizes, initial.SlidesPerHandout));
            Order = (int)initial.HandoutOrder;
            UseMaster = initial.UseMaster;
            ShowSlideNumbers = initial.ShowSlideNumbers;
            PageNumbers = initial.ShowPageNumbers switch { true => 1, false => 2, _ => 0 };
            var size = initial.Layout == PresentationPrintLayout.Slides ? new PresentationPageSize(deck.Width, deck.Height)
                : deck.PrintPaper(initial.Layout == PresentationPrintLayout.Handouts);
            var paper = initial.Paper ?? new(size.Width, size.Height);
            PaperWidth = Millimeters(paper.Width);
            PaperHeight = Millimeters(paper.Height);
            Orientation = paper.Width >= paper.Height ? 0 : 1;
            _paper = initial.Paper is null ? 0 : NearSize(210, 297) ? 1 : NearSize(215.9, 279.4) ? 2 : 3;
            Scale = (int)initial.Scale;
            Color = (int)initial.Color;
            First = initial.FirstSlide.ToString(CultureInfo.CurrentCulture);
            Last = (initial.LastSlide ?? deck.Slides.Length).ToString(CultureInfo.CurrentCulture);
            IncludeHidden = initial.IncludeHiddenSlides;
            Dpi = dpi.ToString("0.##", CultureInfo.CurrentCulture);

            bool NearSize(double shortEdge, double longEdge) =>
                Math.Abs(Math.Min(paper.Width, paper.Height) / PointsPerMillimeter - shortEdge) < .001 &&
                Math.Abs(Math.Max(paper.Width, paper.Height) / PointsPerMillimeter - longEdge) < .001;
        }

        public int Layout
        {
            get => _layout;
            set
            {
                if (!Set(ref _layout, value)) return;
                Notify(nameof(CompositeVisibility));
                Notify(nameof(HandoutVisibility));
                Notify(nameof(OrderVisibility));
                Notify(nameof(MasterVisibility));
            }
        }

        public int HandoutSize
        {
            get => _handoutSize;
            set { if (Set(ref _handoutSize, value)) Notify(nameof(OrderVisibility)); }
        }

        public Visibility CompositeVisibility => Visible(Layout is 1 or 2);
        public Visibility HandoutVisibility => Visible(Layout == 2);
        public Visibility OrderVisibility => Visible(Layout == 2 && HandoutSize is >= 3 and <= 5);
        public Visibility MasterVisibility => Visible(Layout == 1 && _deck.NotesMaster is not null ||
            Layout == 2 && _deck.HandoutMaster is not null);
        public bool ShowSlideNumbers { get; set; }
        public bool UseMaster { get; set; }
        public int PageNumbers { get; set; }
        public int Order { get; set; }

        public int Paper
        {
            get => _paper;
            set
            {
                if (!Set(ref _paper, value)) return;
                Notify(nameof(CustomPaperVisibility));
                Notify(nameof(OrientationVisibility));
            }
        }

        public Visibility CustomPaperVisibility => Paper == 3 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility OrientationVisibility => Paper is 1 or 2 ? Visibility.Visible : Visibility.Collapsed;
        public int Orientation { get; set; }
        public string PaperWidth { get; set; }
        public string PaperHeight { get; set; }
        public string MarginLeft { get; set; }
        public string MarginTop { get; set; }
        public string MarginRight { get; set; }
        public string MarginBottom { get; set; }
        public string CropLeft { get; set; } = "0";
        public string CropTop { get; set; } = "0";
        public string CropRight { get; set; } = "0";
        public string CropBottom { get; set; } = "0";
        private bool _useCrop;
        public bool UseCrop
        {
            get => _useCrop;
            set { if (Set(ref _useCrop, value)) Notify(nameof(CropVisibility)); }
        }
        public Visibility CropVisibility => UseCrop ? Visibility.Visible : Visibility.Collapsed;
        public int Color { get; set; }
        public int Scale { get; set; }
        public string First { get; set; }
        public string Last { get; set; }
        public bool IncludeHidden { get; set; }
        public string Dpi { get; set; }
        public string Message => _message;
        public Visibility ErrorVisibility => _message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

        internal bool TryPrepare([NotNullWhen(true)] out PresentationPrintJob? job, out double dpi)
        {
            job = null;
            try
            {
                if (!Number(Dpi, out dpi) || dpi is < 36 or > 600)
                    throw new ArgumentException("PNG 分辨率必须在 36 到 600 DPI 之间。");
                if (!int.TryParse(First, CultureInfo.CurrentCulture, out int first) ||
                    !int.TryParse(Last, CultureInfo.CurrentCulture, out int last))
                    throw new ArgumentException("请输入有效的起始和结束幻灯片编号。");
                var paper = Paper switch
                {
                    0 => null,
                    1 => StandardPaper(210, 297),
                    2 => StandardPaper(215.9, 279.4),
                    3 => new PresentationPrintPaper(Points(PaperWidth, "纸张宽度"), Points(PaperHeight, "纸张高度")),
                    _ => throw new ArgumentException("请选择纸张。")
                };
                var margins = new PresentationPrintMargins(Points(MarginLeft, "左边距"), Points(MarginTop, "上边距"),
                    Points(MarginRight, "右边距"), Points(MarginBottom, "下边距"));
                LogicalBounds? crop = null;
                if (UseCrop)
                {
                    double left = Points(CropLeft, "左侧裁切"), top = Points(CropTop, "上侧裁切");
                    crop = new(left, top, _deck.Width - left - Points(CropRight, "右侧裁切"),
                        _deck.Height - top - Points(CropBottom, "下侧裁切"));
                }
                if (Layout == (int)PresentationPrintLayout.Handouts && (uint)HandoutSize >= HandoutSizes.Length)
                    throw new ArgumentException("请选择每页幻灯片数量。");
                var prepared = DocumentOutput.PreparePresentationPrint(_snapshot, new()
                {
                    Paper = paper, Margins = margins, SlideCrop = crop,
                    FirstSlide = first, LastSlide = last, IncludeHiddenSlides = IncludeHidden,
                    Scale = (PresentationPrintScale)Scale, Color = (PresentationPrintColor)Color,
                    Layout = (PresentationPrintLayout)Layout,
                    SlidesPerHandout = (uint)HandoutSize < HandoutSizes.Length ? HandoutSizes[HandoutSize] : 3,
                    HandoutOrder = (PresentationHandoutOrder)Order, UseMaster = UseMaster, ShowSlideNumbers = ShowSlideNumbers,
                    ShowPageNumbers = PageNumbers switch { 1 => true, 2 => false, _ => null }
                });
                _ = PngPageWriter.Prepare(prepared.Revision, new(Dpi: dpi), prepared.Paper.Width, prepared.Paper.Height);
                SetMessage("");
                job = prepared;
                return true;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException)
            {
                dpi = 0;
                SetMessage(error.Message);
                return false;
            }
        }

        private PresentationPrintPaper StandardPaper(double shortEdge, double longEdge) =>
            Orientation == 0 ? new(longEdge * PointsPerMillimeter, shortEdge * PointsPerMillimeter) :
                new(shortEdge * PointsPerMillimeter, longEdge * PointsPerMillimeter);

        private void SetMessage(string value)
        {
            if (Set(ref _message, value, nameof(Message))) Notify(nameof(ErrorVisibility));
        }

        private static Visibility Visible(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;

        private static string Millimeters(double points) => (points / PointsPerMillimeter).ToString("0.###", CultureInfo.CurrentCulture);

        private static double Points(string value, string name) =>
            Number(value, out double mm) && mm >= 0 ? mm * PointsPerMillimeter :
                throw new ArgumentException($"请输入有效的{name}，单位为毫米。");

        private static bool Number(string value, out double number) =>
            (double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out number) ||
             double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out number)) && double.IsFinite(number);
    }
}
