using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    private sealed partial class DesignTools
    {
        internal sealed class PictureTools : Bindable
        {
            private readonly DesignTools _design;
            private bool _open, _layoutLayer, _cropOpen;
            private Guid? _target;
            private ImmutableArray<SlideObject> _pictures = [];
            private int _index = -1;
            private string _left = "", _top = "", _width = "", _height = "", _rotation = "", _description = "";
            private string _cropLeft = "", _cropTop = "", _cropRight = "", _cropBottom = "", _transparency = "";
            private Slide? _preview;

            internal PictureTools(DesignTools design)
            {
                _design = design;
                Toggle = new(TogglePanel, () => TargetId is not null);
                Master = new(() => SelectLayer(layout: false));
                Layout = new(() => SelectLayer(layout: true));
                Add = new(() => _ = ChooseImageAsync(replace: false), () => CanEdit && TargetId is not null);
                Replace = new(() => _ = ChooseImageAsync(replace: true), () => CanEdit && Selected is not null);
                Remove = new(RemovePicture, () => CanEdit && Selected is not null);
                Apply = new(ApplyPicture, () => CanEdit && Selected is not null);
                ToggleCrop = new(() => { _cropOpen = !_cropOpen; Notify(nameof(CropVisibility)); Notify(nameof(IsCropOpen)); });
                ToggleSlideArtwork = new(ChangeSlideArtworkVisibility, () => CanEdit && Owner.CurrentSlide?.Design is not null);
            }

            private PowerPointEditor Owner => _design._owner;
            private Guid? TargetId => _layoutLayer ? _design.Layout?.Id : _design.Master?.Id;
            private ImmutableArray<SlideObject> Artwork => (_layoutLayer ? _design.Layout?.Artwork : _design.Master?.Artwork) ?? [];
            private SlideObject? Selected => (uint)_index < (uint)_pictures.Length ? _pictures[_index] : null;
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
            public Visibility EmptyVisibility => UiState.Visible(_pictures.IsEmpty);
            public Visibility CropVisibility => UiState.Visible(_cropOpen);
            public WorksCommand Toggle { get; }
            public WorksCommand Master { get; }
            public WorksCommand Layout { get; }
            public WorksCommand Add { get; }
            public WorksCommand Replace { get; }
            public WorksCommand Remove { get; }
            public WorksCommand Apply { get; }
            public WorksCommand ToggleCrop { get; }
            public WorksCommand ToggleSlideArtwork { get; }

            public string[] Names { get; private set; } = [];
            public int Index
            {
                get => _index;
                set { if ((uint)value < (uint)_pictures.Length && Set(ref _index, value)) LoadSelected(); }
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
            public double PreviewWidth => _preview?.Objects[0].Bounds.Width ?? 1;
            public double PreviewHeight => _preview?.Objects[0].Bounds.Height ?? 1;
            public RasterImageStore Images => Owner._images;
            public IReadOnlyDictionary<Guid, SlideVisualAsset>? VisualAssets => Owner._document?.VisualAssets;

            internal void Refresh(Guid? preferred = null)
            {
                var target = TargetId;
                if (target is null) Close();
                if (_open)
                {
                    var pictures = Artwork.Where(item => item.Kind == SlideObjectKind.Image).ToImmutableArray();
                    if (_target != target || !_pictures.SequenceEqual(pictures) || preferred is not null)
                    {
                        var id = preferred ?? (_target == target ? Selected?.Id : null);
                        _target = target;
                        _pictures = pictures;
                        Names = pictures.Select((item, index) => item.AlternateText.Length == 0 ? $"图片 {index + 1}" : $"{index + 1} · {item.AlternateText}").ToArray();
                        _index = pictures.IsEmpty ? -1 : Math.Max(0, pictures.IndexOf(pictures.FirstOrDefault(item => item.Id == id)!));
                        Notify(nameof(Names));
                        Notify(nameof(Index));
                        Notify(nameof(EmptyVisibility));
                        LoadSelected();
                    }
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
                RefreshPreview();
                Requery();
            }

            private void SetDraft(ref string storage, string? value, [CallerMemberName] string? property = null)
            {
                if (Set(ref storage, value ?? "", property)) RefreshPreview();
            }

            private SlideObject? ReadDraft()
            {
                if (Selected is not { } picture) return null;
                var bounds = picture.Bounds;
                var currentCrop = picture.Crop;
                double originalTransparency = (1 - (picture.PictureOpacity ?? 1)) * 100;
                if (!ReadNumber(Left, bounds.X, out double x) || !ReadNumber(Top, bounds.Y, out double y) ||
                    !ReadNumber(Width, bounds.Width, out double width) || width is < 1 or > 14_400 ||
                    !ReadNumber(Height, bounds.Height, out double height) || height is < 1 or > 14_400 ||
                    !ReadNumber(Rotation, picture.Rotation, out double rotation) ||
                    !ReadNumber(Transparency, originalTransparency, out double transparency) ||
                    transparency is < 0 or > 100 ||
                    !ReadNumber(CropLeft, (currentCrop?.Left ?? 0) * 100, out double left) ||
                    !ReadNumber(CropTop, (currentCrop?.Top ?? 0) * 100, out double top) ||
                    !ReadNumber(CropRight, (currentCrop?.Right ?? 0) * 100, out double right) ||
                    !ReadNumber(CropBottom, (currentCrop?.Bottom ?? 0) * 100, out double bottom) || Description.Length > 4096)
                    return null;
                var crop = new ImageCrop(left / 100, top / 100, right / 100, bottom / 100);
                return crop.IsValid ? picture with
                {
                    Bounds = new(x, y, width, height), Rotation = rotation, AlternateText = Description,
                    PictureOpacity = transparency == originalTransparency ? picture.PictureOpacity :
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
                var picture = ReadDraft() ?? Selected;
                _preview = picture is null ? null : new(picture.Id, "#FFFFFF", [picture with
                {
                    Bounds = picture.Bounds with { X = 0, Y = 0 }, Rotation = 0
                }]);
                Notify(nameof(Preview));
                Notify(nameof(PreviewWidth));
                Notify(nameof(PreviewHeight));
            }

            private async Task ChooseImageAsync(bool replace)
            {
                if (!Owner.TryCommitInput() || !CanEdit || Owner._document is not { } deck || TargetId is not { } target ||
                    Window.GetWindow(Owner) is not { } window || replace && Selected is null) return;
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
                    var artwork = previous is null ? Artwork.Add(image) : Artwork.Replace(previous, image);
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

            private void ApplyPicture()
            {
                if (!Owner.TryCommitInput() || Selected is not { } previous) return;
                if (ReadDraft() is not { } image)
                {
                    _design.Status = "请输入有效的几何数值。透明度须在 0% 到 100% 之间，相对两侧裁剪比例之和须小于 100%。";
                    return;
                }
                Commit(Artwork.Replace(previous, image), image.Id, null, null, "已更新装饰图片。");
            }

            private void RemovePicture()
            {
                if (Owner.TryCommitInput() && Selected is { } picture)
                    Commit(Artwork.Remove(picture), null, null, null, "已移除装饰图片。");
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
                Toggle.Requery(); Add.Requery(); Replace.Requery(); Remove.Requery(); Apply.Requery(); ToggleSlideArtwork.Requery();
            }
        }
    }
}
