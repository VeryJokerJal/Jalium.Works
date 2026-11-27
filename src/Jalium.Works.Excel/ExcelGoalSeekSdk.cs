using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

/// <summary>A one-use Goal Seek preview bound to the originating session and workbook revision.</summary>
public sealed class ExcelGoalSeekPreview
{
    private readonly WorksSession _session;
    private readonly CellStyle? _style;
    private int _closed;

    internal ExcelGoalSeekPreview(WorksSession session, long revision, WorkbookGoalSeekRequest request,
        WorkbookGoalSeekResult result, CellStyle? style)
    {
        _session = session;
        Revision = revision;
        Request = request;
        Result = result;
        _style = style;
    }

    public Guid DocumentId => _session.DocumentId;
    public long Revision { get; }
    public WorkbookGoalSeekRequest Request { get; }
    public WorkbookGoalSeekResult Result { get; }
    public bool CanApply => Result.CanApply && _session.State == WorksSessionState.Ready && Volatile.Read(ref _closed) == 0;

    /// <summary>Closes the preview without writing any values or creating history.</summary>
    public bool Cancel() => Interlocked.CompareExchange(ref _closed, 1, 0) == 0;

    internal EditResult Apply(WorksSession session)
    {
        if (!ReferenceEquals(session, _session))
            throw new ArgumentException("单变量求解预览必须在原会话中应用。", nameof(session));
        if (!CanApply || Result.BestPoint is not { } found || Interlocked.CompareExchange(ref _closed, 1, 0) != 0)
            throw new InvalidOperationException("单变量求解尚未成功、已关闭或不能写入。");
        var input = Request.Input;
        var values = ImmutableDictionary<CellAddress, Cell?>.Empty.Add(input.Address, WorkbookGoalSeek.CreateInput(found.Input, _style));
        return session.ApplyCommands(new(session.DocumentId, Revision, Guid.NewGuid(), "excel.goal-seek", [new SetCells(input.SheetId, values)]));
    }
}

public static partial class ExcelSdk
{
    /// <summary>Solves on a workbook snapshot, without changing its original input, calculation view, or undo history.</summary>
    public static Task<ExcelGoalSeekPreview> PreviewGoalSeekAsync(WorksSession session, WorkbookGoalSeekRequest request,
        long? revision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = session.GetSnapshot(revision);
        if (snapshot.Document is not WorkbookDocument workbook)
            throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        var input = workbook.Sheets.FirstOrDefault(sheet => sheet.Id == request.Input.SheetId);
        var style = input?.Cells.GetValueOrDefault(request.Input.Address)?.Style;
        return Task.Run(() => new ExcelGoalSeekPreview(session, snapshot.Revision, request,
            WorkbookGoalSeek.Solve(workbook, request, cancellationToken), style), cancellationToken);
    }

    /// <summary>Commits the verified input using the preview revision, as one undoable edit.</summary>
    public static EditResult ApplyGoalSeek(WorksSession session, ExcelGoalSeekPreview preview)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preview);
        return preview.Apply(session);
    }
}
