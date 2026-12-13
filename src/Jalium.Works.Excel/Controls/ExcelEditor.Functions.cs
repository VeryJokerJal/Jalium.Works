using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private ExcelFunctionSet? _customFunctions;
    private WorksSession? _functionSession;
    private bool _ownsFunctionSession;
    private WorkbookCalculation? _displayedFunctions;

    /// <summary>Attach trusted functions to the current editor binding. A new document must be granted separately.</summary>
    public void SetCustomFunctions(ExcelFunctionSet? functions)
    {
        if (!Dispatcher.CheckAccess()) throw new InvalidOperationException("请在编辑器所在的 UI 线程上设置自定义函数。");
        if (Session is null) throw new InvalidOperationException("请先绑定工作簿。");
        if (ReferenceEquals(functions, _customFunctions)) return;
        if (_customFunctions is not null)
        {
            _tools.Calculation.Close();
            _functionSession?.ClearFunctionResults();
        }
        _customFunctions = functions;
        _tools.Calculation.Refresh();
        UpdateFormulaHint();
        BindGrid(resetView: false);
    }

    bool ICellGridEditHost.IsPendingFunction(WorkbookCalculation calculation, Worksheet sheet, CellAddress address) =>
        _customFunctions is { } functions && calculation.IsPendingCustomFunction(sheet, address, functions.Allowed);

    private string SelectedFunctionStatus(WorkbookFunctionUsage usage, FormulaInspection? reading)
    {
        if (_customFunctions?.Definitions.ContainsKey(usage.Name) != true) return FunctionStatus(usage);
        if (!_customFunctions.Allowed.Contains(usage.Name)) return "自定义函数未获授权";
        if (_displayedFunctions is null) return "在「公式」的计算面板中选择「运行函数」";
        return reading?.Value.Kind == FormulaValueKind.Error ? "自定义公式计算异常" : "自定义函数 · 仅本次会话";
    }

    private void ObserveFunctionSession(WorksSession? session, bool owned = false)
    {
        if (_functionSession is not null)
        {
            _functionSession.FunctionResultsChanged -= OnFunctionValues;
            if (_ownsFunctionSession) _ = _functionSession.DisposeAsync();
        }
        _functionSession = session;
        _ownsFunctionSession = owned;
        _displayedFunctions = null;
        if (session is not null) session.FunctionResultsChanged += OnFunctionValues;
    }

    private WorksSession EnsureFunctionSession(DocumentSession engine)
    {
        if (_functionSession is null) ObserveFunctionSession(new WorksSession(engine, ownsSession: false), owned: true);
        return _functionSession!;
    }

    private void OnFunctionValues()
    {
        if (Dispatcher.HasShutdownStarted) return;
        try { _ = Dispatcher.InvokeAsync(ShowFunctionResults); }
        catch (InvalidOperationException) when (Dispatcher.HasShutdownStarted) { }
    }

    private void ShowFunctionResults()
    {
        if (_functionSession is not { } session || Session?.Snapshot is not { Document: WorkbookDocument book } snapshot ||
            !ReferenceEquals(book, _workbook)) return;
        var results = session.FunctionResults(snapshot);
        if (!ReferenceEquals(_displayedFunctions, results))
        {
            _displayedFunctions = results;
            _calculation = results ?? new WorkbookCalculation(book);
            BindGrid(resetView: false);
            _tools.Charts.Refresh();
            _tools.Audit.RefreshSelection();
        }
        _tools.Calculation.Refresh();
    }
}
