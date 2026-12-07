using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Xml;

namespace Jalium.Works.Engine;

public enum WorkbookDataConnector { Csv, Tsv, Text, Json, Xml, Workbook, Folder, Http, OData, Sqlite, Database, Odbc, OleDb }
public enum WorkbookDataType { Blank, Text, Number, Boolean, Mixed }
public enum WorkbookDataStepKind { SelectColumns, ConvertColumn, Append, Merge, Group, Pivot, Unpivot, AddColumn }
public enum WorkbookDataInputKind { File, Folder, Web, DatabaseFile, DatabaseConnection, DriverConnection }

public sealed record WorkbookDataConnectorInfo(WorkbookDataConnector Connector, string Extension, bool HasHeaderOption)
{
    public WorkbookDataInputKind InputKind { get; init; }
}
public sealed record WorkbookDataSource(WorkbookDataConnector Connector, string Label,
    WorksheetTextEncoding Encoding = WorksheetTextEncoding.Utf8, char TextDelimiter = ',', bool FirstRowIsHeader = true)
{
    // The representation is safe to persist; addresses, paths and authentication belong to the host binding.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkbookDataConnector? Representation { get; init; }
}
public sealed record WorkbookDataColumn(string Name, WorkbookDataType Type);
public sealed record WorkbookDataStep(WorkbookDataStepKind Kind, ImmutableArray<string> Columns, WorkbookDataType Type = WorkbookDataType.Blank)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? AppendConnectionId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkbookDataMergeOptions? Merge { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<WorkbookDataAggregate> Aggregates { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkbookDataPivotOptions? Pivot { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkbookDataUnpivotOptions? Unpivot { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Expression { get; init; }
}

/// <summary>A materialized source page or table containing only column names, scalar values and optional type hints.</summary>
public sealed record WorkbookDataTable(ImmutableArray<string> Columns, ImmutableArray<ImmutableArray<FormulaValue>> Rows,
    ImmutableArray<WorkbookDataType> ColumnTypes = default);

public sealed record WorkbookODataPage(WorkbookDataTable Table, string? NextLink);

public sealed record WorkbookDataConnectionDefinition(Guid Id, string Name, WorkbookDataSource Source, Guid WorksheetId,
    CellAddress Anchor, ImmutableArray<WorkbookDataStep> Steps);

/// <summary>The connection keeps only local metadata and the fingerprint and schema of its materialized region.</summary>
public sealed record WorkbookDataConnection(WorkbookDataConnectionDefinition Definition, string SourceSha256,
    DateTimeOffset ObservedAt, ImmutableArray<WorkbookDataColumn> SourceSchema, ImmutableArray<WorkbookDataColumn> OutputSchema,
    int OutputRows, string OutputSha256)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<WorkbookDataReferenceVersion> References { get; init; }

    [JsonIgnore]
    public CellRange OutputRange => new(Definition.Anchor,
        new(Definition.Anchor.Row + OutputRows - 1, Definition.Anchor.Column + OutputSchema.Length - 1));
}

public sealed record WorkbookDataDiagnostic(int Row, string Column, string Message);
public sealed record WorkbookDataStepPreview(int Step, ImmutableArray<WorkbookDataColumn> InputSchema,
    ImmutableArray<WorkbookDataColumn> OutputSchema, ImmutableArray<WorkbookDataDiagnostic> Issues)
{
    public int RowCount { get; init; }
    public ImmutableArray<ImmutableArray<FormulaValue>> Sample { get; init; } = [];
}
public sealed record WorkbookDataSchemaChange(string Column, WorkbookDataType? Previous, WorkbookDataType? Current);

public sealed class WorkbookDataPreview
{
    internal WorkbookDataPreview(Guid documentId, long revision, WorkbookDataConnectionDefinition definition,
        ImmutableArray<WorkbookDataColumn> sourceSchema, ImmutableArray<WorkbookDataColumn> outputSchema,
        ImmutableArray<ImmutableArray<FormulaValue>> sample, int rows, ImmutableArray<WorkbookDataSchemaChange> drift,
        ImmutableArray<WorkbookDataStepPreview> steps, ImmutableArray<WorkbookDataDiagnostic> issues,
        string sourceSha256, DateTimeOffset observedAt, ApplyWorkbookDataConnection? command)
    {
        DocumentId = documentId; Revision = revision; Definition = definition; SourceSchema = sourceSchema; OutputSchema = outputSchema;
        Sample = sample; RowCount = rows; SchemaChanges = drift; Steps = steps; Issues = issues;
        SourceSha256 = sourceSha256; ObservedAt = observedAt; Command = command;
    }

