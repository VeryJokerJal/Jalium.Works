using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string ExternalObservationExtension = "{19CD5087-C90C-4720-AB9A-A2C39C722002}";
    private static readonly XNamespace ExternalObservation = "urn:jalium:works:spreadsheet:external-link:1";

    private static ImmutableArray<WorkbookExternalLink> ReadExternalWorkbookLinks(PackageReader package, string part,
        XElement main, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var links = ImmutableArray.CreateBuilder<WorkbookExternalLink>();
        int cells = 0;
        long text = 0;
        foreach (var reference in Items(Child(main, "externalReferences"), "externalReference"))
        {
            package.CheckCancellation();
            if (links.Count >= WorkbookExternalLinks.MaximumLinks)
                throw new InvalidDataException("外部工作簿链接数量超出读取预算。");
            Guid id = package.Identity($"externalLink:{links.Count}");
            string? relationship = RelationshipId(reference);
            string? linkPart = relationship is null ? null : package.Related(part, "externalLink", relationship);
            var root = linkPart is null ? null : package.TryXml(linkPart);
            var book = Child(root, "externalBook");
            string? sourceId = book is null ? null : RelationshipId(book);
            string? target = sourceId is null ? null : package.ExternalRelationship(linkPart!, sourceId, "externalLinkPath");
            if (sourceId is null || !WorkbookExternalLinks.ValidTarget(target))
            {
                links.Add(new(id, null, []) { State = WorkbookExternalLinkState.Unsupported });
                notices.Add(Loss("XLS-EXTERNAL-LINK-TYPE", linkPart ?? part, "未建模的外部链接类型或无效来源随原文件保留，并禁止重写链接索引。"));
                continue;
            }
            package.PreserveExternal(linkPart!, sourceId);

            var observation = Items(Child(root, "extLst"), "ext")
                .FirstOrDefault(item => Attr(item, "uri") == ExternalObservationExtension)?.Element(ExternalObservation + "observation");
            string? version = Attr(observation, "version"), cachedFrom = Attr(observation, "cachedFrom"), alias = Attr(observation, "alias");
            DateTimeOffset? observed = DateTimeOffset.TryParseExact(Attr(observation, "observedAt"), "O",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;
            bool validObservation = (version is null || WorkbookExternalLinks.ValidText(version, 256)) &&
                (cachedFrom is null || WorkbookExternalLinks.ValidTarget(cachedFrom)) &&
                (alias is null || WorkbookExternalLinks.ValidText(alias, 4096));
            var state = validObservation && Enum.TryParse(Attr(observation, "state"), out WorkbookExternalLinkState imported) &&
                imported is WorkbookExternalLinkState.Verified or WorkbookExternalLinkState.Stale or WorkbookExternalLinkState.Unavailable &&
                (imported != WorkbookExternalLinkState.Verified || !string.IsNullOrWhiteSpace(version) && observed is not null && target == cachedFrom)
                ? imported : WorkbookExternalLinkState.Imported;

            var names = Items(Child(book, "sheetNames"), "sheetName").Select(item => Attr(item, "val") ?? "").ToArray();
            if (names.Length > WorkbookExternalLinks.MaximumSheetsPerLink ||
                names.Any(name => string.IsNullOrWhiteSpace(name) || !WorkbookExternalLinks.ValidText(name, 255)) ||
                names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)
            {
                links.Add(new(id, null, []) { State = WorkbookExternalLinkState.Unsupported });
                notices.Add(Loss("XLS-EXTERNAL-SHEETS", linkPart!, "外部缓存的工作表索引无效或超出预算。"));
                continue;
            }

            var cache = names.Select(_ => ImmutableDictionary.CreateBuilder<CellAddress, FormulaValue>()).ToArray();
            var errors = new HashSet<int>();
            bool omitted = false;
            foreach (var rowSet in Items(Child(book, "sheetDataSet"), "sheetData"))
            {
                int index = Integer(Attr(rowSet, "sheetId"), -1);
                if (index < 0 || index >= names.Length) { omitted = true; continue; }
                if (Attr(rowSet, "refreshError") is "1" or "true") errors.Add(index);
                foreach (var row in Items(rowSet, "row"))
                {
                    package.CheckCancellation();
                    foreach (var item in Items(row, "cell"))
                    {
                        if (++cells > WorkbookExternalLinks.MaximumCells)
                            throw new InvalidDataException("外部工作簿缓存单元格超出读取预算。");
                        if (!CellAddress.TryParse(Attr(item, "r") ?? "", out var address) ||
                            !TryReadExternalCell(item, out var value) || !cache[index].TryAdd(address, value))
                        {
                            omitted = true;
                            continue;
                        }
                        if ((text += value.Text?.Length ?? 0) > WorkbookExternalLinks.MaximumText)
                            throw new InvalidDataException("外部工作簿缓存文本超出读取预算。");
                    }
                }
            }
            if (omitted) notices.Add(Loss("XLS-EXTERNAL-CACHE", linkPart!, "无法解码的外部单元格在离线计算中标为不可用。"));
            if (Child(book, "definedNames") is not null)
                notices.Add(Loss("XLS-EXTERNAL-NAMES", linkPart!, "外部工作簿名称定义随原文件保留。"));
            if (errors.Count > 0) state = WorkbookExternalLinkState.Unavailable;
            var complete = validObservation && !omitted
                ? observation?.Elements(ExternalObservation + "complete")
                    .Select(item => Integer(Attr(item, "sheet"), -1)).ToHashSet()
                : null;
            links.Add(new(id, target, names.Select((name, index) => new WorkbookExternalSheetCache(name,
                cache[index].ToImmutable(), complete?.Contains(index) == true)).ToImmutableArray())
            {
                State = state, SourceVersion = validObservation ? version : null, CachedFrom = validObservation ? cachedFrom ?? target : target,
                OriginalAlias = validObservation ? alias : null, ObservedAt = validObservation ? observed : null
            });
        }
        return links.ToImmutable();
    }

    private static bool TryReadExternalCell(XElement cell, out FormulaValue value)
    {
        value = FormulaValue.Blank;
        string? input = Child(cell, "v")?.Value, type = Attr(cell, "t");
        if (input is null) return true;
        if (type is null or "n" && double.TryParse(input, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number))
            value = FormulaValue.Numeric(number);
        else if (type == "b" && input is "0" or "1") value = FormulaValue.Boolean(input == "1");
        else if (type == "str" && WorkbookExternalLinks.ValidText(input, 32_767)) value = FormulaValue.String(input);
        else if (type == "e" && WorkbookExternalLinks.ValidText(input, 32_767)) value = FormulaValue.Error(input);
        else return false;
        return true;
    }

    private static XElement? WriteExternalWorkbookLinks(PackageWriter package, WorkbookDocument document,
        List<(string Id, string Type, string Target)> relationships)
    {
        if (document.ExternalLinks.IsEmpty) return null;
        var references = new XElement(S + "externalReferences");
        for (int index = 0; index < document.ExternalLinks.Length; index++)
        {
            var link = document.ExternalLinks[index];
            if (link.State == WorkbookExternalLinkState.Unsupported || link.Target is null)
                throw new InvalidDataException("无法重写含有未建模类型的外部工作簿链接。请保留源 XLSX 文件。");
            string name = $"externalLink{index + 1}";
            string id = "rId" + name;
            string part = $"xl/externalLinks/{name}.xml";
            references.Add(new XElement(S + "externalReference", new XAttribute(R + "id", id)));
            relationships.Add((id, "externalLink", $"externalLinks/{name}.xml"));
            package.Identity($"externalLink:{index}", link.Id);
            var observation = new XElement(ExternalObservation + "observation", new XAttribute("state", link.State),
                link.SourceVersion is null ? null : new XAttribute("version", link.SourceVersion),
                link.CachedFrom is null ? null : new XAttribute("cachedFrom", link.CachedFrom),
                link.OriginalAlias is null ? null : new XAttribute("alias", link.OriginalAlias),
                link.ObservedAt is { } time ? new XAttribute("observedAt", time.ToString("O", CultureInfo.InvariantCulture)) : null,
                link.Sheets.Select((sheet, sheetId) => sheet.Complete
                    ? new XElement(ExternalObservation + "complete", new XAttribute("sheet", sheetId)) : null));
            package.Add(part, new XElement(S + "externalLink",
                new XElement(S + "externalBook", new XAttribute(R + "id", "rIdSource"),
                    new XElement(S + "sheetNames", link.Sheets.Select(sheet =>
                        new XElement(S + "sheetName", new XAttribute("val", sheet.Name)))),
                    new XElement(S + "sheetDataSet", link.Sheets.Select((sheet, sheetId) =>
                        new XElement(S + "sheetData", new XAttribute("sheetId", sheetId),
                            link.State == WorkbookExternalLinkState.Unavailable ? new XAttribute("refreshError", 1) : null,
                            sheet.Cells.OrderBy(pair => pair.Key).GroupBy(pair => pair.Key.Row).Select(row =>
                                new XElement(S + "row", new XAttribute("r", row.Key + 1), row.Select(pair =>
                                    new XElement(S + "cell", new XAttribute("r", pair.Key.ToString()), pair.Value.Kind switch
                                    {
                                        FormulaValueKind.Text => new XAttribute("t", "str"),
                                        FormulaValueKind.Boolean => new XAttribute("t", "b"),
                                        FormulaValueKind.Error => new XAttribute("t", "e"),
                                        _ => null
                                    }, pair.Value.Kind == FormulaValueKind.Blank ? null : new XElement(S + "v", SpreadsheetValue(pair.Value)))))))))),
                new XElement(S + "extLst", new XElement(S + "ext", new XAttribute("uri", ExternalObservationExtension), observation))),
                SheetMime + "externalLink+xml");
            package.Relationships(part, [], [("rIdSource", "externalLinkPath", link.Target)]);
        }
        return references;
    }
}
