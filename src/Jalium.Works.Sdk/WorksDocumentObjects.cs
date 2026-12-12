using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

public enum WorksObjectKind
{
    Paragraph = 1, Table, TableParagraph, Worksheet, Cell, Slide, SlideNotes, SlideElement, SlideTableCell
}

[Flags]
public enum WorksObjectPermissions
{
    None = 0, Read = 1, ReadFormulas = 2, WriteText = 4, WriteValues = 8, WriteFormulas = 16,
    RenameSheets = 32, WriteSlides = 64, IncludeHidden = 128,
    All = Read | ReadFormulas | WriteText | WriteValues | WriteFormulas | RenameSheets | WriteSlides | IncludeHidden
}

/// <summary>Cells are identified by their containing sheet or table and their zero-based address.</summary>
public readonly record struct WorksObjectKey(WorksObjectKind Kind, Guid Id, CellAddress? Address = null);

/// <summary>A read-only projection. Only objects issued by the same snapshot can be used together.</summary>
public sealed class WorksDocumentObject
{
    internal WorksDocumentObject(object stamp, WorksObjectKey key, Guid containerId, string label, string text, string role,
        bool hidden = false, bool restricted = false, bool formula = false)
    {
        Stamp = stamp;
        Key = key;
        ContainerId = containerId;
        Label = label;
        Text = text;
        Role = role;
        IsHidden = hidden;
        IsRestricted = restricted;
        IsFormula = formula;
    }

    internal object Stamp { get; }
    public WorksObjectKey Key { get; }
    public WorksObjectKind Kind => Key.Kind;
    public Guid ContainerId { get; }
    public string Label { get; }
    public string Text { get; }
    public string Role { get; }
    public bool IsHidden { get; }
    public bool IsRestricted { get; }
    public bool IsFormula { get; }
}

public sealed record WorksObjectPage(long Revision, ImmutableArray<WorksDocumentObject> Items, int? NextOffset);

/// <summary>A revision-scoped semantic view. Cells return their stored inputs. Active filters are evaluated
/// for visibility without refreshing external links or committing calculation results.</summary>
public sealed class WorksObjectSnapshot
{
    public const int ApiVersion = 1;
    public const int PageLimit = 256;
    public const int RangeLimit = 4096;
    private readonly object _stamp = new();
    private readonly ImmutableHashSet<WorksObjectKind>? _kinds;
    private readonly WorksObjectPermissions _permissions;
    private readonly CancellationToken _lifetime;
    private WorkbookCalculation? _visibility;
    private int _expired;

    internal WorksObjectSnapshot(object owner, DocumentSnapshot snapshot, WorksObjectPermissions permissions,
        ImmutableHashSet<WorksObjectKind>? kinds = null, CancellationToken lifetime = default)
    {
        Owner = owner;
        Source = snapshot;
        _permissions = permissions;
        _kinds = kinds;
        _lifetime = lifetime;
    }

    internal object Owner { get; }
    internal DocumentSnapshot Source { get; }
    internal bool Issued(WorksDocumentObject item) => ReferenceEquals(_stamp, item.Stamp);
    internal bool IsExtensionView => _kinds is not null;
    internal void Expire() => Volatile.Write(ref _expired, 1);
    internal bool Allows(WorksObjectPermissions permission) => (_permissions & permission) == permission;
    private bool Includes(WorksObjectKind kind) => _kinds is null || _kinds.Contains(kind);
    private bool IncludeHidden => Allows(WorksObjectPermissions.IncludeHidden);
    public Guid DocumentId => Source.Document.Id;
    public long Revision => Source.Revision;
    public DocumentKind DocumentKind => Source.Document.Kind;

