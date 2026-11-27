using System.Collections.Immutable;
using System.Globalization;
using System.Xml;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum WorkbookExternalLinkState { Imported, Verified, Stale, Unavailable, Unsupported }

/// <summary>A value-only snapshot. In a partial cache, an omitted address is unavailable.</summary>
public sealed record WorkbookExternalSheetCache(string Name, ImmutableDictionary<CellAddress, FormulaValue> Cells, bool Complete = false);

/// <summary>A trusted host's observation of a source revision. The library consumes values without opening the source.</summary>
public sealed record WorkbookExternalLinkSnapshot(string SourceVersion, DateTimeOffset ObservedAt,
    ImmutableArray<WorkbookExternalSheetCache> Sheets);

/// <summary>The position in the workbook's link list gives the one-based XLSX reference index.</summary>
public sealed record WorkbookExternalLink(Guid Id, string? Target, ImmutableArray<WorkbookExternalSheetCache> Sheets)
{
    public WorkbookExternalLinkState State { get; init; }
    public string? SourceVersion { get; init; }
    public string? CachedFrom { get; init; }
    public string? OriginalAlias { get; init; }
    public DateTimeOffset? ObservedAt { get; init; }
    [JsonIgnore]
    public bool MayBeStale => State != WorkbookExternalLinkState.Verified;
}

public sealed record WorkbookExternalLinkEvidence(Guid Id, string? Target, WorkbookExternalLinkState State,
    string? SourceVersion, string? CachedFrom, DateTimeOffset? ObservedAt);

public sealed record WorkbookExternalDependency(Guid LinkId, Guid? WorksheetId, CellAddress? FormulaCell,
    Guid? DefinedNameId, string SourceSheet, CellRange Range);

public sealed record WorkbookExternalLinkReport(ImmutableArray<WorkbookExternalLink> Links,
    ImmutableArray<WorkbookExternalDependency> Dependencies, bool DependencySearchLimited);

public sealed record ChangeWorkbookExternalLinkTarget(Guid LinkId, string Target) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [LinkId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var (book, link, index) = WorkbookExternalLinks.Get(document, LinkId);
        if (!WorkbookExternalLinks.ValidTarget(Target)) throw new InvalidDataException("外部工作簿路径无效。");
        if (string.Equals(Target, link.Target, StringComparison.Ordinal)) return book;
        return book with
        {
            ExternalLinks = book.ExternalLinks.SetItem(index, link with
            {
                Target = Target, CachedFrom = link.CachedFrom ?? link.Target, State = WorkbookExternalLinkState.Stale,
                OriginalAlias = link.OriginalAlias ?? WorkbookExternalLinks.Filename(link.Target)
            })
        };
    }
}

/// <summary>Commits the result of an explicit host read, or marks the source unavailable while retaining prior values.</summary>
public sealed record RefreshWorkbookExternalLink(Guid LinkId, WorkbookExternalLinkSnapshot? Snapshot) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [LinkId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var (book, link, index) = WorkbookExternalLinks.Get(document, LinkId);
        var updated = Snapshot is null ? link with { State = WorkbookExternalLinkState.Unavailable } :
            link with
            {
                State = WorkbookExternalLinkState.Verified, SourceVersion = Snapshot.SourceVersion,
                ObservedAt = Snapshot.ObservedAt, CachedFrom = link.Target, Sheets = Snapshot.Sheets
            };
        if (updated == link) return book;
        var next = book.ExternalLinks.SetItem(index, updated);
        WorkbookExternalLinks.Validate(next);
        return book with { ExternalLinks = next };
    }
}

/// <summary>Freezes formulas directly using the link, then removes the modeled link in one undoable edit.</summary>
public sealed record BreakWorkbookExternalLink(Guid LinkId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [LinkId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var (book, _, index) = WorkbookExternalLinks.Get(document, LinkId);
        return WorkbookCalculation.BreakExternalLink(book, index);
    }
}

internal static class WorkbookExternalLinks
{
    internal const int MaximumLinks = 32;
    internal const int MaximumSheetsPerLink = 256;
    internal const int MaximumCells = 100_000;
    internal const long MaximumText = 8L * 1024 * 1024;

