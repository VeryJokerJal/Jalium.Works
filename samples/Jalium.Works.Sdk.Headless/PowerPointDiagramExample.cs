using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;

internal static class PowerPointDiagramExample
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var page = new Slide(Guid.NewGuid(), "#FFFFFF", []);
        await using var session = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [page]));
        var launch = new SlideDiagramNode(Guid.NewGuid(), "发布计划");
        var design = new SlideDiagramNode(Guid.NewGuid(), "产品设计", launch.Id);
        var diagram = new SlideDiagram(SlideDiagramLayout.Hierarchy, [launch, design,
            new(Guid.NewGuid(), "研发", launch.Id), new(Guid.NewGuid(), "发布", launch.Id)]);
        var id = PowerPointSdk.CreateDiagram(session, page.Id, new(48, 68, 864, 396), diagram);
        var change = diagram.Insert(new(Guid.NewGuid(), "可用性验证", design.Id))
            .ChangeLayout(SlideDiagramLayout.HorizontalTree);
        var edit = PowerPointSdk.SetDiagram(session, page.Id, id, change, expectedRevision: 1);
        if (!edit.Changed || !session.Undo() || !session.Redo())
            throw new InvalidDataException("The diagram edit was not undoable.");
        foreach (var format in new[] { DocumentFormat.Pptx, DocumentFormat.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format, cancellationToken: token);
            stream.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(stream, new("launch" + DocumentStore.Extension(format)), token);
            var restored = PowerPointSdk.GetDiagram(reopened, page.Id, id);
            var group = PowerPointSdk.GetDocument(reopened).Slides.Single().Objects.Single().Group;
            if (restored.Layout != change.Layout || !restored.Nodes.SequenceEqual(change.Nodes) ||
                group?.Children.Count(item => item.Connector is { Start: not null, End: not null }) != 4)
                throw new InvalidDataException("The slide diagram lost a node or an attachment.");
        }
        Console.WriteLine("WORKS_PPT_DIAGRAM_OK");
    }
}
