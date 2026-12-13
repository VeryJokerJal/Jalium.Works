using System.Collections.Frozen;
using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public enum ExcelFunctionParameter { Scalar, Number, Text, Boolean, Range }

/// <summary>Arguments are immutable row-major values. Scalars have one row and one column.</summary>
public delegate ValueTask<FormulaValue> ExcelFunctionHandler(ImmutableArray<WorkbookArrayResult> arguments,
    CancellationToken cancellationToken);

/// <summary>A trusted, statically supplied callback. Pure functions may share successes within a generation.</summary>
public sealed record ExcelCustomFunction(string Name, ImmutableArray<ExcelFunctionParameter> Parameters,
    ExcelFunctionHandler Evaluate, bool IsPure = false)
{
    public string? Description { get; init; }
}

public sealed record ExcelCustomFunctionHint(string Name, string Signature, int ArgumentIndex,
    ExcelFunctionParameter? Parameter, bool IsExtraArgument, bool IsGranted, string? Description);

public sealed record ExcelFunctionLimits
{
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan TotalTimeout { get; init; } = TimeSpan.FromSeconds(60);
    public int MaximumCalls { get; init; } = 1_024;
    public int MaximumArgumentValues { get; init; } = 100_000;
    public int MaximumTextCharacters { get; init; } = 1_000_000;
}

public enum ExcelFunctionFailure { PermissionDenied, InvalidArguments, InvalidResult, TimedOut, Failed, BudgetExceeded }

public sealed record ExcelFunctionIssue(string Function, Guid WorksheetId, CellAddress Address, ExcelFunctionFailure Failure);

/// <summary>Issues are bounded and contain neither arguments, return values nor exception messages.</summary>
public sealed record ExcelFunctionReport(long Generation, long Revision, int EvaluatedFormulas, int Calls, int Reused,
    int Failures, ImmutableArray<ExcelFunctionIssue> Issues);

/// <summary>Immutable host registry. Only names explicitly granted by the host are callable.</summary>
public sealed class ExcelFunctionSet
{
    internal readonly FrozenDictionary<string, ExcelCustomFunction> Definitions;
    internal readonly FrozenSet<string> Allowed;
    // A timed-out delegate continues to hold its slot until it actually returns.
    internal readonly SemaphoreSlim Slots = new(4, 4);
    public ImmutableArray<string> Names { get; }
    public ImmutableArray<string> GrantedNames { get; }
    public ExcelFunctionLimits Limits { get; }

