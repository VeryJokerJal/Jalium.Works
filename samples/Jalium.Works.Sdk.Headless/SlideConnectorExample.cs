using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

internal static class SlideConnectorExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var source = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(30, 30, 50, 30), Fill: "#E6EDEC")
            { Name = "Intake" };
        var target = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(180, 30, 50, 30), Fill: "#CFE4E8")
            { Name = "Review" };
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [source, target]);
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide], 300, 190));
        var connector = new SlideConnector(SlideConnectorKind.OffsetElbow, new(source.Id, 3), new(target.Id, 1), 60_000);
        Guid id = PowerPointSdk.CreateConnector(session, slide.Id, new(80, 45), new(180, 45), connector);
        PowerPointSdk.MoveObjects(session, slide.Id, [target.Id], 10, 60, bypassSnapping: true);

        foreach (var format in new[] { DocumentFormat.Pptx, DocumentFormat.Works })
        {
            using var copy = new MemoryStream();
            await session.SaveCopyAsync(copy, format, cancellationToken: token);
            copy.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(copy,
                new WorksOpenOptions("workflow" + DocumentStore.Extension(format)), token);
            VerifyConnector(reopened, new(80, 45));
            PowerPointSdk.MoveObjects(reopened, slide.Id, [source.Id], 0, 14, bypassSnapping: true);
            VerifyConnector(reopened, new(80, 59));
            if (!reopened.Undo()) throw new InvalidDataException("The connector update did not undo with its source shape.");
            VerifyConnector(reopened, new(80, 45));
        }

        Console.WriteLine("POWERPOINT_CONNECTORS_OK: Native PPTX and JWORK preserve live attachments and undo.");

        void VerifyConnector(WorksSession current, SlideConnectorPoint start)
        {
            var item = PowerPointSdk.GetConnector(current, slide.Id, id);
            if (item.Connector != connector || SlideConnectorGeometry.GetPath(item).Length != 4 ||
                SlideConnectorGeometry.GetEndpoints(item) != (start, new SlideConnectorPoint(190, 105)))
                throw new InvalidDataException("The reconnected shapes did not retain their geometry and attachments.");
        }
    }
}
