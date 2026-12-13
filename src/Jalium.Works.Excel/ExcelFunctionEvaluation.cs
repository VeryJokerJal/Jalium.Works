using System.Collections.Immutable;
using Jalium.Works.Engine;
using Arguments = System.Collections.Immutable.ImmutableArray<Jalium.Works.Engine.WorkbookArrayResult>;

namespace Jalium.Works.Excel;

// Resolve a call by suspending its expression, awaiting the host outside the evaluator,
// then replaying the expression against the same clock, snapshot and call results.
internal sealed class ExcelFunctionEvaluation : IWorkbookFunctionSource
{
    private readonly Dictionary<string, Signature> _signatures;
    private readonly Dictionary<Call, FormulaValue> _results = [];
    private readonly Dictionary<Call, FormulaValue> _pure = [];
    private readonly HashSet<WorkbookFunctionSite> _limited = [];
    private readonly HashSet<(Guid, CellAddress)> _invalidArguments = [];
    private readonly HashSet<ExcelFunctionIssue> _issues = [];
    private readonly ExcelFunctionLimits _limits;
    private int _calls, _reused, _values, _characters, _failures;
    private bool _sealed, _replayLimit;

    private ExcelFunctionEvaluation(ExcelFunctionSet functions)
    {
        _limits = functions.Limits;
        _signatures = functions.Definitions.ToDictionary(entry => entry.Key,
            entry => new Signature(entry.Value.Parameters, functions.Allowed.Contains(entry.Key), entry.Value.IsPure),
            StringComparer.OrdinalIgnoreCase);
    }

    internal static async Task<(WorkbookCalculation Values, ExcelFunctionReport Report)> CalculateAsync(
        DocumentSnapshot snapshot, long generation, ExcelFunctionSet functions, IProgress<WorkbookRecalculationProgress>? progress,
        TimeProvider clock, CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(functions.Limits.TotalTimeout);
        try
        {
            var workbook = (WorkbookDocument)snapshot.Document;
            var source = new ExcelFunctionEvaluation(functions);
            var calculation = new WorkbookCalculation(workbook, source, clock, budget.Token);
            int total = 0, completed = 0;
            foreach (var sheet in workbook.Sheets)
                foreach (var cell in sheet.Cells.Values)
                {
                    budget.Token.ThrowIfCancellationRequested();
                    if (cell.IsFormula) total++;
                }
            progress?.Report(new(0, total));
            foreach (var sheet in workbook.Sheets)
            {
                foreach (var (address, _) in sheet.Cells.Where(item => item.Value.IsFormula).OrderBy(item => item.Key))
                {
                    source._replayLimit = false;
                    for (int retries = 0; ; retries++)
                    {
                        budget.Token.ThrowIfCancellationRequested();
                        try
                        {
                            _ = calculation.Value(sheet.Id, address);
                            break;
                        }
                        catch (Pending pending)
                        {
                            // Bound repeated replay of a single deeply nested expression or spill plan.
                            await source.CompleteAsync(pending.Request, functions, budget.Token).ConfigureAwait(false);
                            if (retries >= 255) source._replayLimit = true;
                        }
                    }
                    completed++;
                    if (completed == total || completed % 64 == 0) progress?.Report(new(completed, total));
                }
            }

            // The published evaluator retains neither registrations nor delegates. Repainting,
            // scrolling or querying a different cell can only read completed calls.
            source._sealed = true;
            source._pure.Clear();
            var report = new ExcelFunctionReport(generation, snapshot.Revision, completed, source._calls, source._reused,
                source._failures, [.. source._issues]);
            budget.CancelAfter(Timeout.InfiniteTimeSpan);
            budget.Token.ThrowIfCancellationRequested();
            return (calculation, report);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new TimeoutException("自定义函数计算超出总时限，未发布任何结果。");
        }
    }

    public bool HasInvalidArguments(Guid worksheet, CellAddress address) => _invalidArguments.Contains((worksheet, address));

    public bool TryBind(WorkbookFunctionSite site, int arity, out FormulaValue error)
    {
        error = default;
        if (!_signatures.TryGetValue(site.Name, out var signature)) return false;
        if (!signature.Allowed) error = Fail(site, ExcelFunctionFailure.PermissionDenied);
        else if (arity != signature.Parameters.Length) error = Fail(site, ExcelFunctionFailure.InvalidArguments);
        return true;
    }

    public FormulaValue Resolve(WorkbookFunctionSite site, Arguments arguments)
    {
        var signature = _signatures[site.Name];
        var call = new Call(site, arguments);
        if (_results.TryGetValue(call, out var result)) return result;
        // The engine deliberately rechecks #LIMIT! formulas. Retain a site marker,
        // never the rejected (possibly very large) argument arrays.
        if (_limited.Contains(site)) return FormulaValue.Error("#LIMIT!");
        int values = 0;
        long characters = 0;
        for (int i = 0; i < arguments.Length; i++)
        {
            var input = arguments[i].Values;
            bool valid = signature.Parameters[i] switch
            {
                ExcelFunctionParameter.Range => true,
                ExcelFunctionParameter.Number => input.Length == 1 && input[0].Kind == FormulaValueKind.Number,
                ExcelFunctionParameter.Boolean => input.Length == 1 && input[0].Kind == FormulaValueKind.Boolean,
                ExcelFunctionParameter.Text => input.Length == 1 && input[0].Kind == FormulaValueKind.Text,
                _ => input.Length == 1
            };
            if (!valid) return Fail(site, ExcelFunctionFailure.InvalidArguments);
            values += input.Length;
            foreach (var value in input) characters += value.Text?.Length ?? 0;
        }
        if (_sealed) return FormulaValue.Error("#BLOCKED!");
        if (_replayLimit || values > _limits.MaximumArgumentValues - _values || characters > _limits.MaximumTextCharacters - _characters ||
            _results.Count >= 10_000) return Fail(site, ExcelFunctionFailure.BudgetExceeded);
        if (signature.Pure && _pure.TryGetValue(call.WithoutLocation(), out var shared))
        {
            _reused++;
            _values += values;
            _characters += (int)characters;
            return _results[call] = shared;
        }
        if (_calls >= _limits.MaximumCalls) return Fail(site, ExcelFunctionFailure.BudgetExceeded);
        _values += values;
        _characters += (int)characters;
        throw new Pending(call);
    }

