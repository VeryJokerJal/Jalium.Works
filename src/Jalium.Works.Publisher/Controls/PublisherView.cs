using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Media.Imaging;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Publisher;

public sealed partial class PublisherWorkspace
{
    private sealed partial class View : Bindable, IDisposable
    {
        private readonly PublisherWorkspace _owner;
        private readonly LatestUiRequest _preview = new();
        private bool _attached, _syncing, _compact, _editing, _rendering;
        private int _page, _issue, _lastBatch = 1;
        private string _message = "";
        private double _panelWidth = 338, _paperWidth, _paperHeight;
        private PublicationTemplate _template = PublisherSdk.CreateTemplate(PublicationKind.Flyer);
        internal PublicationDraft Draft { get; private set; } = PublicationDraft.Create(PublicationKind.Flyer);
        internal PublicationProof? Proof { get; private set; }
        internal PublicationDraft? Pending { get; private set; }
        internal bool Dirty { get; private set; }
        internal bool Busy { get; private set; }

        internal View(PublisherWorkspace owner)
        {
            _owner = owner;
            Previous = new(() => ShowPage(_page - 1), () => CanBrowse && _page > 0);
            Next = new(() => ShowPage(_page + 1), () => CanBrowse && _page + 1 < Proof!.Pages.Length);
            BackRecord = new(() => ShowPage(_page - _template.Pages.Length),
                () => CanBrowse && _page >= _template.Pages.Length);
            ForwardRecord = new(() => ShowPage(_page + _template.Pages.Length),
                () => CanBrowse && _page + _template.Pages.Length < Proof!.Pages.Length);
            Pane = new(SwitchPane);
            CycleIssue = new(ShowIssue, () => CanBrowse && Proof!.Issues.Length > 0);
            Single = new(() => ModeIndex = 0, () => Editable);
            Batch = new(() => ModeIndex = _lastBatch, () => Editable);
            Accept = new(() => { if (Pending is { } replacement) Replace(replacement); }, () => Pending is not null);
            Cancel = new(KeepDraft, () => Pending is not null);
            Open = new(() => _ = OpenAsync(), () => Editable && _owner.OpenDraft is not null);
            Save = new(() => _ = SaveAsync(), () => Editable && _owner.SaveDraft is not null);
            Export = new(() => _ = ExportAsync(), () => CanExport && _owner.ExportPdf is not null);
            Create = new(CreateEditable, () => CanExport && _owner.CreateCopy is not null);
            Import = new(() => _ = ImportAsync(), () => Editable && _owner.OpenMigration is not null);
            Leave = new(() => Review(null), () => Reviewing);
            Inspect = new(() => CheckPane(!_checking), () => Reviewing);
            Report = new(() => _ = SaveReviewAsync(false), () => Reviewing && _owner.SaveMigrationReport is not null);
            Convert = new(ConvertFile, () => CanConvert && _owner.CreateMigrationCopy is not null);
            PrintCopy = new(() => _ = SaveReviewAsync(true), () => CanConvert && _owner.ExportMigrationPdf is not null);
            Compare = new(SwitchComparison, () => Reviewing && CanCompare);
            PrevSheet = new(() => Locate(_reviewPage - 1), () => Reviewing && !_original && _detail is null && _reviewPage > 1);
            NextSheet = new(() => Locate(_reviewPage + 1), () => Reviewing && !_original && _detail is null && _reviewPage < Migration!.PageCount);
            PrevGroup = new(() => MoveGroup(-ItemsPerGroup), () => Reviewing && _reportStart > 0);
            NextGroup = new(() => MoveGroup(ItemsPerGroup),
                () => Reviewing && _reportStart + ItemsPerGroup < Entries.Length);
            FillFields();
        }

