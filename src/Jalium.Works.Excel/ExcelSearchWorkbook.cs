using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    private sealed record SearchHit(ExcelSearchMatch Match, ExcelTextMatches TextMatch, Cell? Cell = null, WorksheetNote? Note = null,
        WorksheetCommentTextChange? CommentChange = null, int RemovedMentions = 0);

    private sealed class WorkbookSearch(WorkbookDocument book, ExcelSearchOptions options, string? replace,
        IProgress<WorksheetSearchProgress>? progress, CancellationToken token)
    {
        private static readonly CellStyle DefaultStyle = new();
        private readonly Dictionary<Guid, Worksheet> _sheets = book.Sheets.ToDictionary(sheet => sheet.Id);
        private readonly WorkbookCalculation _calculation = new(book);
        private readonly ExcelSearchPattern _pattern = new(options);
        private readonly CultureInfo _culture = options.CultureName is { } culture ? CultureInfo.GetCultureInfo(culture) : CultureInfo.InvariantCulture;

        internal Worksheet Sheet(Guid id) => _sheets[id];

        internal List<SearchHit> Scan()
        {
            var results = new List<SearchHit>();
            if (options.Query.Length == 0 && options.Format is null) return results;
            var sources = new List<(Worksheet Sheet, IEnumerable<CellAddress> Addresses, int Count)>();
            int total = 0;
            foreach (var sheet in book.Sheets)
            {
                token.ThrowIfCancellationRequested();
                if (options.SheetId is { } selected && sheet.Id != selected || options.VisibleOnly && !sheet.IsVisible) continue;
                var scan = Addresses(sheet);
                sources.Add((sheet, scan.Addresses, scan.Count));
                total += scan.Count;
            }

            int visited = 0;
            progress?.Report(new(0, total));
            foreach (var (sheet, addresses, _) in sources)
            {
                var rows = _calculation.GetRowVisibility(sheet.Id, token);
                var columns = _calculation.GetColumnVisibility(sheet.Id);
                if (options.VisibleOnly && !rows.IsComplete)
                    throw new InvalidOperationException("无法完成筛选后的可见区域查找。");
                int start = results.Count;
                foreach (var address in addresses)
                {
                    token.ThrowIfCancellationRequested();
                    bool visible = sheet.IsVisible && rows.IsVisible(address.Row) && columns.IsVisible(address.Column);
                    if ((!options.VisibleOnly || visible) && (options.Selection is null || options.Selection.Value.Contains(address)))
                    {
                        if (options.Target == ExcelSearchTarget.ThreadedComments)
                            ReadThread(sheet, address, visible, results);
                        else if (Read(sheet, address, visible) is { } hit)
                        {
                            if (results.Count == DocumentValidation.MaximumCells)
                                throw new InvalidOperationException("匹配数量超过一次查找的容量，请缩小范围。");
                            results.Add(hit);
                        }
                    }
                    if (++visited % 8192 == 0 && visited < total) progress?.Report(new(visited, total));
                }
                if (options.Target != ExcelSearchTarget.ThreadedComments)
                    results.Sort(start, results.Count - start, Comparer<SearchHit>.Create((left, right) => left.Match.Address.CompareTo(right.Match.Address)));
            }
            token.ThrowIfCancellationRequested();
            if (total != 0) progress?.Report(new(total, total));
            return results;
        }

        private (IEnumerable<CellAddress> Addresses, int Count) Addresses(Worksheet sheet)
        {
            if (options.Target == ExcelSearchTarget.ThreadedComments) return (sheet.CommentThreads.Keys.Order(), sheet.CommentThreads.Count);
            if (options.Selection is { Count: <= 1024 } selection)
                return (Enumerate(selection), (int)selection.Count);
            if (options.Target == ExcelSearchTarget.Notes) return (sheet.Notes.Keys, sheet.Notes.Count);
            if (options.Target == ExcelSearchTarget.Formulas) return (sheet.Cells.Keys, sheet.Cells.Count);
            var projected = new List<CellAddress>();
            var arrays = sheet.ArrayFormulas.Select(item => item.Range);
            var spills = _calculation.Spills(sheet.Id).Where(item => !item.IsBlocked && item.Range is not null).Select(item => item.Range!.Value);
            foreach (var range in arrays.Concat(spills))
            foreach (var address in Enumerate(range))
            {
                token.ThrowIfCancellationRequested();
                if (!sheet.Cells.ContainsKey(address)) projected.Add(address);
            }
            return (sheet.Cells.Keys.Concat(projected), sheet.Cells.Count + projected.Count);
        }

        private void ReadThread(Worksheet sheet, CellAddress address, bool visible, List<SearchHit> results)
        {
            if (options.Format is { } format && !MatchesFormat(sheet.Cells.GetValueOrDefault(address)?.Style ?? DefaultStyle, format))
                return;
            var thread = sheet.CommentThreads[address];
            foreach (var message in thread.Replies.Prepend(thread.Root))
            {
                token.ThrowIfCancellationRequested();
                if (options.CommentMessageId is { } selected && message.Id != selected) continue;
                var offsets = replace is not null && !message.Mentions.IsEmpty ? new MentionOffsets(message.Mentions, replace.Length) : null;
                var matched = _pattern.Scan(message.Text, replace, offsets is null ? null : offsets.ReplaceSpan);
                if (matched.Count == 0) continue;
                var location = new ExcelCommentSearchLocation(thread.Id, message.Id, book.CommentPeople[message.PersonId].DisplayName);
                var match = new ExcelSearchMatch(sheet.Id, sheet.Name, address, ExcelSearchTarget.ThreadedComments,
                    message.Text, matched.Count, matched.First, visible) { Comment = location };
                if (matched.Replacement is { } after && after != message.Text)
                {
                    var mentions = offsets?.Complete() ?? message.Mentions;
                    results.Add(new(match, matched, CommentChange: new(sheet.Id, address, thread.Id, message.Id, after, mentions),
                        RemovedMentions: message.Mentions.Length - mentions.Length));
                }
                else results.Add(new(match, matched));
            }
        }

        private SearchHit? Read(Worksheet sheet, CellAddress address, bool visible)
        {
            var cell = sheet.Cells.GetValueOrDefault(address);
            if (options.Format is { } format && !MatchesFormat(cell?.Style ?? DefaultStyle, format)) return null;
            if (options.Target == ExcelSearchTarget.Notes)
                return sheet.Notes.GetValueOrDefault(address) is { } note ? Match(ExcelSearchTarget.Notes, note.Text, note) : null;
            if (options.Target == ExcelSearchTarget.Formulas)
                return cell?.IsFormula == true && WorksheetProtectionPolicy.CanShowFormula(sheet, address)
                    ? Match(ExcelSearchTarget.Formulas, PresentInput(sheet, address, cell)) : null;
            if (options.Target == ExcelSearchTarget.Cells && cell is { } stored &&
                (!stored.IsFormula || WorksheetProtectionPolicy.CanShowFormula(sheet, address)) &&
                Match(stored.IsFormula ? ExcelSearchTarget.Formulas : ExcelSearchTarget.Cells, PresentInput(sheet, address, stored)) is { } raw)
                return raw;
            if (cell is null && sheet.ArrayFormulaAt(address) is null && sheet.DataTableAt(address) is null &&
                _calculation.SpillAt(sheet.Id, address) is not { IsBlocked: false }) return null;
            var value = _calculation.Inspect(sheet.Id, address).DisplayValue.Display(cell?.Style, _culture, book.DateSystem);
            return Match(ExcelSearchTarget.Values, value);

            SearchHit? Match(ExcelSearchTarget source, string text, WorksheetNote? note = null)
            {
                var matched = _pattern.Scan(text, replace);
                return matched.Count == 0 ? null : new(new(sheet.Id, sheet.Name, address, source, text, matched.Count, matched.First, visible),
                    matched, cell, note);
            }
        }

        private WorkbookReferenceStyle ReferenceStyle => options.ReferenceStyle ?? book.ReferenceStyle;

        internal string PresentInput(Worksheet sheet, CellAddress address, Cell? cell) => cell is null ? "" : cell.IsFormula
            ? LocalizeFormula(cell.Input, options.FormulaLocale, ReferenceStyle, address, book, sheet.Id) : cell.Input;

        internal string PresentResult(Worksheet sheet, CellAddress address, Cell? cell, ExcelSearchTarget target) =>
            target == ExcelSearchTarget.Values && cell is not null ? FormulaValue.FromCell(cell).Display(cell.Style, _culture, book.DateSystem) :
                PresentInput(sheet, address, cell);

        internal string? CellRestriction(Worksheet sheet, SearchHit hit)
        {
            var match = hit.Match;
            var address = match.Address;
            if (!WorksheetProtectionPolicy.CanWriteCell(sheet, address)) return "单元格已锁定。";
            if (hit.Cell?.RichValue is not null) return "请先在数据卡片中转换为文本，避免批量替换移除字段或图片。";
            if (sheet.ArrayFormulaAt(address) is { } array) return $"请在固定数组 {array.Range} 的编辑器修改公式。";
            if (sheet.DataTableAt(address) is { } table) return $"请在模拟运算表 {table.Range} 的输入格或标题格修改内容。";
            if (sheet.PivotAt(address) is not null) return "数据透视表生成了此单元格。";
            if (sheet.MergeAt(address) is { } merge && merge.Anchor != address) return $"请在合并区域的 {merge.Anchor} 修改内容。";
            if (_calculation.SpillAt(sheet.Id, address) is { IsBlocked: false } spill && spill.Anchor != address)
                return $"请编辑公式溢出的锚点 {spill.Anchor}。";
            if (match.Target == ExcelSearchTarget.Values && hit.Cell?.IsFormula == true) return "请切换到公式来替换计算结果的来源。";
            if (match.Target == ExcelSearchTarget.Values && hit.Cell is { } cell && cell.Input != match.Text &&
                (hit.TextMatch.First != 0 || hit.TextMatch.Last != match.Text.Length || hit.TextMatch.Count != 1))
                return "显示文字使用了数字格式。请匹配整格或查找单元格内容。";
            return null;
        }

        internal Cell? ReplacementCell(Worksheet sheet, SearchHit hit, string after, out string? reason)
        {
            reason = null;
            var cell = hit.Cell;
            var style = cell?.Style;
            if (after.Length == 0) return style is null ? null : new Cell("", Style: style);
            if (hit.Match.Target == ExcelSearchTarget.Formulas)
            {
                if (!TryCanonicalFormula(after, options.FormulaLocale, ReferenceStyle, hit.Match.Address, out string formula, book, sheet.Id) ||
                    !WorkbookCalculation.IsFormulaSyntaxValid(formula))
                {
                    reason = "替换后的公式语法无效。";
                    return null;
                }
                if (formula.Length > 32_767)
                {
                    reason = "保存形式的公式超出单元格容量。";
                    return null;
                }
                return new Cell(formula, Style: style);
            }

            if (cell?.RichText is { } rich) return cell.WithRichText(rich.EditText(after));
            if (cell is { ValueKind: CellValueKind.Text } || cell is not null && FormulaValue.FromCell(cell).Kind == FormulaValueKind.Text)
                return new Cell(after, CellValueKind.Text, style);
            if (bool.TryParse(after, out bool logical))
                return new Cell(logical ? "TRUE" : "FALSE", CellValueKind.Boolean, style);
            var format = style?.NumberFormat ?? CellNumberFormat.General;
            var culture = hit.Match.Target == ExcelSearchTarget.Values ? _culture : CultureInfo.InvariantCulture;
            if ((format != CellNumberFormat.General && WorkbookCalendar.TryParseInput(after, format, book.DateSystem, culture, out double number)) ||
                (double.TryParse(after, NumberStyles.Float | NumberStyles.AllowThousands, culture, out number) && double.IsFinite(number)))
                return new Cell(number.ToString("R", CultureInfo.InvariantCulture), CellValueKind.Number, style);
            if (format == CellNumberFormat.Percent && after.TrimEnd().EndsWith('%') &&
                double.TryParse(after.TrimEnd().AsSpan()[..^1], NumberStyles.Float | NumberStyles.AllowThousands, culture, out var percent) && double.IsFinite(percent))
                return new Cell((percent / 100).ToString("R", CultureInfo.InvariantCulture), CellValueKind.Number, style);
            return new Cell(after, CellValueKind.Text, style);
        }

        private static bool MatchesFormat(CellStyle left, CellStyle right) => left.Bold == right.Bold && left.Italic == right.Italic &&
            string.Equals(left.Color, right.Color, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(left.Fill, right.Fill, StringComparison.OrdinalIgnoreCase) && left.NumberFormat == right.NumberFormat &&
            left.NumberFormatCode == right.NumberFormatCode && left.BuiltInNumberFormatId == right.BuiltInNumberFormatId &&
            left.HorizontalAlignment == right.HorizontalAlignment && left.VerticalAlignment == right.VerticalAlignment &&
            left.Indent == right.Indent && left.WrapText == right.WrapText && left.ShrinkToFit == right.ShrinkToFit &&
            left.TextRotation == right.TextRotation && left.PointSize == right.PointSize &&
            string.Equals(left.FontFamily, right.FontFamily, StringComparison.OrdinalIgnoreCase);

        private static IEnumerable<CellAddress> Enumerate(CellRange range)
        {
            for (int row = range.Top; row <= range.Bottom; row++)
                for (int column = range.Left; column <= range.Right; column++) yield return new(row, column);
        }
    }

    private sealed class MentionOffsets(ImmutableArray<WorksheetCommentMention> original, int insertedLength)
    {
        private readonly ImmutableArray<WorksheetCommentMention> _ordered = [.. original.OrderBy(mention => mention.StartIndex)];
        private readonly ImmutableArray<WorksheetCommentMention>.Builder _remaining = ImmutableArray.CreateBuilder<WorksheetCommentMention>();
        private int _cursor, _shift;
        private bool _changed;

        internal void ReplaceSpan(int start, int end)
        {
            while (_cursor < _ordered.Length && _ordered[_cursor].StartIndex + _ordered[_cursor].Length <= start)
                Keep();
            while (_cursor < _ordered.Length && _ordered[_cursor].StartIndex < end)
            {
                _changed = true;
                _cursor++;
            }
            _shift += insertedLength - (end - start);
        }

        internal ImmutableArray<WorksheetCommentMention> Complete()
        {
            while (_cursor < _ordered.Length) Keep();
            return _changed ? _remaining.ToImmutable() : original;
        }

        private void Keep()
        {
            var mention = _ordered[_cursor++];
            _changed |= _shift != 0;
            _remaining.Add(_shift == 0 ? mention : mention with { StartIndex = mention.StartIndex + _shift });
        }
    }
}
