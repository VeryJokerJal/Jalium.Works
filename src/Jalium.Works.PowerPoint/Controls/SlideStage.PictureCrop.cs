using Jalium.UI;
using Jalium.UI.Input;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public partial class SlideStage
{
    private readonly FrameworkElement?[] _cropParts = new FrameworkElement?[ResizeHandles.Length];
    private PictureCropMode? _pictureCrop;
    private PictureCropDrag? _pictureCropDrag;

    internal bool IsCroppingPicture => _pictureCrop is not null;
    internal SlideObject? PictureCropDraft => _pictureCrop?.Draft;
    internal event Action? PictureCropChanged;
    internal Func<Slide, SlideObject, bool>? PictureCropCompleted { get; set; }

    internal bool BeginPictureCrop(SlideObject picture)
    {
        if (_readOnly || _slide is not { } slide || _selection.Count != 1 || _selected != picture.Id ||
            _transformLayer is null || !_cropParts.Any(part => part is not null) || !SlidePictureCrop.Supports(picture))
            return false;
        var crop = new SlidePictureCrop(picture);
        if (!crop.CanPreview) return false;

        CancelConnectorInput();
        if (IsDragging) CancelDrag();
        StopMorphPreview();
        SelectGuide(null);
        _pictureCrop = new(slide, picture, crop);
        Focus();
        UpdatePictureCrop();
        return true;
    }

    internal void SetPictureCropMask(SlidePictureMask mask)
    {
        if (_pictureCrop is not { } mode || mode.Draft.PictureMask == mask && mode.Draft.PictureOutline is null) return;
        mode.Draft = mode.Draft with { PictureMask = mask, PictureMaskAdjustments = default, PictureOutline = null };
        Focus();
        UpdatePictureCrop();
    }

    internal void ResetPictureCropDraft()
    {
        if (_pictureCrop is not { } mode) return;
        mode.Draft = mode.Crop.WithCrop(null, SlidePictureMask.Rectangle);
        Focus();
        UpdatePictureCrop();
    }

    internal bool CommitPictureCrop()
    {
        if (IsDrawingPictureOutline) return false;
        if (_pictureCrop is not { } mode) return true;
        var draft = mode.Draft;
        if (draft != mode.Original && PictureCropCompleted?.Invoke(mode.Slide, draft) != true) return false;
        CancelPictureCrop();
        return true;
    }

    internal void CancelPictureCrop()
    {
        if (_pictureCrop is null) return;
        _pictureCrop = null;
        bool heldOutlineGrip = _pictureOutline?.Drag is not null;
        _pictureOutline = null;
        if (_pictureCropDrag is not null || heldOutlineGrip) CancelDrag();
        UpdatePictureCrop();
    }

    private bool StartPictureCropGrip(Point point, int clickCount)
    {
        if (_pictureCrop is not { } mode) return false;
        Focus();
        if (clickCount == 1 && HandleAt(point)?.Resize is { } handle &&
            _artwork?.Frame() is { Scale: > 0 } view && CaptureMouse())
            _pictureCropDrag = new(mode.Draft, handle, view.DocumentPoint(point), point);
        return true;
    }

    private void DragPictureCrop(Point pointer)
    {
        if (_pictureCrop is not { } mode || _pictureCropDrag is not { } drag ||
            _artwork?.Frame() is not { Scale: > 0 } view) return;
        var delta = view.DocumentPoint(pointer) - drag.Start;
        drag.Pointer = pointer;
        bool hadCrop = mode.Draft.Crop is not null;
        mode.Draft = mode.Crop.Drag(drag.Before, drag.Handle, delta.X, delta.Y);
        DrawScene();
        if (hadCrop != (mode.Draft.Crop is not null)) PictureCropChanged?.Invoke();
    }

    private void EndPictureCropDrag()
    {
        _pictureCropDrag = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        UpdatePictureCrop();
    }

    private void UpdatePictureCrop()
    {
        DrawScene();
        PictureCropChanged?.Invoke();
    }

    private sealed class PictureCropMode(Slide slide, SlideObject original, SlidePictureCrop crop)
    {
        internal Slide Slide { get; } = slide;
        internal SlideObject Original { get; } = original;
        internal SlidePictureCrop Crop { get; } = crop;
        internal SlideObject Draft { get; set; } = original;
    }

    private sealed class PictureCropDrag(SlideObject before, SlideResizeHandle handle, Point start, Point pointer)
    {
        internal SlideObject Before { get; } = before;
        internal SlideResizeHandle Handle { get; } = handle;
        internal Point Start { get; } = start;
        internal Point Pointer { get; set; } = pointer;
    }
}
