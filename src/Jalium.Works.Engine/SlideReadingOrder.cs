using System.Collections.Immutable;

namespace Jalium.Works.Engine;

/// <summary>Resolves slide reading order independently of paint order.</summary>
public static class SlideReadingOrder
{
    /// <summary>Returns the explicit order followed by any objects added after that order was assigned.</summary>
    public static ImmutableArray<SlideObject> Resolve(Slide slide)
    {
        ArgumentNullException.ThrowIfNull(slide);
        if (slide.ReadingOrder.IsDefaultOrEmpty || slide.Objects.IsDefaultOrEmpty)
            return slide.Objects.IsDefault ? [] : slide.Objects;
        var remaining = slide.Objects.ToDictionary(item => item.Id);
        var ordered = ImmutableArray.CreateBuilder<SlideObject>(slide.Objects.Length);
        foreach (Guid id in slide.ReadingOrder)
            if (remaining.Remove(id, out var item)) ordered.Add(item);
        foreach (var item in slide.Objects)
            if (remaining.ContainsKey(item.Id)) ordered.Add(item);
        return ordered.MoveToImmutable();
    }

    public static string GetName(SlideObject item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!string.IsNullOrWhiteSpace(item.AlternateText)) return item.AlternateText;
        if (item.Group is { } group) return group.Name;
        if (!string.IsNullOrWhiteSpace(item.Text)) return item.RichText?.AccessibleText ?? item.Text;
        if (item.Chart is { Title.Length: > 0 } chart) return chart.Title;
        return item.Kind switch
        {
            SlideObjectKind.Image => "图片",
            SlideObjectKind.Table => "表格",
            SlideObjectKind.Chart => "图表",
            SlideObjectKind.Media => item.Media?.Name ?? "媒体",
            SlideObjectKind.Line => "线条",
            SlideObjectKind.Text => "文本框",
            _ => "形状"
        };
    }
}
