using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Word;

/// <summary>Templated controls for choosing source pages and the layout of the printed paper.</summary>
[TemplatePart(Name = "PART_LayoutFields", Type = typeof(FrameworkElement))]
public sealed class WordPrintSetup : Control
{
    private FrameworkElement? _fields;
    private Form? _form;

    static WordPrintSetup() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WordPrintSetup),
        new FrameworkPropertyMetadata(typeof(WordPrintSetup)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(Form))]
    public void Configure(WordPagePreview preview, Action<WordPrintJob> apply)
    {
        ArgumentNullException.ThrowIfNull(preview);
        ArgumentNullException.ThrowIfNull(apply);
        _form = new(preview, apply);
        if (_fields is not null) _fields.DataContext = _form;
    }

    public override void OnApplyTemplate()
    {
        _fields?.ClearValue(DataContextProperty);
        base.OnApplyTemplate();
        _fields = GetTemplateChild("PART_LayoutFields") as FrameworkElement;
        if (_fields is not null) _fields.DataContext = _form;
    }

    private sealed class Form : Bindable
    {
        private readonly WordPagePreview _preview;
        private readonly Action<WordPrintJob> _apply;
        private int _paper, _layout;
        private string _message = "";

        internal Form(WordPagePreview preview, Action<WordPrintJob> apply)
        {
            _preview = preview;
            _apply = apply;
            PageRangeHint = $"全部 {preview.PageCount:N0} 页";
            var first = preview.GetPageBounds(1);
            Width = (first.Width / WordPrintJob.PointsPerMillimeter).ToString("0.##", CultureInfo.CurrentCulture);
            Height = (first.Height / WordPrintJob.PointsPerMillimeter).ToString("0.##", CultureInfo.CurrentCulture);
            Apply = new(Prepare);
        }

        public int Layout
        {
            get => _layout;
            set
            {
                if (!Set(ref _layout, value)) return;
                Notify(nameof(DirectionVisibility));
                Notify(nameof(GapVisibility));
                Notify(nameof(BookletVisibility));
            }
        }

        public int Paper
        {
            get => _paper;
            set
            {
                if (!Set(ref _paper, value)) return;
                Notify(nameof(DirectionVisibility));
                Notify(nameof(CustomPaperVisibility));
            }
        }

        private bool Booklet => Layout == (int)WordPrintLayout.Booklet;
        public Visibility DirectionVisibility => UiState.Visible(Paper is 1 or 2 && !Booklet);
        public Visibility CustomPaperVisibility => UiState.Visible(Paper == 3);
        public Visibility GapVisibility => UiState.Visible(Layout > 0);
        public Visibility BookletVisibility => UiState.Visible(Booklet);
        public int Direction { get; set; }
        public string Width { get; set; }
        public string Height { get; set; }
        public string Range { get; set; } = "";
        public string Margin { get; set; } = "";
        public string Gap { get; set; } = "";
        public string PageRangeHint { get; }
        public string Message
        {
            get => _message;
            private set { if (Set(ref _message, value)) Notify(nameof(MessageVisibility)); }
        }
        public Visibility MessageVisibility => UiState.Visible(Message.Length != 0);
        public WorksCommand Apply { get; }

        private void Prepare()
        {
            WordPrintJob job;
            try
            {
                WordPrintPaper? paper = Paper switch
                {
                    0 => null,
                    1 => Preset(210, 297),
                    2 => Preset(215.9, 279.4),
                    3 => new WordPrintPaper(ReadPoints(Width, "纸张宽度"), ReadPoints(Height, "纸张高度")),
                    _ => throw new ArgumentException("请选择打印纸张。")
                };
                job = _preview.CreatePrintJob(new()
                {
                    Layout = (WordPrintLayout)Layout, Paper = paper, Ranges = ReadRanges(Range),
                    Margin = string.IsNullOrWhiteSpace(Margin) ? null : ReadPoints(Margin, "纸边"),
                    Gap = Layout == 0 || string.IsNullOrWhiteSpace(Gap) ? null : ReadPoints(Gap, "页间距")
                });
            }
            catch (ArgumentException error)
            {
                Message = error.Message;
                return;
            }
            Message = "";
            _apply(job);
        }

        private WordPrintPaper Preset(double width, double height)
        {
            if (Booklet || Direction == 1) (width, height) = (height, width);
            return new(width * WordPrintJob.PointsPerMillimeter, height * WordPrintJob.PointsPerMillimeter);
        }

        private static double ReadPoints(string value, string field)
        {
            if ((double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out double mm) ||
                double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out mm)) && double.IsFinite(mm) && mm >= 0)
                return mm * WordPrintJob.PointsPerMillimeter;
            throw new ArgumentException($"请输入有效的{field}，单位为毫米。");
        }

        private static ImmutableArray<WordPrintRange> ReadRanges(string range)
        {
            if (string.IsNullOrWhiteSpace(range)) return [];
            var ranges = ImmutableArray.CreateBuilder<WordPrintRange>();
            foreach (var part in range.Normalize(NormalizationForm.FormKC).Split([',', '、'], StringSplitOptions.TrimEntries))
            {
                var text = part.AsSpan();
                int separator = text.IndexOfAny("-–—");
                int first = PageNumber(separator < 0 ? text : text[..separator]);
                int last = separator < 0 ? first : PageNumber(text[(separator + 1)..]);
                ranges.Add(new(first, last));
            }
            return ranges.ToImmutable();

            static int PageNumber(ReadOnlySpan<char> value) =>
                int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int number) ? number :
                    throw new ArgumentException("请输入原文页码或页段，例如 1-3, 5。");
        }
    }
}