    public ExcelFunctionSet(IEnumerable<ExcelCustomFunction> functions, IEnumerable<string>? allowedFunctions = null,
        ExcelFunctionLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(functions);
        Limits = limits ?? new();
        if (Limits.Timeout <= TimeSpan.Zero || Limits.Timeout > TimeSpan.FromMinutes(1) ||
            Limits.TotalTimeout <= TimeSpan.Zero || Limits.TotalTimeout > TimeSpan.FromMinutes(10) ||
            Limits.MaximumCalls is < 1 or > 10_000 || Limits.MaximumArgumentValues is < 1 or > 1_000_000 ||
            Limits.MaximumTextCharacters is < 1 or > 8_000_000)
            throw new ArgumentOutOfRangeException(nameof(limits));

        var definitions = new Dictionary<string, ExcelCustomFunction>(StringComparer.OrdinalIgnoreCase);
        foreach (var function in functions)
        {
            if (function is null || function.Evaluate is null || function.Parameters.IsDefault ||
                function.Description is { Length: > 160 } || function.Description?.Any(char.IsControl) == true ||
                function.Parameters.Length > 32 || function.Parameters.Any(parameter => !Enum.IsDefined(parameter)) ||
                !IsValidName(function.Name) || definitions.Count >= 256 ||
                !definitions.TryAdd(function.Name.ToUpperInvariant(), function))
                throw new ArgumentException("自定义函数的名称或参数无效，或名称已被占用。", nameof(functions));
        }
        if (definitions.Count == 0) throw new ArgumentException("请注册至少一个自定义函数。", nameof(functions));
        Definitions = definitions.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        var granted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in allowedFunctions ?? [])
        {
            if (name is null || !definitions.ContainsKey(name))
                throw new ArgumentException("只能授权已注册的自定义函数。", nameof(allowedFunctions));
            granted.Add(name.ToUpperInvariant());
        }
        Allowed = granted.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        Names = [.. definitions.Keys.Order(StringComparer.Ordinal)];
        GrantedNames = [.. granted.Order(StringComparer.Ordinal)];
    }

    /// <summary>Get argument help without executing a callback or reading argument values.</summary>
    public ExcelCustomFunctionHint? GetFormulaHint(string formula, int caretIndex,
        WorksheetFormulaLocale locale = WorksheetFormulaLocale.EnUs, WorkbookDocument? workbook = null, Guid? worksheetId = null)
    {
        ArgumentNullException.ThrowIfNull(formula);
        if (caretIndex < 0 || caretIndex > formula.Length) throw new ArgumentOutOfRangeException(nameof(caretIndex));
        if (!Enum.IsDefined(locale)) throw new ArgumentOutOfRangeException(nameof(locale));
        bool german = locale == WorksheetFormulaLocale.DeDe;
        if (caretIndex < 3 || formula[0] != '=' || formula.Length > WorkbookNames.MaximumFormulaLength ||
            !formula.AsSpan(0, caretIndex).Contains('.') ||
            WorkbookReferences.ActiveCall(formula[..caretIndex], german) is not { } call) return null;
        var name = WorkbookFunctionCatalog.CanonicalName(call.Name).ToUpperInvariant();
        if (!Definitions.TryGetValue(name, out var function) || workbook is not null &&
            (workbook.DefinedNames.Any(item => (item.WorksheetId is null || item.WorksheetId == worksheetId) &&
                item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ||
             workbook.Sheets.Any(sheet => sheet.Tables.Any(table => table.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))))
            return null;
        string parameters = string.Join(german ? "; " : ", ", function.Parameters.Select(type => type.ToString().ToLowerInvariant()));
        bool extra = call.Argument >= function.Parameters.Length && (!function.Parameters.IsEmpty || call.HasInput);
        return new(name, $"{name}({parameters})", call.Argument,
            call.Argument < function.Parameters.Length ? function.Parameters[call.Argument] : null, extra, Allowed.Contains(name), function.Description);
    }

    private static bool IsValidName(string name) =>
        name is { Length: > 0 and <= 128 } && name.Split('.') is { Length: >= 2 } parts &&
        parts.All(part => part.Length != 0 && char.IsAsciiLetter(part[0]) &&
            part.All(character => char.IsAsciiLetterOrDigit(character) || character == '_')) &&
        !name.Contains("_xlfn.", StringComparison.OrdinalIgnoreCase) &&
        !name.Contains("_xlws.", StringComparison.OrdinalIgnoreCase) &&
        WorkbookFunctionCatalog.Find(name) is null && WorkbookCalculation.MayCallDefinedName(name);
}

public static partial class ExcelSdk
{
    /// <summary>Explicitly run trusted functions on the current snapshot. No document edit or persistent cache is created.</summary>
    public static Task<ExcelFunctionReport> RecalculateFunctionsAsync(WorksSession session, ExcelFunctionSet functions,
        CancellationToken cancellationToken = default, IProgress<WorkbookRecalculationProgress>? progress = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(functions);
        return session.RunFunctionsAsync<ExcelFunctionReport>((snapshot, generation, token) =>
            ExcelFunctionEvaluation.CalculateAsync(snapshot, generation, functions, progress, timeProvider ?? TimeProvider.System, token),
            cancellationToken);
    }

    /// <summary>Cancel the current generation and stop displaying previously evaluated host values.</summary>
    public static void ClearFunctionResults(WorksSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        session.ClearFunctionResults();
    }
}
