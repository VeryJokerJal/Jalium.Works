using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum SlideCellAnchor { Top, Center, Bottom }
public enum SlideCellDirection { Horizontal, Vertical, VerticalReversed }

public sealed record SlideTableBorder(string Color, double Width = 1);

public sealed record SlideTableBorders(
    SlideTableBorder? Left = null, SlideTableBorder? Right = null,
    SlideTableBorder? Top = null, SlideTableBorder? Bottom = null)
{
    public static SlideTableBorders Uniform(string color, double width = 1)
    {
        var edge = new SlideTableBorder(color, width);
        return new(edge, edge, edge, edge);
    }
}

public sealed record SlideTableMargins(double Left = 7.2, double Top = 3.6, double Right = 7.2, double Bottom = 3.6);

public sealed record SlideTableCell(
    string Text = "", string? Fill = null, string Color = "#172A24", double PointSize = 16,
    bool Bold = false, bool Italic = false, string? Font = null,
    ParagraphAlignment Alignment = ParagraphAlignment.Left, SlideCellAnchor Anchor = SlideCellAnchor.Top,
    SlideCellDirection Direction = SlideCellDirection.Horizontal, SlideTableBorders? Borders = null,
    SlideTableMargins? Margins = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideRichText? RichText { get; init; }

    /// <summary>Updates a cell's paragraphs and keeps its text projection in sync.</summary>
    public SlideTableCell WithRichText(SlideRichText content)
    {
        ArgumentNullException.ThrowIfNull(content);
        content.Validate();
        if (content.EquationCount > 0)
            throw new InvalidDataException("幻灯片表格单元格不支持行内公式。");
        return this with { Text = content.PlainText, RichText = content };
    }

    /// <summary>Edits the text projection while retaining formatting in the edited paragraphs.</summary>
    public SlideTableCell WithText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        text = text.ReplaceLineEndings("\n");
        if (text == Text) return this;
        if (RichText is not { } content || text.Length == 0) return this with { Text = text, RichText = null };

        var paragraphs = content.Paragraphs;
        int first = 0, last = paragraphs.Length - 1, start = 0, end = text.Length;
        while (first < last)
        {
            string prefix = paragraphs[first].PlainText;
            if (end - start <= prefix.Length || text[start + prefix.Length] != '\n' ||
                !text.AsSpan(start, prefix.Length).SequenceEqual(prefix)) break;
            first++;
            start += prefix.Length + 1;
        }
        while (last > first)
        {
            string suffix = paragraphs[last].PlainText;
            if (end - start <= suffix.Length || text[end - suffix.Length - 1] != '\n' ||
                !text.AsSpan(end - suffix.Length, suffix.Length).SequenceEqual(suffix)) break;
            last--;
            end -= suffix.Length + 1;
        }

        string replacement = text[start..end];
        if (first == last)
            return WithRichText(new(paragraphs.SetItem(first, paragraphs[first].EditText(replacement))));

        // A plain-text replacement can span paragraphs. Keep their paragraph styles in order.
        var lines = replacement.Split('\n');
        var changed = lines.Select((line, index) => paragraphs[Math.Min(first + index, last)].EditText(line));
        return WithRichText(new(paragraphs.Take(first).Concat(changed).Concat(paragraphs.Skip(last + 1)).ToImmutableArray()));
    }

    internal SlideRunStyle DefaultRunStyle => new(PointSize, Color, Bold, Italic, LatinFont: Font is { Length: > 0 and <= 127 } ? Font : null);

    internal SlideTableCell WithImportedText(SlideRichText text)
    {
        var first = text.Paragraphs[0];
        var defaults = DefaultRunStyle;
        var style = EffectiveStyle(first.Runs.FirstOrDefault()?.Style);
        var alignment = first.Alignment ?? Alignment;
        var plainParagraph = SlideRichParagraph.FromPlainText("") with { Runs = [] };
        if (text.Paragraphs.All(paragraph => (paragraph with { Runs = [], Alignment = null }) == plainParagraph &&
            (paragraph.Alignment ?? Alignment) == alignment && paragraph.Runs.All(run => run.Equation is null &&
                !run.Text.Contains('\n') && EffectiveStyle(run.Style) == style)) &&
            !style.Underline && style.EastAsianFont is null && style.Theme is null)
            return this with
            {
                Text = text.PlainText, PointSize = style.PointSize ?? PointSize, Color = style.Color ?? Color,
                Bold = style.Bold ?? Bold, Italic = style.Italic, Font = style.LatinFont ?? Font, Alignment = alignment
            };
        return WithRichText(text);

        SlideRunStyle EffectiveStyle(SlideRunStyle? run) => run is null ? defaults : run with
        {
            PointSize = run.PointSize ?? PointSize, Color = run.Color ?? Color, Bold = run.Bold ?? Bold, LatinFont = run.LatinFont ?? defaults.LatinFont
        };
    }

    internal SlideTextBox TextBox(SlideTableMargins margins) => new(margins.Left, margins.Top, margins.Right, margins.Bottom,
        Anchor: Anchor switch { SlideCellAnchor.Center => SlideTextAnchor.Center, SlideCellAnchor.Bottom => SlideTextAnchor.Bottom, _ => SlideTextAnchor.Top },
        Fit: SlideTextFit.None, LatinFont: DefaultRunStyle.LatinFont ?? "Segoe UI", EastAsianFont: DefaultRunStyle.LatinFont);

    internal SlideObject TextObject(Guid id, LogicalBounds bounds, SlideTextBox box) =>
        new(id, SlideObjectKind.Text, bounds, Text, Color: Color, PointSize: PointSize, Bold: Bold, Alignment: Alignment)
        { TextBox = box, RichText = RichText };
}

