using System.Collections.Immutable;
using Jalium.UI;
using Jalium.Works.Engine;
using Microsoft.Win32;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed class CleanupTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private bool _open, _infer, _overwrite, _header = true, _matchCase;
        private int _mode, _delimiter, _encoding;
        private string _range = "", _destination = "", _separator = "", _keys = "", _status = "", _summary = "", _duplicates = "";
        private string? _file;
        private WorksheetCleanupPreview? _plan;

        internal CleanupTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(TogglePanel, () => owner.ActiveSheet is not null);
            UseSelection = new(LoadSelection, () => owner._grid is not null);
            Browse = new(() => _owner.Dispatcher.BeginInvoke(ChooseFile));
            Preview = new(BuildPreview, () => owner.ActiveSheet is not null);
            Apply = new(ApplyPreview, () => owner.CanEdit && _plan is { CanApply: true });
        }

        public WorksCommand Toggle { get; }
        public WorksCommand UseSelection { get; }
        public WorksCommand Browse { get; }
        public WorksCommand Preview { get; }
        public WorksCommand Apply { get; }
        public bool IsOpen
        {
            get => _open;
            private set { if (Set(ref _open, value)) Notify(nameof(Visibility)); }
        }
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility RangeVisibility => UiState.Visible(Mode != 1);
        public Visibility SplitVisibility => UiState.Visible(Mode < 2);
        public Visibility FileVisibility => UiState.Visible(Mode == 1);
        public Visibility DuplicateVisibility => UiState.Visible(Mode >= 2);
        public Visibility CustomVisibility => UiState.Visible(Delimiter == 4);
        public Visibility ApplyVisibility => UiState.Visible(Mode != 3);
        public Visibility PreviewVisibility => UiState.Visible(_plan is not null);
        public Visibility DuplicateRowsVisibility => UiState.Visible(DuplicateRows.Length != 0);
        public Visibility SampleVisibility => UiState.Visible(_plan is { Sample.Length: > 0 });
        public ImmutableArray<WorksheetCleanupCell> Sample => _plan?.Sample ?? [];
        public string Range { get => _range; set { if (Set(ref _range, value)) ResetPreview(); } }
        public string Destination { get => _destination; set { if (Set(ref _destination, value)) ResetPreview(); } }
        public string Separator { get => _separator; set { if (Set(ref _separator, value)) ResetPreview(); } }
        public string Keys { get => _keys; set { if (Set(ref _keys, value)) ResetPreview(); } }
        public int Encoding { get => _encoding; set { if (Set(ref _encoding, value)) ResetPreview(); } }
        public bool Infer { get => _infer; set { if (Set(ref _infer, value)) ResetPreview(); } }
        public bool Overwrite { get => _overwrite; set { if (Set(ref _overwrite, value)) ResetPreview(); } }
        public bool Header { get => _header; set { if (Set(ref _header, value)) ResetPreview(); } }
        public bool MatchCase { get => _matchCase; set { if (Set(ref _matchCase, value)) ResetPreview(); } }
        public string FileName => Path.GetFileName(_file) ?? "尚未选择文件";
        public string Status { get => _status; private set => Set(ref _status, value); }
        public string Summary { get => _summary; private set => Set(ref _summary, value); }
        public string DuplicateRows
        {
            get => _duplicates;
            private set { if (Set(ref _duplicates, value)) Notify(nameof(DuplicateRowsVisibility)); }
        }
        public int Mode
        {
            get => _mode;
            set
            {
                if (value is < 0 or > 3 || !Set(ref _mode, value)) return;
                Notify(nameof(RangeVisibility));
                Notify(nameof(SplitVisibility));
                Notify(nameof(FileVisibility));
                Notify(nameof(DuplicateVisibility));
                Notify(nameof(ApplyVisibility));
                ResetPreview();
            }
        }
        public int Delimiter
        {
            get => _delimiter;
            set
            {
                if (value is < 0 or > 4 || !Set(ref _delimiter, value)) return;
                Notify(nameof(CustomVisibility));
                ResetPreview();
            }
        }

        internal void Close()
        {
            if (!IsOpen) return;
            IsOpen = false;
            ResetPreview();
            _file = null;
            Notify(nameof(FileName));
        }

        internal void Refresh(DocumentSnapshot snapshot)
        {
            if (_plan is { } plan && (plan.DocumentId != snapshot.Document.Id ||
                plan.Revision != snapshot.Revision || plan.SheetId != _owner._selectedSheet))
            {
                ResetPreview();
                Status = "工作表已更新，请重新预览。";
            }
            UpdateCommands();
        }

        internal void UpdateCommands()
        {
            Toggle.Requery();
            UseSelection.Requery();
            Preview.Requery();
            Apply.Requery();
        }

        private void TogglePanel()
        {
            if (IsOpen) { Close(); return; }
            var tools = _owner._tools;
            tools.SortOpen = false;
            tools.Names.Close();
            tools.Validation.Close();
            tools.Conditions.Close();
            tools.Filters.Close();
            tools.Tables.Close();
            tools.Print.Close();
            tools.Protection.Close();
            tools.Charts.Close();
            tools.Sparklines.Close();
            tools.CloseAnnotations();
            tools.Audit.Close();
            tools.Outline.Close();
            LoadSelection();
            IsOpen = true;
        }

        private void LoadSelection()
        {
            if (_owner._grid is not { } grid) return;
            var selected = grid.Selection;
            Range = selected.ToString();
            Destination = new CellAddress(selected.Top, selected.Left).ToString();
        }

        private void ChooseFile()
        {
            if (!IsOpen || Mode != 1 || Window.GetWindow(_owner) is not { } window) return;
            var picker = new OpenFileDialog
            {
                Title = "选择分隔文本",
                Filter = "分隔文本 (*.csv;*.tsv;*.txt)|*.csv;*.tsv;*.txt|所有文件 (*.*)|*.*",
                CheckFileExists = true
            };
            if (picker.ShowDialog(window) != true) return;
            _file = picker.FileName;
            Notify(nameof(FileName));
            string extension = Path.GetExtension(_file);
            if (extension.Equals(".tsv", StringComparison.OrdinalIgnoreCase)) Delimiter = 1;
            if (extension.Equals(".csv", StringComparison.OrdinalIgnoreCase)) Delimiter = 0;
            ResetPreview();
        }

        private void BuildPreview()
        {
            ResetPreview();
            if (_owner.Session is not { } session || _owner.ActiveSheet is not { } sheet) return;
            _owner.CommitPendingInput();
            var snapshot = session.Snapshot;
            try
            {
                var plan = Mode switch
                {
                    0 => WorksheetCleanup.PreviewTextToColumns(snapshot, sheet.Id, ParseRange(), ParseDestination(), SplitOptions()),
                    1 => WorksheetCleanup.PreviewDelimitedBytes(snapshot, sheet.Id, ParseDestination(), ReadFile(),
                        (WorksheetTextEncoding)Encoding, SplitOptions()),
                    _ => WorksheetCleanup.PreviewRemoveDuplicates(snapshot, sheet.Id, ParseRange(),
                        new WorksheetDuplicateOptions(ParseKeys(), Header, MatchCase, FindOnly: Mode == 3))
                };
                ShowPreview(plan);
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or InvalidDataException
                or UnauthorizedAccessException or NotSupportedException)
            {
                Status = error.Message;
            }
        }

        private void ShowPreview(WorksheetCleanupPreview plan)
        {
            _plan = plan;
            Summary = Mode >= 2
                ? $"{plan.AffectedRange} · {plan.DuplicateRows.Length:N0} 个重复记录"
                : $"{plan.AffectedRange} · {plan.ChangedCells:N0} 个单元格将变更";
            if (!plan.DuplicateRows.IsEmpty)
            {
                const int displayLimit = 20;
                var rows = string.Join("、", plan.DuplicateRows.Take(displayLimit).Select(row => (row + 1).ToString()));
                DuplicateRows = "重复行 " + rows + (plan.DuplicateRows.Length > displayLimit ? " 等" : "");
            }
            if (plan.Overwrites > 0 && !Overwrite)
                Status = $"{plan.Overwrites:N0} 个目标单元格已有内容。确认覆盖后重新预览。";
            else if (Mode == 3)
                Status = "每组记录保留首次出现的行。";
            else if (plan.ChangedCells == 0)
                Status = "没有需要应用的变更。";
            else if (!_owner.CanEdit)
                Status = "只读会话。";
            else if (Mode < 2)
                Status = $"类型转换 {plan.InferredValues:N0} 项 · 保留文本 {plan.AmbiguousValues:N0} 项" +
                    (plan.Overwrites > 0 ? $" · 覆盖 {plan.Overwrites:N0} 项" : "");
            NotifyPreview();
        }

        private void ApplyPreview()
        {
            if (!_owner.RequireSingleWorksheet()) return;
            if (_plan is not { Command: { } edit } plan || _owner.Session is not { IsReadOnly: false } session) return;
            _owner.CommitPendingInput();
            try
            {
                var result = session.Execute(new EditCommand(Guid.NewGuid(), plan.DocumentId, plan.Revision, "local", edit, "Desktop"));
                ResetPreview();
                Status = result.Changed ? "已应用。可用撤销还原全部变更。" : "没有需要应用的变更。";
            }
            catch (EditConflictException)
            {
                ResetPreview();
                Status = "工作表已更新，请重新预览。";
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or InvalidDataException)
            {
                ResetPreview();
                Status = error.Message;
            }
        }

        private void ResetPreview()
        {
            _plan = null;
            Summary = DuplicateRows = Status = "";
            NotifyPreview();
        }

        private void NotifyPreview()
        {
            Notify(nameof(PreviewVisibility));
            Notify(nameof(SampleVisibility));
            Notify(nameof(Sample));
            Apply.Requery();
        }

        private CellRange ParseRange()
        {
            var parts = Range.Split(':', StringSplitOptions.TrimEntries);
            if (parts.Length == 1 && CellAddress.TryParse(parts[0], out var one)) return new CellRange(one, one);
            if (parts.Length == 2 && CellAddress.TryParse(parts[0], out var first) && CellAddress.TryParse(parts[1], out var last))
                return new CellRange(first, last);
            throw new ArgumentException("请输入源区域，例如 A1:A8。");
        }

        private CellAddress ParseDestination() => CellAddress.TryParse(Destination.Trim(), out var address) ? address
            : throw new ArgumentException("请输入目标起点，例如 B1。");

        private WorksheetSplitOptions SplitOptions()
        {
            char separator = Delimiter switch
            {
                0 => ',',
                1 => '\t',
                2 => ';',
                3 => '|',
                _ when Separator.Length == 1 => Separator[0],
                _ => throw new ArgumentException("请输入一个分隔字符。")
            };
            return new WorksheetSplitOptions(separator, Infer ? WorksheetTextInference.SafeTypes : WorksheetTextInference.PreserveText,
                Overwrite);
        }

        private ImmutableArray<int> ParseKeys()
        {
            if (string.IsNullOrWhiteSpace(Keys)) return [];
            var columns = ImmutableArray.CreateBuilder<int>();
            foreach (string column in Keys.Split([',', '，', '、'], StringSplitOptions.TrimEntries))
            {
                if (column.Length is < 1 or > 3 || !column.All(char.IsAsciiLetter) || !CellAddress.TryParse(column + "1", out var address))
                    throw new ArgumentException("请输入列字母，用逗号分隔，例如 A,C。");
                columns.Add(address.Column);
            }
            return columns.ToImmutable();
        }

        private byte[] ReadFile()
        {
            if (_file is null) throw new ArgumentException("请选择要分列的文本文件。");
            using var stream = File.OpenRead(_file);
            if (stream.Length > WorksheetCleanup.MaximumSourceBytes)
                throw new InvalidDataException("文本文件超出 4 MiB 输入预算。");
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1) throw new IOException("文件在读取时变更。请重新预览。");
            return bytes;
        }
    }
}
