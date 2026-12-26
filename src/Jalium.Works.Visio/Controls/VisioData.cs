using System.Globalization;
using Jalium.UI;
using Jalium.Works.Sdk.UI;
using static Jalium.Works.Sdk.UI.UiState;

namespace Jalium.Works.Visio;

public sealed partial class VisioWorkspace
{
    /// <summary>Displays a caller-supplied snapshot for explicit row and column selection on the current shape.</summary>
    public void PreviewTable(DiagramTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        ObjectDisposedException.ThrowIf(disposed, this);
        view.PreviewTable(table);
    }

    private sealed partial class View
    {
        private DiagramTable? table;
        private string search = "", sourceKey = "", sourceColumn = "", destination = "";
        private string low = "", upperThreshold = "";
        private bool inverse;
        public Visibility TablePanel => Visible(mode == "Table");
        public Visibility IndicatorPanel => Visible(mode == "Indicator");
        public Visibility Unlinked => Visible(CurrentField?.Link is null);
        public Visibility Linked => Visible(CurrentField?.Link is not null);
        public Visibility IndicatorActive => Visible(Figure?.Shape.Indicator is not null);
        public double ListHeight => table is null ? 72 :
            Math.Clamp(Math.Max(table.Rows.Length * 30, (table.Columns.Length - 1) * 34) + 4, 72, 144);
        public bool CanEditField => CanChange && CurrentField?.Link is null;
        public string IndicatorTitle => Figure?.Shape.Indicator is { } rule ? $"配色 · {rule.Field}" : "按数值配色";
        public string IndicatorField => CurrentField?.Name ?? "";
        public string SourceDescription => CurrentField?.Link is { } link
            ? $"{link.Source}  ·  {link.KeyColumn} = {link.Key}  ·  {link.ValueColumn}" : "";
        public string SourceAge => CurrentField?.Link is { } link
            ? $"{(link.Status == DiagramLinkStatus.Current ? "上次刷新" : "保留缓存")}  {link.RefreshedUtc.ToLocalTime():yyyy-MM-dd HH:mm}" : "";
        public string TableName => table is null ? "" : $"{table.Source}    ·    标识列 {table.KeyColumn}    ·    {table.Rows.Length} 行";
        public string Filter
        {
            get => search;
            set { if (Set(ref search, value ?? "")) UpdateRows(); }
        }
        public string Destination
        {
            get => destination;
            set { if (Set(ref destination, value ?? "")) Changed(nameof(CanBind), nameof(BindStatus)); }
        }
        public Choice[] Matches { get; private set; } = [];
        public Choice[] Columns { get; private set; } = [];
        public string RowHint { get; private set; } = "";
        public bool CanBind => Editable && !Locked && CanAttach();
        public string BindStatus => table is null ? "" : sourceKey.Length == 0 ? "选择要关联的行与列" :
            string.IsNullOrWhiteSpace(Destination) ? "请填写形状字段名" :
            Figure?.Shape.Fields.Any(f => f.Name.Equals(Destination.Trim(), StringComparison.OrdinalIgnoreCase)) == true
            ? "同名字段已存在，请换一个字段名" :
            table.TryGetValue(sourceKey, sourceColumn, out var value) ? $"{sourceKey}    ·    {sourceColumn} = {value}" : "请选择有效的列";
        public string Low { get => low; set => Set(ref low, value ?? ""); }
        public string HighLimit { get => upperThreshold; set => Set(ref upperThreshold, value ?? ""); }
        public bool Inverse
        {
            get => inverse;
            set { if (Set(ref inverse, value)) Changed(nameof(IndicatorOrder), nameof(RedRange), nameof(GreenRange)); }
        }
        public string RedRange => Inverse ? "偏高" : "偏低";
        public string GreenRange => Inverse ? "偏低" : "偏高";
        public string IndicatorOrder => Inverse ? "较小值为绿色" : "较大值为绿色";
        private string inputError = "";
        public string InputError { get => inputError; set => Set(ref inputError, value); }

        private bool CanAttach() => table is not null && Figure is { } f && table.TryGetValue(sourceKey, sourceColumn, out _) &&
            !string.IsNullOrWhiteSpace(Destination) && Destination.Length <= 128 && !Destination.Any(char.IsControl) &&
            f.Shape.Fields.Length < 64 && !f.Shape.Fields.Any(x => x.Name.Equals(Destination.Trim(), StringComparison.OrdinalIgnoreCase));

        internal void PreviewTable(DiagramTable snapshot)
        {
            if (!Editable || Locked || Figure is null) throw new InvalidOperationException("请先选中可编辑的形状。");
            if (snapshot.Rows.IsEmpty) throw new InvalidDataException("外部表格没有可关联的数据行。");
            if (Figure.Shape.Fields.Length >= 64) throw new InvalidOperationException("每个形状最多包含 64 个字段。");
            ResetTool();
            table = snapshot;
            mode = "Table";
            search = sourceKey = "";
            sourceColumn = table.Columns.First(name => name != table.KeyColumn);
            destination = sourceColumn;
            InputError = "";
            UpdateRows();
            PanelsChanged();
            Changed(nameof(TableName), nameof(Filter), nameof(Destination), nameof(ListHeight));
            owner.FocusPanel(mode, true);
        }

