using System.Globalization;
using Jalium.UI;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    private sealed partial class DesignTools : Bindable
    {
        private static readonly string[] SlotNames = ["深色 1", "浅色 1", "深色 2", "浅色 2",
            "强调色 1", "强调色 2", "强调色 3", "强调色 4", "强调色 5", "强调色 6", "链接", "访问过的链接"];
        private readonly PowerPointEditor _owner;
        private PresentationDesign? _design;
        private Guid? _slideId, _assignedLayout;
        private int _layoutIndex = -1, _slotIndex = 4, _placeholderIndex = -1;
        private string _color = "", _background = "", _headingFont = "", _bodyFont = "", _status = "";
        private string _left = "", _top = "", _width = "", _height = "", _size = "";

        internal DesignTools(PowerPointEditor owner)
        {
            _owner = owner;
            Decoration = new(this);
            PlaceholderLayout = new(this);
            ColorVariants = new(this);
            Library = new(this);
            Initialize = new(CreateDesign, () => CanEdit && _design is null);
            ApplyLayout = new(ChangeLayout, () => CanApplyLayout);
            UseInheritedBackground = new(ResetBackground, () => CanRestoreBackground);
            ApplyTheme = new(ChangeTheme, () => CanEdit && Theme is not null);
            ApplyMaster = new(ChangeMaster, () => CanEdit && Master is not null);
        }

        public WorksCommand Initialize { get; }
        public WorksCommand ApplyLayout { get; }
        public WorksCommand UseInheritedBackground { get; }
        public WorksCommand ApplyTheme { get; }
        public WorksCommand ApplyMaster { get; }
        public ArtworkTools Decoration { get; }
        public PlaceholderLayoutTools PlaceholderLayout { get; }
        public ColorSchemeTools ColorVariants { get; }
        public DesignLibraryTools Library { get; }
        public bool CanEdit => _owner.CanEdit;
        public bool IsReadOnly => !CanEdit;
        public Visibility Empty => UiState.Visible(_design is null);
        public Visibility Ready => UiState.Visible(_design is not null);
        public Visibility PlaceholderVisibility => UiState.Visible(Placeholder is not null);
        public Visibility LayoutActionVisibility => UiState.Visible(CanApplyLayout);
        public Visibility LayoutActionsVisibility => UiState.Visible(CanApplyLayout || CanRestoreBackground);
        public Visibility BackgroundOverrideVisibility => UiState.Visible(CanRestoreBackground);
        public string Context => Master is { } master && Theme is { } theme ? $"{master.Name} · {theme.Name}" : "";
        public string Usage
        {
            get
            {
                if (_owner._document is not { } deck || Master is not { } master || _design is not { } design) return "";
                var layouts = design.Layouts.Where(layout => layout.MasterId == master.Id).Select(layout => layout.Id).ToHashSet();
                return $"此母版用于 {deck.Slides.Count(slide => slide.Design is { } binding && layouts.Contains(binding.LayoutId))} 张幻灯片";
            }
        }
        public string[] LayoutNames { get; private set; } = [];
        public string[] ColorNames => SlotNames;
        public string[] PlaceholderNames { get; private set; } = [];
        public string Status { get => _status; private set => Set(ref _status, value); }

        public int LayoutIndex
        {
            get => _layoutIndex;
            set { if ((uint)value < (uint)LayoutNames.Length && Set(ref _layoutIndex, value)) LoadLayout(); }
        }
        public int SlotIndex
        {
            get => _slotIndex;
            set { if ((uint)value < (uint)SlotNames.Length && Set(ref _slotIndex, value)) LoadColor(); }
        }
        public int PlaceholderIndex
        {
            get => _placeholderIndex;
            set { if ((uint)value < (uint)PlaceholderNames.Length && Set(ref _placeholderIndex, value)) LoadPlaceholder(); }
        }
        public string ColorValue
        {
            get => _color;
            set { if (Set(ref _color, value ?? "")) Notify(nameof(Swatch)); }
        }
        public Brush Swatch => UiState.Brush(ColorValue);
        public string BackgroundValue { get => _background; set => Set(ref _background, value ?? ""); }
        public string HeadingFont { get => _headingFont; set => Set(ref _headingFont, value ?? ""); }
        public string BodyFont { get => _bodyFont; set => Set(ref _bodyFont, value ?? ""); }
        public string Left { get => _left; set => Set(ref _left, value ?? ""); }
        public string Top { get => _top; set => Set(ref _top, value ?? ""); }
        public string Width { get => _width; set => Set(ref _width, value ?? ""); }
        public string Height { get => _height; set => Set(ref _height, value ?? ""); }
        public string Size { get => _size; set => Set(ref _size, value ?? ""); }

        private SlideLayoutDesign? Layout => _design is { } design && (uint)LayoutIndex < (uint)design.Layouts.Length ? design.Layouts[LayoutIndex] : null;
        private SlideMasterDesign? Master => _design?.Masters.FirstOrDefault(master => master.Id == Layout?.MasterId);
        private SlideThemeDesign? Theme => _design?.Themes.FirstOrDefault(theme => theme.Id == Master?.ThemeId);
        private SlidePlaceholderDefinition? Placeholder => Master is { } master && (uint)PlaceholderIndex < (uint)master.Placeholders.Length
            ? master.Placeholders[PlaceholderIndex] : null;
        private string? Slot => (uint)SlotIndex < (uint)SlideDesignProjection.ColorSlots.Length ? SlideDesignProjection.ColorSlots[SlotIndex] : null;
        private bool CanRestoreBackground => CanEdit && _owner.CurrentSlide?.Design?.Background is not null;
        private bool CanApplyLayout => CanEdit && Layout is { } layout && _assignedLayout != layout.Id;

        internal void Refresh()
        {
            var slide = _owner.CurrentSlide;
            var next = _owner._document?.Design;
            if (!ReferenceEquals(_design, next) || _slideId != slide?.Id || _assignedLayout != slide?.Design?.LayoutId)
            {
                bool moved = _slideId != slide?.Id || _assignedLayout != slide?.Design?.LayoutId;
                var selection = moved ? slide?.Design?.LayoutId : Layout?.Id;
                _design = next;
                _slideId = slide?.Id;
                _assignedLayout = slide?.Design?.LayoutId;
                var masters = next is { Masters.Length: > 1 } ? next.Masters.ToDictionary(master => master.Id, master => master.Name) : null;
                LayoutNames = next is null ? [] : next.Layouts.Select(layout => masters is null ? layout.Name : $"{masters[layout.MasterId]} · {layout.Name}").ToArray();
                Notify(nameof(LayoutNames));
                _layoutIndex = next is null ? -1 : Math.Max(0, next.Layouts.IndexOf(next.Layouts.FirstOrDefault(layout => layout.Id == selection)!));
                Notify(nameof(LayoutIndex));
                LoadLayout();
                Notify(nameof(Ready));
                Notify(nameof(Empty));
            }
            Notify(nameof(Usage));
            Notify(nameof(CanEdit));
            Notify(nameof(IsReadOnly));
            Decoration.Refresh();
            PlaceholderLayout.Refresh();
            ColorVariants.Refresh();
            Library.Refresh();
            Requery();
        }

        internal void Clear()
        {
            Status = "";
            Decoration.Close();
            PlaceholderLayout.Close();
            ColorVariants.Close();
            Library.Close();
        }

        private void LoadLayout()
        {
            PlaceholderNames = Master is { } master ? master.Placeholders.Select(item => PlaceholderLabel(item.Type, item.Index)).ToArray() : [];
            Notify(nameof(PlaceholderNames));
            _placeholderIndex = PlaceholderNames.Length == 0 ? -1 : Math.Clamp(_placeholderIndex, 0, PlaceholderNames.Length - 1);
            Notify(nameof(PlaceholderIndex));
            LoadPlaceholder();
            LoadColor();
            HeadingFont = Theme?.MajorLatinFont ?? "";
            BodyFont = Theme?.MinorLatinFont ?? "";
            BackgroundValue = Master?.Background?.Value ?? "";
            Notify(nameof(Context));
            Notify(nameof(Usage));
            Decoration.Refresh();
            PlaceholderLayout.Refresh();
            ColorVariants.Refresh();
            Library.Refresh();
            Requery();
        }

        private void SelectLayout(Guid id)
        {
            if (_design is { } design)
                LayoutIndex = design.Layouts.IndexOf(design.Layouts.FirstOrDefault(layout => layout.Id == id)!);
        }

        private void LoadColor() => ColorValue = Theme is { } theme && Slot is { } slot ? theme.Colors[slot] : "";

        private void LoadPlaceholder()
        {
            var geometry = Placeholder?.Formatting.Bounds;
            Left = Number(geometry?.X);
            Top = Number(geometry?.Y);
            Width = Number(geometry?.Width);
            Height = Number(geometry?.Height);
            Size = Number(Placeholder?.Formatting.PointSize);
            Notify(nameof(PlaceholderVisibility));
        }

        private void CreateDesign()
        {
            if (!_owner.TryCommitInput() || _owner._document is not { } deck) return;
            var design = PowerPointSdk.CreateDesign(deck);
            Run(new SetPresentationDesign(design, design.Layouts[0].Id), "已建立母版和版式。");
        }

        private void ChangeLayout()
        {
            if (_owner.TryCommitInput() && _owner.CurrentSlide is { } slide && Layout is { } layout)
                Run(new SetPresentationSlideLayout(slide.Id, layout.Id), "已应用版式。");
        }

        private void ResetBackground()
        {
            if (_owner.TryCommitInput() && _owner.CurrentSlide is { Design: { } binding } slide &&
                _owner.ChangeSlide(slide with { Design = binding with { Background = null } }))
                Status = "已恢复版式或母版背景。";
        }

        private void ChangeTheme()
        {
            if (!_owner.TryCommitInput() || _design is not { } design || Theme is not { } theme || Slot is not { } slot) return;
            if (!SlideDesignProjection.IsRgb(ColorValue.Trim()))
            { Status = "颜色请输入 #RRGGBB。"; return; }
            string? heading = Font(HeadingFont), body = Font(BodyFont);
            if (heading is { Length: > 127 } || body is { Length: > 127 } ||
                heading?.Any(char.IsControl) == true || body?.Any(char.IsControl) == true ||
                heading?.StartsWith('+') == true || body?.StartsWith('+') == true)
            { Status = "请输入有效的字体名称。"; return; }
            var changed = theme with { Colors = theme.Colors.SetItem(slot, ColorValue.Trim().ToUpperInvariant()),
                MajorLatinFont = heading, MinorLatinFont = body };
            if (changed == theme) return;
            Run(new SetPresentationDesign(design with { Themes = design.Themes.Replace(theme, changed) }), "已更新关联页面的主题。");

            static string? Font(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        private void ChangeMaster()
        {
            if (!_owner.TryCommitInput() || _design is not { } design || Master is not { } master) return;
            string background = BackgroundValue.Trim();
            SlidePaint? paint = background.Length == 0 ? null : SlideDesignProjection.IsRgb(background)
                ? new(background.ToUpperInvariant()) : new(background, FromTheme: true);
            if (!SlideDesignProjection.ValidPaint(paint))
            { Status = "背景请输入 #RRGGBB 或主题颜色槽，例如 bg1。"; return; }
            if (paint?.Value == master.Background?.Value) paint = master.Background;
            var changed = master with { Background = paint };
            if (Placeholder is { } placeholder)
            {
                LogicalBounds? bounds = null;
                if (Left.Length + Top.Length + Width.Length + Height.Length != 0)
                {
                    if (!InspectorNumber(Left, out double left) || !InspectorNumber(Top, out double top) ||
                        !InspectorNumber(Width, out double width) || !InspectorNumber(Height, out double height) ||
                        width is < 1 or > 14_400 || height is < 1 or > 14_400)
                    { Status = "占位符的位置和尺寸需要填写有效的磅值。"; return; }
                    bounds = new(left, top, width, height);
                }
                double? points = null;
                if (!string.IsNullOrWhiteSpace(Size))
                {
                    if (!InspectorNumber(Size, out double fontSize) || fontSize is < 1 or > 400)
                    { Status = "字号范围为 1–400 磅。"; return; }
                    points = fontSize;
                }
                changed = changed with { Placeholders = changed.Placeholders.Replace(placeholder,
                    placeholder with { Formatting = placeholder.Formatting with { Bounds = bounds, PointSize = points } }) };
            }
            Run(new SetPresentationDesign(design with { Masters = design.Masters.Replace(master, changed) }), "已更新母版，关联页保留局部覆盖。");
        }

        private void Run(DocumentEdit edit, string success)
        {
            if (_owner.Execute(edit)) Status = success;
        }

        private void Requery()
        {
            Notify(nameof(LayoutActionVisibility));
            Notify(nameof(LayoutActionsVisibility));
            Notify(nameof(BackgroundOverrideVisibility));
            Initialize.Requery();
            ApplyLayout.Requery();
            UseInheritedBackground.Requery();
            ApplyTheme.Requery();
            ApplyMaster.Requery();
        }

        private static string Number(double? value) => value?.ToString("0.###", CultureInfo.CurrentCulture) ?? "";
        private static string PlaceholderLabel(string type, uint index) => $"{(type switch
        {
            "title" or "ctrTitle" => "标题", "subTitle" => "副标题", "body" or "obj" => "正文", "ftr" => "页脚",
            "sldNum" => "页码", "dt" => "日期", _ => type
        })} · {index}";
    }
}
