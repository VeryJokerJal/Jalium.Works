using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Microsoft.Win32;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    /// <summary>Captures the current chart draft, including changes not yet applied to the workbook.</summary>
    public WorksheetChartTemplate CaptureChartTemplate() => _tools.Charts.CaptureTemplate();

    /// <summary>Stages a chart template in the open design pane. The usual Apply command commits it.</summary>
    public void PreviewChartTemplate(WorksheetChartTemplate template) => _tools.Charts.StageTemplate(template);

    private sealed partial class ChartTools
    {
        private readonly LatestUiRequest _designRequests = new();
        private ImmutableArray<WorksheetChartSeriesFormatting?> _newStyles = [];
        private bool _table, _keys = true, _horizontal = true, _vertical = true, _outline = true;
        private long _draftVersion;
        private bool AllowTable => ((WorksheetChartKind)Kind).SupportsDataTable();
        public Visibility ChartInfoVisibility => UiState.Visible(_loaded is not null && !FormattingOpen);
        public Visibility TableVisibility => UiState.Visible(AllowTable);
        public Visibility TableOptionsVisibility => UiState.Visible(AllowTable && ShowTable);
        public Visibility TemplateVisibility => UiState.Visible(_loaded?.Pivot is null);
        public Visibility PaletteVisibility => UiState.Visible(!IsPie && _loaded?.Pivot is null);
        public bool ShowTable
        {
            get => _table;
            set { if (Set(ref _table, value)) Notify(nameof(TableOptionsVisibility)); }
        }
        public bool TableKeys { get => _keys; set => Set(ref _keys, value); }
        public bool TableHorizontal { get => _horizontal; set => Set(ref _horizontal, value); }
        public bool TableVertical { get => _vertical; set => Set(ref _vertical, value); }
        public bool TableOutline { get => _outline; set => Set(ref _outline, value); }
        public WorksCommand UsePalette { get; }
        public WorksCommand OpenTemplate { get; }
        public WorksCommand SaveTemplate { get; }

        public bool OceanSelected => MatchesPalette(WorksheetChartPalette.Ocean);
        public bool JadeSelected => MatchesPalette(WorksheetChartPalette.Jade);
        public bool OrchidSelected => MatchesPalette(WorksheetChartPalette.Orchid);
        public bool EarthSelected => MatchesPalette(WorksheetChartPalette.Earth);

        private bool MatchesPalette(WorksheetChartPalette palette)
        {
            if (_preview?.Chart is not { Series.IsEmpty: false } chart) return false;
            var colors = WorksheetChartPalettes.Colors(palette);
            for (int i = 0; i < chart.Series.Length; i++)
                if (!string.Equals(chart.Series[i].Formatting?.Color, colors[i % colors.Length], StringComparison.OrdinalIgnoreCase))
                    return false;
            return true;
        }

        private void LoadTable(WorksheetChartDataTable? table)
        {
            ShowTable = table is not null;
            TableKeys = table?.ShowLegendKeys ?? true;
            TableHorizontal = table?.HorizontalBorders ?? true;
            TableVertical = table?.VerticalBorders ?? true;
            TableOutline = table?.Outline ?? true;
        }

        private void RefreshDesignFields()
        {
            Notify(nameof(ChartInfoVisibility));
            Notify(nameof(TableVisibility));
            Notify(nameof(TableOptionsVisibility));
            Notify(nameof(TemplateVisibility));
            Notify(nameof(PaletteVisibility));
        }

        private WorksheetChart Draft()
        {
            if (!IsOpen || _owner._workbook is not { } workbook || _owner.ActiveTab is not { } sheet)
                throw new InvalidOperationException("请先打开图表窗格。");
            return ReadChart(workbook, sheet, preview: true);
        }

        private WorksheetChart StyleNewSeries(WorksheetChart chart) => _newStyles.IsEmpty ? chart : chart with
        {
            Series = [.. chart.Series.Select((s, i) => s with { Formatting = CompatibleFormatting(_newStyles[i % _newStyles.Length]) })]
        };

        private void StageSeries(WorksheetChart chart)
        {
            if (_loaded is null) _newStyles = [.. chart.Series.Select(s => s.Formatting)];
            else
            {
                _draft = chart.Series;
                LoadSeries();
            }
            QueuePreview();
        }

        private void ApplyPalette(object? parameter)
        {
            if (!CanWrite || parameter is not string name || !Enum.TryParse<WorksheetChartPalette>(name, out var palette)) return;
            try
            {
                StageSeries(WorksheetChartPalettes.Apply(Draft(), palette));
                Status = "";
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException) { Status = ex.Message; }
        }

        internal WorksheetChartTemplate CaptureTemplate() => WorksheetChartTemplate.Capture(Draft());

        internal void StageTemplate(WorksheetChartTemplate template)
        {
            ArgumentNullException.ThrowIfNull(template);
            if (!CanWrite) throw new InvalidOperationException("无法修改当前图表。");
            var chart = template.ApplyTo(Draft());
            Kind = (int)chart.Kind;
            Legend = chart.ShowLegend;
            Zeros = chart.Blanks == WorksheetChartBlankMode.Zero;
            Dates = chart.DateAxis;
            RadarStyle = (int)chart.RadarStyle;
            BubbleScale = (chart.Bubble?.ScalePercent ?? 100).ToString(CultureInfo.InvariantCulture);
            BubbleMeasure = chart.Bubble?.SizeIsWidth == true ? 1 : 0;
            ShowNegative = chart.Bubble?.ShowNegative == true;
            _grouping = chart.Grouping;
            _combination = [];
            if (IsCombo) PrepareCombination(chart.Series);
            StageSeries(chart);
            LoadFormatting(chart.Formatting);
            RefreshKindFields();
            Status = template.HasUnsupportedStyles
                ? "已预览可用样式。部分主题、字体或装饰效果无法套用。" : "正在预览模板，应用后生效。";
        }

        private void ChooseTemplate(bool save)
        {
            if (!IsOpen || Window.GetWindow(_owner) is not { } window) return;
            const string filter = "图表模板 (*.crtx)|*.crtx";
            try
            {
                if (save)
                {
                    var template = CaptureTemplate();
                    var dialog = new SaveFileDialog { Title = "保存图表模板", FileName = "图表样式.crtx",
                        DefaultExt = ".crtx", Filter = filter, AddExtension = true, OverwritePrompt = true };
                    if (dialog.ShowDialog(window) != true) return;
                    if (!string.Equals(Path.GetExtension(dialog.FileName), ".crtx", StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException("请使用 .crtx 文件扩展名。");
                    _ = TransferTemplateAsync(dialog.FileName, template);
                }
                else
                {
                    var dialog = new OpenFileDialog { Title = "载入图表模板", Filter = filter };
                    if (dialog.ShowDialog(window) == true) _ = TransferTemplateAsync(dialog.FileName, null);
                }
            }
            catch (Exception ex) { Status = ex.Message; }
        }

        private async Task TransferTemplateAsync(string path, WorksheetChartTemplate? export)
        {
            using var request = _designRequests.Begin();
            if (request is null) return;
            long version = _draftVersion;
            var workbook = _owner._workbook;
            bool overwrite = export is not null && File.Exists(path);
            Status = export is null ? "正在读取模板…" : "正在保存模板…";
            try
            {
                var imported = await Task.Run(async () =>
                {
                    var token = request.Token;
                    if (export is not null)
                    {
                        await AtomicFile.WriteAsync(path, export.ToCrtx(token), overwrite, token).ConfigureAwait(false);
                        return null;
                    }
                    await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
                    if (file.Length is 0 or > WorksheetChartTemplate.MaximumBytes)
                        throw new InvalidDataException("图表模板须在 8 MiB 以内。");
                    byte[] bytes = new byte[(int)file.Length];
                    await file.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
                    return WorksheetChartTemplate.FromCrtx(bytes, token);
                }, request.Token).ConfigureAwait(false);
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    if (imported is null) Status = $"已保存 {Path.GetFileName(path)}。";
                    else if (version != _draftVersion || !ReferenceEquals(workbook, _owner._workbook))
                        Status = "图表已更改，请重新载入模板。";
                    else StageTemplate(imported);
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                await UiState.PublishAsync(_owner.Dispatcher, request, () => Status = ex.Message).ConfigureAwait(false);
            }
        }
    }
}
