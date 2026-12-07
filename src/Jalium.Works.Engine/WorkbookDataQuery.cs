using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

public static partial class WorkbookDataConnections
{
    /// <summary>Parses and previews explicitly supplied source bytes without accessing any file or network resource.</summary>
    public static WorkbookDataPreview Preview(DocumentSnapshot snapshot, WorkbookDataConnectionDefinition definition,
        ReadOnlyMemory<byte> source, DateTimeOffset observedAt, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var book = WritableWorkbook(snapshot.Document);
        ValidateDefinition(definition, book);
        var issues = ImmutableArray.CreateBuilder<WorkbookDataDiagnostic>();
        var data = ReadTextual(source, definition.Source, issues, cancellationToken);
        string hash = Convert.ToHexStringLower(SHA256.HashData(source.Span));
        return PreparePreview(book, snapshot.Revision, definition, data, hash, observedAt, issues, cancellationToken);
    }

    /// <summary>Creates a revision-bound preview from a connector's scalar result.</summary>
    public static WorkbookDataPreview PreviewTable(DocumentSnapshot snapshot, WorkbookDataConnectionDefinition definition,
        WorkbookDataTable table, DateTimeOffset observedAt, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(table);
        var book = WritableWorkbook(snapshot.Document);
        ValidateDefinition(definition, book);
        var data = new QueryData(table.Columns, table.Rows, FirstSourceRow: 1, table.ColumnTypes);
        ValidateTable(table, cancellationToken);
        return PreparePreview(book, snapshot.Revision, definition, data, HashTable(table, cancellationToken), observedAt,
            ImmutableArray.CreateBuilder<WorkbookDataDiagnostic>(), cancellationToken);
    }

    /// <summary>Reads a flat table from bytes acquired by a host connector.</summary>
    public static WorkbookDataTable ReadTable(ReadOnlyMemory<byte> source, WorkbookDataSource format, CancellationToken cancellationToken = default)
    {
        var issues = ImmutableArray.CreateBuilder<WorkbookDataDiagnostic>();
        var data = ReadTextual(source, format, issues, cancellationToken);
        if (issues.Count != 0) throw new InvalidDataException($"来源第 {issues[0].Row} 行：{issues[0].Message}");
        return new(data.Names, data.Rows);
    }