    internal static (WorkbookDocument Workbook, WorkbookExternalLink Link, int Index) Get(OfficeDocument document, Guid linkId)
    {
        var workbook = document as WorkbookDocument ?? throw new InvalidOperationException("当前文档不是工作簿。");
        if (workbook.Protection is { LockStructure: true })
            throw new SpreadsheetProtectionException("工作簿结构受保护，无法修改外部链接。");
        int index = DocumentValidation.IndexOf(workbook.ExternalLinks, link => link.Id == linkId);
        var link = workbook.ExternalLinks[index];
        if (link.State == WorkbookExternalLinkState.Unsupported || link.Target is null)
            throw new InvalidOperationException("此链接类型由源文件保留，不能作为工作簿数据源刷新。");
        return (workbook, link, index);
    }

    internal static void Validate(ImmutableArray<WorkbookExternalLink> links)
    {
        if (links.IsDefault || links.Length > MaximumLinks) throw new InvalidDataException("外部工作簿链接数量超出预算。");
        var ids = new HashSet<Guid>();
        int cells = 0;
        long text = 0;
        foreach (var link in links)
        {
            if (link is null || link.Id == Guid.Empty || !ids.Add(link.Id) || !Enum.IsDefined(link.State) ||
                (link.State == WorkbookExternalLinkState.Unsupported
                    ? link.Target is not null || !link.Sheets.IsEmpty
                    : !ValidTarget(link.Target)) ||
                link.CachedFrom is not null && !ValidTarget(link.CachedFrom) ||
                link.OriginalAlias is not null && !ValidText(link.OriginalAlias, 4096) ||
                link.SourceVersion is not null && !ValidText(link.SourceVersion, 256) ||
                link.State == WorkbookExternalLinkState.Verified &&
                    (string.IsNullOrWhiteSpace(link.SourceVersion) || link.ObservedAt is null || link.CachedFrom != link.Target) ||
                link.Sheets.IsDefault || link.Sheets.Length > MaximumSheetsPerLink)
                throw new InvalidDataException("外部工作簿链接状态或来源版本无效。");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var sheet in link.Sheets)
            {
                if (sheet is null || !ValidText(sheet.Name, 255) || string.IsNullOrWhiteSpace(sheet.Name) ||
                    !names.Add(sheet.Name) || sheet.Cells is null || (cells += sheet.Cells.Count) > MaximumCells)
                    throw new InvalidDataException("外部链接缓存工作表无效或超出预算。");
                foreach (var (address, value) in sheet.Cells)
                {
                    if (!address.IsValid || !Enum.IsDefined(value.Kind) || value.Kind == FormulaValueKind.Number && !double.IsFinite(value.Number) ||
                        value.Kind == FormulaValueKind.Boolean && value.Number is not (0 or 1) ||
                        value.Kind is FormulaValueKind.Text or FormulaValueKind.Error && !ValidText(value.Text, 32_767) ||
                        (text += value.Text?.Length ?? 0) > MaximumText)
                        throw new InvalidDataException("外部链接缓存单元格无效或超出预算。");
                }
            }
        }
    }

    internal static bool ValidTarget(string? value) =>
        ValidText(value, 4096) && !string.IsNullOrWhiteSpace(value) &&
        value!.IndexOfAny(['\r', '\n', '\t']) < 0;

    internal static bool ValidText(string? value, int limit)
    {
        if (value is null || value.Length > limit) return false;
        try { XmlConvert.VerifyXmlChars(value); return true; }
        catch (XmlException) { return false; }
    }

    internal static bool TryQualifier(string? qualifier, out string key, out string sheet)
    {
        key = sheet = "";
        if (qualifier is null) return false;
        int open = qualifier.LastIndexOf('[');
        int close = open >= 0 ? qualifier.IndexOf(']', open + 1) : -1;
        if (close <= open + 1 || close >= qualifier.Length - 1) return false;
        key = qualifier[(open + 1)..close];
        sheet = qualifier[(close + 1)..];
        return true;
    }

    internal static int LinkIndex(ImmutableArray<WorkbookExternalLink> links, string key)
    {
        if (int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out int ordinal))
            return ordinal > 0 && ordinal <= links.Length ? ordinal - 1 : -1;
        int match = -1;
        for (int i = 0; i < links.Length; i++)
        {
            var link = links[i];
            if (!string.Equals(key, Filename(link.Target), StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(key, Filename(link.CachedFrom), StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(key, link.OriginalAlias, StringComparison.OrdinalIgnoreCase)) continue;
            if (match >= 0) return -1;
            match = i;
        }
        return match;
    }

    internal static string? Filename(string? path)
    {
        if (path is null) return null;
        string decoded = Uri.UnescapeDataString(path);
        int slash = Math.Max(decoded.LastIndexOf('/'), decoded.LastIndexOf('\\'));
        return decoded[(slash + 1)..];
    }
}
