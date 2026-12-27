using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

public sealed record WorksCompatibilityLocation(CompatibilityTarget Target, string Label, bool CanLocate);

public sealed record WorksCompatibilityItem(CompatibilityNotice Notice, ImmutableArray<WorksCompatibilityLocation> Locations);

/// <summary>Import findings resolved against a specific document revision.</summary>
public sealed record WorksCompatibilityReport(Guid DocumentId, long Revision, ImmutableArray<WorksCompatibilityItem> Items);

internal static class WorksCompatibility
{
    internal static WorksCompatibilityReport Review(DocumentSnapshot snapshot, ImmutableArray<CompatibilityNotice> notices)
    {
        if (notices.IsDefaultOrEmpty) return new(snapshot.Document.Id, snapshot.Revision, []);
        Func<CompatibilityTarget, WorksCompatibilityLocation> resolve = snapshot.Document switch
        {
            PresentationDocument deck => PresentationLocations(deck),
            WorkbookDocument book => WorkbookLocations(book),
            TextDocument text => TextLocations(text),
            _ => Missing
        };
        return new(snapshot.Document.Id, snapshot.Revision, [.. notices.Select(notice => new WorksCompatibilityItem(notice,
            notice.Targets.IsDefaultOrEmpty ? [] : [.. notice.Targets.Select(resolve)]))]);
    }

    private static WorksCompatibilityLocation Missing(CompatibilityTarget target) => new(target, "当前位置不可用", false);

    private static Func<CompatibilityTarget, WorksCompatibilityLocation> PresentationLocations(PresentationDocument deck)
    {
        var slides = deck.Slides.Select((slide, index) => (slide, index)).ToDictionary(item => item.slide.Id);
        return target =>
        {
            if (!slides.TryGetValue(target.ContainerId, out var entry)) return Missing(target);
            string title = $"第 {entry.index + 1} 张幻灯片";
            if (target.ObjectId is { } id)
            {
                if (SlideObjectTree.Find(entry.slide.Objects, id) is not { } location) return Missing(target);
                string? name = SlideObjectSelection.ExplicitName(location.Source);
                if (string.IsNullOrWhiteSpace(name)) name = location.Source.AlternateText;
                title += " · " + (string.IsNullOrWhiteSpace(name) ? SlideObjectLabel(location.Source) : name);
                if (!location.IsVisible) return new(target, title + "（已隐藏）", false);
            }
            if (target.Segment is { } segment) title += " · " + segment;
            return new(target, title, true);
        };
    }

    private static Func<CompatibilityTarget, WorksCompatibilityLocation> WorkbookLocations(WorkbookDocument book)
    {
        var worksheets = book.Sheets.ToDictionary(sheet => sheet.Id);
        return target =>
        {
            if (!worksheets.TryGetValue(target.ContainerId, out var sheet)) return Missing(target);
            if (!sheet.IsVisible || sheet.IsChartSheet) return new(target, sheet.Name, false);
            if (target.ObjectId is null) return new(target, sheet.Name, true);
            var drawing = sheet.DrawingPassthrough.FirstOrDefault(item => item.Id == target.ObjectId.Value);
            var position = drawing?.Anchor ?? sheet.EmbeddedObjects.FirstOrDefault(item => item.Id == target.ObjectId.Value)?.Anchor;
            return position is { } anchor ? new(target, $"{sheet.Name} · {anchor.From.Cell}", true) : Missing(target);
        };
    }

    private static Func<CompatibilityTarget, WorksCompatibilityLocation> TextLocations(TextDocument text)
    {
        var paragraphs = TextComments.Paragraphs(text).Select((paragraph, index) => (paragraph, index))
            .ToDictionary(item => item.paragraph.Id);
        var figures = text.Figures.ToDictionary(figure => figure.Root.Id);
        return target =>
        {
            if (!paragraphs.TryGetValue(target.ContainerId, out var entry)) return Missing(target);
            if (target.ObjectId is not { } objectId) return new(target, $"第 {entry.index + 1} 段", true);
            if (figures.TryGetValue(objectId, out var figure) && figure.AnchorParagraphId == target.ContainerId)
                return new(target, $"第 {entry.index + 1} 段 · {(string.IsNullOrWhiteSpace(figure.Root.Name) ? "图表" : figure.Root.Name)}", true);
            var picture = entry.paragraph.Runs.FirstOrDefault(run => run.Picture?.Id == objectId)?.Picture;
            if (picture is null) return Missing(target);
            var title = string.IsNullOrWhiteSpace(picture.AlternateText) ? "图片" : picture.AlternateText;
            return new(target, $"第 {entry.index + 1} 段 · {title}", true);
        };
    }

    private static string SlideObjectLabel(SlideObject item) => item.Visual?.Kind switch
    {
        SlideVisualKind.Model3D => "三维模型", SlideVisualKind.Svg => "SVG 图片",
        _ => item.Kind switch
        {
            SlideObjectKind.Image => "图片", SlideObjectKind.Chart => "图表", SlideObjectKind.Table => "表格",
            SlideObjectKind.Group => "组合", SlideObjectKind.Text => "文本框", _ => "对象"
        }
    };
}
