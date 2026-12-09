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
        var group = new SlideObject(Guid.NewGuid(), SlideObjectKind.Group, bounds)
        {
            Group = new("Operating plan", bounds, [first, second])
        };
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [group]);
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]));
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
        }
        Console.WriteLine("Verified editable PPTX and JWORK object names, visibility and group stacking order.");
    }
}