    public Guid DocumentId { get; }
    public long Revision { get; }
    public WorkbookDataConnectionDefinition Definition { get; }
    public ImmutableArray<WorkbookDataColumn> SourceSchema { get; }
    public ImmutableArray<WorkbookDataColumn> OutputSchema { get; }
    public ImmutableArray<ImmutableArray<FormulaValue>> Sample { get; }
    public int RowCount { get; }
    public ImmutableArray<WorkbookDataSchemaChange> SchemaChanges { get; }
    public ImmutableArray<WorkbookDataSchemaChange> OutputSchemaChanges { get; internal init; } = [];
    public ImmutableArray<WorkbookDataReferenceVersion> References { get; internal init; } = [];
    public bool RequiresSchemaConsent => !SchemaChanges.IsEmpty || !OutputSchemaChanges.IsEmpty;
    public ImmutableArray<WorkbookDataStepPreview> Steps { get; }
    public ImmutableArray<WorkbookDataDiagnostic> Issues { get; }
    public string SourceSha256 { get; }
    public DateTimeOffset ObservedAt { get; }
    public bool CanApply => Command is not null;
    internal ApplyWorkbookDataConnection? Command { get; }
}

public sealed record ApplyWorkbookDataConnection(WorkbookDataConnectionDefinition Definition, string SourceSha256,
    DateTimeOffset ObservedAt, ImmutableArray<WorkbookDataColumn> SourceSchema, ImmutableArray<WorkbookDataColumn> OutputSchema,
    ImmutableArray<ImmutableArray<FormulaValue>> Rows, bool AcceptSchemaChange = false) : DocumentEdit
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<WorkbookDataReferenceVersion> References { get; init; }

    public override ImmutableArray<Guid> Targets => [Definition.WorksheetId, Definition.Id];

    internal override OfficeDocument Apply(OfficeDocument document) => WorkbookDataConnections.Load(document, this);
}

/// <summary>Removes the connection record and leaves its materialized worksheet values in place.</summary>
public sealed record RemoveWorkbookDataConnection(Guid ConnectionId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [ConnectionId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var book = WorkbookDataConnections.WritableWorkbook(document);
        int index = DocumentValidation.IndexOf(book.DataConnections, item => item.Definition.Id == ConnectionId);
        return book with { DataConnections = book.DataConnections.RemoveAt(index) };
    }
}

public static partial class WorkbookDataConnections
{
    public const int MaximumBytes = WorksheetCleanup.MaximumSourceBytes;
    internal const int MaximumConnections = 32;
    public const int MaximumColumns = 128;
    public const int MaximumCells = 20_000;
    internal const int MaximumSteps = 12;
    private const int MaximumIssues = 24;

    public static ImmutableArray<WorkbookDataConnectorInfo> Registered { get; } =
        [new(WorkbookDataConnector.Csv, ".csv", true), new(WorkbookDataConnector.Tsv, ".tsv", true),
         new(WorkbookDataConnector.Text, ".txt", true), new(WorkbookDataConnector.Json, ".json", false), new(WorkbookDataConnector.Xml, ".xml", false),
         new(WorkbookDataConnector.Workbook, ".xlsx", true),
         new(WorkbookDataConnector.Folder, "", true) { InputKind = WorkbookDataInputKind.Folder },
         new(WorkbookDataConnector.Http, "", true) { InputKind = WorkbookDataInputKind.Web },
         new(WorkbookDataConnector.OData, "", false) { InputKind = WorkbookDataInputKind.Web },
         new(WorkbookDataConnector.Sqlite, ".sqlite", false) { InputKind = WorkbookDataInputKind.DatabaseFile },
         new(WorkbookDataConnector.Database, "", false) { InputKind = WorkbookDataInputKind.DatabaseConnection },
         new(WorkbookDataConnector.Odbc, "", false) { InputKind = WorkbookDataInputKind.DriverConnection },
         new(WorkbookDataConnector.OleDb, "", false) { InputKind = WorkbookDataInputKind.DriverConnection }];

