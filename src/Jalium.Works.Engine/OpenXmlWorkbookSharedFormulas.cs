using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static WorksheetSharedFormulas ReadSharedFormulas(PackageReader package, XElement sheet,
        IReadOnlySet<string> callableNames, ref long remainingCharacters)
    {
        var candidates = new Dictionary<uint, SharedFormulaCandidate>();
        var ns = sheet.Name.Namespace;
        foreach (var row in Items(Child(sheet, "sheetData"), "row"))
        {
            package.CheckCancellation();
            foreach (var cell in row.Elements(ns + "c"))
            {
                var formula = cell.Element(ns + "f");
                if (Attr(formula, "t") != "shared" || !TrySharedFormulaIndex(formula, out uint index)) continue;
                if (!candidates.TryGetValue(index, out var group)) candidates.Add(index, group = new());
                if (!CellAddress.TryParse(Attr(cell, "r") ?? "", out var address) || !IsSharedFormulaCell(cell, index) ||
                    (uint)group.Members.Count >= DocumentValidation.MaximumCells)
                {
                    group.Invalid = true;
                    continue;
                }
                group.Members.Add(address);
                if (Attr(formula, "ref") is not { } reference) continue;
                if (group.Expression is not null || !TryTableRange(reference, out var range) || !range.Contains(address) ||
                    formula!.Value.Length == 0 || formula.Value.StartsWith('=') || formula.Value.Length >= WorkbookNames.MaximumFormulaLength ||
                    WorkbookCalculation.IsSpillCandidate("=" + formula.Value, callableNames))
                {
                    group.Invalid = true;
                    continue;
                }
                group.Range = range;
                group.Anchor = address;
                group.Expression = formula.Value;
            }
        }
        if (candidates.Count == 0) return WorksheetSharedFormulas.Empty;
        var accepted = new List<WorkbookSharedFormulaGroup>();
        long available = remainingCharacters;
        foreach (var (index, group) in candidates)
        {
            var members = group.Members;
            if (group.Invalid || group.Expression is not { } formula || members.Count == 0 ||
                members.Distinct().Count() != members.Count || members.Any(address => !group.Range.Contains(address)))
                continue;
            // Allow growth in relative A1 addresses as they move from short coordinates to the edge of the grid.
            long cost = (long)(formula.Length * 3 + 1) * members.Count;
            if (cost > available) continue;
            available -= cost;
            accepted.Add(new(index, group.Anchor, group.Range, formula, [.. members.Order()]));
        }
        if (SharedRangesOverlap(accepted)) return WorksheetSharedFormulas.Empty;
        remainingCharacters = available;
        return WorksheetSharedFormulas.Create(accepted);
    }

    private static bool SharedRangesOverlap(List<WorkbookSharedFormulaGroup> groups)
    {
        var active = new SortedSet<(int Left, int Right, uint Id)>();
        var expiry = new PriorityQueue<(int Left, int Right, uint Id), int>();
        foreach (var group in groups.OrderBy(item => item.Range.Top))
        {
            while (expiry.TryPeek(out var expired, out int bottom) && bottom < group.Range.Top)
            {
                expiry.Dequeue();
                active.Remove(expired);
            }
            int left = group.Range.Left + 1, right = group.Range.Right + 1;
            // Active ranges have disjoint columns. The rightmost possible intersection is sufficient.
            var previous = active.GetViewBetween((0, 0, 0), (right, int.MaxValue, uint.MaxValue)).Max;
            if (previous.Right >= left) return true;
            var columns = (left, right, group.Index);
            active.Add(columns);
            expiry.Enqueue(columns, group.Range.Bottom);
        }
        return false;
    }

    private static bool TrySharedFormulaIndex(XElement? formula, out uint index) =>
        uint.TryParse(Attr(formula, "si"), NumberStyles.None, CultureInfo.InvariantCulture, out index);

    private static bool IsSharedFormulaCell(XElement cell, uint index)
    {
        var formula = Child(cell, "f");
        return formula is not null && formula.Name == cell.Name.Namespace + "f" && Attr(formula, "t") == "shared" &&
            TrySharedFormulaIndex(formula, out uint actual) && actual == index &&
            HasOnlyAttributes(formula, "t", "si", "ref") && !formula.HasElements &&
            HasOnlyAttributes(cell, "r", "s", "t") && Attr(cell, "t") is null or "n" or "b" or "e" or "str" &&
            cell.Elements().FirstOrDefault() == formula &&
            (cell.Elements().Skip(1).Take(2).ToArray() switch
            {
                [] => true,
                [var cached] => cached.Name == cell.Name.Namespace + "v" && !cached.HasAttributes && !cached.HasElements,
                _ => false
            });
    }

    private static bool IsPatchablePackageCell(XElement cell, CellAddress address, WorksheetSharedFormulas? shared) =>
        IsSimplePackageCell(cell) || shared is not null && shared.Members.TryGetValue(address, out uint index) && IsSharedFormulaCell(cell, index);

    private static void PatchSharedAnchors(XElement data, ImmutableDictionary<CellAddress, SharedFormulaAnchorPatch> anchors,
        CancellationToken token)
    {
        if (anchors.IsEmpty) return;
        int found = 0;
        foreach (var formula in StructureCellFormulas(data))
        {
            token.ThrowIfCancellationRequested();
            var cell = formula.Parent!;
            if (!anchors.TryGetValue(NativeAddress(cell), out var anchor)) continue;
            if (!IsSharedFormulaCell(cell, anchor.Index))
                throw new InvalidDataException("源共享公式的锚点与保存计划不一致。");
            if (anchor.Range is not { } range)
            {
                formula.SetAttributeValue("si", null);
                formula.SetAttributeValue("t", null);
                formula.SetAttributeValue("ref", null);
            }
            else if (!TryTableRange(Attr(formula, "ref"), out var original) || original != range)
                formula.SetAttributeValue("ref", range.ToString());
            formula.Value = anchor.Formula;
            found++;
        }
        if (found != anchors.Count) throw new InvalidDataException("源共享公式的锚点缺失。");
    }

    private static void ExpandStructuralSharedFormulas(XElement data, WorksheetSharedFormulas source,
        ImmutableHashSet<uint> groups, CancellationToken token)
    {
        if (groups.IsEmpty) return;
        var readers = groups.ToDictionary(index => index, index => (source.Groups[index].Anchor,
            Read: WorkbookReferences.PrepareSharedFormula("=" + source.Groups[index].NativeFormula)));
        int members = 0;
        foreach (var formula in StructureCellFormulas(data))
        {
            token.ThrowIfCancellationRequested();
            if (Attr(formula, "t") != "shared" || !TrySharedFormulaIndex(formula, out uint index) ||
                !readers.TryGetValue(index, out var reader)) continue;
            var cell = formula.Parent!;
            var address = NativeAddress(cell);
            if (!IsSharedFormulaCell(cell, index) || !source.Members.TryGetValue(address, out uint expected) || expected != index)
                throw new InvalidDataException("源共享公式成员与保存计划不一致。");
            formula.SetAttributeValue("si", null);
            formula.SetAttributeValue("t", null);
            formula.SetAttributeValue("ref", null);
            formula.Value = reader.Read(address.Row - reader.Anchor.Row, address.Column - reader.Anchor.Column)[1..];
            members++;
        }
        if (members != groups.Sum(index => source.Groups[index].Members.Length))
            throw new InvalidDataException("源共享公式成员缺失。");
    }

    private sealed class SharedFormulaCandidate
    {
        internal List<CellAddress> Members { get; } = [];
        internal CellAddress Anchor { get; set; }
        internal CellRange Range { get; set; }
        internal string? Expression { get; set; }
        internal bool Invalid { get; set; }
    }
}
