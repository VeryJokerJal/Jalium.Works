using System.Collections.Immutable;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using static Jalium.Works.Engine.OpenDocumentStyles;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentSpreadsheet
{
    private sealed partial class Reader(OpenDocumentPackage package, string identity, XElement content, XElement? styles, CancellationToken token)
    {
        private readonly StyleCatalog _styles = new(styles, content);
        private readonly Dictionary<string, string> _sheetNames = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Guid> _storedIds = new(StringComparer.Ordinal);
        private readonly HashSet<Guid> _ids = [];
        private readonly ImmutableArray<CompatibilityNotice>.Builder _notices = ImmutableArray.CreateBuilder<CompatibilityNotice>();
        private readonly HashSet<(string Code, string Location)> _noticeKeys = [];
        private WorkbookDateSystem _dateSystem;
        private string? _defaultCellStyle;
        private long _characters;

        internal ImmutableArray<CompatibilityNotice> Notices => _notices.ToImmutable();

        internal WorkbookDocument Read(XElement body)
        {
            var tables = body.Elements(Table + "table").ToArray();
            if (tables.Length is 0 or > WorksheetManagement.MaximumSheets)
                throw new InvalidDataException("ODS 的工作表数量超出容量。");
            ReadMetadata();
            ReadCalculationSettings(body.Element(Table + "calculation-settings"));
            CheckDocument(body);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var table in tables)
            {
                string sourceName = Attr(table, Table + "name") ?? $"Sheet{names.Count + 1}";
                string name = sourceName;
                if (!WorksheetManagement.ValidName(name) || !names.Add(name))
                {
                    name = $"Sheet{names.Count + 1}";
                    for (int suffix = 2; !names.Add(name); suffix++) name = $"Sheet{names.Count + 1}_{suffix}";
                    Loss("ODS-SHEET-NAME", name, "源工作表名称超出编辑器的名称范围，引用已映射到当前工作表名称。");
                }
                if (!_sheetNames.TryAdd(sourceName, name))
                    throw new InvalidDataException("ODS 包含无法区分的同名工作表。");
            }
            _defaultCellStyle = _styles.Definition("table-cell", "Default") is not null ? "Default" : null;
            var sheets = tables.Select((item, index) => ReadSheet(item, index)).ToImmutableArray();
            if (!sheets.Any(sheet => sheet.IsVisible))
            {
                Loss("ODS-VISIBILITY", "工作簿", "源工作簿没有可见工作表。编辑器显示第一张工作表。");
                sheets = sheets.SetItem(0, sheets[0] with { Visibility = WorksheetVisibility.Visible });
            }
            var definitions = ImmutableArray.CreateBuilder<WorkbookDefinedName>();
            var definitionKeys = new HashSet<(Guid?, string)>();
            ReadNames(body, null, sheets[0].Name, definitions, definitionKeys);
            for (int index = 0; index < sheets.Length; index++)
                ReadNames(tables[index], sheets[index].Id, sheets[index].Name, definitions, definitionKeys);

            var defaultStyle = _styles.Get("table-cell", _defaultCellStyle);
            string? family = _styles.Font(defaultStyle[Fo + "font-family"], defaultStyle[Style + "font-name"]);
            double size = Length(defaultStyle[Fo + "font-size"]);
            CheckUnreadParts();
            return new WorkbookDocument(Id(null, "document"), sheets)
            {
                DateSystem = _dateSystem, DefinedNames = definitions.ToImmutable(),
                GridFont = family is not null && size is >= 1 and <= 409 ? new(family, size) : null
            };
        }

        private Worksheet ReadSheet(XElement table, int index)
        {
            token.ThrowIfCancellationRequested();
            string name = _sheetNames.GetValueOrDefault(Attr(table, Table + "name") ?? $"Sheet{index + 1}", $"Sheet{index + 1}");
            string sheetKey = $"sheet:{index}";
            var sheetId = Id(table, sheetKey);
            var columns = ImmutableDictionary.CreateBuilder<int, double>();
            var columnDefaults = new string?[CellAddress.ColumnCount];
            var hiddenColumns = ImmutableArray.CreateBuilder<int>();
            var hiddenRows = ImmutableArray.CreateBuilder<int>();
            var rowBreaks = new SortedSet<int>();
            var columnBreaks = new SortedSet<int>();
            bool breakOverflow = false;
            var heights = ImmutableDictionary.CreateBuilder<int, double>();
            var automatic = ImmutableDictionary.CreateBuilder<int, double>();
            var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
            var notes = ImmutableDictionary.CreateBuilder<CellAddress, WorksheetNote>();
            var merges = ImmutableArray.CreateBuilder<WorksheetMerge>();
            var frames = new List<(XElement Frame, CellAddress? Anchor)>();
            var style = _styles.Get("table", Attr(table, Table + "style-name"));
            int column = 0;
            foreach (var element in Axis(table, "column", OutlineLoss))
            {
                int count = Repeat(element, Table + "number-columns-repeated", CellAddress.ColumnCount - column);
                var properties = _styles.Get("table-column", Attr(element, Table + "style-name"));
                double points = Length(properties[Style + "column-width"]);
                double width = WorksheetGridLayout.WidthFromPixels(points / WorksheetGridLayout.PointsPerPixel, ExcelReferenceDigitWidth);
                if (double.IsFinite(points) && points > WorksheetGridLayout.WidthInPixels(256, ExcelReferenceDigitWidth) * WorksheetGridLayout.PointsPerPixel)
                    Loss("ODS-COLUMN-WIDTH", name, "超宽列的显示宽度达到编辑器上限。");
                bool hidden = Attr(element, Table + "visibility") is "collapse" or "filter";
                string? basis = Attr(element, Table + "default-cell-style-name");
                AddBreaks(columnBreaks, column, count, CellAddress.ColumnCount,
                    properties[Fo + "break-before"], properties[Fo + "break-after"]);
                for (int offset = 0; offset < count; offset++, column++)
                {
                    if (points > 0) columns.Add(column, width);
                    if (hidden) hiddenColumns.Add(column);
                    columnDefaults[column] = basis;
                }
            }
            var defaultFormat = CellFormat(_defaultCellStyle, name);
            var columnFormats = columnDefaults.Select(basis => CellFormat(basis ?? _defaultCellStyle, name)).ToArray();
            var styledColumns = new int[CellAddress.ColumnCount + 1];
            for (int c = 0; c < columnFormats.Length; c++)
                styledColumns[c + 1] = styledColumns[c] + (columnFormats[c] == defaultFormat ? 0 : 1);
            var rows = Axis(table, "row", OutlineLoss).ToArray();
            double defaultHeight = Length(_styles.Get("table-row", null)[Style + "row-height"]);
            if (rows.LastOrDefault() is { } tail && Integer(Attr(tail, Table + "number-rows-repeated"), 1) > 1000)
            {
                var tailStyle = _styles.Get("table-row", Attr(tail, Table + "style-name"));
                double proposed = Length(tailStyle[Style + "row-height"]);
                if (tailStyle[Style + "use-optimal-row-height"] != "false" && proposed is >= 1 and <= 409)
                    defaultHeight = proposed;
            }
            int row = 0;
            foreach (var element in rows)
            {
                token.ThrowIfCancellationRequested();
                int repeat = Repeat(element, Table + "number-rows-repeated", CellAddress.RowCount - row);
                var properties = _styles.Get("table-row", Attr(element, Table + "style-name"));
                double height = Length(properties[Style + "row-height"]);
                bool fixedHeight = properties[Style + "use-optimal-row-height"] == "false";
                if (height is >= 1 and <= 409 && (fixedHeight || !height.Equals(defaultHeight)))
                {
                    if (heights.Count + automatic.Count + repeat > WorksheetGridLayout.MaximumRowHeights)
                        throw new InvalidDataException("ODS 的自定义行高超过编辑器容量。");
                    var dimensions = fixedHeight ? heights : automatic;
                    for (int offset = 0; offset < repeat; offset++) dimensions.Add(row + offset, height);
                }
                if (Attr(element, Table + "visibility") is "collapse" or "filter")
                {
                    if (hiddenRows.Count + repeat > 100_000)
                        throw new InvalidDataException("ODS 的隐藏行数量超出编辑器容量。");
                    for (int offset = 0; offset < repeat; offset++) hiddenRows.Add(row + offset);
                }
                AddBreaks(rowBreaks, row, repeat, CellAddress.RowCount,
                    properties[Fo + "break-before"], properties[Fo + "break-after"]);
                column = 0;
                string? rowDefault = Attr(element, Table + "default-cell-style-name");
                foreach (var item in element.Elements())
                {
                    bool covered = item.Name == Table + "covered-table-cell";
                    if (!covered && item.Name != Table + "table-cell")
                    {
                        Loss("ODS-CELL-CONTENT", name, "行内的扩展内容需要源文件保留。");
                        continue;
                    }
                    int count = Repeat(item, Table + "number-columns-repeated", CellAddress.ColumnCount - column);
                    var origin = new CellAddress(row, column);
                    var local = Attr(item, Table + "style-name") ?? rowDefault;
                    var localFormat = local is null ? null : CellFormat(local, name);
                    bool hasData = item.Attribute(Office + "value-type") is not null || item.Attribute(Table + "formula") is not null ||
                        item.Elements(Text + "p").Any();
                    foreach (var frame in item.Elements(Draw + "frame"))
                        AddFrame(frame, origin, repeat == 1 && count == 1);
                    if (item.Attribute(Table + "content-validation-name") is not null)
                        Loss("ODS-VALIDATION", name, "源文件的单元格验证规则需要原件保留。");
                    if (item.Attribute(Table + "number-matrix-columns-spanned") is not null ||
                        item.Attribute(Table + "number-matrix-rows-spanned") is not null)
                        Loss("ODS-MATRIX", name, "矩阵范围在编辑器里可查看结果，其数组约束需要原件保留。");
                    if (!covered)
                    {
                        int across = Repeat(item, Table + "number-columns-spanned", CellAddress.ColumnCount - column);
                        int down = Repeat(item, Table + "number-rows-spanned", CellAddress.RowCount - row);
                        if (across > 1 || down > 1)
                        {
                            if (count != 1 || repeat != 1) throw new InvalidDataException("ODS 的重复单元格包含重叠合并区域。");
                            if (merges.Count >= WorksheetMerges.MaximumMerges) throw new InvalidDataException("ODS 的合并区域过多。");
                            merges.Add(new(Id(item, $"{sheetKey}:merge:{origin}"), new(origin, new(row + down - 1, column + across - 1))));
                        }
                    }
                    if (covered && hasData)
                        Loss("ODS-COVERED-CELL", name, "合并格下方的隐藏数据需要源文件保留。");
                    if (item.Element(Office + "annotation") is { } annotation)
                    {
                        if (repeat != 1 || count != 1) Loss("ODS-ANNOTATION", name, "重复单元格的批注仅显示第一份。");
                        ReadNote(annotation, name, sheetKey, origin, notes);
                    }
                    if (item.Elements().Any(child => child.Name != Text + "p" && child.Name != Draw + "frame" &&
                        child.Name != Office + "annotation"))
                        Loss("ODS-CELL-CONTENT", name, "单元格内的嵌入对象需要源文件保留。");
                    bool styled = local is null ? styledColumns[column + count] != styledColumns[column] : localFormat != defaultFormat;
                    if ((covered || !hasData) && !styled)
                    {
                        column += count;
                        continue;
                    }
                    if ((long)repeat * count + cells.Count > DocumentValidation.MaximumCells)
                        throw new InvalidDataException("ODS 的重复单元格超过编辑器容量。");
                    var original = covered ? null : ReadCell(item, name, origin);
                    for (int rowOffset = 0; rowOffset < repeat; rowOffset++)
                    {
                        token.ThrowIfCancellationRequested();
                        for (int colOffset = 0; colOffset < count; colOffset++)
                        {
                            var address = new CellAddress(row + rowOffset, column + colOffset);
                            var format = local is null ? columnFormats[address.Column] : localFormat;
                            if (original is null && format == defaultFormat) continue;
                            var cell = original ?? new Cell("");
                            if (cell.IsFormula && (rowOffset != 0 || colOffset != 0))
                                cell = cell with { Input = WorkbookReferences.Relocate(cell.Input, rowOffset, colOffset),
                                    ImportedCache = null, ImportedCacheKind = null };
                            if (cell.Style is { } implied && (format is null || format.NumberFormat == CellNumberFormat.General &&
                                format.NumberFormatCode is null))
                                format = (format ?? new()) with { NumberFormat = implied.NumberFormat };
                            _characters += cell.Input.Length;
                            if (_characters > 24_000_000) throw new InvalidDataException("ODS 的单元格内容超出读取预算。");
                            cells.Add(address, cell with { Style = format });
                        }
                    }
                    column += count;
                }
                row += repeat;
            }
            foreach (var shape in table.Element(Table + "shapes")?.Elements() ?? [])
                if (shape.Name == Draw + "frame") AddFrame(shape, null, true);
                else Loss("ODS-DRAWING", name, "此图形需要原件保留。");
            if (table.Elements().Any(child => child.Name is var kind && kind != Table + "table-column" && kind != Table + "table-row" &&
                kind != Table + "table-columns" && kind != Table + "table-rows" && kind != Table + "table-header-columns" &&
                kind != Table + "table-header-rows" && kind != Table + "table-column-group" && kind != Table + "table-row-group" &&
                kind != Table + "shapes" && kind != Table + "named-expressions"))
                Loss("ODS-SHEET-EXTENSION", name, "源工作表中的外部数据、追踪记录或扩展结构需要原件保留。");
            if (True(Attr(table, Table + "protected")))
                Loss("ODS-PROTECTION", name, "工作表保护策略仅随原文件保留。");
            if (breakOverflow)
                Loss("ODS-PAGE-BREAK", name, "超出工作表容量的分页符随源文件保留。");
            var printing = ReadPrint(table, name);
            if (rowBreaks.Count != 0 || columnBreaks.Count != 0)
                printing = (printing ?? new WorksheetPrintSettings()) with
                {
                    ManualRowBreaks = [.. rowBreaks],
                    ManualColumnBreaks = [.. columnBreaks]
                };
            var sheet = new Worksheet(sheetId, name, cells.ToImmutable())
            {
                Visibility = style[Table + "display"] == "false" ? WorksheetVisibility.Hidden : WorksheetVisibility.Visible,
                RightToLeft = style[Style + "writing-mode"] == "rl-tb",
                DefaultRowHeight = defaultHeight is >= 1 and <= 409 ? defaultHeight : null,
                RowHeights = heights.ToImmutable(), AutomaticRowHeights = automatic.Count == 0 ? null : automatic.ToImmutable(),
                ColumnWidths = columns.ToImmutable(), ManuallyHiddenRows = hiddenRows.ToImmutable(), ManuallyHiddenColumns = hiddenColumns.ToImmutable(),
                Merges = merges.ToImmutable(), Notes = notes.ToImmutable(), PrintSettings = printing
            };
            return sheet with { Charts = ReadCharts(sheet, sheetKey, frames) };

            void AddBreaks(SortedSet<int> breaks, int start, int count, int limit, string? before, string? after)
            {
                if (before != "page" && after != "page") return;
                int first = Math.Max(1, start + (before == "page" ? 0 : 1));
                int last = Math.Min(limit - 1, start + count - (after == "page" ? 0 : 1));
                for (int index = first; index <= last; index++)
                {
                    if (breaks.Count < WorksheetPrintSettings.MaximumManualBreaks) breaks.Add(index);
                    else if (!breaks.Contains(index)) { breakOverflow = true; break; }
                }
            }

            void OutlineLoss(string axis) => Loss("ODS-OUTLINE", name, "行列分组的折叠层级需要源文件保留。");

            void AddFrame(XElement frame, CellAddress? anchor, bool unique)
            {
                if (!unique) Loss("ODS-DRAWING", name, "重复单元格中的图形仅读取第一份。");
                if (frames.Count >= WorkbookCharts.MaximumChartsPerSheet * 2)
                    throw new InvalidDataException("ODS 的嵌入图形数量超出读取预算。");
                frames.Add((frame, anchor));
            }
        }

        private Cell? ReadCell(XElement item, string location, CellAddress address)
        {
            string where = $"{location}!{address}";
            var value = ReadValue(item, () => Loss("ODS-RICH-TEXT", location, "单元格中的富文本或链接以可编辑文字显示。"));
            if (!value.Valid)
                Loss("ODS-VALUE", where, "此单元格的原始值类型无法映射，已使用源文件的显示内容。");
            if (Attr(item, Table + "formula") is not { } raw) return value.Cell;
            if (ReadFormula(item, raw) is { } formula)
            {
                if (value.Cell?.ValueKind == CellValueKind.Error && formula.Length > 1 && StandardErrors.Contains(formula[1..]))
                    return value.Cell;
                return new Cell(formula, Style: value.Cell?.Style, ImportedCache: value.Cell?.Input)
                    { ImportedCacheKind = value.Cell?.ValueKind };
            }
            Loss("ODS-FORMULA", where, "此公式的方言、函数或引用无法转换，已读取上次计算的值。");
            return value.Cell ?? new Cell("#N/A", CellValueKind.Error);
        }

        private (Cell? Cell, bool Valid) ReadValue(XElement element, Action? unsupported = null)
        {
            string? type = Attr(element, Office + "value-type");
            string? formula = Attr(element, Table + "formula");
            string TextValue() => ReadText(element, unsupported);
            if (formula is not null && type is "float" or "string" && element.Element(Text + "p") is not null &&
                TextValue() is var error && StandardErrors.Contains(error) && (type != "string" ||
                    Attr(element, Office + "string-value") is null))
                return (new(error, CellValueKind.Error), true);
            switch (type)
            {
                case null:
                    return element.Element(Text + "p") is null ? (null, true) : (new(TextValue(), CellValueKind.Text), true);
                case "string":
                    string? text = Attr(element, Office + "string-value");
                    if (text is { Length: > 32767 }) throw new InvalidDataException("ODS 的单元格文字超出容量。");
                    return (new(text ?? TextValue(), CellValueKind.Text), true);
                case "float" or "percentage" or "currency":
                    double number = Real(Attr(element, Office + "value"));
                    if (double.IsFinite(number))
                        return (new(Numeric(number), CellValueKind.Number, type switch
                        {
                            "percentage" => new(NumberFormat: CellNumberFormat.Percent),
                            "currency" => new(NumberFormat: CellNumberFormat.Currency),
                            _ => null
                        }), true);
                    break;
                case "boolean":
                    if (Attr(element, Office + "boolean-value") is "true" or "1") return (new("TRUE", CellValueKind.Boolean), true);
                    if (Attr(element, Office + "boolean-value") is "false" or "0") return (new("FALSE", CellValueKind.Boolean), true);
                    break;
                case "date":
                    string? rawDate = Attr(element, Office + "date-value");
                    if (DateTime.TryParseExact(rawDate, ["yyyy-MM-dd", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF"], Invariant,
                        DateTimeStyles.None, out var date) &&
                        WorkbookCalendar.TryGetSerial(DateOnly.FromDateTime(date), TimeOnly.FromDateTime(date), _dateSystem, out double serial))
                        return (new(Numeric(serial), CellValueKind.Number, new(NumberFormat: date.TimeOfDay == TimeSpan.Zero
                            ? CellNumberFormat.Date : CellNumberFormat.DateTime)), true);
                    break;
                case "time":
                    try
                    {
                        if (Attr(element, Office + "time-value") is { } duration)
                            return (new(Numeric(XmlConvert.ToTimeSpan(duration).TotalDays), CellValueKind.Number, new(NumberFormat: CellNumberFormat.Time)), true);
                    }
                    catch (Exception invalidDuration) when (invalidDuration is FormatException or OverflowException) { }
                    break;
            }
            return (new(TextValue(), CellValueKind.Text), false);
        }

        private string? ReadFormula(XElement owner, string formula)
        {
            if (formula.StartsWith('=')) return WorkbookReferences.FromOpenFormula(formula, SheetName);
            int marker = formula.IndexOf(':');
            return marker > 0 && owner.GetNamespaceOfPrefix(formula[..marker]) == Of
                ? WorkbookReferences.FromOpenFormula(formula[(marker + 1)..], SheetName) : null;
        }

        private string? SheetName(string name) => _sheetNames.GetValueOrDefault(name);

        private void ReadNames(XElement owner, Guid? scope, string sheet, ImmutableArray<WorkbookDefinedName>.Builder result,
            HashSet<(Guid?, string)> names)
        {
            foreach (var item in owner.Element(Table + "named-expressions")?.Elements() ?? [])
            {
                token.ThrowIfCancellationRequested();
                string? name = Attr(item, Table + "name");
                string? formula;
                if (item.Name == Table + "named-range")
                {
                    string? reference = WorkbookReferences.ReadOpenRange(Attr(item, Table + "cell-range-address"), SheetName, sheet);
                    formula = reference is null ? null : "=" + reference;
                }
                else formula = Attr(item, Table + "expression") is { } expression ? ReadFormula(item, expression) : null;
                string? basis = WorkbookReferences.ReadOpenRange(Attr(item, Table + "base-cell-address"), SheetName, sheet);
                if (formula is not null && basis is not null && CellAddress.TryParse(basis.AsSpan(basis.LastIndexOf('!') + 1), out var anchor))
                    formula = WorkbookReferences.RebaseDefinedNameFormula(formula, anchor, default);
                if (!WorkbookNames.ValidName(name) || formula is null ||
                    !names.Add(WorkbookNames.Key(scope, name!)))
                {
                    Loss("ODS-NAME", name ?? sheet, "此名称的作用域或表达式无法映射，定义需要源文件保留。");
                    continue;
                }
                if (result.Count >= WorkbookNames.MaximumNames) throw new InvalidDataException("ODS 的命名区域数量过多。");
                result.Add(new(Id(null, NameKey(scope, name!)), name!, scope, formula));
            }
        }

        private void ReadMetadata()
        {
            var metadata = package.Xml("meta.xml")?.Element(Office + "meta");
            string? data = metadata?.Elements(Meta + "user-defined").FirstOrDefault(item => Attr(item, Meta + "name") == IdentityName)?.Value;
            if (data is { Length: <= 2_000_000 })
                foreach (var line in data.Split('\n'))
                    if (line.Length > 33 && line[32] == ' ' && Guid.TryParseExact(line.AsSpan(0, 32), "N", out var id) && id != Guid.Empty)
                        _storedIds.TryAdd(line[33..], id);
            if (metadata?.Elements().Any(item => !string.IsNullOrWhiteSpace(item.Value) &&
                (item.Name.LocalName is "title" or "subject" or "description" or "keyword" ||
                    item.Name == Meta + "user-defined" && Attr(item, Meta + "name") != IdentityName)) == true)
                Loss("ODS-METADATA", "文档属性", "工作簿属性和自定义元数据可随 ODS 原格式保存。");
        }

        private void ReadCalculationSettings(XElement? settings)
        {
            string? epoch = Attr(settings?.Element(Table + "null-date"), Table + "date-value");
            if (epoch?.StartsWith("1904-01-01", StringComparison.Ordinal) == true) _dateSystem = WorkbookDateSystem.Excel1904;
            else if (epoch is not (null or "1899-12-30" or "1899-12-30T00:00:00"))
                Loss("ODS-DATE-SYSTEM", "计算设置", "源表的日期原点需随 ODS 保留，显示日期转换到编辑器的日期系统。");
            if (True(Attr(settings, Table + "case-sensitive")) || True(Attr(settings, Table + "use-regular-expressions")) ||
                Attr(settings, Table + "search-criteria-must-apply-to-whole-cell") == "false" ||
                settings?.Element(Table + "iteration") is not null)
                Loss("ODS-CALCULATION", "计算设置", "迭代、正则表达式或文本比较设置可能影响公式重算结果。");
        }

        private void CheckDocument(XElement body)
        {
            if (content.Element(Office + "scripts") is { HasElements: true })
                Loss("ODS-SCRIPTS", "工作簿", "源文件脚本和事件不会载入编辑器，原件可保留。");
            foreach (var entry in body.Elements())
            {
                if (entry.Name == Table + "table" || entry.Name == Table + "calculation-settings" ||
                    entry.Name == Table + "named-expressions" || !entry.HasElements) continue;
                Loss("ODS-WORKBOOK-EXTENSION", entry.Name.LocalName, "源文件的筛选、数据源、验证或跟踪设置需要原件保留。");
            }
            if (package.Xml("settings.xml")?.Descendants().Any(entry =>
                Attr(entry, XNamespace.Get(Prefix + "config:1.0") + "name") is "HorizontalSplitMode" or "VerticalSplitMode" &&
                entry.Value is not ("0" or "false")) == true)
                Loss("ODS-VIEW", "工作簿视图", "源表的冻结和分窗布局需要原件保留。");
            package.MarkRead("Thumbnails/thumbnail.png");
        }

        private void CheckUnreadParts()
        {
            foreach (var path in package.Unread.Take(24))
                Loss(path.Contains("signatures", StringComparison.OrdinalIgnoreCase) ? "ODS-SIGNATURE" : "ODS-PART", path,
                    "此源包部件在编辑器里没有对应对象，重建文件时会省略。");
        }

        private Guid Id(XElement? element, string key)
        {
            Guid id = _storedIds.GetValueOrDefault(key);
            if (Attr(element, XNamespace.Xml + "id") is { } persisted && persisted.StartsWith(IdPrefix, StringComparison.Ordinal) &&
                Guid.TryParseExact(persisted.AsSpan(IdPrefix.Length), "N", out var xmlId)) id = xmlId;
            if (id != Guid.Empty && _ids.Add(id)) return id;
            id = StableIds.From(identity, key);
            if (!_ids.Add(id)) throw new InvalidDataException("ODS 包含重复的内部对象标识。");
            return id;
        }

        private void Loss(string code, string location, string message)
        {
            if (_notices.Count < 128 && _noticeKeys.Add((code, location)))
                _notices.Add(new(code, location, CompatibilityImpact.PotentialLoss, message));
        }

        private void ReadNote(XElement annotation, string sheet, string key, CellAddress address,
            ImmutableDictionary<CellAddress, WorksheetNote>.Builder notes)
        {
            string author = annotation.Element(Dc + "creator")?.Value.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(author) || author.Any(char.IsControl) || WorksheetNotes.IsThreadPlaceholderAuthor(author))
                author = "未知作者";
            string value = ReadText(annotation, () => Loss("ODS-ANNOTATION", sheet, "批注中的富文本会简化为文字。"));
            if (author.Length > 255 || annotation.Element(Dc + "date") is not null)
                Loss("ODS-ANNOTATION", sheet, "批注的原生日期和额外属性需要原件保留。");
            if (!string.IsNullOrWhiteSpace(value))
                notes.Add(address, new(Id(annotation, $"{key}:note:{address}"), author[..Math.Min(author.Length, 255)],
                    value, True(Attr(annotation, Office + "display"))));
        }
    }

    private static string NameKey(Guid? scope, string name) =>
        $"name:{scope.GetValueOrDefault():N}:{name.ToUpperInvariant()}";
}
