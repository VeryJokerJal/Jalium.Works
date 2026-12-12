using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

[Flags]
public enum ExcelAnalysisParameters
{
    None = 0, Alpha = 1, Difference = 2, Interval = 4, Smoothing = 8, RowsPerSample = 16, Residuals = 32, Bins = 64
}

public sealed record ExcelAnalysisOptions(bool Labels = false, bool GroupByRows = false, bool VisibleOnly = false,
    double Alpha = .05, double Difference = 0, int Interval = 3, double SmoothingFactor = .2,
    int RowsPerSample = 1, bool IncludeResiduals = true, int Bins = 10);

public sealed record ExcelAnalysisRequest(Guid SheetId, CellRange Range, ExcelAnalysisTool Tool, ExcelAnalysisOptions? Options = null);
public sealed record ExcelAnalysisSeries(string Label, ImmutableArray<double?> Values);

/// <summary>Observations are original zero-based worksheet row indices (column indices when grouped by rows).</summary>
public sealed record ExcelAnalysisData(ImmutableArray<ExcelAnalysisSeries> Series, ImmutableArray<int> Observations,
    ExcelAnalysisOptions Options)
{
    public string ObservationLabel(int index) => Options.GroupByRows
        ? $"列 {CellAddress.ColumnLabel(Observations[index])}" : $"行 {Observations[index] + 1}";
}

/// <summary>Each row has a text label and exactly one nullable number per section column.</summary>
public sealed record ExcelAnalysisRow(string Label, ImmutableArray<double?> Values);
public sealed record ExcelAnalysisSection(string Key, string Title, ImmutableArray<string> Columns, ImmutableArray<ExcelAnalysisRow> Rows);
public sealed record ExcelAnalysisOutput(string Summary, string Parameters, ImmutableArray<ExcelAnalysisSection> Sections);

/// <summary>A statically registered, trusted analysis delegate. No assembly discovery or dynamic code is required.</summary>
public sealed class ExcelAnalysisTool
{
    internal readonly Func<ExcelAnalysisData, CancellationToken, ExcelAnalysisOutput> Evaluate;

    public ExcelAnalysisTool(string id, string title, string hint,
        Func<ExcelAnalysisData, CancellationToken, ExcelAnalysisOutput> evaluate,
        ExcelAnalysisParameters parameters = ExcelAnalysisParameters.None)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(hint);
        ArgumentNullException.ThrowIfNull(evaluate);
        if (id.Length > 96 || title.Length > 80 || hint.Length > 240)
            throw new ArgumentException("分析工具名称或说明过长。");
        Id = id;
        Title = title;
        Hint = hint;
        Parameters = parameters;
        Evaluate = evaluate;
    }

    public string Id { get; }
    public string Title { get; }
    public string Hint { get; }
    public ExcelAnalysisParameters Parameters { get; }
}

public sealed record ExcelAnalysisReport(string Source, ExcelAnalysisOutput Output, Worksheet Worksheet);

/// <summary>A static report that can only be inserted once into the originating, unchanged workbook.</summary>
public sealed class ExcelAnalysisPreview
{
    private readonly WorksSession _session;
    private readonly bool _canAddSheet;
    private int _closed;

    internal ExcelAnalysisPreview(WorksSession session, DocumentSnapshot snapshot, ExcelAnalysisRequest request, ExcelAnalysisReport report)
    {
        _session = session;
        Revision = snapshot.Revision;
        _canAddSheet = CanAddSheet((WorkbookDocument)snapshot.Document);
        Request = request;
        Report = report;
    }

    public Guid DocumentId => _session.DocumentId;
    public long Revision { get; }
    public ExcelAnalysisRequest Request { get; }
    public ExcelAnalysisReport Report { get; }
    internal static bool CanAddSheet(WorkbookDocument book) =>
        book.Protection?.LockStructure != true && book.Sheets.Length < WorksheetManagement.MaximumSheets;

    public bool CanApply => Volatile.Read(ref _closed) == 0 && _canAddSheet &&
        _session.State == WorksSessionState.Ready && _session.GetSnapshot().Revision == Revision;
    public bool Cancel() => Interlocked.Exchange(ref _closed, 1) == 0;