    public static bool IsTextualConnector(WorkbookDataConnector connector) => connector is
        WorkbookDataConnector.Csv or WorkbookDataConnector.Tsv or WorkbookDataConnector.Text or WorkbookDataConnector.Json or WorkbookDataConnector.Xml;

    /// <summary>Creates a command against the exact preview revision. Passing true explicitly accepts recorded source-schema drift.</summary>
    public static EditCommand PrepareApply(WorkbookDataPreview preview, bool acceptSchemaChange = false, string origin = "SDK")
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (preview.Command is not { } command) throw new InvalidOperationException("预览中仍有阻止加载的错误。");
        if (!acceptSchemaChange && preview.RequiresSchemaConsent) throw new InvalidOperationException("请先确认数据模式变化。");
        return new(Guid.NewGuid(), preview.DocumentId, preview.Revision, "local", command with { AcceptSchemaChange = acceptSchemaChange }, origin);
    }

    internal static WorkbookDocument WritableWorkbook(OfficeDocument document)
    {
        var book = document as WorkbookDocument ?? throw new ArgumentException("当前文档不是工作簿。", nameof(document));
        if (book.Protection is { LockStructure: true })
            throw new SpreadsheetProtectionException("工作簿结构受保护，无法修改数据连接。");
        return book;
    }

