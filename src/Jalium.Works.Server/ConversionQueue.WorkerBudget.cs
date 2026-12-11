using System.ComponentModel;
using System.Diagnostics;

namespace Jalium.Works.Server;

internal sealed partial class ConversionQueue
{
    private static readonly TimeSpan WorkerBudgetSampleInterval = TimeSpan.FromMilliseconds(100);
    private const string WorkerStopUnconfirmed = "WORKER_STOP_UNCONFIRMED";

    private async Task<string> WaitForWorkerAsync(Process process, int reportLimit, Guid id, CancellationToken token)
    {
        using var observation = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var output = process.StandardOutput;
        using var errorOutput = process.StandardError;
        var report = ReadReport(output, reportLimit, observation.Token);
        var errors = ReadReport(errorOutput, 0, observation.Token);
        var exit = process.WaitForExitAsync(observation.Token);
        var completion = Task.WhenAll(exit, report, errors);

        try
        {
            if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            {
                while (!exit.IsCompleted)
                {
                    token.ThrowIfCancellationRequested();
                    CheckWorkerBudget(process);
                    if (report.IsFaulted || report.IsCanceled) await report.ConfigureAwait(false);
                    if (errors.IsFaulted || errors.IsCanceled) await errors.ConfigureAwait(false);
                    await Task.WhenAny(exit, Task.Delay(WorkerBudgetSampleInterval, observation.Token)).ConfigureAwait(false);
                }

                await exit.ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                // A live Windows process handle can still report cumulative CPU after exit.
                if (OperatingSystem.IsWindows()) CheckWorkerCpuBudget(process, exited: true);
            }

            await completion.WaitAsync(token).ConfigureAwait(false);
            return await report.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            observation.Cancel();
            bool stopped = await StopWorker(process, id).ConfigureAwait(false);
            // A descendant holding an inherited pipe must not delay return of the failure.
            _ = completion.ContinueWith(static failed => { _ = failed.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            if (!stopped)
                throw Failure(503, WorkerStopUnconfirmed, "未能确认转换工作进程已退出。", "请管理员检查工作进程和暂存目录。");
            if (error is OperationCanceledException or IOException) token.ThrowIfCancellationRequested();
            throw;
        }
    }

    private void CheckWorkerBudget(Process process)
    {
        process.Refresh();
        if (process.HasExited) return;
        CheckWorkerCpuBudget(process, exited: false);
        try
        {
            if (Math.Max(process.WorkingSet64, process.PeakWorkingSet64) > _configuration.JobMemoryBytes)
                throw Failure(413, "WORKER_MEMORY_LIMIT", "工作进程超出驻留内存预算。", "拆分输入文档或降低转换复杂度。");
        }
        catch (Exception error) when (IsExitedCounterRace(process, error)) { }
    }

    private void CheckWorkerCpuBudget(Process process, bool exited)
    {
        try
        {
            if (process.TotalProcessorTime > _configuration.JobCpuBudget)
                throw Failure(413, "WORKER_CPU_LIMIT", "工作进程超出 CPU 时间预算。", "拆分输入文档或降低转换复杂度。");
        }
        catch (Exception error) when (IsExitedCounterRace(process, error, exited)) { }
    }

    private static bool IsExitedCounterRace(Process process, Exception error, bool exited = false) =>
        (error is InvalidOperationException or Win32Exception or IOException) && (exited || process.HasExited);
}
