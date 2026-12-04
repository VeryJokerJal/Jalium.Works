using System.Collections.Immutable;
using static Jalium.Works.Engine.Biff;

namespace Jalium.Works.Engine;

internal static partial class BinaryWorkbook
{
    private sealed partial class Writer
    {
        private void WorksheetStream(BiffRecordWriter output, Worksheet sheet, int sheetIndex, CancellationToken cancellation)
        {
            var arrays = new Dictionary<CellAddress, WorksheetArrayFormula>();
            foreach (var array in sheet.ArrayFormulas)
                foreach (var address in WorkbookLegacyArrays.Addresses(array.Range)) arrays[address] = array;
            var cells = sheet.Cells.Keys.Concat(arrays.Keys).Distinct().Order().ToLookup(address => address.Row);
            var hidden = sheet.ManuallyHiddenRows.ToHashSet();
            var rows = cells.Select(group => group.Key).Concat(sheet.RowHeights.Keys).Concat(hidden)
                .Concat(sheet.AutomaticRowHeights?.Keys.Where(row => row < RowLimit) ?? []).Distinct().Order().ToArray();
            var blocks = rows.GroupBy(row => row / 32).ToArray();
            var dimension = Bounds(cells.SelectMany(group => group));

            output.Begin(0x0010);
            int indexPosition = output.Position + 4;
            output.Record(0x020b, writer =>
            {
                writer.Write(0);
                writer.Write(dimension?.Top ?? 0);
                writer.Write(dimension is { } area ? area.Bottom + 1 : 0);
                writer.Write(0);
                foreach (var block in blocks) writer.Write(0);
            });
            SheetGlobals(output, sheet);
            PageSetup(output, sheet.PrintSettings);
            if (sheet.Protection is { } protection)
            {
                output.Word(0x0012, 1);
                output.Word(0x00dd, 1); // Scenarios
                output.Word(0x0063, 1); // Drawing objects
                if (protection.Key is not null) output.Word(0x0013, KeyValue(protection.Key));
            }
            output.PatchPosition(indexPosition + 12, output.Position);
            output.Word(0x0055, 8);
            Columns(output, sheet);
            output.Record(0x0200, writer =>
            {
                writer.Write(dimension?.Top ?? 0);
                writer.Write(dimension is { } area ? area.Bottom + 1 : 0);
                writer.Write((ushort)(dimension?.Left ?? 0));
                writer.Write((ushort)(dimension is { } bounds ? bounds.Right + 1 : 0));
                writer.Write((ushort)0);
            });
            for (int index = 0; index < blocks.Length; index++)
            {
                cancellation.ThrowIfCancellationRequested();
                var block = blocks[index];
                int rowStart = output.Position;
                foreach (int row in block) WriteRow(output, sheet, row, hidden.Contains(row), cells[row]);
                int previous = rowStart + 20;
                var deltas = new List<int>(32);
                foreach (int row in block)
                {
                    int start = output.Position;
                    bool populated = false;
                    foreach (var address in cells[row])
                    {
                        populated = true;
                        WriteCell(output, sheet, sheetIndex, address, arrays.GetValueOrDefault(address));
                    }
                    deltas.Add(populated ? start - previous : 0);
                    if (populated) previous = start;
                }
                int dbCell = output.Position;
                output.PatchPosition(indexPosition + 16 + index * 4, dbCell);
                output.Record(0x00d7, writer =>
                {
                    writer.Write(block.Any(row => cells.Contains(row)) ? dbCell - rowStart : 0);
                    foreach (int distance in deltas.TakeWhile(distance => distance <= ushort.MaxValue))
                        writer.Write((ushort)distance);
                });
            }
            WorksheetWindow(output, sheet);
            MergeCells(output, sheet);
            if (_styles.Color(sheet.TabColor, 127) is int color and < 127)
            {
                output.Record(0x0862, writer =>
                {
                    writer.Write((ushort)0x0862);
                    writer.Write(new byte[10]);
                    writer.Write(20);
                    writer.Write(color);
                });
            }
            output.Record(Eof);
        }

