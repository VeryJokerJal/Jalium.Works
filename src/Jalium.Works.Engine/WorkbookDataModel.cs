using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum WorkbookModelType { Blank, Text, WholeNumber, DecimalNumber, Currency, Boolean, DateTime }

/// <summary>A typed value in a workbook's column store. Blank is distinct from zero and empty text.</summary>
public readonly record struct WorkbookModelValue
{
    private WorkbookModelValue(WorkbookModelType type, long bits, string? text = null)
    {
        Type = type;
        Bits = bits;
        Text = text;
    }

    public WorkbookModelType Type { get; }
    public string? Text { get; }
    internal long Bits { get; }
    public bool IsBlank => Type == WorkbookModelType.Blank;
    public bool IsNumeric => Type is WorkbookModelType.WholeNumber or WorkbookModelType.DecimalNumber or WorkbookModelType.Currency;

    public static WorkbookModelValue FromText(string text) =>
        new(WorkbookModelType.Text, 0, text ?? throw new ArgumentNullException(nameof(text)));

    public static WorkbookModelValue FromInteger(long value) => new(WorkbookModelType.WholeNumber, value);

    public static WorkbookModelValue FromNumber(double value)
    {
        if (!double.IsFinite(value)) throw new ArgumentOutOfRangeException(nameof(value), "模型数值必须有限。");
        return new(WorkbookModelType.DecimalNumber, BitConverter.DoubleToInt64Bits(value == 0 ? 0 : value));
    }

    public static WorkbookModelValue FromCurrency(decimal value) =>
        new(WorkbookModelType.Currency, checked((long)decimal.Round(value * 10_000m, 0, MidpointRounding.ToEven)));

    public static WorkbookModelValue FromBoolean(bool value) => new(WorkbookModelType.Boolean, value ? 1 : 0);

    public static WorkbookModelValue FromDateTime(DateTime value) => new(WorkbookModelType.DateTime, value.Ticks);

    public long GetInteger() => Type == WorkbookModelType.WholeNumber ? Bits : throw WrongType();
    public decimal GetCurrency() => Type == WorkbookModelType.Currency ? Bits / 10_000m : throw WrongType();
    public bool GetBoolean() => Type == WorkbookModelType.Boolean ? Bits != 0 : throw WrongType();
    public DateTime GetDateTime() => Type == WorkbookModelType.DateTime ? new(Bits, DateTimeKind.Unspecified) : throw WrongType();

    public double GetNumber() => Type switch
    {
        WorkbookModelType.WholeNumber => Bits,
        WorkbookModelType.DecimalNumber => BitConverter.Int64BitsToDouble(Bits),
        WorkbookModelType.Currency => (double)GetCurrency(),
        _ => throw WrongType()
    };

    internal decimal GetExactNumber() => Type switch
    {
        WorkbookModelType.WholeNumber => Bits,
        WorkbookModelType.Currency => GetCurrency(),
        WorkbookModelType.DecimalNumber => checked((decimal)GetNumber()),
        _ => throw WrongType()
    };

    public override string ToString() => Type switch
    {
        WorkbookModelType.Text => Text!,
        WorkbookModelType.WholeNumber => Bits.ToString(CultureInfo.InvariantCulture),
        WorkbookModelType.DecimalNumber => GetNumber().ToString("G17", CultureInfo.InvariantCulture),
        WorkbookModelType.Currency => GetCurrency().ToString("0.0000", CultureInfo.InvariantCulture),
        WorkbookModelType.Boolean => GetBoolean() ? "TRUE" : "FALSE",
        WorkbookModelType.DateTime => GetDateTime().ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
        _ => ""
    };

    internal static WorkbookModelValue FromStorage(WorkbookModelType type, long bits) => new(type, bits);

    private static InvalidOperationException WrongType() => new("值的类型与读取方式不匹配。");
}

internal sealed class WorkbookModelValueComparer : IEqualityComparer<WorkbookModelValue>
{
    internal static readonly WorkbookModelValueComparer Instance = new();

    public bool Equals(WorkbookModelValue left, WorkbookModelValue right) =>
        left.Type == right.Type && (left.Type == WorkbookModelType.Text
            ? StringComparer.OrdinalIgnoreCase.Equals(left.Text, right.Text)
            : left.Bits == right.Bits);

    public int GetHashCode(WorkbookModelValue value) => value.Type == WorkbookModelType.Text
        ? HashCode.Combine(value.Type, StringComparer.OrdinalIgnoreCase.GetHashCode(value.Text!))
        : HashCode.Combine(value.Type, value.Bits);
}

/// <summary>Immutable typed values, with a bitmap for blanks and dictionary codes for text.</summary>
public sealed record WorkbookModelColumn(Guid Id, string Name, WorkbookModelType Type, ImmutableArray<long> Data)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<ulong> BlankWords { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<string> TextDictionary { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Expression { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsKey { get; init; }

    [JsonIgnore]
    public int Count => Data.IsDefault ? 0 : Data.Length;

