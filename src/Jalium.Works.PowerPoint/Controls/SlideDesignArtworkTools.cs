using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    private sealed partial class DesignTools
    {
        internal sealed class ArtworkTools : Bindable
        {
            private readonly DesignTools _design;
            private bool _open, _layoutLayer, _cropOpen;
            private Guid? _target;
            private ImmutableArray<SlideObject> _displayed = [];
            private Entry[] _entries = [];
            private int _index = -1;
            private string _left = "", _top = "", _width = "", _height = "", _rotation = "", _description = "";
            private string _cropLeft = "", _cropTop = "", _cropRight = "", _cropBottom = "", _transparency = "";
            private Slide? _preview;
            private LogicalBounds? _previewBounds;
            private SlideThemeDesign? _previewTheme;
            private ImmutableDictionary<string, string>? _previewMap;

            internal ArtworkTools(DesignTools design)
            {
                _design = design;
                Toggle = new(TogglePanel, () => TargetId is not null);
                Master = new(() => SelectLayer(layout: false));
                Layout = new(() => SelectLayer(layout: true));
                Add = new(() => _ = ChooseImageAsync(replace: false), () => CanEdit && TargetId is not null);
                CopySelection = new(CopyFromSlide, () => _open && CanEdit && TargetId is not null && !Owner._selection.IsEmpty);
                Replace = new(() => _ = ChooseImageAsync(replace: true), () => CanEdit && Selected is { Kind: SlideObjectKind.Image });
                Remove = new(RemoveArtwork, () => CanEdit && Selected is not null);
                Ungroup = new(UngroupSelection, () => CanEdit && Selected?.Group is not null);
                Apply = new(ApplyArtwork, () => CanEdit && Selected is not null);
                ToggleCrop = new(() => { _cropOpen = !_cropOpen; Notify(nameof(CropVisibility)); Notify(nameof(IsCropOpen)); });
                ToggleSlideArtwork = new(ChangeSlideArtworkVisibility, () => CanEdit && Owner.CurrentSlide?.Design is not null);
            }

            private PowerPointEditor Owner => _design._owner;
            private Guid? TargetId => _layoutLayer ? _design.Layout?.Id : _design.Master?.Id;
            private ImmutableArray<SlideObject> Artwork => (_layoutLayer ? _design.Layout?.Artwork : _design.Master?.Artwork) ?? [];
            private Entry? Selection => (uint)_index < (uint)_entries.Length ? _entries[_index] : null;
            private SlideObject? Selected => Selection?.Item;
            private ImmutableDictionary<string, string>? ColorMap => (_layoutLayer ? _design.Layout?.ColorMap : null) ?? _design.Master?.ColorMap;
            public bool IsOpen => _open;
            public bool IsMaster => !_layoutLayer;
            public bool IsLayout => _layoutLayer;
            public bool IsCropOpen => _cropOpen;
            public bool CanEdit => _design.CanEdit;
            public bool IsReadOnly => !CanEdit;
            public bool SlideArtworkHidden => Owner.CurrentSlide?.Design is { ShowMasterArtwork: false };
            public string SlideArtworkLabel => SlideArtworkHidden ? "显示本页背景图形" : "隐藏本页背景图形";
            public string TargetName => (_layoutLayer ? _design.Layout?.Name : _design.Master?.Name) ?? "";
            public Visibility PanelVisibility => UiState.Visible(_open);
            public Visibility SelectionVisibility => UiState.Visible(Selected is not null);
            public Visibility EmptyVisibility => UiState.Visible(_entries.Length == 0);
            public Visibility PictureVisibility => UiState.Visible(Selected?.Kind == SlideObjectKind.Image);
            public Visibility GroupVisibility => UiState.Visible(Selected?.Group is not null);
            public Visibility CropVisibility => UiState.Visible(_cropOpen && Selected?.Kind == SlideObjectKind.Image);
            public string GeometryLabel => Selection is { Depth: > 0 } ? "组内位置与尺寸（磅）" : "位置与尺寸（磅）";
            public WorksCommand Toggle { get; }
            public WorksCommand Master { get; }
            public WorksCommand Layout { get; }
            public WorksCommand Add { get; }
            public WorksCommand CopySelection { get; }
            public WorksCommand Replace { get; }
            public WorksCommand Remove { get; }
            public WorksCommand Ungroup { get; }
            public WorksCommand Apply { get; }
            public WorksCommand ToggleCrop { get; }
            public WorksCommand ToggleSlideArtwork { get; }

            public string[] Names { get; private set; } = [];
            public int Index
            {
                get => _index;
                set { if ((uint)value < (uint)_entries.Length && Set(ref _index, value)) LoadSelected(); }
            }

            public string Left { get => _left; set => SetDraft(ref _left, value); }
            public string Top { get => _top; set => SetDraft(ref _top, value); }
            public string Width { get => _width; set => SetDraft(ref _width, value); }
            public string Height { get => _height; set => SetDraft(ref _height, value); }
            public string Rotation { get => _rotation; set => SetDraft(ref _rotation, value); }
            public string Transparency { get => _transparency; set => SetDraft(ref _transparency, value); }
            public string Description { get => _description; set => Set(ref _description, value ?? ""); }
            public string CropLeft { get => _cropLeft; set => SetDraft(ref _cropLeft, value); }
            public string CropTop { get => _cropTop; set => SetDraft(ref _cropTop, value); }
            public string CropRight { get => _cropRight; set => SetDraft(ref _cropRight, value); }
            public string CropBottom { get => _cropBottom; set => SetDraft(ref _cropBottom, value); }
            public Slide? Preview => _preview;
            public double PreviewWidth => Math.Max(1, _previewBounds?.Width ?? 1);
            public double PreviewHeight => Math.Max(1, _previewBounds?.Height ?? 1);
            public RasterImageStore Images => Owner._images;
            public IReadOnlyDictionary<Guid, SlideVisualAsset>? VisualAssets => Owner._document?.VisualAssets;

            internal void Refresh(Guid? preferred = null)
            {
                var target = TargetId;
                if (target is null) Close();
                if (_open)
                {
                    var artwork = Artwork;
                    if (_target != target || _displayed != artwork || preferred is not null)
                    {
                        var id = preferred ?? (_target == target ? Selected?.Id : null);
                        _target = target;
                        _displayed = artwork;
                        _entries = [.. Entries(artwork)];
                        Names = _entries.Select(Label).ToArray();
                        _index = _entries.Length == 0 ? -1 : Math.Max(0, Array.FindIndex(_entries, entry => entry.Item.Id == id));
                        Notify(nameof(Names));
                        Notify(nameof(Index));
                        Notify(nameof(EmptyVisibility));
                        LoadSelected();
                    }
                    else if (_previewTheme != _design.Theme || _previewMap != ColorMap) RefreshPreview();
                    Notify(nameof(TargetName));
                    Notify(nameof(VisualAssets));
                }
                Notify(nameof(CanEdit));
                Notify(nameof(IsReadOnly));
                Notify(nameof(SlideArtworkHidden));
                Notify(nameof(SlideArtworkLabel));
                Requery();
            }

            internal void Close()
            {
                if (!_open) return;
                _open = false;
                _target = null;
                _preview = null;
                _previewBounds = null;
                _displayed = [];
                _entries = [];
                Notify(nameof(IsOpen));
                Notify(nameof(PanelVisibility));
                Notify(nameof(Preview));
            }

            private void TogglePanel()
            {
                if (_open) { Close(); return; }
                _open = true;
                Refresh();
                Notify(nameof(IsOpen));
                Notify(nameof(PanelVisibility));
            }

            private void SelectLayer(bool layout)
            {
                if (_layoutLayer == layout) return;
                _layoutLayer = layout;
                Notify(nameof(IsMaster));
                Notify(nameof(IsLayout));
                Refresh();
            }

            private readonly record struct Entry(SlideObject Item, int Depth, int Index);

            private static IEnumerable<Entry> Entries(ImmutableArray<SlideObject> items, int depth = 0)
            {
                for (int index = 0; index < items.Length; index++)
                {
                    var item = items[index];
                    yield return new Entry(item, depth, index);
                    if (item.Group is { } group)
                        foreach (var child in Entries(group.Children, depth + 1))
                            yield return child;
                }
            }

            private static string Label(Entry entry)
            {
                var item = entry.Item;
                string label = item.Group is { } group ? group.Name : item.Kind switch
                {
                    SlideObjectKind.Image => "图片",
                    SlideObjectKind.Text => "文本框",
                    SlideObjectKind.Line => "线条",
                    SlideObjectKind.Ellipse => "椭圆",
                    _ => "矩形"
                };
                string description = item.AlternateText.Length != 0 ? item.AlternateText : item.Text;
                string prefix = entry.Depth == 0 ? "" : new string('\u2002', Math.Min(5, entry.Depth)) + "↳ ";
                return item.Group is not null ? prefix + label :
                    $"{prefix}{label} {entry.Index + 1}{(description.Length == 0 ? "" : " · " + description.Split('\n')[0])}";
            }

            private void LoadSelected()
            {
                var image = Selected;
                Set(ref _left, Number(image?.Bounds.X), nameof(Left));
                Set(ref _top, Number(image?.Bounds.Y), nameof(Top));
                Set(ref _width, Number(image?.Bounds.Width), nameof(Width));
                Set(ref _height, Number(image?.Bounds.Height), nameof(Height));
                Set(ref _rotation, Number(image?.Rotation), nameof(Rotation));
                Set(ref _transparency, Number((1 - (image?.PictureOpacity ?? 1)) * 100), nameof(Transparency));
                Set(ref _description, image?.AlternateText ?? "", nameof(Description));
                Set(ref _cropLeft, Number((image?.Crop?.Left ?? 0) * 100), nameof(CropLeft));
                Set(ref _cropTop, Number((image?.Crop?.Top ?? 0) * 100), nameof(CropTop));
                Set(ref _cropRight, Number((image?.Crop?.Right ?? 0) * 100), nameof(CropRight));
                Set(ref _cropBottom, Number((image?.Crop?.Bottom ?? 0) * 100), nameof(CropBottom));
                Notify(nameof(SelectionVisibility));
                Notify(nameof(PictureVisibility));
                Notify(nameof(GroupVisibility));
                Notify(nameof(CropVisibility));
                Notify(nameof(GeometryLabel));
                RefreshPreview();
                Requery();
            }

            private void SetDraft(ref string storage, string? value, [CallerMemberName] string? property = null)
            {
                if (Set(ref storage, value ?? "", property)) RefreshPreview();
            }

            private SlideObject? ReadDraft()
            {
                if (Selected is not { } item) return null;
                var bounds = item.Bounds;
                if (!ReadNumber(Left, bounds.X, out double x) || !ReadNumber(Top, bounds.Y, out double y) ||
                    !ReadNumber(Width, bounds.Width, out double width) || width is < 0 or > 14_400 ||
                    !ReadNumber(Height, bounds.Height, out double height) || height is < 0 or > 14_400 ||
                    item.Group is null && (width == 0 || height == 0) ||
                    !ReadNumber(Rotation, item.Rotation, out double rotation) || Description.Length > 4096)
                    return null;
                var changed = item with { Bounds = new(x, y, width, height), Rotation = rotation, AlternateText = Description };
                if (item.Kind != SlideObjectKind.Image) return changed;

                var currentCrop = item.Crop;
                double originalTransparency = (1 - (item.PictureOpacity ?? 1)) * 100;
                if (!ReadNumber(Transparency, originalTransparency, out double transparency) || transparency is < 0 or > 100 ||
                    !ReadNumber(CropLeft, (currentCrop?.Left ?? 0) * 100, out double left) ||
                    !ReadNumber(CropTop, (currentCrop?.Top ?? 0) * 100, out double top) ||
                    !ReadNumber(CropRight, (currentCrop?.Right ?? 0) * 100, out double right) ||
                    !ReadNumber(CropBottom, (currentCrop?.Bottom ?? 0) * 100, out double bottom))
                    return null;
                var crop = new ImageCrop(left / 100, top / 100, right / 100, bottom / 100);
                return crop.IsValid ? changed with
                {
                    PictureOpacity = transparency == originalTransparency ? item.PictureOpacity :
                        transparency == 0 ? null : (100 - transparency) / 100,
                    Crop = left == 0 && top == 0 && right == 0 && bottom == 0 ? null : crop
                } : null;
            }

            private static bool ReadNumber(string text, double original, out double value)
            {
                value = original;
                return text == Number(original) || InspectorNumber(text, out value);
            }

            private void RefreshPreview()
            {
                var item = ReadDraft() ?? Selected;
                _previewTheme = _design.Theme;
                _previewMap = ColorMap;
                if (item is null || _previewTheme is not { } theme)
                {
                    _preview = null;
                    _previewBounds = null;
                }
                else
                {
                    var objects = SlideObjectTree.Project(SlideDesignProjection.ResolveArtworkStyles([item], theme, _previewMap)).ToArray();
                    var bounds = objects.Select(PreviewEnvelope).ToArray();
                    double left = bounds.Min(frame => frame.X), top = bounds.Min(frame => frame.Y);
                    _previewBounds = new(left, top, bounds.Max(frame => frame.X + frame.Width) - left,
                        bounds.Max(frame => frame.Y + frame.Height) - top);
                    _preview = new(item.Id, "#FFFFFF", [.. objects.Select(obj => obj with
                    {
                        Bounds = obj.Bounds with { X = obj.Bounds.X - left, Y = obj.Bounds.Y - top }
                    })]);
                }
                Notify(nameof(Preview));
                Notify(nameof(PreviewWidth));
                Notify(nameof(PreviewHeight));
            }

            private static LogicalBounds PreviewEnvelope(SlideObject item)
            {
                var bounds = item.Bounds;
                var (cos, sin) = SlideObjectTree.Rotate(1, 0, item.Rotation);
                double width = Math.Abs(cos) * bounds.Width + Math.Abs(sin) * bounds.Height;
                double height = Math.Abs(sin) * bounds.Width + Math.Abs(cos) * bounds.Height;
                return new(bounds.X + (bounds.Width - width) / 2, bounds.Y + (bounds.Height - height) / 2, width, height);
            }

            private async Task ChooseImageAsync(bool replace)
            {
                if (!Owner.TryCommitInput() || !CanEdit || Owner._document is not { } deck || TargetId is not { } target ||
                    Window.GetWindow(Owner) is not { } window || replace && Selected?.Kind != SlideObjectKind.Image) return;
                bool layoutLayer = _layoutLayer;
                var previous = replace ? Selected : null;
                var picker = new Microsoft.Win32.OpenFileDialog
                {
                    Title = replace ? "替换装饰图片" : "添加装饰图片", Filter = "图片（PNG、JPEG、SVG）|*.png;*.jpeg;*.jpg;*.svg"
                };
                if (picker.ShowDialog(window) != true) return;
                try
                {
                    string title = Path.GetFileNameWithoutExtension(picker.FileName);
                    RasterAsset? raster;
                    SlideVisualAsset? vector = null;
                    SlideObject image;
                    if (Path.GetExtension(picker.FileName).Equals(".svg", StringComparison.OrdinalIgnoreCase))
                    {
                        vector = await SlideVisualAsset.OpenSvgAsync(picker.FileName);
                        var svg = SlideSvgDrawing.Read(vector.Bytes.AsSpan());
                        (image, raster) = PowerPointSdk.CreateVisualShape(deck, vector, null, InitialBounds(deck, svg.Width, svg.Height), title);
                    }
                    else
                    {
                        raster = await RasterAsset.OpenAsync(picker.FileName);
                        image = new(Guid.NewGuid(), SlideObjectKind.Image, InitialBounds(deck, raster.PixelWidth, raster.PixelHeight),
                            AssetId: raster.Id, AlternateText: title);
                    }
                    if (!_open || !CanEdit || !ReferenceEquals(Owner._document, deck) || layoutLayer != _layoutLayer ||
                        target != TargetId || replace && Selected?.Id != previous?.Id)
                    {
                        _design.Status = "读取图片期间编辑范围发生变化。请重新选择图片。";
                        return;
                    }
                    image = previous is null ? image with { IsDecorative = true } : previous with
                        { AssetId = image.AssetId, Visual = image.Visual, OriginalPictureAssetId = null };
                    var artwork = previous is null ? Artwork.Add(image) : ReplaceMember(Artwork, previous.Id, [image]);
                    Commit(artwork, image.Id, raster, vector, replace ? "已替换装饰图片。" : "已添加装饰图片。");
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException or ArgumentException)
                { _design.Status = error.Message; }
            }

            private static LogicalBounds InitialBounds(PresentationDocument deck, double width, double height)
            {
                double scale = Math.Min(deck.Width * .24 / width, deck.Height * .20 / height);
                double w = Math.Max(1, width * scale), h = Math.Max(1, height * scale);
                return new(Math.Max(0, deck.Width * .94 - w), deck.Height * .06, w, h);
            }

            private void CopyFromSlide()
            {
                if (!Owner.TryCommitInput() || Owner.CurrentSlide is not { } slide) return;
                var selection = slide.Objects.Where(item => Owner._selection.Contains(item.Id)).ToImmutableArray();
                if (selection.IsEmpty) return;
                var copies = SlideObjectTree.Map(selection, item => item with
                {
                    Id = Guid.NewGuid(), Design = null, ClickAction = null, MorphKey = null, IsDecorative = true
                });
                if (SlideObjectTree.All(copies).Any(item => item.RichText is not null || item.Kind is SlideObjectKind.Media or
                    SlideObjectKind.Chart or SlideObjectKind.Table || item.Visual is { Kind: not SlideVisualKind.Svg }))
                {
                    _design.Status = "请选择基本图形、普通文本框、图片或由这些对象组成的组合。";
                    return;
                }
                var item = copies[0];
                if (copies.Length > 1)
                {
                    var bounds = SlideObjectTree.Frame(copies);
                    item = new(Guid.NewGuid(), SlideObjectKind.Group, bounds)
                    {
                        Group = new("背景图形组合", bounds, copies)
                    };
                }
                Commit(Artwork.Add(item), item.Id, null, null, "已将选区复制为背景图形。");
            }

            private void ApplyArtwork()
            {
                if (!Owner.TryCommitInput() || Selected is not { } previous) return;
                if (ReadDraft() is not { } item)
                {
                    _design.Status = previous.Kind == SlideObjectKind.Image
                        ? "检查位置、尺寸、旋转和裁剪。相对两侧裁剪比例之和须小于 100%。"
                        : "请输入有效的位置、尺寸和旋转角度。";
                    return;
                }
                Commit(ReplaceMember(Artwork, previous.Id, [item]), item.Id, null, null, "已更新背景图形。");
            }

            private void RemoveArtwork()
            {
                if (Owner.TryCommitInput() && Selected is { } item)
                    Commit(ReplaceMember(Artwork, item.Id, []), null, null, null, "已移除背景图形。");
            }

            private void UngroupSelection()
            {
                if (!Owner.TryCommitInput() || Selected is not { Group: { } group } parent) return;
                var members = group.Children.Select(item => SlideObjectTree.Place(parent, item)).ToImmutableArray();
                Commit(ReplaceMember(Artwork, parent.Id, members), members[0].Id, null, null, "已取消组合。");
            }

            private static ImmutableArray<SlideObject> ReplaceMember(ImmutableArray<SlideObject> items, Guid id,
                ImmutableArray<SlideObject> replacements)
            {
                for (int index = 0; index < items.Length; index++)
                {
                    var candidate = items[index];
                    if (candidate.Id == id) return items.RemoveAt(index).InsertRange(index, replacements);
                    if (candidate.Group is not { } group) continue;
                    var children = ReplaceMember(group.Children, id, replacements);
                    if (children == group.Children) continue;
                    return children.IsEmpty ? items.RemoveAt(index) :
                        items.SetItem(index, candidate with { Group = group with { Children = children } });
                }
                return items;
            }

            private void ChangeSlideArtworkVisibility()
            {
                if (Owner.TryCommitInput() && Owner.CurrentSlide is { Design: { } design } slide)
                    Owner.ChangeSlide(slide with { Design = design with { ShowMasterArtwork = !design.ShowMasterArtwork } });
            }

            private void Commit(ImmutableArray<SlideObject> artwork, Guid? select, RasterAsset? raster, SlideVisualAsset? vector, string message)
            {
                if (TargetId is not { } target) return;
                var edit = new SetPresentationArtwork(target, _layoutLayer ? SlideArtworkLayer.Layout : SlideArtworkLayer.Master,
                    artwork, raster is null ? [] : [raster], vector is null ? [] : [vector]);
                if (!Owner.Execute(edit)) return;
                _design.Status = message;
                Refresh(select);
            }

            private void Requery()
            {
                Toggle.Requery(); Add.Requery(); CopySelection.Requery(); Replace.Requery();
                Remove.Requery(); Ungroup.Requery(); Apply.Requery(); ToggleSlideArtwork.Requery();
            }
        }
    }
}