        private static void SheetGlobals(BiffRecordWriter output, Worksheet sheet)
        {
            output.Word(0x000d, 1); // Automatic recalculation
            output.Word(0x000c, 100);
            output.Word(0x000f, 1); // A1 references
            output.Word(0x0011, 0);
            output.Record(0x0010, writer => writer.Write(0.001));
            output.Word(0x005f, 1);
            output.Word(0x002a, sheet.PrintSettings?.PrintHeadings == true ? 1 : 0);
            output.Word(0x002b, sheet.PrintSettings?.PrintGridLines == true ? 1 : 0);
            output.Word(0x0082, 1);
            output.Record(0x0080, writer => writer.Write(0UL));
            output.Record(0x0225, writer =>
            {
                writer.Write((ushort)0);
                writer.Write(Height(sheet.DefaultRowHeight ?? 15, 8179));
            });
            output.Word(0x0081, (sheet.PrintSettings?.FitToPages == true ? 0x0100 : 0) | 0x04c1);
        }

        private static void PageSetup(BiffRecordWriter output, WorksheetPrintSettings? settings)
        {
            WriteBreaks(0x001a, settings?.ManualColumnBreaks ?? [], RowLimit);
            WriteBreaks(0x001b, settings?.ManualRowBreaks ?? [], ColumnLimit);
            WriteBand(output, 0x0014, settings?.PageBands?.Header);
            WriteBand(output, 0x0015, settings?.PageBands?.Footer);
            output.Word(0x0083, settings?.CenterHorizontally == true ? 1 : 0);
            output.Word(0x0084, settings?.CenterVertically == true ? 1 : 0);
            if (settings is { Margins: { } margins })
            {
                output.Record(0x0026, writer => writer.Write(margins.Left));
                output.Record(0x0027, writer => writer.Write(margins.Right));
                output.Record(0x0028, writer => writer.Write(margins.Top));
                output.Record(0x0029, writer => writer.Write(margins.Bottom));
            }
            output.Record(0x00a1, writer =>
            {
                writer.Write((ushort)(settings?.Paper switch
                {
                    WorksheetPaperSize.A3 => 8, WorksheetPaperSize.A5 => 11,
                    WorksheetPaperSize.Letter => 1, WorksheetPaperSize.Legal => 5, _ => 9
                }));
                writer.Write((ushort)(settings?.ScalePercent ?? 100));
                writer.Write((short)Math.Clamp(settings?.FirstPageNumber ?? 1, 1, short.MaxValue));
                writer.Write((ushort)(settings?.FitWidth ?? 1));
                writer.Write((ushort)(settings?.FitHeight ?? 1));
                int flags = settings?.Orientation == WorksheetPageOrientation.Landscape ? 0 : 2;
                if (settings?.PageOrder == WorksheetPageOrder.OverThenDown) flags |= 1;
                if (settings?.Monochrome == true) flags |= 8;
                if (settings?.Draft == true) flags |= 16;
                if (settings?.FirstPageNumber is not null) flags |= 128;
                writer.Write((ushort)flags);
                writer.Write((ushort)300);
                writer.Write((ushort)300);
                writer.Write(settings?.Margins.Header ?? .3);
                writer.Write(settings?.Margins.Footer ?? .3);
                writer.Write((ushort)1);
            });
            WriteBandVariants(output, settings?.PageBands);

            void WriteBreaks(ushort record, ImmutableArray<int> indices, int crossLimit)
            {
                if (indices.IsEmpty) return;
                output.Record(record, writer =>
                {
                    writer.Write((ushort)indices.Length);
                    foreach (int index in indices)
                    {
                        writer.Write((ushort)index);
                        writer.Write((ushort)0);
                        writer.Write((ushort)(crossLimit - 1));
                    }
                });
            }
        }

