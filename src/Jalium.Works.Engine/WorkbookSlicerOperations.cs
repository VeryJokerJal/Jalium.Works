using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public sealed record RefreshWorkbookSlicer(Guid Id) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [Id];
    internal override OfficeDocument Apply(OfficeDocument document) => document is WorkbookDocument workbook
        ? WorkbookSlicers.Refresh(workbook, Id) : throw new InvalidOperationException("当前文档不是工作簿。");
}

internal sealed record WorksheetSlicerFilter(WorkbookSlicerCriterion Criteria) : WorksheetFilterCriteria;

public static partial class WorkbookSlicers
{
    internal sealed record PivotSlicerTest(int Field, bool UsesRawDate, Func<FormulaValue, bool> Accept,
        Func<WorkbookPivotSourceRecord, FormulaValue> Read)
    {
        internal bool Matches(WorkbookPivotSourceRecord record) => Accept(Read(record));
    }

    internal static ImmutableArray<PivotSlicerTest> PivotTests(WorkbookPivotDefinition definition,
        WorkbookPivotCache layout, WorkbookPivotCache raw, ImmutableArray<WorkbookSlicerCriterion> criteria)
    {
        if (criteria.IsDefaultOrEmpty) return [];
        var tests = ImmutableArray.CreateBuilder<PivotSlicerTest>(criteria.Length);
        foreach (var criterion in criteria)
        {
            bool date = criterion.Dates is not null;
            int field = FieldIndex(date ? raw.Fields : layout.Fields, criterion.Field);
            if (field < 0) continue;
            var check = Compile(criterion, raw.DateSystem);
            tests.Add(new(field, date, check, date
                ? record => raw.Records[record.Row - definition.Source.Range.Top - 1].Values[field]
                : record => record.Values[field]));
        }
        return tests.ToImmutable();
    }

    internal static ImmutableArray<WorksheetFilter> TableFilters(WorkbookDocument workbook, Worksheet sheet)
    {
        if (workbook.Slicers.IsEmpty) return [];
        var filters = ImmutableArray.CreateBuilder<WorksheetFilter>();
        foreach (var table in sheet.Tables)
        {
            var columns = TableCriteria(workbook, sheet.Id, table);
            if (!columns.IsEmpty)
                filters.Add(new(table.FilterRange, [.. columns.Select(item => new WorksheetFilterColumn(item.Column, new WorksheetSlicerFilter(item.Criterion)))]));
        }
        return filters.ToImmutable();
    }

    internal static ImmutableArray<(int Column, WorkbookSlicerCriterion Criterion)> TableCriteria(WorkbookDocument workbook,
        Guid sheetId, WorkbookTable table, Guid? except = null) =>
        [.. Criteria(workbook, new(sheetId, table.Id, WorkbookSlicerTargetKind.Table), except)
            .Select(criterion => (Column: FieldIndex([.. table.Columns.Select(column => column.Title)], criterion.Field), Criterion: criterion))
            .Where(item => item.Column >= 0)];

    public static WorkbookSlicerState State(WorkbookDocument workbook, Guid id) => State(workbook, Find(workbook, id));

