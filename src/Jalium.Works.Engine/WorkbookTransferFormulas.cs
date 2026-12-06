using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Engine;

internal sealed class WorkbookTransferFormulas
{
    private readonly TransferBook _source, _destination;
    private readonly WorksheetRangeTranslation _map;
    private readonly Guid _moveId;
    private readonly HashSet<string> _sourceNames;
    private readonly HashSet<string> _usedDestinationNames;
    private readonly Dictionary<Guid, WorkbookDefinedName> _imported = [];

    internal WorkbookTransferFormulas(WorkbookDocument source, WorkbookDocument destination, string? sourcePath, string? destinationPath,
        WorksheetRangeTranslation map, Guid moveId)
    {
        _source = new(source, sourcePath);
        _destination = new(destination, destinationPath);
        if (_source.Path is { } path && SameTarget(path, _destination.Path))
            throw new InvalidOperationException("两个会话指向同一个工作簿文件。请在同一会话内移动区域。");
        _map = map;
        _moveId = moveId;
        _sourceNames = source.DefinedNames.Select(name => name.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _usedDestinationNames = destination.DefinedNames.Select(name => name.Name).Concat(destination.Sheets.SelectMany(sheet =>
            sheet.Tables.Select(table => table.Name))).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    internal string Rewrite(string formula, bool destination, string scope)
    {
        var book = destination ? _destination : _source;
        return Relocate(formula, book, book, scope, scope);
    }

    internal string Move(string formula, string sourceScope, string destinationScope)
        => Relocate(ImportNames(formula, sourceScope), _source, _destination, sourceScope, destinationScope);

    internal ImmutableArray<WorkbookDefinedName> RewriteNames(bool receiving)
    {
        var book = receiving ? _destination : _source;
        var updated = book.Workbook.DefinedNames.Select(name =>
        {
            string? scope = book.SheetName(name.WorksheetId);
            var next = Relocate(name.Formula, book, book, scope, scope, definedName: true);
            return next == name.Formula ? name : name with { Formula = next };
        }).ToImmutableArray();
        return receiving ? updated.AddRange(_imported.Values) : updated;
    }

    private string ImportNames(string formula, string? scope)
        => WorkbookReferences.RelinkTransferNames(formula, _sourceNames, reference =>
        {
            string? origin = reference.Scope ?? scope;
            Guid? sheet = _source.Sheet(origin)?.Id;
            var definition = _source.FindName(reference.Scope == WorkbookNames.WorkbookQualifier ? null : sheet, reference.Name);
            return definition is null ? null : Import(definition, scope, depth: 0);
        });

    private string Import(WorkbookDefinedName definition, string? scope, int depth)
    {
        if (_imported.TryGetValue(definition.Id, out var found)) return found.Name;
        if (depth >= 128 || _imported.Count + _destination.Workbook.DefinedNames.Length >= WorkbookNames.MaximumNames)
            throw new InvalidOperationException("移动涉及的命名公式超出计算预算。");
        _destination.GuardStructure();
        if (WorkbookReferences.UsesRelativeAddresses(definition.Formula))
            throw new InvalidOperationException($"命名公式「{definition.Name}」使用相对地址。请改用绝对地址后重试。");

        string alias = definition.Name;
        for (int suffix = 2; !_usedDestinationNames.Add(alias); suffix++)
        {
            string ending = "_cut" + suffix.ToString(CultureInfo.InvariantCulture);
            alias = definition.Name[..Math.Min(definition.Name.Length, 255 - ending.Length)] + ending;
        }

        var imported = definition with { Id = StableIds.From(_moveId.ToString("N"), $"name:{definition.Id:N}"), WorksheetId = null, Name = alias };
        _imported.Add(definition.Id, imported);
        string? origin = _source.SheetName(definition.WorksheetId) ?? scope;
        string formula = WorkbookReferences.RelinkTransferNames(definition.Formula, _sourceNames, reference =>
        {
            Guid? sheet = _source.Sheet(reference.Scope ?? origin)?.Id;
            var child = _source.FindName(reference.Scope == WorkbookNames.WorkbookQualifier ? null : sheet, reference.Name);
            return child is null ? null : Import(child, origin, depth + 1);
        });
        formula = Relocate(formula, _source, _destination, origin, null, definedName: true);
        _imported[definition.Id] = imported with { Formula = formula };
        return alias;
    }

    private string Relocate(string formula, TransferBook original, TransferBook current, string? before, string? after, bool definedName = false)
    {
        bool crossing = !ReferenceEquals(original, current);
        return WorkbookReferences.RewriteWorkbookTransfer(formula, RelocateReference, crossing);

        WorkbookTransferReference RelocateReference(WorkbookTransferReference reference)
        {
            TransferBook? referenced = original;
            var range = reference.Range;
            string? sheet = reference.Sheet ?? before;
            int previousIndex = -1;
            if (reference.Key is { } key)
            {
                previousIndex = WorkbookExternalLinks.LinkIndex(original.Workbook.ExternalLinks, key);
                var peer = ReferenceEquals(original, _source) ? _destination : _source;
                referenced = previousIndex >= 0 && SameTarget(original.LinkTarget(previousIndex), peer.Path) ? peer : null;
                if (referenced is null)
                {
                    if (!crossing) return reference;
                    if (previousIndex < 0) throw new InvalidOperationException("无法在目标工作簿中找到原有外部链接的来源。");
                    return reference with { Key = LinkKey(current.ImportLink(original, previousIndex, _moveId)) };
                }
            }
            if (sheet is null) return reference;

            bool moved = ReferenceEquals(referenced, _source) && StringComparer.OrdinalIgnoreCase.Equals(sheet, _map.SourceName) &&
                !reference.WholeAxis && (!definedName || reference.Absolute);
            if (moved && _map.TryAdjust(range, out var translated, out bool follows))
            {
                range = translated;
                if (follows)
                {
                    referenced = _destination;
                    sheet = _map.DestinationName;
                }
            }

            if (ReferenceEquals(referenced, current))
            {
                if (reference.Key is null && StringComparer.OrdinalIgnoreCase.Equals(sheet, after) && reference.Sheet is null)
                    sheet = null;
                return reference with { Key = null, Sheet = sheet, Range = range };
            }

            var remoteSheet = referenced.Sheet(sheet);
            if (remoteSheet is null)
            {
                if (crossing) throw new InvalidOperationException($"无法在来源工作簿中找到工作表「{sheet}」。");
                return reference;
            }
            // Existing references may cover rows or columns larger than an external cache can materialize.
            // Preserve them when this operation leaves their location unchanged.
            if (reference.Key is not null && !crossing && range == reference.Range && !moved)
            {
                if (range.Count <= WorkbookExternalLinks.MaximumCells)
                    current.RequestValues(referenced, remoteSheet, range, _moveId, existing: previousIndex);
                return reference;
            }

            int index = current.RequestValues(referenced, remoteSheet, range, _moveId);
            return reference with { Key = LinkKey(index), Sheet = sheet, Range = range };
        }
    }

    internal (WorkbookDocument Source, WorkbookDocument Destination) Complete(WorkbookDocument source, WorkbookDocument destination)
    {
        source = _source.AttachLinks(source);
        destination = _destination.AttachLinks(destination);
        if (!_source.HasPeerValues && !_destination.HasPeerValues) return (source, destination);
        WorkbookCalculation? destinationCalc = null;
        var sourceCalc = new WorkbookCalculation(source)
        {
            ResolveTransferPeer = slot => _source.IsPeerSlot(slot) ? destinationCalc : null
        };
        destinationCalc = new WorkbookCalculation(destination)
        {
            ResolveTransferPeer = slot => _destination.IsPeerSlot(slot) ? sourceCalc : null
        };
        return (_source.CachePeerValues(source, destinationCalc), _destination.CachePeerValues(destination, sourceCalc));
    }

    private static string LinkKey(int index) => (index + 1).ToString(CultureInfo.InvariantCulture);

    private static bool SameTarget(string? first, string? second) => first is not null && second is not null &&
        string.Equals(first, second, OperatingSystem.IsWindows() && first.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private sealed class TransferBook
    {
        private readonly ImmutableArray<WorkbookExternalLink>.Builder _links;
        private readonly Dictionary<string, Worksheet> _sheets;
        private readonly Dictionary<(Guid? Scope, string Name), WorkbookDefinedName> _names;
        private readonly Dictionary<int, Dictionary<Worksheet, HashSet<CellAddress>>> _peerRanges = [];
        private int _cachedCells;

        internal TransferBook(WorkbookDocument workbook, string? path)
        {
            Workbook = workbook;
            Path = path is not null ? new Uri(System.IO.Path.GetFullPath(path)).AbsoluteUri : null;
            _links = workbook.ExternalLinks.ToBuilder();
            _sheets = workbook.Sheets.ToDictionary(sheet => sheet.Name, StringComparer.OrdinalIgnoreCase);
            _names = workbook.DefinedNames.ToDictionary(name => WorkbookNames.Key(name.WorksheetId, name.Name));
        }

        internal WorkbookDocument Workbook { get; }
        internal string? Path { get; }
        internal Worksheet? Sheet(string? name) => name is not null ? _sheets.GetValueOrDefault(name) : null;
        internal string? SheetName(Guid? id) => id is null ? null : Workbook.Sheets.First(sheet => sheet.Id == id).Name;
        internal WorkbookDefinedName? FindName(Guid? sheet, string name)
            => _names.GetValueOrDefault(WorkbookNames.Key(sheet, name)) ?? _names.GetValueOrDefault(WorkbookNames.Key(null, name));

        internal string? LinkTarget(int index)
        {
            if (_links[index].Target is not { } target) return null;
            if (Uri.TryCreate(target, UriKind.Absolute, out var uri)) return uri.AbsoluteUri;
            return Path is { } path && Uri.TryCreate(new Uri(path), target.Replace('\\', '/'), out var resolved) ? resolved.AbsoluteUri : null;
        }

        internal void GuardStructure()
        {
            if (Workbook.Protection is { LockStructure: true })
                throw new SpreadsheetProtectionException("工作簿结构受保护，无法导入名称或添加外部链接。");
        }

        internal int ImportLink(TransferBook source, int originalIndex, Guid moveId)
        {
            string target = source.LinkTarget(originalIndex) ?? throw new InvalidOperationException("请先保存包含相对外部链接的来源工作簿。");
            int existing = FindLink(target);
            if (existing >= 0) return existing;
            var link = source._links[originalIndex];
            return AddLink(link with
            {
                Id = StableIds.From(moveId.ToString("N"), $"link:{link.Id:N}"),
                Target = target,
                CachedFrom = link.CachedFrom is not null ? target : null,
                OriginalAlias = link.OriginalAlias ?? WorkbookExternalLinks.Filename(target)
            });
        }

        internal int RequestValues(TransferBook peer, Worksheet sheet, CellRange range, Guid moveId, int existing = -1)
        {
            if (range.Count > WorkbookExternalLinks.MaximumCells)
                throw new InvalidOperationException("移动后的外部引用超出链接缓存预算。请缩小引用范围。");
            string target = peer.Path ?? throw new InvalidOperationException("移动会生成跨工作簿公式链接。请先保存被引用的工作簿。");
            int slot = existing >= 0 ? existing : FindLink(target);
            if (slot < 0)
                slot = AddLink(new(StableIds.From(moveId.ToString("N"), "peer:" + target), target, [])
                {
                    OriginalAlias = WorkbookExternalLinks.Filename(target)
                });
            if (!_peerRanges.TryGetValue(slot, out var sheets)) _peerRanges.Add(slot, sheets = []);
            if (!sheets.TryGetValue(sheet, out var addresses)) sheets.Add(sheet, addresses = []);
            foreach (var address in WorkbookLegacyArrays.Addresses(range))
                if (addresses.Add(address) && ++_cachedCells > WorkbookExternalLinks.MaximumCells)
                    throw new InvalidOperationException("跨工作簿移动的外部缓存单元格超出预算。");
            return slot;
        }

        internal bool HasPeerValues => _peerRanges.Count != 0;
        internal bool IsPeerSlot(int index) => _peerRanges.ContainsKey(index);

        internal WorkbookDocument AttachLinks(WorkbookDocument book)
            => _links.SequenceEqual(book.ExternalLinks) ? book : book with { ExternalLinks = _links.ToImmutable() };

        internal WorkbookDocument CachePeerValues(WorkbookDocument book, WorkbookCalculation peer)
        {
            foreach (var (index, sourceSheets) in _peerRanges)
            {
                var link = _links[index];
                var sheets = link.Sheets.ToBuilder();
                foreach (var (sheet, addresses) in sourceSheets)
                {
                    int previous = DocumentValidation.FindIndex(link.Sheets, item =>
                        StringComparer.OrdinalIgnoreCase.Equals(item.Name, sheet.Name));
                    var cells = previous >= 0 ? sheets[previous].Cells.ToBuilder() : ImmutableDictionary.CreateBuilder<CellAddress, FormulaValue>();
                    foreach (var address in addresses)
                        cells[address] = peer.Value(sheet.Id, address);
                    var cached = new WorkbookExternalSheetCache(sheet.Name, cells.ToImmutable(), previous >= 0 && sheets[previous].Complete);
                    if (previous >= 0) sheets[previous] = cached;
                    else sheets.Add(cached);
                }
                _links[index] = link with
                {
                    Sheets = sheets.ToImmutable(), State = WorkbookExternalLinkState.Imported,
                    CachedFrom = link.Target, SourceVersion = null, ObservedAt = null
                };
            }
            return AttachLinks(book);
        }

        private int FindLink(string path)
        {
            for (int index = 0; index < _links.Count; index++)
                if (SameTarget(LinkTarget(index), path)) return index;
            return -1;
        }

        private int AddLink(WorkbookExternalLink link)
        {
            GuardStructure();
            if (_links.Count == WorkbookExternalLinks.MaximumLinks)
                throw new InvalidOperationException("目标工作簿的外部链接数量已到上限。");
            _links.Add(link);
            return _links.Count - 1;
        }
    }
}
