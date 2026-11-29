using System.Globalization;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private const float PrintRowHeight = 19.25f, PrintCellWidth = 91.5f, PrintRowHeadingWidth = 34;

        private void RenderConfiguredWorksheet(WorksheetPageTarget target, Worksheet sheet, WorkbookCalculation calculator,
            WorksheetRowVisibility visibility, WorksheetPrintSettings settings)
        {
            var area = settings.PrintArea ?? ExtendPrintAreaForOverflow(sheet, calculator, PrintableExtent(sheet, visibility, calculator),
                visibility, WorksheetColumnVisibility.All, column => (double)column * PrintCellWidth, settings.Draft);
            var (pageWidth, pageHeight) = settings.PaperPoints();
            var margins = settings.Margins;
            double usableWidth = pageWidth - (margins.Left + margins.Right) * 72;
            double usableHeight = pageHeight - (margins.Top + margins.Bottom) * 72;
            float headingWidth = settings.PrintHeadings ? PrintRowHeadingWidth : 0;
            float headingHeight = settings.PrintHeadings ? PrintRowHeight : 0;
            var rows = new PrintAxis(visibility.CountBefore(area.Top), visibility.CountBefore(area.Bottom + 1),
                settings.RepeatRows is { } rowTitles ? visibility.CountBefore(rowTitles.First) : 0,
                settings.RepeatRows is { } lastRowTitle ? visibility.CountBefore(lastRowTitle.Last + 1) : 0);
            var columns = new PrintAxis(area.Left, area.Right + 1, settings.RepeatColumns?.First ?? 0,
                (settings.RepeatColumns?.Last ?? -1) + 1);
            double scale = settings.FitToPages ? 1 : settings.ScalePercent / 100.0;
            if (settings.FitToPages && settings.FitWidth > 0)
                scale = Math.Min(scale, usableWidth / columns.FitSpan(settings.FitWidth, PrintCellWidth, headingWidth));
            if (settings.FitToPages && settings.FitHeight > 0)
                scale = Math.Min(scale, usableHeight / rows.FitSpan(settings.FitHeight, PrintRowHeight, headingHeight));
            if (scale < .1 - 1e-9)
                throw new InvalidDataException($"工作表「{sheet.Name}」需要低于 10% 的缩放。请增加目标页数或缩小打印区域。");

            int columnCapacity = columns.Capacity(usableWidth, scale, PrintCellWidth, headingWidth);
            int rowCapacity = rows.Capacity(usableHeight, scale, PrintRowHeight, headingHeight);
            if (columnCapacity < 0 || rowCapacity < 0)
                throw new InvalidDataException($"工作表「{sheet.Name}」的页边距、缩放或重复标题占满了打印区域。");
            int horizontal = columns.Pages(columnCapacity), vertical = rows.Pages(rowCapacity);
            long pageTotal = (long)horizontal * vertical;
            if (_pageCount + pageTotal > PageLimit)
                throw new InvalidDataException("当前一次输出最多支持 1,000 页。请缩小打印区域或缩放工作表。");

            for (int page = 0; page < pageTotal; page++)
            {
                var drawing = BeginWorksheet(target, pageWidth, pageHeight);
                if (drawing is null) continue;
                bool down = settings.PageOrder == WorksheetPageOrder.DownThenOver;
                int rowPage = down ? page % vertical : page / horizontal;
                int columnPage = down ? page / vertical : page % horizontal;
                int[] pageRows = rows.Indices(rowPage, rowCapacity);
                for (int index = 0; index < pageRows.Length; index++) pageRows[index] = visibility.RowAt(pageRows[index]);
                int[] pageColumns = columns.Indices(columnPage, columnCapacity);
                double gridWidth = (headingWidth + pageColumns.Length * PrintCellWidth) * scale;
                double gridHeight = (headingHeight + pageRows.Length * PrintRowHeight) * scale;
                double left = margins.Left * 72 + (settings.CenterHorizontally ? (usableWidth - gridWidth) / 2 : 0);
                double top = margins.Top * 72 + (settings.CenterVertically ? (usableHeight - gridHeight) / 2 : 0);
                drawing.Save();
                drawing.Translate((float)left, (float)top);
                drawing.Scale((float)scale);
                DrawWorksheetPrintPage(drawing, sheet, calculator, settings, pageRows, pageColumns, headingWidth, headingHeight);
                drawing.Restore();
                DrawWorksheetPageBands(drawing, sheet.Name, settings, page + 1, scale);
                target.End();
                if (target.LastPage == _pageCount) return;
            }
        }

        private void DrawWorksheetPrintPage(WorksheetPageDrawing drawing, Worksheet sheet, WorkbookCalculation calculator,
            WorksheetPrintSettings settings, int[] rows, int[] columns, float headingWidth, float headingHeight,
            float[]? rowStops = null, float[]? columnStops = null)
        {
            var line = settings.Monochrome ? FixedPageColor.Rgb(184, 184, 184) : FixedPageColor.Rgb(201, 212, 206);
            var headers = settings.Monochrome || settings.Draft ? FixedPageColor.White : FixedPageColor.Rgb(232, 241, 234);
            var ink = settings.Monochrome || settings.Draft ? FixedPageColor.Black : FixedPageColor.Rgb(24, 40, 33);
            var across = new List<(CellAddress Address, CellStyle Style, FixedPageRect Bounds)>();
            var overflow = new WorksheetPrintOverflow(sheet, calculator, columns, column => headingWidth + ColumnAt(column + 1));
            if (settings.PrintHeadings)
            {
                DrawHeading("", FixedPageRect.Create(0, 0, headingWidth, headingHeight));
                for (int column = 0; column < columns.Length; column++)
                    DrawHeading(CellAddress.ColumnLabel(columns[column]), FixedPageRect.Create(headingWidth + ColumnAt(column),
                        0, ColumnAt(column + 1) - ColumnAt(column), headingHeight));
                for (int row = 0; row < rows.Length; row++)
                    DrawHeading((rows[row] + 1).ToString(CultureInfo.InvariantCulture), FixedPageRect.Create(0,
                        headingHeight + RowAt(row), headingWidth, RowAt(row + 1) - RowAt(row)));
            }
            for (int row = 0; row < rows.Length; row++)
            {
                token.ThrowIfCancellationRequested();
                for (int column = 0; column < columns.Length; column++)
                {
                    var address = new CellAddress(rows[row], columns[column]);
                    var bounds = Bounds(row, column, 1, 1);
                    if (sheet.MergeAt(address) is not null) continue;
                    var appearance = calculator.GetCellAppearance(sheet.Id, address);
                    var style = appearance.Style;
                    DrawFill(style, bounds);
                    if (settings.PrintGridLines) drawing.Stroke(bounds, line, .45f);
                    if (!settings.Draft) DrawPrintedSparkline(drawing, calculator.CalculateSparkline(sheet.Id, address), bounds, settings.Monochrome);
                    if (!sheet.Cells.ContainsKey(address) && !calculator.IsCalculatedDestination(sheet.Id, address)) continue;
                    float inset = settings.Draft ? 0 : DrawWorksheetDecorations(drawing, bounds, appearance, settings.Monochrome);
                    if (!appearance.ShowValue && !settings.Draft) continue;
                    if (style?.HorizontalAlignment == CellHorizontalAlignment.CenterAcross &&
                        sheet.CenteredAcrossRange(address) is { Count: > 1 } centered)
                    {
                        int end = column + 1;
                        while (end < columns.Length && columns[end] == columns[end - 1] + 1 && columns[end] <= centered.Right) end++;
                        var expanded = Bounds(row, column, 1, end - column);
                        across.Add((address, style, new FixedPageRect(expanded.Left + inset, expanded.Top, expanded.Right, expanded.Bottom)));
                    }
                    else DrawValue(address, style, new FixedPageRect(bounds.Left + inset, bounds.Top, bounds.Right, bounds.Bottom), column);
                }
            }
            foreach (var merge in sheet.Merges)
            {
                int anchorRow = Array.IndexOf(rows, merge.Anchor.Row), anchorColumn = Array.IndexOf(columns, merge.Anchor.Column);
                var appearance = calculator.GetCellAppearance(sheet.Id, merge.Anchor);
                var style = appearance.Style;
                foreach (var row in VisibleRuns(rows, merge.Range.Top, merge.Range.Bottom))
                foreach (var column in VisibleRuns(columns, merge.Range.Left, merge.Range.Right))
                {
                    var bounds = Bounds(row.Start, column.Start, row.Length, column.Length);
                    DrawFill(style, bounds);
                    if (settings.PrintGridLines) drawing.Stroke(bounds, line, .45f);
                    if (anchorRow >= row.Start && anchorRow < row.Start + row.Length &&
                        anchorColumn >= column.Start && anchorColumn < column.Start + column.Length)
                    {
                        if (!settings.Draft)
                            DrawPrintedSparkline(drawing, calculator.CalculateSparkline(sheet.Id, merge.Anchor), bounds, settings.Monochrome);
                        if (sheet.Cells.ContainsKey(merge.Anchor))
                        {
                            float inset = settings.Draft ? 0 : DrawWorksheetDecorations(drawing, bounds, appearance, settings.Monochrome);
                            if (appearance.ShowValue || settings.Draft)
                                DrawValue(merge.Anchor, style, new FixedPageRect(bounds.Left + inset, bounds.Top, bounds.Right, bounds.Bottom));
                        }
                    }
                }
            }
            foreach (var (address, style, bounds) in across) DrawValue(address, style, bounds);
            DrawWorksheetOverflow(drawing, overflow);

            FixedPageRect Bounds(int row, int column, int rowCount, int columnCount) => FixedPageRect.Create(
                headingWidth + ColumnAt(column), headingHeight + RowAt(row),
                ColumnAt(column + columnCount) - ColumnAt(column), RowAt(row + rowCount) - RowAt(row));

            float RowAt(int index) => rowStops?[index] ?? index * PrintRowHeight;
            float ColumnAt(int index) => columnStops?[index] ?? index * PrintCellWidth;

            void DrawHeading(string value, FixedPageRect bounds)
            {
                drawing.Fill(bounds, headers);
                drawing.Stroke(bounds, line, .45f);
                drawing.DrawSingle(value, bounds.Left + 3, bounds.Top + 3, bounds.Width - 6,
                    new TextPiece("", null, 9, ink), ParagraphAlignment.Center);
            }

            void DrawFill(CellStyle? style, FixedPageRect bounds)
            {
                if (settings.Draft || style?.Fill is not { } fill) return;
                var color = FixedPageColor.Parse(fill, FixedPageColor.White);
                if (settings.Monochrome) color = FixedPageColor.Grayscale(color);
                drawing.Fill(bounds, color);
            }

            void DrawValue(CellAddress address, CellStyle? style, FixedPageRect bounds, int column = -1)
            {
                var color = settings.Monochrome || settings.Draft ? ink : FixedPageColor.Parse(style?.Color, ink);
                DrawWorksheetPrintValue(drawing, calculator, sheet.Id, address, style, bounds, color, overflow, column,
                    suppressFormatColor: settings.Monochrome || settings.Draft);
            }
        }

        private void DrawWorksheetPrintValue(WorksheetPageDrawing drawing, WorkbookCalculation calculator, Guid sheetId,
            CellAddress address, CellStyle? style, FixedPageRect bounds, uint color, WorksheetPrintOverflow overflow, int column,
            bool suppressFormatColor = false)
        {
            if (bounds.Width <= 0 || bounds.Height <= 0) return;
            var value = calculator.Inspect(sheetId, address).DisplayValue;
            var presented = value.Present(style, culture, calculator.DateSystem);
            if (presented.Text.Length == 0) return;
            if (!suppressFormatColor && presented.Color is { } sectionColor)
                color = FixedPageColor.Parse(calculator.GetCellAppearance(sheetId, address).ConditionalColor ?? sectionColor, color);
            style = ResolveWorksheetFont(style, calculator.GridFont);
            var plan = ArrangeWorksheetCell(presented, value.Kind, style, bounds.Width, bounds.Height);
            var label = new WorksheetPrintLabel(plan, style, color, bounds, bounds);
            if ((plan.TextLeft < 0 || plan.TextRight > bounds.Width) && WorksheetCellTextLayout.PermitsOverflow(style, value.Kind) &&
                overflow.TryQueue(address, column, label)) return;
            DrawWorksheetPlan(drawing, label);
        }

        private void DrawWorksheetOverflow(WorksheetPageDrawing drawing, WorksheetPrintOverflow overflow)
        {
            foreach (var label in overflow.Labels) DrawWorksheetPlan(drawing, label);
        }

        private void DrawWorksheetPlan(WorksheetPageDrawing drawing, WorksheetPrintLabel label)
        {
            var plan = label.Plan;
            if (plan.Runs.IsEmpty) return;
            float originX = label.Bounds.Left + plan.Origin.X;
            float originY = label.Bounds.Top + plan.Origin.Y;
            drawing.Save();
            drawing.ClipRect(label.Clip);
            drawing.Translate(originX, originY);
            if (plan.Rotation != 0) drawing.Rotate(plan.Rotation, 0, 0);
            var type = WorksheetFont(label.Style, plan.Points, label.Color);
            var cellClip = new FixedPageRect(label.Clip.Left - originX, label.Clip.Top - originY,
                label.Clip.Right - originX, label.Clip.Bottom - originY);
            foreach (var run in plan.Runs)
            {
                drawing.ReserveText(run.Text);
                var line = Lines([type with { Text = run.Text }], float.PositiveInfinity, plan.Points).First();
                float left = run.Baseline.X, top = run.Baseline.Y - line.Ascent;
                var clip = plan.Rotation == 0 ? cellClip : FixedPageRect.Create(left - 4, top - 4, line.Width + 8, line.Height + 8);
                if (plan.Rotation == 0 && (top >= clip.Bottom || top + line.Height <= clip.Top)) continue;
                drawing.DrawLine(line, left, top, line.Width, ParagraphAlignment.Left,
                    clip);
            }
            drawing.Restore();
        }

        private readonly record struct WorksheetPrintLabel(WorksheetTextPlan Plan, CellStyle? Style, uint Color,
            FixedPageRect Bounds, FixedPageRect Clip);

        private CellRange ExtendPrintAreaForOverflow(Worksheet sheet, WorkbookCalculation calculation, CellRange area,
            WorksheetRowVisibility rows, WorksheetColumnVisibility columns, Func<int, double> columnPosition, bool draft)
        {
            int left = area.Left, right = area.Right;
            HashSet<CellAddress>? sparklines = null;
            foreach (var address in sheet.Cells.Keys.Union(calculation.CalculatedDestinations(sheet.Id)))
            {
                token.ThrowIfCancellationRequested();
                if (!area.Contains(address) || !rows.IsVisible(address.Row) || !columns.IsVisible(address.Column) ||
                    sheet.MergeAt(address) is not null) continue;
                var value = calculation.Inspect(sheet.Id, address).DisplayValue;
                if (value.Kind != FormulaValueKind.Text) continue;
                var appearance = calculation.GetCellAppearance(sheet.Id, address);
                if ((!appearance.ShowValue && !draft) || !WorksheetCellTextLayout.PermitsOverflow(appearance.Style, value.Kind)) continue;
                var presentation = value.Present(appearance.Style, culture, calculation.DateSystem);
                if (presentation.Text.Length == 0) continue;
                var style = ResolveWorksheetFont(appearance.Style, calculation.GridFont);
                double start = columnPosition(address.Column);
                float width = (float)(columnPosition(address.Column + 1) - start);
                var plan = ArrangeWorksheetCell(presentation, value.Kind, style, width, PrintRowHeight);
                double textLeft = start + plan.TextLeft, textRight = start + plan.TextRight;
                if (plan.TextLeft < 0 && textLeft < columnPosition(left))
                {
                    int column = address.Column;
                    while (column > 0 && textLeft < columnPosition(column) && Vacant(column - 1)) column--;
                    left = Math.Min(left, column);
                }
                if (plan.TextRight > width && textRight > columnPosition(right + 1))
                {
                    int column = address.Column;
                    while (column + 1 < CellAddress.ColumnCount && textRight > columnPosition(column + 1) && Vacant(column + 1)) column++;
                    right = Math.Max(right, column);
                }

                bool Vacant(int column) => columns.IsVisible(column) &&
                    WorksheetCellTextLayout.CanOverflowInto(sheet, calculation, new(address.Row, column),
                        sparklines ??= WorkbookSparklines.Destinations(sheet).ToHashSet());
            }
            return new(new(area.Top, left), new(area.Bottom, right));
        }

        private sealed class WorksheetPrintOverflow(Worksheet sheet, WorkbookCalculation calculator,
            int[] columns, Func<int, float> columnRight)
        {
            private HashSet<CellAddress>? _sparklines;
            internal List<WorksheetPrintLabel> Labels { get; } = [];

            internal bool TryQueue(CellAddress address, int column, WorksheetPrintLabel label)
            {
                if (column < 0) return false;
                float left = label.Bounds.Left;
                float right = label.Bounds.Right;
                float desiredLeft = label.Bounds.Left + label.Plan.TextLeft;
                float desiredRight = label.Bounds.Left + label.Plan.TextRight;
                for (int next = column - 1; next >= 0 && left > desiredLeft; next--)
                {
                    if (columns[next] != columns[next + 1] - 1 || !Vacant(next)) break;
                    left = columnRight(next - 1);
                }
                for (int next = column + 1; next < columns.Length && right < desiredRight; next++)
                {
                    if (columns[next] != columns[next - 1] + 1 || !Vacant(next)) break;
                    right = columnRight(next);
                }
                if (left == label.Bounds.Left && right == label.Bounds.Right) return false;
                Labels.Add(label with { Clip = label.Bounds with { Left = left, Right = right } });
                return true;

                bool Vacant(int index) => WorksheetCellTextLayout.CanOverflowInto(sheet, calculator,
                    new(address.Row, columns[index]), _sparklines ??= WorkbookSparklines.Destinations(sheet).ToHashSet());
            }
        }

        private static IEnumerable<(int Start, int Length)> VisibleRuns(int[] indices, int first, int last)
        {
            int start = -1;
            for (int index = 0; index <= indices.Length; index++)
            {
                if (index < indices.Length && indices[index] >= first && indices[index] <= last)
                {
                    if (start < 0) start = index;
                }
                else if (start >= 0)
                {
                    yield return (start, index - start);
                    start = -1;
                }
            }
        }

        private static CellRange PrintableExtent(Worksheet sheet, WorksheetRowVisibility visibility, WorkbookCalculation calculator,
            WorksheetColumnVisibility? columns = null)
        {
            int top = CellAddress.RowCount, left = CellAddress.ColumnCount, bottom = -1, right = -1;
            foreach (var address in sheet.Cells.Keys.Concat(calculator.CalculatedDestinations(sheet.Id)).Concat(WorkbookSparklines.Destinations(sheet)))
                if (visibility.IsVisible(address.Row) && columns?.IsVisible(address.Column) != false)
                    Include(address.Row, address.Column, address.Row, address.Column);
            foreach (var merge in sheet.Merges)
            {
                var range = merge.Range;
                if (visibility.CountBefore(range.Top) < visibility.CountBefore(range.Bottom + 1) &&
                    (columns is null || columns.CountBefore(range.Left) < columns.CountBefore(range.Right + 1)))
                    Include(range.Top, range.Left, range.Bottom, range.Right);
            }
            return bottom < 0 ? default : new(new(top, left), new(bottom, right));

            void Include(int minRow, int minColumn, int maxRow, int maxColumn)
            {
                top = Math.Min(top, minRow);
                left = Math.Min(left, minColumn);
                bottom = Math.Max(bottom, maxRow);
                right = Math.Max(right, maxColumn);
            }
        }

        /// <summary>Partitions visible indices, projecting repeating titles before each page's body.</summary>
        private readonly record struct PrintAxis(int First, int End, int RepeatFirst, int RepeatEnd)
        {
            private int Repeated => RepeatEnd - RepeatFirst;
            private int BodyBeforeTitles => Repeated == 0 ? End - First : Math.Clamp(RepeatFirst - First, 0, End - First);
            private int Body => BodyBeforeTitles + (Repeated == 0 ? 0 : Math.Clamp(End - RepeatEnd, 0, End - First));

            internal double FitSpan(int pages, float unit, float heading) =>
                heading + Math.Max(1, Repeated + Divide(Body, pages)) * unit;

            internal int Capacity(double measured, double scale, float unit, float heading)
            {
                int available = (int)Math.Floor((measured / scale - heading) / unit + 1e-7) - Repeated;
                return available >= (Body > 0 ? 1 : 0) ? available : -1;
            }

            internal int Pages(int capacity) => Body == 0 ? 1 : Divide(Body, capacity);

            internal int[] Indices(int page, int capacity)
            {
                int offset = page * capacity;
                var indices = new int[Repeated + Math.Min(capacity, Body - offset)];
                for (int index = 0; index < Repeated; index++) indices[index] = RepeatFirst + index;
                for (int index = Repeated; index < indices.Length; index++)
                {
                    int bodyIndex = offset + index - Repeated;
                    indices[index] = bodyIndex < BodyBeforeTitles ? First + bodyIndex :
                        Math.Max(First, RepeatEnd) + bodyIndex - BodyBeforeTitles;
                }
                return indices;
            }

            private static int Divide(int value, int divisor) => (value + divisor - 1) / divisor;
        }
    }
}