    public WorkbookModelValue GetValue(int row)
    {
        if ((uint)row >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(row));
        if (IsBlankAt(row)) return default;
        return Type == WorkbookModelType.Text
            ? WorkbookModelValue.FromText(TextDictionary[(int)Data[row]])
            : WorkbookModelValue.FromStorage(Type, Data[row]);
    }

    public static WorkbookModelColumn Create(string name, WorkbookModelType type, IEnumerable<WorkbookModelValue> values,
        bool isKey = false, Guid? id = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(values);
        var builder = new WorkbookModelColumnBuilder(type);
        int row = 0;
        foreach (var value in values)
        {
            if ((row++ & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            builder.Add(value);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return builder.Build(id ?? Guid.NewGuid(), name) with { IsKey = isKey };
    }

    internal bool IsBlankAt(int row) => !BlankWords.IsDefaultOrEmpty && (row >> 6) < BlankWords.Length &&
        (BlankWords[row >> 6] & (1UL << (row & 63))) != 0;
}

internal sealed class WorkbookModelColumnBuilder
{
    private readonly ImmutableArray<long>.Builder _data = ImmutableArray.CreateBuilder<long>();
    private readonly List<ulong> _blanks = [];
    private readonly Dictionary<string, int>? _codes;
    private readonly List<string>? _texts;
    private readonly WorkbookModelType _type;

    internal WorkbookModelColumnBuilder(WorkbookModelType type)
    {
        if (!Enum.IsDefined(type) || type == WorkbookModelType.Blank) throw new ArgumentOutOfRangeException(nameof(type));
        _type = type;
        if (type == WorkbookModelType.Text)
        {
            _codes = new(StringComparer.Ordinal);
            _texts = [];
        }
    }

    internal void Add(WorkbookModelValue value)
    {
        if (value.IsBlank)
        {
            int row = _data.Count;
            int word = row >> 6;
            while (_blanks.Count <= word) _blanks.Add(0);
            _blanks[word] |= 1UL << (row & 63);
            _data.Add(0);
            return;
        }
        if (value.Type != _type) throw new ArgumentException("模型列只能保存声明类型的值。", nameof(value));
        long data = value.Bits;
        if (_codes is { } codes)
        {
            string text = value.Text!;
            if (!codes.TryGetValue(text, out int code))
            {
                code = _texts!.Count;
                codes.Add(text, code);
                _texts.Add(text);
            }
            data = code;
        }
        _data.Add(data);
    }

    internal WorkbookModelColumn Build(Guid id, string name) =>
        new(id, name, _type, _data.DrainToImmutable())
        {
            BlankWords = _blanks.Count == 0 ? default : [.. _blanks],
            TextDictionary = _texts is { Count: > 0 } texts ? [.. texts] : default
        };
}

public readonly record struct WorkbookModelField(Guid TableId, Guid ColumnId);

public sealed record WorkbookModelTable(Guid Id, string Name, ImmutableArray<WorkbookModelColumn> Columns)
{
    [JsonIgnore]
    public int RowCount => Columns.IsDefaultOrEmpty ? 0 : Columns.FirstOrDefault(column => column is { Expression: null })?.Count ?? 0;

    public WorkbookModelField Field(string column) => new(Id,
        Columns.FirstOrDefault(item => item.Name.Equals(column, StringComparison.OrdinalIgnoreCase))?.Id ??
        throw new ArgumentException($"找不到模型列 {Name}[{column}]。", nameof(column)));
}

public enum WorkbookModelCardinality { OneToMany, ManyToOne, OneToOne }
public enum WorkbookModelFilterDirection { FromTo, ToFrom, Both }

public sealed record WorkbookModelRelationship(Guid Id, string Name, WorkbookModelField From, WorkbookModelField To,
    WorkbookModelCardinality Cardinality, WorkbookModelFilterDirection Direction, bool Active = true);

public sealed record WorkbookModelMeasure(Guid Id, Guid TableId, string Name, string Expression, string? NumberFormat = null);

public sealed record WorkbookModelHierarchy(Guid Id, Guid TableId, string Name, ImmutableArray<Guid> Levels);

/// <summary>Tables, relationships and calculations stored independently of worksheet cells.</summary>
public sealed record WorkbookDataModel(
    ImmutableArray<WorkbookModelTable> Tables,
    ImmutableArray<WorkbookModelRelationship> Relationships,
    ImmutableArray<WorkbookModelMeasure> Measures,
    ImmutableArray<WorkbookModelHierarchy> Hierarchies)
{
    public static WorkbookDataModel Empty { get; } = new([], [], [], []);

    [JsonIgnore]
    public bool IsEmpty => Tables.IsDefaultOrEmpty && Relationships.IsDefaultOrEmpty &&
        Measures.IsDefaultOrEmpty && Hierarchies.IsDefaultOrEmpty;

    public WorkbookModelTable Table(string name) =>
        Tables.FirstOrDefault(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ??
        throw new ArgumentException($"找不到模型表 {name}。", nameof(name));
}
