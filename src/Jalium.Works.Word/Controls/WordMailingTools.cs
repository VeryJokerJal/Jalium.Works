using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public sealed class WordMailingOpenEventArgs(TextDocument document, string title) : EventArgs
{
    public TextDocument Document { get; } = document;
    public string Title { get; } = title;
    public bool Handled { get; set; }
}

public partial class WordEditor
{
    /// <summary>Allows the host to open a generated mailing document in its own workspace.</summary>
    public event EventHandler<WordMailingOpenEventArgs>? MailingOpenRequested;

    private void OpenMailingDocument(TextDocument document, string title)
    {
        var args = new WordMailingOpenEventArgs(document, title);
        MailingOpenRequested?.Invoke(this, args);
        if (args.Handled) return;
        var session = WordSdk.FromDocument(document);
        var editor = new WordEditor { SdkSession = session };
        var window = new Window { Title = title, Content = editor, Width = 1024, Height = 740 };
        window.Closed += async (_, _) => { editor.Dispose(); await session.DisposeAsync(); };
        window.Show();
        editor.ShowMailingPage();
    }

    internal void ShowMailingPage() => Dispatcher.BeginInvoke(OpenPageView);

    private sealed class MailingTools : Bindable, IDisposable
    {
        private static readonly string[] LabelPresets = ["Avery 5160 · Letter", "4 × 6 英寸 · 单张", "自定义标签纸"];
        private static readonly string[] EnvelopePresets = ["#10 · 9½ × 4⅛ 英寸", "DL · 220 × 110 毫米", "自定义信封"];
        private readonly WordEditor _owner;
        private readonly LatestUiRequest _requests = new();
        private readonly MailingField[] _labels = [
            new("纸宽", "215.9"), new("纸高", "279.4"), new("列数", "3"), new("行数", "10"),
            new("左边距", "4.7625"), new("上边距", "12.7"), new("标签宽", "66.675"), new("标签高", "25.4"),
            new("横向节距", "69.85"), new("纵向节距", "25.4")
        ];
        private readonly MailingField[] _envelopes = [
            new("纸宽", "220"), new("纸高", "110"),
            new("收件区左侧", "91"), new("收件区上沿", "49"), new("收件区宽", "116"), new("收件区高", "47"),
            new("寄件区左侧", "9"), new("寄件区上沿", "9"), new("寄件区宽", "73"), new("寄件区高", "33")
        ];
        private WordMergeSource? _source;
        private bool _open, _busy;
        private int _kind, _stock, _input;
        private string _address = "", _sender = "", _columns = "", _worksheet = "", _status = "";
        private string _first = "1", _copies = "30", _offsetX = "0", _offsetY = "0";
        private string _inset = "2.117", _font = "10";

