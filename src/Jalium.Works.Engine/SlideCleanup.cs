using System.Collections.Immutable;

namespace Jalium.Works.Engine;

[Flags]
public enum SlideCleanupOperations { None = 0, FitObjects = 1, RemoveExternalActions = 2, RemoveUnusedImages = 4 }

/// <summary>Applies a constrained cleanup in one document revision.</summary>
public sealed record CleanPresentation(SlideCleanupOperations Operations) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not PresentationDocument deck)
            throw new InvalidOperationException("当前文档不是演示文稿。");
        SlideCleanup.Validate(Operations);
        ImmutableArray<Slide>.Builder? slides = null;
        bool fitObjects = Operations.HasFlag(SlideCleanupOperations.FitObjects);
        bool removeLinks = Operations.HasFlag(SlideCleanupOperations.RemoveExternalActions);
        if (fitObjects || removeLinks)
        {
            for (int index = 0; index < deck.Slides.Length; index++)
            {
                var slide = deck.Slides[index];
                ImmutableArray<SlideObject>.Builder? objects = null;
                for (int itemIndex = 0; itemIndex < slide.Objects.Length; itemIndex++)
                {
                    var item = slide.Objects[itemIndex];
                    var updated = item;
                    if (fitObjects && SlideCleanup.Fit(item, deck) is { } fit)
                        updated = updated with { Bounds = fit };
                    if (!ReferenceEquals(item, updated)) (objects ??= slide.Objects.ToBuilder())[itemIndex] = updated;
                }
                var updatedObjects = objects?.MoveToImmutable() ?? slide.Objects;
                if (removeLinks)
                    updatedObjects = SlideObjectTree.Map(updatedObjects, item => item.ClickAction?.Kind != SlideActionKind.External
                        ? item : item with { ClickAction = null });
                if (updatedObjects != slide.Objects)
                    (slides ??= deck.Slides.ToBuilder())[index] = slide with { Objects = updatedObjects };
            }
        }
        var assets = Operations.HasFlag(SlideCleanupOperations.RemoveUnusedImages)
            ? deck.Assets.RemoveRange(SlideCleanup.UnusedImages(deck)) : deck.Assets;
        return slides is null && ReferenceEquals(deck.Assets, assets) ? deck
            : deck with { Slides = slides?.MoveToImmutable() ?? deck.Slides, Assets = assets };
    }
}

internal static class SlideCleanup
{
    private const double PaintTolerance = 0.001;
    private const SlideCleanupOperations All = SlideCleanupOperations.FitObjects | SlideCleanupOperations.RemoveExternalActions |
        SlideCleanupOperations.RemoveUnusedImages;

    internal static void Validate(SlideCleanupOperations operations)
    {
        if ((operations & ~All) != 0) throw new ArgumentOutOfRangeException(nameof(operations));
    }

    internal static IEnumerable<Guid> UnusedImages(PresentationDocument deck)
    {
        var used = SlidePictureAssets.References(deck.SourceObjects(deck.Slides, deck.Design), deck.Design).ToHashSet();
        return deck.Assets.Keys.Where(id => !used.Contains(id)).Order();
    }

    internal static bool Outside(SlideObject item, PresentationDocument deck)
    {
        var bounds = PaintedBounds(item);
        return bounds.X < -PaintTolerance || bounds.Y < -PaintTolerance ||
            bounds.X + bounds.Width > deck.Width + PaintTolerance || bounds.Y + bounds.Height > deck.Height + PaintTolerance;
    }

    internal static LogicalBounds? Fit(SlideObject item, PresentationDocument deck)
    {
        var paint = PaintedBounds(item);
        if (paint.Width > deck.Width || paint.Height > deck.Height || !Outside(item, deck)) return null;
        var bounds = item.Bounds with
        {
            X = item.Bounds.X + Math.Clamp(paint.X, 0, deck.Width - paint.Width) - paint.X,
            Y = item.Bounds.Y + Math.Clamp(paint.Y, 0, deck.Height - paint.Height) - paint.Y
        };
        return double.IsFinite(bounds.X) && double.IsFinite(bounds.Y) && !Outside(item with { Bounds = bounds }, deck) ? bounds : null;
    }

    private static LogicalBounds PaintedBounds(SlideObject item)
    {
        if (item.Group is not null)
        {
            var children = SlideObjectTree.Project(item).Select(PaintedBounds).ToArray();
            double left = children.Min(bounds => bounds.X), top = children.Min(bounds => bounds.Y);
            return new(left, top, children.Max(bounds => bounds.X + bounds.Width) - left,
                children.Max(bounds => bounds.Y + bounds.Height) - top);
        }
        if (item.Connector is not null)
        {
            var vertices = SlideConnectorGeometry.GetTransformedPath(item);
            // Include the miter at a right-angle bend even when the route extends past its endpoint frame.
            double padding = 1.25 * Math.Sqrt(.5);
            double left = vertices.Min(point => point.X) - padding, top = vertices.Min(point => point.Y) - padding;
            double right = vertices.Max(point => point.X) + padding, bottom = vertices.Max(point => point.Y) + padding;
            return new(left, top, right - left, bottom - top);
        }
        var bounds = item.Bounds;
        if (item.Rotation % 360 == 0 && item.Stroke is null && item.Kind != SlideObjectKind.Line) return bounds;
        double angle = item.Rotation % 360 * (Math.PI / 180);
        double cos = Math.Cos(angle), sin = Math.Sin(angle);
        double lineX = item.FlipHorizontal ? -bounds.Width : bounds.Width;
        double lineY = item.FlipVertical ? -bounds.Height : bounds.Height;
        var (width, height) = item.Kind switch
        {
            SlideObjectKind.Line => (Math.Abs(lineX * cos - lineY * sin), Math.Abs(lineX * sin + lineY * cos)),
            SlideObjectKind.Ellipse when item.Text.Length == 0 =>
                (Math.Sqrt(Math.Pow(bounds.Width * cos, 2) + Math.Pow(bounds.Height * sin, 2)),
                    Math.Sqrt(Math.Pow(bounds.Width * sin, 2) + Math.Pow(bounds.Height * cos, 2))),
            _ => (bounds.Width * Math.Abs(cos) + bounds.Height * Math.Abs(sin), bounds.Width * Math.Abs(sin) + bounds.Height * Math.Abs(cos))
        };
        // The built-in stage and fixed renderer draw one logical-point outlines; the line uses 1.25 points.
        double stroke = item.Kind == SlideObjectKind.Line ? 1.25 : item.Stroke is null ? 0 : 1;
        width += stroke;
        height += stroke;
        return new(bounds.X + (bounds.Width - width) / 2, bounds.Y + (bounds.Height - height) / 2, width, height);
    }
}
