using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

/// <summary>A replaceable editor template for selection, reference lines and alignment commands.</summary>
[TemplatePart(Name = "PART_LayoutSurface", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_DesignSurface", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_ObjectName", Type = typeof(TextBox))]
public sealed class SlideLayoutPane : Control
{
    private static readonly DependencyPropertyKey TemplateStateKey = DependencyProperty.RegisterReadOnly(
        nameof(TemplateState), typeof(object), typeof(SlideLayoutPane), new PropertyMetadata(null));
    public static readonly DependencyProperty TemplateStateProperty = TemplateStateKey.DependencyProperty;
    public object? TemplateState => GetValue(TemplateStateProperty);
    private FrameworkElement? _surface;
    private FrameworkElement? _designSurface;
    private TextBox? _objectName;
    private Action<KeyEventArgs>? _objectNameInput;
    private object? _designState;

    static SlideLayoutPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(SlideLayoutPane),
        new FrameworkPropertyMetadata(typeof(SlideLayoutPane)));

    public override void OnApplyTemplate()
    {
        _surface?.ClearValue(DataContextProperty);
        _designSurface?.ClearValue(DataContextProperty);
        if (_objectName is not null) _objectName.KeyDown -= ObjectNameKeyDown;
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_LayoutSurface") as FrameworkElement;
        _designSurface = GetTemplateChild("PART_DesignSurface") as FrameworkElement;
        _objectName = GetTemplateChild("PART_ObjectName") as TextBox;
        if (_objectName is not null) _objectName.KeyDown += ObjectNameKeyDown;
        if (_surface is not null) _surface.DataContext = TemplateState;
        if (_designSurface is not null) _designSurface.DataContext = _designState;
    }

    internal void SetTemplateState(object? state, object? designState = null, Action<KeyEventArgs>? objectNameInput = null)
    {
        SetValue(TemplateStateKey, state);
        _objectNameInput = objectNameInput;
        _designState = designState;
        if (_surface is not null) _surface.DataContext = state;
        if (_designSurface is not null) _designSurface.DataContext = designState;
    }

    internal void FocusObjectName()
    {
        if (_objectName is null) return;
        _objectName.Focus();
        _objectName.SelectAll();
    }

    private void ObjectNameKeyDown(object sender, KeyEventArgs args) => _objectNameInput?.Invoke(args);
}

public partial class PowerPointEditor
{
    private enum LayoutTab { Objects, Guides, Design }
    private SlideLayoutPane? _layoutPane;

    private void ToggleLayoutPane()
    {
        if (_layoutPane is null || !TryCommitInput()) return;
        if (_tools.Layout.IsOpen) { _tools.Layout.Close(); return; }
        ShowLayoutTab(LayoutTab.Objects);
    }

    private void ToggleDesignPane()
    {
        if (_layoutPane is null || !TryCommitInput()) return;
        if (_tools.Layout.IsOpen && _tools.Layout.IsDesignTab) { _tools.Layout.Close(); return; }
        ShowLayoutTab(LayoutTab.Design);
    }

    private void ShowLayoutTab(LayoutTab tab)
    {
        if (_tools.Transitions.IsOpen) _tools.Transitions.Toggle();
        _tools.Review.Close(); _tools.Comments.Close(); _tools.Animations.Close(); _tools.Charts.Close();
        _tools.ReadingOrder.Close(); _tools.Media.Close(); _tools.RichText.Close(); _tools.Equations.Close();
        _tools.Layout.Open(tab);
    }