    /// <summary>Streams matching objects from the same revision without restarting the scan for every page.</summary>
    public IEnumerable<WorksDocumentObject> EnumerateObjects(WorksObjectKind? kind = null, Guid? containerId = null,
        CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        if (kind is { } requested && (!Enum.IsDefined(requested) || !Includes(requested)))
            throw Denied("此扩展未获准读取指定对象类型。");
        foreach (var item in Enumerate(kind, containerId, cancellationToken))
        {
            Check(cancellationToken);
            yield return item;
        }
    }

    /// <summary>Pages over body paragraphs, table paragraphs, populated cells, slides, notes and nested artwork.
    /// ContainerId is the table, worksheet or slide ID for a nested item, otherwise the document ID.</summary>
    public WorksObjectPage Read(WorksObjectKind? kind = null, Guid? containerId = null, string? search = null,
        int offset = 0, int limit = 100, CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        if (limit is < 1 or > PageLimit || offset < 0 || search?.Length > 512)
            throw Invalid("查询范围无效。每页最多 256 项，搜索文字最多 512 个字符。");
        var found = ImmutableArray.CreateBuilder<WorksDocumentObject>();
        int skipped = 0;
        foreach (var item in EnumerateObjects(kind, containerId, cancellationToken))
        {
            if (!string.IsNullOrEmpty(search) && !item.Text.Contains(search, StringComparison.OrdinalIgnoreCase) &&
                !item.Label.Contains(search, StringComparison.OrdinalIgnoreCase)) continue;
            if (skipped < offset) { skipped++; continue; }
            if (found.Count == limit) return new(Revision, found.ToImmutable(), checked(offset + limit));
            found.Add(item);
        }
        return new(Revision, found.ToImmutable(), null);
    }

    /// <summary>Returns a rectangular worksheet range, including blank cells, in row-major order.</summary>
    public ImmutableArray<WorksDocumentObject> ReadCells(Guid worksheetId, CellRange range, CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        if (!Includes(WorksObjectKind.Cell)) throw Denied("此扩展未获准读取单元格。");
        if (!range.Start.IsValid || !range.End.IsValid || range.Count > RangeLimit)
            throw Invalid("单次读取区域最多包含 4,096 个单元格。");
        if (Source.Document is not WorkbookDocument book ||
            book.Sheets.FirstOrDefault(s => s.Id == worksheetId) is not { IsChartSheet: false } sheet || !sheet.IsVisible && !IncludeHidden)
            throw Invalid("找不到可用的工作表。");
        var (rows, columns) = Visibility(book, sheet, cancellationToken);
        var result = ImmutableArray.CreateBuilder<WorksDocumentObject>((int)range.Count);
        for (int row = range.Top; row <= range.Bottom; row++)
        for (int column = range.Left; column <= range.Right; column++)
        {
            Check(cancellationToken);
            bool hidden = !sheet.IsVisible || !rows.IsVisible(row) || !columns.IsVisible(column);
            if (hidden && !IncludeHidden) throw Denied("读取范围包含隐藏的行或列。");
            result.Add(CellObject(sheet, new(row, column), hidden));
        }
        return result.MoveToImmutable();
    }