    internal static WorkbookSlicerState State(WorkbookDocument workbook, WorkbookSlicer slicer, bool requireData = false)
    {
        var values = new Dictionary<FormulaValue, bool>(MemberEquality);
        var calculation = new WorkbookCalculation(workbook);
        DateOnly? first = null, last = null;
        foreach (var link in slicer.Connections)
        {
            if (Resolve(workbook, link) is not { } target) continue;
            if (target.Pivot is { } pivot)
            {
                var raw = pivot.Cache;
                var layout = WorkbookPivots.LayoutCache(pivot.Definition, raw);
                int field = FieldIndex(slicer.Kind == WorkbookSlicerKind.Timeline ? raw.Fields : layout.Fields, slicer.Field);
                if (field < 0) continue;
                var others = PivotTests(pivot.Definition, layout, raw, Criteria(workbook, link, slicer.Id));
                foreach (var record in slicer.Kind == WorkbookSlicerKind.Timeline ? raw.Records : layout.Records)
                {
                    if (record.Values.All(value => value.Kind == FormulaValueKind.Blank)) continue;
                    var placed = layout.Records[record.Row - pivot.Definition.Source.Range.Top - 1];
                    Add(record.Values[field], others.All(test => test.Matches(placed)));
                }
                if (!requireData && slicer.Kind == WorkbookSlicerKind.Members)
                    foreach (var value in WorkbookPivots.MembersFor(layout, field, includeMissing: true)) values.TryAdd(value, false);
                if (slicer.Kind == WorkbookSlicerKind.Members)
                    foreach (var item in pivot.Definition.CalculatedItems.Where(item => item.Field == field)) Add(FormulaValue.String(item.Name), true);
            }
            else if (target.Table is { } table)
            {
                int field = FieldIndex([.. table.Columns.Select(column => column.Title)], slicer.Field);
                if (field < 0) continue;
                var others = TableCriteria(workbook, target.Sheet.Id, table, slicer.Id)
                    .Select(item => (item.Column, Predicate: Compile(item.Criterion, workbook.DateSystem))).ToArray();
                for (int row = table.FirstDataRow; row <= table.LastDataRow; row++)
                {
                    var address = new CellAddress(row, table.Range.Left + field);
                    var value = calculation.Value(target.Sheet.Id, address);
                    Add(value, others.All(test => test.Predicate(calculation.Value(target.Sheet.Id, new(row, table.Range.Left + test.Column)))));
                }
            }
        }
        if (slicer.Kind == WorkbookSlicerKind.Timeline)
            return new(slicer, [], first is { } start && last is { } end ? new(start, end) : null);

        var selected = slicer.SelectedItems.ToHashSet(MemberEquality);
        if (!requireData)
            foreach (var value in selected) values.TryAdd(value, false);
        var sorted = values.OrderBy(pair => pair.Key.Kind == FormulaValueKind.Blank)
            .ThenBy(pair => pair.Key.Kind).ThenBy(pair => pair.Key.Number).ThenBy(pair => pair.Key.Text, StringComparer.OrdinalIgnoreCase);
        return new(slicer, [.. sorted.Select(pair => new WorkbookSlicerItem(pair.Key, selected.Count == 0 || selected.Contains(pair.Key), pair.Value))], null);

        void Add(FormulaValue value, bool hasData)
        {
            if (slicer.Kind == WorkbookSlicerKind.Members)
            {
                if (values.Count == MaximumMembers && !values.ContainsKey(value)) throw new WorksheetPivotException("切片器的项目数量超出缓存预算。");
                values[value] = values.GetValueOrDefault(value) || hasData;
            }
            else if (CalendarDate(value, workbook.DateSystem) is { } day)
            {
                if (first is null || day < first) first = day;
                if (last is null || day > last) last = day;
            }
        }
    }

    internal static WorkbookSlicer Find(WorkbookDocument workbook, Guid id) =>
        workbook.Slicers.FirstOrDefault(slicer => slicer.Id == id) ?? throw new WorksheetPivotException("找不到切片器或时间线。");

    internal static WorkbookDocument Set(WorkbookDocument workbook, Guid id, WorkbookSlicer? slicer)
    {
        var prior = workbook.Slicers.FirstOrDefault(item => item.Id == id);
        if (prior == slicer) return workbook;
        if (slicer is not null && slicer.Id != id) throw new InvalidDataException("切片器标识不一致。");
        var result = workbook with
        {
            Slicers = prior is null ? workbook.Slicers.Add(slicer!) :
                slicer is null ? workbook.Slicers.Remove(prior) : workbook.Slicers.Replace(prior, slicer)
        };
        Validate(result);
        var oldViews = prior?.Views ?? [];
        var newViews = slicer?.Views ?? [];
        foreach (var view in oldViews.Except(newViews).Concat(newViews.Except(oldViews)))
            if (workbook.Sheets.FirstOrDefault(sheet => sheet.Id == view.SheetId)?.Protection is not null)
                throw new SpreadsheetProtectionException("工作表保护禁止更改切片器对象。", view.SheetId);
        return ApplyChanges(workbook, result, (prior?.Connections ?? []).Concat(slicer?.Connections ?? []).Distinct());
    }