public sealed record SlideTableRow(double Height, ImmutableArray<SlideTableCell> Cells);

/// <summary>An inclusive rectangular range of zero-based table coordinates.</summary>
public readonly record struct SlideTableRange(int Top, int Left, int Bottom, int Right)
{
    public bool Contains(int row, int column) => row >= Top && row <= Bottom && column >= Left && column <= Right;

    public bool Intersects(SlideTableRange other)
        => Top <= other.Bottom && Bottom >= other.Top && Left <= other.Right && Right >= other.Left;
}

public sealed record PositionedSlideTableCell(SlideTableRange Range, SlideTableCell Cell, LogicalBounds Bounds)
{
    /// <summary>Horizontal text layout area before applying the cell's text rotation.</summary>
    public LogicalBounds TextBounds
    {
        get
        {
            var margins = Cell.Margins ?? new SlideTableMargins();
            bool vertical = Cell.Direction != SlideCellDirection.Horizontal;
            double width = (vertical ? Bounds.Height : Bounds.Width) - margins.Left - margins.Right;
            double height = (vertical ? Bounds.Width : Bounds.Height) - margins.Top - margins.Bottom;
            double x = Bounds.X + (vertical ? (Bounds.Width - Bounds.Height) / 2 : 0) + margins.Left;
            double y = Bounds.Y + (vertical ? (Bounds.Height - Bounds.Width) / 2 : 0) + margins.Top;
            return new(x, y, Math.Max(0, width), Math.Max(0, height));
        }
    }

    internal SlideObject RichTextObject() => Cell.TextObject(Guid.Empty, TextBounds, Cell.TextBox(new(0, 0, 0, 0)));

    public double TextRotation => Cell.Direction switch
    {
        SlideCellDirection.Vertical => 90,
        SlideCellDirection.VerticalReversed => -90,
        _ => 0
    };
}

public sealed record SlideTable(ImmutableArray<double> ColumnWidths, ImmutableArray<SlideTableRow> Rows)
{
    public const int MaximumRows = 100;
    public const int MaximumColumns = 100;
    internal const int MaximumDocumentCells = 200_000;
    private const double MaximumExtent = 14_400;

    public ImmutableArray<SlideTableRange> Merges { get; init; } = [];
    [JsonIgnore] public int RowCount => Rows.Length;
    [JsonIgnore] public int ColumnCount => ColumnWidths.Length;
    [JsonIgnore] public double Width => ColumnWidths.Sum();
    [JsonIgnore] public double Height => Rows.Sum(row => row.Height);

