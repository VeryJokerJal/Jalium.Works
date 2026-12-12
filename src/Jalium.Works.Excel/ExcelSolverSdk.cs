using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

/// <summary>Single-use Solver preview tied to a particular session and snapshot.</summary>
public sealed class ExcelSolverPreview
{
    private readonly WorksSession _session;
    private int _closed;

    internal ExcelSolverPreview(WorksSession session, long revision, WorkbookSolverRequest request, WorkbookSolverResult result)
    {
        _session = session;
        Revision = revision;
        Request = request;
        Result = result;
    }

    public Guid DocumentId => _session.DocumentId;
    public long Revision { get; }
    public WorkbookSolverRequest Request { get; }
    public WorkbookSolverResult Result { get; }
    public bool CanApply => Volatile.Read(ref _closed) == 0 && Result.CanApply && _session.State == WorksSessionState.Ready &&
        _session.GetSnapshot().Revision == Revision;

    public bool Cancel() => Interlocked.CompareExchange(ref _closed, 1, 0) == 0;

    internal EditResult Apply(WorksSession session)
    {
        if (!ReferenceEquals(session, _session))
            throw new ArgumentException("规划求解预览只能用于原工作簿会话。", nameof(session));
        if (Result.Change is not { } edit || !Cancel())
            throw new InvalidOperationException("未找到可写入的方案，或预览已经关闭。");
        return session.ApplyCommands(new(DocumentId, Revision, Guid.NewGuid(), "excel.solver", [edit]));
    }
}

public static partial class ExcelSdk
{
    /// <summary>Evaluate the objective and constraints off the UI thread without writing to the workbook.</summary>
    public static Task<ExcelSolverPreview> PreviewSolverAsync(WorksSession session, WorkbookSolverRequest request,
        long? revision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = session.GetSnapshot(revision);
        if (snapshot.Document is not WorkbookDocument workbook)
            throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        return Task.Run(() => new ExcelSolverPreview(session, snapshot.Revision, request,
            WorkbookSolver.Solve(workbook, request, cancellationToken)), cancellationToken);
    }

    /// <summary>Commit all verified assignments as one undoable workbook edit at the preview revision.</summary>
    public static EditResult ApplySolver(WorksSession session, ExcelSolverPreview preview)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preview);
        return preview.Apply(session);
    }
}
