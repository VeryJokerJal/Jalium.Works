using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static WorkbookProtection? ReadWorkbookProtection(XElement? element, string location,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (element is null) return null;
        if (!HasOnlyAttributes(element, "workbookPassword", "workbookAlgorithmName", "workbookHashValue",
            "workbookSaltValue", "workbookSpinCount", "lockStructure", "lockWindows") || element.HasElements)
            notices.Add(Loss("XLS-PROTECTION", location, "部分工作簿保护选项仅随原文件保留。"));
        return new(ReadProtectionKey(element, workbook: true), Flag(element, "lockStructure"), Flag(element, "lockWindows"));
    }

    private static WorksheetProtection? ReadWorksheetProtection(XElement? element, string location,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (element is null) return null;
        var supported = WorksheetProtectionPolicy.AdditionalAttributes.Concat(
            ["sheet", "password", "algorithmName", "hashValue", "saltValue", "spinCount", "formatCells", "sort", "autoFilter"]).ToArray();
        if (!HasOnlyAttributes(element, supported) || element.HasElements || !Flag(element, "sheet"))
        {
            notices.Add(Loss("XLS-PROTECTION", location, "部分工作表保护选项仅随原文件保留。"));
            if (!Flag(element, "sheet")) return null;
        }
        var other = WorksheetProtectionPolicy.AdditionalAttributes.Where(name => Attr(element, name) is not null)
            .ToImmutableDictionary(name => name, name => Flag(element, name));
        return new WorksheetProtection(ReadProtectionKey(element), Released(element, "formatCells"), Released(element, "sort"),
            Released(element, "autoFilter")) { OtherRestrictions = other };
    }

    private static ImmutableArray<WorksheetEditableRange> ReadEditableRanges(XElement? element, string location,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (element is null) return [];
        var ranges = ImmutableArray.CreateBuilder<WorksheetEditableRange>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool omitted = false;
        foreach (var item in element.Elements())
        {
            if (ranges.Count == 256) { omitted = true; break; }
            if (item.Name != element.Name.Namespace + "protectedRange" || item.HasElements ||
                !HasOnlyAttributes(item, "name", "sqref", "password", "securityDescriptor") ||
                Attr(item, "name") is not { Length: > 0 and <= 255 } name || name.Any(char.IsControl) ||
                Attr(item, "securityDescriptor") is { Length: > 16_384 })
            {
                omitted = true;
                continue;
            }
            var refs = (Attr(item, "sqref") ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var areas = ImmutableArray.CreateBuilder<CellRange>();
            foreach (string reference in refs)
                if (ParseCellRange(reference, out var range)) areas.Add(range);
            if (refs.Length is 0 or > 64 || areas.Count != refs.Length || !names.Add(name))
            {
                omitted = true;
                continue;
            }
            ranges.Add(new(name, areas.ToImmutable(), ReadProtectionKey(item), Attr(item, "securityDescriptor")));
        }
        if (omitted)
            notices.Add(Loss("XLS-PROTECTION-RANGES", location, "部分受保护区域规则需要在原文件中保留。"));
        return ranges.ToImmutable();
    }

    private static SpreadsheetProtectionKey? ReadProtectionKey(XElement element, bool workbook = false)
    {
        string? legacy = Attr(element, workbook ? "workbookPassword" : "password");
        string? algorithm = Attr(element, workbook ? "workbookAlgorithmName" : "algorithmName");
        string? hash = Attr(element, workbook ? "workbookHashValue" : "hashValue");
        string? salt = Attr(element, workbook ? "workbookSaltValue" : "saltValue");
        string? iterations = Attr(element, workbook ? "workbookSpinCount" : "spinCount");
        if (legacy is null && algorithm is null && hash is null && salt is null && iterations is null) return null;
        uint spinCount = 0;
        if (iterations is not null && !uint.TryParse(iterations, NumberStyles.None, CultureInfo.InvariantCulture, out spinCount))
            throw new InvalidDataException("电子表格保护迭代次数无效。");
        var key = new SpreadsheetProtectionKey(legacy, algorithm, hash, salt, spinCount);
        WorksheetProtectionPolicy.Validate(key);
        return key;
    }

    private static XElement? WriteWorkbookProtection(WorkbookProtection? protection) => protection is null ? null :
        new XElement(S + "workbookProtection", WriteProtectionKey(protection.Key, workbook: true),
            protection.LockStructure ? new XAttribute("lockStructure", 1) : null,
            protection.LockWindows ? new XAttribute("lockWindows", 1) : null);

    private static XElement? WriteWorksheetProtection(WorksheetProtection? protection) => protection is null ? null :
        new XElement(S + "sheetProtection", new XAttribute("sheet", 1), WriteProtectionKey(protection.Key),
            protection.AllowFormatting ? new XAttribute("formatCells", 0) : null,
            protection.AllowSort ? new XAttribute("sort", 0) : null,
            protection.AllowFilter ? new XAttribute("autoFilter", 0) : null,
            protection.OtherRestrictions.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new XAttribute(pair.Key, pair.Value ? 1 : 0)));

    private static XElement? WriteEditableRanges(ImmutableArray<WorksheetEditableRange> ranges) => ranges.IsEmpty ? null :
        new XElement(S + "protectedRanges", ranges.Select(range => new XElement(S + "protectedRange",
            new XAttribute("name", range.Name), new XAttribute("sqref", string.Join(' ', range.Areas)),
            WriteProtectionKey(range.Key),
            range.SecurityDescriptor is { } descriptor ? new XAttribute("securityDescriptor", descriptor) : null)));

    private static IEnumerable<XAttribute> WriteProtectionKey(SpreadsheetProtectionKey? key, bool workbook = false)
    {
        if (key is null) yield break;
        if (key.LegacyHash is { } legacy) yield return new XAttribute(workbook ? "workbookPassword" : "password", legacy);
        if (key.Algorithm is not { } algorithm) yield break;
        yield return new XAttribute(workbook ? "workbookAlgorithmName" : "algorithmName", algorithm);
        yield return new XAttribute(workbook ? "workbookHashValue" : "hashValue", key.Hash!);
        yield return new XAttribute(workbook ? "workbookSaltValue" : "saltValue", key.Salt!);
        yield return new XAttribute(workbook ? "workbookSpinCount" : "spinCount", key.SpinCount);
    }

    private static (bool? Locked, bool Hidden) ReadCellProtection(XElement style, XElement[] bases)
    {
        int index = Integer(Attr(style, "xfId"), -1);
        var source = Child(style, "protection");
        var inherited = index >= 0 && index < bases.Length ? Child(bases[index], "protection") : null;
        var resolved = Attr(style, "applyProtection") is ("0" or "false") ? inherited : source ?? inherited;
        return (Attr(resolved, "locked") switch { "1" or "true" => true, "0" or "false" => false, _ => null },
            resolved is not null && Flag(resolved, "hidden"));
    }

    private static XElement? WriteCellProtection(CellStyle style) => !style.Locked.HasValue && !style.HiddenFormula ? null :
        new(S + "protection", style.Locked is { } locked ? new XAttribute("locked", locked ? 1 : 0) : null,
            style.HiddenFormula ? new XAttribute("hidden", 1) : null);

    private static bool Released(XElement element, string attribute) => Attr(element, attribute) is "0" or "false";
}
