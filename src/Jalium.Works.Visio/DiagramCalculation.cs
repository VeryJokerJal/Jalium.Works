using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Visio;

public sealed record DiagramCell(Guid ShapeId, string Name);
public sealed record DiagramDependency(DiagramCell Source, DiagramCell Dependent);
public sealed record DiagramCalculation(DiagramDocument Draft, ImmutableArray<DiagramCell> Changed,
    ImmutableArray<DiagramDependency> Dependencies, ImmutableArray<DiagramIssue> Issues);

public static partial class VisioSdk
{
    /// <summary>Recomputes numeric shape data and dimensions in points, retaining cached values and expressions on errors.</summary>
    public static DiagramCalculation Recalculate(DiagramDocument document, CancellationToken token = default)
    {
        Validate(document, token);
        var result = Calculate(document, token);
        CheckLocks(document, result.Draft);
        return result;
    }

    internal static DiagramCalculation Calculate(DiagramDocument document, CancellationToken token)
    {
        var drafts = document.Pages;
        var changed = ImmutableArray.CreateBuilder<DiagramCell>();
        var links = ImmutableArray.CreateBuilder<DiagramDependency>();
        var issues = ImmutableArray.CreateBuilder<DiagramIssue>();
        var masters = document.Masters.ToDictionary(m => m.Id);
        for (int i = 0; i < drafts.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var page = drafts[i];
            if (page.Shapes.All(shape => shape.WidthFormula is null && shape.HeightFormula is null &&
                !shape.Fields.Any(field => field.Formula is not null))) continue;
            var calculation = new DiagramEvaluator(page, masters, changed, links, issues, token);
            var result = calculation.Run();
            if (page != result) drafts = drafts.SetItem(i, result);
        }
        var draft = drafts == document.Pages ? document : document with { Pages = drafts };
        return new(draft, changed.ToImmutable(), links.ToImmutable(), issues.ToImmutable());
    }
}

internal sealed class DiagramEvaluator(DiagramPage page, Dictionary<Guid, DiagramMaster> masters,
    ImmutableArray<DiagramCell>.Builder changed, ImmutableArray<DiagramDependency>.Builder dependencies,
    ImmutableArray<DiagramIssue>.Builder issues, CancellationToken token)
{
    private readonly Dictionary<int, DiagramShape> _numbers = page.Shapes.Where(s => s.SheetId != 0).ToDictionary(s => s.SheetId);
    private readonly Dictionary<DiagramCell, double> _values = [];
    private readonly Dictionary<DiagramCell, DiagramFormulaException> _failed = [];
    private readonly HashSet<DiagramCell> _visiting = [];
    private readonly HashSet<DiagramDependency> _links = [];

    internal DiagramPage Run()
    {
        var shapes = page.Shapes.ToBuilder();
        bool any = false;
        for (int i = 0; i < shapes.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var shape = shapes[i];
            var next = shape;
            var bounds = VisioSdk.Resolve(shape, masters[shape.MasterId]).Bounds;
            if (shape.WidthFormula is not null && Try(shape, "Width", out double w) && w != bounds.Width)
            {
                next = next with { Width = w };
                changed.Add(new(shape.Id, "Width"));
            }
            if (shape.HeightFormula is not null && Try(shape, "Height", out double h) && h != bounds.Height)
            {
                next = next with { Height = h };
                changed.Add(new(shape.Id, "Height"));
            }
            for (int j = 0; j < shape.Fields.Length; j++)
            {
                var field = shape.Fields[j];
                string name = "Prop." + field.Name;
                if (field.Formula is null || !Try(shape, name, out double value)) continue;
                var updated = value.ToString("R", CultureInfo.InvariantCulture);
                if (updated == field.Value) continue;
                next = next with { Fields = next.Fields.SetItem(j, field with { Value = updated }) };
                changed.Add(new(shape.Id, name));
            }
            if (ReferenceEquals(shape, next)) continue;
            shapes[i] = next;
            any = true;
        }
        return any ? page with { Shapes = shapes.ToImmutable() } : page;
    }

    private bool Try(DiagramShape shape, string name, out double value)
    {
        try { value = Evaluate(shape, name); return true; }
        catch (DiagramFormulaException e)
        {
            issues.Add(new(e.Code, shape.Id, $"{name} · {e.Message}"));
            value = 0;
            return false;
        }
    }

    private double Evaluate(DiagramShape shape, string name)
    {
        token.ThrowIfCancellationRequested();
        var key = new DiagramCell(shape.Id, name);
        if (_values.TryGetValue(key, out var cached)) return cached;
        if (_failed.TryGetValue(key, out var failure)) throw failure;
        if (_visiting.Count >= 48) throw new DiagramFormulaException("FORMULA_DEPTH", "引用层数过多，已保留原值。");
        if (!_visiting.Add(key)) throw new DiagramFormulaException("FORMULA_CYCLE", "存在循环引用，已保留原值。");
        try
        {
            double value;
            if (name is "Width" or "Height")
            {
                var master = masters[shape.MasterId];
                bool width = name == "Width";
                string? rule = width ? shape.WidthFormula : shape.HeightFormula;
                value = rule is not null ? Formula(rule) :
                    width ? shape.Width ?? master.Width : shape.Height ?? master.Height;
                if (value < 12 || (width ? value + shape.X > page.Width : value + shape.Y > page.Height))
                    throw new DiagramFormulaException("FORMULA_BOUNDS", "计算出的尺寸超出绘图范围，已保留原尺寸。");
            }
            else
            {
                var field = Field(shape, name[5..]);
                if (field.Formula is { } formula) value = Formula(formula);
                else if (!double.TryParse(field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out value) || !double.IsFinite(value))
                    throw new DiagramFormulaException("FORMULA_TYPE", "引用的形状数据不是数值，已保留原值。");
            }
            _values[key] = value;
            return value;
        }
        catch (DiagramFormulaException e)
        {
            _failed[key] = e;
            throw;
        }
        finally { _visiting.Remove(key); }

        double Formula(string expression) => new DiagramExpression(expression, Lookup).Evaluate();

        double Lookup(string reference)
        {
            var target = shape;
            int bang = reference.IndexOf('!');
            if (bang >= 0)
            {
                if (bang <= 6 || !reference.StartsWith("Sheet.", StringComparison.OrdinalIgnoreCase) ||
                    !int.TryParse(reference.AsSpan(6, bang - 6), NumberStyles.None, CultureInfo.InvariantCulture, out int number) ||
                    !_numbers.TryGetValue(number, out target))
                    throw Missing();
                reference = reference[(bang + 1)..];
            }
            string path;
            if (reference.Equals("Width", StringComparison.OrdinalIgnoreCase)) path = "Width";
            else if (reference.Equals("Height", StringComparison.OrdinalIgnoreCase)) path = "Height";
            else if (reference.StartsWith("Prop.", StringComparison.OrdinalIgnoreCase))
            {
                var value = reference[5..];
                if (value.EndsWith(".Value", StringComparison.OrdinalIgnoreCase)) value = value[..^6];
                path = "Prop." + Field(target, value).Name;
            }
            else throw Missing();
            var link = new DiagramDependency(new(target.Id, path), key);
            if (_links.Add(link)) dependencies.Add(link);
            return Evaluate(target, path);
        }
    }

    private static DiagramField Field(DiagramShape shape, string name) =>
        shape.Fields.FirstOrDefault(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? throw Missing();

    private static DiagramFormulaException Missing() => new("FORMULA_REFERENCE", "引用的形状或字段不存在，已保留原值。");
}