    internal static WorkbookDocument RefreshPivot(WorkbookDocument workbook, Guid sheetId, WorkbookPivotTable pivot)
    {
        var link = new WorkbookSlicerConnection(sheetId, pivot.Definition.Id, WorkbookSlicerTargetKind.PivotTable);
        return workbook.Slicers.Any(slicer => slicer.Connections.Contains(link))
            ? RefreshConnections(workbook, [link]) : WorkbookPivots.Save(workbook, sheetId, pivot.Definition, refresh: true);
    }

    internal static WorkbookDocument Refresh(WorkbookDocument workbook, Guid id) =>
        RefreshConnections(workbook, Find(workbook, id).Connections);

    private static WorkbookDocument RefreshConnections(WorkbookDocument workbook, IEnumerable<WorkbookSlicerConnection> initial)
    {
        var links = initial.ToHashSet();
        var selectors = new HashSet<Guid>();
        bool expanded;
        do
        {
            expanded = false;
            foreach (var slicer in workbook.Slicers)
                if (slicer.Connections.Any(links.Contains) && selectors.Add(slicer.Id))
                {
                    links.UnionWith(slicer.Connections);
                    expanded = true;
                }
        } while (expanded);
        var targets = links.Select(link => Resolve(workbook, link)).OfType<SlicerTarget>().ToArray();
        var raw = new Dictionary<WorkbookPivotSource, WorkbookPivotCache>();
        var examined = workbook;
        foreach (var target in targets)
        {
            if (target.Pivot is not { } pivot) continue;
            var source = pivot.Definition.Source;
            if (!raw.TryGetValue(source, out var snapshot)) raw.Add(source, snapshot = WorkbookPivots.ReadSource(workbook, source));
            int index = DocumentValidation.IndexOf(examined.Sheets, sheet => sheet.Id == target.Sheet.Id);
            var sheet = examined.Sheets[index];
            examined = examined with
            {
                Sheets = examined.Sheets.SetItem(index, sheet with
                {
                    PivotTables = sheet.PivotTables.Replace(pivot, pivot with { Cache = snapshot })
                })
            };
        }
        var selections = workbook.Slicers.Select(slicer =>
        {
            if (!selectors.Contains(slicer.Id) || slicer.SelectedItems.IsEmpty) return slicer;
            var present = State(examined, slicer, requireData: true).Items.Select(item => item.Value).ToHashSet(MemberEquality);
            var selected = slicer.SelectedItems.Where(present.Contains).ToImmutableArray();
            return selected.Length == slicer.SelectedItems.Length ? slicer : slicer with { SelectedItems = selected };
        }).ToImmutableArray();

        var refreshed = workbook.Slicers.SequenceEqual(selections) ? workbook : workbook with { Slicers = selections };
        foreach (var target in targets)
            if (target.Pivot is { } pivot)
            {
                WorksheetProtectionPolicy.CheckCommand(refreshed, new RefreshWorksheetPivot(target.Sheet.Id, pivot.Definition.Id));
                refreshed = WorkbookPivots.Save(refreshed, target.Sheet.Id, pivot.Definition, refresh: true, raw[pivot.Definition.Source]);
            }
        return ApplyChanges(workbook, refreshed, links);
    }

    private static WorkbookDocument ApplyChanges(WorkbookDocument before, WorkbookDocument result,
        IEnumerable<WorkbookSlicerConnection> affected)
    {
        foreach (var link in affected)
        {
            if (Resolve(result, link) is not { } target) continue;
            var next = Criteria(result, link);
            if (target.Pivot is { } pivot)
            {
                if (Equal(pivot.SlicerCriteria, next)) continue;
                WorksheetProtectionPolicy.CheckCommand(result, new RefreshWorksheetPivot(link.SheetId, link.TableId));
                result = WorkbookPivots.Save(result, link.SheetId, pivot.Definition);
            }
            else if (!Equal(Criteria(before, link), next) && target.Sheet.Protection is { AllowFilter: false })
                throw new SpreadsheetProtectionException("工作表保护禁止更改切片器筛选。", link.SheetId);
        }
        foreach (var sheet in result.Sheets)
            if (TableFilters(result, sheet).Concat(WorksheetFilters.Active(sheet)).Sum(filter =>
                (long)(filter.Range.Bottom - filter.Range.Top) * filter.Columns.Length) > WorksheetFilters.MaximumCriteriaApplications)
                throw new WorksheetPivotException("切片器筛选范围超出工作表预算。");
        return result;
    }

