using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

public sealed partial class WorksSession
{
    private long _functionGeneration;
    private DocumentSnapshot? _functionSnapshot;
    private CancellationTokenSource? _functionRun;
    private WorkbookCalculation? _functionValues;

    internal event Action? FunctionResultsChanged;

    internal WorkbookCalculation? FunctionResults(DocumentSnapshot snapshot, long? generation = null)
    {
        lock (_gate) return !_closing && ReferenceEquals(snapshot, _functionSnapshot) &&
            (generation is null || generation == _functionGeneration) ? _functionValues : null;
    }

    internal void ClearFunctionResults()
    {
        lock (_gate)
        {
            EnsureOpen();
            if (_functionSnapshot is null) return;
            ResetFunctions();
        }
        FunctionResultsChanged?.Invoke();
    }

    // Called with _gate held. The operation owns disposal. Never run a cancellation
    // callback supplied by a host while holding the session lock.
    private void ResetFunctions()
    {
        if (_functionRun is { } running) _ = running.CancelAsync();
        _functionRun = null;
        _functionValues = null;
        _functionSnapshot = null;
    }

    internal Task<T> RunFunctionsAsync<T>(
        Func<DocumentSnapshot, long, CancellationToken, Task<(WorkbookCalculation Values, T Report)>> evaluate,
        CancellationToken cancellationToken) =>
        RunEditorOperationAsync(async (engine, lifetime) =>
        {
            using var run = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            DocumentSnapshot snapshot;
            long generation;
            bool clear;
            lock (_gate)
            {
                lifetime.ThrowIfCancellationRequested();
                EnsureOpen();
                snapshot = engine.Snapshot;
                if (snapshot.Document is not WorkbookDocument)
                    throw new InvalidOperationException("自定义函数需要工作簿。");
                clear = _functionValues is not null;
                ResetFunctions();
                generation = ++_functionGeneration;
                _functionSnapshot = snapshot;
                _functionRun = run;
            }
            try
            {
                if (clear) FunctionResultsChanged?.Invoke();
                var (values, report) = await Task.Run(() => evaluate(snapshot, generation, run.Token), run.Token)
                    .ConfigureAwait(false);
                lock (_gate)
                {
                    run.Token.ThrowIfCancellationRequested();
                    if (_closing || !ReferenceEquals(_functionRun, run) || !ReferenceEquals(engine.Snapshot, snapshot))
                        throw new OperationCanceledException("工作簿或计算任务已更改。", run.Token);
                    _functionRun = null;
                    _functionValues = values;
                }
                FunctionResultsChanged?.Invoke();
                return report;
            }
            finally
            {
                lock (_gate)
                    if (ReferenceEquals(_functionRun, run))
                    {
                        _functionRun = null;
                        _functionSnapshot = null;
                    }
            }
        }, cancellationToken);
}