        private bool CanBrowse => Editable && !_rendering && Proof is not null;
        private bool CanExport => CanBrowse && Proof!.CanExport;
        public bool Editable => !Busy && Pending is null && Migration is null;
        public WorksCommand Previous { get; }
        public WorksCommand Next { get; }
        public WorksCommand BackRecord { get; }
        public WorksCommand ForwardRecord { get; }
        public WorksCommand Pane { get; }
        public WorksCommand CycleIssue { get; }
        public WorksCommand Single { get; }
        public WorksCommand Batch { get; }
        public WorksCommand Accept { get; }
        public WorksCommand Cancel { get; }
        public WorksCommand Open { get; }
        public WorksCommand Save { get; }
        public WorksCommand Export { get; }
        public WorksCommand Create { get; }
        public Field[] Fields { get; private set; } = [];
        public string[] Templates { get; } = ["宣传页   ·   海岸展讯", "四页册   ·   沿岸导览", "名片   ·   潮间设计", "标签   ·   山间茶签", "信封   ·   展览邀请"];
        public string[] Formats { get; } = ["制表符  ·  从表格粘贴", "逗号  ·  CSV"];
        public BitmapImage? Preview { get; private set; }
        public double PaperWidth => _paperWidth;
        public double PaperHeight => _paperHeight;
        public double PanelWidth => _panelWidth;
        public string SizeLabel => $"{_template.Width:0.#} × {_template.Height:0.#} mm    /    出血 {_template.Bleed:0.#} mm";
        public string Section => _template.Pages.Length > 1 && Preview is not null && Proof is { } proof && _page < proof.Pages.Length
            ? $"{_template.Name}   ·   {proof.Pages[_page].Name}" : _template.Name;
        public string Position => Proof is { } proof ? $"{_page + 1}  /  {proof.Pages.Length}" : "—";
        public string RecordLabel => Proof is { } proof && _page < proof.Pages.Length
            ? $"第 {proof.Pages[_page].RecordNumber} 份" : "名单";
        public string Status => Busy ? "正在处理文件…" : _rendering ? "正在排版…" : Dirty ? "草稿有修改" : "出版工作区";
        public string PaneLabel => _editing ? "预览" : "内容";
        public string Question => Pending is { } pending
            ? $"当前草稿尚未保存。放弃更改并切换到「{PublisherSdk.CreateTemplate(pending.Kind).Name}」？" : "";
        public string Header => "首行字段顺序可调整\n" + string.Join("、", _template.Fields.Select(item => item.Name));
        public bool IsSingle => Draft.Mode == PublicationDataMode.Single;
        public bool IsBatch => !IsSingle;
        public Visibility FieldsVisibility => UiState.Visible(IsSingle);
        public Visibility ListVisibility => UiState.Visible(IsBatch);
        public Visibility PendingVisibility => UiState.Visible(Pending is not null);
        public Visibility StudioVisibility => UiState.Visible(!_compact || !_editing);
        public Visibility InspectorVisibility => UiState.Visible(!_compact || _editing);
        public Visibility CompactVisibility => UiState.Visible(_compact);
        public Visibility WideVisibility => UiState.Visible(!_compact);
        public Visibility RecordVisibility => UiState.Visible(IsBatch && Proof is { } p && p.Pages.Length > _template.Pages.Length);
        public Visibility PaperVisibility => UiState.Visible(Preview is not null);
        public Visibility EmptyVisibility => UiState.Visible(Preview is null);
        public string EmptyHint => _rendering ? "正在排版…" : IsBatch ? "请在内容面板中核对名单" : "请在内容面板中核对字段";
        public Visibility MessageVisibility => UiState.Visible(Message.Length != 0);
        public Visibility IssueVisibility => UiState.Visible(Proof?.Issues.Length > 0 && !_rendering);
        public string Message => _message;
        public string IssueLabel => Proof is { Issues.IsEmpty: false } proof ? $"{_issue + 1} / {proof.Issues.Length}" : "";
        public string ActionLabel => _compact ? "创建副本" : "创建可编辑副本";

        public int TemplateIndex
        {
            get => PublisherSdk.BuiltIns.IndexOf(Draft.Kind);
            set
            {
                if (_syncing || !Editable || value == TemplateIndex || (uint)value >= (uint)Templates.Length) return;
                Offer(PublicationDraft.Create(PublisherSdk.BuiltIns[value]));
            }
        }

        private int ModeIndex
        {
            get => (int)Draft.Mode;
            set
            {
                if (_syncing || !Editable || value == ModeIndex || value is < 0 or > 2) return;
                Draft = Draft with { Mode = (PublicationDataMode)value };
                if (value != 0) _lastBatch = value;
                NotifyMode();
                _page = 0;
                Changed();
                if (IsBatch) _owner.FocusPart("PART_MailingList");
            }
        }

        public int DelimiterIndex
        {
            get => Math.Max(0, ModeIndex - 1);
            set { if (IsBatch && value is 0 or 1) ModeIndex = value + 1; }
        }

        public string MailingList
        {
            get => Draft.List;
            set
            {
                if (_syncing || !Editable || Draft.List == value) return;
                Draft = Draft with { List = value ?? "" };
                Changed();
            }
        }

        public bool CropMarks
        {
            get => Draft.CropMarks;
            set
            {
                if (_syncing || !Editable || value == CropMarks) return;
                Draft = Draft with { CropMarks = value };
                Changed();
            }
        }

        internal void Attach()
        {
            if (!_attached) { _attached = true; Refresh(); }
            UpdateCommands();
            Fit();
        }

        internal void Resize(double width)
        {
            if (!double.IsFinite(width)) return;
            bool compact = width < 740;
            Set(ref _panelWidth, compact ? Math.Max(0, width) : Math.Clamp(width * .32, 308, 372), nameof(PanelWidth));
            if (_compact == compact) return;
            _compact = compact;
            RefreshReview();
            Notify(nameof(CompactVisibility)); Notify(nameof(WideVisibility)); Notify(nameof(ActionLabel));
            NotifyPane();
        }

        internal void Fit()
        {
            if (_owner._stage is not { ActualWidth: > 0, ActualHeight: > 0 } stage) return;
            double width = _template.Width + 2 * _template.Bleed, height = _template.Height + 2 * _template.Bleed;
            double scale = Math.Max(0, Math.Min((stage.ActualWidth - 4) / width, (stage.ActualHeight - 4) / height));
            Set(ref _paperWidth, Math.Floor(scale * width), nameof(PaperWidth));
            Set(ref _paperHeight, Math.Floor(scale * height), nameof(PaperHeight));
        }