    internal static WorkbookDocument RebaseViews(WorkbookDocument workbook, Worksheet prior, WorksheetStructureChange change)
    {
        if (!workbook.Slicers.Any(slicer => slicer.Views.Any(view => view.SheetId == prior.Id))) return workbook;
        var sheet = workbook.Sheets.First(item => item.Id == prior.Id);
        WorksheetGridLayout? before = null, after = null;
        var selectors = workbook.Slicers;
        for (int index = 0; index < selectors.Length; index++)
        {
            var slicer = selectors[index];
            var views = slicer.Views;
            for (int position = 0; position < views.Length; position++)
            {
                var view = views[position];
                if (view.SheetId != sheet.Id) continue;
                var anchor = WorkbookCharts.RebaseAnchor(view.Anchor, prior, sheet, change, ref before, ref after);
                if (anchor.To is not null && anchor.Behavior != WorksheetChartAnchorBehavior.MoveAndResize)
                    anchor = WorkbookCharts.ResizeAnchor(view.Anchor, anchor, before ??= new(prior), after ??= new(sheet));
                if (!WorkbookCharts.ValidAnchor(anchor))
                    throw new WorksheetPivotException("行列调整后切片器超出工作表锚点范围。");
                if (anchor != view.Anchor) views = views.SetItem(position, view with { Anchor = anchor });
            }
            if (views != slicer.Views) selectors = selectors.SetItem(index, slicer with { Views = views });
        }
        return selectors == workbook.Slicers ? workbook : workbook with { Slicers = selectors };
    }

    internal static WorkbookDocument AfterCommand(WorkbookDocument before, WorkbookDocument after, DocumentEdit command)
    {
        if (ReferenceEquals(before, after) || after.Slicers.IsEmpty) return after;
        if (command is CopyWorksheet copy)
        {
            var duplicate = after.Sheets.First(sheet => sheet.Id == copy.NewSheetId);
            foreach (var pivot in duplicate.PivotTables.Where(pivot => !pivot.SlicerCriteria.IsEmpty))
                after = WorkbookPivots.Save(after, duplicate.Id, pivot.Definition);
            return after;
        }
        if (command is not (DeleteWorksheet or DeleteWorksheetPivot or ConvertWorkbookTableToRange or SetWorksheetPivot or SetWorkbookTable or
                InsertWorksheetAxis or DeleteWorksheetAxis or MoveWorksheetAxis or MoveWorksheetRange)) return after;
        var updated = ImmutableArray.CreateBuilder<WorkbookSlicer>();
        var affected = new HashSet<WorkbookSlicerConnection>();
        foreach (var slicer in after.Slicers)
        {
            var targets = slicer.Connections.Select(link => ResolveConnection(link)).OfType<SlicerTarget>()
                .Where(target => FieldIndex(SourceFields(target, slicer.Kind), slicer.Field) >= 0).ToArray();
            var pivotSource = targets.FirstOrDefault(target => target.Pivot is not null);
            var links = targets.Where(target => pivotSource is null || CanConnect(pivotSource, target))
                .Select(target => target.Connection).ToImmutableArray();
            var views = slicer.Views.Where(view => after.Sheets.Any(sheet => sheet.Id == view.SheetId)).ToImmutableArray();
            if (links.SequenceEqual(slicer.Connections) && views.SequenceEqual(slicer.Views))
            {
                updated.Add(slicer);
                continue;
            }
            affected.UnionWith(slicer.Connections);
            if (!links.IsEmpty && (!views.IsEmpty || slicer.Views.IsEmpty))
            {
                affected.UnionWith(links);
                updated.Add(slicer with { Connections = links, Views = views });
            }
        }
        return affected.Count == 0 ? after : ApplyChanges(before, after with { Slicers = updated.ToImmutable() }, affected);

        SlicerTarget? ResolveConnection(WorkbookSlicerConnection link)
        {
            var target = Resolve(after, link);
            if (target is not null || link.Kind != WorkbookSlicerTargetKind.Table ||
                command is not MoveWorksheetRange move || link.SheetId != move.SourceSheetId)
                return target;
            return Resolve(after, link with { SheetId = move.DestinationSheetId });
        }
    }
}
