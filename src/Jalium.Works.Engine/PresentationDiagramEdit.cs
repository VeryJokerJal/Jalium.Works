using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal sealed record DiagramTextSource(PresentationTextSource? Text, bool Empty,
    ImmutableDictionary<string, PresentationTextSource>? Drawing);

internal sealed record PresentationDiagramSource(string Part, string? DrawingPart, string? Root, string ShapeIndex,
    bool CanRebuild, ImmutableDictionary<string, DiagramTextSource> Points)
{
    internal static string Key(SlideDiagramNode node) => node.SourceId ?? node.Id.ToString("B").ToUpperInvariant();

    internal bool Plan(SlideObject before, SlideObject after, out PresentationDiagramEdit? edit)
    {
        edit = null;
        if (before.Group is not { Diagram: { } old } first || after.Group is not { Diagram: { } next } second ||
            first.ChildBounds != second.ChildBounds || old.Layout != next.Layout || old.SourceLayout != next.SourceLayout ||
            old.UsesFallback != next.UsesFallback) return false;
        bool structural = !old.Links.SequenceEqual(next.Links);
        if (structural && !CanRebuild) return false;
        var original = old.Read(first);
        var revised = next.Read(second);
        var expected = SlideDiagramDrawing.Build(before.Id, second.Name, first.ChildBounds, revised, first);
        if (!expected.Children.SequenceEqual(second.Children)) return false;

        var byId = original.Nodes.ToDictionary(n => n.Id);
        var changes = ImmutableArray.CreateBuilder<DiagramLabelEdit>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in revised.Nodes)
        {
            string key = Key(node);
            if (!keys.Add(key)) return false;
            if (!byId.TryGetValue(node.Id, out var prior))
            {
                if (node.SourceId is not null || Points.ContainsKey(key)) return false;
                continue;
            }
            if (prior.SourceId != node.SourceId || !Points.TryGetValue(key, out var source)) return false;
            if (prior.Text == node.Text) continue;
            var start = PresentationTextEdit.Paragraphs(prior.Text);
            var end = PresentationTextEdit.Paragraphs(node.Text);
            if (!source.Empty && (source.Text is null || !source.Text.TryEdit(start, end, out _))) return false;
            if (DrawingPart is not null && (source.Drawing is not { Count: > 0 } drawing ||
                drawing.Values.Any(text => !text.TryEdit(start, end, out _)))) return false;
            changes.Add(new(key, new(start, end), source.Empty, [.. source.Drawing?.Keys ?? []]));
        }
        if (structural || changes.Count != 0)
            edit = new(this, original, revised, changes.ToImmutable(), structural);
        return true;
    }
}

internal sealed record DiagramLabelEdit(string Key, PresentationTextEdit Text, bool Empty, ImmutableArray<string> DrawingKeys);

internal sealed record PresentationDiagramEdit(PresentationDiagramSource Source, SlideDiagram Before, SlideDiagram After,
    ImmutableArray<DiagramLabelEdit> Labels, bool Structural);
