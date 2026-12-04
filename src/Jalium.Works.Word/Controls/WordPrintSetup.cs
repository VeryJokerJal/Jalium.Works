using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Threading;
using Jalium.Works.Sdk;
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

    public WordPrintSetup() => Unloaded += (_, _) => _form?.Cancel();

    public void Configure(WordPagePreview preview, Action<WordPrintJob> apply) => Configure(preview, apply, null);

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(Form))]
    internal void Configure(WordPagePreview preview, Action<WordPrintJob> apply, Action<bool>? planningChanged)
    {
        ArgumentNullException.ThrowIfNull(preview);
        ArgumentNullException.ThrowIfNull(apply);
        _form?.Cancel();
        _form = new(preview, apply, planningChanged, Dispatcher);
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
        private readonly Action<bool>? _planningChanged;
        private readonly Dispatcher _dispatcher;
        private readonly LatestUiRequest _planning = new();
        private int _paper, _layout;
        private int? _markedPageCount;
        private bool _includeRevisionMarks, _busy;
        private string _message = "";

        internal Form(WordPagePreview preview, Action<WordPrintJob> apply, Action<bool>? planningChanged, Dispatcher dispatcher)
        {
            _preview = preview;
            _apply = apply;
            _planningChanged = planningChanged;
            _dispatcher = dispatcher;
            var first = preview.GetPageBounds(1);
            Width = (first.Width / WordPrintJob.PointsPerMillimeter).ToString("0.##", CultureInfo.CurrentCulture);
            Height = (first.Height / WordPrintJob.PointsPerMillimeter).ToString("0.##", CultureInfo.CurrentCulture);
            Apply = new(() => _ = PrepareAsync(), () => !_busy);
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
        public Visibility RevisionMarkVisibility => UiState.Visible(_preview.HasPendingRevisions);
        public bool IncludeRevisionMarks
        {
            get => _includeRevisionMarks;
            set
            {
                if (!Set(ref _includeRevisionMarks, value)) return;
                Notify(nameof(RangeLabel));
                Notify(nameof(PageRangeHint));
            }
        }
        public string RangeLabel => IncludeRevisionMarks ? "标记版页范围" : "原文页范围";
        public string PageRangeHint => IncludeRevisionMarks
            ? _markedPageCount is { } markedCount ? $"全部 {markedCount:N0} 页" : "全部标记页"
            : $"全部 {_preview.PageCount:N0} 页";
        public string Message
        {
            get => _message;
            private set { if (Set(ref _message, value)) Notify(nameof(MessageVisibility)); }
        }
        public Visibility MessageVisibility => UiState.Visible(Message.Length != 0);
        public WorksCommand Apply { get; }

        internal void Cancel()
        {
            _planning.Cancel();
            SetBusy(false);
        }

        private async Task PrepareAsync()
        {
            using var request = _planning.Begin();
            if (request is null) return;
            SetBusy(true);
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
                var options = new WordPrintOptions
                {
                    Layout = (WordPrintLayout)Layout, Paper = paper, Ranges = ReadRanges(Range),
                    Margin = string.IsNullOrWhiteSpace(Margin) ? null : ReadPoints(Margin, "纸边"),
                    Gap = Layout == 0 || string.IsNullOrWhiteSpace(Gap) ? null : ReadPoints(Gap, "页间距"),
                    IncludeRevisionMarks = IncludeRevisionMarks
                };
                Message = "正在计算打印版式…";
                var job = await _preview.CreatePrintJobAsync(options, request.Token).ConfigureAwait(false);
                await UiState.PublishAsync(_dispatcher, request, () =>
                {
                    if (job.ShowsRevisionMarks)
                    {
                        _markedPageCount = job.SourcePageCount;
                        Notify(nameof(PageRangeHint));
                    }
                    Message = "";
                    _apply(job);
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
            catch (Exception error)
            {
                await UiState.PublishAsync(_dispatcher, request, () => Message = error.Message).ConfigureAwait(false);
            }
            finally
            {
                await UiState.PublishAsync(_dispatcher, request, () => SetBusy(false)).ConfigureAwait(false);
            }
        }

        private void SetBusy(bool value)
        {
            if (_busy == value) return;
            _busy = value;
            Apply.Requery();
            _planningChanged?.Invoke(value);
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
