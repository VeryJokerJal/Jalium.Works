using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

internal static class SlideSelectionExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var first = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(46, 75, 230, 52), "Budget proposal");
        var second = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(46, 139, 230, 52), "Scenario notes", Fill: "#DFEDEE");
        var bounds = new LogicalBounds(46, 75, 230, 116);
        var group = new SlideObject(Guid.NewGuid(), SlideObjectKind.Group, new(92, 81, 306, 108), Rotation: 21)
        {
            Group = new("Operating plan", bounds, [first, second]), FlipHorizontal = true
        };
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [group]);
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]));
        var initial = PowerPointSdk.GetObjectGeometry(session, slide.Id, second.Id);
        PowerPointSdk.MoveObjects(session, slide.Id, [second.Id], 18, -6, bypassSnapping: true);
        var moved = PowerPointSdk.GetObjectGeometry(session, slide.Id, second.Id);
        if (Math.Abs(moved.Bounds.X - initial.Bounds.X - 18) > .001 || Math.Abs(moved.Bounds.Y - initial.Bounds.Y + 6) > .001)
            throw new InvalidDataException("A movement inside a transformed group did not use slide coordinates.");
        PowerPointSdk.RotateObjects(session, slide.Id, [second.Id], 55);
        var rotated = PowerPointSdk.GetObjectGeometry(session, slide.Id, second.Id);
        PowerPointSdk.SetObjectProperties(session, slide.Id, first.Id, "FY28 budget", hidden: true, layerIndex: 1);
        PowerPointSdk.SetObjectProperties(session, slide.Id, group.Id, hidden: true);

        foreach (var format in new[] { DocumentFormat.Pptx, DocumentFormat.Works })
        {
            using var data = new MemoryStream();
            await session.SaveCopyAsync(data, format, cancellationToken: token);
            data.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(data, new("operating-plan" + DocumentStore.Extension(format)), token);
            var layered = PowerPointSdk.GetSelectionObjects(reopened, slide.Id);
            if (layered.Length != 3 || layered[1].Id != first.Id || layered[1].Name != "FY28 budget" || !layered[1].Hidden ||
                layered[2].Hidden || !layered[2].HiddenByAncestor || layered[1].ParentId != group.Id)
                throw new InvalidDataException("The object stack, selection name or visibility changed during round-trip.");
            PowerPointSdk.SetObjectProperties(reopened, slide.Id, group.Id, hidden: false);
            var revealed = PowerPointSdk.GetSelectionObjects(reopened, slide.Id);
            if (!revealed[1].Hidden || revealed[2].HiddenByAncestor)
                throw new InvalidDataException("Restoring the group changed a member's individual visibility.");
            var geometry = PowerPointSdk.GetObjectGeometry(reopened, slide.Id, second.Id);
            if (Math.Abs(geometry.Bounds.X - rotated.Bounds.X) > .001 || Math.Abs(geometry.Bounds.Y - rotated.Bounds.Y) > .001 ||
                Math.Abs(geometry.Bounds.Width - moved.Bounds.Width) > .001 || Math.Abs(geometry.Bounds.Height - moved.Bounds.Height) > .001 ||
                Math.Abs(geometry.Rotation - rotated.Rotation) > .001 || geometry.FlipHorizontal != rotated.FlipHorizontal)
                throw new InvalidDataException("Editable group member placement changed during round-trip.");
        }
        Console.WriteLine("Verified editable PPTX and JWORK object names, visibility and group stacking order.");
        Console.WriteLine("Verified slide-coordinate group member transforms in PPTX and JWORK.");
    }
}
