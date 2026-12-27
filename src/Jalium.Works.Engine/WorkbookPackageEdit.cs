using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal readonly record struct WorkbookCellPatch(CellAddress Address, bool Content, bool Style, bool RichText = false, bool Cache = false);

internal sealed record WorkbookDataTablePackageEdit(ImmutableArray<WorksheetDataTable> Before, ImmutableArray<WorksheetDataTable> After);

internal sealed record WorkbookDrawingAppends(ImmutableArray<WorksheetChart> Charts, ImmutableArray<WorksheetDrawing> Shapes);

internal sealed record WorkbookPackageEdit(
    ImmutableDictionary<Guid, ImmutableArray<WorkbookCellPatch>> Cells, ImmutableDictionary<Guid, WorkbookGridPatch> Grids,
    int FormulaCount, bool NeedsRecalculation,
    bool StylesChanged, bool ChangeCalculationChain, bool UpdateFormulaCaches, ImmutableArray<CompatibilityNotice> Notices,
    WorkbookTablePackageEdit? TableSettings, ImmutableDictionary<Guid, WorkbookSharedFormulaPatch> SharedFormulas,
    ImmutableHashSet<Guid> PrintAreas, ImmutableHashSet<Guid> PrintMedia, ImmutableHashSet<Guid> PrintBreaks,
    WorkbookCalculationMode CalculationMode, bool ManualCalculationStatusChanged,
    ImmutableDictionary<Guid, WorkbookDataTablePackageEdit> DataTables, ImmutableHashSet<Guid> Scenarios, WorkbookDefinedNamePackageEdit? DefinedNames,
    ImmutableDictionary<Guid, WorkbookDrawingAppends> DrawingAppends)
{
    private const int MaximumCalculatedFormulas = 20_000;

    internal WorkbookPackageLayout SavedLayout(WorkbookPackageLayout source)
    {
        var sheets = (DefinedNames?.Layout ?? source).Worksheets.ToBuilder();
        foreach (var (id, cells) in Cells)
        {
            var sheet = sheets[id];
            var rewritten = cells.Where(cell => cell.Content).Select(cell => cell.Address).ToArray();
            sheets[id] = sheet with
            {
                RichTextCells = sheet.RichTextCells.Except(rewritten).Union(cells.Where(cell => cell.RichText).Select(cell => cell.Address)),
                UnsupportedRichTextCells = sheet.UnsupportedRichTextCells.Except(rewritten),
                SharedFormulas = SharedFormulas.TryGetValue(id, out var patch) ? patch.Layout : sheet.SharedFormulas,
                Structure = sheet.Structure with
                {
                    LastRow = Math.Max(sheet.Structure.LastRow, cells.Max(cell => cell.Address.Row)),
                    LastColumn = Math.Max(sheet.Structure.LastColumn, cells.Max(cell => cell.Address.Column))
                }
            };
        }
        foreach (var (id, grid) in Grids)
        {
            var sheet = sheets[id];
            sheets[id] = sheet with { Structure = sheet.Structure with
            {
                LastRow = grid.Rows.IsEmpty ? sheet.Structure.LastRow : Math.Max(sheet.Structure.LastRow, grid.Rows.Max(row => row.Index)),
                LastColumn = grid.Columns.IsEmpty ? sheet.Structure.LastColumn : Math.Max(sheet.Structure.LastColumn, grid.Columns.Max(col => col.Index))
            } };
        }
        foreach (var (id, edit) in DataTables)
        {
            var sheet = sheets[id];
            var oldAnchors = edit.Before.Select(table => table.Output.Start);
            var anchors = edit.After.Select(table => table.Output.Start).ToImmutableHashSet();
            var oldRanges = edit.Before.Select(table => table.Output).ToHashSet();
            sheets[id] = sheet with
            {
                ProtectedCells = sheet.ProtectedCells.Except(oldAnchors).Union(anchors),
                ModeledDataTables = anchors,
                ProtectedRanges = [.. sheet.ProtectedRanges.Where(range => !oldRanges.Contains(range)), .. edit.After.Select(table => table.Output)],
                Structure = sheet.Structure with
                {
                    LastRow = Math.Max(sheet.Structure.LastRow, edit.After.Select(table => table.Output.Bottom).DefaultIfEmpty(-1).Max()),
                    LastColumn = Math.Max(sheet.Structure.LastColumn, edit.After.Select(table => table.Output.Right).DefaultIfEmpty(-1).Max())
                }
            };
        }
        return source with { FormulaCount = FormulaCount, Worksheets = sheets.ToImmutable(),
            ManualCalculation = CalculationMode == WorkbookCalculationMode.Manual };
    }

    internal static WorkbookPackageEdit? ForChanges(WorkbookDocument previous, WorkbookDocument current, WorkbookPackageLayout source,
        out CompatibilityNotice? blocked, bool keepEmpty = false)
    {
        blocked = null;
        if (!source.CanPreserveIdentity) return null;
        if (previous.Sheets.Length != current.Sheets.Length ||
            current with { Sheets = previous.Sheets, DefinedNames = previous.DefinedNames, DelimitedImports = previous.DelimitedImports,
                DataModel = previous.DataModel, CalculationMode = previous.CalculationMode, CalculationRevision = previous.CalculationRevision,
                ReferenceStyle = previous.ReferenceStyle, PrecisionAsDisplayed = previous.PrecisionAsDisplayed } != previous)
            return null;
        var definedNames = WorkbookDefinedNamePackageEdit.Create(previous, current, source);
        previous = definedNames?.Baseline ?? previous;
        source = definedNames?.Layout ?? source;
        if (!WorkbookTablePackageEdit.TryCreate(previous, current, source, out var tables, out blocked))
            return null;
        var expectedNames = tables?.References.RewriteNames(previous.DefinedNames) ?? previous.DefinedNames;
        if (!expectedNames.SequenceEqual(current.DefinedNames))
            return null;

        var changed = ImmutableDictionary.CreateBuilder<Guid, ImmutableArray<WorkbookCellPatch>>();
        var grids = ImmutableDictionary.CreateBuilder<Guid, WorkbookGridPatch>();
        var shared = ImmutableDictionary.CreateBuilder<Guid, WorkbookSharedFormulaPatch>();
        var printAreas = ImmutableHashSet.CreateBuilder<Guid>();
        var printMedia = ImmutableHashSet.CreateBuilder<Guid>();
        var printBreaks = ImmutableHashSet.CreateBuilder<Guid>();
        var dataTables = ImmutableDictionary.CreateBuilder<Guid, WorkbookDataTablePackageEdit>();
        var scenarios = ImmutableHashSet.CreateBuilder<Guid>();
        var drawingAppends = ImmutableDictionary.CreateBuilder<Guid, WorkbookDrawingAppends>();
        var notices = ImmutableArray.CreateBuilder<CompatibilityNotice>();
        if (definedNames is not null) notices.Add(WorkbookDefinedNamePackageEdit.Notice);
        var recorded = tables is null ? WorkbookCellEdits.Between(previous, current)?.ToLookup(item => item.SheetId) : null;
        var callableNames = WorkbookCalculation.PotentialCallableNames(current.DefinedNames.Select(item => (item.Name, item.Formula)));
        int formulaCount = source.FormulaCount;
        bool precisionChanged = current.PrecisionAsDisplayed != previous.PrecisionAsDisplayed;
        bool settingsChanged = current.CalculationMode != previous.CalculationMode || current.CalculationRevision != previous.CalculationRevision ||
            current.ReferenceStyle != previous.ReferenceStyle || precisionChanged;
        bool manual = current.CalculationMode == WorkbookCalculationMode.Manual;
        bool manualCalculationStatusChanged = false;
        bool needsRecalculation = definedNames is not null || tables?.NeedsCalculation == true || current.CalculationMode != previous.CalculationMode && !manual ||
            precisionChanged;
        bool stylesChanged = false;
        bool formulasChanged = definedNames is not null || tables is not null && !tables.References.IsEmpty;
        bool rebuildFormulas = false;
        for (int index = 0; index < current.Sheets.Length; index++)
        {
            var sheet = current.Sheets[index];
            var baseline = previous.Sheets[index];
            if (ReferenceEquals(sheet, baseline)) continue;
            var projected = tables is null ? baseline : tables.ProjectDependencies(baseline, sheet);
            if (projected is null) return null;
            var gridSheet = sheet;
            if (sheet.Charts.Length < projected.Charts.Length || sheet.Drawings.Length < projected.Drawings.Length)
                return null;
            if (sheet.Charts.Length > projected.Charts.Length || sheet.Drawings.Length > projected.Drawings.Length)
            {
                var charts = sheet.Charts.Slice(projected.Charts.Length, sheet.Charts.Length - projected.Charts.Length);
                var shapes = sheet.Drawings.Slice(projected.Drawings.Length, sheet.Drawings.Length - projected.Drawings.Length);
                if (source.Worksheets.GetValueOrDefault(sheet.Id)?.Structure.DrawingAppendOrder is not { } order ||
                    order + charts.Length + shapes.Length > 256 ||
                    charts.Any(chart => chart.Pivot is not null) ||
                    shapes.Any(shape => shape.Kind == WorksheetDrawingKind.Picture || shape.Hyperlink is not null) ||
                    !charts.Select(chart => chart.DrawingOrder).Concat(shapes.Select(shape => shape.DrawingOrder)).Order()
                        .SequenceEqual(Enumerable.Range(order, charts.Length + shapes.Length)))
                {
                    if (shapes.All(shape => shape.Kind != WorksheetDrawingKind.Picture))
                        blocked = Loss(shapes.IsEmpty ? "XLS-PACKAGE-CHART-APPEND" : "XLS-PACKAGE-SHAPE-APPEND",
                            sheet.Name, "源绘图的位置或关系无法安全扩展。可将带有新绘图对象的工作簿另存为兼容副本。");
                    return null;
                }
                drawingAppends.Add(sheet.Id, new(charts, shapes));
                gridSheet = sheet with
                {
                    Charts = charts.IsEmpty ? sheet.Charts : sheet.Charts.Slice(0, projected.Charts.Length),
                    Drawings = shapes.IsEmpty ? sheet.Drawings : sheet.Drawings.Slice(0, projected.Drawings.Length)
                };
            }
            var priorPrint = projected.PrintSettings ?? new WorksheetPrintSettings();
            var printing = sheet.PrintSettings;
            bool printAreaChanged = !(printing?.PrintAreas ?? []).SequenceEqual(priorPrint.PrintAreas);
            bool printMediaChanged = printing is not null && (printing.Paper != priorPrint.Paper || printing.CustomPaper != priorPrint.CustomPaper ||
                printing.Orientation != priorPrint.Orientation || printing.Margins != priorPrint.Margins ||
                printing.FitToPages != priorPrint.FitToPages || printing.ScalePercent != priorPrint.ScalePercent ||
                printing.FitWidth != priorPrint.FitWidth || printing.FitHeight != priorPrint.FitHeight);
            bool rowBreaksChanged = !(printing?.ManualRowBreaks ?? []).AsSpan().SequenceEqual(priorPrint.ManualRowBreaks.AsSpan());
            bool columnBreaksChanged = !(printing?.ManualColumnBreaks ?? []).AsSpan().SequenceEqual(priorPrint.ManualColumnBreaks.AsSpan());
            bool patchPrinting = printAreaChanged || printMediaChanged || rowBreaksChanged || columnBreaksChanged;
            if (patchPrinting)
            {
                if (printing is null || printing with { PrintAreas = priorPrint.PrintAreas, Paper = priorPrint.Paper,
                    CustomPaper = priorPrint.CustomPaper, Orientation = priorPrint.Orientation, Margins = priorPrint.Margins,
                    FitToPages = priorPrint.FitToPages, ScalePercent = priorPrint.ScalePercent,
                    FitWidth = priorPrint.FitWidth, FitHeight = priorPrint.FitHeight,
                    ManualRowBreaks = priorPrint.ManualRowBreaks, ManualColumnBreaks = priorPrint.ManualColumnBreaks } != priorPrint)
                    return null;
                source.Worksheets.TryGetValue(sheet.Id, out var printLayout);
                if (printAreaChanged && printLayout?.CanPatchPrintAreas != true)
                {
                    blocked = Loss("XLS-PACKAGE-PRINT-AREA", sheet.Name, "源打印区域无法确定。可将更改后的区域保存为独立副本。");
                    return null;
                }
                if (printMediaChanged && printLayout?.CanPatchPrintMedia != true)
                {
                    blocked = Loss("XLS-PACKAGE-PRINT-MEDIA", sheet.Name, "源文件的纸张、边距、缩放或尺寸扩展无法安全更新。可将新设置保存为独立副本。");
                    return null;
                }
                if (rowBreaksChanged && printLayout?.CanPatchRowBreaks != true ||
                    columnBreaksChanged && printLayout?.CanPatchColumnBreaks != true)
                {
                    blocked = Loss("XLS-PACKAGE-PRINT-BREAKS", sheet.Name, "源分页符无法安全更新。可将新分页另存为独立副本。");
                    return null;
                }
                if (printAreaChanged) printAreas.Add(sheet.Id);
                if (printMediaChanged) printMedia.Add(sheet.Id);
                if (rowBreaksChanged || columnBreaksChanged) printBreaks.Add(sheet.Id);
            }
            if (sheet with { Cells = baseline.Cells, FrozenPane = baseline.FrozenPane, SplitView = baseline.SplitView,
                Viewport = baseline.Viewport, AutomaticRowHeights = baseline.AutomaticRowHeights, RowHeights = baseline.RowHeights,
                ColumnWidths = baseline.ColumnWidths, ManuallyHiddenRows = baseline.ManuallyHiddenRows,
                ManuallyHiddenColumns = baseline.ManuallyHiddenColumns, Charts = projected.Charts,
                Drawings = baseline.Drawings, DrawingPassthrough = baseline.DrawingPassthrough, DataTables = baseline.DataTables,
                ScenarioSet = baseline.ScenarioSet,
                PrintSettings = patchPrinting ? projected.PrintSettings : sheet.PrintSettings } != projected ||
                WorkbookGridPatch.Create(projected, gridSheet) is not { } grid)
                return null;

            var addresses = recorded is null
                ? ChangedCells(baseline.Cells, sheet.Cells).ToImmutableArray()
                : [.. recorded[sheet.Id].SelectMany(item => item.Addresses).Distinct()
                    .Where(address => baseline.Cells.GetValueOrDefault(address) != sheet.Cells.GetValueOrDefault(address))];
            bool changedDataTables = !baseline.DataTables.AsSpan().SequenceEqual(sheet.DataTables.AsSpan());
            if (baseline.ScenarioSet != sheet.ScenarioSet)
            {
                if (!source.Worksheets.TryGetValue(sheet.Id, out var scenarioSheet) || !scenarioSheet.CanPatchScenarios)
                {
                    blocked = Loss("XLS-PACKAGE-SCENARIO", sheet.Name, "源工作表包含无法安全替换的原生方案。可将方案编辑另存为兼容副本。");
                    return null;
                }
                scenarios.Add(sheet.Id);
                OpenXmlFormat.PreviewScenarioValues([sheet], notices);
            }
            if (addresses.IsEmpty && grid.IsEmpty && !changedDataTables) continue;
            if (!source.Worksheets.TryGetValue(sheet.Id, out var native) || !native.OrderedCoordinates)
            {
                blocked = Loss("XLS-PACKAGE-COORDINATES", sheet.Name, "工作表的源单元格定位需要重建。编辑副本将按当前可读取的工作表保存。");
                return null;
            }
            if (changedDataTables)
            {
                var edit = new WorkbookDataTablePackageEdit(baseline.DataTables, sheet.DataTables);
                if (!CanPatchDataTables(native, edit))
                {
                    blocked = Loss("XLS-PACKAGE-DATA-TABLE", sheet.Name, "模拟运算表与源文件中的特殊单元格重叠。可将变更另存为兼容副本。");
                    return null;
                }
                dataTables.Add(sheet.Id, edit);
                bool definitionsChanged = edit.Before.Length != edit.After.Length ||
                    edit.Before.Zip(edit.After).Any(pair => !pair.First.HasSameDefinition(pair.Second));
                formulasChanged |= definitionsChanged;
                needsRecalculation |= definitionsChanged;
                formulaCount += edit.After.Length - edit.Before.Length;
            }
            if (!grid.Columns.IsEmpty && !native.OrderedColumnRanges)
            {
                blocked = Loss("XLS-PACKAGE-COLUMN-COORDINATES", sheet.Name, "源工作表的列范围重叠或坐标无效。列编辑需要另存为副本。");
                return null;
            }
            if (grid.ChangesRowVisibility && (native.DefaultRowsHidden || native.UnmodeledRowFilters ||
                native.NativeAdvancedFilter && !WorksheetFilters.HasActive(baseline)) &&
                grid.Rows.Any(row => row.Visibility && sheet.ManuallyHiddenRows.BinarySearch(row.Index) < 0))
            {
                blocked = Loss("XLS-PACKAGE-ROW-VISIBILITY", sheet.Name, "源文件的行可见性还依赖无法区分的筛选或默认隐藏设置。显示这些行需要另存副本。");
                return null;
            }
            if (grid.ChangesVisibility && !native.CanUpdateManualVisibility)
            {
                blocked = Loss("XLS-PACKAGE-MANUAL-VISIBILITY", sheet.Name, "源文件的手动隐藏记录无法安全更新。可将行列编辑另存为副本。");
                return null;
            }
            if (!grid.IsEmpty)
            {
                grids.Add(sheet.Id, grid);
                needsRecalculation |= grid.ChangesRowVisibility;
            }
            if (addresses.IsEmpty) continue;

            int richChanges = 0;
            CellAddress firstRich = default;
            var patches = ImmutableArray.CreateBuilder<WorkbookCellPatch>(addresses.Length);
            foreach (var address in addresses)
            {
                var oldCell = baseline.Cells.GetValueOrDefault(address);
                var newCell = sheet.Cells.GetValueOrDefault(address);
                // Changing vm requires updating the shared metadata, structures, values and image relationships together.
                if (oldCell?.RichValue != newCell?.RichValue) return null;
                bool valueChanged = Cell.ContentChanged(oldCell, newCell) || oldCell?.ImportedCache != newCell?.ImportedCache ||
                    oldCell?.ImportedCacheKind != newCell?.ImportedCacheKind;
                bool content = valueChanged || oldCell?.RichText != newCell?.RichText;
                bool style = oldCell?.Style != newCell?.Style && (newCell is not null || !content);
                bool cache = newCell?.IsFormula == true && oldCell?.CalculatedCache != newCell.CalculatedCache;
                manualCalculationStatusChanged |= manual && newCell?.IsFormula == true &&
                    (oldCell?.FormulaResultUnverified == true) != newCell.FormulaResultUnverified;
                if (cache && (native.ModeledDynamicFormulas.Contains(address) || newCell?.CalculatedCache?.Array is not null ||
                    oldCell?.CalculatedCache?.Array is not null || oldCell?.ImportedArrayCache is not null))
                    rebuildFormulas = true;
                if (cache && !content && !rebuildFormulas &&
                    (native.ProtectedCells.Contains(address) || native.ProtectedRanges.Any(range => range.Contains(address))))
                {
                    blocked = Loss("XLS-PACKAGE-FORMULA-CACHE", $"{sheet.Name}!{address}", "源公式包含扩展信息，重算结果需要另存为兼容副本。");
                    return null;
                }
                stylesChanged |= style;
                needsRecalculation |= valueChanged || style && current.PrecisionAsDisplayed &&
                    WorksheetNumberFormatting.GetCode(oldCell?.Style) != WorksheetNumberFormatting.GetCode(newCell?.Style);
                if (content || style || cache)
                    patches.Add(new(address, content, style, content && newCell?.RichText is not null, cache));
                if (!content) continue;
                string location = $"{sheet.Name}!{address}";
                if (native.ModeledDynamicFormulas.Contains(address)) rebuildFormulas = true;
                else if ((!changedDataTables || sheet.DataTableAt(address) is not null || baseline.DataTableAt(address) is null) &&
                    (native.ProtectedCells.Contains(address) || native.ProtectedRanges.Any(range => range.Contains(address))))
                {
                    blocked = Loss("XLS-PACKAGE-CELL-EXTENSION", location, "此单元格的共享公式、数组或扩展数据需要重建。相关源结构随原件保留。");
                    return null;
                }
                if (newCell is { IsFormula: true } && WorkbookCalculation.IsSpillCandidate(newCell.Input, callableNames))
                    rebuildFormulas = true;
                bool hadFormula = oldCell?.IsFormula == true, hasFormula = newCell?.IsFormula == true;
                formulasChanged |= (hadFormula || hasFormula) && Cell.ContentChanged(oldCell, newCell);
                formulaCount += (hasFormula ? 1 : 0) - (hadFormula ? 1 : 0);
                if (native.UnsupportedRichTextCells.Contains(address) || native.RichTextCells.Contains(address) && newCell?.RichText is null)
                {
                    if (richChanges == 0) firstRich = address;
                    richChanges++;
                }
            }
            if (richChanges != 0)
                notices.Add(Loss("XLS-PACKAGE-RICH-TEXT", $"{sheet.Name}!{firstRich}",
                    $"已编辑的 {richChanges} 个富文本单元格将保存为新内容，其中原有的字符级格式仅随原件保留。"));
            if (patches.Count == 0) continue;
            var cellPatches = patches.ToImmutable();
            if (WorkbookSharedFormulaPatch.ForChanges(native.SharedFormulas, cellPatches) is { } sharedPatch)
                shared.Add(sheet.Id, sharedPatch);
            changed.Add(sheet.Id, cellPatches);
        }
        if ((!keepEmpty && definedNames is null && changed.Count == 0 && grids.Count == 0 && tables is null && printAreas.Count == 0 &&
            printMedia.Count == 0 && printBreaks.Count == 0 && current.DataModel == previous.DataModel &&
            !settingsChanged && !manualCalculationStatusChanged && dataTables.Count == 0 && scenarios.Count == 0 && drawingAppends.Count == 0) ||
            rebuildFormulas) return null;
        if (stylesChanged && !source.CanChangeStyles)
        {
            blocked = Loss("XLS-PACKAGE-STYLE-TABLE", source.StylesPart ?? "单元格格式", "源样式表无法安全扩展。格式编辑需要另存副本。");
            return null;
        }
        if (formulasChanged && !source.CanChangeFormulas)
        {
            blocked = Loss("XLS-PACKAGE-CALC-CHAIN", "计算链", "源计算链包含额外关系，公式修改需要另存重建副本。");
            return null;
        }

        bool hasFormulas = needsRecalculation && formulaCount > 0;
        bool updateCaches = hasFormulas && formulaCount <= MaximumCalculatedFormulas && !manual &&
            !source.HostCalculation && current.ExternalLinks.IsEmpty && current.Sheets.All(sheet => sheet.ArrayFormulas.IsEmpty) &&
            (current.CalculationMode != WorkbookCalculationMode.Automatic || current.Sheets.All(sheet =>
                sheet.DataTables.IsEmpty || source.Worksheets.TryGetValue(sheet.Id, out var layout) &&
                CanPatchDataTables(layout, new(previous.Sheets.First(item => item.Id == sheet.Id).DataTables, sheet.DataTables))));
        if (hasFormulas)
        {
            string message = manual
                ? "手动计算模式保留上次公式结果，并记录待重算状态。"
                : updateCaches ? "更新可计算的普通公式缓存，并清除无法确认有效性的普通公式缓存。Excel 打开时会重新计算。"
                : "保留源公式及已有缓存。Excel 打开时会重新计算工作簿。";
            notices.Add(new("XLS-PACKAGE-RECALC", "公式缓存", updateCaches ? CompatibilityImpact.Information : CompatibilityImpact.Limited, message));
        }
        if (!current.DataConnections.IsEmpty || current.Sheets.Any(sheet => sheet.AdvancedFilter is { IsActive: true } ||
            WorksheetFilters.Active(sheet).Any() || !sheet.PivotTables.IsEmpty))
            notices.Add(new("XLS-PACKAGE-REFRESH", "筛选与数据源", CompatibilityImpact.Limited,
                "筛选结果与数据透视缓存随原包保留。可在 Excel 中重新应用筛选或刷新数据。"));
        if (current.Sheets.Any(sheet => printMedia.Contains(sheet.Id) && sheet.PrintSettings?.CustomPaper is not null))
            notices.Add(OpenXmlFormat.CustomWorksheetPaperNotice());
        if (drawingAppends.Values.Any(append => !append.Charts.IsEmpty))
            notices.Add(new("XLS-PACKAGE-CHART-APPEND", "Excel 工作簿", CompatibilityImpact.Information,
                "保存将在原包添加图表和数据引用，保留现有绘图对象及关联部件。"));
        if (drawingAppends.Values.Any(append => !append.Shapes.IsEmpty))
            notices.Add(new("XLS-PACKAGE-SHAPE-APPEND", "Excel 工作簿", CompatibilityImpact.Information,
                "保存将在原包添加可编辑图形，保留现有绘图对象及关联部件。"));
        return new(changed.ToImmutable(), grids.ToImmutable(), Math.Max(0, formulaCount), needsRecalculation, stylesChanged, formulasChanged,
            updateCaches, notices.ToImmutable(), tables, shared.ToImmutable(), printAreas.ToImmutable(), printMedia.ToImmutable(),
            printBreaks.ToImmutable(), current.CalculationMode, manualCalculationStatusChanged, dataTables.ToImmutable(), scenarios.ToImmutable(), definedNames,
            drawingAppends.ToImmutable());
    }

    private static bool CanPatchDataTables(WorksheetPackageLayout native, WorkbookDataTablePackageEdit edit)
    {
        if (edit.Before.Any(table => !native.ModeledDataTables.Contains(table.Output.Start))) return false;
        var known = edit.Before.Select(table => table.Output).ToHashSet();
        foreach (var table in edit.Before.Concat(edit.After))
        {
            if (native.ProtectedRanges.Any(range => range.Intersects(table.Output) && !known.Contains(range))) return false;
            if (native.ProtectedCells.Any(cell => table.Output.Contains(cell) && !native.ModeledDataTables.Contains(cell))) return false;
        }
        return true;
    }

    internal static IEnumerable<CompatibilityNotice> RebuildNotices(WorkbookPackageLayout source, WorkbookDocument workbook)
    {
        foreach (var sheet in workbook.Sheets)
        {
            if (!source.Worksheets.TryGetValue(sheet.Id, out var layout)) continue;
            if (layout.UnsupportedRichTextCells.Count != 0)
                yield return Loss("XLS-PACKAGE-REBUILD-RICH-TEXT", sheet.Name,
                    $"重建工作表会省略 {layout.UnsupportedRichTextCells.Count} 个单元格的注音、罕用字符效果或扩展格式。");
            if (layout.UnmodeledCells)
                yield return Loss("XLS-PACKAGE-REBUILD-CELL-EXTENSIONS", sheet.Name,
                    "重建工作表可能省略无法写回的单元格数据、公式结构或扩展属性。");
        }
        if (source.UnmodeledStyles)
            yield return Loss("XLS-PACKAGE-REBUILD-STYLE-EXTENSIONS", source.StylesPart ?? "单元格格式",
                "重建样式表可能省略源样式的扩展属性或原生表格样式定义。");
    }

    private static IEnumerable<CellAddress> ChangedCells(ImmutableDictionary<CellAddress, Cell> before,
        ImmutableDictionary<CellAddress, Cell> after)
    {
        if (ReferenceEquals(before, after)) yield break;
        foreach (var (address, cell) in before)
            if (after.GetValueOrDefault(address) != cell) yield return address;
        foreach (var address in after.Keys)
            if (!before.ContainsKey(address)) yield return address;
    }

    private static CompatibilityNotice Loss(string code, string location, string message) =>
        new(code, location, CompatibilityImpact.PotentialLoss, message);
}