    private IEnumerable<WorksDocumentObject> Enumerate(WorksObjectKind? kind, Guid? parent, CancellationToken token)
    {
        bool Want(WorksObjectKind type) => (kind is null || type == kind) && Includes(type);
        bool In(Guid id) => !parent.HasValue || parent.Value == id;
        if (Source.Document is TextDocument text)
        {
            var styles = new TextStyleResolver(text.Styles);
            // A partially masked paragraph would have misleading offsets for ReplaceRange.
            // Keep mixed paragraphs out of an unprivileged view altogether.
            bool Hidden(TextParagraph paragraph)
            {
                var inherited = styles.ForParagraph(paragraph);
                return TextNavigation.Segments(paragraph).Any(segment =>
                    styles.EffectiveRun(segment.Run.Format, inherited, segment.Link is not null).Hidden == true);
            }
            if (Want(WorksObjectKind.Paragraph) && In(DocumentId))
            {
                int index = 0;
                foreach (var p in text.Paragraphs)
                {
                    Check(token);
                    index++;
                    bool hidden = Hidden(p);
                    if (hidden && !IncludeHidden) continue;
                    yield return new(_stamp, new(WorksObjectKind.Paragraph, p.Id), DocumentId, $"段落 {index}", p.Text, p.Role.ToString(), hidden);
                }
            }
            if (Want(WorksObjectKind.Table) || Want(WorksObjectKind.TableParagraph))
            {
                int index = 0;
                foreach (var table in text.Tables)
                {
                    Check(token);
                    string title = $"表格 {++index}";
                    if (Want(WorksObjectKind.Table) && In(DocumentId))
                        yield return new(_stamp, new(WorksObjectKind.Table, table.Id), DocumentId, title, "", "Table");
                    if (!Want(WorksObjectKind.TableParagraph) || !In(table.Id)) continue;
                    foreach (var slot in new TextTableGrid(table).Owners())
                    {
                        int line = 0;
                        var address = new CellAddress(slot.Row, slot.Range.Left);
                        foreach (var p in slot.Cell.Paragraphs)
                        {
                            Check(token);
                            line++;
                            bool hidden = Hidden(p);
                            if (hidden && !IncludeHidden) continue;
                            yield return new(_stamp, new(WorksObjectKind.TableParagraph, p.Id, address), table.Id,
                                $"{title} · {address} · {line}", p.Text, p.Role.ToString(), hidden);
                        }
                    }
                }
            }
        }
        else if (Source.Document is WorkbookDocument book)
        {
            foreach (var sheet in book.Sheets)
            {
                Check(token);
                if (!sheet.IsVisible && !IncludeHidden) continue;
                if (Want(WorksObjectKind.Worksheet) && In(DocumentId))
                    yield return new(_stamp, new(WorksObjectKind.Worksheet, sheet.Id), DocumentId, sheet.Name, sheet.Name,
                        sheet.Kind.ToString(), !sheet.IsVisible, book.Protection?.LockStructure == true);
                if (sheet.IsChartSheet || !Want(WorksObjectKind.Cell) || !In(sheet.Id)) continue;
                var (rows, columns) = Visibility(book, sheet, token);
                foreach (var address in sheet.Cells.Keys.Order())
                {
                    Check(token);
                    bool hidden = !sheet.IsVisible || !rows.IsVisible(address.Row) || !columns.IsVisible(address.Column);
                    if (!hidden || IncludeHidden) yield return CellObject(sheet, address, hidden);
                }
            }
        }
        else if (Source.Document is PresentationDocument deck)
        {
            int index = 0;
            foreach (var slide in deck.Slides)
            {
                Check(token);
                string title = $"幻灯片 {++index}";
                if (slide.Hidden && !IncludeHidden) continue;
                if (Want(WorksObjectKind.Slide) && In(DocumentId))
                    yield return new(_stamp, new(WorksObjectKind.Slide, slide.Id), DocumentId, title, "", "Slide", slide.Hidden);
                if (!In(slide.Id)) continue;
                if (Want(WorksObjectKind.SlideNotes))
                    yield return new(_stamp, new(WorksObjectKind.SlideNotes, slide.Id), slide.Id, $"{title} · 备注", slide.Notes, "Notes", slide.Hidden);
                if (Want(WorksObjectKind.SlideElement) || Want(WorksObjectKind.SlideTableCell))
                    foreach (var item in Artwork(slide.Objects, slide.Id, title, slide.Hidden)) yield return item;
            }
        }

        IEnumerable<WorksDocumentObject> Artwork(ImmutableArray<SlideObject> objects, Guid slide, string path, bool hidden)
        {
            int index = 0;
            foreach (var item in objects)
            {
                Check(token);
                index++;
                bool invisible = hidden || item.Hidden;
                if (invisible && !IncludeHidden) continue;
                string title = $"{path} · {item.Group?.Name ?? item.Name ?? $"对象 {index}"}";
                if (Want(WorksObjectKind.SlideElement))
                    yield return new(_stamp, new(WorksObjectKind.SlideElement, item.Id), slide, title, item.Text,
                        item.Kind.ToString(), invisible, item.RichText?.EquationCount > 0);
                if (item.Table is { } table && Want(WorksObjectKind.SlideTableCell))
                {
                    for (int r = 0; r < table.Rows.Length; r++)
                    for (int c = 0; c < table.ColumnCount; c++)
                    {
                        var address = new CellAddress(r, c);
                        yield return new(_stamp, new(WorksObjectKind.SlideTableCell, item.Id, address), slide, $"{title} · {address}",
                            table.Rows[r].Cells[c].Text, "TableCell", invisible);
                    }
                }
                if (item.Group is { } group)
                    foreach (var child in Artwork(group.Children, slide, title, invisible)) yield return child;
            }
        }
    }