        private void UpdateRows()
        {
            if (table is null) return;
            var query = search.Trim();
            var matches = table.Rows.Where(row => query.Length == 0 || row[table.KeyIndex].Contains(query, StringComparison.OrdinalIgnoreCase))
                .Take(81).ToArray();
            RowHint = matches.Length == 0 ? "没有匹配的标识" : matches.Length > 80 ? "仅列出前 80 行，请缩小范围" : $"匹配 {matches.Length} 行";
            if (matches.Length == 0) sourceKey = "";
            else if (!matches.Take(80).Any(r => r[table.KeyIndex] == sourceKey))
                sourceKey = matches[0][table.KeyIndex];
            Matches = matches.Take(80).Select(row =>
            {
                string key = row[table.KeyIndex];
                return new Choice(key, new(() =>
                {
                    sourceKey = key;
                    UpdateRows();
                }), key == sourceKey);
            }).ToArray();
            Changed(nameof(Matches), nameof(RowHint), nameof(BindStatus), nameof(CanBind));
            UpdateColumns();
        }

        private void UpdateColumns()
        {
            if (table is null) return;
            Columns = table.Columns.Where(name => name != table.KeyColumn).Select(name =>
                new Choice(name, new(() =>
                {
                    if (Destination == sourceColumn) Destination = name;
                    sourceColumn = name;
                    UpdateColumns();
                    Changed(nameof(BindStatus), nameof(CanBind));
                }), sourceColumn == name, table.TryGetValue(sourceKey, name, out string value) ? value : "")).ToArray();
            Notify(nameof(Columns));
        }

        private void BindSource()
        {
            if (!CanBind || Figure is not { } figure || table is null) return;
            var next = VisioSdk.BindField(Document, pageId, figure.Shape.Id, Destination.Trim(), table, sourceKey,
                sourceColumn, DateTimeOffset.UtcNow);
            fieldIndex = figure.Shape.Fields.Length;
            dataMode = true;
            SetInspector(true);
            Commit(() => next, figure.Shape.Id, "已关联表格，刷新时请重新选择源文件");
        }

        private async void PickTable(bool refresh)
        {
            if (!CanDelete || Figure is null || Window.GetWindow(owner) is not { } window) return;
            var link = refresh ? CurrentField?.Link : null;
            if (refresh && link is null) return;
            DiagramTable? snapshot;
            try
            {
                var picker = new Microsoft.Win32.OpenFileDialog
                {
                    Title = link is null ? "选择表格（第一列为唯一标识）" : "选择相同来源刷新 · " + link.Source,
                    Filter = "UTF-8 表格|*.csv;*.tsv|CSV|*.csv|TSV|*.tsv"
                };
                if (picker.ShowDialog(window) != true) return;
                if (link is not null && link.Source != Path.GetFileName(picker.FileName))
                    throw new InvalidDataException("所选文件名与已关联的数据源不同。");
                Busy = true;
                StateChanged();
                try { snapshot = await DiagramTable.ReadAsync(picker.FileName, link?.KeyColumn, token); }
                catch (Exception e) when (link is not null && e is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    snapshot = null;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception e) when (Expected(e)) { Message = e.Message; return; }
            finally
            {
                Busy = false;
                if (!token.IsCancellationRequested) StateChanged();
            }
            if (token.IsCancellationRequested) return;
            try
            {
                if (link is null) { PreviewTable(snapshot!); return; }
                var result = VisioSdk.RefreshData(Document, link.Source, snapshot, DateTimeOffset.UtcNow, token);
                string message = $"已刷新 {result.Refreshed} 个字段";
                if (result.Issues.Length > 0) message += " · " + result.Issues[0].Message;
                Commit(() => result.Draft, Selected, message);
            }
            catch (Exception e) when (Expected(e)) { Message = e.Message; }
        }

        private void SetIndicator()
        {
            if (CurrentField is not { } field || Figure is not { } f || Locked) return;
            if (f.Shape.Indicator is null && (!double.TryParse(field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || !double.IsFinite(n)))
            {
                Message = "请选择一个数值字段。";
                return;
            }
            var rule = f.Shape.Indicator;
            Low = rule?.Low.ToString("R", CultureInfo.InvariantCulture) ?? "60";
            HighLimit = rule?.High.ToString("R", CultureInfo.InvariantCulture) ?? "90";
            Inverse = rule?.HigherIsBetter == false;
            ResetTool();
            InputError = "";
            mode = "Indicator";
            PanelsChanged();
            Changed(nameof(IndicatorField), nameof(IndicatorActive), nameof(IndicatorOrder));
            owner.FocusPanel(mode, true);
        }

        private void ApplyIndicator(bool clear)
        {
            if (CurrentField is not { } field || Figure is not { } f || Locked) return;
            DiagramIndicator? rule = clear ? null : new(field.Name, Read(Low), Read(HighLimit), !Inverse);
            var next = VisioSdk.WithShape(Document, pageId, f.Shape with { Indicator = rule });
            Commit(() => next, Selected, rule is null ? "已恢复原始配色" : "已按字段数值配色");
        }
    }
}
