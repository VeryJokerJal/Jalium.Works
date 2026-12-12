using System.Collections.Immutable;
using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private static string FunctionStatus(WorkbookFunctionUsage item) => item.Support switch
    {
        WorkbookFunctionSupport.Local => "可在本机计算",
        WorkbookFunctionSupport.Subset when item.Name.StartsWith("REGEX", StringComparison.Ordinal) => "本机支持部分正则语法",
        WorkbookFunctionSupport.Subset => "本机支持部分用法",
        WorkbookFunctionSupport.PreserveOnly => "保留原式，暂不计算",
        WorkbookFunctionSupport.ServiceUnavailable => item.Definition?.Service switch
        {
            WorkbookFunctionService.Translation => "翻译服务未连接",
            WorkbookFunctionService.RemoteImage => "远程图片加载未启用",
            WorkbookFunctionService.Cube => "多维数据源未连接",
            WorkbookFunctionService.MarketData => "行情服务未连接",
            WorkbookFunctionService.RealTimeData => "实时数据源未连接",
            _ => "网络服务未启用"
        },
        _ => "未登记，请检查函数名"
    };

    private sealed record FunctionCompatibilityRow(WorkbookFunctionUsage Item, WorksCommand Navigate)
    {
        public string Name => Item.Name;
        public string Signature => Item.Definition?.Signature ?? "没有可用的参数签名";
        public string Count => $"{Item.Calls:N0} 次";
        public string Version => Item.Definition is { } definition
            ? (Item.RequiresNewerVersion ? "需 " : "") + WorkbookFunctionCatalog.VersionLabel(definition.MinimumVersion)
            : "版本未知";
        public string Status => FunctionStatus(Item);
        public string Location => Item.Location;
        public string AutomationLabel => $"{Name} · {Status} · {Version} · 定位到 {Location}";
        public Visibility Warning => UiState.Visible(Item.RequiresNewerVersion);
        public Visibility Supported => UiState.Visible(!Item.RequiresNewerVersion);
        public Visibility Jump => UiState.Visible(Item.FirstCell.HasValue);
        public Visibility Source => UiState.Visible(!Item.FirstCell.HasValue);
    }

    private sealed class FunctionCompatibilityTools : Bindable, IDisposable
    {
        private const int PageSize = 10;
        private static readonly ExcelFunctionVersion[] Versions = Enum.GetValues<ExcelFunctionVersion>().Reverse().ToArray();
        private readonly LatestUiRequest _requests = new();
        private readonly ExcelEditor _owner;
        private readonly Action _prepare;
        private WorkbookDocument? _snapshot;
        private WorkbookFunctionReport? _report;
        private bool _isOpen, _all;
        private int _target = Array.IndexOf(Versions, ExcelFunctionVersion.Excel2021);
        private int _page, _pages;
        private string _summary = "", _detail = "", _empty = "";
        private ImmutableArray<FunctionCompatibilityRow> _rows = [];

        internal FunctionCompatibilityTools(ExcelEditor owner, Action prepare)
        {
            _owner = owner;
            _prepare = prepare;
            Toggle = new(TogglePanel, () => _owner._workbook is not null && _owner.ActiveSheet is { IsChartSheet: false });
            ShowAttention = new(() => ChangeFilter(false));
            ShowAll = new(() => ChangeFilter(true));
            Previous = new(() => ShowPage(_page - 1), () => _page > 0);
            Next = new(() => ShowPage(_page + 1), () => _page + 1 < _pages);
            Navigate = new(row =>
            {
                if (row is not FunctionCompatibilityRow { Item.FirstCell: { } cell } current || !_rows.Contains(current)) return;
                _owner.CommitPendingInput();
                if (!ReferenceEquals(_owner._workbook, _snapshot)) return;
                _owner.SelectSheet(cell.SheetId);
                if (_owner.ActiveSheet?.Id != cell.SheetId || _owner._grid is not { } grid) return;
                grid.Select(cell.Address, cell.Address, scroll: true);
                _owner.Activate();
            });
        }

        public WorksCommand Toggle { get; }
        public WorksCommand ShowAttention { get; }
        public WorksCommand ShowAll { get; }
        public WorksCommand Navigate { get; }
        public WorksCommand Previous { get; }
        public WorksCommand Next { get; }
        public IReadOnlyList<string> Targets { get; } = Versions.Select(WorkbookFunctionCatalog.VersionLabel).ToArray();
        public int TargetIndex
        {
            get => _target;
            set
            {
                if (value < 0 || value >= Versions.Length || !Set(ref _target, value) || !IsOpen) return;
                if (_report is not null) Display(_report);
            }
        }
        public bool IsOpen
        {
            get => _isOpen;
            private set { if (Set(ref _isOpen, value)) Notify(nameof(Visibility)); }
        }
        public Visibility Visibility => UiState.Visible(IsOpen);
        public bool AllSelected => _all;
        public bool AttentionSelected => !_all;
        public string Summary { get => _summary; private set => Set(ref _summary, value); }
        public string Detail { get => _detail; private set => Set(ref _detail, value); }
        public string Empty { get => _empty; private set => Set(ref _empty, value); }
        public string Page => $"{_page + 1} / {_pages}";
        public Visibility Paging => UiState.Visible(_pages > 1);
        public ImmutableArray<FunctionCompatibilityRow> Rows { get => _rows; private set => Set(ref _rows, value); }

        private void TogglePanel()
        {
            if (IsOpen) { Close(); _owner.Activate(); return; }
            _prepare();
            IsOpen = true;
            Refresh();
        }

        internal void Refresh()
        {
            Toggle.Requery();
            if (!IsOpen || _owner._workbook is not { } book || ReferenceEquals(book, _snapshot)) return;
            _snapshot = book;
            _report = null;
            Summary = "正在检查工作簿…";
            Detail = "仅分析公式，不连接外部服务。";
            ShowPage(0);
            _ = InspectAsync(book, Versions[TargetIndex]);
        }

        private async Task InspectAsync(WorkbookDocument book, ExcelFunctionVersion target)
        {
            using var request = _requests.Begin();
            if (request is null) return;
            var token = request.Token;
            try
            {
                await Task.Delay(65, token).ConfigureAwait(false);
                var report = await Task.Run(() => WorkbookFunctionCompatibility.Inspect(book, target, token), token).ConfigureAwait(false);
                await UiState.PublishAsync(_owner.Dispatcher, request, () => Display(report)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    Summary = "未能完成检查";
                    Detail = "请重新打开检查面板。";
                    _owner.Report?.Invoke(error.Message);
                }).ConfigureAwait(false);
            }
        }

        private void Display(WorkbookFunctionReport report)
        {
            _report = report.ForTarget(Versions[TargetIndex]);
            int newer = _report.Functions.Count(item => item.RequiresNewerVersion);
            Summary = newer > 0 ? $"{newer:N0} 种函数需要更高版本" : "未发现已知的版本冲突";
            Detail = $"已检查 {report.FormulasChecked:N0} 处公式 · {report.Functions.Length:N0} 种函数" +
                (report.FormulasSkipped > 0 ? $" · 跳过 {report.FormulasSkipped:N0} 处隐藏或受保护的公式" : "");
            ShowPage(0);
        }

        private void ChangeFilter(bool all)
        {
            _all = all;
            Notify(nameof(AllSelected));
            Notify(nameof(AttentionSelected));
            ShowPage(0);
        }

        private void ShowPage(int page)
        {
            var functions = _report?.Functions ?? [];
            var items = _all ? functions : functions.Where(item => item.NeedsAttention).ToImmutableArray();
            _pages = (items.Length + PageSize - 1) / PageSize;
            _page = Math.Clamp(page, 0, Math.Max(0, _pages - 1));
            Rows = [.. items.Skip(_page * PageSize).Take(PageSize).Select(item => new FunctionCompatibilityRow(item, Navigate))];
            Empty = _report is null || !Rows.IsEmpty ? "" : functions.IsEmpty
                ? "当前可检查的公式中没有函数调用。" : "没有需要关注的函数。";
            Notify(nameof(Paging));
            Notify(nameof(Page));
            Previous.Requery();
            Next.Requery();
        }

        internal void Close()
        {
            if (!IsOpen) return;
            IsOpen = false;
            _requests.Cancel();
            _snapshot = null;
            _report = null;
            ShowPage(0);
        }

        public void Dispose()
        {
            Close();
            _requests.Dispose();
        }
    }
}
