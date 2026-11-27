using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Pdf;

/// <summary>Replaceable controls for marking page areas and confirming a flattened copy.</summary>
[TemplatePart(Name = "PART_RedactionSurface", Type = typeof(FrameworkElement))]
public sealed class PdfRedactionPane : Control
{
    private readonly RedactionTools _tools;

    static PdfRedactionPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(PdfRedactionPane),
        new FrameworkPropertyMetadata(typeof(PdfRedactionPane)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(RedactionTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(RegionRow))]
    public PdfRedactionPane() => _tools = new(this);

    public object TemplateState => _tools;

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_RedactionSurface") is FrameworkElement surface) surface.DataContext = _tools;
    }

    internal event EventHandler? Dismissed, RegionsChanged, BrowseRequested;
    internal event EventHandler<int>? PageRequested;
    internal event EventHandler<CopyRequest>? CopyRequested;
    internal ImmutableArray<PdfRedactionRegion> Regions => _tools.Regions;
    internal PdfRedactionRegion? Selection => _tools.Selected?.Region;
    internal bool CanMark => _tools.CanMark;
    internal void SetPage(int pageNumber) => _tools.SetPage(pageNumber);
    internal void Start(string copyPath) => _tools.Start(copyPath);
    internal void Reset() => _tools.Reset();
    internal void CancelCopy() => _tools.CancelCopy();
    internal void SetBusy(bool busy) => _tools.SetBusy(busy);
    internal void SetStatus(string status) => _tools.Status = status;
    internal void SetPath(string path) => _tools.CopyPath = path;
    internal void Add(PdfAnnotationBox bounds) => _tools.Add(bounds);
    internal void RestoreRegions(ImmutableArray<PdfRedactionRegion> regions) => _tools.UpdateRegions(regions, -1);

    internal readonly record struct CopyRequest(string Path, ImmutableArray<PdfRedactionRegion> Regions);

    private sealed record RegionRow(int Ordinal, PdfRedactionRegion Region)
    {
        public string Name => $"第 {Region.PageNumber} 页 · 区域 {Ordinal}";
        public string Body => FormattableString.CurrentCulture(
            $"左 {Region.Bounds.Left:P1}   顶 {Region.Bounds.Top:P1}  ·  {Region.Bounds.Right - Region.Bounds.Left:P1} × {Region.Bounds.Bottom - Region.Bounds.Top:P1}");
        public override string ToString() => Name;
    }

    private sealed class RedactionTools : Bindable
    {
        private readonly PdfRedactionPane _pane;
        private int _page;
        private bool _busy, _copy, _precise;
        private string _status = "", _copyPath = "", _left = "", _top = "", _right = "", _bottom = "";
        private RegionRow? _selected;

        internal RedactionTools(PdfRedactionPane pane)
        {
            _pane = pane;
            Close = new(() => pane.Dismissed?.Invoke(pane, EventArgs.Empty));
            ToggleCoordinates = new(() =>
            {
                _precise = !_precise;
                RefreshCommands();
            }, () => CanMark);
            AddCoordinates = new(AddFromFields, () => CanMark && _precise);
            Remove = new(RemoveSelection, () => CanMark && Selected is not null);
            PrepareCopy = new(() =>
            {
                _copy = true;
                Status = "";
                RefreshCommands();
            }, () => CanMark);
            Back = new(CancelCopy, () => _copy && !_busy);
            Browse = new(() => pane.BrowseRequested?.Invoke(pane, EventArgs.Empty), () => _copy && !_busy);
            Save = new(() => pane.CopyRequested?.Invoke(pane, new(CopyPath, Regions)),
                () => _copy && !_busy && !string.IsNullOrWhiteSpace(CopyPath));
        }

        public WorksCommand Close { get; }
        public WorksCommand ToggleCoordinates { get; }
        public WorksCommand AddCoordinates { get; }
        public WorksCommand Remove { get; }
        public WorksCommand PrepareCopy { get; }
        public WorksCommand Back { get; }
        public WorksCommand Browse { get; }
        public WorksCommand Save { get; }
        internal bool CanMark => _page > 0 && !_copy && !_busy;
        internal ImmutableArray<PdfRedactionRegion> Regions { get; private set; } = [];
        public ImmutableArray<RegionRow> Rows { get; private set; } = [];
        public string PageLabel => $"当前第 {_page} 页";
        public string Summary => Regions.IsEmpty ? "尚无标记区域" : $"已标记 {Regions.Length} 个区域";
        public Visibility MarkVisibility => UiState.Visible(!_copy);
        public Visibility CopyVisibility => UiState.Visible(_copy);
        public Visibility CoordinatesVisibility => UiState.Visible(_precise && !_copy);
        public string Status { get => _status; set { if (Set(ref _status, value)) Notify(nameof(StatusVisibility)); } }
        public Visibility StatusVisibility => UiState.Visible(!string.IsNullOrEmpty(Status));
        public string CopyPath { get => _copyPath; set { if (Set(ref _copyPath, value ?? "")) Save.Requery(); } }
        public string Left { get => _left; set => Set(ref _left, value ?? ""); }
        public string Top { get => _top; set => Set(ref _top, value ?? ""); }
        public string Right { get => _right; set => Set(ref _right, value ?? ""); }
        public string Bottom { get => _bottom; set => Set(ref _bottom, value ?? ""); }

        public RegionRow? Selected
        {
            get => _selected;
            set
            {
                if (!Set(ref _selected, value)) return;
                Remove.Requery();
                if (value is { } row) _pane.PageRequested?.Invoke(_pane, row.Region.PageNumber);
                _pane.RegionsChanged?.Invoke(_pane, EventArgs.Empty);
            }
        }

        internal void Start(string path)
        {
            CopyPath = path;
            Status = "";
            RefreshCommands();
        }

        internal void SetPage(int page)
        {
            if (Set(ref _page, page, nameof(PageLabel))) RefreshCommands();
        }

        internal void SetBusy(bool busy)
        {
            _busy = busy;
            RefreshCommands();
        }

        internal void CancelCopy()
        {
            _copy = _busy = false;
            Status = "";
            RefreshCommands();
        }

        internal void Reset()
        {
            _page = 0;
            _precise = false;
            Left = Top = Right = Bottom = "";
            UpdateRegions([], -1);
            CancelCopy();
        }

        internal void Add(PdfAnnotationBox bounds)
        {
            if (!CanMark) return;
            if (Regions.Length == PdfRedaction.MaximumRegions)
            {
                Status = "已达到脱敏标记上限。";
                return;
            }
            Status = "";
            UpdateRegions(Regions.Add(new(_page, bounds)), Regions.Length);
        }

        private void AddFromFields()
        {
            if (!ReadPercent(Left, out double left) || !ReadPercent(Top, out double top) ||
                !ReadPercent(Right, out double right) || !ReadPercent(Bottom, out double bottom) ||
                left >= right || top >= bottom)
            {
                Status = "请输入 0 到 100 之间的坐标，并确保右缘大于左缘、下缘大于上缘。";
                return;
            }
            Add(new(left, top, right, bottom));
        }

        private static bool ReadPercent(string text, out double fraction)
        {
            const NumberStyles format = NumberStyles.AllowDecimalPoint;
            bool parsed = double.TryParse(text.Trim(), format, CultureInfo.CurrentCulture, out double number) ||
                double.TryParse(text.Trim(), format, CultureInfo.InvariantCulture, out number);
            fraction = number / 100d;
            return parsed && fraction is >= 0 and <= 1;
        }

        private void RemoveSelection()
        {
            if (Selected is not { } row) return;
            UpdateRegions(Regions.RemoveAt(row.Ordinal - 1), -1);
        }

        internal void UpdateRegions(ImmutableArray<PdfRedactionRegion> regions, int selection)
        {
            Regions = regions;
            Rows = [.. regions.Select((region, index) => new RegionRow(index + 1, region))];
            Notify(nameof(Rows));
            Selected = selection >= 0 ? Rows[selection] : null;
            Notify(nameof(Summary));
            _pane.RegionsChanged?.Invoke(_pane, EventArgs.Empty);
        }

        private void RefreshCommands()
        {
            ToggleCoordinates.Requery();
            AddCoordinates.Requery();
            Remove.Requery();
            PrepareCopy.Requery();
            Back.Requery();
            Browse.Requery();
            Save.Requery();
            Notify(nameof(MarkVisibility));
            Notify(nameof(CopyVisibility));
            Notify(nameof(CoordinatesVisibility));
        }
    }
}
