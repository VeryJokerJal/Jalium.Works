using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Visio;

public enum DiagramLinkStatus { Current, Unavailable, MissingColumn, MissingRow }

/// <summary>Locates a value by column names and a stable row key, never by an external path or row position.</summary>
public sealed record DiagramDataLink(string Source, string KeyColumn, string Key, string ValueColumn,
    DateTimeOffset RefreshedUtc, DiagramLinkStatus Status = DiagramLinkStatus.Current);

/// <summary>Below Low, from Low to High, and at or above High are the three numeric bands.</summary>
public sealed record DiagramIndicator(string Field, double Low, double High, bool HigherIsBetter = true);

public sealed record DiagramRefresh(DiagramDocument Draft, int Refreshed, ImmutableArray<DiagramIssue> Issues);

public static partial class VisioSdk
{
    public static DiagramDocument BindField(DiagramDocument document, Guid pageId, Guid shapeId, string fieldName,
        DiagramTable table, string key, string column, DateTimeOffset refreshedAt, bool replace = false)
    {
        ArgumentNullException.ThrowIfNull(table);
        var page = Page(document, pageId);
        var shape = page.Shapes.FirstOrDefault(s => s.Id == shapeId) ?? throw new ArgumentException("形状不存在。", nameof(shapeId));
        var field = shape.Fields.FirstOrDefault(item => item.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase));
        if (field is not null && !replace) throw new InvalidOperationException("同名字段已存在，请指定其他字段名。");
        if (!table.TryGetValue(key, column, out string value)) throw new InvalidDataException("所选行或列已不存在。");
        string actual = table.Columns.First(name => name.Equals(column, StringComparison.OrdinalIgnoreCase));
        var entry = new DiagramField(field?.Name ?? fieldName, value)
        {
            Link = new(table.Source, table.KeyColumn, key, actual, refreshedAt.ToUniversalTime())
        };
        return WithShape(document, pageId, shape with
        {
            Fields = field is null ? shape.Fields.Add(entry) : shape.Fields.Replace(field, entry)
        });
    }

    public static DiagramDocument UnlinkField(DiagramDocument document, Guid pageId, Guid shapeId, string fieldName)
    {
        var shape = Page(document, pageId).Shapes.FirstOrDefault(s => s.Id == shapeId) ??
            throw new ArgumentException("形状不存在。", nameof(shapeId));
        var field = shape.Fields.FirstOrDefault(item => item.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("形状字段不存在。", nameof(fieldName));
        if (field.Link is null) return document;
        return WithShape(document, pageId, shape with { Fields = shape.Fields.Replace(field, field with { Link = null }) });
    }

    /// <summary>Refresh one named source across a drawing. A missing source or row retains the last good value and timestamp.</summary>
    public static DiagramRefresh RefreshData(DiagramDocument document, string source, DiagramTable? table,
        DateTimeOffset refreshedAt, CancellationToken token = default)
    {
        Validate(document, token);
        DiagramTable.ValidateSource(source);
        if (table is not null && !string.Equals(source, table.Source, StringComparison.Ordinal))
            throw new ArgumentException("所选文件名称与原始数据源不符。", nameof(table));
        var pages = document.Pages.ToBuilder();
        var issues = ImmutableArray.CreateBuilder<DiagramIssue>();
        int refreshed = 0;
        bool update = false;
        for (int p = 0; p < pages.Count; p++)
        {
            var page = pages[p];
            var locked = page.Layers.Where(layer => layer.Locked).Select(layer => layer.Id).ToHashSet();
            var shapes = page.Shapes.ToBuilder();
            bool edited = false;
            for (int s = 0; s < shapes.Count; s++)
            {
                token.ThrowIfCancellationRequested();
                var shape = shapes[s];
                ImmutableArray<DiagramField>.Builder? fields = null;
                for (int i = 0; i < shape.Fields.Length; i++)
                {
                    var field = shape.Fields[i];
                    if (field.Link is not { } link || link.Source != source) continue;
                    if (locked.Contains(shape.LayerId))
                    {
                        issues.Add(new("DATA_LOCKED", shape.Id, $"{field.Name} · 图层已锁定，已跳过。"));
                        continue;
                    }
                    var value = field.Value;
                    var status = DiagramLinkStatus.Current;
                    if (table is null) status = DiagramLinkStatus.Unavailable;
                    else if (!string.Equals(link.KeyColumn, table.KeyColumn, StringComparison.OrdinalIgnoreCase) ||
                        !table.Columns.Contains(link.ValueColumn, StringComparer.OrdinalIgnoreCase))
                        status = DiagramLinkStatus.MissingColumn;
                    else if (!table.TryGetValue(link.Key, link.ValueColumn, out var latest)) status = DiagramLinkStatus.MissingRow;
                    else value = latest;
                    var refreshedLink = link with { Status = status };
                    if (status == DiagramLinkStatus.Current)
                    {
                        if (refreshedAt < link.RefreshedUtc)
                            throw new InvalidOperationException("本次刷新时间早于已保存的数据时间。");
                        refreshed++;
                        refreshedLink = refreshedLink with { RefreshedUtc = refreshedAt.ToUniversalTime() };
                    }
                    else issues.Add(LinkProblem(shape.Id, field.Name, status));
                    if (value == field.Value && refreshedLink == link) continue;
                    fields ??= shape.Fields.ToBuilder();
                    fields[i] = field with { Value = value, Link = refreshedLink };
                }
                if (fields is null) continue;
                shapes[s] = shape with { Fields = fields.ToImmutable() };
                edited = true;
            }
            if (!edited) continue;
            pages[p] = page with { Shapes = shapes.ToImmutable() };
            update = true;
        }
        if (!update) return new(document, refreshed, issues.ToImmutable());
        var draft = document with { Pages = pages.ToImmutable() };
        var calculation = Recalculate(draft, token);
        CheckLocks(document, calculation.Draft);
        issues.AddRange(calculation.Issues);
        return new(calculation.Draft, refreshed, issues.ToImmutable());
    }

    internal static DiagramIssue LinkProblem(Guid id, string name, DiagramLinkStatus status)
    {
        string reason = status switch
        {
            DiagramLinkStatus.MissingColumn => "列已变更",
            DiagramLinkStatus.MissingRow => "行已移除",
            _ => "来源不可用"
        };
        return new("DATA_STALE", id, $"{name} · {reason}，已保留上次的值。");
    }

    internal static bool TryIndicator(DiagramShape shape, out int band)
    {
        band = 0;
        if (shape.Indicator is not { } rule) return false;
        var field = shape.Fields.FirstOrDefault(f => string.Equals(f?.Name, rule.Field, StringComparison.OrdinalIgnoreCase));
        if (!double.TryParse(field?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) ||
            !double.IsFinite(number)) return false;
        int level = number < rule.Low ? -1 : number < rule.High ? 0 : 1;
        band = rule.HigherIsBetter ? level : -level;
        return true;
    }
}
