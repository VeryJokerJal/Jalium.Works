using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Windows.Input;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk.UI;

/// <summary>A range chosen for a new workbook link. A null read parameter requests a refresh.</summary>
public sealed record ChartWorkbookRangeRequest(string Worksheet, CellRange Range);

/// <summary>Lookless source, cache and range controls for an Office chart.</summary>
public sealed class ChartWorkbookSourceCard : Control
{
    private readonly SourceState _state;
    private FrameworkElement? _surface;

    static ChartWorkbookSourceCard() => DefaultStyleKeyProperty.OverrideMetadata(typeof(ChartWorkbookSourceCard),
        new FrameworkPropertyMetadata(typeof(ChartWorkbookSourceCard)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SourceState))]
    public ChartWorkbookSourceCard() => _state = new(this);

    public static readonly DependencyProperty ChartProperty = Register(nameof(Chart), typeof(SlideChart), null);
    public static readonly DependencyProperty ChartIdProperty = Register(nameof(ChartId), typeof(Guid?), null);
    public static readonly DependencyProperty CanModifyProperty = Register(nameof(CanModify), typeof(bool), false);
    public static readonly DependencyProperty IsReadingProperty = Register(nameof(IsReading), typeof(bool), false);
    public static readonly DependencyProperty ReadCommandProperty = Register(nameof(ReadCommand), typeof(ICommand), null);
    public static readonly DependencyProperty EmbedCommandProperty = Register(nameof(EmbedCommand), typeof(ICommand), null);
    public static readonly DependencyProperty CancelCommandProperty = Register(nameof(CancelCommand), typeof(ICommand), null);

    public SlideChart? Chart { get => GetValue(ChartProperty) as SlideChart; set => SetValue(ChartProperty, value); }
    public Guid? ChartId { get => GetValue(ChartIdProperty) is Guid id ? id : null; set => SetValue(ChartIdProperty, value); }
    public bool CanModify { get => GetValue(CanModifyProperty) is true; set => SetValue(CanModifyProperty, value); }
    public bool IsReading { get => GetValue(IsReadingProperty) is true; set => SetValue(IsReadingProperty, value); }
    public ICommand? ReadCommand { get => GetValue(ReadCommandProperty) as ICommand; set => SetValue(ReadCommandProperty, value); }
    public ICommand? EmbedCommand { get => GetValue(EmbedCommandProperty) as ICommand; set => SetValue(EmbedCommandProperty, value); }
    public ICommand? CancelCommand { get => GetValue(CancelCommandProperty) as ICommand; set => SetValue(CancelCommandProperty, value); }

    internal const string WorkbookFilter = "Excel 工作簿 (*.xlsx;*.xlsm;*.xlsb;*.xls)|*.xlsx;*.xlsm;*.xlsb;*.xls";

    public override void OnApplyTemplate()
    {
        _surface?.ClearValue(DataContextProperty);
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_WorkbookSource") as FrameworkElement;
        if (_surface is not null) _surface.DataContext = _state;
    }

    private static DependencyProperty Register(string name, Type type, object? fallback) =>
        DependencyProperty.Register(name, type, typeof(ChartWorkbookSourceCard),
            new PropertyMetadata(fallback, static (sender, _) => ((ChartWorkbookSourceCard)sender)._state.Refresh()));

    private sealed class SourceState : Bindable
    {
        private readonly ChartWorkbookSourceCard _owner;
        private SlideChart? _chart;
        private Guid? _chartId;
        private bool _rangeOpen;
        private string _sheet = "", _cells = "", _message = "";

        internal SourceState(ChartWorkbookSourceCard owner)
        {
            _owner = owner;
            ToggleRange = new(OpenRange, () => CanChange && _owner.ReadCommand is not null);
            Link = new(SelectRange, () => CanChange && _owner.ReadCommand is not null);
            RefreshCache = new(() => Execute(_owner.ReadCommand), () => CanChange && LinkSource?.CanRefresh == true &&
                _owner.ReadCommand?.CanExecute(null) == true);
            Embed = new(() => Execute(_owner.EmbedCommand), () => CanChange && LinkSource is not null &&
                _owner.EmbedCommand?.CanExecute(null) == true);
            Cancel = new(() => Execute(_owner.CancelCommand), () => _owner.IsReading && _owner.CancelCommand?.CanExecute(null) == true);
        }

        private SlideChartWorkbookLink? LinkSource => _chart?.WorkbookLink;
        private bool CanChange => _chart is not null && _owner.CanModify && !_owner.IsReading;
        public Visibility CardVisibility => UiState.Visible(LinkSource is not null || _owner.ReadCommand is not null);
        public Visibility LinkVisibility => UiState.Visible(LinkSource is not null);
        public Visibility RangeVisibility => UiState.Visible(_rangeOpen && _owner.ReadCommand is not null);
        public Visibility ReadVisibility => UiState.Visible(_owner.IsReading);
        public Visibility CommandVisibility => UiState.Visible(_owner.ReadCommand is not null && _owner.CanModify);
        public Visibility RefreshVisibility => UiState.Visible(LinkSource?.CanRefresh == true && !_rangeOpen && _owner.CanModify && _owner.ReadCommand is not null);
        public Visibility EmbedVisibility => UiState.Visible(LinkSource is not null && _owner.CanModify && _owner.EmbedCommand is not null);
        public Visibility MessageVisibility => UiState.Visible(_message.Length != 0);
        public string Target => LinkSource?.Target ?? "";
        public string WorkbookName => Uri.UnescapeDataString(Target[(Target.LastIndexOf('/') + 1)..]);
        public string Cache => LinkSource?.RefreshedAt is { } time
            ? $"缓存于 {time.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}"
            : "文件内缓存 · 更新时间未知";
        public string RangeAction => _rangeOpen ? "取消选择范围" : LinkSource is null ? "链接工作簿" : "更改引用范围";
        public string Sheet { get => _sheet; set { if (Set(ref _sheet, value)) Message = ""; } }
        public string Cells { get => _cells; set { if (Set(ref _cells, value)) Message = ""; } }
        public string Message
        {
            get => _message;
            private set { if (Set(ref _message, value)) Notify(nameof(MessageVisibility)); }
        }

        public WorksCommand ToggleRange { get; }
        public WorksCommand Link { get; }
        public WorksCommand RefreshCache { get; }
        public WorksCommand Embed { get; }
        public WorksCommand Cancel { get; }

        internal void Refresh()
        {
            if (_chartId != _owner.ChartId || !ReferenceEquals(_chart, _owner.Chart))
            {
                _chartId = _owner.ChartId;
                _chart = _owner.Chart;
                _rangeOpen = false;
                Message = "";
                Notify(nameof(LinkVisibility)); Notify(nameof(Target)); Notify(nameof(WorkbookName)); Notify(nameof(Cache));
            }
            Notify(nameof(CardVisibility)); Notify(nameof(ReadVisibility)); Notify(nameof(CommandVisibility)); Notify(nameof(EmbedVisibility));
            RefreshRange();
            ToggleRange.Requery(); Link.Requery(); RefreshCache.Requery(); Embed.Requery(); Cancel.Requery();
        }

        private void OpenRange()
        {
            _rangeOpen = !_rangeOpen;
            if (_rangeOpen)
            {
                Sheet = SlideChartWorkbookRange.TryRead(LinkSource?.Series.FirstOrDefault()?.Values, out var source) ? source.Sheet : "";
                Cells = "";
            }
            Message = "";
            RefreshRange();
        }

        private void SelectRange()
        {
            var worksheet = Sheet.Trim();
            if (!SlideChartWorkbookRange.ValidSheet(worksheet) || !SlideChartWorkbookRange.TryReadCells(Cells, out var range) ||
                range.Left == range.Right || range.Top == range.Bottom)
            {
                Message = "请输入工作表名称和包含标题、类别及数值的区域。";
                return;
            }
            Execute(_owner.ReadCommand, new ChartWorkbookRangeRequest(worksheet, range));
        }

        private void RefreshRange()
        {
            Notify(nameof(RangeVisibility)); Notify(nameof(RangeAction)); Notify(nameof(RefreshVisibility));
        }

        private static void Execute(ICommand? command, object? parameter = null)
        {
            if (command?.CanExecute(parameter) == true) command.Execute(parameter);
        }
    }
}
