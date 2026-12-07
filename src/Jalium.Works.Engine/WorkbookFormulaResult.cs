using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum WorkbookCalculationMode { Automatic, Manual, AutomaticExceptDataTables }

public enum WorkbookFormulaResultOrigin { None, Calculated, Imported }

public sealed record WorkbookFormulaResult(string Formula, long Revision, FormulaValue Value)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkbookArrayResult? Array { get; init; }

    [JsonIgnore]
    internal bool IsValid => Formula is { Length: > 1 and <= 32_767 } && Formula[0] == '=' && Revision >= 0 &&
        ValidValue(Value) && Array is not { IsValid: false };

    internal static bool ValidValue(FormulaValue value) =>
        Enum.IsDefined(value.Kind) && double.IsFinite(value.Number) && value.Text is not { Length: > 32_767 };
}

public sealed record WorkbookArrayResult(int Rows, int Columns, ImmutableArray<FormulaValue> Values)
{
    [JsonIgnore]
    internal bool IsValid => Rows > 0 && Columns > 0 && (long)Rows * Columns <= DocumentValidation.MaximumCells &&
        !Values.IsDefault && (long)Rows * Columns == Values.Length && Values.All(WorkbookFormulaResult.ValidValue);
}