    internal static WorkbookDocument Load(OfficeDocument document, ApplyWorkbookDataConnection command, CancellationToken token = default)
    {
        var book = WritableWorkbook(document);
        var definition = command.Definition;
        ValidateDefinition(definition, book);
        ValidateReferenceVersions(definition, command.References);
        if (!command.References.IsDefaultOrEmpty)
            foreach (var version in command.References)
                ValidateLoadedReference(book, definition.Id, version.ConnectionId, token, version);
        ValidateSchema(command.SourceSchema); ValidateSchema(command.OutputSchema);
        if (!ValidHash(command.SourceSha256) || command.Rows.IsDefault ||
            (long)(command.Rows.Length + 1) * command.OutputSchema.Length > MaximumCells ||
            command.Rows.Any(row => row.IsDefault || row.Length != command.OutputSchema.Length))
            throw new InvalidDataException("待加载的数据超出预算或模式无效。");
        int sheetIndex = DocumentValidation.IndexOf(book.Sheets, sheet => sheet.Id == definition.WorksheetId);
        var sheet = book.Sheets[sheetIndex];
        var previous = book.DataConnections.FirstOrDefault(item => item.Definition.Id == definition.Id);
        if (previous is not null && (previous.Definition.WorksheetId != definition.WorksheetId || previous.Definition.Anchor != definition.Anchor))
            throw new InvalidOperationException("已有连接的加载位置固定。保留原结果并移除连接后可以选择新的位置。");
        if (previous is null && book.DataConnections.Length >= MaximumConnections)
            throw new InvalidDataException("工作簿连接数量超出预算。");
        if (previous is not null && !command.AcceptSchemaChange &&
            (!SchemaChanges(previous.SourceSchema, command.SourceSchema).IsEmpty ||
             !SchemaChanges(previous.OutputSchema, command.OutputSchema).IsEmpty))
            throw new InvalidOperationException("请先确认数据模式变化。");
        if (sheet.Protection is not null)
            throw new SpreadsheetProtectionException("请先取消目标工作表保护。", sheet.Id);

        var end = new CellAddress(definition.Anchor.Row + command.Rows.Length, definition.Anchor.Column + command.OutputSchema.Length - 1);
        if (!end.IsValid) throw new InvalidDataException("加载区域超出工作表边界。");
        var range = new CellRange(definition.Anchor, end);
        var oldRange = previous?.OutputRange;
        if (previous is not null && previous.OutputSha256 != Fingerprint(sheet, previous.OutputRange, token))
            throw new InvalidOperationException("先前加载的单元格已编辑。请恢复原值，或移除连接并选择新的加载位置。");
        if (book.DataConnections.Any(item => item.Definition.Id != definition.Id && item.Definition.WorksheetId == sheet.Id &&
                item.OutputRange.Intersects(range)))
            throw new InvalidOperationException("加载区域与其他数据连接重叠。");
        if (sheet.Merges.Any(item => Touches(item.Range)) || sheet.Tables.Any(item => Touches(item.Range)) ||
            sheet.PivotTables.Any(item => Touches(item.Output)) || sheet.ArrayFormulas.Any(item => Touches(item.Range)))
            throw new InvalidOperationException("加载区域需要普通单元格。请避开合并区域、结构化表格、数据透视表和数组。");
        var calculator = new WorkbookCalculation(book);
        if (calculator.Spills(sheet.Id).Any(item => item.Range is { } area && Touches(area)))
            throw new InvalidOperationException("加载区域与溢出公式重叠。");

        var edits = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
        foreach (var address in WorkbookLegacyArrays.Addresses(range))
        {
            token.ThrowIfCancellationRequested();
            var existing = sheet.Cells.GetValueOrDefault(address);
            if (existing is { Input.Length: > 0 } && oldRange?.Contains(address) != true)
                throw new InvalidOperationException($"加载区域 {address} 已有值。");
            int row = address.Row - range.Top, column = address.Column - range.Left;
            var value = row == 0 ? FormulaValue.String(command.OutputSchema[column].Name) : command.Rows[row - 1][column];
            var replacement = Materialize(value, existing?.Style);
            if (replacement != existing) edits.Add(address, replacement);
        }
        if (oldRange is { } prior)
            foreach (var address in WorkbookLegacyArrays.Addresses(prior))
            {
                token.ThrowIfCancellationRequested();
                if (!range.Contains(address) && sheet.Cells.GetValueOrDefault(address) is { } existing)
                    edits.Add(address, Materialize(FormulaValue.Blank, existing.Style));
            }
        var resized = edits.Count == 0 ? book : (WorkbookDocument)new SetCells(sheet.Id, edits.ToImmutable()).ApplyChecked(book);
        var saved = new WorkbookDataConnection(definition, command.SourceSha256, command.ObservedAt, command.SourceSchema,
            command.OutputSchema, command.Rows.Length + 1, Fingerprint(resized.Sheets[sheetIndex], range, token))
        { References = command.References };
        var connections = previous is null ? book.DataConnections.Add(saved) : book.DataConnections.Replace(previous, saved);
        ValidateConnections(resized, connections);
        return resized with { DataConnections = connections };

        bool Touches(CellRange area) => area.Intersects(range) || oldRange?.Intersects(area) == true;
    }

    private static Cell? Materialize(FormulaValue value, CellStyle? style) => value.Kind switch
    {
        FormulaValueKind.Blank => style is null ? null : new("", Style: style),
        FormulaValueKind.Text when value.Text?.Length == 0 => style is null ? null : new("", Style: style),
        FormulaValueKind.Text when ValidText(value.Text, 32_767) => new(value.Text!, CellValueKind.Text, style),
        FormulaValueKind.Number when double.IsFinite(value.Number) => new(value.Number.ToString("R", CultureInfo.InvariantCulture), CellValueKind.Number, style),
        FormulaValueKind.Boolean when value.Number is 0 or 1 => new(value.Number == 1 ? "TRUE" : "FALSE", CellValueKind.Boolean, style),
        _ => throw new InvalidDataException("连接数据只能包含空白、文本、有限数值或布尔值。")
    };