        private void NotifyPane()
        {
            Notify(nameof(PaneLabel)); Notify(nameof(StudioVisibility)); Notify(nameof(InspectorVisibility));
        }

        internal void SwitchPane()
        {
            _editing = !_editing;
            NotifyPane();
            _owner.FocusPart(_editing ? IsBatch ? "PART_MailingList" : "PART_Template" : "PART_Position");
            Fit();
        }

        private void NotifyMode()
        {
            Notify(nameof(DelimiterIndex)); Notify(nameof(IsSingle)); Notify(nameof(IsBatch));
            Notify(nameof(FieldsVisibility)); Notify(nameof(ListVisibility)); Notify(nameof(Header));
            Notify(nameof(RecordVisibility));
        }

        private void FillFields()
        {
            Fields = [.. _template.Fields.Select(field => new Field(field.Name, Draft.Single.Values[field.Name], UpdateField))];
            Notify(nameof(Fields));
        }

        private void UpdateField(Field field)
        {
            if (_syncing || !Editable || !Fields.Contains(field) || Draft.Single.Values[field.Label] == field.Value) return;
            Draft = Draft with { Single = new(Draft.Single.Values.SetItem(field.Label, field.Value)) };
            Changed();
        }

        private void Changed()
        {
            Dirty = true;
            _issue = 0;
            Refresh(debounce: true);
        }

        internal void Offer(PublicationDraft draft)
        {
            if (Dirty)
            {
                Pending = draft;
                Notify(nameof(TemplateIndex));
                NotifyPending();
                _owner.FocusPart("PART_Keep");
            }
            else Replace(draft);
        }

        private void KeepDraft()
        {
            Pending = null;
            NotifyPending();
            Notify(nameof(TemplateIndex));
            _owner.FocusPart("PART_Template");
        }

        private void NotifyPending()
        {
            Notify(nameof(PendingVisibility)); Notify(nameof(Question));
            Accept.Requery(); Cancel.Requery(); UpdateCommands();
        }

        private void Replace(PublicationDraft draft)
        {
            _syncing = true;
            try
            {
                Pending = null;
                Dirty = false;
                Draft = draft;
                _template = draft.Check();
                _lastBatch = IsBatch ? ModeIndex : 1;
                _page = _issue = 0;
                SwapBitmap(null);
                FillFields();
                Notify(nameof(TemplateIndex)); Notify(nameof(SizeLabel)); Notify(nameof(CropMarks)); Notify(nameof(MailingList));
                NotifyMode();
                NotifyPending();
            }
            finally { _syncing = false; }
            (_owner.GetTemplateChild("PART_InspectorScroll") as ScrollViewer)?.ScrollToVerticalOffset(0);
            _owner.FocusPart("PART_Template");
            Fit();
            Refresh();
        }

        private void UpdateCommands()
        {
            Notify(nameof(Status)); Notify(nameof(Editable)); Notify(nameof(Section));
            Notify(nameof(PaperVisibility)); Notify(nameof(EmptyVisibility)); Notify(nameof(EmptyHint));
            Notify(nameof(Position)); Notify(nameof(RecordLabel)); Notify(nameof(RecordVisibility));
            Notify(nameof(IssueVisibility)); Notify(nameof(IssueLabel));
            Previous.Requery(); Next.Requery(); BackRecord.Requery(); ForwardRecord.Requery();
            Single.Requery(); Batch.Requery(); Open.Requery(); Save.Requery(); Export.Requery();
            Create.Requery(); CycleIssue.Requery();
            RefreshReview();
        }

        private void MessageFor(string message)
        {
            Set(ref _message, message, nameof(Message));
            Notify(nameof(MessageVisibility));
        }

        private void ShowPage(int index)
        {
            if (Proof is not { } proof || index < 0 || index >= proof.Pages.Length) return;
            _page = index;
            Refresh(reuse: proof);
        }

        private void ShowIssue()
        {
            if (Proof is not { Issues.IsEmpty: false } proof) return;
            int Locate(PublicationIssue entry) => entry.PageNumber ??
                1 + (entry.RecordNumber.GetValueOrDefault(1) - 1) * _template.Pages.Length;
            var issue = proof.Issues[_issue];
            if (Message == issue.Message && Locate(issue) == _page + 1 && !(_compact && _editing))
            {
                _issue = (_issue + 1) % proof.Issues.Length;
                issue = proof.Issues[_issue];
            }
            int page = Locate(issue);
            Notify(nameof(IssueLabel));
            MessageFor(issue.Message);
            if (_compact && _editing) SwitchPane();
            if (page != _page + 1) ShowPage(page - 1);
        }

        public void Dispose()
        {
            _preview.Dispose();
            _reviewRequest.Dispose();
            SwapReview(null);
            SwapBitmap(null);
        }
    }
}