        private static void Columns(BiffRecordWriter output, Worksheet sheet)
        {
            var hidden = sheet.ManuallyHiddenColumns.ToHashSet();
            foreach (int column in sheet.ColumnWidths.Keys.Concat(hidden).Distinct().Order())
            {
                double width = sheet.ColumnWidths.GetValueOrDefault(column, 8.43);
                output.Record(0x007d, writer =>
                {
                    writer.Write((ushort)column);
                    writer.Write((ushort)column);
                    writer.Write((ushort)Math.Clamp(Math.Round(width * 256), 0, ushort.MaxValue));
                    writer.Write((ushort)15);
                    writer.Write((ushort)(hidden.Contains(column) ? 3 : 2));
                    writer.Write((ushort)0);
                });
            }
        }

        private static ushort Height(double points, int limit = 8180) => (ushort)Math.Clamp(Math.Round(points * 20), 2, limit);

        private static void WriteRow(BiffRecordWriter output, Worksheet sheet, int row, bool hidden, IEnumerable<CellAddress> addresses)
        {
            bool explicitHeight = sheet.RowHeights.TryGetValue(row, out double height);
            if (!explicitHeight) height = sheet.AutomaticRowHeights?.GetValueOrDefault(row, sheet.DefaultRowHeight ?? 15) ?? (sheet.DefaultRowHeight ?? 15);
            var extent = Bounds(addresses);
            output.Record(0x0208, writer =>
            {
                writer.Write((ushort)row);
                writer.Write((ushort)(extent?.Left ?? 0));
                writer.Write((ushort)(extent is { } range ? range.Right + 1 : 0));
                writer.Write(Height(height));
                writer.Write(0);
                writer.Write((ushort)(0x0100 | (hidden ? 0x20 : 0) | (explicitHeight ? 0x40 : 0)));
                writer.Write((ushort)15);
            });
        }

        private void WriteCell(BiffRecordWriter output, Worksheet sheet, int sheetIndex, CellAddress address, WorksheetArrayFormula? array)
        {
            var cell = sheet.Cells.GetValueOrDefault(address);
            int style = _styles.Index(cell?.Style);
            if (array is not null)
            {
                var result = CachedFormulaValue(sheet.Id, address);
                WriteFormula(output, address, style, result, ExpressionPointer(array.Anchor),
                    cell?.Style?.HorizontalAlignment, () =>
                    {
                        if (address != array.Anchor) return;
                        var formula = WorkbookCalculation.CompileBiff(cell!.Input, sheetIndex, _links) ?? throw Invalid("数组公式");
                        output.Record(0x0221, writer =>
                        {
                            SmallRange(writer, array.Range);
                            writer.Write((ushort)1);
                            writer.Write(0);
                            writer.Write((ushort)formula.Length);
                            writer.Write(formula);
                        });
                    });
                return;
            }
            if (cell is null) return;
            if (cell.IsFormula)
            {
                var bytes = WorkbookCalculation.CompileBiff(cell.Input, sheetIndex, _links) ?? throw Invalid("单元格公式");
                WriteFormula(output, address, style, CachedFormulaValue(sheet.Id, address), bytes, cell.Style?.HorizontalAlignment);
                return;
            }
            var value = FormulaValue.FromCell(cell);
            switch (value.Kind)
            {
                case FormulaValueKind.Number:
                    output.Record(0x0203, writer => { CellHeader(writer, address, style); writer.Write(value.Number); });
                    break;
                case FormulaValueKind.Text:
                    output.Record(0x00fd, writer => { CellHeader(writer, address, style); writer.Write(_text[value.Text ?? ""]); });
                    break;
                case FormulaValueKind.Error: case FormulaValueKind.Boolean:
                    output.Record(0x0205, writer =>
                    {
                        CellHeader(writer, address, style);
                        bool error = value.Kind == FormulaValueKind.Error;
                        writer.Write(error ? (byte)Math.Max(0, ErrorCode(value.Text)) : value.Number == 0 ? (byte)0 : (byte)1);
                        writer.Write(error);
                    });
                    break;
                default:
                    output.Record(0x0201, writer => CellHeader(writer, address, style));
                    break;
            }
        }