    private static string Fingerprint(Worksheet sheet, CellRange range, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        foreach (var address in WorkbookLegacyArrays.Addresses(range))
        {
            token.ThrowIfCancellationRequested();
            var cell = sheet.Cells.GetValueOrDefault(address);
            if (cell is { IsFormula: true }) { writer.Write((byte)255); writer.Write(cell.Input); }
            else if (string.IsNullOrEmpty(cell?.Input)) writer.Write((byte)FormulaValueKind.Blank);
            else
            {
                var value = FormulaValue.FromCell(cell);
                writer.Write((byte)value.Kind);
                if (value.Kind is FormulaValueKind.Number or FormulaValueKind.Boolean) writer.Write(value.Number);
                else if (value.Text is not null) writer.Write(value.Text);
            }
            hash.AppendData(buffer.GetBuffer().AsSpan(0, (int)buffer.Position));
            buffer.Position = 0;
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal static void ValidateConnections(WorkbookDocument workbook, ImmutableArray<WorkbookDataConnection> items)
    {
        if (items.IsDefault || items.Length > MaximumConnections) throw new InvalidDataException("连接数量超出预算。");
        var ids = new HashSet<Guid>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < items.Length; index++)
        {
            var item = items[index] ?? throw new InvalidDataException("连接记录无效。");
            ValidateDefinition(item.Definition, workbook);
            ValidateSchema(item.SourceSchema); ValidateSchema(item.OutputSchema);
            ValidateReferenceVersions(item.Definition, item.References);
            if (!ids.Add(item.Definition.Id) || !names.Add(item.Definition.Name) || !ValidHash(item.SourceSha256) || !ValidHash(item.OutputSha256) ||
                item.OutputRows < 1 || (long)item.OutputRows * item.OutputSchema.Length > MaximumCells || !item.OutputRange.End.IsValid ||
                items.Take(index).Any(other => other.Definition.WorksheetId == item.Definition.WorksheetId && other.OutputRange.Intersects(item.OutputRange)))
                throw new InvalidDataException("连接记录重复、加载区域重叠或超出预算。");
        }
        foreach (var item in items)
            foreach (Guid target in ReferencedConnections(item.Definition))
                if (ReachesConnection(items, target, item.Definition.Id))
                    throw new InvalidDataException("数据连接引用形成了循环。");
    }

    internal static void ValidateDefinition(WorkbookDataConnectionDefinition definition, WorkbookDocument workbook)
    {
        if (definition is null || definition.Id == Guid.Empty || !ValidName(definition.Name) || !definition.Anchor.IsValid ||
            !workbook.Sheets.Any(sheet => sheet.Id == definition.WorksheetId) || definition.Source is not { } source ||
            !ValidName(source.Label) || source.Label.IndexOfAny(['/', '\\', ':']) >= 0 || !Enum.IsDefined(source.Connector) ||
            !Enum.IsDefined(source.Encoding) ||
            source.Representation is { } format &&
            (source.Connector is not (WorkbookDataConnector.Folder or WorkbookDataConnector.Http) || !IsTextualConnector(format)) ||
            (source.Connector == WorkbookDataConnector.Text || source.Representation == WorkbookDataConnector.Text) &&
            source.TextDelimiter is not (',' or ';' or '\t' or '|') || definition.Steps.IsDefault || definition.Steps.Length > MaximumSteps)
            throw new InvalidDataException("数据连接名称、目标或来源选项无效。来源标签应使用简短名称。");
        foreach (var step in definition.Steps) ValidateStep(step);
    }

    private static void ValidateSchema(ImmutableArray<WorkbookDataColumn> schema)
    {
        if (schema.IsDefaultOrEmpty || schema.Length > MaximumColumns || schema.Any(column => column is null || !ValidName(column.Name) ||
                !Enum.IsDefined(column.Type)) || schema.Select(item => item.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != schema.Length)
            throw new InvalidDataException("列名重复、空白或超出模式预算。");
    }

    private static bool ValidName(string? value) => !string.IsNullOrWhiteSpace(value) && ValidText(value, 255);
    private static bool ValidText(string? value, int max)
    {
        if (value is null || value.Length > max) return false;
        try { XmlConvert.VerifyXmlChars(value); return true; }
        catch (XmlException) { return false; }
    }

    private static bool ValidHash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
}
