using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

internal static class ExcelCustomFunctionExample
{
    internal static async Task<int> VerifyAsync(CancellationToken token)
    {
        await using var session = ExcelSdk.Create();
        var sheet = ExcelSdk.GetDocument(session).Sheets[0];
        CellAddress input = new(0, 0), formula = new(0, 1), downstream = new(0, 2);
        Write(ImmutableDictionary<CellAddress, Cell?>.Empty.Add(input, new("15"))
            .Add(formula, new("=DEMO.CONVERT(A1)")).Add(downstream, new("=B1+DEMO.CONVERT(A1)")));
        int calls = 0;
        var convert = new ExcelCustomFunction("DEMO.CONVERT", [ExcelFunctionParameter.Number], async (args, cancellation) =>
        {
            await Task.Yield();
            cancellation.ThrowIfCancellationRequested();
            Interlocked.Increment(ref calls);
            return FormulaValue.Numeric(args[0].Values[0].Number * 2);
        }, IsPure: true);
        var denied = await ExcelSdk.RecalculateFunctionsAsync(session, new([convert]), token);
        if (denied.Calls != 0 || calls != 0 || await Read() != FormulaValue.Error("#BLOCKED!"))
            throw new InvalidOperationException("Registration alone executed a function.");

        var grants = new ExcelFunctionSet([convert], [convert.Name]);
        var result = await ExcelSdk.RecalculateFunctionsAsync(session, grants, token);
        if (calls != 1 || result.Failures != 0 || result.Reused != 1 || await Read() != FormulaValue.Numeric(60))
            throw new InvalidOperationException("The dependent formula did not use the shared result.");
        Console.WriteLine("WORKS_EXCEL_CUSTOM_FUNCTIONS_OK");

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stale = convert with
        {
            Evaluate = async (_, _) =>
            {
                started.SetResult();
                await release.Task;
                return FormulaValue.Numeric(999);
            }
        };
        var slow = ExcelSdk.RecalculateFunctionsAsync(session, new([stale], [stale.Name]), token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        try
        {
            Write(ImmutableDictionary<CellAddress, Cell?>.Empty.Add(formula, new("=A1+1")));
            await slow.WaitAsync(TimeSpan.FromSeconds(2), token);
            throw new InvalidOperationException("A superseded generation published results.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        finally { release.TrySetResult(); }
        var current = await ExcelSdk.RecalculateFunctionsAsync(session, grants, token);
        if (current.Generation <= result.Generation || await Read() != FormulaValue.Numeric(46))
            throw new InvalidOperationException("Late completion changed the current result.");
        ExcelSdk.ClearFunctionResults(session);
        if (await Read() != FormulaValue.Error("#NAME?")) throw new InvalidOperationException("Function state leaked.");
        Console.WriteLine("WORKS_EXCEL_CUSTOM_GENERATION_OK");
        return 0;

        async Task<FormulaValue> Read() => (await session.CalculateAsync(sheet.Id, new(downstream, downstream),
            cancellationToken: token)).Cells.Single().Value;
        void Write(ImmutableDictionary<CellAddress, Cell?> cells) =>
            session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "host", [new SetCells(sheet.Id, cells)]));
    }
}
