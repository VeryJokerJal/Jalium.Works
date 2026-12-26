using Jalium.UI;
using Jalium.UI.Media;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    private SlideObject? EditablePicture => CanEdit && _selection.Count == 1 && SlidePictureCrop.Supports(SelectedObject) ? SelectedObject : null;

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled) return;
        if (HandleWorkspaceKey(e)) e.Handled = true;
        if (e.Handled || _tools.Video.IsOpen) return;
        if (e.KeyboardModifiers == ModifierKeys.Control && e.Key is Key.F or Key.H && Session is not null)
        {
            OpenSearch(replace: e.Key == Key.H);
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Escape) return;
        if (_stage?.IsCroppingPicture == true)
        {
            if (!_stage.CancelPictureOutline()) _stage.CancelPictureCrop();
        }
        else if (!_tools.Picture.Compression.Close() && !_tools.Picture.CancelTransparency()) return;
        _stage?.Focus();
        e.Handled = true;
    }

    private void BeginPictureCrop()
    {
        if (!TryCommitPendingInput() || EditablePicture is not { } picture) return;
        if (_stage?.BeginPictureCrop(picture) != true) Report?.Invoke("当前画布无法显示这张图片的裁剪控制点。");
    }

    private void ResetPictureCrop()
    {
        if (_stage?.IsCroppingPicture == true) _stage.ResetPictureCropDraft();
        else if (TryCommitPendingInput() && CurrentSlide is { } slide && EditablePicture is { } picture)
            ApplyPictureCrop(slide, new SlidePictureCrop(picture).WithCrop(null, SlidePictureMask.Rectangle));
    }

    private bool ApplyPictureCrop(Slide slide, SlideObject picture)
    {
        if (!TryCommitInput() || !ReferenceEquals(CurrentSlide, slide) || _document is not { } deck ||
            Session is not { IsReadOnly: false } session) return false;
        return ExecutePictureEdit(session, session.Snapshot, deck, PowerPointSdk.PictureChange(deck, slide, picture));
    }

    private async Task ReplaceSelectedPictureAsync()
    {
        if (!TryCommitPendingInput() || EditablePicture is not { } picture || _document is not { } deck ||
            CurrentSlide is not { } slide || Session is not { } session || Window.GetWindow(this) is not { } window) return;
        var snapshot = session.Snapshot;
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = "替换图片", Filter = "图片（PNG、JPEG、SVG）|*.png;*.jpeg;*.jpg;*.svg|所有文件|*.*"
        };
        if (picker.ShowDialog(window) != true) return;

        try
        {
            SetSlides edit = Path.GetExtension(picker.FileName).Equals(".svg", StringComparison.OrdinalIgnoreCase)
                ? PowerPointSdk.SvgReplacement(deck, slide, picture, await SlideVisualAsset.OpenSvgAsync(picker.FileName), null)
                : PowerPointSdk.RasterReplacement(deck, slide, picture, await RasterAsset.OpenAsync(picker.FileName));
            if (!ReferenceEquals(Session, session) || !ReferenceEquals(CurrentSlide, slide) || EditablePicture?.Id != picture.Id)
            {
                Report?.Invoke("选中的图片已变化。请重新选择后替换。");
                return;
            }
            ExecutePictureEdit(session, snapshot, deck, edit);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { Report?.Invoke(error.Message); }
    }

    private bool ExecutePictureEdit(DocumentSession session, DocumentSnapshot snapshot, PresentationDocument deck, SetSlides edit)
    {
        if (!ReferenceEquals(snapshot.Document, deck))
        {
            Report?.Invoke("演示文稿已变化。请重新选择图片。");
            return false;
        }
        try
        {
            session.Execute(EditCommand.Create(snapshot, edit, "Desktop"));
            return true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Report?.Invoke(error.Message);
            return false;
        }
    }

    private sealed class PictureTools : Bindable
    {
        private readonly PowerPointEditor _owner;
        private TransparencyDraft? _transparency;
        private bool Active => _owner._stage?.IsCroppingPicture == true;
        private bool DrawingOutline => _owner._stage?.IsDrawingPictureOutline == true;
        private SlideObject? Current => _owner._stage?.PictureCropDraft ?? _owner.EditablePicture;

        internal PictureTools(PowerPointEditor owner)
        {
            _owner = owner;
            Compression = new(owner);
            Open = new(owner.BeginPictureCrop, () => owner.EditablePicture is not null && !Active);
            Replace = new(() => _ = owner.ReplaceSelectedPictureAsync(), () => owner.EditablePicture is not null && !Active);
            Reset = new(owner.ResetPictureCrop, () => CanReset);
            Apply = new(() => owner._stage?.CommitPictureCrop(), () => Active);
            Cancel = new(() => owner._stage?.CancelPictureCrop(), () => Active);
            DrawOutline = new(() => owner._stage?.BeginPictureOutline(), () => owner._stage?.CanDrawPictureOutline == true);
            RemoveOutlineVertex = new(() => owner._stage?.RemoveLastPictureOutlineVertex(), () => OutlineVertices > 0);
            FinishOutline = new(() => owner._stage?.FinishPictureOutline(), () => owner._stage?.CanFinishPictureOutline == true);
            CancelOutline = new(() => owner._stage?.CancelPictureOutline(), () => DrawingOutline);
            ApplyTransparency = new(() => owner.TryCommitPendingInput(), () => _transparency is not null);
            DiscardTransparency = new(() => CancelTransparency(), () => _transparency is not null);
            SetMask = new(command =>
            {
                if (command is SlidePictureMask mask)
                    owner._stage?.SetPictureCropMask(mask);
            }, _ => Active);
            Masks =
            [
                Option(SlidePictureMask.Rectangle, "矩形"),
                Option(SlidePictureMask.RoundedRectangle, "圆角", "圆角矩形"),
                Option(SlidePictureMask.SnippedRectangle, "斜角", "斜切角矩形"),
                Option(SlidePictureMask.Ellipse, "椭圆"),
                Option(SlidePictureMask.Triangle, "三角形"),
                Option(SlidePictureMask.RightTriangle, "直角三角", "直角三角形"),
                Option(SlidePictureMask.Diamond, "菱形"),
                Option(SlidePictureMask.Parallelogram, "平行四边", "平行四边形"),
                Option(SlidePictureMask.Trapezoid, "梯形"),
                Option(SlidePictureMask.Pentagon, "五边形"),
                Option(SlidePictureMask.Hexagon, "六边形"),
                Option(SlidePictureMask.Octagon, "八边形"),
                Option(SlidePictureMask.RightArrow, "右箭头"),
                Option(SlidePictureMask.Chevron, "燕尾"),
                Option(SlidePictureMask.FivePointStar, "五角星"),
                Option(SlidePictureMask.Heart, "心形"),
                Option(SlidePictureMask.Plus, "十字"),
                Option(SlidePictureMask.Donut, "圆环")
            ];

            PictureMaskChoice Option(SlidePictureMask mask, string label, string? name = null) =>
                new(mask, label, "裁剪为" + (name ?? label), SetMask);
        }

        public WorksCommand Open { get; }
        public WorksCommand Replace { get; }
        public WorksCommand Reset { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Cancel { get; }
        public WorksCommand SetMask { get; }
        public WorksCommand DrawOutline { get; }
        public WorksCommand RemoveOutlineVertex { get; }
        public WorksCommand FinishOutline { get; }
        public WorksCommand CancelOutline { get; }
        public IReadOnlyList<PictureMaskChoice> Masks { get; }
        public PictureCompressionTools Compression { get; }
        public WorksCommand ApplyTransparency { get; }
        public WorksCommand DiscardTransparency { get; }
        public Visibility Visibility => UiState.Visible(_owner.EditablePicture is not null);
        public Visibility LaunchVisibility => UiState.Visible(!Active);
        public Visibility CropVisibility => UiState.Visible(Active);
        public Visibility MaskGalleryVisibility => UiState.Visible(Active && !DrawingOutline);
        public Visibility OutlineEditorVisibility => UiState.Visible(DrawingOutline);
        public Visibility DrawOutlineVisibility => UiState.Visible(_owner._stage?.CanDrawPictureOutline == true);
        public bool CustomOutlineSelected => Current?.PictureOutline is not null;
        public string OutlineVertexStatus => OutlineVertices == 0 ? "至少添加三个顶点" : $"{OutlineVertices} 个顶点";
        public Visibility ResetVisibility => UiState.Visible(CanReset);
        public Visibility TransparencyActions => UiState.Visible(_transparency is not null);
        public string TransparencyLabel => $"{Transparency:0.###}%";
        public double Transparency
        {
            get => _transparency?.Percent ?? Percent(_owner.EditablePicture);
            set
            {
                if (!(value is >= 0 and <= 100) || value == Transparency || Active || _owner.EditablePicture is not { } picture ||
                    _owner.CurrentSlide is not { } slide || _owner.Session is not { } session) return;
                _transparency = value == Percent(picture) ? null : new(session, slide.Id, picture.Id, picture.PictureOpacity, value);
                ShowTransparency();
            }
        }
        private int OutlineVertices => _owner._stage?.PictureOutlineVertexCount ?? 0;
        private bool CanReset => !DrawingOutline && Current is { } picture && (picture.Crop is not null || picture.HasPictureOutline);

        private static double Percent(SlideObject? picture) => Math.Round((1 - (picture?.PictureOpacity ?? 1)) * 100, 3);

        internal bool CommitTransparency()
        {
            if (_transparency is not { } draft) return true;
            if (IsCurrent(draft) && _owner.CurrentSlide is { } slide && _owner._document is { } deck &&
                _owner.EditablePicture is { } picture)
            {
                var edit = PowerPointSdk.PictureChange(deck, slide, picture with { PictureOpacity = draft.Opacity });
                if (!_owner.ExecutePictureEdit(draft.Session, draft.Session.Snapshot, deck, edit)) return false;
            }
            CancelTransparency();
            return true;
        }

        internal bool CancelTransparency()
        {
            if (_transparency is null) return false;
            _transparency = null;
            ShowTransparency();
            return true;
        }

        private bool IsCurrent(TransparencyDraft draft) => ReferenceEquals(_owner.Session, draft.Session) &&
            _owner.CurrentSlide?.Id == draft.Slide && _owner.EditablePicture is { } picture &&
            picture.Id == draft.Picture && picture.PictureOpacity == draft.Original;

        private void ShowTransparency()
        {
            _owner._stage?.PreviewPictureOpacity(_transparency is { } draft ? (draft.Picture, draft.Opacity ?? 1) : null);
            Notify(nameof(Transparency)); Notify(nameof(TransparencyLabel)); Notify(nameof(TransparencyActions));
            ApplyTransparency.Requery(); DiscardTransparency.Requery();
        }

        internal void Refresh()
        {
            Compression.Refresh();
            if (_transparency is { } draft && !IsCurrent(draft)) _transparency = null;
            ShowTransparency();
            Notify(nameof(Visibility)); Notify(nameof(LaunchVisibility)); Notify(nameof(CropVisibility)); Notify(nameof(ResetVisibility));
            Notify(nameof(MaskGalleryVisibility)); Notify(nameof(OutlineEditorVisibility)); Notify(nameof(DrawOutlineVisibility));
            Notify(nameof(CustomOutlineSelected)); Notify(nameof(OutlineVertexStatus));
            var selected = Current is { PictureOutline: null } picture ? picture.PictureMask : (SlidePictureMask?)null;
            foreach (var mask in Masks) mask.IsCurrent = mask.Mask == selected;
            Open.Requery(); Replace.Requery(); Reset.Requery(); Apply.Requery(); Cancel.Requery(); SetMask.Requery();
            DrawOutline.Requery(); RemoveOutlineVertex.Requery(); FinishOutline.Requery(); CancelOutline.Requery();
        }

        private sealed record TransparencyDraft(DocumentSession Session, Guid Slide, Guid Picture, double? Original, double Percent)
        {
            internal double? Opacity => Percent == 0 ? null : (100 - Percent) / 100;
        }
    }

    private sealed class PictureMaskChoice(SlidePictureMask mask, string label, string accessibleName, WorksCommand command) : Bindable
    {
        private bool _current;

        public SlidePictureMask Mask { get; } = mask;
        public string Label { get; } = label;
        public string AccessibleName { get; } = accessibleName;
        public WorksCommand Command { get; } = command;
        public Geometry Icon { get; } = SlidePictureVisuals.Outline(mask, new Rect(0, 0, 24, 18));
        public bool IsCurrent { get => _current; internal set => Set(ref _current, value); }
    }
}
