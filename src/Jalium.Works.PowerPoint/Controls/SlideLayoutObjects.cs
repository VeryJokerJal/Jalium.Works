using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Input;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    private sealed partial class LayoutTools
    {
        private readonly HashSet<Guid> _expandedGroups = [];
        private ImmutableArray<SlideObject> _objectRoots;
        private ImmutableArray<SlideObjectLayer> _allLayers = [];
        private SlideObjectLayer[] _visibleLayers = [];
        private Guid? _focusedObject;
        private Guid? _renamingObject;
        private string _objectName = "";

        public WorksCommand RenameObject { get; }
        public WorksCommand SaveObjectName { get; }
        public WorksCommand CancelObjectName { get; }
        public Visibility NameEditorVisibility => UiState.Visible(_renamingObject.HasValue && CanEdit);

        public string ObjectName
        {
            get => _objectName;
            set { if (Set(ref _objectName, value ?? "")) SaveObjectName.Requery(); }
        }

        private SlideObjectLayer? ActiveLayer => Layer(_focusedObject ?? (_owner._selection.Count == 1 ? _owner._picked : null));

        private SlideObjectLayer? Layer(Guid? id)
        {
            if (id is not { } key) return null;
            foreach (var entry in _allLayers)
                if (entry.Object.Id == key) return entry;
            return null;
        }

        private void RefreshObjectLayers(Slide slide)
        {
            if (_objectRoots != slide.Objects)
            {
                bool initialize = _objectRoots.IsDefault;
                _objectRoots = slide.Objects;
                _allLayers = [.. SlideObjectSelection.Layers(slide.Objects)];
                if (initialize && _focusedObject is { } focus) RevealLayer(focus);
                else UpdateVisibleLayers();
            }
            _page = Math.Clamp(_page, 0, Math.Max(0, (_visibleLayers.Length - 1) / PageSize));
            var next = _visibleLayers.AsSpan(_page * PageSize, Math.Min(PageSize, _visibleLayers.Length - _page * PageSize));
            if (Objects.Length != next.Length)
                Objects = CreateRows(next);
            else
                for (int index = 0; index < next.Length; index++)
                    if (Objects[index].Id != next[index].Object.Id)
                    {
                        Objects = CreateRows(next);
                        break;
                    }
            for (int index = 0; index < next.Length; index++)
            {
                var layer = next[index];
                bool selected = _focusedObject == layer.Object.Id || _owner._selection.Contains(layer.Object.Id);
                Objects[index].Update(layer, selected, _expandedGroups.Contains(layer.Object.Id));
            }
            RenameObject.Requery();
            SaveObjectName.Requery();

            ObjectEntry[] CreateRows(ReadOnlySpan<SlideObjectLayer> page)
            {
                var rows = new ObjectEntry[page.Length];
                for (int index = 0; index < page.Length; index++) rows[index] = new(this, page[index].Object.Id);
                return rows;
            }
        }

        private void UpdateVisibleLayers()
        {
            var rows = new List<SlideObjectLayer>();
            int collapsedDepth = int.MaxValue;
            foreach (var layer in _allLayers)
            {
                if (layer.Depth > collapsedDepth) continue;
                rows.Add(layer);
                collapsedDepth = layer.Object.Group is not null && !_expandedGroups.Contains(layer.Object.Id) ? layer.Depth : int.MaxValue;
            }
            _visibleLayers = [.. rows];
        }

        private void ToggleExpansion(Guid id)
        {
            if (!_expandedGroups.Add(id)) _expandedGroups.Remove(id);
            UpdateVisibleLayers();
            Refresh();
        }

        private void ChooseObject(Guid id, bool extend)
        {
            if (Layer(id) is null) return;
            _owner.Picked(null, new SlidePick(id, Mode: extend ? SlidePickMode.Toggle : SlidePickMode.Replace));
        }

        internal void FocusLayer(Guid id)
        {
            if (_focusedObject == id) return;
            EndObjectRename();
            _focusedObject = id;
            RevealLayer(id);
        }

        private void RevealLayer(Guid id)
        {
            for (var layer = Layer(id); layer?.ParentId is { } parent; layer = Layer(parent))
                _expandedGroups.Add(parent);
            UpdateVisibleLayers();
            int row = Array.FindIndex(_visibleLayers, layer => layer.Object.Id == id);
            if (row >= 0) _page = row / PageSize;
        }

        internal SlideObjectLocation? FocusedLocation(Slide slide)
        {
            if (_focusedObject is not { } id) return null;
            if (SlideObjectTree.Find(slide.Objects, id) is { } location) return location;
            ClearLayerFocus();
            return null;
        }

        internal void ClearLayerFocus()
        {
            _focusedObject = null;
            EndObjectRename();
        }

        private void ResetObjectLayers()
        {
            _expandedGroups.Clear();
            _objectRoots = default;
            _allLayers = [];
            _visibleLayers = [];
        }

        private void ToggleObjectVisibility(Guid id)
        {
            if (!CanEdit || !_owner.TryCommitInput() || _owner.CurrentSlide is not { } slide || Layer(id) is not { } layer) return;
            bool hiding = !layer.Object.Hidden;
            var previous = _focusedObject;
            if (hiding && _owner._picked == id && _owner._selection.Count == 1) _focusedObject = id;
            if (!_owner.Execute(new SetSlideObjectProperties(slide.Id, id, Hidden: hiding))) _focusedObject = previous;
        }

        private void BeginObjectRename()
        {
            if (!_owner.TryCommitInput() || ActiveLayer is not { } layer) return;
            _renamingObject = layer.Object.Id;
            ObjectName = SlideObjectSelection.Label(layer.Object);
            Notify(nameof(NameEditorVisibility));
            SaveObjectName.Requery();
            _owner._layoutPane?.FocusObjectName();
        }

        private void ApplyObjectName()
        {
            if (!CanEdit || !_owner.TryCommitInput() || _owner.CurrentSlide is not { } slide || _renamingObject is not { } id) return;
            string next = ObjectName.Trim();
            if (!SlideObjectTree.ValidName(next)) return;
            if (_owner.Execute(new SetSlideObjectProperties(slide.Id, id, Name: next))) EndObjectRename();
        }

        private void EndObjectRename()
        {
            if (_renamingObject is null) return;
            _renamingObject = null;
            Notify(nameof(NameEditorVisibility));
            SaveObjectName.Requery();
        }

        internal void ObjectNameInput(KeyEventArgs args)
        {
            if (args.Handled) return;
            if (args.Key == Key.Enter && SaveObjectName.CanExecute(null)) SaveObjectName.Execute(null);
            else if (args.Key == Key.Escape) EndObjectRename();
            else return;
            args.Handled = true;
        }

        public sealed class ObjectEntry : Bindable
        {
            private string _label = "";
            private bool _selected;
            private bool _expanded;
            private bool _group;
            private bool _hidden;
            private bool _hiddenByAncestor;
            private bool _canExtend;
            private Thickness _indent;

            internal ObjectEntry(LayoutTools owner, Guid id)
            {
                Id = id;
                Activate = new(() => owner.ChooseObject(id, extend: false));
                Toggle = new(() => owner.ChooseObject(id, extend: true));
                Expand = new(() => owner.ToggleExpansion(id));
                ToggleVisibility = new(() => owner.ToggleObjectVisibility(id), () => owner.CanEdit);
            }

            public Guid Id { get; }
            public string Label => _label;
            public bool IsSelected => _selected;
            public Thickness Indent => _indent;
            public Visibility Disclosure => _group ? Visibility.Visible : Visibility.Hidden;
            public string ExpandIcon => _expanded ? "\uE70D" : "\uE76C";
            public string ExpandLabel => _expanded ? "折叠组合" : "展开组合";
            public Visibility Extension => _canExtend ? Visibility.Visible : Visibility.Hidden;
            public string ToggleLabel => _selected ? "移出选区" : "加入选区";
            public string EyeIcon => _hidden || _hiddenByAncestor ? "\uED1A" : "\uE890";
            public string EyeLabel => _hidden ? "显示对象" : "隐藏对象";
            public string EyeTip => _hiddenByAncestor ? EyeLabel + "（上级组合已隐藏）" : EyeLabel;
            public double LabelOpacity => _hidden || _hiddenByAncestor ? .72 : 1;
            public WorksCommand Activate { get; }
            public WorksCommand Toggle { get; }
            public WorksCommand Expand { get; }
            public WorksCommand ToggleVisibility { get; }

            internal void Update(SlideObjectLayer layer, bool selected, bool expanded)
            {
                var item = layer.Object;
                Set(ref _label, SlideObjectSelection.Label(item), nameof(Label));
                Set(ref _indent, new Thickness(Math.Min(5, layer.Depth) * 12, 0, 0, 0), nameof(Indent));
                if (Set(ref _selected, selected, nameof(IsSelected))) Notify(nameof(ToggleLabel));
                if (Set(ref _expanded, expanded, nameof(ExpandIcon))) Notify(nameof(ExpandLabel));
                Set(ref _group, item.Group is not null, nameof(Disclosure));
                Set(ref _canExtend, layer.ParentId is null && !item.Hidden, nameof(Extension));
                bool visibilityChanged = _hidden != item.Hidden || _hiddenByAncestor != layer.HiddenByAncestor;
                _hidden = item.Hidden;
                _hiddenByAncestor = layer.HiddenByAncestor;
                if (visibilityChanged)
                {
                    Notify(nameof(EyeIcon));
                    Notify(nameof(EyeLabel));
                    Notify(nameof(EyeTip));
                    Notify(nameof(LabelOpacity));
                }
                ToggleVisibility.Requery();
            }
        }
    }
}