    internal EditResult Apply(WorksSession session)
    {
        if (!ReferenceEquals(session, _session))
            throw new ArgumentException("分析报告只能插入原工作簿会话。", nameof(session));
        if (!_canAddSheet || !Cancel())
            throw new InvalidOperationException("工作簿结构受保护、工作表数量已达上限，或报告已关闭。");
        return session.ApplyCommands(new(DocumentId, Revision, Guid.NewGuid(), "excel.analysis", [new AddWorksheet(Report.Worksheet)]));
    }
}

public static partial class ExcelSdk
{
    public static Task<ExcelAnalysisPreview> PreviewAnalysisAsync(WorksSession session, ExcelAnalysisRequest request,
        long? revision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = session.GetSnapshot(revision);
        return Task.Run(() => new ExcelAnalysisPreview(session, snapshot, request,
            CreateAnalysisReport(snapshot, request, cancellationToken)), cancellationToken);
    }

    public static EditResult ApplyAnalysis(WorksSession session, ExcelAnalysisPreview preview)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preview);
        return preview.Apply(session);
    }

    internal static ExcelAnalysisReport CreateAnalysisReport(DocumentSnapshot snapshot, ExcelAnalysisRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request.Tool);
        if (snapshot.Document is not WorkbookDocument book ||
            book.Sheets.FirstOrDefault(s => s.Id == request.SheetId) is not { IsVisible: true, IsChartSheet: false } sheet)
            throw new ArgumentException("请选择可见工作表中的数据。");
        var range = request.Range;
        if (!range.Start.IsValid || !range.End.IsValid || range.Count > 100_000)
            throw new ArgumentException("请选择不超过 100,000 个单元格的连续区域。");

        var options = request.Options ?? new();
        var calculation = new WorkbookCalculation(book, TimeProvider.System, token, TimeProvider.System.GetLocalNow().DateTime);
        WorksheetVisibleSelection selection = options.VisibleOnly ? ProjectVisibleSelection(calculation, sheet.Id, range) :
            new([.. Enumerable.Range(range.Top, range.Bottom - range.Top + 1)],
                [.. Enumerable.Range(range.Left, range.Right - range.Left + 1)]);
        var groups = options.GroupByRows ? selection.Rows : selection.Columns;
        var observations = options.GroupByRows ? selection.Columns : selection.Rows;
        if (groups.Length is < 1 or > 32 || observations.Length <= (options.Labels ? 1 : 0))
            throw new ArgumentException("请选择 1 至 32 组数据，每组至少保留一条观测。");
        int first = observations[0];
        if (options.Labels) observations = observations.RemoveAt(0);
        var series = ImmutableArray.CreateBuilder<ExcelAnalysisSeries>(groups.Length);
        foreach (int group in groups)
        {
            string label = options.Labels ? Read(first).Display().Trim() : "";
            if (label.Length == 0) label = options.GroupByRows ? $"行 {group + 1}" : $"列 {CellAddress.ColumnLabel(group)}";
            if (label.Length > 128) throw new ArgumentException("每个系列的标签最多可包含 128 个字符。");
            var values = ImmutableArray.CreateBuilder<double?>(observations.Length);
            foreach (int index in observations)
            {
                var value = Read(index);
                values.Add(value.Kind switch
                {
                    FormulaValueKind.Number => value.Number,
                    FormulaValueKind.Blank or FormulaValueKind.Text when string.IsNullOrEmpty(value.Text) => null,
                    _ => throw new ArgumentException($"{Address(index)} 需要数值或空白。若首项是标题，请启用标签。")
                });
            }
            series.Add(new(label, values.MoveToImmutable()));

            CellAddress Address(int index) => options.GroupByRows ? new(group, index) : new(index, group);
            FormulaValue Read(int index)
            {
                token.ThrowIfCancellationRequested();
                var value = calculation.Value(sheet.Id, Address(index));
                if (value.Kind == FormulaValueKind.Error)
                    throw new ArgumentException($"{Address(index)} 含有错误 {value.Display()}，请修正后重试。");
                return value;
            }
        }
        var data = new ExcelAnalysisData(series.MoveToImmutable(), observations, options);
        var output = request.Tool.Evaluate(data, token);
        token.ThrowIfCancellationRequested();
        string source = $"'{sheet.Name.Replace("'", "''")}'!{range}";
        return new(source, output, ExcelAnalysisSheet.Create(book, snapshot.Revision, request.Tool, source, data, output, token));
    }
}
