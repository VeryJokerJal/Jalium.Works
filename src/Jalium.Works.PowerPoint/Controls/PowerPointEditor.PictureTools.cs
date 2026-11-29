using Jalium.UI;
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
        if (e.Handled || e.Key != Key.Escape || _stage?.IsCroppingPicture != true) return;
        _stage.CancelPictureCrop();
        _stage.Focus();
        e.Handled = true;
    }

    private void BeginPictureCrop()
    {
        if (!TryCommitInput() || EditablePicture is not { } picture) return;
        if (_stage?.BeginPictureCrop(picture) != true) Report?.Invoke("当前画布无法显示这张图片的裁剪控制点。");
    }

    private void ResetPictureCrop()
    {
        if (_stage?.IsCroppingPicture == true) _stage.ResetPictureCropDraft();
        else if (TryCommitInput() && CurrentSlide is { } slide && EditablePicture is { } picture)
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
        private bool Active => _owner._stage?.IsCroppingPicture == true;
        private SlideObject? Current => _owner._stage?.PictureCropDraft ?? _owner.EditablePicture;

        internal PictureTools(PowerPointEditor owner)
        {
            _owner = owner;
            Open = new(owner.BeginPictureCrop, () => owner.EditablePicture is not null && !Active);
            Replace = new(() => _ = owner.ReplaceSelectedPictureAsync(), () => owner.EditablePicture is not null && !Active);
            Reset = new(owner.ResetPictureCrop, () => CanReset);
            Apply = new(() => owner._stage?.CommitPictureCrop(), () => Active);
            Cancel = new(() => owner._stage?.CancelPictureCrop(), () => Active);
            SetMask = new(command =>
            {
                if (command is string name && Enum.TryParse<SlidePictureMask>(name, out var mask) && Enum.IsDefined(mask))
                    owner._stage?.SetPictureCropMask(mask);
            }, _ => Active);
        }

        public WorksCommand Open { get; }
        public WorksCommand Replace { get; }
        public WorksCommand Reset { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Cancel { get; }
        public WorksCommand SetMask { get; }
        public Visibility Visibility => UiState.Visible(_owner.EditablePicture is not null);
        public Visibility LaunchVisibility => UiState.Visible(!Active);
        public Visibility CropVisibility => UiState.Visible(Active);
        public Visibility ResetVisibility => UiState.Visible(CanReset);
        public bool Rectangle => Current?.PictureMask == SlidePictureMask.Rectangle;
        public bool Ellipse => Current?.PictureMask == SlidePictureMask.Ellipse;
        private bool CanReset => Current is { } picture && (picture.Crop is not null || picture.PictureMask != SlidePictureMask.Rectangle);

        internal void Refresh()
        {
            Notify(nameof(Visibility)); Notify(nameof(LaunchVisibility)); Notify(nameof(CropVisibility)); Notify(nameof(ResetVisibility));
            Notify(nameof(Rectangle)); Notify(nameof(Ellipse));
            Open.Requery(); Replace.Requery(); Reset.Requery(); Apply.Requery(); Cancel.Requery(); SetMask.Requery();
        }
    }
}
