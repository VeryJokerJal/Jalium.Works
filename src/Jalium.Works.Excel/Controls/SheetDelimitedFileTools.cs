using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Microsoft.Win32;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed partial class CleanupTools : IDisposable
    {
        private readonly LatestUiRequest _fileRequests = new();
        private readonly Dictionary<int, WorksheetDelimitedColumnType> _columnChoices = [];
        private WorksheetDelimitedImportPreview? _import;
        private DelimitedColumnRow[] _columns = [];
        private bool _fileBusy, _showFileSettings = true, _firstRow = true, _writeBom = true, _writeFormulas, _protectText = true;
        private int _culture, _exportEncoding, _exportDelimiter;

        private static readonly string[] Cultures = ["", "zh-CN", "en-US", "de-DE", "fr-FR", "pl-PL"];
        public IReadOnlyList<string> CultureOptions { get; } = ["通用 · 小数点", "简体中文", "美国英语", "德国德语", "法国法语", "波兰语"];
        public IReadOnlyList<string> ExportEncodings { get; } = ["UTF-8", "UTF-16 LE", "UTF-16 BE", "GB18030", "Windows-1252"];
        public IReadOnlyList<string> ExportDelimiters { get; } = ["逗号（CSV）", "制表符（TSV）", "分号", "竖线"];
        public WorksCommand OpenImport { get; }
        public WorksCommand OpenExport { get; }
        public WorksCommand SaveTextFile { get; }
        public WorksCommand CancelFile { get; }
        public WorksCommand ToggleFileSettings { get; }

        public string PanelTitle => Mode switch
        {
            1 => "导入分隔文本", 4 => "导出分隔文本", 5 => "文本导入记录", QuickFillMode => "快速填充", _ => "数据整理"
        };
        public Visibility ExportVisibility => UiState.Visible(Mode == 4);
        public Visibility HistoryVisibility => UiState.Visible(Mode == 5);
        public Visibility PreviewActionsVisibility => UiState.Visible(Mode < 4 || Mode == QuickFillMode);
        public Visibility CancelVisibility => UiState.Visible(_fileBusy);
        public Visibility ColumnPreviewVisibility => UiState.Visible(Mode == 1 && !_showFileSettings && _columns.Length != 0);
        public Visibility FileSettingsVisibility => UiState.Visible(_showFileSettings);
        public Visibility FileSettingsActionVisibility => UiState.Visible(_columns.Length != 0);
        public string FileSettingsAction => _showFileSettings ? "返回列预览" : "读取设置";
        public Visibility ImportProfileVisibility => UiState.Visible(Mode == 1 && _import is not null);
        public Visibility BomVisibility => UiState.Visible(_exportEncoding < 3);
        public string ExportSheet => _owner.ActiveSheet?.Name ?? "";
        public string ImportProfile => _import is { } plan
            ? $"{EncodingLabel(plan.Record.Encoding, plan.Record.HasBom)} · {DelimiterLabel(plan.Record.Delimiter)} · {plan.Record.RowCount:N0} 行 × {plan.Record.ColumnCount:N0} 列"
            : "";
        public DelimitedColumnRow[] ColumnRows
        {
            get => _columns;
            private set
            {
                if (!Set(ref _columns, value)) return;
                Notify(nameof(ColumnPreviewVisibility));
                Notify(nameof(FileSettingsActionVisibility));
            }
        }
        public DelimitedHistoryRow[] HistoryRows =>
            (_owner._workbook?.DelimitedImports ?? []).Reverse().Select(record => new DelimitedHistoryRow(record)).ToArray();
        public string HistoryStatus => _owner._workbook?.DelimitedImports.IsEmpty == false ? "" : "此工作簿还没有文本导入记录。";

        public bool FirstRow { get => _firstRow; set { if (Set(ref _firstRow, value)) ResetPreview(); } }
        public int CultureIndex
        {
            get => _culture;
            set { if (value >= 0 && value < Cultures.Length && Set(ref _culture, value)) ResetPreview(); }
        }
        public int ExportEncoding
        {
            get => _exportEncoding;
            set { if (value is >= 0 and < 5 && Set(ref _exportEncoding, value)) Notify(nameof(BomVisibility)); }
        }
        public int ExportDelimiter { get => _exportDelimiter; set { if (value is >= 0 and < 4) Set(ref _exportDelimiter, value); } }
        public bool WriteBom { get => _writeBom; set => Set(ref _writeBom, value); }
        public bool WriteFormulas { get => _writeFormulas; set => Set(ref _writeFormulas, value); }
        public bool ProtectText { get => _protectText; set => Set(ref _protectText, value); }

        private void ShowMode(int mode)
        {
            if (!IsOpen) TogglePanel();
            Mode = mode;
        }

        private void ForgetColumnChoices()
        {
            _columnChoices.Clear();
            ColumnRows = [];
            ShowFileSettings(true);
        }

        private void ShowFileSettings(bool show)
        {
            if (show == _showFileSettings) return;
            _showFileSettings = show;
            Notify(nameof(FileSettingsVisibility));
            Notify(nameof(FileSettingsAction));
            Notify(nameof(SplitVisibility));
            Notify(nameof(ColumnPreviewVisibility));
        }

        private void SetFileBusy(bool busy)
        {
            _fileBusy = busy;
            Notify(nameof(CancelVisibility));
            UpdateCommands();
        }

        private void StopFileWork()
        {
            _fileRequests.Cancel();
            if (_fileBusy) SetFileBusy(false);
        }

        private void CancelReading()
        {
            StopFileWork();
            Status = Mode == QuickFillMode ? "已取消填充分析。" : "已取消文件操作。";
        }

        private async Task BuildDelimitedPreviewAsync()
        {
            ResetPreview();
            if (_file is not { } path)
            {
                Status = "请选择要导入的文本文件。";
                return;
            }
            if (_owner.Session is not { } session || _owner.ActiveSheet is not { IsChartSheet: false } sheet ||
                !_owner.TryCommitPendingInput()) return;
            var snapshot = session.Snapshot;
            CellAddress destination;
            WorksheetDelimitedImportOptions options;
            try
            {
                destination = ParseDestination();
                options = new(Encoding == 0 ? null : (WorksheetTextEncoding)(Encoding - 1),
                    Delimiter == 5 ? null : SplitOptions().Delimiter, Cultures[CultureIndex], FirstRow,
                    Infer ? WorksheetDelimitedColumnType.Automatic : WorksheetDelimitedColumnType.Text,
                    [.. _columnChoices.OrderBy(pair => pair.Key).Select(pair => new WorksheetDelimitedColumnChoice(pair.Key, pair.Value))],
                    Overwrite);
            }
            catch (ArgumentException error) { Status = error.Message; return; }

            using var request = _fileRequests.Begin();
            if (request is null) return;
            SetFileBusy(true);
            Status = "正在读取并检查文本…";
            try
            {
                var result = await Task.Run(async () =>
                {
                    byte[] bytes = await ReadTextFileAsync(path, request.Token).ConfigureAwait(false);
                    return WorksheetCleanup.PreviewDelimitedImport(snapshot, sheet.Id, destination, bytes,
                        Path.GetFileName(path), options, request.Token);
                }, request.Token).ConfigureAwait(false);
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    SetFileBusy(false);
                    if (!ReferenceEquals(_owner.Session, session) || session.Snapshot.Revision != snapshot.Revision ||
                        _owner.ActiveSheet?.Id != sheet.Id)
                    {
                        Status = "工作表已更新，请重新预览。";
                        return;
                    }
                    _import = result;
                    ColumnRows = result.Columns.Select(column => new DelimitedColumnRow(this, column)).ToArray();
                    ShowFileSettings(false);
                    ShowPreview(result.Changes);
                    if (result.Changes.Overwrites == 0 || Overwrite)
                    {
                        if (result.Record.FormulaCount != 0)
                            Status += $" · 导入 {result.Record.FormulaCount:N0} 条公式";
                        if (result.Record.KeptTextCount != 0)
                            Status += $" · {result.Record.KeptTextCount:N0} 项保留原文";
                    }
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
            catch (Exception error)
            {
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    SetFileBusy(false);
                    Status = error.Message;
                }).ConfigureAwait(false);
            }
        }

        private void ChooseExportFile()
        {
            if (!IsOpen || Mode != 4 || Window.GetWindow(_owner) is not { } window || _owner.Session is not { } session ||
                _owner.ActiveSheet is not { IsChartSheet: false } sheet || !_owner.TryCommitPendingInput()) return;
            var workbook = (WorkbookDocument)session.Snapshot.Document;
            char delimiter = ExportDelimiter switch { 1 => '\t', 2 => ';', 3 => '|', _ => ',' };
            string extension = delimiter == '\t' ? ".tsv" : delimiter == '|' ? ".txt" : ".csv";
            var options = new WorksheetDelimitedExportOptions(delimiter, (WorksheetTextEncoding)ExportEncoding,
                ExportEncoding < 3 && WriteBom, Cultures[CultureIndex], WriteFormulas, ProtectText);
            try
            {
                var picker = new SaveFileDialog
                {
                    Title = "导出当前工作表", DefaultExt = extension,
                    Filter = $"分隔文本 (*{extension})|*{extension}", AddExtension = true, OverwritePrompt = true,
                    InitialDirectory = Path.GetDirectoryName(session.Path ?? _file ?? "") ?? ""
                };
                Status = "";
                if (picker.ShowDialog(window) != true) return;
                string path = Path.GetFullPath(picker.FileName);
                if (session.Path is { } source && string.Equals(path, Path.GetFullPath(source),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                {
                    Status = "请选择与当前工作簿不同的文件名。";
                    return;
                }
                _ = WriteTextFileAsync(workbook, sheet.Id, options, path, File.Exists(path));
            }
            catch (Exception error) { Status = error.Message; }
        }

        private async Task WriteTextFileAsync(WorkbookDocument workbook, Guid sheetId, WorksheetDelimitedExportOptions options,
            string path, bool overwrite)
        {
            using var request = _fileRequests.Begin();
            if (request is null) return;
            SetFileBusy(true);
            Status = "正在导出当前工作表…";
            try
            {
                await Task.Run(async () =>
                {
                    var bytes = WorksheetCleanup.ExportDelimited(workbook, sheetId, options, request.Token);
                    await AtomicFile.WriteAsync(path, bytes, overwrite, request.Token).ConfigureAwait(false);
                }, request.Token).ConfigureAwait(false);
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    SetFileBusy(false);
                    Status = $"已导出 {Path.GetFileName(path)}。";
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
            catch (Exception error)
            {
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    SetFileBusy(false);
                    Status = error.Message;
                }).ConfigureAwait(false);
            }
        }

        private static async Task<byte[]> ReadTextFileAsync(string path, CancellationToken token)
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 65_536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            long length = stream.Length;
            if (length > WorksheetCleanup.MaximumSourceBytes) throw new InvalidDataException("文本文件超出 4 MiB 输入预算。");
            byte[] bytes = new byte[(int)length];
            await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            if (stream.ReadByte() != -1) throw new IOException("文件在读取时变更。请重新预览。");
            return bytes;
        }

        private static string EncodingLabel(WorksheetTextEncoding encoding, bool bom) =>
            (encoding switch
            {
                WorksheetTextEncoding.Utf16LittleEndian => "UTF-16 LE",
                WorksheetTextEncoding.Utf16BigEndian => "UTF-16 BE",
                WorksheetTextEncoding.Gb18030 => "GB18030",
                WorksheetTextEncoding.Windows1252 => "Windows-1252",
                _ => "UTF-8"
            }) + (bom ? " BOM" : "");
        private static string DelimiterLabel(char value) => value switch { '\t' => "制表符", ',' => "逗号", ';' => "分号", '|' => "竖线", _ => value.ToString() };

        public void Dispose() => _fileRequests.Dispose();

        internal sealed class DelimitedColumnRow(CleanupTools owner, WorksheetDelimitedColumnPreview column) : Bindable
        {
            private static readonly string[] TypeNames = ["文本", "自动推断", "数值", "日期", "逻辑值", "公式"];
            private int _type = (int)column.Type;
            public string Title => $"{CellAddress.ColumnLabel(column.Column)} · {column.Heading}";
            public string Example => column.Example;
            public string AccessibleName => $"配置 {CellAddress.ColumnLabel(column.Column)} 列类型";
            public IReadOnlyList<string> Types => TypeNames;
            public int Type
            {
                get => _type;
                set
                {
                    if (value is < 0 or > 5 || !Set(ref _type, value)) return;
                    owner._columnChoices[column.Column] = (WorksheetDelimitedColumnType)value;
                    owner.ResetPreview();
                    owner.Status = "列类型已更新，请重新预览。";
                }
            }

            internal static string TypeName(WorksheetDelimitedColumnType type) => TypeNames[(int)type];
        }

        internal sealed record DelimitedHistoryRow(WorksheetDelimitedImportRecord Record)
        {
            public string File => Record.SourceName;
            public string Destination => $"{Record.SheetName} · {Record.Destination} · {Record.RowCount:N0} 行 × {Record.ColumnCount:N0} 列";
            public string Encoding => $"{EncodingLabel(Record.Encoding, Record.HasBom)} · {DelimiterLabel(Record.Delimiter)} · {Record.ImportedAt.ToLocalTime():g}";
            public string Choices
            {
                get
                {
                    string summary = "默认 " + DelimitedColumnRow.TypeName(Record.Options.DefaultType);
                    if (!Record.Options.Columns.IsDefaultOrEmpty)
                    {
                        summary += " · " + string.Join("、", Record.Options.Columns.Take(8)
                            .Select(item => CellAddress.ColumnLabel(item.Column) + " " + DelimitedColumnRow.TypeName(item.Type)));
                        if (Record.Options.Columns.Length > 8) summary += $" 等 {Record.Options.Columns.Length} 列";
                    }
                    if (Record.Options.CultureName.Length != 0) summary += " · " + Record.Options.CultureName;
                    if (Record.FormulaCount != 0) summary += $" · {Record.FormulaCount} 条公式";
                    return summary;
                }
            }
            public string Fingerprint => Record.Sha256;
            public string ShortFingerprint => "SHA-256  " + Record.Sha256[..16];
        }
    }
}
