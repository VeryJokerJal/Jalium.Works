using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Pdf;

/// <summary>A replaceable scan review pane. The PDF reader supplies the page and access context.</summary>
[TemplatePart(Name = "PART_OcrSurface", Type = typeof(FrameworkElement))]
public sealed class PdfOcrPane : Control
{
    private readonly OcrTools _tools;

    static PdfOcrPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(PdfOcrPane),
        new FrameworkPropertyMetadata(typeof(PdfOcrPane)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(OcrTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(OcrRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(RotationChoice))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PdfOcrLanguage))]
    public PdfOcrPane() => _tools = new(this);

    public object TemplateState => _tools;

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_OcrSurface") is FrameworkElement surface) surface.DataContext = _tools;
    }

    internal event EventHandler? Dismissed;
    internal event EventHandler<OcrRequest>? ScanRequested;
    internal event EventHandler<PdfAnnotationBox?>? LocationRequested;
    internal event EventHandler<PdfOcrPage>? Corrected;
    internal event EventHandler? BrowseCopyRequested;
    internal event EventHandler<CopyRequest>? WriteCopyRequested;
    internal void SetLanguages(ImmutableArray<PdfOcrLanguage> languages) => _tools.SetLanguages(languages);
    internal void ShowPage(int page, PdfOcrPage? result) => _tools.SetPage(page, result);
    internal void SetBusy(bool busy) => _tools.SetBusy(busy);
    internal void ShowStatus(string status) => _tools.Status = status;
    internal void ConfigureCopy(bool enabled, string suggestedPath) => _tools.SetCopyOptions(enabled, suggestedPath);
    internal void SetCopyPath(string path) => _tools.CopyPath = path;
    internal void CloseCopy() => _tools.CloseCopy();

    internal sealed record OcrRequest(int PageNumber, string? LanguageTag, PdfOcrRotation Rotation);
    internal sealed record CopyRequest(int PageNumber, string Destination, bool IncludeOtherPages);

    private sealed record RotationChoice(string Caption, PdfOcrRotation Rotation);
    private sealed record OcrRow(int Index, PdfOcrLine Line)
    {
        public string Text => Line.Text.Length == 0 ? "已清空的识别行" : Line.Text;
        public string Detail => $"第 {Index + 1} 行 · " + (Line.Correction is null ? "原始识别" : "已校正");
        public override string ToString() => Text;
    }

    private sealed class OcrTools : Bindable
    {
        private readonly PdfOcrPane _owner;
        private PdfOcrLanguage? _language;
        private RotationChoice _rotation;
        private PdfOcrPage? _result;
        private OcrRow? _selected;
        private int _page;
        private bool _busy, _mayWrite, _copyOpen, _includeOtherPages;
        private string _filter = "", _text = "", _status = "", _suggestedCopy = "", _copyPath = "";

        internal OcrTools(PdfOcrPane owner)
        {
            _owner = owner;
            _rotation = Rotations[0];
            Close = new(() => owner.Dismissed?.Invoke(owner, EventArgs.Empty));
            Scan = new(RequestScan, () => !_busy && !_copyOpen && _page > 0 && !Languages.IsDefaultOrEmpty);
            Apply = new(() => ChangeLine(_text), () => !_busy && !_copyOpen && _selected is { } row && _text != row.Line.Text);
            Restore = new(() => ChangeLine(null), () => !_busy && !_copyOpen && _selected?.Line.Correction is not null);
            PrepareCopy = new(() =>
            {
                if (CopyPath.Length == 0) CopyPath = _suggestedCopy;
                IncludeOtherPages = false;
                SetCopyOpen(true);
            }, () => !_busy && !_copyOpen && CanWrite);
            CancelCopy = new(() => SetCopyOpen(false), () => !_busy && _copyOpen);
            BrowseCopy = new(() => owner.BrowseCopyRequested?.Invoke(owner, EventArgs.Empty), () => !_busy && _copyOpen);
            WriteCopy = new(() => owner.WriteCopyRequested?.Invoke(owner, new(_page, CopyPath, IncludeOtherPages)),
                () => !_busy && _copyOpen && CanWrite && !string.IsNullOrWhiteSpace(CopyPath));
        }

        public WorksCommand Close { get; }
        public WorksCommand Scan { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Restore { get; }
        public WorksCommand PrepareCopy { get; }
        public WorksCommand CancelCopy { get; }
        public WorksCommand BrowseCopy { get; }
        public WorksCommand WriteCopy { get; }
        public ImmutableArray<PdfOcrLanguage> Languages { get; private set; } = [];
        public ImmutableArray<OcrRow> Rows { get; private set; } = [];
        public ImmutableArray<RotationChoice> Rotations { get; } =
        [
            new("原始方向", PdfOcrRotation.None), new("顺时针 90°", PdfOcrRotation.Clockwise90),
            new("旋转 180°", PdfOcrRotation.Clockwise180), new("顺时针 270°", PdfOcrRotation.Clockwise270)
        ];
        public RotationChoice Rotation { get => _rotation; set { if (value is not null) Set(ref _rotation, value); } }
        public PdfOcrLanguage? Language { get => _language; set => Set(ref _language, value); }
        public string PageLabel => _page > 0 ? $"第 {_page} 页" : "";
        public string Status { get => _status; set => Set(ref _status, value); }
        public string Filter { get => _filter; set { if (Set(ref _filter, value)) RefreshRows(_selected?.Index); } }
        public string Correction { get => _text; set { if (Set(ref _text, value)) Apply.Requery(); } }
        private bool CanWrite => _mayWrite && _result?.Lines.Any(line => !string.IsNullOrWhiteSpace(line.Text)) == true;
        public Visibility SelectionVisibility => UiState.Visible(_selected is not null && !_busy && !_copyOpen);
        public Visibility PrepareCopyVisibility => UiState.Visible(CanWrite && !_copyOpen);
        public Visibility CopyVisibility => UiState.Visible(_copyOpen);
        public bool IncludeOtherPages { get => _includeOtherPages; set => Set(ref _includeOtherPages, value); }
        public string CopyPath { get => _copyPath; set { if (Set(ref _copyPath, value ?? "")) WriteCopy.Requery(); } }

        public OcrRow? Selected
        {
            get => _selected;
            set
            {
                if (!Set(ref _selected, value)) return;
                Correction = value?.Line.Text ?? "";
                Apply.Requery();
                Restore.Requery();
                Notify(nameof(SelectionVisibility));
                _owner.LocationRequested?.Invoke(_owner, value?.Line.Bounds);
            }
        }

        internal void SetLanguages(ImmutableArray<PdfOcrLanguage> languages)
        {
            Languages = languages;
            Notify(nameof(Languages));
            var preferred = CultureInfo.CurrentUICulture.Name;
            Language = languages.FirstOrDefault(language => language.LanguageTag.Equals(preferred, StringComparison.OrdinalIgnoreCase))
                ?? languages.FirstOrDefault();
            Scan.Requery();
        }

        internal void SetPage(int page, PdfOcrPage? result)
        {
            bool samePage = _page == page;
            _page = page;
            _result = result;
            if (!samePage)
            {
                SetCopyOpen(false);
                _filter = "";
                Notify(nameof(Filter));
            }
            Notify(nameof(PageLabel));
            SetBusy(false);
            RefreshRows(samePage ? _selected?.Index : null);
            Status = result is null
                ? Languages.IsEmpty ? "当前系统没有可用的 Windows 文字识别语言。" : "选择语言和方向后识别当前页。"
                : Describe(result);
        }

        internal void SetBusy(bool busy)
        {
            _busy = busy;
            Scan.Requery();
            Apply.Requery();
            Restore.Requery();
            Notify(nameof(SelectionVisibility));
            RequeryCopy();
        }

        internal void SetCopyOptions(bool enabled, string suggestedPath)
        {
            _mayWrite = enabled;
            if (!enabled) SetCopyOpen(false);
            if (_suggestedCopy != suggestedPath)
            {
                _suggestedCopy = suggestedPath;
                CopyPath = suggestedPath;
                SetCopyOpen(false);
            }
            RequeryCopy();
        }

        internal void CloseCopy() => SetCopyOpen(false);

        private void SetCopyOpen(bool open)
        {
            if (!Set(ref _copyOpen, open)) return;
            Notify(nameof(CopyVisibility));
            SetBusy(_busy);
        }

        private void RequeryCopy()
        {
            Notify(nameof(PrepareCopyVisibility));
            PrepareCopy.Requery();
            CancelCopy.Requery();
            BrowseCopy.Requery();
            WriteCopy.Requery();
        }

        private void RefreshRows(int? selectedIndex)
        {
            var result = _result;
            if (result is null)
                Rows = [];
            else
            {
                var matching = string.IsNullOrWhiteSpace(_filter)
                    ? Enumerable.Range(0, result.Lines.Length)
                    : (IEnumerable<int>)result.FindLines(_filter.Trim());
                Rows = [.. matching.Select(index => new OcrRow(index, result.Lines[index]))];
            }
            Notify(nameof(Rows));
            Selected = Rows.FirstOrDefault(row => row.Index == selectedIndex);
        }

        private void RequestScan()
        {
            if (_result?.Lines.Any(line => line.Correction is not null) == true)
            {
                Status = "本页有校正内容。恢复已校正的行后即可重新识别。";
                return;
            }
            _owner.ScanRequested?.Invoke(_owner, new(_page, Language?.LanguageTag, Rotation.Rotation));
        }

        private void ChangeLine(string? text)
        {
            if (_result is not { } result || Selected is not { } row) return;
            PdfOcrPage corrected;
            try { corrected = result.CorrectLine(row.Index, text == row.Line.RecognizedText ? null : text); }
            catch (ArgumentException) { Status = "请将校正内容保留在单行内，最多 4096 个字符。"; return; }
            _result = corrected;
            RefreshRows(row.Index);
            Status = text is null ? "已恢复该行的原始识别文字。" : "已保存本次查看中的校正。";
            RequeryCopy();
            _owner.Corrected?.Invoke(_owner, corrected);
        }

        private static string Describe(PdfOcrPage page) => page.Lines.IsEmpty ? "本页未识别到文字。可试用其他语言或旋转方向。"
            : page.DetectedTextAngle is { } angle && Math.Abs(angle) >= .5
                ? $"识别 {page.Lines.Length} 行 · 文字方向 {angle:0.#}°"
                : $"识别 {page.Lines.Length} 行 · 点击一行核对原图";
    }
}