        private FormulaValue CachedFormulaValue(Guid sheet, CellAddress address)
        {
            var inspection = _calculation.Inspect(sheet, address);
            return inspection.ImportedStaleValue ?? inspection.Value;
        }

        private static byte[] ExpressionPointer(CellAddress anchor) =>
            [1, (byte)anchor.Row, (byte)(anchor.Row >> 8), (byte)anchor.Column, 0];

        private static void WriteFormula(BiffRecordWriter output, CellAddress address, int style, FormulaValue value,
            byte[] tokens, CellHorizontalAlignment? alignment, Action? related = null)
        {
            string? text = value is { Kind: FormulaValueKind.Text, Text.Length: > 0 and <= TextLimit } ? value.Text : null;
            output.Record(0x0006, writer =>
            {
                CellHeader(writer, address, style);
                if (value.Kind == FormulaValueKind.Number) writer.Write(value.Number);
                else
                {
                    int error = value.Kind == FormulaValueKind.Error ? ErrorCode(value.Text) : -1;
                    writer.Write((byte)(text is not null ? 0 : value.Kind == FormulaValueKind.Boolean ? 1 : error >= 0 ? 2 : 3));
                    writer.Write((byte)0);
                    writer.Write((byte)(error >= 0 ? error : value.Kind == FormulaValueKind.Boolean && value.Number != 0 ? 1 : 0));
                    writer.Write((byte)0);
                    writer.Write((ushort)0);
                    writer.Write(ushort.MaxValue);
                }
                writer.Write((ushort)(alignment is CellHorizontalAlignment.Fill or CellHorizontalAlignment.CenterAcross ? 5 : 1));
                writer.Write(0);
                writer.Write((ushort)tokens.Length);
                writer.Write(tokens);
            });
            related?.Invoke();
            if (text is not null)
            {
                using var stringWriter = new ContinuedStringWriter(output, 0x0207);
                stringWriter.String(text);
                stringWriter.Flush();
            }
        }

        private void WorksheetWindow(BiffRecordWriter output, Worksheet sheet)
        {
            var split = sheet.SplitView;
            var view = sheet.Viewport;
            var frozen = sheet.FrozenPane;
            var origin = BiffAddress(split?.UpperLeft ?? (frozen.IsActive ? default : view?.Origin ?? default));
            var zoom = view?.ZoomPercent ?? 100;
            int flags = 0x00b6 | (frozen.IsActive ? 0x0108 : 0) | (sheet.RightToLeft ? 0x0040 : 0);
            if (_tabs.SelectedSheetIds.Contains(sheet.Id)) flags |= 0x0200;
            if (_tabs.ActiveSheetId == sheet.Id) flags |= 0x0400;
            output.Record(0x023e, writer =>
            {
                writer.Write((ushort)flags);
                writer.Write((ushort)origin.Row);
                writer.Write((ushort)origin.Column);
                writer.Write(64);
                writer.Write((ushort)0);
                writer.Write((ushort)(zoom == 100 ? 0 : zoom));
                writer.Write(0);
            });
            if (zoom != 100)
                output.Record(0x00a0, writer => { writer.Write((ushort)zoom); writer.Write((ushort)100); });

            WorksheetPane activePane = split?.ActivePane ?? (frozen.Rows > 0
                ? frozen.Columns > 0 ? WorksheetPane.BottomRight : WorksheetPane.BottomLeft
                : frozen.Columns > 0 ? WorksheetPane.TopRight : WorksheetPane.TopLeft);
            if (frozen.IsActive || split is not null)
            {
                var lower = BiffAddress(split?.LowerRight ?? new CellAddress(Math.Max(frozen.Rows, view?.Origin.Row ?? 0),
                    Math.Max(frozen.Columns, view?.Origin.Column ?? 0)));
                output.Record(0x0041, writer =>
                {
                    writer.Write((ushort)(split is null ? frozen.Columns : SplitSize(split.ColumnSplitTwips)));
                    writer.Write((ushort)(split is null ? frozen.Rows : SplitSize(split.RowSplitTwips)));
                    writer.Write((ushort)lower.Row);
                    writer.Write((ushort)lower.Column);
                    writer.Write(PaneCode(activePane));
                    writer.Write((byte)0);
                });
            }
            if (split is { Selections.IsEmpty: false })
            {
                foreach (var selected in split.Selections) Selection(output, selected.Pane, selected.ActiveCell, selected.Areas);
            }
            else Selection(output, activePane, view?.ActiveCell ?? default, view?.SelectedAreas ?? []);
        }

