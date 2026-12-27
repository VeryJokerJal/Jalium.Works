using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    internal static (byte[] Bytes, WorkbookPackageLayout? Layout) PatchWorkbook(byte[] bytes, WorkbookDocument document, WorkbookDocument original, bool writeViews,
        WorkbookWorksheetSave? edits, WorkbookStructureSave? structure, WorkbookWorksheetRename? rename, WorkbookWorksheetRemoval? removal,
        WorkbookPackageLayout? layout,
        CancellationToken token)
    {
        using var package = new PackageReader(bytes, token);
        if (package.HasPackageSignatures)
            throw new InvalidDataException("带数字签名的工作簿需要另存兼容副本。");
        string workbookPart = package.Related("", "officeDocument") ?? throw new InvalidDataException("工作簿缺少关系部件。");
        var workbook = package.Xml(workbookPart, mainDocument: true);
        var parts = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
        var deleted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var binaryCopies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var edit = edits?.Cells;
        var append = edits?.Append;
        var tabs = edits?.Tabs;
        WorkbookPackageLayout? drawingLayout = null;
        Dictionary<Guid, WorksheetStructureSource>? drawingStructures = null;
        string? identities = null;
        if (removal is not null && layout is not null)
        {
            identities = PreservePackageIdentityScope(package, parts, "jalium/workbook-identities");
            PatchWorkbookRemovals(package, workbookPart, workbook, original, removal, layout, PackageXml(package, parts, identities), parts, deleted);
            original = removal.Baseline;
            layout = removal.Layout;
        }
        if (rename is not null)
        {
            identities ??= PreservePackageIdentityScope(package, parts, "jalium/workbook-identities");
            PatchWorkbookRenames(package, workbookPart, workbook, rename, parts);
            original = rename.Baseline;
            layout = rename.Layout;
        }
        if (structure is not null && layout is not null)
        {
            PatchWorkbookStructure(package, workbookPart, workbook, original, structure, layout, parts);
            identities ??= PreservePackageIdentityScope(package, parts, "jalium/workbook-identities");
            PatchStructureTables(package, original, structure.Baseline, layout, parts, identities);
        }
        if (append is not null)
        {
            identities ??= PreservePackageIdentityScope(package, parts, "jalium/workbook-identities");
            AppendWorkbookWorksheets(package, workbookPart, workbook, document, append, identities, parts, binaryCopies);
        }
        if (writeViews) PatchWorkbookViews(package, workbookPart, workbook, document, original, tabs, parts);
        if (tabs is not null)
        {
            identities ??= PreservePackageIdentityScope(package, parts, "jalium/workbook-identities");
            PatchWorkbookTabEdits(package, workbookPart, workbook, document, tabs, PackageXml(package, parts, identities), parts);
        }
        if (edit is not null && layout is not null)
        {
            var native = edit.DefinedNames?.Layout ?? edits?.Layout ?? structure?.Layout ?? layout;
            var baseline = edit.DefinedNames?.Baseline ?? tabs?.Baseline ?? append?.Baseline ?? structure?.Baseline ?? original;
            if (edit.DefinedNames is { } names)
            {
                identities ??= PreservePackageIdentityScope(package, parts, "jalium/workbook-identities");
                PatchWorkbookDefinedNameRenames(package, workbookPart, workbook, document, names, native, parts);
            }
            PatchWorkbookSheets(package, workbookPart, workbook.Name.Namespace, document, baseline,
                edit, native, parts);
            if (!edit.PrintAreas.IsEmpty)
                PatchWorkbookPrintAreas(package, workbookPart, workbook, document, edit.PrintAreas, native, parts);
            if (!edit.PrintMedia.IsEmpty)
                PatchWorkbookPrintMedia(package, document, baseline, edit.PrintMedia, native, parts);
            if (!edit.PrintBreaks.IsEmpty)
                PatchWorkbookPageBreaks(package, document, baseline, edit.PrintBreaks, native, parts);
            if (edit.TableSettings is { } tables)
                PatchWorkbookTableSettings(package, workbookPart, workbook, document, tables, native, parts);
            if (!document.DelimitedImports.AsSpan().SequenceEqual(original.DelimitedImports.AsSpan()))
            {
                PatchDelimitedImportExtension(workbook, document.DelimitedImports);
                parts[workbookPart] = workbook;
            }
            identities ??= PreservePackageIdentityScope(package, parts, "jalium/workbook-identities");
            if (!edit.DataTables.IsEmpty)
            {
                var map = PackageXml(package, parts, identities);
                for (int index = 0; index < document.Sheets.Length; index++)
                    if (edit.DataTables.TryGetValue(document.Sheets[index].Id, out var dataTables))
                        PatchDataTableIdentities(map, index, dataTables);
            }
            if (edit.NeedsRecalculation || !edit.Grids.IsEmpty || edit.StylesChanged)
                RefreshPastedChartCaches(package, document, native, parts);
            if (!edit.DrawingAppends.IsEmpty)
            {
                drawingLayout = edit.SavedLayout(native);
                drawingStructures = PatchWorkbookDrawingAppends(package, document, edit.DrawingAppends,
                    drawingLayout, PackageXml(package, parts, identities), parts);
            }
        }
        if (structure is not null || edit is not null)
        {
            if (structure is not null || edit?.Scenarios.IsEmpty == false)
            {
                identities ??= PreservePackageIdentityScope(package, parts, "jalium/workbook-identities");
                var map = PackageXml(package, parts, identities);
                var originalScenarios = original.Sheets.ToDictionary(sheet => sheet.Id, sheet => sheet.ScenarioSet);
                for (int index = 0; index < document.Sheets.Length; index++)
                {
                    var sheet = document.Sheets[index];
                    if (originalScenarios.GetValueOrDefault(sheet.Id) != sheet.ScenarioSet)
                        PatchScenarioIdentities(map, index, sheet.ScenarioSet);
                }
            }
            if (structure is not null || edit?.ChangeCalculationChain == true)
                RemoveCalculationChain(package, workbookPart, parts, deleted);
            if (structure is not null && layout is not null)
                PatchStructureTableVisibility(package, original, document, structure, layout, parts);
        }
        if (append?.Copies.IsEmpty == false)
        {
            RemoveSharedStringCounts(package, workbookPart, parts);
            if (append.Copies.Values.Any(copy => copy.Source.Formulas > 0))
                RemoveCalculationChain(package, workbookPart, parts, deleted);
        }
        bool recalculate = removal is not null || rename is not null || tabs?.OrderChanged == true || append?.Copies.IsEmpty == false ||
            edit is { NeedsRecalculation: true } && (edit.FormulaCount > 0 || edit.ChangeCalculationChain);
        if (recalculate && document.CalculationMode != WorkbookCalculationMode.Manual && RequestWorkbookCalculation(workbook))
            parts[workbookPart] = workbook;
        if (document.DataModel != original.DataModel)
            PatchWorkbookDataModel(package, workbookPart, document, parts, deleted);
        if (document.ReferenceStyle != original.ReferenceStyle)
        {
            GetOrCreateCalculationProperties(workbook).SetAttributeValue("refMode", OpenXmlReferenceStyle(document.ReferenceStyle));
            parts[workbookPart] = workbook;
        }
        if (document.PrecisionAsDisplayed != original.PrecisionAsDisplayed)
        {
            GetOrCreateCalculationProperties(workbook).SetAttributeValue("fullPrecision", document.PrecisionAsDisplayed ? "0" : null);
            parts[workbookPart] = workbook;
        }
        bool modeChanged = document.CalculationMode != original.CalculationMode;
        if (modeChanged || document.CalculationMode != WorkbookCalculationMode.Automatic &&
            (document.CalculationRevision != original.CalculationRevision ||
             edit?.ManualCalculationStatusChanged == true ||
             edit?.DataTables.IsEmpty == false ||
             edit?.Cells.Values.Any(cells => cells.Any(cell => cell.Cache)) == true))
        {
            PatchWorkbookCalculationProperties(workbook, document, modeChanged);
            parts[workbookPart] = workbook;
        }
        var result = WritePatchedPackage(bytes, parts, deleted, token, binaryCopies);
        if (drawingLayout is not null && drawingStructures is not null)
            drawingLayout = UpdatedWorkbookDrawingLayout(result, document, drawingLayout, drawingStructures, token);
        return (result, drawingLayout);
    }

    private static XElement PackageXml(PackageReader package, Dictionary<string, XElement> parts, string path)
    {
        if (!parts.TryGetValue(path, out var part)) parts.Add(path, part = package.Xml(path));
        return part;
    }

    private static void PatchWorkbookSheets(PackageReader package, string workbookPart, XNamespace ns, WorkbookDocument document, WorkbookDocument original,
        WorkbookPackageEdit edit, WorkbookPackageLayout source, Dictionary<string, XElement> parts)
    {
        var cache = edit.UpdateFormulaCaches ? CalculateChangedCaches(original, document, edit, source, package.Cancellation) : null;
        var geometryCalculation = cache?.Calculation;
        string? stylesPart = edit.StylesChanged ? package.Related(workbookPart, "styles") : null;
        var styles = edit.StylesChanged ? new WorkbookPackageStyleEditor(stylesPart is null ? null : package.Xml(stylesPart), ns, original) : null;
        bool removeStringCounts = false;
        for (int index = 0; index < document.Sheets.Length; index++)
        {
            package.CheckCancellation();
            var sheet = document.Sheets[index];
            var addresses = edit.Cells.GetValueOrDefault(sheet.Id);
            var grid = edit.Grids.GetValueOrDefault(sheet.Id);
            var cacheEntries = cache?.Cells.GetValueOrDefault(sheet.Id);
            var tableEdit = edit.DataTables.GetValueOrDefault(sheet.Id);
            if (tableEdit is null && edit.UpdateFormulaCaches && document.CalculationMode == WorkbookCalculationMode.Automatic &&
                !sheet.DataTables.IsEmpty)
                tableEdit = new(original.Sheets[index].DataTables, sheet.DataTables);
            if (edit.Scenarios.Contains(sheet.Id) && source.Worksheets.TryGetValue(sheet.Id, out var scenarioSheet))
                PatchWorksheetScenarios(PackageXml(package, parts, scenarioSheet.Part), sheet.ScenarioSet);
            if (addresses.IsDefaultOrEmpty && cacheEntries is null && grid is null && tableEdit is null) continue;
            if (!source.Worksheets.TryGetValue(sheet.Id, out var native) || !native.OrderedCoordinates)
                throw new InvalidDataException($"无法更新工作表「{sheet.Name}」的原生单元格。");
            var part = PackageXml(package, parts, native.Part);
            if (!addresses.IsDefaultOrEmpty && !sheet.EmbeddedObjects.IsEmpty)
                PatchControlCaches(package, parts, native.Part, part, original.Sheets[index], sheet);
            var data = Child(part, "sheetData") ?? throw new InvalidDataException("工作表缺少单元格数据。");
            if (edit.SharedFormulas.TryGetValue(sheet.Id, out var shared))
                PatchSharedAnchors(data, shared.Anchors, package.Cancellation);
            if (!addresses.IsDefaultOrEmpty || tableEdit is not null)
            {
                removeStringCounts |= PatchSheetCells(part, data, original.Sheets[index], sheet, addresses, document, styles,
                    cache?.Calculation, package.Cancellation, native.SharedFormulas, tableEdit);
            }
            if (cacheEntries is not null)
                PatchFormulaCaches(data, cacheEntries, shared?.Layout ?? native.SharedFormulas, package.Cancellation);
            if (grid is not null)
            {
                if (grid.ChangesRowVisibility) geometryCalculation ??= new WorkbookCalculation(document);
                PatchWorksheetGrid(package, part, data, native.Part, original.Sheets[index], sheet, grid, geometryCalculation, parts);
            }
        }
        if (removeStringCounts) RemoveSharedStringCounts(package, workbookPart, parts);
        if (styles?.Changed == true)
        {
            stylesPart ??= AttachLocalWorkbookPart(package, workbookPart, "styles", (ns == S ? OfficeRelationship : StrictRelationship) + "styles",
                SheetMime + "styles+xml", "rIdWorksStyles", parts);
            parts[stylesPart] = styles.Stylesheet;
        }
    }

    private static void RemoveSharedStringCounts(PackageReader package, string workbookPart, Dictionary<string, XElement> parts)
    {
        if (package.Related(workbookPart, "sharedStrings") is not { } strings) return;
        var table = parts.GetValueOrDefault(strings) ?? package.Xml(strings);
        if (table.Attribute("count") is null && table.Attribute("uniqueCount") is null) return;
        table.SetAttributeValue("count", null);
        table.SetAttributeValue("uniqueCount", null);
        parts[strings] = table;
    }

    private static bool PatchSheetCells(XElement part, XElement data, Worksheet previous, Worksheet sheet,
        ImmutableArray<WorkbookCellPatch> changes, WorkbookDocument workbook, WorkbookPackageStyleEditor? styles,
        WorkbookCalculation? calculation, CancellationToken token, WorksheetSharedFormulas? shared = null,
        WorkbookDataTablePackageEdit? dataTableEdit = null)
    {
        bool stringCountsChanged = false;
        XNamespace ns = data.Name.Namespace;
        var nativeRows = data.Elements(ns + "row").ToArray();
        var oldTableCells = dataTableEdit is null ? null : DataTableOutputCells(dataTableEdit.Before);
        var newTableCells = dataTableEdit is null ? null : DataTableOutputCells(dataTableEdit.After);
        var tableCalculation = dataTableEdit is null ? null : calculation ?? new WorkbookCalculation(workbook, token);
        if (oldTableCells is not null && newTableCells is not null)
        {
            var patches = changes.IsDefault ? new Dictionary<CellAddress, WorkbookCellPatch>() : changes.ToDictionary(change => change.Address);
            foreach (var address in oldTableCells.Keys.Concat(newTableCells.Keys))
                patches.TryAdd(address, new(address, false, false));
            changes = [.. patches.Values];
        }
        var defaultColumnStyles = styles is not null && changes.Any(change => change.Style) ? ReadColumnStyleIndices(part) : null;
        int rowPosition = 0;
        foreach (var entries in changes.OrderBy(change => change.Address).GroupBy(change => change.Address.Row))
        {
            token.ThrowIfCancellationRequested();
            int number = entries.Key + 1;
            while (rowPosition < nativeRows.Length && Integer(Attr(nativeRows[rowPosition], "r")) < number) rowPosition++;
            bool hasRow = rowPosition < nativeRows.Length && Integer(Attr(nativeRows[rowPosition], "r")) == number;
            var row = hasRow ? nativeRows[rowPosition] : new XElement(ns + "row", new XAttribute("r", number));
            var nativeCells = row.Elements(ns + "c").ToArray();
            int? rowStyle = Flag(row, "customFormat") ? Integer(Attr(row, "s")) : null;
            int cellPosition = 0;
            XElement? tail = null;
            foreach (var change in entries)
            {
                token.ThrowIfCancellationRequested();
                var address = change.Address;
                while (cellPosition < nativeCells.Length && NativeAddress(nativeCells[cellPosition]).Column < address.Column) cellPosition++;
                bool hasCell = cellPosition < nativeCells.Length && NativeAddress(nativeCells[cellPosition]) == address;
                var model = sheet.Cells.GetValueOrDefault(address);
                var cell = hasCell ? nativeCells[cellPosition] : new XElement(ns + "c", new XAttribute("r", address.ToString()));
                var oldTable = oldTableCells?.GetValueOrDefault(address);
                var newTable = newTableCells?.GetValueOrDefault(address);
                if (oldTable is not null || newTable is not null)
                    stringCountsChanged |= ClearNativeDataTableCell(cell, address, oldTable, newTable);
                if (newTable is null && change.Content && hasCell && !IsPatchablePackageCell(cell, address, shared))
                    throw new InvalidDataException($"无法保存工作表「{sheet.Name}」中的原生单元格 {address}。");
                if (newTable is null && model is null && (!hasCell || change.Content ||
                    !cell.HasElements && IsSimplePackageCell(cell) && (oldTable is null || cell.Attribute("s") is null)))
                {
                    if (!hasCell) continue;
                    stringCountsChanged |= Attr(cell, "t") is "s" or "inlineStr" or "str";
                    cell.Remove();
                    row.SetAttributeValue("spans", null);
                    continue;
                }
                if (newTable is not null)
                    WriteDataTableCell(cell, tableCalculation!.Inspect(sheet.Id, address), newTable, address);
                else if (change.Content && model is not null)
                {
                    stringCountsChanged |= Attr(cell, "t") is "s" or "inlineStr" or "str";
                    ReplaceCellContent(cell, model, workbook, model.IsFormula ? calculation?.Value(sheet.Id, address) : null);
                    stringCountsChanged |= Attr(cell, "t") == "inlineStr";
                }
                if (change.Cache && model is { IsFormula: true })
                {
                    if (Child(cell, "f") is null || !IsPatchablePackageCell(cell, address, shared))
                        throw new InvalidDataException($"无法更新工作表「{sheet.Name}」的公式缓存 {address}。");
                    stringCountsChanged |= Attr(cell, "t") == "s";
                    Child(cell, "v")?.Remove();
                    var cached = model.CalculatedCache is { } result && result.Formula == model.Input ? result.Value :
                        model.ImportedCache is { } original ? FormulaValue.FromCell(new(original, model.ImportedCacheKind ?? CellValueKind.Auto)) :
                        FormulaValue.Blank;
                    WriteCellValue(cell, IsPortableCache(cached) ? cached : FormulaValue.Blank, formula: true);
                }
                if (change.Style && styles is not null)
                {
                    int fallback = rowStyle ?? defaultColumnStyles?[address.Column] ?? 0;
                    int existing = Integer(Attr(cell, "s"), fallback);
                    int updated = styles.Apply(existing, previous.Cells.GetValueOrDefault(address)?.Style, model?.Style);
                    cell.SetAttributeValue("s", updated == 0 && fallback == 0 ? null : updated);
                }
                if (!hasCell)
                {
                    row.SetAttributeValue("spans", null);
                    if (cellPosition < nativeCells.Length) nativeCells[cellPosition].AddBeforeSelf(cell);
                    else
                    {
                        tail ??= row.Elements(ns + "c").LastOrDefault();
                        if (tail is null) row.AddFirst(cell);
                        else tail.AddAfterSelf(cell);
                        tail = cell;
                    }
                }
            }
            if (hasRow || !row.HasElements) continue;
            if (rowPosition < nativeRows.Length) nativeRows[rowPosition].AddBeforeSelf(row);
            else data.Add(row);
        }
        ExpandWorksheetDimension(part, changes.Select(change => change.Address)
            .Where(address => sheet.Cells.ContainsKey(address) || newTableCells?.ContainsKey(address) == true));
        return stringCountsChanged;
    }

    private static int[]? ReadColumnStyleIndices(XElement worksheet)
    {
        int[]? indices = null;
        foreach (var column in NativeWorksheetColumns(worksheet))
        {
            if (Attr(column, "style") is not { } value) continue;
            int start = Integer(Attr(column, "min")), end = Integer(Attr(column, "max"));
            int index = Integer(value, -1);
            if (index >= 0 && start >= 1 && end >= start && end <= CellAddress.ColumnCount)
                Array.Fill(indices ??= new int[CellAddress.ColumnCount], index, start - 1, end - start + 1);
        }
        return indices;
    }

    private static string AttachLocalWorkbookPart(PackageReader package, string ownerPart, string nameStem, string type,
        string contentType, string preferredId, Dictionary<string, XElement> parts) =>
        AttachLocalXmlPart(package, ownerPart, nameStem, type, contentType, preferredId, parts, out _);

    private static string AttachLocalXmlPart(PackageReader package, string ownerPart, string nameStem, string type,
        string contentType, string preferredId, Dictionary<string, XElement> parts, out string relationship)
        => AttachPackagePart(package, ownerPart, ownerPart[..(ownerPart.LastIndexOf('/') + 1)], nameStem, ".xml", type,
            contentType, preferredId, parts, binaryAdditions: null, out relationship);

    private static string AttachPackagePart(PackageReader package, string ownerPart, string directory, string nameStem,
        string extension, string type, string contentType, string preferredId, Dictionary<string, XElement> parts,
        IReadOnlyDictionary<string, byte[]>? binaryAdditions, out string relationship)
    {
        var types = PackageXml(package, parts, "[Content_Types].xml");
        var reserved = types.Elements(Types + "Override").Select(part => Attr(part, "PartName")).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string name = nameStem + extension;
        for (int suffix = 1; package.ContainsPart(directory + name) || parts.ContainsKey(directory + name) ||
            binaryAdditions?.ContainsKey(directory + name) == true || reserved.Contains("/" + directory + name); suffix++)
            name = $"{nameStem}-{suffix}{extension}";
        string path = directory + name;
        string target = ownerPart.AsSpan(0, ownerPart.LastIndexOf('/') + 1).SequenceEqual(directory) ? name : "/" + path;
        relationship = AddLocalPartRelationship(package, ownerPart, target, type, preferredId, parts);
        types.Add(new XElement(Types + "Override",
            new XAttribute("PartName", "/" + path), new XAttribute("ContentType", contentType)));
        return path;
    }

    private static string AddLocalPartRelationship(PackageReader package, string ownerPart, string target, string type,
        string preferredId, Dictionary<string, XElement> parts)
    {
        string relationPath = WorksheetRelationshipsPath(ownerPart);
        if (!parts.TryGetValue(relationPath, out var relationships))
            parts.Add(relationPath, relationships = package.ContainsPart(relationPath) ? package.Xml(relationPath) : new XElement(Relations + "Relationships"));
        var ids = relationships.Elements(Relations + "Relationship").Select(item => Attr(item, "Id")).ToHashSet(StringComparer.Ordinal);
        string id = preferredId;
        for (int suffix = 1; ids.Contains(id); suffix++) id = $"{preferredId}{suffix}";
        relationships.Add(new XElement(Relations + "Relationship", new XAttribute("Id", id),
            new XAttribute("Type", type), new XAttribute("Target", target)));
        return id;
    }

    private static CellAddress NativeAddress(XElement cell) =>
        CellAddress.TryParse(Attr(cell, "r") ?? "", out var address) ? address :
            throw new InvalidDataException("无法确定原生单元格地址。");

    private static void ExpandWorksheetDimension(XElement sheet, IEnumerable<CellAddress> edited)
    {
        var dimension = Child(sheet, "dimension");
        if (dimension is null || !WorksheetPrintSettings.TryParseArea(Attr(dimension, "ref") ?? "", out var range)) return;
        int top = range.Top, left = range.Left, bottom = range.Bottom, right = range.Right;
        foreach (var address in edited)
        {
            top = Math.Min(top, address.Row);
            left = Math.Min(left, address.Column);
            bottom = Math.Max(bottom, address.Row);
            right = Math.Max(right, address.Column);
        }
        if (top != range.Top || left != range.Left || bottom != range.Bottom || right != range.Right)
            dimension.SetAttributeValue("ref", new CellRange(new(top, left), new(bottom, right)).ToString());
    }

    private static void ReplaceCellContent(XElement target, Cell cell, WorkbookDocument workbook, FormulaValue? calculated)
    {
        XNamespace ns = target.Name.Namespace;
        target.Elements().Remove();
        if (cell.IsFormula)
        {
            var source = WorkbookCalculation.CanonicalExternalSlots(workbook, cell.Input);
            target.Add(new XElement(ns + "f", WorkbookReferences.FutureFunctions(source[1..], toOpenXml: true)));
            WriteCellValue(target, calculated is { } value && IsPortableCache(value) ? value : FormulaValue.Blank, formula: true);
        }
        else if (cell.RichText is { } rich)
        {
            target.SetAttributeValue("t", "inlineStr");
            target.Add(WriteWorksheetInlineString(ns, cell.Input, rich));
        }
        else WriteCellValue(target, FormulaValue.FromCell(cell), formula: false);
    }

    private static void WriteCellValue(XElement target, FormulaValue value, bool formula)
    {
        XNamespace ns = target.Name.Namespace;
        target.SetAttributeValue("t", value.Kind switch
        {
            FormulaValueKind.Text when !formula => "inlineStr",
            FormulaValueKind.Text => "str",
            FormulaValueKind.Boolean => "b",
            FormulaValueKind.Error => "e",
            _ => null
        });
        if (value.Kind == FormulaValueKind.Blank) return;
        if (!formula && value.Kind == FormulaValueKind.Text)
            target.Add(new XElement(ns + "is", Literal(ns + "t", EncodeSpreadsheetString(value.Text ?? ""))));
        else target.Add(new XElement(ns + "v", SpreadsheetValue(value)));
    }

    private static bool IsPortableCache(FormulaValue value) =>
        value.Kind != FormulaValueKind.Error || value.Text is "#NULL!" or "#DIV/0!" or "#VALUE!" or "#REF!" or "#NUM!" or "#N/A";

    private sealed record WorkbookChangedCaches(WorkbookCalculation Calculation, Dictionary<Guid, Dictionary<CellAddress, FormulaValue>> Cells);

    private static WorkbookChangedCaches CalculateChangedCaches(WorkbookDocument original, WorkbookDocument document,
        WorkbookPackageEdit edit, WorkbookPackageLayout source, CancellationToken token)
    {
        var baseline = new WorkbookCalculation(original);
        var previous = new Dictionary<(Guid, CellAddress), FormulaValue>();
        foreach (var sheet in original.Sheets)
        {
            // Keep the source array anchor and its projected caches together. Excel recalculates their range on open.
            var dynamicAnchors = source.Worksheets.GetValueOrDefault(sheet.Id)?.ModeledDynamicFormulas;
            foreach (var (address, cell) in sheet.Cells)
            {
                if (!cell.IsFormula || dynamicAnchors?.Contains(address) == true) continue;
                token.ThrowIfCancellationRequested();
                previous.Add((sheet.Id, address), baseline.Value(sheet.Id, address));
            }
        }
        var current = document.Sheets.Any(sheet => !sheet.DataTables.IsEmpty) ? new WorkbookCalculation(document, token) : baseline.WithDocument(document);
        var changes = new Dictionary<Guid, Dictionary<CellAddress, FormulaValue>>();
        foreach (var sheet in document.Sheets)
        {
            var addresses = edit.Cells.GetValueOrDefault(sheet.Id);
            var touched = addresses.IsDefaultOrEmpty ? [] : addresses.Where(change => change.Content).Select(change => change.Address).ToHashSet();
            foreach (var (address, cell) in sheet.Cells)
            {
                if (!cell.IsFormula || touched.Contains(address) || !previous.TryGetValue((sheet.Id, address), out var old)) continue;
                token.ThrowIfCancellationRequested();
                var value = current.Value(sheet.Id, address);
                // A host-only result may depend on the new inputs even if its local error is unchanged.
                if (!IsPortableCache(value))
                {
                    if (cell.ImportedCache is null) continue;
                    value = FormulaValue.Blank;
                }
                else if (value == old) continue;
                if (!changes.TryGetValue(sheet.Id, out var values)) changes.Add(sheet.Id, values = []);
                values.Add(address, value);
            }
        }
        return new(current, changes);
    }

    private static void PatchFormulaCaches(XElement sheetData, Dictionary<CellAddress, FormulaValue> values,
        WorksheetSharedFormulas shared, CancellationToken token)
    {
        XNamespace ns = sheetData.Name.Namespace;
        int count = 0;
        foreach (var row in sheetData.Elements(ns + "row"))
        {
            token.ThrowIfCancellationRequested();
            foreach (var cell in row.Elements(ns + "c"))
            {
                var address = NativeAddress(cell);
                if (!values.TryGetValue(address, out var value)) continue;
                if (!IsPatchablePackageCell(cell, address, shared) || Child(cell, "f") is null)
                    throw new InvalidDataException("无法更新原生公式缓存。");
                Child(cell, "v")?.Remove();
                WriteCellValue(cell, value, formula: true);
                count++;
            }
        }
        if (count != values.Count) throw new InvalidDataException("源工作簿中的公式缓存位置已变化。");
    }

    private static bool RequestWorkbookCalculation(XElement workbook)
    {
        var calculation = GetOrCreateCalculationProperties(workbook);
        if (Attr(calculation, "fullCalcOnLoad") is "1" or "true") return false;
        calculation.SetAttributeValue("fullCalcOnLoad", 1);
        return true;
    }

    private static XElement GetOrCreateCalculationProperties(XElement workbook)
    {
        if (Child(workbook, "calcPr") is { } properties) return properties;
        properties = new XElement(workbook.Name.Namespace + "calcPr", new XAttribute("calcId", 0));
        workbook.Elements().Last(item => item.Name.LocalName is "sheets" or "functionGroups" or "externalReferences" or "definedNames")
            .AddAfterSelf(properties);
        return properties;
    }

    private static void RemoveCalculationChain(PackageReader package, string workbook, Dictionary<string, XElement> parts, ISet<string> removed)
    {
        var chain = package.Related(workbook, "calcChain");
        if (chain is null) return;
        if (!package.CanDetachPart(workbook, chain, "calcChain")) throw new InvalidDataException("计算链关联无法安全更新。");
        int slash = workbook.LastIndexOf('/') + 1;
        var relationships = PackageXml(package, parts, workbook[..slash] + "_rels/" + workbook[slash..] + ".rels");
        relationships.Elements(Relations + "Relationship").Where(edge =>
            IsOfficeRelationship(Attr(edge, "Type") ?? "", "calcChain") &&
            !string.Equals(Attr(edge, "TargetMode"), "External", StringComparison.OrdinalIgnoreCase)).Remove();
        var types = PackageXml(package, parts, "[Content_Types].xml");
        types.Elements(Types + "Override").Where(element => Attr(element, "PartName") is { } name &&
            string.Equals(Uri.UnescapeDataString(name), "/" + chain, StringComparison.OrdinalIgnoreCase)).Remove();
        removed.Add(chain);
    }

    private static string PreservePackageIdentityScope(PackageReader package, Dictionary<string, XElement> parts, string stem)
    {
        var name = package.IdentityPart;
        if (name is not null)
        {
            var identities = package.Xml(name);
            if (Attr(identities, "sourceScope") != package.IdentityScope)
            {
                identities.SetAttributeValue("sourceScope", package.IdentityScope);
                parts[name] = identities;
            }
            return name;
        }
        name = stem + ".xml";
        for (int suffix = 1; package.ContainsPart(name); suffix++) name = $"{stem}-{suffix}.xml";
        parts.Add(name, new XElement(Id + "identities", new XAttribute("sourceScope", package.IdentityScope)));
        var types = PackageXml(package, parts, "[Content_Types].xml");
        types.Add(new XElement(Types + "Override", new XAttribute("PartName", "/" + name), new XAttribute("ContentType", "application/xml")));
        var relations = PackageXml(package, parts, "_rels/.rels");
        var ids = relations.Elements(Relations + "Relationship").Select(item => Attr(item, "Id")).ToHashSet(StringComparer.Ordinal);
        string relationship = "rIdWorksIdentities";
        for (int suffix = 1; ids.Contains(relationship); suffix++) relationship = $"rIdWorksIdentities{suffix}";
        relations.Add(new XElement(Relations + "Relationship", new XAttribute("Id", relationship), new XAttribute("Type", IdentityRelationship),
            new XAttribute("Target", name)));
        return name;
    }

    private static byte[] WritePatchedPackage(byte[] source, Dictionary<string, XElement> parts, ISet<string> deleted, CancellationToken token,
        IReadOnlyDictionary<string, string>? binaryCopies = null, IReadOnlyDictionary<string, byte[]>? binaryEdits = null,
        IReadOnlyDictionary<string, byte[]>? binaryAdditions = null)
    {
        using var stream = new MemoryStream(source.Length);
        stream.Write(source);
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
        {
            foreach (var entry in archive.Entries.Where(entry => deleted.Contains(entry.FullName)).ToArray())
                entry.Delete();
            var existing = archive.Entries.Where(entry => !entry.FullName.EndsWith('/'))
                .ToDictionary(entry => entry.FullName, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, content) in parts)
            {
                token.ThrowIfCancellationRequested();
                if (deleted.Contains(name)) continue;
                var entry = existing.GetValueOrDefault(name) ?? archive.CreateEntry(name, CompressionLevel.Fastest);
                using var output = entry.Open();
                output.SetLength(0);
                content.Save(output, System.Xml.Linq.SaveOptions.DisableFormatting);
                if (output.Length > PackageReader.MaximumPatchedPartBytes)
                    throw new InvalidDataException("修改后的 Office 部件超出文件容量。");
            }
            if (binaryCopies is not null)
                foreach (var (name, original) in binaryCopies)
                {
                    token.ThrowIfCancellationRequested();
                    if (!existing.TryGetValue(original, out var from) || existing.ContainsKey(name) || parts.ContainsKey(name))
                        throw new InvalidDataException("无法复制工作表的嵌入部件。");
                    using var input = from.Open();
                    using var output = archive.CreateEntry(name, CompressionLevel.Fastest).Open();
                    input.CopyTo(output);
                }
            if (binaryEdits is not null)
                foreach (var (name, bytes) in binaryEdits)
                {
                    token.ThrowIfCancellationRequested();
                    if (!existing.TryGetValue(name, out var entry) || deleted.Contains(name) || parts.ContainsKey(name) ||
                        bytes.Length > PackageReader.MaximumPatchedPartBytes)
                        throw new InvalidDataException("无法更新 Office 二进制部件。");
                    using var output = entry.Open();
                    output.SetLength(0);
                    output.Write(bytes);
                }
            if (binaryAdditions is not null)
                foreach (var (name, bytes) in binaryAdditions)
                {
                    token.ThrowIfCancellationRequested();
                    if (existing.ContainsKey(name) || deleted.Contains(name) || parts.ContainsKey(name) ||
                        binaryCopies?.ContainsKey(name) == true || bytes.Length > PackageReader.MaximumPatchedPartBytes)
                        throw new InvalidDataException("无法追加 Office 二进制部件。");
                    using var output = archive.CreateEntry(name, CompressionLevel.Fastest).Open();
                    output.Write(bytes);
                }
        }
        if (stream.Length > DocumentStore.MaximumFileBytes) throw new InvalidDataException("输出超过文档文件容量。");
        return stream.ToArray();
    }
}