    public static SlideTable Create(int rows, int columns, double width, double height)
    {
        if (rows is < 1 or > MaximumRows || columns is < 1 or > MaximumColumns || !Size(width) || !Size(height))
            throw new ArgumentOutOfRangeException(nameof(rows), "表格行列数或尺寸超出支持范围。");
        var borders = SlideTableBorders.Uniform("#D4DFD7", .75);
        var table = new SlideTable(
            Enumerable.Repeat(width / columns, columns).ToImmutableArray(),
            Enumerable.Range(0, rows).Select(row =>
            {
                var cell = new SlideTableCell(Fill: row == 0 ? "#E0EDE1" : row % 2 == 0 ? "#F4F8F4" : "#FFFFFF",
                    Bold: row == 0, Anchor: SlideCellAnchor.Center, Borders: borders);
                return new SlideTableRow(height / rows, Enumerable.Repeat(cell, columns).ToImmutableArray());
            }).ToImmutableArray());
        table.Validate();
        return table;
    }

    public SlideTableRange ResolveCell(int row, int column)
    {
        CheckAddress(row, column);
        foreach (var merge in Merges)
            if (merge.Contains(row, column))
                return merge;
        return new(row, column, row, column);
    }

    public SlideTable WithCell(int row, int column, SlideTableCell value)
    {
        var target = ResolveCell(row, column);
        var original = Rows[target.Top].Cells[target.Left];
        if (value is { RichText: { } rich } && ReferenceEquals(rich, original.RichText) && value.Text != original.Text)
        {
            // The positional Text property remains usable by callers that update a cell with a record copy.
            var edited = original.WithText(value.Text);
            value = value with { Text = edited.Text, RichText = edited.RichText };
        }
        ValidateCell(value);
        return ReplaceCell(target.Top, target.Left, value);
    }

    public SlideTable WithRowHeight(int row, double height)
    {
        CheckAddress(row, 0);
        return Checked(this with { Rows = Rows.SetItem(row, Rows[row] with { Height = height }) });
    }

    public SlideTable WithColumnWidth(int column, double width)
    {
        CheckAddress(0, column);
        return Checked(this with { ColumnWidths = ColumnWidths.SetItem(column, width) });
    }

    public SlideTable InsertRow(int index, double height) => ChangeAxis(index, columns: false, height);
    public SlideTable InsertColumn(int index, double width) => ChangeAxis(index, columns: true, width);
    public SlideTable RemoveRow(int index) => ChangeAxis(index, columns: false, null);
    public SlideTable RemoveColumn(int index) => ChangeAxis(index, columns: true, null);

    public SlideTable Merge(SlideTableRange range)
    {
        CheckRange(range);
        if (Merges.Contains(range))
            return this;
        if (Merges.Any(merge => merge.Intersects(range)))
            throw new InvalidDataException("所选区域与现有合并单元格重叠。");
        for (int row = range.Top; row <= range.Bottom; row++)
            for (int column = range.Left; column <= range.Right; column++)
                if ((row != range.Top || column != range.Left) && Rows[row].Cells[column].Text.Length > 0)
                    throw new InvalidDataException("合并前请将其他单元格的文字移到左上角。");
        return this with { Merges = Merges.Add(range) };
    }

    public SlideTable Split(int row, int column)
    {
        var range = ResolveCell(row, column);
        return range.Top == range.Bottom && range.Left == range.Right ? this : this with { Merges = Merges.Remove(range) };
    }

    public IEnumerable<PositionedSlideTableCell> Layout(LogicalBounds bounds)
    {
        var x = Positions(ColumnWidths, bounds.X, bounds.Width);
        var y = Positions(Rows.Select(row => row.Height), bounds.Y, bounds.Height);
        var groups = MergeMap();
        for (int row = 0; row < RowCount; row++)
            for (int column = 0; column < ColumnCount; column++)
            {
                var range = groups[row, column] ?? new(row, column, row, column);
                if (row == range.Top && column == range.Left)
                    yield return new(range, Rows[row].Cells[column],
                        new(x[column], y[row], x[range.Right + 1] - x[column], y[range.Bottom + 1] - y[row]));
            }

        static double[] Positions(IEnumerable<double> edges, double start, double extent)
        {
            var sizes = edges.ToArray();
            var points = new double[sizes.Length + 1];
            double scale = extent / sizes.Sum();
            points[0] = start;
            for (int i = 0; i < sizes.Length; i++)
                points[i + 1] = points[i] + sizes[i] * scale;
            points[^1] = start + extent;
            return points;
        }
    }