        private static int SplitSize(double value) => value > 0 ? (int)Math.Clamp(Math.Round(value), 1, 32767) : 0;

        private static CellAddress BiffAddress(CellAddress address) => new(
            Math.Clamp(address.Row, 0, RowLimit - 1), Math.Clamp(address.Column, 0, ColumnLimit - 1));

        private static void Selection(BiffRecordWriter output, WorksheetPane pane, CellAddress selected, IReadOnlyList<CellRange> areas)
        {
            var active = BiffAddress(selected);
            int areaIndex = -1;
            if (areas.Count <= 1369 && areas.All(Fits))
                for (int index = 0; index < areas.Count; index++)
                    if (areas[index].Contains(active)) { areaIndex = index; break; }
            if (areaIndex < 0)
            {
                areas = [new(active, active)];
                areaIndex = 0;
            }
            output.Record(0x001d, writer =>
            {
                writer.Write(PaneCode(pane));
                writer.Write((ushort)active.Row);
                writer.Write((ushort)active.Column);
                writer.Write((ushort)areaIndex);
                writer.Write((ushort)areas.Count);
                foreach (var area in areas) SmallRange(writer, area);
            });
        }

        private static byte PaneCode(WorksheetPane pane) => pane switch
        {
            WorksheetPane.BottomRight => 0, WorksheetPane.TopRight => 1, WorksheetPane.BottomLeft => 2, _ => 3
        };

        private static void MergeCells(BiffRecordWriter output, Worksheet sheet)
        {
            foreach (var group in sheet.Merges.Chunk(1027))
                output.Record(0x00e5, writer =>
                {
                    writer.Write((ushort)group.Length);
                    foreach (var merge in group)
                    {
                        var range = merge.Range;
                        writer.Write((ushort)range.Top);
                        writer.Write((ushort)range.Bottom);
                        writer.Write((ushort)range.Left);
                        writer.Write((ushort)range.Right);
                    }
                });
        }

        private static CellRange? Bounds(IEnumerable<CellAddress> addresses)
        {
            int row = RowLimit, column = ColumnLimit, lastRow = -1, lastColumn = -1;
            foreach (var address in addresses)
            {
                row = Math.Min(row, address.Row);
                column = Math.Min(column, address.Column);
                lastRow = Math.Max(lastRow, address.Row);
                lastColumn = Math.Max(lastColumn, address.Column);
            }
            return lastRow < 0 ? null : new(new(row, column), new(lastRow, lastColumn));
        }

        private static void CellHeader(BinaryWriter writer, CellAddress address, int style)
        {
            writer.Write((ushort)address.Row);
            writer.Write((ushort)address.Column);
            writer.Write((ushort)style);
        }

        private static void SmallRange(BinaryWriter writer, CellRange range)
        {
            writer.Write((ushort)range.Top);
            writer.Write((ushort)range.Bottom);
            writer.Write((byte)range.Left);
            writer.Write((byte)range.Right);
        }
    }
}
