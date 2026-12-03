using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal static partial class RichTextFormat
{
    private sealed partial class Reader
    {
        private readonly List<TableContent> _tableStack = [];
        private readonly HashSet<Guid> _nestedCells = [];
        private int _tableIndex;

        private bool TableControl(Token item, State state, int descriptorDepth)
        {
            switch (item.Word)
            {
                case "trowd":
                    EnsureTableDepth(descriptorDepth);
                    // A row definition can be repeated after the cell contents.
                    _tableStack[^1].Definition = new();
                    return true;
                case "cell" or "nestcell":
                    FinishCell(state, item.Word == "cell" ? 1 : Math.Max(2, state.Paragraph.Depth));
                    return true;
                case "row" or "nestrow":
                    FinishRow(item.Word == "row" ? 1 : descriptorDepth);
                    return true;
            }
            return descriptorDepth <= _tableStack.Count && _tableStack[descriptorDepth - 1].Definition?.Read(item, Color) == true;
        }

        private void EnsureTableDepth(int depth)
        {
            CloseTables(depth);
            while (_tableStack.Count < depth)
            {
                if (_tableIndex >= TextTableHierarchy.MaximumTables) throw Invalid("表格数量");
                var parent = _tableStack.LastOrDefault();
                Guid? cell = parent is null ? null : PendingCellId(parent);
                var anchor = parent is null ? _body.LastOrDefault()?.Id : parent.Paragraphs.LastOrDefault()?.Id;
                if (cell is { } id) _nestedCells.Add(id);
                int index = _tableIndex++;
                _tableStack.Add(new(index, _identities.Get("table:" + index), cell, anchor));
            }
        }

        private void CloseTables(int depth)
        {
            while (_tableStack.Count > depth)
            {
                var table = _tableStack[^1];
                _tableStack.RemoveAt(_tableStack.Count - 1);
                if (table.Paragraphs.Count != 0 || table.Cells.Count != 0 || table.Rows.Count == 0)
                    throw Invalid("未结束的表格行");
                // Nested rows finish first. Keep the final collection in document order.
                int at = _tables.Count;
                while (at > 0 && table.Index < _tableOrder[at - 1]) at--;
                _tableOrder.Insert(at, table.Index);
                _tables.Insert(at, BuildTable(table));
            }
        }

        private readonly List<int> _tableOrder = [];

        private Guid PendingCellId(TableContent table) => table.PendingCellId ??=
            _identities.Get($"table:{table.Index}:row:{table.Rows.Count}:cell:{table.Cells.Count}");

        private void AddTableParagraph(TextParagraph paragraph) => _tableStack[^1].Paragraphs.Add(paragraph);

        private void FinishCell(State state, int depth)
        {
            if (_current.HasContent && _last.Paragraph.Depth != depth)
                CompleteParagraph(_last, force: false);
            EnsureTableDepth(depth);
            CompleteParagraph(state with { Paragraph = state.Paragraph with { Depth = depth } }, force: false);
            var table = _tableStack[^1];
            if (table.Cells.Count >= 63) throw Invalid("表格列数");
            if (table.Paragraphs.Count == 0) table.Paragraphs.Add(EmptyParagraph());
            table.Cells.Add(new(PendingCellId(table), table.Paragraphs.ToImmutableArray()));
            table.Paragraphs.Clear();
            table.PendingCellId = null;
        }

        private void FinishRow(int depth)
        {
            EnsureTableDepth(depth);
            var table = _tableStack[^1];
            var definition = table.Definition ?? throw Invalid("表格行属性");
            if (table.Cells.Count == 0 || definition.Cells.Count != table.Cells.Count || table.Rows.Count >= 12_000)
                throw Invalid("表格行与边界数量");
            var id = _identities.Get($"table:{table.Index}:row:{table.Rows.Count}");
            table.Rows.Add(new(id, definition, table.Cells.ToImmutableArray()));
            table.Cells.Clear();
            table.Definition = null;
            if (definition.Last) CloseTables(depth - 1);
        }

        private TextTable BuildTable(TableContent source)
        {
            var boundaries = new SortedSet<int> { 0 };
            foreach (var row in source.Rows)
            {
                foreach (var cell in row.Definition.Cells) boundaries.Add(cell.Right);
                if (boundaries.Count > 64) throw Invalid("表格列数");
            }
            var grid = boundaries.ToArray();
            var widths = grid.Zip(grid.Skip(1), (start, end) => Points(end - start)).ToImmutableArray();
            if (widths.Any(width => width is < 1 or > 14_400)) throw Invalid("表格列宽");
            var rows = ImmutableArray.CreateBuilder<TextTableRow>(source.Rows.Count);
            var merges = ImmutableArray.CreateBuilder<CellRange>();
            var continuing = new Dictionary<(int Left, int Right), CellRange>();
            foreach (var row in source.Rows)
            {
                token.ThrowIfCancellationRequested();
                var definition = row.Definition;
                var cells = ImmutableArray.CreateBuilder<TextTableCell>();
                var next = new Dictionary<(int, int), CellRange>();
                int left = 0;
                MergePart horizontal = MergePart.None;
                for (int i = 0; i < row.Cells.Length; i++)
                {
                    var properties = definition.Cells[i];
                    int right = (i == row.Cells.Length - 1 ? grid.Length - 1 : Array.BinarySearch(grid, properties.Right)) - 1;
                    if (right < left) throw Invalid("表格单元格边界");
                    if (i == row.Cells.Length - 1 && properties.Right != grid[^1])
                        Loss("RTF-TABLE-WIDTH", "表格", "同一表格中较短的行向最右列对齐。");
                    var content = row.Cells[i];
                    var cell = content with
                    {
                        ColumnSpan = right - left + 1, Fill = properties.Fill, Margins = properties.Margins,
                        VerticalAlignment = properties.Alignment, Borders = properties.Borders, PreferredWidth = properties.PreferredWidth
                    };
                    if (properties.Horizontal == MergePart.Continue && horizontal != MergePart.None && cells.Count != 0 &&
                        !_nestedCells.Contains(content.Id) && Blank(content) && properties.Vertical == MergePart.None)
                    {
                        cells[^1] = cells[^1] with { ColumnSpan = cells[^1].ColumnSpan + cell.ColumnSpan };
                        left = right + 1;
                        continue;
                    }
                    if (properties.Horizontal == MergePart.Continue)
                        Loss("RTF-TABLE-MERGE", "表格", "无法合并的单元格保留原有可编辑内容。");
                    horizontal = properties.Vertical == MergePart.None ? properties.Horizontal : MergePart.None;
                    int position = rows.Count;
                    var span = (left, right);
                    var range = new CellRange(new(position, left), new(position, right));
                    if (properties.Vertical == MergePart.Start)
                        next[span] = range;
                    else if (properties.Vertical == MergePart.Continue)
                    {
                        if (continuing.Remove(span, out var prior) && Blank(content) && !_nestedCells.Contains(content.Id))
                            next[span] = new(prior.Start, range.End);
                        else
                        {
                            if (prior.Top < prior.Bottom) merges.Add(prior);
                            Loss("RTF-TABLE-MERGE", "表格", "无法合并的单元格保留原有可编辑内容。");
                        }
                    }
                    cells.Add(cell);
                    left = right + 1;
                }
                CollectMerges(continuing);
                continuing = next;
                rows.Add(new(row.Id, cells.ToImmutable(), definition.Header)
                {
                    KeepTogether = definition.Keep, CellMargins = definition.Margins, Borders = definition.Borders
                });
            }
            CollectMerges(continuing);
            var first = source.Rows[0].Definition;
            return new TextTable(source.Id, source.Anchor, widths, rows.MoveToImmutable())
            {
                ParentCellId = source.ParentCell, VerticalMerges = merges.ToImmutable(),
                Layout = first.AutoFit ? TextTableLayout.AutoFit : TextTableLayout.Fixed, PreferredWidth = first.PreferredWidth
            };

            void CollectMerges(Dictionary<(int, int), CellRange> open)
            {
                foreach (var range in open.Values)
                    if (range.Top != range.Bottom) merges.Add(range);
            }

            bool Blank(TextTableCell cell) => !TextTableGrid.HasContent(cell) &&
                !cell.Paragraphs.Any(paragraph => _bookmarkParagraphIds.Contains(paragraph.Id));
        }

        private sealed class TableContent(int index, Guid id, Guid? parentCell, Guid? anchor)
        {
            internal int Index { get; } = index;
            internal Guid Id { get; } = id;
            internal Guid? ParentCell { get; } = parentCell;
            internal Guid? Anchor { get; } = anchor;
            internal Guid? PendingCellId { get; set; }
            internal RowDefinition? Definition { get; set; }
            internal List<TextTableCell> Cells { get; } = [];
            internal List<TextParagraph> Paragraphs { get; } = [];
            internal List<CompletedRow> Rows { get; } = [];
        }
    }

    private sealed record CompletedRow(Guid Id, RowDefinition Definition, ImmutableArray<TextTableCell> Cells);

    private enum MergePart { None, Start, Continue }

    private sealed class CellDefinition
    {
        internal int Right { get; set; }
        internal MergePart Horizontal { get; set; }
        internal MergePart Vertical { get; set; }
        internal TextTableVerticalAlignment Alignment { get; set; }
        internal string? Fill { get; set; }
        internal TextTableMargins? Margins { get; set; }
        internal TextTableBorders? Borders { get; set; }
        internal int? WidthKind { get; set; }
        internal int? Width { get; set; }
        internal TextTablePreferredWidth? PreferredWidth => TableWidth(WidthKind, Width);
    }

    private sealed class RowDefinition
    {
        private CellDefinition _cell = new();
        private int _left;
        private int? _widthKind, _width;
        private TextTableBorderEdges _edge;
        private bool _cellEdge;
        private TextTableBorder _border = new();
        internal List<CellDefinition> Cells { get; } = [];
        internal TextTableMargins? Margins { get; private set; }
        internal TextTableBorders? Borders { get; private set; }
        internal bool Header { get; private set; }
        internal bool? Keep { get; private set; }
        internal bool Last { get; private set; }
        internal bool AutoFit { get; private set; }
        internal TextTablePreferredWidth? PreferredWidth => TableWidth(_widthKind, _width);

        internal bool Read(Token item, Func<int?, string?> color)
        {
            string? word = item.Word;
            switch (word)
            {
                case "lastrow": Last = Enabled(item); return true;
                case "trhdr": Header = Enabled(item); return true;
                case "trkeep": Keep = Enabled(item); return true;
                case "trautofit": AutoFit = Enabled(item); return true;
                case "trleft": _left = item.Number ?? 0; return true;
                case "trftsWidth": _widthKind = item.Number; return true;
                case "trwWidth": _width = item.Number; return true;
                case "clftsWidth": _cell.WidthKind = item.Number; return true;
                case "clwWidth": _cell.Width = item.Number; return true;
                case "clmgf": _cell.Horizontal = MergePart.Start; return true;
                case "clmrg": _cell.Horizontal = MergePart.Continue; return true;
                case "clvmgf": _cell.Vertical = MergePart.Start; return true;
                case "clvmrg": _cell.Vertical = MergePart.Continue; return true;
                case "clvertalc": _cell.Alignment = TextTableVerticalAlignment.Center; return true;
                case "clvertalb": _cell.Alignment = TextTableVerticalAlignment.Bottom; return true;
                case "clvertalt": _cell.Alignment = TextTableVerticalAlignment.Top; return true;
                case "clcbpat": _cell.Fill = color(item.Number); return true;
                case "trpaddl" or "trpaddt" or "trpaddr" or "trpaddb":
                    Margins = Margin(Margins, word[^1], item.Number); return true;
                case "clpadl" or "clpadt" or "clpadr" or "clpadb":
                    _cell.Margins = Margin(_cell.Margins, word[^1], item.Number); return true;
                case "cellx":
                    long right = (long)(item.Number ?? _left) - _left;
                    if (Cells.Count >= 63 || right <= (Cells.LastOrDefault()?.Right ?? 0) || right > 18_144_000)
                        throw Invalid("表格单元格边界");
                    _cell.Right = (int)right;
                    Cells.Add(_cell);
                    _cell = new();
                    _edge = TextTableBorderEdges.None;
                    return true;
            }
            if (word is null) return false;
            var (edge, isCell) = BorderEdge(word);
            if (edge != TextTableBorderEdges.None)
            {
                (_edge, _cellEdge, _border) = (edge, isCell, new());
                return true;
            }
            if (_edge == TextTableBorderEdges.None) return false;
            if (word == "brdrtbl") return true;
            if (FromBorderCode(word) is { } style)
                _border = _border with { Style = style };
            else if (word == "brdrw")
                _border = _border with { Size = Math.Clamp((int)Math.Round(Points(item.Number ?? 10) * 8), 2, 96) };
            else if (word == "brdrcf") _border = _border with { Color = color(item.Number) };
            else return false;
            if (_cellEdge) _cell.Borders = (_cell.Borders ?? new()).With(_edge, _border);
            else Borders = (Borders ?? new()).With(_edge, _border);
            return true;
        }

        private static TextTableMargins? Margin(TextTableMargins? margins, char side, int? twips)
        {
            if (twips is not (>= 0 and <= 288_000)) return margins;
            var prior = margins ?? new();
            double points = Points(twips.Value);
            return side switch
            {
                'l' => prior with { Left = points }, 't' => prior with { Top = points },
                'r' => prior with { Right = points }, _ => prior with { Bottom = points }
            };
        }
    }

    private static TextTablePreferredWidth? TableWidth(int? kind, int? value) => (kind, value) switch
    {
        (2, >= 0 and <= 32767) => new(TextTableWidthUnit.Percent, value.Value / 50d),
        (3, >= 0 and <= 18_144_000) => new(TextTableWidthUnit.Points, Points(value.Value)),
        (0, _) => new(TextTableWidthUnit.None),
        _ => null
    };

    private static (TextTableBorderEdges Edge, bool Cell) BorderEdge(string word)
    {
        bool cell = word.StartsWith("clbrdr", StringComparison.Ordinal);
        if (!cell && !word.StartsWith("trbrdr", StringComparison.Ordinal)) return default;
        var edge = word.AsSpan(6) switch
        {
            "t" => TextTableBorderEdges.Top, "l" => TextTableBorderEdges.Left,
            "b" => TextTableBorderEdges.Bottom, "r" => TextTableBorderEdges.Right,
            "h" when !cell => TextTableBorderEdges.InsideHorizontal, "v" when !cell => TextTableBorderEdges.InsideVertical,
            "dgl" when cell => TextTableBorderEdges.DiagonalDown, "dgr" when cell => TextTableBorderEdges.DiagonalUp,
            _ => TextTableBorderEdges.None
        };
        return (edge, cell);
    }

    private static TextTableBorderStyle? FromBorderCode(string word) => word switch
    {
        "brdrnil" => TextTableBorderStyle.Nil, "brdrnone" => TextTableBorderStyle.None,
        "brdrs" => TextTableBorderStyle.Single, "brdrth" => TextTableBorderStyle.Thick,
        "brdrdb" => TextTableBorderStyle.Double, "brdrdot" => TextTableBorderStyle.Dotted,
        "brdrdash" => TextTableBorderStyle.Dashed, "brdrdashd" => TextTableBorderStyle.DotDash,
        "brdrdashdd" => TextTableBorderStyle.DotDotDash, "brdrtriple" => TextTableBorderStyle.Triple,
        "brdrwavy" => TextTableBorderStyle.Wave, "brdrwavydb" => TextTableBorderStyle.DoubleWave,
        "brdrdashsm" => TextTableBorderStyle.DashSmallGap, "brdrdashdotstr" => TextTableBorderStyle.DashDotStroked,
        "brdremboss" => TextTableBorderStyle.ThreeDEmboss, "brdrengrave" => TextTableBorderStyle.ThreeDEngrave,
        "brdroutset" => TextTableBorderStyle.Outset, "brdrinset" => TextTableBorderStyle.Inset,
        "brdrtnthsg" => TextTableBorderStyle.ThinThickSmallGap, "brdrthtnsg" => TextTableBorderStyle.ThickThinSmallGap,
        "brdrtnthtnsg" => TextTableBorderStyle.ThinThickThinSmallGap, "brdrtnthmg" => TextTableBorderStyle.ThinThickMediumGap,
        "brdrthtnmg" => TextTableBorderStyle.ThickThinMediumGap, "brdrtnthtnmg" => TextTableBorderStyle.ThinThickThinMediumGap,
        "brdrtnthlg" => TextTableBorderStyle.ThinThickLargeGap, "brdrthtnlg" => TextTableBorderStyle.ThickThinLargeGap,
        "brdrtnthtnlg" => TextTableBorderStyle.ThinThickThinLargeGap, _ => null
    };
}