    private async Task CompleteAsync(Call call, ExcelFunctionSet functions, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var site = call.Site;
        if (!functions.Slots.Wait(0))
        {
            _results[call] = Fail(site, ExcelFunctionFailure.BudgetExceeded);
            return;
        }
        _calls++;
        var cancellation = new CancellationTokenSource();
        var handler = functions.Definitions[site.Name].Evaluate;
        var invocation = InvokeAsync(handler, call.Arguments, functions.Slots, cancellation.Token);
        try
        {
            var value = await invocation.WaitAsync(_limits.Timeout, token).ConfigureAwait(false);
            if (!IsValidResult(value))
                _results[call] = Fail(site, ExcelFunctionFailure.InvalidResult);
            else if ((value.Text?.Length ?? 0) > _limits.MaximumTextCharacters - _characters)
                _results[call] = Fail(site, ExcelFunctionFailure.BudgetExceeded);
            else
            {
                _characters += value.Text?.Length ?? 0;
                _results[call] = value;
                if (_signatures[site.Name].Pure) _pure[call.WithoutLocation()] = value;
            }
        }
        catch (TimeoutException)
        {
            _results[call] = Fail(site, ExcelFunctionFailure.TimedOut);
        }
        catch (Exception error) when (error is not OutOfMemoryException && !token.IsCancellationRequested)
        {
            _results[call] = Fail(site, ExcelFunctionFailure.Failed);
        }
        finally
        {
            if (invocation.IsCompleted)
            {
                _ = invocation.Exception;
                cancellation.Dispose();
            }
            else _ = StopAsync(invocation, cancellation);
        }
    }

    private static Task<FormulaValue> InvokeAsync(ExcelFunctionHandler handler, Arguments arguments,
        SemaphoreSlim slots, CancellationToken token) => Task.Run(async () =>
    {
        try
        {
            token.ThrowIfCancellationRequested();
            return await handler(arguments, token).ConfigureAwait(false);
        }
        finally { slots.Release(); }
    });

    private static async Task StopAsync(Task invocation, CancellationTokenSource cancellation)
    {
        try { await Task.WhenAll(cancellation.CancelAsync(), invocation).ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException) { /* Discard late host failures. */ }
        finally { cancellation.Dispose(); }
    }

    private static bool IsValidResult(FormulaValue value) => WorkbookFormulaResult.ValidValue(value) && value.Kind switch
    {
        FormulaValueKind.Blank => value == FormulaValue.Blank,
        FormulaValueKind.Number => value.Text is null,
        FormulaValueKind.Text => value.Number == 0 && value.Text is not null,
        FormulaValueKind.Boolean => value.Number is 0 or 1 && value.Text is null,
        _ => false
    };

    private FormulaValue Fail(WorkbookFunctionSite site, ExcelFunctionFailure failure)
    {
        if (!_sealed && failure == ExcelFunctionFailure.BudgetExceeded) _limited.Add(site);
        if (!_sealed && failure == ExcelFunctionFailure.InvalidArguments) _invalidArguments.Add((site.Worksheet, site.Address));
        if (!_sealed && (_issues.Count >= 100 || _issues.Add(new(site.Name, site.Worksheet, site.Address, failure))))
            _failures++;
        return FormulaValue.Error(failure switch
        {
            ExcelFunctionFailure.PermissionDenied => "#BLOCKED!",
            ExcelFunctionFailure.InvalidArguments => "#VALUE!",
            ExcelFunctionFailure.TimedOut => "#BUSY!",
            ExcelFunctionFailure.BudgetExceeded => "#LIMIT!",
            _ => "#CONNECT!"
        });
    }

    private sealed record Signature(ImmutableArray<ExcelFunctionParameter> Parameters, bool Allowed, bool Pure);
    private sealed class Pending(Call request) : Exception
    {
        internal Call Request { get; } = request;
    }

    private sealed class Call(WorkbookFunctionSite site, Arguments arguments) : IEquatable<Call>
    {
        internal WorkbookFunctionSite Site => site;
        internal Arguments Arguments => arguments;
        internal Call WithoutLocation() => new(new(site.Name, default, default, 0), arguments);

        public bool Equals(Call? other)
        {
            if (other is null || other.Site != site || arguments.Length != other.Arguments.Length) return false;
            for (int i = 0; i < arguments.Length; i++)
            {
                var left = arguments[i];
                var right = other.Arguments[i];
                if (left.Rows != right.Rows || left.Columns != right.Columns ||
                    !left.Values.AsSpan().SequenceEqual(right.Values.AsSpan())) return false;
            }
            return true;
        }

        public override bool Equals(object? obj) => obj is Call other && Equals(other);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(site);
            foreach (var item in arguments)
            {
                hash.Add(item.Rows);
                hash.Add(item.Columns);
                foreach (var value in item.Values) hash.Add(value);
            }
            return hash.ToHashCode();
        }
    }
}
