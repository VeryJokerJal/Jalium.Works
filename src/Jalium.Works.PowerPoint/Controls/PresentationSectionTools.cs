using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    private sealed class SectionTools : Bindable
    {
        private readonly PowerPointEditor _owner;
        private readonly HashSet<Guid> _collapsed = [];
        private ImmutableArray<PresentationSection> _previousSections;
        private SlideThumbnail? _first;
        private Guid? _selected;
        private string _name = "";
        private bool _open;

        internal SectionTools(PowerPointEditor owner)
        {
            _owner = owner;
            Toggle = new(() => { if (Set(ref _open, !_open, nameof(IsOpen))) Notify(nameof(PanelVisibility)); },
                () => owner._document is not null);
            Add = new(() => AddSection(false), () => CanAdd && owner.CurrentSlide is not null);
            AddEmpty = new(() => AddSection(true), () => CanAdd);
            Rename = new(() => Edit(deck => PowerPointSdk.PlanRenameSection(deck, _selected!.Value, _name)),
                () => CanEditSelection && !string.IsNullOrWhiteSpace(_name) && _name.Trim() != SelectedGroup?.Section?.Name);
            Remove = new(() => Edit(deck => PowerPointSdk.PlanRemoveSection(deck, _selected!.Value)), () => CanEditSelection);
            Earlier = new(() => MoveSection(-1), () => CanEditSelection && SelectedIndex > 0);
            Later = new(() => MoveSection(1), () => CanEditSelection && SelectedIndex < Rows.Count - 1);
            MoveCurrent = new(MoveCurrentSlide, () => CanEditSelection && owner.CurrentSlide is { } slide &&
                SelectedGroup?.Section?.SlideIds.Contains(slide.Id) == false);
        }

        public ObservableCollection<SectionGroup> Rows { get; } = [];
        public WorksCommand Toggle { get; }
        public WorksCommand Add { get; }
        public WorksCommand AddEmpty { get; }
        public WorksCommand Rename { get; }
        public WorksCommand Remove { get; }
        public WorksCommand Earlier { get; }
        public WorksCommand Later { get; }
        public WorksCommand MoveCurrent { get; }
        public bool IsOpen => _open;
        public Visibility PanelVisibility => UiState.Visible(_open);
        public Visibility SelectionVisibility => UiState.Visible(SelectedGroup is not null);
        public string Name { get => _name; set { if (Set(ref _name, value)) Rename.Requery(); } }

        private SectionGroup? SelectedGroup => _selected is { } id ? Rows.FirstOrDefault(row => row.Section?.Id == id) : null;
        private int SelectedIndex => SelectedGroup is { } row ? Rows.IndexOf(row) : -1;
        private bool CanAdd => _owner.CanEdit && _owner._document is { } deck && deck.Sections.Length < PresentationSections.MaximumSections;
        private bool CanEditSelection => _owner.CanEdit && SelectedGroup is not null;

        internal void Reset()
        {
            _collapsed.Clear();
            _previousSections = default;
            _first = null;
            Rows.Clear();
            _selected = null;
            Name = "";
            if (Set(ref _open, false, nameof(IsOpen))) Notify(nameof(PanelVisibility));
            Notify(nameof(SelectionVisibility));
        }

        internal void Refresh(PresentationDocument model, IReadOnlyList<SlideThumbnail> slides)
        {
            if (_previousSections == model.Sections && ReferenceEquals(_first, slides[0])) return;
            _previousSections = model.Sections;
            _first = slides[0];
            Rows.Clear();
            if (model.Sections.IsEmpty)
                Rows.Add(new(this, null, [.. slides], false));
            else
            {
                var byId = slides.ToDictionary(item => item.Slide.Id);
                foreach (var section in model.Sections)
                    Rows.Add(new(this, section, [.. section.SlideIds.Select(id => byId[id])], _collapsed.Contains(section.Id)));
            }
            if (SelectedGroup is { } selected) SelectGroup(selected.Section?.Id);
            else RevealSlide(_owner.CurrentSlide?.Id);
            Notify(nameof(SelectionVisibility));
        }

        internal void RevealSlide(Guid? id)
        {
            var group = id is { } slideId ? Rows.FirstOrDefault(row => row.Section?.SlideIds.Contains(slideId) == true) : null;
            if (group?.Section is { } section)
            {
                _collapsed.Remove(section.Id);
                group.SetCollapsed(false);
                SelectGroup(section.Id);
            }
            else SelectGroup(null);
        }

        internal void Requery()
        {
            Toggle.Requery();
            Add.Requery(); AddEmpty.Requery(); Rename.Requery(); Remove.Requery();
            Earlier.Requery(); Later.Requery(); MoveCurrent.Requery();
        }

        private void SelectGroup(Guid? id)
        {
            _selected = id;
            Name = SelectedGroup?.Section?.Name ?? "";
            foreach (var row in Rows) row.IsSelected = id.HasValue && row.Section?.Id == id;
            Notify(nameof(SelectionVisibility));
            Requery();
        }

        private void ToggleCollapse(SectionGroup group)
        {
            if (group.Section is not { } section) return;
            if (!_collapsed.Add(section.Id)) _collapsed.Remove(section.Id);
            group.SetCollapsed(_collapsed.Contains(section.Id));
            SelectGroup(section.Id);
        }

        private void AddSection(bool empty)
        {
            Guid id = Guid.NewGuid();
            if (Edit(deck => PowerPointSdk.PlanAddSection(deck, id, "未命名节", empty ? null : _owner.CurrentSlide?.Id)))
                SelectGroup(id);
        }

        private void MoveSection(int delta)
        {
            int to = SelectedIndex + delta;
            Edit(deck => PowerPointSdk.PlanMoveSection(deck, _selected!.Value, to));
        }

        private void MoveCurrentSlide()
        {
            Guid? slide = _owner.CurrentSlide?.Id;
            if (slide is { } id && Edit(deck => PowerPointSdk.PlanMoveSlideToSection(deck, id, _selected!.Value))) RevealSlide(id);
        }

        private bool Edit(Func<PresentationDocument, DocumentEdit> prepare)
        {
            if (!_owner.CanEdit || !_owner.TryCommitInput() || _owner._document is not { } deck) return false;
            try { return _owner.Execute(prepare(deck)); }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException)
            {
                _owner.Report?.Invoke(error.Message);
                _owner.SetStatus(error.Message);
                return false;
            }
        }

        internal sealed class SectionGroup : Bindable
        {
            private readonly ImmutableArray<SlideThumbnail> _slides;
            private bool _collapsed, _selected;

            internal SectionGroup(SectionTools owner, PresentationSection? section, ImmutableArray<SlideThumbnail> slides, bool collapsed)
            {
                Section = section;
                _slides = slides;
                _collapsed = collapsed;
                Collapse = new(() => owner.ToggleCollapse(this), () => section is not null && slides.Length > 0);
                Select = new(() => owner.SelectGroup(section?.Id), () => section is not null);
            }

            internal PresentationSection? Section { get; }
            public string Title => string.IsNullOrWhiteSpace(Section?.Name) ? "未命名节" : Section.Name;
            public string Count => _slides.Length.ToString(CultureInfo.CurrentCulture);
            public string AccessibleTitle => $"选择节 {Title}，{Count} 张幻灯片";
            public string CollapseGlyph => _collapsed ? "\uE76C" : "\uE70D";
            public string CollapseName => (_collapsed ? "展开节 " : "折叠节 ") + Title;
            public Visibility HeaderVisibility => UiState.Visible(Section is not null);
            public ImmutableArray<SlideThumbnail> Thumbnails => _collapsed ? [] : _slides;
            public WorksCommand Collapse { get; }
            public WorksCommand Select { get; }
            public bool IsSelected { get => _selected; set => Set(ref _selected, value); }

            internal void SetCollapsed(bool collapsed)
            {
                if (!Set(ref _collapsed, collapsed, nameof(Thumbnails))) return;
                Notify(nameof(CollapseGlyph)); Notify(nameof(CollapseName));
            }
        }
    }
}
