using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    private sealed partial class DesignTools
    {
        internal sealed class DesignLibraryTools : Bindable
        {
            private readonly DesignTools _design;
            private bool _open, _masterLayer, _removing;
            private PresentationDesign? _previewDesign;
            private Guid? _previewLayout;
            private double _previewWidth, _previewHeight;
            private int _presetIndex, _replacementIndex = -1;
            private SlideLayoutDesign[] _replacements = [];
            private string _name = "";

            internal DesignLibraryTools(DesignTools design)
            {
                _design = design;
                Toggle = new(() => { if (_open) Close(); else Open(); }, () => _design.Layout is not null);
                MasterLayer = new(() => ChangeLayer(master: true));
                LayoutLayer = new(() => ChangeLayer(master: false));
                Create = new(() => Add(copy: false), () => CanChange);
                Duplicate = new(() => Add(copy: true), () => CanChange);
                Rename = new(RenameSelection, () => CanChange);
                Remove = new(BeginRemoval, () => CanChange && CanRemove);
                ConfirmRemoval = new(DeleteSelection, () => _removing && _design.CanEdit && CanRemove &&
                    (AffectedSlides == 0 || Replacement is not null));
                CancelRemoval = new(() => { ClearRemoval(); Refresh(); });
            }

            private PowerPointEditor Owner => _design._owner;
            private bool CanChange => _open && !_removing && _design.CanEdit && _design.Layout is not null;
            private bool CanRemove => _design._design is { } catalog && _design.Layout is { } selected &&
                (_masterLayer ? catalog.Masters.Length > 1 : catalog.Layouts.Count(layout => layout.MasterId == selected.MasterId) > 1);
            private string SelectedName => (_masterLayer ? _design.Master?.Name : _design.Layout?.Name) ?? "";
            private SlideLayoutDesign? Replacement => (uint)_replacementIndex < (uint)_replacements.Length ? _replacements[_replacementIndex] : null;

            public WorksCommand Toggle { get; }
            public WorksCommand MasterLayer { get; }
            public WorksCommand LayoutLayer { get; }
            public WorksCommand Create { get; }
            public WorksCommand Duplicate { get; }
            public WorksCommand Rename { get; }
            public WorksCommand Remove { get; }
            public WorksCommand ConfirmRemoval { get; }
            public WorksCommand CancelRemoval { get; }
            public bool IsOpen => _open;
            public bool IsMaster => _masterLayer;
            public bool IsLayout => !_masterLayer;
            public bool IsReadOnly => !CanChange;
            public Visibility PanelVisibility => UiState.Visible(_open);
            public Visibility EditVisibility => UiState.Visible(!_removing);
            public Visibility PresetVisibility => UiState.Visible(!_masterLayer);
            public Visibility RemovalVisibility => UiState.Visible(_removing);
            public Visibility ReplacementVisibility => UiState.Visible(_removing && AffectedSlides > 0);
            public string SelectionSummary => $"{SelectedName} · {AffectedSlides} 张幻灯片";
            public string RemoveSummary => AffectedSlides == 0 ? $"移除「{SelectedName}」。" : $"为 {AffectedSlides} 张幻灯片选择替代版式。";
            public string[] PresetNames { get; } = ["空白", "标题和内容", "双栏内容"];
            public string[] ReplacementNames { get; private set; } = [];
            public Slide? Preview { get; private set; }
            public double PreviewWidth => Owner._document?.Width ?? 1;
            public double PreviewHeight => Owner._document?.Height ?? 1;
            public RasterImageStore Images => Owner._images;
            public IReadOnlyDictionary<Guid, SlideVisualAsset>? VisualAssets => Owner._document?.VisualAssets;
            private int AffectedSlides { get; set; }

            public string Name
            {
                get => _name;
                set => Set(ref _name, value ?? "");
            }
            public int PresetIndex
            {
                get => _presetIndex;
                set { if ((uint)value < (uint)PresetNames.Length) Set(ref _presetIndex, value); }
            }
            public int ReplacementIndex
            {
                get => _replacementIndex;
                set { if ((uint)value < (uint)_replacements.Length && Set(ref _replacementIndex, value)) ConfirmRemoval.Requery(); }
            }

            internal void Refresh()
            {
                Toggle.Requery();
                if (!_open) return;
                if (Owner._document is not { Design: { } design } deck || _design.Layout is not { } selected)
                {
                    Close();
                    return;
                }
                if (_previewLayout != selected.Id || !ReferenceEquals(_previewDesign, design) ||
                    PreviewWidth != _previewWidth || PreviewHeight != _previewHeight)
                {
                    if (_previewLayout != selected.Id) Name = "";
                    ClearRemoval();
                    _previewLayout = selected.Id;
                    _previewDesign = design;
                    _previewWidth = PreviewWidth;
                    _previewHeight = PreviewHeight;
                    var preview = new SlideDesignProjection(design).Resolve(PowerPointSdk.CreateFromLayout(selected), deck.Width);
                    Preview = preview with
                    {
                        Objects = [.. preview.Objects.Select(item => new SlideObject(item.Id, SlideObjectKind.Rectangle, item.Bounds,
                            Fill: item.Fill, Stroke: item.Stroke ?? "#9DA8CB", Rotation: item.Rotation))]
                    };
                }
                var selectedLayouts = _masterLayer ? design.Layouts.Where(layout => layout.MasterId == selected.MasterId)
                    .Select(layout => layout.Id).ToHashSet() : [selected.Id];
                AffectedSlides = deck.Slides.Count(slide => slide.Design is { } binding && selectedLayouts.Contains(binding.LayoutId));
                Notify(nameof(Preview));
                Notify(nameof(PreviewWidth));
                Notify(nameof(PreviewHeight));
                Notify(nameof(VisualAssets));
                Notify(nameof(SelectionSummary));
                Notify(nameof(RemoveSummary));
                Notify(nameof(EditVisibility));
                Notify(nameof(RemovalVisibility));
                Notify(nameof(ReplacementVisibility));
                Notify(nameof(IsReadOnly));
                Create.Requery();
                Duplicate.Requery();
                Rename.Requery();
                Remove.Requery();
                ConfirmRemoval.Requery();
            }

            internal void Close()
            {
                if (!_open) return;
                _open = false;
                ClearRemoval();
                _previewLayout = null;
                _previewDesign = null;
                Preview = null;
                Name = "";
                Notify(nameof(Preview));
                Notify(nameof(PanelVisibility));
                Notify(nameof(IsOpen));
            }

            private void Open()
            {
                _open = true;
                Refresh();
                Notify(nameof(PanelVisibility));
                Notify(nameof(IsOpen));
            }
            private void ChangeLayer(bool master)
            {
                if (_masterLayer == master) return;
                _masterLayer = master;
                ClearRemoval();
                Name = "";
                Notify(nameof(IsMaster));
                Notify(nameof(IsLayout));
                Notify(nameof(PresetVisibility));
                Refresh();
            }

            private void Add(bool copy) => Commit((deck, layout) =>
            {
                var (edit, _, selection) = _masterLayer
                    ? PowerPointSdk.PrepareAddMaster(deck, Name, copy ? layout.MasterId : null, copy ? layout.Id : null)
                    : PowerPointSdk.PrepareAddLayout(deck, layout.MasterId, Name, (SlideLayoutPreset)PresetIndex, copy ? layout.Id : null);
                return (edit, selection);
            }, copy ? "已复制，副本可独立编辑。" : "已添加到版式库。");

            private void RenameSelection()
            {
                if (string.IsNullOrWhiteSpace(Name) || Name.Trim() == SelectedName)
                {
                    Name = SelectedName;
                    _design.Status = "输入新名称后选择重命名。";
                    return;
                }
                Commit((deck, layout) => (_masterLayer ? PowerPointSdk.PrepareRenameMaster(deck, layout.MasterId, Name)
                    : PowerPointSdk.PrepareRenameLayout(deck, layout.Id, Name), layout.Id), "已更新名称。");
            }

            private void BeginRemoval()
            {
                if (_design._design is not { } catalog || _design.Layout is not { } selected) return;
                _replacements = catalog.Layouts.Where(layout => _masterLayer ? layout.MasterId != selected.MasterId : layout.Id != selected.Id).ToArray();
                var masters = catalog.Masters.ToDictionary(master => master.Id, master => master.Name);
                ReplacementNames = _replacements.Select(layout => $"{masters[layout.MasterId]} · {layout.Name}").ToArray();
                _replacementIndex = -1;
                _removing = true;
                Notify(nameof(ReplacementNames));
                Notify(nameof(ReplacementIndex));
                Refresh();
            }

            private void DeleteSelection()
            {
                Guid? replacement = Replacement?.Id;
                Commit((deck, layout) => (_masterLayer
                    ? PowerPointSdk.PrepareRemoveMaster(deck, layout.MasterId, replacement)
                    : PowerPointSdk.PrepareRemoveLayout(deck, layout.Id, replacement), replacement), "已移除选中的设计。");
            }

            private void ClearRemoval()
            {
                if (!_removing) return;
                _removing = false;
                _replacements = [];
                ReplacementNames = [];
                _replacementIndex = -1;
                Notify(nameof(ReplacementNames));
                Notify(nameof(ReplacementIndex));
            }

            private void Commit(Func<PresentationDocument, SlideLayoutDesign, (SetPresentationDesign Edit, Guid? Selection)> prepare, string success)
            {
                if (!_design.CanEdit || !Owner.TryCommitInput() || Owner._document is not { } deck || _design.Layout is not { } selected) return;
                try
                {
                    var (edit, selection) = prepare(deck, selected);
                    if (!Owner.Execute(edit)) return;
                    if (selection is { } id) _design.SelectLayout(id);
                    Name = "";
                    ClearRemoval();
                    _design.Status = success;
                    Refresh();
                }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException)
                {
                    _design.Status = error.Message;
                }
            }
        }
    }
}