    /// <summary>Reads an OData v4 JSON collection and its opaque continuation link.</summary>
    public static WorkbookODataPage ReadODataPage(ReadOnlyMemory<byte> source, WorksheetTextEncoding encoding = WorksheetTextEncoding.Utf8,
        CancellationToken cancellationToken = default)
    {
        string text = SourceText(source, encoding, cancellationToken);
        using var json = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 8 });
        if (json.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("OData 响应需要 JSON 对象。");
        JsonElement values = default;
        string? next = null;
        bool hasNext = false;
        foreach (var field in json.RootElement.EnumerateObject())
        {
            if (field.NameEquals("value"))
            {
                if (values.ValueKind != JsonValueKind.Undefined || field.Value.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("OData 响应需要唯一的 value 数组。");
                values = field.Value;
            }
            else if (field.NameEquals("@odata.nextLink") || field.NameEquals("@nextLink"))
            {
                if (hasNext || field.Value.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(next = field.Value.GetString()))
                    throw new InvalidDataException("OData 响应的下一页链接无效。");
                hasNext = true;
            }
        }
        if (values.ValueKind != JsonValueKind.Array) throw new InvalidDataException("OData 响应缺少 value 数组。");
        var data = ReadJsonRecords(values, cancellationToken, odata: true, allowEmpty: true);
        return new(new(data.Names, data.Rows), next);
    }

    private static QueryData ReadTextual(ReadOnlyMemory<byte> source, WorkbookDataSource format,
        ImmutableArray<WorkbookDataDiagnostic>.Builder issues, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(format);
        if (!IsTextualConnector(format.Connector) ||
            format.Connector == WorkbookDataConnector.Text && format.TextDelimiter is not (',' or ';' or '\t' or '|'))
            throw new InvalidDataException("文本源格式或分隔符无效。其他连接器需要运行时源配置。");
        string text = SourceText(source, format.Encoding, token);
        return format.Connector switch
        {
            WorkbookDataConnector.Json => ReadJson(text, token),
            WorkbookDataConnector.Xml => ReadXml(text, token),
            _ => ReadText(text, format, issues, token)
        };
    }

    private static string SourceText(ReadOnlyMemory<byte> source, WorksheetTextEncoding encoding, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (source.Length == 0 || source.Length > MaximumBytes || !Enum.IsDefined(encoding))
            throw new InvalidDataException("连接源为空、超出 4 MiB 预算或编码无效。");
        string text = WorksheetCleanup.DecodeSource(source.ToArray(), encoding);
        token.ThrowIfCancellationRequested();
        return text;
    }

    private static WorkbookDataPreview PreparePreview(WorkbookDocument book, long revision,
        WorkbookDataConnectionDefinition definition, QueryData data, string hash, DateTimeOffset observedAt,
        ImmutableArray<WorkbookDataDiagnostic>.Builder issues, CancellationToken cancellationToken)
    {
        var incoming = data.Schema(cancellationToken);
        var previous = book.DataConnections.FirstOrDefault(item => item.Definition.Id == definition.Id);
        var drift = previous is null ? [] : SchemaChanges(previous.SourceSchema, incoming);
        var steps = ImmutableArray.CreateBuilder<WorkbookDataStepPreview>();
        var references = new QueryReferences(book, definition.Id);
        foreach (var step in definition.Steps)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var before = data.Schema(cancellationToken);
            var errors = step.Kind is WorkbookDataStepKind.SelectColumns or WorkbookDataStepKind.ConvertColumn
                ? RunStep(step, ref data, cancellationToken)
                : RunTransform(step, references, ref data, cancellationToken);
            steps.Add(new(steps.Count + 1, before, data.Schema(cancellationToken), errors)
            { RowCount = data.Rows.Length, Sample = data.Rows.Take(8).ToImmutableArray() });
        }
        var output = data.Schema(cancellationToken);
        var outputDrift = previous is null ? [] : SchemaChanges(previous.OutputSchema, output);
        var versions = references.Versions;
        var sample = data.Rows.Take(8).ToImmutableArray();
        ApplyWorkbookDataConnection? command = null;
        if (issues.Count == 0 && steps.All(step => step.Issues.IsEmpty))
        {
            var planned = new ApplyWorkbookDataConnection(definition, hash, observedAt, incoming, output, data.Rows, AcceptSchemaChange: true)
            { References = versions };
            try
            {
                _ = Load(book, planned, cancellationToken);
                command = planned;
            }
            catch (Exception error) when (error is InvalidDataException or InvalidOperationException or ArgumentException)
            {
                issues.Add(new(0, "", error.Message));
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(book.Id, revision, definition, incoming, output, sample, data.Rows.Length, drift,
            steps.ToImmutable(), issues.ToImmutable(), hash, observedAt, command)
        { OutputSchemaChanges = outputDrift, References = versions.IsDefault ? [] : versions };
    }

    private static void ValidateTable(WorkbookDataTable table, CancellationToken token)
    {
        if (table.Columns.IsDefaultOrEmpty || table.Columns.Length > MaximumColumns || table.Rows.IsDefault ||
            (long)(table.Rows.Length + 1) * table.Columns.Length > MaximumCells ||
            !table.ColumnTypes.IsDefault && (table.ColumnTypes.Length != table.Columns.Length ||
                table.ColumnTypes.Any(type => !Enum.IsDefined(type))) ||
            table.Columns.Any(name => !ValidName(name)) ||
            table.Columns.Distinct(StringComparer.OrdinalIgnoreCase).Count() != table.Columns.Length)
            throw new InvalidDataException("来源行列或类型超出查询预算，或者列名重复。");
        long size = table.Columns.Sum(name => Encoding.UTF8.GetByteCount(name));
        foreach (var row in table.Rows)
        {
            token.ThrowIfCancellationRequested();
            if (row.IsDefault || row.Length != table.Columns.Length) throw new InvalidDataException("来源记录列数不一致。");
            foreach (var value in row)
            {
                size += DataValueSize(value);
                if (size > MaximumBytes) throw new InvalidDataException("连接结果超出 4 MiB 预算。");
            }
        }
    }

    private static int DataValueSize(FormulaValue value) => value.Kind switch
    {
        FormulaValueKind.Blank => 1,
        FormulaValueKind.Number when double.IsFinite(value.Number) => 9,
        FormulaValueKind.Boolean when value.Number is 0 or 1 => 2,
        FormulaValueKind.Text when ValidText(value.Text, 32_767) => 1 + Encoding.UTF8.GetByteCount(value.Text!),
        _ => throw new InvalidDataException("查询包含无法放入单元格的值。")
    };

    private static string HashTable(WorkbookDataTable table, CancellationToken token)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(table.Columns.Length);
        foreach (string name in table.Columns) writer.Write(name);
        writer.Write(table.ColumnTypes.IsDefault ? 0 : table.ColumnTypes.Length);
        if (!table.ColumnTypes.IsDefault)
            foreach (var type in table.ColumnTypes) writer.Write((byte)type);
        writer.Write(table.Rows.Length);
        foreach (var row in table.Rows)
        {
            token.ThrowIfCancellationRequested();
            foreach (var value in row)
            {
                writer.Write((byte)value.Kind);
                if (value.Kind is FormulaValueKind.Number or FormulaValueKind.Boolean) writer.Write(value.Number);
                else if (value.Kind == FormulaValueKind.Text) writer.Write(value.Text!);
            }
        }
        return Convert.ToHexStringLower(SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length)));
    }

    internal static ImmutableArray<WorkbookDataSchemaChange> SchemaChanges(ImmutableArray<WorkbookDataColumn> previous,
        ImmutableArray<WorkbookDataColumn> current)
    {
        var after = current.ToDictionary(column => column.Name, column => column.Type, StringComparer.OrdinalIgnoreCase);
        var changed = ImmutableArray.CreateBuilder<WorkbookDataSchemaChange>();
        foreach (var item in previous)
        {
            if (!after.Remove(item.Name, out var latest)) changed.Add(new(item.Name, item.Type, null));
            else if (latest != item.Type) changed.Add(new(item.Name, item.Type, latest));
        }
        foreach (var item in current)
            if (after.ContainsKey(item.Name)) changed.Add(new(item.Name, null, item.Type));
        if (changed.Count == 0 && !previous.Select(column => column.Name).SequenceEqual(current.Select(column => column.Name)))
            foreach (var pair in previous.Zip(current).Where(pair => pair.First.Name != pair.Second.Name))
                changed.Add(new(pair.Second.Name, pair.First.Type, pair.Second.Type));
        return changed.ToImmutable();
    }

    private static QueryData ReadText(string text, WorkbookDataSource source,
        ImmutableArray<WorkbookDataDiagnostic>.Builder issues, CancellationToken token)
    {
        char separator = source.Connector switch { WorkbookDataConnector.Csv => ',', WorkbookDataConnector.Tsv => '\t', _ => source.TextDelimiter };
        var rows = new List<List<string>>();
        int fields = 0;
        foreach (var (row, column, value) in DelimitedText.Read(text, separator))
        {
            token.ThrowIfCancellationRequested();
            if (++fields > MaximumCells || column >= MaximumColumns) throw new InvalidDataException("来源行列超出查询预算。");
            if (row == rows.Count) rows.Add([]);
            rows[row].Add(value);
        }
        if (rows.Count == 0) throw new InvalidDataException("来源没有可读取的记录。");
        int width = rows[0].Count, first = source.FirstRowIsHeader ? 1 : 0;
        if ((long)(rows.Count + 1 - first) * width > MaximumCells) throw new InvalidDataException("来源区域超出 20,000 个单元格预算。");
        var names = source.FirstRowIsHeader ? rows[0].ToImmutableArray() : [.. Enumerable.Range(1, width).Select(index => $"Column{index}")];
        var result = ImmutableArray.CreateBuilder<ImmutableArray<FormulaValue>>();
        for (int index = first; index < rows.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var row = rows[index];
            if (row.Count != width && issues.Count < MaximumIssues) issues.Add(new(index + 1, "", $"此行包含 {row.Count} 列，预期 {width} 列。"));
            result.Add([.. Enumerable.Range(0, width).Select(column => column < row.Count ? Infer(row[column]) : FormulaValue.Blank)]);
        }
        return new(names, result.ToImmutable(), FirstSourceRow: first + 1);
    }

    private static QueryData ReadJson(string text, CancellationToken token)
    {
        using var json = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 4 });
        if (json.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("JSON 来源需要一组平面对象。");
        return ReadJsonRecords(json.RootElement, token);
    }

    private static QueryData ReadJsonRecords(JsonElement records, CancellationToken token, bool odata = false, bool allowEmpty = false)
    {
        return ReadRecords(records.EnumerateArray().Select(item =>
        {
            if (item.ValueKind != JsonValueKind.Object) throw new InvalidDataException("每条 JSON 记录需要一个平面对象。");
            return item.EnumerateObject().Where(field => !odata || !field.Name.Contains('@'))
                .Select(field => new KeyValuePair<string, FormulaValue>(field.Name, field.Value.ValueKind switch
            {
                JsonValueKind.String => FormulaValue.String(field.Value.GetString() ?? ""),
                JsonValueKind.True => FormulaValue.Boolean(true),
                JsonValueKind.False => FormulaValue.Boolean(false),
                JsonValueKind.Null => FormulaValue.Blank,
                JsonValueKind.Number => field.Value.TryGetDouble(out var number) && double.IsFinite(number) && field.Value.GetRawText().Count(char.IsAsciiDigit) <= 15
                    ? FormulaValue.Numeric(number) : FormulaValue.String(field.Value.GetRawText()),
                _ => throw new InvalidDataException($"JSON 字段「{field.Name}」需要标量。")
            }));
        }), token, allowEmpty);
    }

    private static QueryData ReadXml(string text, CancellationToken token)
    {
        using var input = new StringReader(text);
        using var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaximumBytes,
            IgnoreComments = true, IgnoreProcessingInstructions = true
        });
        var root = XDocument.Load(reader).Root ?? throw new InvalidDataException("XML 来源没有根元素。");
        if (HasNonRecords(root)) throw new InvalidDataException("XML 根元素需要包含一组记录元素。");
        XName? recordType = root.Elements().FirstOrDefault()?.Name;
        return ReadRecords(root.Elements().Select(record =>
        {
            if (record.Name != recordType || HasNonRecords(record))
                throw new InvalidDataException("XML 记录需要使用相同的元素名和独立的字段元素。");
            return record.Elements().Select(field =>
            {
                if (field.HasElements || field.Attributes().Any(attr => !attr.IsNamespaceDeclaration))
                    throw new InvalidDataException($"XML 字段「{field.Name.LocalName}」需要纯文本。");
                return new KeyValuePair<string, FormulaValue>(field.Name.LocalName, Infer(field.Value));
            });
        }), token);

        static bool HasNonRecords(XElement element) => element.Attributes().Any(attr => !attr.IsNamespaceDeclaration) ||
            element.Nodes().OfType<XText>().Any(node => !string.IsNullOrWhiteSpace(node.Value));
    }

    private static QueryData ReadRecords(IEnumerable<IEnumerable<KeyValuePair<string, FormulaValue>>> entries, CancellationToken token,
        bool allowEmpty = false)
    {
        var names = new List<string>();
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var values = new List<Dictionary<string, FormulaValue>>();
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            var row = new Dictionary<string, FormulaValue>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in entry)
            {
                token.ThrowIfCancellationRequested();
                if (!ValidName(name) || !row.TryAdd(name, value)) throw new InvalidDataException("结构化来源含重复或不支持的字段名称。");
                if (known.Add(name)) names.Add(name);
                if (names.Count > MaximumColumns) throw new InvalidDataException("来源列超出查询预算。");
            }
            values.Add(row);
            if ((long)(values.Count + 1) * Math.Max(1, names.Count) > MaximumCells)
                throw new InvalidDataException("来源区域超出 20,000 个单元格预算。");
        }
        if (names.Count == 0 && (!allowEmpty || values.Count != 0)) throw new InvalidDataException("来源没有可读取的列。");
        return new([.. names], [.. values.Select(row => names.Select(name => row.GetValueOrDefault(name)).ToImmutableArray())], FirstSourceRow: 1);
    }

    private static ImmutableArray<WorkbookDataDiagnostic> RunStep(WorkbookDataStep step, ref QueryData data, CancellationToken token)
    {
        var current = data;
        var columns = step.Columns.Select(name => current.Names.IndexOf(name, StringComparer.OrdinalIgnoreCase)).ToArray();
        var issues = ImmutableArray.CreateBuilder<WorkbookDataDiagnostic>();
        for (int column = 0; column < columns.Length && issues.Count < MaximumIssues; column++)
            if (columns[column] < 0) issues.Add(new(0, step.Columns[column], "上游来源缺少此列。请修改查询步骤。"));
        if (issues.Count > 0) return issues.ToImmutable();
        var rows = ImmutableArray.CreateBuilder<ImmutableArray<FormulaValue>>(current.Rows.Length);
        if (step.Kind == WorkbookDataStepKind.SelectColumns)
        {
            foreach (var row in current.Rows)
            {
                token.ThrowIfCancellationRequested();
                rows.Add([.. columns.Select(column => row[column])]);
            }
            data = current with
            {
                Names = [.. columns.Select(column => current.Names[column])], Rows = rows.MoveToImmutable(),
                ColumnTypes = current.ColumnTypes.IsDefault ? default : [.. columns.Select(column => current.ColumnTypes[column])]
            };
            return [];
        }
        int target = columns[0];
        for (int index = 0; index < current.Rows.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var row = current.Rows[index];
            if (TryConvert(row[target], step.Type, out var value)) rows.Add(row.SetItem(target, value));
            else
            {
                rows.Add(row);
                if (issues.Count < MaximumIssues) issues.Add(new(index + current.FirstSourceRow, current.Names[target], $"无法转换为 {step.Type}。"));
            }
        }
        var hints = current.ColumnTypes.IsDefault ? ImmutableArray.CreateRange(new WorkbookDataType[current.Names.Length]) : current.ColumnTypes;
        data = current with { Rows = rows.MoveToImmutable(), ColumnTypes = hints.SetItem(target, step.Type) };
        return issues.ToImmutable();
    }

    private static bool TryConvert(FormulaValue value, WorkbookDataType type, out FormulaValue converted)
    {
        converted = value;
        if (value.Kind == FormulaValueKind.Blank || Kind(value) == type) return true;
        string input = value.Display(culture: CultureInfo.InvariantCulture);
        if (type == WorkbookDataType.Text) { converted = FormulaValue.String(input); return true; }
        if (type == WorkbookDataType.Boolean && bool.TryParse(input, out var flag))
        { converted = FormulaValue.Boolean(flag); return true; }
        if (type == WorkbookDataType.Number && double.TryParse(input, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) &&
            double.IsFinite(number)) { converted = FormulaValue.Numeric(number); return true; }
        return false;
    }

    private static FormulaValue Infer(string value)
    {
        if (value.Length == 0) return FormulaValue.Blank;
        if (value.Equals("true", StringComparison.OrdinalIgnoreCase) || value.Equals("false", StringComparison.OrdinalIgnoreCase))
            return FormulaValue.Boolean(value.Equals("true", StringComparison.OrdinalIgnoreCase));
        var digits = value.AsSpan(value[0] is '-' or '+' ? 1 : 0);
        if (digits is ['0', var next, ..] && char.IsAsciiDigit(next)) return FormulaValue.String(value);
        return value.Count(char.IsAsciiDigit) <= 15 &&
            double.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double number) &&
            double.IsFinite(number) ? FormulaValue.Numeric(number) : FormulaValue.String(value);
    }

    private static WorkbookDataType Kind(FormulaValue value) => value.Kind switch
    {
        FormulaValueKind.Text => WorkbookDataType.Text, FormulaValueKind.Boolean => WorkbookDataType.Boolean,
        FormulaValueKind.Number => WorkbookDataType.Number, _ => WorkbookDataType.Blank
    };

    private sealed record QueryData(ImmutableArray<string> Names, ImmutableArray<ImmutableArray<FormulaValue>> Rows, int FirstSourceRow,
        ImmutableArray<WorkbookDataType> ColumnTypes = default)
    {
        internal ImmutableArray<WorkbookDataColumn> Schema(CancellationToken token)
        {
            var types = new WorkbookDataType[Names.Length];
            foreach (var row in Rows)
            {
                token.ThrowIfCancellationRequested();
                for (int column = 0; column < types.Length; column++)
                {
                    var found = Kind(row[column]);
                    if (found == WorkbookDataType.Blank) continue;
                    types[column] = types[column] == WorkbookDataType.Blank || types[column] == found ? found : WorkbookDataType.Mixed;
                }
            }
            return [.. Names.Select((name, index) => new WorkbookDataColumn(name,
                types[index] == WorkbookDataType.Blank && !ColumnTypes.IsDefault ? ColumnTypes[index] : types[index]))];
        }
    }
}
