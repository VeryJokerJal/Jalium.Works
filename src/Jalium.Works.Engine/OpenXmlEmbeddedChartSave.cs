using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private sealed record EmbeddedChartWorkbook(string Part, string Relationship, byte[] Bytes, WorkbookDocument Model,
        WorkbookPackageLayout Layout);

    private static OfficeChartPackageSource? InspectEmbeddedChart(PackageReader package, string part, XElement root,
        WorksheetChart native, SlideChart chart, Guid chartId, EmbeddedChartWorkbook data)
    {
        if (data.Model.Protection is not null || data.Model.PrecisionAsDisplayed || !data.Layout.CanPreserveIdentity) return null;
        if (EquivalentChartXml(root, WriteOfficeChartPart(chartId, chart, data.Relationship), ignoreCachedValues: true) &&
            SameGeneratedChartWorkbook(package, data.Bytes, chart, chartId))
            return new(part, new(data.Part, data.Relationship, true, []));

        var series = OfficeChartSeries(root);
        if (series.Length != chart.Series.Length) return null;
        var bindings = ImmutableArray.CreateBuilder<OfficeChartSeriesCells>(series.Length);
        for (int index = 0; index < series.Length; index++)
        {
            var source = native.Series[index];
            string categoryType = source.Categories?.Kind == WorksheetChartDataKind.Numbers ? "num" : "str";
            if (CellBinding(series[index], "tx", "str", source.NameSource, 1) is not { } name ||
                CellBinding(series[index], "cat", categoryType, source.Categories, chart.Categories.Length) is not { } categories ||
                CellBinding(series[index], "val", "num", source.Values, chart.Categories.Length) is not { } values)
                return null;
            bindings.Add(new(name, categories, values));
        }
        return new(part, new(data.Part, data.Relationship, false, bindings.MoveToImmutable()));

        OfficeChartCellRange? CellBinding(XElement row, string field, string type, WorksheetChartSource? binding, int count)
        {
            if (binding?.Formula is not { } formula || formula.LastIndexOf('!') <= 1 ||
                OfficeChartDataCache(row, field, type, formula) is null)
                return null;
            int separator = formula.LastIndexOf('!');
            string name = formula[1..separator];
            if (name.StartsWith('\''))
            {
                if (!name.EndsWith('\'') || name.Length < 3) return null;
                name = name[1..^1].Replace("''", "'", StringComparison.Ordinal);
            }
            if (name.IndexOfAny(['[', ']']) >= 0 || !WorksheetPrintSettings.TryParseArea(formula[(separator + 1)..], out var area) ||
                area.Count != count || area.Top != area.Bottom && area.Left != area.Right ||
                data.Model.Sheets.FirstOrDefault(sheet => sheet.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is not { } sheet ||
                sheet.IsChartSheet || sheet.Protection is not null || !data.Layout.Worksheets.TryGetValue(sheet.Id, out var layout) ||
                !layout.OrderedCoordinates || layout.ProtectedRanges.Any(area.Intersects) ||
                sheet.Merges.Any(merge => area.Intersects(merge.Range)) || sheet.Tables.Any(table => area.Intersects(table.Range)))
                return null;
            var range = new OfficeChartCellRange(sheet.Id, area, formula, type == "num");
            for (int index = 0; index < count; index++)
            {
                var address = range.AddressAt(index);
                if (sheet.Cells.GetValueOrDefault(address)?.IsFormula == true || layout.ProtectedCells.Contains(address) ||
                    layout.ModeledDynamicFormulas.Contains(address) || layout.RichTextCells.Contains(address) ||
                    layout.UnsupportedRichTextCells.Contains(address))
                    return null;
            }
            return range;
        }
    }

    private static bool SameGeneratedChartWorkbook(PackageReader owner, byte[] bytes, SlideChart chart, Guid chartId)
    {
        using var actual = new PackageReader(bytes, owner.Cancellation);
        using var expected = new PackageReader(Write(BuildChartWorkbook(chartId, chart), DocumentFormat.Xlsx, owner.Cancellation),
            owner.Cancellation);
        if (!actual.Parts.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(expected.Parts)) return false;
        foreach (string part in expected.Parts)
        {
            owner.CheckCancellation();
            if (actual.TryXml(part) is not { } existing || !EquivalentChartXml(existing, expected.Xml(part))) return false;
        }
        return true;
    }

    private static bool EquivalentChartXml(XElement first, XElement second, bool ignoreCachedValues = false) =>
        XNode.DeepEquals(ComparableChartXml(first, ignoreCachedValues), ComparableChartXml(second, ignoreCachedValues));

    private static XElement ComparableChartXml(XElement element, bool ignoreCachedValues)
    {
        // Source cells can change before the Office chart cache has been refreshed.
        var cache = element.Parent?.Parent?.Name;
        bool cachedValue = ignoreCachedValues && element.Name == ChartXml + "v" && element.Parent?.Name == ChartXml + "pt" &&
            (cache == ChartXml + "numCache" || cache == ChartXml + "strCache");
        return new XElement(element.Name,
            element.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration)
                .OrderBy(attribute => attribute.Name.ToString(), StringComparer.Ordinal).Select(attribute => new XAttribute(attribute)),
            element.Nodes().Where(node => node is not XText text ||
                    !cachedValue && (!element.HasElements || !string.IsNullOrWhiteSpace(text.Value)))
                .Select(node => node is XElement child ? ComparableChartXml(child, ignoreCachedValues) : node));
    }

    private static XElement[] OfficeChartSeries(XElement root) =>
        root.Element(ChartXml + "chart")?.Element(ChartXml + "plotArea")?.Elements()
            .Where(element => element.Name.Namespace == ChartXml && element.Name.LocalName.EndsWith("Chart", StringComparison.Ordinal))
            .SelectMany(element => element.Elements(ChartXml + "ser")).ToArray() ?? [];

    private static XElement? OfficeChartDataCache(XElement series, string field, string type, string formula)
    {
        var reference = series.Element(ChartXml + field)?.Element(ChartXml + (type + "Ref"));
        if (reference is null || reference.Element(ChartXml + "f")?.Value != formula[1..] ||
            reference.Element(ChartXml + (type + "Cache")) is not { } cache ||
            cache.Elements().Any(node => node.Name != ChartXml + "formatCode" && !KnownPoint(node)))
            return null;
        return cache;

        static bool KnownPoint(XElement node)
        {
            if (node.Name == ChartXml + "ptCount")
                return !node.Nodes().Any() && node.Attributes().All(attribute => attribute.Name == "val");
            return node.Name == ChartXml + "pt" && node.Attributes().All(attribute => attribute.Name == "idx") &&
                node.Elements().Take(2).ToArray() is [var value] && value.Name == ChartXml + "v" && !value.HasAttributes &&
                value.Nodes().All(item => item is XText) && node.Nodes().All(item => item == value || item is XText text && string.IsNullOrWhiteSpace(text.Value));
        }
    }

    private static void PatchOfficeChart(PackageReader package, OfficeChartPackageEdit edit,
        Dictionary<string, XElement> parts, Dictionary<string, byte[]> binaries)
    {
        var root = PackageXml(package, parts, edit.Source.Part);
        if (edit.Source.Embedded is not { } embedded)
        {
            PatchLinkedChartCache(root, edit.Chart);
            return;
        }
        if (RelationshipId(root.Element(ChartXml + "externalData")) != embedded.Relationship ||
            !string.Equals(package.Related(edit.Source.Part, "package", embedded.Relationship), embedded.Part, StringComparison.OrdinalIgnoreCase) ||
            !package.IsExclusivelyRelated(embedded.Part))
            throw new InvalidDataException("图表内嵌工作簿的关系与保存预检不一致。");
        if (embedded.Rebuildable)
        {
            parts[edit.Source.Part] = WriteOfficeChartPart(edit.ChartId, edit.Chart, embedded.Relationship);
            binaries.Add(embedded.Part, Write(BuildChartWorkbook(edit.ChartId, edit.Chart), DocumentFormat.Xlsx, package.Cancellation));
            return;
        }
        var current = OfficeChartSeries(root);
        var updated = OfficeChartSeries(WriteOfficeChartPart(edit.ChartId, edit.Chart, embedded.Relationship));
        if (current.Length != embedded.Series.Length || current.Length != updated.Length)
            throw new InvalidDataException("图表系列与保存预检不一致。");
        for (int index = 0; index < current.Length; index++)
        {
            var binding = embedded.Series[index];
            ReplaceCache(index, "tx", "str", binding.Name);
            if (!binding.Categories.Numeric)
                ReplaceCache(index, "cat", "str", binding.Categories);
            ReplaceCache(index, "val", "num", binding.Values);
        }
        if (!edit.Cells.IsEmpty)
            binaries.Add(embedded.Part, PatchEmbeddedChartWorkbook(package, embedded.Part, edit.Cells));

        void ReplaceCache(int index, string field, string type, OfficeChartCellRange binding)
        {
            var cache = OfficeChartDataCache(current[index], field, type, binding.Formula);
            var fresh = updated[index].Element(ChartXml + field)?.Element(ChartXml + (type + "Ref"))?.Element(ChartXml + (type + "Cache"));
            if (cache is null || fresh is null) throw new InvalidDataException("图表数据缓存与保存预检不一致。");
            cache.Elements().Where(IsPoint).Remove();
            cache.Add(fresh.Elements().Where(IsPoint).Select(element => new XElement(element)));

            static bool IsPoint(XElement node) => node.Name == ChartXml + "ptCount" || node.Name == ChartXml + "pt";
        }
    }

    private static byte[] PatchEmbeddedChartWorkbook(PackageReader owner, string part, ImmutableDictionary<OfficeChartCell, FormulaValue> changes)
    {
        byte[] bytes = owner.ReadEmbeddedPart(part, MaximumEmbeddedChartBytes);
        using var package = new PackageReader(bytes, owner.Cancellation);
        string workbookPart = package.Related("", "officeDocument") ?? throw new InvalidDataException("图表数据工作簿缺少主部件。");
        var root = package.Xml(workbookPart, mainDocument: true);
        var inspector = new WorkbookPackageInspector(package, workbookPart, root);
        var original = ReadWorkbook(package, workbookPart, root, ImmutableArray.CreateBuilder<CompatibilityNotice>(), inspector: inspector);
        var layout = inspector.Layout();
        var bySheet = changes.ToLookup(pair => pair.Key.SheetId);
        var updated = original with { Sheets = [.. original.Sheets.Select(sheet =>
        {
            var edits = bySheet[sheet.Id];
            if (!edits.Any()) return sheet;
            var cells = sheet.Cells.ToBuilder();
            foreach (var (key, value) in edits)
            {
                owner.CheckCancellation();
                var style = cells.GetValueOrDefault(key.Address)?.Style;
                if (value.Kind == FormulaValueKind.Blank && style is null)
                    cells.Remove(key.Address);
                else cells[key.Address] = value.Kind switch
                {
                    FormulaValueKind.Number => new(value.Number.ToString("R", CultureInfo.InvariantCulture), CellValueKind.Number, style),
                    FormulaValueKind.Text => new(value.Text!, CellValueKind.Text, style),
                    _ => new("", CellValueKind.Auto, style)
                };
            }
            return sheet with { Cells = cells.ToImmutable() };
        })] };
        if (package.HasPackageSignatures || bySheet.Any(group => updated.Sheets.All(sheet => sheet.Id != group.Key)) ||
            WorkbookPackageEdit.ForChanges(original, updated, layout, out _, keepEmpty: true) is not { } edit ||
            edit.Notices.Any(notice => notice.Impact == CompatibilityImpact.PotentialLoss))
            throw new InvalidDataException("原内嵌工作簿中的数据区域无法按预检结果保存。");
        return PatchWorkbook(bytes, updated, original, false, new(edit, null, null), null, null, null, layout, owner.Cancellation).Bytes;
    }
}