    internal void Validate()
    {
        if (ColumnWidths.IsDefaultOrEmpty || ColumnWidths.Length > MaximumColumns || ColumnWidths.Any(width => !Size(width)) ||
            Rows.IsDefaultOrEmpty || Rows.Length > MaximumRows || Rows.Any(row => row is null || !Size(row.Height) ||
                row.Cells.IsDefault || row.Cells.Length != ColumnWidths.Length) || !Size(Width) || !Size(Height) ||
            Merges.IsDefault || Merges.Length > (long)RowCount * ColumnCount / 2)
            throw new InvalidDataException("幻灯片表格的结构或尺寸无效。");
        var groups = MergeMap(validate: true);
        for (int row = 0; row < RowCount; row++)
            for (int column = 0; column < ColumnCount; column++)
            {
                var cell = Rows[row].Cells[column];
                ValidateCell(cell);
                if (groups[row, column] is { } merge && (row != merge.Top || column != merge.Left) && cell.Text.Length > 0)
                    throw new InvalidDataException("合并区域不能隐藏单元格文字。");
            }
    }

    internal SlideTableRange?[,] MergeMap(bool validate = false)
    {
        var groups = new SlideTableRange?[RowCount, ColumnCount];
        foreach (var range in Merges)
        {
            if (validate)
                CheckRange(range);
            for (int row = range.Top; row <= range.Bottom; row++)
                for (int column = range.Left; column <= range.Right; column++)
                {
                    if (validate && groups[row, column] is not null)
                        throw new InvalidDataException("幻灯片表格的合并区域不能重叠。");
                    groups[row, column] = range;
                }
        }
        return groups;
    }

    private SlideTable ChangeAxis(int index, bool columns, double? size)
    {
        int count = columns ? ColumnCount : RowCount;
        int maximum = columns ? MaximumColumns : MaximumRows;
        bool insert = size is not null;
        if (index < 0 || (insert ? index > count || count >= maximum || !Size(size!.Value) : index >= count || count <= 1))
            throw new InvalidDataException("不能在该位置改变表格行列。");
        int neighbor = Math.Min(index, count - 1);
        var changed = columns
            ? this with
            {
                ColumnWidths = size is { } width ? ColumnWidths.Insert(index, width) : ColumnWidths.RemoveAt(index),
                Rows = Rows.Select(row => row with
                {
                    Cells = insert ? row.Cells.Insert(index, row.Cells[neighbor] with { Text = "", RichText = null }) : row.Cells.RemoveAt(index)
                }).ToImmutableArray()
            }
            : this with
            {
                Rows = size is { } height ? Rows.Insert(index, new(height, Rows[neighbor].Cells.Select(cell => cell with { Text = "", RichText = null }).ToImmutableArray()))
                    : Rows.RemoveAt(index)
            };
        var merges = ImmutableArray.CreateBuilder<SlideTableRange>(Merges.Length);
        foreach (var range in Merges)
        {
            int start = columns ? range.Left : range.Top;
            int end = columns ? range.Right : range.Bottom;
            int first = start + (insert && index <= start ? 1 : !insert && index < start ? -1 : 0);
            int last = end + (index <= end ? insert ? 1 : -1 : 0);
            if (first > last)
                continue;
            var shifted = columns ? range with { Left = first, Right = last } : range with { Top = first, Bottom = last };
            if (!insert && index == start)
                changed = changed.ReplaceCell(shifted.Top, shifted.Left, Rows[range.Top].Cells[range.Left]);
            if (shifted.Top != shifted.Bottom || shifted.Left != shifted.Right)
                merges.Add(shifted);
        }
        return Checked(changed with { Merges = merges.ToImmutable() });
    }

