using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    private bool TryCopySelectedShapes(Guid? layerId = null)
    {
        if (Session?.Snapshot.Document is not PresentationDocument document || CurrentSlide is not { } slide) return false;
        var ids = layerId is { } layer ? ImmutableArray.Create(layer) :
            SelectedGroupMember is { } member ? ImmutableArray.Create(member.Source.Id) : _selection.ToImmutableArray();
        if (ids.IsEmpty && SelectedObject is { } selected) ids = [selected.Id];
        if (ids.IsEmpty || ids.Any(id => SlideObjectTree.Find(slide.Objects, id)?.Source.Kind is not
            (SlideObjectKind.Rectangle or SlideObjectKind.Ellipse or SlideObjectKind.Text or SlideObjectKind.Line or SlideObjectKind.Group))) return false;
        try
        {
            WorksClipboardHost.CopyShape(PowerPointSdk.CopyShapes(document, slide.Id, ids));
            SetStatus("已复制可编辑图形。");
        }
        catch (Exception error) when (error is not OutOfMemoryException) { ImagePasteError(error); }
        return true;
    }

    private async Task PasteShapeAsync(WorksShapeClipboard source)
    {
        if (!CanPasteObjects || !TryCommitInput() || Session is not { } session || CurrentSlide is not { } slide) return;
        _reviewingClipboard = true;
        try
        {
            var preview = PowerPointSdk.PreviewPasteShape(session.Snapshot, slide.Id, source);
            var choice = await WorksClipboardHost.ConfirmAsync("粘贴图形", "将可编辑图形添加到当前幻灯片。",
                preview.Notices, shapePreview: preview.Shape);
            if (choice is null) return;
            if (!ReferenceEquals(Session, session) || CurrentSlide?.Id != preview.SlideId || !CanEdit)
                throw new InvalidOperationException("目标幻灯片已更改。请重新选择粘贴位置。");
            var previous = (_picked, _selection);
            _picked = preview.Shape.Id;
            _selection = ImmutableHashSet.Create(preview.Shape.Id);
            try { session.Execute(EditCommand.Create(preview.Snapshot, preview.ToEdit(choice.Value, acceptChanges: true), "Desktop")); }
            catch
            {
                (_picked, _selection) = previous;
                throw;
            }
            SetStatus("已粘贴可编辑图形。");
        }
        finally { _reviewingClipboard = false; }
    }
}
