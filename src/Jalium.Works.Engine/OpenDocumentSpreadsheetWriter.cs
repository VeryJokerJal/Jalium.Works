using System.Collections.Immutable;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentSpreadsheet
{
    internal static byte[] Write(WorkbookDocument workbook, CancellationToken token, XElement? sourceMetadata)
        => new Writer(workbook, token).Write(sourceMetadata);

    private sealed partial class Writer(WorkbookDocument workbook, CancellationToken token)
    {
        private readonly XElement _styles = new(Office + "automatic-styles");
        private readonly XElement _pageStyles = new(Office + "automatic-styles");
        private readonly XElement _masterPages = new(Office + "master-styles");
        private readonly Dictionary<CellStyle, string> _cellFormats = [];
        private readonly Dictionary<string, string> _dataFormats = new(StringComparer.Ordinal);
        private readonly Dictionary<(double? Value, bool Automatic, bool PageBreak), string> _rowFormats = [];
        private readonly Dictionary<(double? Value, bool PageBreak), string> _columnFormats = [];
        private readonly Dictionary<string, Guid> _ids = new(StringComparer.Ordinal);
        private readonly Dictionary<string, OpenDocumentPackage.EmbeddedDocument> _objects = new(StringComparer.Ordinal);
        private readonly WorkbookCalculation _calculation = new(workbook);

        internal byte[] Write(XElement? sourceMetadata)
        {
            _ids.Add("document", workbook.Id);
            var body = new XElement(Office + "spreadsheet", new XElement(Table + "calculation-settings",
                Attribute(Table + "case-sensitive", "false"), Attribute(Table + "search-criteria-must-apply-to-whole-cell", "true"),
                Attribute(Table + "use-wildcards", "true"), Attribute(Table + "use-regular-expressions", "false"),
                Attribute(Table + "automatic-find-labels", "false"),
                new XElement(Table + "null-date", Attribute(Table + "date-value",
                    workbook.DateSystem == WorkbookDateSystem.Excel1904 ? "1904-01-01" : "1899-12-30"))));
            var grids = workbook.Sheets.Where(sheet => !sheet.IsChartSheet).ToArray();
            if (grids.Length == 0)
                throw new NotSupportedException("ODS 至少需要一张普通工作表。");
            int index = 0;
            foreach (var sheet in grids)
            {
                token.ThrowIfCancellationRequested();
                body.Add(Sheet(sheet, index++, hasVisibleGrid: grids.Any(item => item.IsVisible)));
            }
            body.Add(Names(null, grids[0].Name));
            var content = Root(Office + "document-content", _styles, new XElement(Office + "body", body));
            var styleDocument = Root(Office + "document-styles",
                new XElement(Office + "styles", workbook.GridFont is null ? null :
                    new XElement(Style + "default-style", Attribute(Style + "family", "table-cell"),
                        TextStyleProperties(new CellStyle(), workbook))),
                _pageStyles.HasElements ? _pageStyles : null, _masterPages.HasElements ? _masterPages : null);
            var meta = sourceMetadata?.Name == Office + "document-meta" ? sourceMetadata.Element(Office + "meta") : null;
            var metadata = Root(Office + "document-meta", new XElement(Office + "meta",
                meta?.Elements().Where(item => item.Name != Meta + "generator" &&
                    (item.Name != Meta + "user-defined" || Attr(item, Meta + "name") != IdentityName)),
                new XElement(Meta + "generator", "Jalium Works"),
                new XElement(Meta + "user-defined", Attribute(Meta + "name", IdentityName), Attribute(Meta + "value-type", "string"),
                    string.Join('\n', _ids.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Value:N} {pair.Key}")))));
            return OpenDocumentPackage.Write(MediaType, content, styleDocument, metadata,
                ImmutableDictionary<string, (string, ImmutableArray<byte>)>.Empty, token, _objects);
        }

        private XElement Sheet(Worksheet sheet, int index, bool hasVisibleGrid)
        {
            string layoutName = $"Table{index + 1}";
            string? master = null;
            if (sheet.PrintSettings is { } print)
            {
                master = $"Master{index + 1}";
                string page = $"Page{index + 1}";
                _pageStyles.Add(PageLayout(page, print));
                _masterPages.Add(new XElement(Style + "master-page", Attribute(Style + "name", master), Attribute(Style + "page-layout-name", page)));
            }
            _styles.Add(new XElement(Style + "style", Attribute(Style + "name", layoutName), Attribute(Style + "family", "table"),
                Attribute(Style + "master-page-name", master), new XElement(Style + "table-properties",
                    Attribute(Table + "display", sheet.IsVisible || !hasVisibleGrid && index == 0 ? "true" : "false"),
                    Attribute(Style + "writing-mode", sheet.RightToLeft ? "rl-tb" : "lr-tb"))));
            var grid = new WorksheetGridLayout(sheet, null, null, null, ExcelReferenceDigitWidth);
            var objects = new List<XElement>();
            var rows = new SortedDictionary<int, SortedDictionary<int, SheetCell>>();
            foreach (var (address, cell) in sheet.Cells)
                Update(address, entry => entry with { Cell = cell });
            foreach (var (address, note) in sheet.Notes)
                Update(address, entry => entry with { Note = note });
            foreach (var chart in sheet.Charts)
                if (ChartFrame(sheet, chart, grid) is { } frame)
                {
                    if (chart.Anchor.Absolute is not null) objects.Add(frame);
                    else Update(chart.Anchor.From.Cell, entry => entry with { Frames = (entry.Frames ?? []).Append(frame).ToArray() });
                }
            var areas = sheet.PrintSettings?.PrintAreas ?? [];
            string? printRanges = areas.IsEmpty ? null : string.Join(' ', areas.Select(range =>
                WorkbookReferences.WriteOpenRange($"={Absolute(range.Start)}:{Absolute(range.End)}", sheet.Name)));
            return new XElement(Table + "table", XmlId(sheet.Id), Attribute(Table + "name", sheet.Name),
                Attribute(Table + "style-name", layoutName), Attribute(Table + "print-ranges", printRanges),
                objects.Count == 0 ? null : new XElement(Table + "shapes", objects), Columns(sheet), Rows(sheet, rows),
                Names(sheet.Id, sheet.Name));

            void Update(CellAddress address, Func<SheetCell, SheetCell> change)
            {
                if (!rows.TryGetValue(address.Row, out var row)) rows.Add(address.Row, row = []);
                row.TryGetValue(address.Column, out var prior);
                row[address.Column] = change(prior);
            }
        }

        private IEnumerable<XElement> Columns(Worksheet sheet)
        {
            var hidden = sheet.ManuallyHiddenColumns.ToHashSet();
            var breaks = sheet.PrintSettings?.ManualColumnBreaks ?? [];
            var positions = sheet.ColumnWidths.Keys.Concat(hidden).Concat(breaks).Distinct().Order().ToArray();
            int index = 0, cursor = 0;
            while (index < positions.Length)
            {
                int first = positions[index++];
                if (first > cursor) yield return Column(first - cursor, null, false, false);
                double? width = sheet.ColumnWidths.TryGetValue(first, out var stored) ? stored : null;
                bool conceal = hidden.Contains(first);
                bool manualBreak = breaks.BinarySearch(first) >= 0;
                cursor = first + 1;
                while (!manualBreak && index < positions.Length && positions[index] == cursor && breaks.BinarySearch(cursor) < 0 &&
                    (sheet.ColumnWidths.TryGetValue(cursor, out var candidate) ? candidate : (double?)null) == width &&
                    hidden.Contains(cursor) == conceal)
                {
                    index++;
                    cursor++;
                }
                yield return Column(cursor - first, width, conceal, manualBreak);
            }
            if (cursor < CellAddress.ColumnCount)
                yield return Column(CellAddress.ColumnCount - cursor, null, false, false);

            XElement Column(int count, double? width, bool conceal, bool manualBreak) =>
                new(Table + "table-column", Repeated(Table + "number-columns-repeated", count),
                    Attribute(Table + "style-name", width.HasValue || manualBreak ? ColumnFormat(width, manualBreak) : null),
                    Attribute(Table + "visibility", conceal ? "collapse" : null));
        }

        private IEnumerable<XElement> Rows(Worksheet sheet, SortedDictionary<int, SortedDictionary<int, SheetCell>> data)
        {
            var hidden = sheet.ManuallyHiddenRows.ToHashSet();
            var breaks = sheet.PrintSettings?.ManualRowBreaks ?? [];
            var marks = new SortedSet<int> { 0, 1 };
            foreach (int row in data.Keys.Concat(sheet.RowHeights.Keys)
                .Concat(sheet.AutomaticRowHeights?.Keys ?? []).Concat(hidden).Concat(breaks))
            {
                marks.Add(row);
                marks.Add(row + 1);
            }
            if (sheet.DefaultRowHeight is not null) marks.Add(CellAddress.RowCount);
            var starts = sheet.Merges.ToLookup(item => item.Range.Top);
            var ends = sheet.Merges.ToLookup(item => item.Range.Bottom + 1);
            foreach (var item in sheet.Merges)
            {
                marks.Add(item.Range.Top);
                marks.Add(item.Range.Top + 1);
                marks.Add(item.Range.Bottom + 1);
            }
            var active = new SortedDictionary<int, WorksheetMerge>();
            var positions = marks.ToArray();
            for (int index = 0; index < positions.Length - 1; index++)
            {
                token.ThrowIfCancellationRequested();
                int position = positions[index];
                int count = positions[index + 1] - position;
                foreach (var merge in ends[position]) active.Remove(merge.Range.Left);
                foreach (var merge in starts[position]) active.Add(merge.Range.Left, merge);
                bool manual = sheet.RowHeights.TryGetValue(position, out var fixedHeight);
                double? height = manual ? fixedHeight : sheet.AutomaticRowHeights?.GetValueOrDefault(position) is > 0 and var automatic
                    ? automatic : sheet.DefaultRowHeight;
                var cells = data.GetValueOrDefault(position);
                bool manualBreak = breaks.BinarySearch(position) >= 0;
                yield return new XElement(Table + "table-row", Repeated(Table + "number-rows-repeated", count),
                    Attribute(Table + "style-name", height.HasValue || manualBreak ? RowFormat(height, !manual, manualBreak) : null),
                    Attribute(Table + "visibility", hidden.Contains(position) ? "collapse" : null),
                    RowCells(sheet, position, cells, active));
            }
        }

        private IEnumerable<XElement> RowCells(Worksheet sheet, int row, SortedDictionary<int, SheetCell>? data,
            SortedDictionary<int, WorksheetMerge> merges)
        {
            if (data is null && merges.Count == 0)
            {
                yield return new XElement(Table + "table-cell");
                yield break;
            }
            var last = (data?.Keys ?? Enumerable.Empty<int>()).Select(column => column + 1)
                .Concat(merges.Values.Select(item => item.Range.Right + 1)).DefaultIfEmpty(1).Max();
            var points = new SortedSet<int>(data?.Keys ?? Enumerable.Empty<int>()) { 0, last };
            foreach (int index in data?.Keys ?? Enumerable.Empty<int>()) points.Add(index + 1);
            foreach (var item in merges.Values)
            {
                points.Add(item.Range.Left);
                points.Add(item.Range.Left + 1);
                points.Add(item.Range.Right + 1);
            }
            var columns = points.ToArray();
            WorksheetMerge? current = null;
            for (int index = 0; index + 1 < columns.Length; index++)
            {
                int column = columns[index];
                if (current is not null && current.Range.Right < column) current = null;
                if (merges.TryGetValue(column, out var start)) current = start;
                bool owner = current is not null && current.Range.Top == row && current.Range.Left == column;
                var cell = data?.GetValueOrDefault(column) ?? default;
                yield return WriteCell(sheet, new(row, column), cell, owner ? current : null, current is not null && !owner,
                    columns[index + 1] - column);
            }
        }

        private XElement WriteCell(Worksheet sheet, CellAddress address, SheetCell entry, WorksheetMerge? merge, bool covered, int count)
        {
            var original = entry.Cell;
            var style = original?.Style;
            if (style?.NamedStyle is { } name)
                style = WorksheetNamedStyles.Resolve(style, WorksheetNamedStyles.Find(workbook, name.Name));
            var element = new XElement(Table + (covered ? "covered-table-cell" : "table-cell"),
                Repeated(Table + "number-columns-repeated", count), Attribute(Table + "style-name", CellFormat(style)));
            if (merge is not null)
            {
                element.Add(XmlId(merge.Id), Repeated(Table + "number-columns-spanned", merge.Range.Right - merge.Range.Left + 1),
                    Repeated(Table + "number-rows-spanned", merge.Range.Bottom - merge.Range.Top + 1));
            }
            if (covered) return element;
            if (original is not null)
            {
                string? formula = original.IsFormula && !WorksheetRichValueExport.UsesField(original)
                    ? WorkbookReferences.ToOpenFormula(original.Input) : null;
                var value = original.IsFormula ? _calculation.Inspect(sheet.Id, address).DisplayValue : FormulaValue.FromCell(original);
                if (formula is not null) element.SetAttributeValue(Table + "formula", "of:" + SafeText(formula));
                AddValue(element, value, style, original.RichText);
            }
            if (entry.Note is { } note)
            {
                _ids[$"sheet:{SheetIndex(sheet.Id)}:note:{address}"] = note.Id;
                element.Add(new XElement(Office + "annotation", Attribute(Office + "display", note.IsPinned ? "true" : "false"),
                    new XElement(Dc + "creator", note.Author), Paragraph(note.Text)));
            }
            if (entry.Frames is not null) element.Add(entry.Frames);
            return element;
        }

        private void AddValue(XElement element, FormulaValue value, CellStyle? style, WorksheetRichText? rich)
        {
            if (value.Kind == FormulaValueKind.Blank) return;
            string display = value.Display(style, Invariant, workbook.DateSystem);
            switch (value.Kind)
            {
                case FormulaValueKind.Number:
                    var category = style?.NumberFormat ?? CellNumberFormat.General;
                    if (category is CellNumberFormat.Date or CellNumberFormat.DateTime &&
                        DateValue(value.Number, workbook.DateSystem) is { } timestamp)
                        element.Add(Attribute(Office + "value-type", "date"), Attribute(Office + "date-value", timestamp));
                    else if (category == CellNumberFormat.Time && value.Number is >= 0 and <= 1_000_000)
                        element.Add(Attribute(Office + "value-type", "time"),
                            Attribute(Office + "time-value", XmlConvert.ToString(TimeSpan.FromDays(value.Number))));
                    else
                        element.Add(Attribute(Office + "value-type", category == CellNumberFormat.Percent ? "percentage" : "float"),
                            Attribute(Office + "value", Numeric(value.Number)));
                    break;
                case FormulaValueKind.Boolean:
                    element.Add(Attribute(Office + "value-type", "boolean"), Attribute(Office + "boolean-value", value.Number == 0 ? "false" : "true"));
                    break;
                case FormulaValueKind.Text:
                    element.Add(Attribute(Office + "value-type", "string"), Attribute(Office + "string-value", SafeText(value.Text ?? "")));
                    break;
                case FormulaValueKind.Error:
                    display = value.Text is { } error && StandardErrors.Contains(error) ? error : "#N/A";
                    if (element.Attribute(Table + "formula") is null)
                        element.SetAttributeValue(Table + "formula", display == "#N/A" ? "of:=#N/A" : "of:=" + display);
                    element.Add(Attribute(Office + "value-type", "float"), Attribute(Office + "value", 0));
                    break;
            }
            element.Add(rich is null ? Paragraph(SafeText(display)) : RichParagraph(rich));
        }

        private XElement? Names(Guid? scope, string sheet)
        {
            var container = new XElement(Table + "named-expressions");
            string basis = WorkbookReferences.WriteOpenRange("=$A$1", sheet)!;
            foreach (var name in workbook.DefinedNames.Where(item => item.WorksheetId == scope))
            {
                string? range = WorkbookReferences.WriteOpenRange(name.Formula, sheet);
                string? expression = range is null ? WorkbookReferences.ToOpenFormula(name.Formula) : null;
                if (range is null && expression is null) continue;
                _ids.Add(NameKey(scope, name.Name), name.Id);
                container.Add(new XElement(Table + (range is null ? "named-expression" : "named-range"),
                    Attribute(Table + "name", name.Name), Attribute(Table + "base-cell-address", basis),
                    range is not null ? Attribute(Table + "cell-range-address", range) : Attribute(Table + "expression", "of:" + expression)));
            }
            return container.HasElements ? container : null;
        }

        private string? CellFormat(CellStyle? style)
        {
            if (style is null) return null;
            if (_cellFormats.TryGetValue(style, out var known)) return known;
            string name = $"Cell{_cellFormats.Count + 1}";
            _cellFormats.Add(style, name);
            string code = WorksheetNumberFormatting.GetCode(style);
            string? format = code == "General" ? null : DataFormat(code, style.NumberFormat);
            _styles.Add(new XElement(Style + "style", Attribute(Style + "name", name), Attribute(Style + "family", "table-cell"),
                Attribute(Style + "data-style-name", format), CellStyleProperties(style, workbook),
                ParagraphStyleProperties(style), TextStyleProperties(style, workbook)));
            return name;
        }

        private string? DataFormat(string code, CellNumberFormat preset)
        {
            if (_dataFormats.TryGetValue(code, out var existing)) return existing;
            string name = $"Number{_dataFormats.Count + 1}";
            var format = WorksheetNumberFormatting.ToOpenDocumentStyle(code, name) ??
                WorksheetNumberFormatting.ToOpenDocumentStyle(WorksheetNumberFormatting.PresetCode(preset), name);
            if (format is null) return null;
            _styles.Add(format);
            _dataFormats.Add(code, name);
            return name;
        }

        private string RowFormat(double? points, bool automatic, bool pageBreak)
        {
            var key = (points, automatic, pageBreak);
            if (_rowFormats.TryGetValue(key, out var name)) return name;
            name = $"Row{_rowFormats.Count + 1}";
            _rowFormats[key] = name;
            _styles.Add(new XElement(Style + "style", Attribute(Style + "name", name), Attribute(Style + "family", "table-row"),
                new XElement(Style + "table-row-properties", Attribute(Fo + "break-before", pageBreak ? "page" : null),
                    points is { } height ? new object?[] { Attribute(Style + "row-height", Point(height)),
                        Attribute(Style + "use-optimal-row-height", automatic ? "true" : "false") } : null)));
            return name;
        }

        private string ColumnFormat(double? width, bool pageBreak)
        {
            var key = (width, pageBreak);
            if (_columnFormats.TryGetValue(key, out var name)) return name;
            name = $"Column{_columnFormats.Count + 1}";
            _columnFormats[key] = name;
            _styles.Add(new XElement(Style + "style", Attribute(Style + "name", name), Attribute(Style + "family", "table-column"),
                new XElement(Style + "table-column-properties", Attribute(Fo + "break-before", pageBreak ? "page" : null),
                    width is { } value ? Attribute(Style + "column-width",
                        Point(WorksheetGridLayout.WidthInPixels(value, ExcelReferenceDigitWidth) * WorksheetGridLayout.PointsPerPixel)) : null)));
            return name;
        }

        private int SheetIndex(Guid id) => workbook.Sheets.Where(sheet => !sheet.IsChartSheet).TakeWhile(sheet => sheet.Id != id).Count();
        private readonly record struct SheetCell(Cell? Cell, WorksheetNote? Note, XElement[]? Frames);
    }

    private static string Absolute(CellAddress address) => "$" + CellAddress.ColumnLabel(address.Column) + "$" + (address.Row + 1).ToString(Invariant);
    private static XAttribute? Repeated(XName name, int count) => count > 1 ? Attribute(name, count) : null;

    private static string? DateValue(double serial, WorkbookDateSystem system)
    {
        if (!WorkbookCalendar.TryDateParts(serial, system, out var parts) || parts.Day == 0 ||
            parts is { Year: 1900, Month: 2, Day: 29 }) return null;
        var date = new DateTime(parts.Year, parts.Month, parts.Day);
        long ticks = (long)Math.Round((serial - Math.Floor(serial)) * TimeSpan.TicksPerDay);
        return date.AddTicks(Math.Min(ticks, TimeSpan.TicksPerDay - 1)).ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", Invariant);
    }

    private static string SafeText(string value)
    {
        try { return XmlConvert.VerifyXmlChars(value); }
        catch (XmlException)
        {
            var safe = new StringBuilder(value.Length);
            foreach (var rune in value.EnumerateRunes())
                safe.Append(rune.Value is 9 or 10 or 13 or >= 32 and not (0xFFFE or 0xFFFF) ? rune.ToString() : "\uFFFD");
            return safe.ToString();
        }
    }
}
