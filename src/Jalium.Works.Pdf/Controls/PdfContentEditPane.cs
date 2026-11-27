using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Pdf;

/// <summary>Replaceable template for selecting and replacing a native page object.</summary>
[TemplatePart(Name = "PART_ContentEditSurface", Type = typeof(FrameworkElement))]
public sealed class PdfContentEditPane : Control
{
    private readonly EditTools _tools;

    static PdfContentEditPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(PdfContentEditPane),
        new FrameworkPropertyMetadata(typeof(PdfContentEditPane)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(EditTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(RegionRow))]
    public PdfContentEditPane() => _tools = new(this);

    public object TemplateState => _tools;

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_ContentEditSurface") is FrameworkElement surface) surface.DataContext = _tools;
    }

    internal event EventHandler? Dismissed, BrowseImageRequested, BrowseCopyRequested;
    internal event EventHandler<PdfContentRegion?>? SelectionChanged;
    internal event EventHandler<CopyRequest>? SaveRequested;

    internal void ShowPage(int number, PdfContentReport? report, string status) => _tools.ShowPage(number, report, status);
    internal void SetCopyPath(string path) => _tools.CopyPath = path;
    internal void SetImagePath(string path) => _tools.SetImage(path);
    internal void SetBusy(bool busy) => _tools.SetBusy(busy);
    internal void SetStatus(string message) => _tools.Status = message;

    internal sealed record CopyRequest(PdfContentRegion Region, string Text, string ImagePath, string Destination);

    private sealed record RegionRow(PdfContentRegion Region)
    {
        public string Kind => Region.Kind == PdfContentKind.Text ? "文字" : "图片";
        public string Label => Region.Text ?? $"{Region.PixelWidth} × {Region.PixelHeight} 像素";
        public string Description => $"{Kind}  {Label}";
        public override string ToString() => Description;
    }

    private sealed class EditTools : Bindable
    {
        private readonly PdfContentEditPane _pane;
        private RegionRow? _selection;
        private int _pageNumber;
        private bool _busy;
        private string _status = "", _replacement = "", _image = "", _copyPath = "";

        internal EditTools(PdfContentEditPane pane)
        {
            _pane = pane;
            Close = new(() => pane.Dismissed?.Invoke(pane, EventArgs.Empty));
            BrowseImage = new(() => pane.BrowseImageRequested?.Invoke(pane, EventArgs.Empty),
                () => !_busy && Selection?.Region.Kind == PdfContentKind.Image);
            BrowseCopy = new(() => pane.BrowseCopyRequested?.Invoke(pane, EventArgs.Empty), () => !_busy && Selection is not null);
            Save = new(() => pane.SaveRequested?.Invoke(pane, new(Selection!.Region, Replacement, _image, CopyPath)),
                () => !_busy && Selection is not null && !string.IsNullOrWhiteSpace(CopyPath) &&
                    (Selection.Region.Kind == PdfContentKind.Text ? !string.IsNullOrWhiteSpace(Replacement) &&
                        Replacement != Selection.Region.Text : _image.Length > 0));
        }

        public WorksCommand Close { get; }
        public WorksCommand BrowseImage { get; }
        public WorksCommand BrowseCopy { get; }
        public WorksCommand Save { get; }
        public ImmutableArray<RegionRow> Rows { get; private set; } = [];
        public string PageLabel => _pageNumber > 0 ? $"第 {_pageNumber} 页 · {Rows.Length} 个可替换对象" : "页面对象";
        public Visibility TextVisibility => UiState.Visible(Selection?.Region.Kind == PdfContentKind.Text);
        public Visibility ImageVisibility => UiState.Visible(Selection?.Region.Kind == PdfContentKind.Image);
        public Visibility SelectionVisibility => UiState.Visible(Selection is not null);
        public Visibility ListVisibility => UiState.Visible(Rows.Length > 0);
        public Visibility StatusVisibility => UiState.Visible(Status.Length > 0);
        public bool CanSelect => !_busy;
        public bool IsReadOnly => _busy;
        public string ImageLabel => _image.Length == 0 ? "PNG 或 JPEG" : Path.GetFileName(_image);
        public string Status { get => _status; set { if (Set(ref _status, value)) Notify(nameof(StatusVisibility)); } }
        public string Replacement { get => _replacement; set { if (Set(ref _replacement, value ?? "")) Save.Requery(); } }
        public string CopyPath { get => _copyPath; set { if (Set(ref _copyPath, value ?? "")) Save.Requery(); } }

        public RegionRow? Selection
        {
            get => _selection;
            set
            {
                if (!Set(ref _selection, value)) return;
                Replacement = value?.Region.Text ?? "";
                SetImage("");
                Status = "";
                Notify(nameof(TextVisibility));
                Notify(nameof(ImageVisibility));
                Notify(nameof(SelectionVisibility));
                BrowseImage.Requery();
                BrowseCopy.Requery();
                Save.Requery();
                _pane.SelectionChanged?.Invoke(_pane, value?.Region);
            }
        }

        internal void ShowPage(int number, PdfContentReport? report, string status)
        {
            Selection = null;
            _pageNumber = number;
            Rows = report?.Regions.Select(region => new RegionRow(region)).ToImmutableArray() ?? [];
            Notify(nameof(Rows));
            Notify(nameof(PageLabel));
            Notify(nameof(ListVisibility));
            Status = report?.UnavailableReason ?? status;
        }

        internal void SetImage(string path)
        {
            _image = path;
            Notify(nameof(ImageLabel));
            Save.Requery();
        }

        internal void SetBusy(bool busy)
        {
            _busy = busy;
            Notify(nameof(IsReadOnly));
            Notify(nameof(CanSelect));
            BrowseImage.Requery();
            BrowseCopy.Requery();
            Save.Requery();
        }
    }
}