        internal MailingTools(WordEditor owner)
        {
            _owner = owner;
            Toggle = new(() => { if (_open) Close(); else Open(); }, () => _owner.Session is not null);
            Load = new(() => _ = ChooseSourceAsync(), () => CanConfigure && _input == 2);
            Generate = new(() => _ = GenerateAsync(calibration: false), () => CanConfigure &&
                (_input == 2 ? _source is not null && !string.IsNullOrWhiteSpace(Columns) : !string.IsNullOrWhiteSpace(Address)));
            Calibration = new(() => _ = GenerateAsync(calibration: true), () => CanConfigure);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand Load { get; }
        public WorksCommand Generate { get; }
        public WorksCommand Calibration { get; }
        public bool IsOpen => _open;
        public bool CanConfigure => _open && !_busy && _owner.Session is not null;
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility LabelVisibility => UiState.Visible(_kind == 0);
        public Visibility EnvelopeVisibility => UiState.Visible(_kind == 1);
        public Visibility CustomVisibility => UiState.Visible(_stock == 2);
        public Visibility ManualVisibility => UiState.Visible(_input != 2);
        public Visibility SourceVisibility => UiState.Visible(_input == 2);
        public Visibility RepeatVisibility => UiState.Visible(_kind == 0 && _input == 0);
        public Visibility StatusVisibility => UiState.Visible(Status.Length > 0);
        public IReadOnlyList<string> PaperPresets => _kind == 0 ? LabelPresets : EnvelopePresets;
        public IReadOnlyList<MailingField> CustomFields => _kind == 0 ? _labels : _envelopes;
        public string PaperSummary => (_kind, _stock) switch
        {
            (0, 0) => "每张 30 枚 · 3 列 × 10 行",
            (0, 1) => "每张 1 枚 · 101.6 × 152.4 毫米",
            (1, 0) => "241.3 × 104.8 毫米 · 每个地址一封",
            (1, 1) => "220 × 110 毫米 · 每个地址一封",
            _ => _kind == 0 ? "尺寸和节距使用毫米" : "尺寸及地址位置使用毫米"
        };
        public string InputHint => _input == 1 ? "每个地址之间留一空行。" : "收件人、街道和邮编可分行输入。";
        public string SourceLabel => _source is { } source ? $"{source.Name} · {source.Rows.Length} 条" : "CSV、TSV 或 Excel 工作簿";
        public string AddressColumns => _source is { } source ? $"可用列 · {string.Join("、", source.Columns)}" : "";
        public string GenerateLabel => _kind == 0 ? "生成标签文档" : "生成信封文档";
        public string Status { get => _status; private set { if (Set(ref _status, value)) Notify(nameof(StatusVisibility)); } }
        public string Address { get => _address; set { if (Set(ref _address, value ?? "")) Generate.Requery(); } }
        public string Sender { get => _sender; set => Set(ref _sender, value ?? ""); }
        public string Columns { get => _columns; set { if (Set(ref _columns, value ?? "")) Generate.Requery(); } }
        public string Worksheet { get => _worksheet; set => Set(ref _worksheet, value ?? ""); }
        public string First { get => _first; set => Set(ref _first, value ?? ""); }
        public string Copies { get => _copies; set => Set(ref _copies, value ?? ""); }
        public string OffsetX { get => _offsetX; set => Set(ref _offsetX, value ?? ""); }
        public string OffsetY { get => _offsetY; set => Set(ref _offsetY, value ?? ""); }
        public string Inset { get => _inset; set => Set(ref _inset, value ?? ""); }
        public string FontSize { get => _font; set => Set(ref _font, value ?? ""); }

        public int KindIndex
        {
            get => _kind;
            set
            {
                if (value is < 0 or > 1 || !Set(ref _kind, value)) return;
                _stock = 0;
                Inset = value == 0 ? "2.117" : "1.411";
                FontSize = value == 0 ? "10" : "11";
                Notify(nameof(PaperPresets)); Notify(nameof(StockIndex)); Notify(nameof(CustomFields)); Notify(nameof(CustomVisibility));
                Notify(nameof(LabelVisibility)); Notify(nameof(EnvelopeVisibility)); Notify(nameof(RepeatVisibility));
                Notify(nameof(PaperSummary)); Notify(nameof(GenerateLabel));
            }
        }

        public int StockIndex
        {
            get => _stock;
            set
            {
                if (value is < 0 or > 2 || !Set(ref _stock, value)) return;
                if (value is 0 or 1 && _kind == 0)
                {
                    Copies = value == 0 ? "30" : "1";
                    First = "1";
                }
                Notify(nameof(CustomVisibility)); Notify(nameof(PaperSummary));
            }
        }

        public int InputIndex
        {
            get => _input;
            set
            {
                if (value is < 0 or > 2 || !Set(ref _input, value)) return;
                Notify(nameof(ManualVisibility)); Notify(nameof(SourceVisibility)); Notify(nameof(RepeatVisibility)); Notify(nameof(InputHint));
                Requery();
            }
        }

        internal void Requery()
        {
            Notify(nameof(CanConfigure));
            Toggle.Requery(); Load.Requery(); Generate.Requery(); Calibration.Requery();
        }

        internal void Close()
        {
            _requests.Cancel();
            _busy = false;
            if (Set(ref _open, false, nameof(IsOpen))) Notify(nameof(Visibility));
            Requery();
        }

        internal void ChangeSession()
        {
            Close();
            _source = null;
            Address = Sender = Columns = Worksheet = Status = "";
            Notify(nameof(SourceLabel)); Notify(nameof(AddressColumns));
        }

        public void Dispose() => _requests.Dispose();

        private void Open()
        {
            if (!_owner.TryCommitPendingInput() || _owner.Session is null) return;
            var tools = _owner._tools;
            if (!tools.PageBands.Close() || !tools.Pictures.Close()) return;
            tools.MailMerge.Close(); tools.Navigation.Close(); tools.Sections.Close(); tools.Equations.Close();
            tools.ContentControls.Close(); tools.Protection.Close();
            tools.TablesVisible = false;
            _owner.CloseReferences();
            if (Set(ref _open, true, nameof(IsOpen))) Notify(nameof(Visibility));
            Requery();
        }

        private async Task ChooseSourceAsync()
        {
            if (Window.GetWindow(_owner) is not { } window) return;
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择地址表格",
                Filter = $"地址表格|*.csv;*.tsv;{WorkbookPackageFormat.OpenFilePatterns}"
            };
            if (dialog.ShowDialog(window) != true) return;
            string? sheet = string.IsNullOrWhiteSpace(Worksheet) ? null : Worksheet.Trim();
            await RunAsync("正在读取地址表格…", async request =>
            {
                var source = await WordSdk.ReadMailMergeSourceAsync(dialog.FileName, sheet, request.Token).ConfigureAwait(false);
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    _source = source;
                    Columns = string.Join("\n", source.Columns.Take(4));
                    Status = "";
                    Notify(nameof(SourceLabel)); Notify(nameof(AddressColumns));
                }).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        private async Task GenerateAsync(bool calibration)
        {
            bool envelope = _kind == 1;
            string title = calibration ? "邮寄校准样张" : envelope ? "信封文档" : "标签文档";
            await RunAsync(calibration ? "正在排版校准样张…" : "正在检查地址及分页…", async request =>
            {
                var offset = new WordMailingOffset(Points(OffsetX, "横向补偿"), Points(OffsetY, "纵向补偿"));
                double inset = Points(Inset, "地址留边");
                double font = Number(FontSize, "字号", "磅");
                var labels = envelope ? null : new WordLabelOptions(ReadLabels(), calibration ? 1 : Integer(First, "起始标签"), offset, inset, font);
                var envelopes = envelope ? new WordEnvelopeOptions(ReadEnvelopes(), offset, inset, font) : null;
                var source = _input == 2 && !calibration ? _source : null;
                var columns = Columns.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                string address = Address, sender = Sender;
                int count = labels is not null && !calibration && _input == 0 ? Integer(Copies, "重复份数") : 0;
                int input = _input;
                var result = await Task.Run(() =>
                {
                    if (calibration)
                        return labels is not null ? WordSdk.CreateLabelCalibration(labels, request.Token) :
                            WordSdk.CreateEnvelopes([new("+ 收件位置")], "+ 寄件位置", envelopes!, request.Token);
                    if (labels is not null && input == 0)
                        return WordSdk.CreateRepeatedAddressLabels(address, count, labels, request.Token);
                    IReadOnlyList<WordMailingAddress> addresses = source is not null
                        ? WordSdk.GetMailingAddresses(source, columns, request.Token)
                        : input == 1 ? SplitAddresses(address) : [new(address)];
                    return labels is not null ? WordSdk.CreateAddressLabels(addresses, labels, request.Token) :
                        WordSdk.CreateEnvelopes(addresses, sender, envelopes!, request.Token);
                }, request.Token).ConfigureAwait(false);
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    Status = $"已排版 {result.PageCount} 页";
                    _owner.OpenMailingDocument(result.Document, title);
                }).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        private async Task RunAsync(string message, Func<LatestUiRequest.Request, Task> action)
        {
            using var request = _requests.Begin();
            if (request is null) return;
            _busy = true;
            Status = message;
            Requery();
            try { await action(request).ConfigureAwait(false); }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
            catch (Exception error) { await UiState.PublishAsync(_owner.Dispatcher, request, () => Status = error.Message).ConfigureAwait(false); }
            finally
            {
                await UiState.PublishAsync(_owner.Dispatcher, request, () => { _busy = false; Requery(); }).ConfigureAwait(false);
            }
        }

        private WordLabelStock ReadLabels() => _stock switch
        {
            0 => WordLabelStock.Avery5160,
            1 => WordLabelStock.FourBySix,
            _ => new(_labels[0].Points, _labels[1].Points, _labels[2].Integer, _labels[3].Integer,
                _labels[4].Points, _labels[5].Points, _labels[6].Points, _labels[7].Points, _labels[8].Points, _labels[9].Points)
        };

        private WordEnvelopeStock ReadEnvelopes() => _stock switch
        {
            0 => WordEnvelopeStock.NumberTen,
            1 => WordEnvelopeStock.Dl,
            _ => new(_envelopes[0].Points, _envelopes[1].Points,
                new(_envelopes[2].Points, _envelopes[3].Points, _envelopes[4].Points, _envelopes[5].Points),
                new(_envelopes[6].Points, _envelopes[7].Points, _envelopes[8].Points, _envelopes[9].Points))
        };

        private static List<WordMailingAddress> SplitAddresses(string text)
        {
            var addresses = new List<WordMailingAddress>();
            var lines = new List<string>();
            foreach (string line in text.ReplaceLineEndings("\n").Split('\n'))
            {
                if (!string.IsNullOrWhiteSpace(line)) lines.Add(line);
                else AddAddress();
            }
            AddAddress();
            return addresses;

            void AddAddress()
            {
                if (lines.Count == 0) return;
                addresses.Add(new(string.Join("\n", lines)));
                lines.Clear();
            }
        }

        internal static int Integer(string value, string name) =>
            int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result)
                ? result : throw new InvalidDataException($"{name}请输入整数。");

        internal static double Points(string value, string name) => WordSdk.MailingPoints(Number(value, name, "毫米"));

        private static double Number(string value, string name, string unit)
        {
            if ((double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out double result) ||
                double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result)) && double.IsFinite(result))
                return result;
            throw new InvalidDataException($"{name}请输入以{unit}为单位的数值。");
        }
    }

    private sealed class MailingField(string title, string value) : Bindable
    {
        private string _value = value;
        public string Title { get; } = title;
        public string Value { get => _value; set => Set(ref _value, value ?? ""); }
        internal double Points => MailingTools.Points(Value, Title);
        internal int Integer => MailingTools.Integer(Value, Title);
    }
}