    private sealed partial class LayoutTools : Bindable
    {
        private const int PageSize = 26;
        private readonly PowerPointEditor _owner;
        private SlideViewSettings? _view;
        private Guid? _slideId, _guideId;
        private int _page, _guideAxis, _target;
        private LayoutTab _tab;
        private string _gridWidth = "4", _gridHeight = "4", _guideLocation = "", _status = "";
        private ObjectEntry[] _objects = [];
        private GuideEntry[] _guides = [];

        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ObjectEntry))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(GuideEntry))]
        internal LayoutTools(PowerPointEditor owner)
        {
            _owner = owner;
            Design = new(owner);
            Dismiss = new(owner.ToggleLayoutPane);
            ObjectsTab = new(() => SetTab(LayoutTab.Objects));
            GuidesTab = new(() => SetTab(LayoutTab.Guides));
            DesignTab = new(() => SetTab(LayoutTab.Design));
            Previous = new(() => { _page--; Refresh(); }, () => _page > 0);
            Next = new(() => { _page++; Refresh(); }, () => (_page + 1) * PageSize < Count);
            SelectAll = new(ChooseAll, () => Count > 0);
            Deselect = new(() => owner.Picked(null, new SlidePick(null)), () => _focusedObject.HasValue || !owner._selection.IsEmpty);
            Group = new(GroupSelection, CanGroup);
            Ungroup = new(UngroupSelection, () => CanEdit && GeometryObject?.Group is not null);
            FlipHorizontal = new(() => Flip(horizontal: true), CanFlip);
            FlipVertical = new(() => Flip(horizontal: false), CanFlip);
            BringForward = new(() => MoveLayer(1), () => CanMoveLayer(1));
            SendBackward = new(() => MoveLayer(-1), () => CanMoveLayer(-1));
            RenameObject = new(BeginObjectRename, () => CanEdit && ActiveLayer is not null);
            SaveObjectName = new(ApplyObjectName, () => CanEdit && _renamingObject is not null && SlideObjectTree.ValidName(ObjectName.Trim()));
            CancelObjectName = new(EndObjectRename);
            Arrange = new(value => { if (Operation(value, out var kind)) ApplyArrangement(kind); }, value =>
                CanEdit && Operation(value, out var operation) && GeometryCount >=
                (SlideObjectLayout.IsDistribution(operation) ? 3 : Target == 1 ? 1 : 2));
            ToggleSetting = new(ChangeOption, _ => CanEdit);
            SaveGrid = new(UpdateGrid, () => CanEdit);
            SaveGuide = new(UpdateGuide, () => CanEdit && (_guideId is not null || View.Guides.Length < SlideViewSettings.MaximumGuides));
            AddCenter = new(AddCenterGuides, () => CanEdit && View.Guides.Length < SlideViewSettings.MaximumGuides);
            NewGuide = new(ResetGuide, () => _guideId is not null);
        }

        public string[] Targets { get; } = ["所选对象", "幻灯片"];
        public string[] GuideAxes { get; } = ["竖直参考线", "水平参考线"];
        public bool IsOpen { get; private set; }
        public bool IsObjectsTab => _tab == LayoutTab.Objects;
        public bool IsGuidesTab => _tab == LayoutTab.Guides;
        public bool IsDesignTab => _tab == LayoutTab.Design;
        public bool LayoutOpen => IsOpen && !IsDesignTab;
        public bool DesignOpen => IsOpen && IsDesignTab;
        public string Heading => IsDesignTab ? "母版与主题" : "布局";
        public bool CanEdit => _owner.CanEdit;
        public bool IsReadOnly => !CanEdit;
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility ObjectsVisibility => UiState.Visible(IsObjectsTab);
        public Visibility GuidesVisibility => UiState.Visible(IsGuidesTab);
        public Visibility DesignVisibility => UiState.Visible(IsDesignTab);
        public Visibility SummaryVisibility => UiState.Visible(!IsDesignTab);
        public Visibility PagesVisibility => UiState.Visible(Count > PageSize);
        public Visibility EmptyVisibility => UiState.Visible(Count == 0);
        public Visibility ObjectActionsVisibility => UiState.Visible(Count > 0);
        public Visibility CopyTableVisibility => _owner._tools.Table.CopyVisibility;
        public string Summary => $"已选 {(_focusedObject.HasValue ? 1 : _owner._selection.Count)} 项 · 共 {_allLayers.Length} 项";
        public string PageLabel => $"{_page + 1} / {Math.Max(1, (Count + PageSize - 1) / PageSize)}";
        public int Target { get => _target; set { if (Set(ref _target, value)) Arrange.Requery(); } }
        public bool Grid => View.ShowGrid;
        public bool Rulers => View.ShowRulers;
        public bool Guides => View.ShowGuides;
        public bool GridSnap => View.SnapToGrid;
        public bool GuideSnap => View.SnapToGuides;
        public bool ObjectSnap => View.SnapToObjects;
        public string GridWidth { get => _gridWidth; set => Set(ref _gridWidth, value); }
        public string GridHeight { get => _gridHeight; set => Set(ref _gridHeight, value); }
        public int GuideAxis { get => _guideAxis; set => Set(ref _guideAxis, value); }
        public string GuideLocation { get => _guideLocation; set => Set(ref _guideLocation, value); }
        public string GuideAction => _guideId is null ? "添加参考线" : "更新参考线";
        public string Status { get => _status; private set => Set(ref _status, value); }
        public ObjectEntry[] Objects { get => _objects; private set => Set(ref _objects, value); }
        public GuideEntry[] GuideRows { get => _guides; private set => Set(ref _guides, value); }
        public WorksCommand Dismiss { get; }
        public WorksCommand ObjectsTab { get; }
        public WorksCommand GuidesTab { get; }
        public WorksCommand DesignTab { get; }
        public DesignTools Design { get; }
        public WorksCommand Previous { get; }
        public WorksCommand Next { get; }
        public WorksCommand SelectAll { get; }
        public WorksCommand Deselect { get; }
        public WorksCommand CopyTable => _owner._tools.Table.CopyCommand;
        public WorksCommand Group { get; }
        public WorksCommand Ungroup { get; }
        public WorksCommand FlipHorizontal { get; }
        public WorksCommand FlipVertical { get; }
        public WorksCommand BringForward { get; }
        public WorksCommand SendBackward { get; }
        public bool IsFlippedHorizontally => GeometryObject?.FlipHorizontal == true;
        public bool IsFlippedVertically => GeometryObject?.FlipVertical == true;
        public WorksCommand Arrange { get; }
        public WorksCommand ToggleSetting { get; }
        public WorksCommand SaveGrid { get; }
        public WorksCommand SaveGuide { get; }
        public WorksCommand AddCenter { get; }
        public WorksCommand NewGuide { get; }

        private int Count => _visibleLayers.Length;
        private SlideViewSettings View => _owner._document?.ViewSettings ?? SlideViewSettings.Default;
        private int GeometryCount => _owner.SelectedGroupMember is not null ? 1 : _owner._selection.Count;
        private SlideObject? GeometryObject => GeometryCount == 1 ? _owner.SelectedGroupMember?.Projected ?? _owner.SelectedObject : null;

        internal void Open(LayoutTab tab)
        {
            IsOpen = true;
            SetTab(tab);
            Notify(nameof(Visibility));
            Notify(nameof(LayoutOpen));
            Notify(nameof(DesignOpen));
            _owner._tools.NotifyInspectorMode();
            Refresh();
        }

        internal void Close()
        {
            if (!IsOpen) return;
            IsOpen = false;
            Status = "";
            Design.Clear();
            _slideId = null;
            _view = null;
            ResetObjectLayers();
            ResetGuide();
            Notify(nameof(Visibility));
            Notify(nameof(LayoutOpen));
            Notify(nameof(DesignOpen));
            _owner._tools.NotifyInspectorMode();
        }

        internal void Refresh()
        {
            if (!IsOpen || _owner.CurrentSlide is not { } slide) return;
            if (IsDesignTab)
            {
                Design.Refresh();
                return;
            }
            if (_slideId != slide.Id)
            {
                _slideId = slide.Id;
                _page = 0;
                ResetObjectLayers();
            }
            RefreshObjectLayers(slide);
            if (_view != View)
            {
                if (_view is null || _view.GridWidth != View.GridWidth) GridWidth = Number(View.GridWidth);
                if (_view is null || _view.GridHeight != View.GridHeight) GridHeight = Number(View.GridHeight);
                var previous = _view;
                _view = View;
                if (_guideId is { } id)
                {
                    if (SlideGuideLayout.Find(View, id) is not { } guide) ResetGuide();
                    else if (previous is not null && SlideGuideLayout.Find(previous, id) != guide) LoadGuide(guide);
                }
                GuideRows = View.Guides.Select(guide => new GuideEntry(this, guide)).ToArray();
                foreach (string property in new[] { nameof(Grid), nameof(Rulers), nameof(Guides), nameof(GridSnap), nameof(GuideSnap), nameof(ObjectSnap) }) Notify(property);
            }
            foreach (string property in new[] { nameof(Summary), nameof(PageLabel), nameof(PagesVisibility), nameof(EmptyVisibility),
                nameof(ObjectActionsVisibility), nameof(CopyTableVisibility), nameof(CanEdit), nameof(IsReadOnly) }) Notify(property);
            Notify(nameof(IsFlippedHorizontally)); Notify(nameof(IsFlippedVertically));
            foreach (var action in new[] { Previous, Next, SelectAll, Deselect, Group, Ungroup, FlipHorizontal, FlipVertical,
                BringForward, SendBackward, Arrange, ToggleSetting, SaveGrid, SaveGuide, AddCenter, NewGuide }) action.Requery();
        }

        private void SetTab(LayoutTab tab)
        {
            if (_tab == tab) return;
            _tab = tab;
            Status = "";
            foreach (string property in new[] { nameof(Heading), nameof(IsObjectsTab), nameof(IsGuidesTab), nameof(IsDesignTab),
                nameof(LayoutOpen), nameof(DesignOpen), nameof(ObjectsVisibility), nameof(GuidesVisibility), nameof(DesignVisibility), nameof(SummaryVisibility) })
                Notify(property);
            Refresh();
        }

        private void ChooseAll()
        {
            if (!_owner.TryCommitInput() || _owner.CurrentSlide is not { } slide) return;
            ClearLayerFocus();
            _owner._selection = slide.Objects.Where(item => !item.Hidden).Select(item => item.Id).ToImmutableHashSet();
            _owner._picked = slide.Objects.LastOrDefault(item => !item.Hidden)?.Id;
            _owner._tableSelection = _owner._tableFocus = _owner._tableAnchor = null;
            _owner.UpdateStage(refreshThumbnails: false);
        }

        private bool CanGroup() => CanEdit && _owner._selection.Count >= 2 && _owner.CurrentSlide is { } slide &&
            slide.Objects.Where(item => _owner._selection.Contains(item.Id)).All(item => item.Design?.PlaceholderIndex is null);

        private void GroupSelection()
        {
            if (!_owner.TryCommitInput() || !CanGroup() || _owner.CurrentSlide is not { } slide) return;
            var id = Guid.NewGuid();
            var names = SlideObjectTree.All(slide.Objects).Select(item => item.Group?.Name).OfType<string>().ToHashSet(StringComparer.Ordinal);
            int number = 1;
            while (names.Contains($"组合 {number}")) number++;
            if (!_owner.Execute(new GroupSlideObjects(slide.Id, id, [.. _owner._selection], $"组合 {number}"))) return;
            _owner.Picked(null, new SlidePick(id));
            Status = "已组合所选对象。";
        }

        private void UngroupSelection()
        {
            if (!_owner.TryCommitInput() || _owner.CurrentSlide is not { } slide || GeometryObject is not { Group: { } group } item)
                return;
            bool nested = _owner.SelectedGroupMember is not null;
            if (!_owner.Execute(new UngroupSlideObject(slide.Id, item.Id))) return;
            if (nested) _owner.Picked(null, new SlidePick(group.Children.LastOrDefault(child => !child.Hidden)?.Id));
            else
            {
                _owner._selection = group.Children.Where(child => !child.Hidden).Select(child => child.Id).ToImmutableHashSet();
                _owner._picked = group.Children.LastOrDefault(child => !child.Hidden)?.Id;
                _owner.UpdateStage(refreshThumbnails: false);
            }
            Status = "已取消组合。";
        }

        private bool CanFlip() => CanEdit && GeometryObject is { Kind: not (SlideObjectKind.Table or SlideObjectKind.Chart or SlideObjectKind.Media) };

        private void Flip(bool horizontal)
        {
            if (!_owner.TryCommitInput() || !CanFlip() || _owner.CurrentSlide is not { } slide || GeometryObject is not { } item)
                return;
            var selection = new SlideLayoutSelection(slide, ImmutableHashSet.Create(item.Id));
            var flipped = selection.TryApply(shape => shape with
            {
                FlipHorizontal = horizontal ^ shape.FlipHorizontal,
                FlipVertical = !horizontal ^ shape.FlipVertical
            });
            if (flipped is not null && _owner.ChangeSlide(flipped))
                Status = horizontal ? "已水平翻转。" : "已垂直翻转。";
        }

        private bool CanMoveLayer(int movement) => CanEdit && ActiveLayer is { } layer &&
            (uint)(layer.Index + movement) < (uint)layer.SiblingCount;

        private void MoveLayer(int movement)
        {
            if (!_owner.TryCommitInput() || !CanMoveLayer(movement) || _owner.CurrentSlide is not { } slide || ActiveLayer is not { } layer)
                return;
            if (!_owner.Execute(new SetSlideObjectProperties(slide.Id, layer.Object.Id, LayerIndex: layer.Index + movement))) return;
            int row = Array.FindIndex(_visibleLayers, item => item.Object.Id == layer.Object.Id);
            if (row >= 0 && row / PageSize != _page)
            {
                _page = row / PageSize;
                Refresh();
            }
            Status = movement > 0 ? "已上移一层。" : "已下移一层。";
        }

        private void ApplyArrangement(SlideArrangeKind kind)
        {
            if (!_owner.TryCommitInput() || _owner.CurrentSlide is not { } slide || _owner._document is not { } deck) return;
            try
            {
                var ids = _owner.SelectedGroupMember is { } member ? ImmutableHashSet.Create(member.Source.Id) : _owner._selection;
                var arranged = SlideObjectLayout.Arrange(slide, ids, kind,
                    Target == 1 ? SlideAlignmentTarget.Slide : SlideAlignmentTarget.Selection, deck.Width, deck.Height);
                if (_owner.ChangeSlide(arranged)) Status = SlideObjectLayout.IsDistribution(kind) ? "已等距分布。" : "已对齐对象。";
            }
            catch (Exception error) when (error is ArgumentException or InvalidDataException) { Status = error.Message; }
        }

        private void ChangeOption(object? option)
        {
            var current = View;
            var settings = option switch
            {
                "grid" => current with { ShowGrid = !current.ShowGrid }, "rulers" => current with { ShowRulers = !current.ShowRulers },
                "guides" => current with { ShowGuides = !current.ShowGuides }, "grid-snap" => current with { SnapToGrid = !current.SnapToGrid },
                "guide-snap" => current with { SnapToGuides = !current.SnapToGuides }, "object-snap" => current with { SnapToObjects = !current.SnapToObjects },
                _ => current
            };
            Save(settings, "已更新布局设置。");
        }

        private void UpdateGrid()
        {
            if (!InspectorNumber(GridWidth, out double width) || !InspectorNumber(GridHeight, out double height) ||
                !SlideViewSettings.ValidInterval(width) || !SlideViewSettings.ValidInterval(height))
            { Status = "横向和纵向网格间距需要填写 1–1,440 磅。"; return; }
            Save(View with { GridWidth = width, GridHeight = height }, "已保存网格间距。");
        }

        private void UpdateGuide()
        {
            if (GuideAxis is < 0 or > 1 || !InspectorNumber(GuideLocation, out double position) || position is < -14_400 or > 14_400)
            { Status = "请输入参考线位置，范围为 −14,400 至 14,400 磅。"; return; }
            var guide = new SlideGuide(_guideId ?? Guid.NewGuid(), (SlideGuideOrientation)GuideAxis, position);
            if (Save(SlideGuideLayout.SetGuide(View, guide), "已保存参考线。")) ResetGuide();
        }

        private void AddCenterGuides()
        {
            if (_owner._document is not { } deck) return;
            var view = View;
            var guides = view.Guides.ToBuilder();
            Add(SlideGuideOrientation.Vertical, deck.Width / 2);
            Add(SlideGuideOrientation.Horizontal, deck.Height / 2);
            Save(view with { Guides = guides.ToImmutable(), ShowGuides = true }, "已显示中心参考线。");

            void Add(SlideGuideOrientation axis, double position)
            {
                int coordinate = SlideViewSettings.NativeCoordinate(position);
                if (guides.Count < SlideViewSettings.MaximumGuides && !guides.Any(guide => guide.Orientation == axis &&
                    SlideViewSettings.NativeCoordinate(guide.Position) == coordinate)) guides.Add(new(Guid.NewGuid(), axis, coordinate / 8d));
            }
        }

        private bool Save(SlideViewSettings settings, string success)
        {
            try { settings.Validate(); }
            catch (InvalidDataException error) { Status = error.Message; return false; }
            if (_owner.Execute(new SetPresentationView(settings))) { Status = success; return true; }
            return false;
        }

        private void LoadGuide(SlideGuide guide)
        {
            _guideId = guide.Id;
            GuideAxis = (int)guide.Orientation;
            GuideLocation = Number(guide.Position);
            _owner._stage?.SelectGuide(guide.Id);
            Notify(nameof(GuideAction)); SaveGuide.Requery(); NewGuide.Requery();
        }

        private void ResetGuide()
        {
            _guideId = null;
            GuideLocation = "";
            Notify(nameof(GuideAction)); SaveGuide.Requery(); NewGuide.Requery();
        }

        private static bool Operation(object? value, out SlideArrangeKind kind) => Enum.TryParse(value as string, out kind) && Enum.IsDefined(kind);
        private static string Number(double value) => value.ToString("0.###", CultureInfo.CurrentCulture);

        public sealed class GuideEntry
        {
            internal GuideEntry(LayoutTools owner, SlideGuide guide)
            {
                Label = $"{(guide.Orientation == SlideGuideOrientation.Vertical ? "竖直" : "水平")} · {Number(guide.Position)} pt";
                Edit = new(() => owner.LoadGuide(guide));
                Remove = new(() => owner.Save(SlideGuideLayout.RemoveGuide(owner.View, guide.Id), "已移除参考线。"), () => owner.CanEdit);
            }
            public string Label { get; }
            public WorksCommand Edit { get; }
            public WorksCommand Remove { get; }
        }


    }
}
