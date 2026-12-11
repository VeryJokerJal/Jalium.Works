using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    private TextBox? _tableTextBox;
    private SlideTableRange? _tableSelection, _tableAnchor, _tableFocus;

    private Guid? _tableCellObject;

    private SlideObject? TableForCopy
    {
        get
        {
            if (_selection.Count == 1) return SelectedObject is { Table: not null } table ? table : null;
            return _selection.IsEmpty && CurrentSlide is { } slide &&
                _tools.Layout.FocusedLocation(slide) is { Parent: not null, IsVisible: true, Source: { Table: not null } child }
                    ? child : null;
        }
    }

    private bool TryCopyTable(bool wholeSelection = false)
    {
        if (TableForCopy is not { Table: { } table } item || CurrentSlide is not { } slide || Session is not { } session)
            return false;
        if (wholeSelection && _tableCellObject == item.Id &&
            _tableSelection != new SlideTableRange(0, 0, table.RowCount - 1, table.ColumnCount - 1))
            return false;

        if (!TryCommitInput() || !ReferenceEquals(Session, session) || CurrentSlide?.Id != slide.Id ||
            TableForCopy?.Id != item.Id || session.Snapshot.Document is not PresentationDocument document)
            return true;
        try
        {
            var copied = PowerPointSdk.CopyTable(document, slide.Id, item.Id);
            WorksClipboardHost.CopyTable(copied);
            string status = $"已复制幻灯片表格 · {copied.Rows.Length:N0} 行 × {copied.ColumnWidths.Length:N0} 列";
            SetStatus(status);
            if (!copied.Notices.IsDefaultOrEmpty)
            {
                string additional = copied.Notices.Length > 1 ? $" 另有 {copied.Notices.Length - 1} 项转换说明。" : "";
                Report?.Invoke($"{status}。{copied.Notices[0].Message}{additional}");
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            SetStatus(error.Message);
            Report?.Invoke(error.Message);
        }
        return true;
    }

    private void NormalizeTablePosition()
    {
        if (_selection.Count != 1 || SelectedObject?.Table is not { } table)
        {
            _tableSelection = _tableAnchor = _tableFocus = null;
            _tableCellObject = null;
            return;
        }
        var anchor = Clamp(_tableAnchor);
        var focus = Clamp(_tableFocus);
        _tableAnchor = anchor;
        SetTablePosition(focus, extend: true);

        SlideTableRange Clamp(SlideTableRange? value) => table.ResolveCell(
            Math.Clamp(value?.Top ?? 0, 0, table.RowCount - 1), Math.Clamp(value?.Left ?? 0, 0, table.ColumnCount - 1));
    }

    private void SetTablePosition(SlideTableRange cell, bool extend)
    {
        var anchor = extend ? _tableAnchor ?? cell : cell;
        _tableAnchor = anchor;
        _tableFocus = cell;
        _tableSelection = new(Math.Min(anchor.Top, cell.Top), Math.Min(anchor.Left, cell.Left),
            Math.Max(anchor.Bottom, cell.Bottom), Math.Max(anchor.Right, cell.Right));
    }

    private void GoToTableCell()
    {
        string input = _tools.Table.Address;
        if (!TryCommitInput() || SelectedObject is not { Table: { } table } item)
            return;
        var locations = input.Split(':', 2, StringSplitOptions.TrimEntries);
        if (!Address(locations[0], out var first) || !Address(locations[^1], out var last))
        {
            Report?.Invoke("请输入表格内的单元格或区域，例如 A1 或 A1:B2。");
            return;
        }
        _tableCellObject = item.Id;
        _tableAnchor = table.ResolveCell(first.Row, first.Column);
        SetTablePosition(table.ResolveCell(last.Row, last.Column), extend: true);
        UpdateStage(refreshThumbnails: false);

        bool Address(string address, out CellAddress parsed) => CellAddress.TryParse(address, out parsed)
            && parsed.Row < table.RowCount && parsed.Column < table.ColumnCount;
    }

    private void ClearTableCell(object? sender, EventArgs e) => ModifyTable(static (table, range) =>
        table.WithCell(range.Top, range.Left, table.Rows[range.Top].Cells[range.Left].WithText("")));

    private void ModifyTable(Func<SlideTable, SlideTableRange, SlideTable> change)
    {
        if (!TryCommitInput() || !CanEdit || CurrentSlide is not { } slide || SelectedObject is not { Table: { } table } item
            || _tableSelection is not { } selected)
            return;
        try
        {
            var updated = change(table, selected);
            if (updated != table)
                Execute(new SetSlideTable(slide.Id, item.Id, updated));
        }
        catch (InvalidDataException error) { Report?.Invoke(error.Message); }
    }

    private void ChangeTableAxis(string operation) => ModifyTable((table, cell) => operation switch
    {
        "AddRow" => table.InsertRow(cell.Bottom + 1, table.Rows[cell.Bottom].Height),
        "RemoveRow" => table.RemoveRow(cell.Top),
        "AddColumn" => table.InsertColumn(cell.Right + 1, table.ColumnWidths[cell.Right]),
        "RemoveColumn" => table.RemoveColumn(cell.Left),
        "Merge" => table.Merge(cell),
        "Split" => table.Split(cell.Top, cell.Left),
        _ => table
    });

    private void FormatTableCell(string format) => ModifyTable((table, range) =>
    {
        var position = table.ResolveCell(range.Top, range.Left);
        var cell = table.Rows[position.Top].Cells[position.Left];
        var changed = format switch
        {
            "Left" => cell with { Alignment = ParagraphAlignment.Left },
            "Center" => cell with { Alignment = ParagraphAlignment.Center },
            "Right" => cell with { Alignment = ParagraphAlignment.Right },
            "Justify" => cell with { Alignment = ParagraphAlignment.Justify },
            "Anchor" => cell with { Anchor = (SlideCellAnchor)(((int)cell.Anchor + 1) % 3) },
            "Direction" => cell with { Direction = (SlideCellDirection)(((int)cell.Direction + 1) % 3) },
            "Bold" => cell with { Bold = !cell.Bold },
            "Border" => cell with { Borders = cell.Borders is null ? SlideTableBorders.Uniform("#627868", 1) : null },
            "None" => cell with { Fill = null },
            "Pine" => cell with { Fill = "#24533F", Color = "#FFFFFF" },
            "Sage" => cell with { Fill = "#E0EDE1", Color = "#172A24" },
            "Ivory" => cell with { Fill = "#FBF1E0", Color = "#172A24" },
            _ => cell
        };
        if (cell.RichText is { } rich)
        {
            if (format is "Left" or "Center" or "Right" or "Justify")
                changed = changed.WithRichText(new([.. rich.Paragraphs.Select(paragraph => paragraph with { Alignment = null })]));
            if (format == "Bold")
                changed = changed.WithRichText(new([.. rich.Paragraphs.Select(paragraph => paragraph with
                {
                    Runs = [.. paragraph.Runs.Select(run => run.Style is { Bold: not null } style
                        ? run with { Style = style with { Bold = null } } : run)]
                })]));
        }
        return table.WithCell(position.Top, position.Left, changed);
    });

    private sealed class SlideTableTools : Bindable
    {
        private readonly PowerPointEditor _owner;
        private SlideTable? _table;
        private SlideTableRange _cell, _selection;
        private SlideTableCell? _format;
        private bool _loading;
        private string _address = "", _text = "", _width = "", _height = "";
        private string _originalWidth = "", _originalHeight = "";

        internal SlideTableTools(PowerPointEditor owner)
        {
            _owner = owner;
            GoCommand = new(owner.GoToTableCell, () => _table is not null);
            CopyCommand = new(() => _ = owner.TryCopyTable(), () => owner.TableForCopy is not null);
            ApplyCommand = new(() => owner.ApplyInspector(), () => owner.CanEdit && _table is not null);
            StructureCommand = new(value => { if (value is string action) owner.ChangeTableAxis(action); }, value =>
                owner.CanEdit && _table is { } table && value is string action && action switch
                {
                    "AddRow" => table.RowCount < SlideTable.MaximumRows,
                    "RemoveRow" => table.RowCount > 1,
                    "AddColumn" => table.ColumnCount < SlideTable.MaximumColumns,
                    "RemoveColumn" => table.ColumnCount > 1,
                    "Merge" => _selection.Top != _selection.Bottom || _selection.Left != _selection.Right,
                    "Split" => _cell.Top != _cell.Bottom || _cell.Left != _cell.Right,
                    _ => false
                });
            FormatCommand = new(value => { if (value is string format) owner.FormatTableCell(format); }, _ => owner.CanEdit && _table is not null);
        }

        public WorksCommand GoCommand { get; }
        public WorksCommand CopyCommand { get; }
        public WorksCommand ApplyCommand { get; }
        public WorksCommand StructureCommand { get; }
        public WorksCommand FormatCommand { get; }
        public Visibility Visibility => UiState.Visible(_table is not null);
        public Visibility CopyVisibility => UiState.Visible(_owner.TableForCopy is not null);
        public bool IsReadOnly => !_owner.CanEdit;
        public string Dimensions => _table is { } table ? $"{table.RowCount} 行 · {table.ColumnCount} 列" : "";
        public string Caption => $"单元格 {new CellAddress(_cell.Top, _cell.Left)}";
        public string Address { get => _address; set => Set(ref _address, value); }
        public string Text { get => _text; set => Change(ref _text, value); }
        public string Width { get => _width; set => Change(ref _width, value); }
        public string Height { get => _height; set => Change(ref _height, value); }
        public bool Left => _format?.Alignment == ParagraphAlignment.Left;
        public bool Center => _format?.Alignment == ParagraphAlignment.Center;
        public bool Right => _format?.Alignment == ParagraphAlignment.Right;
        public bool Justified => _format?.Alignment == ParagraphAlignment.Justify;
        public bool Bold => _format?.Bold == true;
        public bool Bordered => _format?.Borders is not null;
        public string Anchor => _format?.Anchor switch { SlideCellAnchor.Center => "垂直居中", SlideCellAnchor.Bottom => "底部对齐", _ => "顶部对齐" };
        public string Direction => _format?.Direction switch { SlideCellDirection.Vertical => "向下旋转", SlideCellDirection.VerticalReversed => "向上旋转", _ => "横排" };
        internal bool Dirty { get; set; }

        internal void Load(SlideObject? shape, SlideTableRange? selected)
        {
            _loading = true;
            _table = shape?.Table;
            if (shape is not null && _table is { } table && selected is { } range)
            {
                _selection = range;
                _cell = table.ResolveCell(range.Top, range.Left);
                _format = table.Rows[_cell.Top].Cells[_cell.Left];
                var first = new CellAddress(range.Top, range.Left);
                var last = new CellAddress(range.Bottom, range.Right);
                Address = new CellRange(first, last).ToString();
                Text = _format.Text;
                Width = _originalWidth = (table.ColumnWidths[_cell.Left] * shape.Bounds.Width / table.Width).ToString("0.##", CultureInfo.CurrentCulture);
                Height = _originalHeight = (table.Rows[_cell.Top].Height * shape.Bounds.Height / table.Height).ToString("0.##", CultureInfo.CurrentCulture);
            }
            else
            {
                _format = null;
                _selection = _cell = default;
                Address = Text = Width = Height = _originalWidth = _originalHeight = "";
            }
            _loading = false;
            Dirty = false;
            Notify(nameof(Visibility)); Notify(nameof(Dimensions)); Notify(nameof(Caption)); Notify(nameof(Left)); Notify(nameof(Center));
            Notify(nameof(Right)); Notify(nameof(Justified)); Notify(nameof(Bold)); Notify(nameof(Bordered)); Notify(nameof(Anchor)); Notify(nameof(Direction));
            Requery();
        }

        internal SlideObject Apply(SlideObject shape, LogicalBounds previousBounds)
        {
            var before = shape.Table!;
            var table = before.WithCell(_cell.Top, _cell.Left, before.Rows[_cell.Top].Cells[_cell.Left].WithText(Text));
            if (Width != _originalWidth)
                table = table.WithColumnWidth(_cell.Left, Size(Width) * before.Width / previousBounds.Width);
            if (Height != _originalHeight)
                table = table.WithRowHeight(_cell.Top, Size(Height) * before.Height / previousBounds.Height);
            return shape with
            {
                Table = table,
                Bounds = shape.Bounds with
                {
                    Width = shape.Bounds.Width * table.Width / before.Width,
                    Height = shape.Bounds.Height * table.Height / before.Height
                }
            };

            static double Size(string input) => InspectorNumber(input, out double size) && size is >= .01 and <= 14_400
                ? size : throw new InvalidDataException("请输入有效的列宽和行高。");
        }

        internal void Requery()
        {
            Notify(nameof(IsReadOnly));
            Notify(nameof(CopyVisibility));
            GoCommand.Requery(); CopyCommand.Requery(); ApplyCommand.Requery(); StructureCommand.Requery(); FormatCommand.Requery();
        }

        private void Change(ref string field, string value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
        {
            if (Set(ref field, value, name) && !_loading)
                Dirty = true;
        }
    }
}
