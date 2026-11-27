using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public static partial class PowerPointSdk
{
    /// <summary>Inserts one picture at an optional slide position, or tiles several on the slide in one undoable change.</summary>
    public static EditResult PasteImages(WorksSession session, Guid slideId, ImmutableArray<WorksClipboardImage> images,
        (double X, double Y)? position = null, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        if (snapshot.Document is not PresentationDocument deck)
            throw new ArgumentException("粘贴目标需要是演示文稿。", nameof(session));
        var edit = ImagePasteEdit(deck, slideId, images, position, out _);
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "powerpoint.images", [edit]));
    }

    internal static SetSlides ImagePasteEdit(PresentationDocument deck, Guid slideId, ImmutableArray<WorksClipboardImage> images,
        (double X, double Y)? position, out ImmutableArray<Guid> ids)
    {
        WorksClipboard.ValidateImages(images);
        if (position is { } point && (!double.IsFinite(point.X) || !double.IsFinite(point.Y)))
            throw new ArgumentOutOfRangeException(nameof(position));
        var slide = VisualSlide(deck, slideId);
        if (slide.Objects.Length + images.Length > 5_000) throw new InvalidDataException("粘贴后的对象数量超出幻灯片预算。");
        int columns = (int)Math.Ceiling(Math.Sqrt(images.Length));
        int rows = (images.Length + columns - 1) / columns;
        double slotWidth = deck.Width * .84 / columns, slotHeight = deck.Height * .84 / rows;
        double left = deck.Width * .08, top = deck.Height * .08;
        var items = ImmutableArray.CreateBuilder<SlideObject>(images.Length);
        for (int index = 0; index < images.Length; index++)
        {
            var image = images[index];
            (double Width, double Height, double RotatedWidth, double RotatedHeight) size;
            double centerX, centerY;
            if (images.Length == 1)
            {
                size = WorksClipboard.FitImage(image, .75, deck.Width * .56, deck.Height * .62);
                centerX = Math.Clamp(position?.X ?? deck.Width / 2, size.RotatedWidth / 2, deck.Width - size.RotatedWidth / 2);
                centerY = Math.Clamp(position?.Y ?? deck.Height / 2, size.RotatedHeight / 2, deck.Height - size.RotatedHeight / 2);
            }
            else
            {
                size = WorksClipboard.FitImage(image, .75, slotWidth * .90, slotHeight * .90);
                centerX = left + (index % columns + .5) * slotWidth;
                centerY = top + (index / columns + .5) * slotHeight;
            }
            double width = Math.Max(double.Epsilon, size.Width), height = Math.Max(double.Epsilon, size.Height);
            var bounds = new LogicalBounds(centerX - width / 2, centerY - height / 2, width, height);
            items.Add(new SlideObject(Guid.NewGuid(), SlideObjectKind.Image, bounds, AssetId: image.Asset.Id,
                Crop: image.Crop, Rotation: image.Rotation, AlternateText: image.AlternateText));
        }
        ids = items.Select(item => item.Id).ToImmutableArray();
        return new(deck.Slides.Replace(slide, slide with { Objects = slide.Objects.AddRange(items) }),
            images.Select(image => image.Asset).DistinctBy(asset => asset.Id).ToImmutableArray());
    }
}