    private (WorksheetRowVisibility, WorksheetColumnVisibility) Visibility(WorkbookDocument book, Worksheet sheet, CancellationToken token)
    {
        var calculation = LazyInitializer.EnsureInitialized(ref _visibility, () => new WorkbookCalculation(book, _lifetime));
        var rows = calculation.GetRowVisibility(sheet.Id, token.CanBeCanceled ? token : _lifetime);
        if (!rows.IsComplete && !IncludeHidden) throw Denied("无法确定全部筛选结果，已停止读取工作表。");
        return (rows, calculation.GetColumnVisibility(sheet.Id));
    }

    private WorksDocumentObject CellObject(Worksheet sheet, CellAddress address, bool hidden)
    {
        var cell = sheet.Cells.GetValueOrDefault(address);
        bool formula = cell?.IsFormula == true;
        bool masked = formula && (!Allows(WorksObjectPermissions.ReadFormulas) || !WorksheetProtectionPolicy.CanShowFormula(sheet, address));
        return new(_stamp, new(WorksObjectKind.Cell, sheet.Id, address), sheet.Id, $"{sheet.Name}!{address}",
            masked ? "" : cell?.Input ?? "", formula ? "Formula" : cell?.ValueKind.ToString() ?? "Blank", hidden,
            masked || !WorksheetProtectionPolicy.CanWriteCell(sheet, address), formula);
    }

    private void Check(CancellationToken token)
    {
        _lifetime.ThrowIfCancellationRequested();
        token.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _expired) != 0) throw Denied("此扩展调用已结束，请重新请求预览。");
    }

    internal static WorksSdkException Denied(string message) => WorksSdk.Error("PERMISSION_DENIED", "objects", message, "检查对象授权和文档保护设置。");
    internal static WorksSdkException Invalid(string message) => WorksSdk.Error("INVALID_ARGUMENT", "objects", message, "检查对象、参数与操作类型。");
}

public sealed partial class WorksSession
{
    private readonly object _objectOwner = new();

    /// <summary>Captures a stable semantic view at the specified retained revision.</summary>
    public WorksObjectSnapshot GetObjects(long? revision = null, int apiVersion = WorksObjectSnapshot.ApiVersion)
    {
        RequireObjectApi(apiVersion);
        var snapshot = GetSnapshot(revision);
        if (snapshot.Document.Kind == DocumentKind.Pdf)
            throw WorksSdk.Error("UNSUPPORTED_DOCUMENT", "objects", "对象接口支持文字、表格和演示文稿。", "请使用 PDF 阅读接口。");
        return new(_objectOwner, snapshot, WorksObjectPermissions.All);
    }

    internal static void RequireObjectApi(int version)
    {
        if (version != WorksObjectSnapshot.ApiVersion)
            throw WorksSdk.Error("OBJECT_API_VERSION", "objects", $"不支持文档对象接口版本 {version}。", "请使用文档对象接口版本 1。");
    }
}
