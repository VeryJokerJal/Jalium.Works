using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private uint _externalLinksSeen;
    private const int ExternalDependencyBudget = 200_000;

    // Used only while computing a new cache for two snapshots involved in one transfer.
    internal Func<int, WorkbookCalculation?>? ResolveTransferPeer { get; init; }

    private WorkbookExternalSheetCache? ExternalSheet(string? qualifier, bool track)
        => ExternalSheet(qualifier, track, out _, out _);

    private WorkbookExternalSheetCache? ExternalSheet(string? qualifier, bool track, out WorkbookCalculation? peer, out Worksheet? liveSheet)
    {
        peer = null;
        liveSheet = null;
        if (!WorkbookExternalLinks.TryQualifier(qualifier, out var source, out var sheet)) return null;
        int index = WorkbookExternalLinks.LinkIndex(SourceWorkbook.ExternalLinks, source);
        if (index < 0) return null;
        if (track) RememberExternal(1u << index);
        peer = ResolveTransferPeer?.Invoke(index);
        if (peer is not null && peer._names.TryGetValue(sheet, out liveSheet))
            return new(liveSheet.Name, ImmutableDictionary<CellAddress, FormulaValue>.Empty);
        return SourceWorkbook.ExternalLinks[index].Sheets.FirstOrDefault(item => string.Equals(item.Name, sheet, StringComparison.OrdinalIgnoreCase));
    }

    private FormulaValue TransferValue(Worksheet sheet, CellAddress address)
    {
        if (_evaluating.Count == 0 && _evaluatingNames.Count == 0 && !_planningSpills)
        {
            EnsureSpillPlan();
            _remaining = EvaluationBudget;
        }
        return EvaluateCell(sheet, address);
    }

    private void RememberExternal(uint flags)
    {
        _externalLinksSeen |= flags;
        if (_trace is { } trace) trace.ExternalLinks |= flags;
    }

    private FormulaValue ExternalCell(string? qualifier, CellAddress address)
    {
        if (--_remaining < 0) return FormulaValue.Error("#LIMIT!");
        var sheet = ExternalSheet(qualifier, track: true, out var peer, out var liveSheet);
        if (liveSheet is not null) return peer!.TransferValue(liveSheet, address);
        return sheet is not null ? ExternalValue(sheet, address) : FormulaValue.Error("#REF!");
    }

    private IEnumerable<FormulaValue> ExternalRange(string? qualifier, CellRange range)
    {
        if (ExternalSheet(qualifier, track: true, out var peer, out var liveSheet) is not { } source)
        {
            yield return FormulaValue.Error("#REF!");
            yield break;
        }
        if (range.Count > RangeBudget)
        {
            if (source.Complete && source.Cells.Count <= _remaining)
            {
                foreach (var pair in source.Cells.OrderBy(item => item.Key))
                {
                    _remaining--;
                    if (range.Contains(pair.Key)) yield return pair.Value;
                }
            }
            else yield return FormulaValue.Error("#LIMIT!");
            yield break;
        }
        for (int row = range.Top; row <= range.Bottom; row++)
        for (int column = range.Left; column <= range.Right; column++)
        {
            if (--_remaining < 0)
            {
                yield return FormulaValue.Error("#LIMIT!");
                yield break;
            }
            var address = new CellAddress(row, column);
            yield return liveSheet is not null ? peer!.TransferValue(liveSheet, address) : ExternalValue(source, address);
        }
    }

    private static FormulaValue ExternalValue(WorkbookExternalSheetCache sheet, CellAddress address) =>
        sheet.Cells.TryGetValue(address, out var value) ? value :
            sheet.Complete ? FormulaValue.Blank : FormulaValue.Error("#REF!");

    private ImmutableArray<WorkbookExternalLinkEvidence> ExternalEvidence(uint flags)
    {
        if (flags == 0) return [];
        var result = ImmutableArray.CreateBuilder<WorkbookExternalLinkEvidence>();
        for (int index = 0; index < SourceWorkbook.ExternalLinks.Length; index++)
        {
            if ((flags & (1u << index)) == 0) continue;
            var source = SourceWorkbook.ExternalLinks[index];
            result.Add(new(source.Id, source.Target, source.State, source.SourceVersion, source.CachedFrom, source.ObservedAt));
        }
        return result.ToImmutable();
    }

    /// <summary>Lists declared cell and defined-name references to external worksheet ranges.</summary>
    public WorkbookExternalLinkReport InspectExternalLinks(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (SourceWorkbook.ExternalLinks.IsEmpty) return new([], [], false);
        var results = ImmutableArray.CreateBuilder<WorkbookExternalDependency>();
        int work = ExternalDependencyBudget;
        foreach (var sheet in SourceWorkbook.Sheets)
        foreach (var (address, cell) in sheet.Cells.OrderBy(item => item.Key))
        {
            if (--work < 0) return new(SourceWorkbook.ExternalLinks, results.ToImmutable(), true);
            if (!cell.IsFormula || !WorksheetProtectionPolicy.CanShowFormula(sheet, address)) continue;
            cancellationToken.ThrowIfCancellationRequested();
            Add(cell.Input, sheet.Id, address, null);
            if (results.Count >= ExternalDependencyBudget) return new(SourceWorkbook.ExternalLinks, results.ToImmutable(), true);
        }
        foreach (var name in SourceWorkbook.DefinedNames)
        {
            if (--work < 0) return new(SourceWorkbook.ExternalLinks, results.ToImmutable(), true);
            if (name.Hidden) continue;
            cancellationToken.ThrowIfCancellationRequested();
            Add(name.Formula, name.WorksheetId, null, name.Id);
            if (results.Count >= ExternalDependencyBudget) return new(SourceWorkbook.ExternalLinks, results.ToImmutable(), true);
        }
        return new(SourceWorkbook.ExternalLinks, results.ToImmutable(), false);

        void Add(string formula, Guid? sheetId, CellAddress? location, Guid? nameId)
        {
            if (!formula.Contains('[') || ReadAuditExpression(formula) is not { } expression) return;
            foreach (var (qualifier, range) in ExternalDeclaredRanges(expression).Distinct())
            {
                if (!WorkbookExternalLinks.TryQualifier(qualifier, out var key, out var sourceSheet)) continue;
                int index = WorkbookExternalLinks.LinkIndex(SourceWorkbook.ExternalLinks, key);
                if (index >= 0)
                    results.Add(new(SourceWorkbook.ExternalLinks[index].Id, sheetId, location, nameId, sourceSheet, range));
                if (results.Count >= ExternalDependencyBudget) return;
            }
        }
    }

    private static IEnumerable<(string? Sheet, CellRange Range)> ExternalDeclaredRanges(Expression expression)
    {
        if (expression is Reference reference) yield return (reference.Sheet, new(reference.Address, reference.Address));
        else if (expression is RangeExpression range) yield return (range.Sheet, range.Range);
        IEnumerable<Expression> children = expression switch
        {
            Function function => function.Arguments,
            LambdaCall call => call.Arguments.Prepend(call.Target),
            Binary binary => [binary.Left, binary.Right],
            ReferenceIntersection overlap => [overlap.Left, overlap.Right],
            ReferenceUnion union => union.Parts,
            ComputedRange rangeExpression => [rangeExpression.First, rangeExpression.Last],
            Unary unary => [unary.Operand],
            ImplicitIntersection intersection => [intersection.Operand],
            SpillReference spill => [spill.Reference],
            _ => []
        };
        foreach (var child in children)
        foreach (var area in ExternalDeclaredRanges(child))
            yield return area;
    }

    private readonly record struct ExternalQualifierToken(string Key, int Start, int Length, int PathLength = 0);

    private static List<ExternalQualifierToken> ExternalQualifierTokens(string formula)
    {
        var result = new List<ExternalQualifierToken>();
        if (!formula.StartsWith('=') || !formula.Contains('[')) return result;
        string source = formula[1..];
        var lexer = new FormulaLexer(source);
        var tokens = new List<(Token Token, int Start, int End)>();
        try
        {
            for (var token = lexer.Next(); token.Kind != TokenKind.End; token = lexer.Next())
                tokens.Add((token, lexer.TokenStart, lexer.Cursor));
        }
        catch (FormulaSyntaxException) { return result; }
        for (int index = 0; index + 1 < tokens.Count; index++)
        {
            var item = tokens[index];
            if (item.Token.Kind == TokenKind.SheetName && tokens[index + 1].Token is { Kind: TokenKind.Symbol, Text: "!" } &&
                WorkbookExternalLinks.TryQualifier(item.Token.Text, out var key, out _))
            {
                int left = source.LastIndexOf('[', item.End - 1, item.End - item.Start);
                int right = source.IndexOf(']', left + 1, item.End - left - 1);
                // Source is indexed after '='. The span starts after '['.
                result.Add(new(key, left + 2, right - left - 1, left - item.Start - 1));
            }
            else if (item.Token.Kind == TokenKind.TableSpecifier && index + 2 < tokens.Count &&
                tokens[index + 1].Token.Kind == TokenKind.Word && tokens[index + 2].Token is { Kind: TokenKind.Symbol, Text: "!" } &&
                WorkbookExternalLinks.TryQualifier(item.Token.Text + tokens[index + 1].Token.Text, out key, out _))
                result.Add(new(key, item.Start + 2, item.End - item.Start - 2));
        }
        return result;
    }

    internal static string CanonicalExternalSlots(WorkbookDocument workbook, string formula)
    {
        if (workbook.ExternalLinks.IsEmpty) return formula;
        return RewriteExternalSlots(formula, ExternalQualifierTokens(formula), key =>
        {
            int index = WorkbookExternalLinks.LinkIndex(workbook.ExternalLinks, key);
            return index >= 0 ? (index + 1).ToString(CultureInfo.InvariantCulture) : null;
        }, removeQualifiedPaths: true);
    }

    internal static WorkbookDocument BreakExternalLink(WorkbookDocument workbook, int removed)
    {
        // Removing a slot changes how later numeric qualifiers resolve.
        int RemovedReference(string key) => WorkbookExternalLinks.LinkIndex(workbook.ExternalLinks, key);
        string? ShiftSlot(string key) =>
            int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out int ordinal) &&
            ordinal > removed + 1 && ordinal <= workbook.ExternalLinks.Length
                ? (ordinal - 1).ToString(CultureInfo.InvariantCulture) : null;
        bool HasAffectedQualifier(string? input)
        {
            if (string.IsNullOrEmpty(input)) return false;
            string formula = input.StartsWith('=') ? input : "=" + input;
            return ExternalQualifierTokens(formula).Any(token => RemovedReference(token.Key) == removed || ShiftSlot(token.Key) is not null);
        }

        if (workbook.ExternalLinks.Any(link => link.State == WorkbookExternalLinkState.Unsupported))
            throw new InvalidOperationException("工作簿包含未建模的外部链接，无法安全调整链接索引。");

        var names = workbook.DefinedNames.Select(name =>
        {
            var tokens = ExternalQualifierTokens(name.Formula);
            if (tokens.Any(token => RemovedReference(token.Key) == removed))
                throw new InvalidOperationException($"名称「{name.Name}」直接引用此链接。请先编辑该名称。");
            return name with { Formula = RewriteExternalSlots(name.Formula, tokens, ShiftSlot) };
        }).ToImmutableArray();

        var calculation = new WorkbookCalculation(workbook);
        var sheets = workbook.Sheets.Select(sheet =>
        {
            if (sheet.Tables.Any(table => table.Columns.Any(column =>
                    HasAffectedQualifier(column.CalculatedFormula) || HasAffectedQualifier(column.TotalsFormula))) ||
                sheet.ConditionalFormats.Any(rule => WorksheetConditionalFormats.HasFormula(rule.Condition, HasAffectedQualifier)) ||
                sheet.Charts.Any(chart => chart.Series.Any(series =>
                    HasAffectedQualifier(series.Values.Formula) || HasAffectedQualifier(series.Categories?.Formula) ||
                    HasAffectedQualifier(series.BubbleSizes?.Formula) || HasAffectedQualifier(series.NameSource?.Formula))))
                throw new InvalidOperationException($"工作表「{sheet.Name}」的表格、条件格式或图表需要此链接索引。请先更新引用。");

            var cells = sheet.Cells.ToBuilder();
            foreach (var (address, cell) in sheet.Cells)
            {
                if (!cell.IsFormula) continue;
                var tokens = ExternalQualifierTokens(cell.Input);
                bool freeze = tokens.Any(token => RemovedReference(token.Key) == removed);
                string adjusted = freeze ? cell.Input : RewriteExternalSlots(cell.Input, tokens, ShiftSlot);
                if (!freeze && adjusted == cell.Input) continue;
                if (!WorksheetProtectionPolicy.CanWriteCell(sheet, address))
                    throw new SpreadsheetProtectionException($"{sheet.Name}!{address} 受保护，无法断开链接。");
                if (!freeze)
                {
                    cells[address] = cell with { Input = adjusted };
                    continue;
                }
                if (sheet.ArrayFormulaAt(address) is not null || calculation.SpillAt(sheet.Id, address) is not null)
                    throw new InvalidOperationException($"{sheet.Name}!{address} 是数组公式，请先将数组结果转换为值。");
                var value = calculation.Value(sheet.Id, address);
                if (value.Kind == FormulaValueKind.Error && value.Text is "#REF!" or "#LIMIT!" or "#PARSE!" or "#NAME?" or "#CYCLE!" or "#SPILL!")
                    throw new InvalidOperationException($"{sheet.Name}!{address} 无法取得可固定的结果（{value.Text}）。");
                var (input, kind) = value.Kind switch
                {
                    FormulaValueKind.Number => (value.Number.ToString("R", CultureInfo.InvariantCulture), CellValueKind.Number),
                    FormulaValueKind.Boolean => (value.Number == 0 ? "FALSE" : "TRUE", CellValueKind.Boolean),
                    FormulaValueKind.Text => (value.Text ?? "", CellValueKind.Text),
                    FormulaValueKind.Error => (value.Text ?? "#VALUE!", CellValueKind.Error),
                    _ => ("", CellValueKind.Auto)
                };
                cells[address] = new Cell(input, kind, cell.Style);
            }
            return sheet with { Cells = cells.ToImmutable() };
        }).ToImmutableArray();
        return workbook with { Sheets = sheets, DefinedNames = names, ExternalLinks = workbook.ExternalLinks.RemoveAt(removed) };
    }

    private static string RewriteExternalSlots(string formula, List<ExternalQualifierToken> tokens, Func<string, string?> replacement,
        bool removeQualifiedPaths = false)
    {
        StringBuilder? result = null;
        int start = 0;
        foreach (var token in tokens)
        {
            string? revised = replacement(token.Key);
            int pathLength = removeQualifiedPaths ? token.PathLength : 0;
            if (revised is null || revised == token.Key && pathLength == 0) continue;
            result ??= new StringBuilder(formula.Length);
            if (pathLength > 0) result.Append(formula.AsSpan(start, token.Start - pathLength - start - 1)).Append('[');
            else result.Append(formula.AsSpan(start, token.Start - start));
            result.Append(revised);
            start = token.Start + token.Length;
        }
        return result is null ? formula : result.Append(formula.AsSpan(start)).ToString();
    }
}