    private SlideTable ReplaceCell(int row, int column, SlideTableCell value)
        => Rows[row].Cells[column] == value ? this
            : this with { Rows = Rows.SetItem(row, Rows[row] with { Cells = Rows[row].Cells.SetItem(column, value) }) };

    private void CheckAddress(int row, int column)
    {
        if (row < 0 || row >= RowCount || column < 0 || column >= ColumnCount)
            throw new InvalidDataException("表格单元格超出范围。");
    }

    private void CheckRange(SlideTableRange range)
    {
        CheckAddress(range.Top, range.Left);
        CheckAddress(range.Bottom, range.Right);
        if (range.Top > range.Bottom || range.Left > range.Right || (range.Top == range.Bottom && range.Left == range.Right))
            throw new InvalidDataException("请选择至少两个相邻的表格单元格。");
    }

    private static SlideTable Checked(SlideTable value)
    {
        value.Validate();
        return value;
    }

    private static bool Size(double value) => double.IsFinite(value) && value is > 0 and <= MaximumExtent;
    private static bool Color(string? value) => value is { Length: 7 } && value[0] == '#' && value.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;
    private static bool Margin(double value) => double.IsFinite(value) && value is >= 0 and <= 1000;
    private static bool Border(SlideTableBorder? value) => value is null || (Color(value.Color) && double.IsFinite(value.Width) && value.Width is > 0 and <= 100);

    private static void ValidateCell(SlideTableCell? cell)
    {
        if (cell?.Text is null || cell.Text.Length > 65_535 || !Color(cell.Color) || (cell.Fill is not null && !Color(cell.Fill))
            || !double.IsFinite(cell.PointSize) || cell.PointSize is < 1 or > 400 || cell.Font is { Length: > 180 }
            || !Enum.IsDefined(cell.Alignment) || !Enum.IsDefined(cell.Anchor) || !Enum.IsDefined(cell.Direction)
            || cell.Borders is { } edges && !(Border(edges.Left) && Border(edges.Right) && Border(edges.Top) && Border(edges.Bottom))
            || cell.Margins is { } padding && !(Margin(padding.Left) && Margin(padding.Top) && Margin(padding.Right) && Margin(padding.Bottom)))
            throw new InvalidDataException("表格单元格内容或样式无效。");
        if (cell.RichText is { } rich)
        {
            rich.Validate();
            if (rich.PlainText != cell.Text || rich.EquationCount > 0)
                throw new InvalidDataException("表格单元格的富文本与文字不一致，或含有行内公式。");
        }
    }
}

public sealed record SetSlideTable(Guid SlideId, Guid ObjectId, SlideTable Table, bool ResizeWithTable = true) : DocumentEdit
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<RasterAsset> AddAssets { get; init; }

    public override ImmutableArray<Guid> Targets => [SlideId, ObjectId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not PresentationDocument deck)
            throw new InvalidOperationException("当前文档不是演示文稿。");
        int slideIndex = DocumentValidation.IndexOf(deck.Slides, slide => slide.Id == SlideId);
        if (slideIndex < 0)
            throw new InvalidDataException("找不到幻灯片。");
        var slide = deck.Slides[slideIndex];
        int objectIndex = DocumentValidation.IndexOf(slide.Objects, item => item.Id == ObjectId);
        if (objectIndex < 0 || slide.Objects[objectIndex].Table is not { } before || Table is null)
            throw new InvalidDataException("找不到幻灯片表格。");
        if (Table == before)
            return deck;
        Table.Validate();
        var item = slide.Objects[objectIndex];
        var bounds = ResizeWithTable ? item.Bounds with
        {
            Width = item.Bounds.Width * Table.Width / before.Width,
            Height = item.Bounds.Height * Table.Height / before.Height
        } : item.Bounds;
        var updated = slide with { Objects = slide.Objects.SetItem(objectIndex, item with { Table = Table, Bounds = bounds }) };
        return new SetSlides(deck.Slides.SetItem(slideIndex, updated), AddAssets).Apply(deck);
    }
}
