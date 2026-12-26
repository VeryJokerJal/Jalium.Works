using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private TextBox? _commentDraft;
    private ListBox? _commentMessages;

    private sealed class CommentTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private readonly List<WorksheetCommentMention> _mentions = [];
        private readonly Dictionary<Guid, WorksheetCommentPerson> _draftPeople = [];
        private ImmutableDictionary<Guid, WorksheetCommentPerson> _people = ImmutableDictionary<Guid, WorksheetCommentPerson>.Empty;
        private ImmutableDictionary<CellAddress, WorksheetCommentThread>? _sheetThreads;
        private ImmutableArray<CellAddress> _anchors = [];
        private ImmutableArray<CommentMessageRow> _messages = [];
        private WorksheetCommentThread? _thread;
        private ExcelCommentConversionPreview? _preview;
        private Guid _sheetId;
        private CellAddress _cell;
        private long _revision;
        private bool _open, _stale, _hasNote, _composing;
        private string _sheet = "", _author = "", _draft = "", _mentionName = "", _status = "";

        internal CommentTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(TogglePanel, () => owner.ActiveSheet is not null && owner._grid is not null);
            Previous = new(() => Navigate(-1), () => CanNavigate);
            Next = new(() => Navigate(1), () => CanNavigate);
            StartReply = new(BeginReply, () => CanStartReply);
            InsertMention = new(AddMention, () => CanCompose && !string.IsNullOrWhiteSpace(MentionName));
            Submit = new(Post, () => CanCompose && !string.IsNullOrWhiteSpace(Author) && !string.IsNullOrWhiteSpace(Draft));
            Discard = new(DiscardDraft, () => CanDiscard);
            ToggleResolved = new(ChangeStatus, () => CanManage);
            PreviewConversion = new(ShowConversion, () => CanManage);
            CancelConversion = new(() => SetPreview(null));
            ConfirmConversion = new(ConvertToNote, () => CanWrite && _preview?.Note is not null);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand Previous { get; }
        public WorksCommand Next { get; }
        public WorksCommand StartReply { get; }
        public WorksCommand InsertMention { get; }
        public WorksCommand Submit { get; }
        public WorksCommand Discard { get; }
        public WorksCommand ToggleResolved { get; }
        public WorksCommand PreviewConversion { get; }
        public WorksCommand CancelConversion { get; }
        public WorksCommand ConfirmConversion { get; }
        public bool IsOpen
        {
            get => _open;
            private set { if (Set(ref _open, value)) Notify(nameof(Visibility)); }
        }

        public string Author
        {
            get => _author;
            set { if (Set(ref _author, value)) Submit.Requery(); }
        }

        public string Draft
        {
            get => _draft;
            set
            {
                if (_draft == value) return;
                RebaseMentions(value);
                _draft = value;
                Notify();
                SetStatus("");
                RefreshCommands();
            }
        }

        public string MentionName
        {
            get => _mentionName;
            set { if (Set(ref _mentionName, value)) InsertMention.Requery(); }
        }

        public string Status => _status;
        public string Address => _cell.ToString();
        public string SheetName => _sheet;
        public ImmutableArray<CommentMessageRow> Messages => _messages;
        public string ThreadStatus => _thread is null ? "" : _thread.IsResolved ? "已解决" : "待解决";
        public string ResolveLabel => _thread?.IsResolved == true ? "重新打开" : "解决";
        public string SubmitLabel => _thread is null ? "发布批注" : "发送回复";
        public string EmptyLabel => _hasNote ? "此单元格已有备注" : "此单元格暂无批注";
        public string ConversionText => _preview?.Note?.Text ?? "";
        public string ConversionLosses => _preview is null ? "" :
            string.Join("\n", _preview.Losses.Append(_preview.BlockedReason).OfType<string>());
        public string AnchorCount
        {
            get
            {
                int index = _anchors.BinarySearch(_cell);
                return index >= 0 ? $"{index + 1} / {_anchors.Length}" : $"{_anchors.Length} 个位置";
            }
        }

        public bool IsReadOnly => !CanCompose;
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility NavigationVisibility => UiState.Visible(!_anchors.IsEmpty && _preview is null);
        public Visibility ThreadVisibility => UiState.Visible(_thread is not null && _preview is null);
        public Visibility ManageVisibility => UiState.Visible(_owner.CanEdit);
        public Visibility EmptyVisibility => UiState.Visible(_thread is null && _preview is null);
        public Visibility ReplyActionVisibility => UiState.Visible(CanStartReply);
        public Visibility ComposerVisibility => UiState.Visible(CanCompose || HasDraft);
        public Visibility DiscardVisibility => UiState.Visible(CanDiscard);
        public Visibility StatusVisibility => UiState.Visible(_status.Length > 0);
        public Visibility ConversionVisibility => UiState.Visible(_preview is not null);

        private bool HasDraft => Draft.Length > 0;
        private bool CanWrite => !_stale && !_hasNote && !_owner.HasSheetGroup && _owner.CanEdit && _owner.ActiveSheet is { Protection: null } sheet &&
            sheet.Id == _sheetId && _cell.IsValid;
        private bool CanReply => CanWrite && _preview is null && _thread is { IsResolved: false };
        private bool CanStartReply => !_composing && CanReply;
        private bool CanCompose => _composing && CanWrite && _preview is null && _thread?.IsResolved != true;
        private bool CanDiscard => HasDraft || _stale || _composing && _thread is not null;
        private bool CanManage => CanWrite && !HasDraft && _preview is null && _thread is not null;
        private bool CanNavigate => !HasDraft && _preview is null && !_anchors.IsEmpty && _owner._grid is not null;

        internal void Close() => IsOpen = false;

        internal void Reset()
        {
            Close();
            _sheetThreads = null;
            _people = ImmutableDictionary<Guid, WorksheetCommentPerson>.Empty;
            _anchors = [];
            _sheetId = Guid.Empty;
            _thread = null;
            _messages = [];
            _preview = null;
            _stale = _hasNote = _composing = false;
            Author = "";
            ClearDraft();
            SetStatus("");
        }

        internal void Refresh(Worksheet sheet, CellAddress selected)
        {
            if (_owner.Session is not { } session || _owner._workbook is not { } book) return;
            if (!IsOpen) { Toggle.Requery(); return; }
            if (_sheetThreads != sheet.CommentThreads)
            {
                _sheetThreads = sheet.CommentThreads;
                _anchors = [.. sheet.CommentThreads.Keys.Order()];
            }
            var revision = session.Snapshot.Revision;
            if (HasDraft)
            {
                bool current = TargetMatches(sheet, revision);
                if (_sheetId != sheet.Id)
                    SetStatus("草稿属于当前显示的批注位置。切回对应工作表即可继续编辑。");
                else if (!current)
                    SetStatus("原批注位置已更新。请放弃草稿后重新选择位置。");
                else if (_stale)
                    SetStatus("");
                _stale = !current;
            }
            else if (_sheetId != sheet.Id || _sheet != sheet.Name || _cell != selected || _thread != sheet.CommentThreads.GetValueOrDefault(selected) ||
                     _hasNote != sheet.Notes.ContainsKey(selected) || _people != book.CommentPeople)
                Load(sheet, selected, book.CommentPeople, revision);
            else if (_preview is not null && _preview.Revision != revision)
            {
                SetPreview(null);
                SetStatus("工作簿已更新，请重新预览转换。");
            }
            if (!HasDraft) _revision = revision;
            RefreshCommands();
        }

        internal void RefreshCommands()
        {
            Toggle.Requery();
            Previous.Requery();
            Next.Requery();
            StartReply.Requery();
            InsertMention.Requery();
            Submit.Requery();
            Discard.Requery();
            ToggleResolved.Requery();
            PreviewConversion.Requery();
            ConfirmConversion.Requery();
            Notify(nameof(IsReadOnly));
            Notify(nameof(AnchorCount));
            Notify(nameof(NavigationVisibility));
            Notify(nameof(ThreadVisibility));
            Notify(nameof(ManageVisibility));
            Notify(nameof(EmptyVisibility));
            Notify(nameof(ReplyActionVisibility));
            Notify(nameof(ComposerVisibility));
            Notify(nameof(ConversionVisibility));
            Notify(nameof(DiscardVisibility));
        }

        private void TogglePanel()
        {
            if (IsOpen) { Close(); return; }
            OpenPanel();
        }

        private void OpenPanel()
        {
            _owner.CommitPendingInput();
            var tools = _owner._tools;
            tools.SortOpen = false;
            tools.Names.Close();
            tools.Validation.Close();
            tools.Conditions.Close();
            tools.Filters.Close();
            tools.Tables.Close();
            tools.Pivots.Close();
            tools.Print.Close();
            tools.Protection.Close();
            tools.Cleanup.Close();
            tools.Charts.Close();
            tools.Notes.Close();
            tools.Audit.Close();
            tools.Outline.Close();
            tools.GoalSeek.Close();
            tools.ArrayFormulas.Close();
            tools.Sparklines.Close();
            IsOpen = true;
            if (_owner.ActiveSheet is { } sheet && _owner._grid is { } grid)
                Refresh(sheet, grid.Anchor);
        }

        internal bool CanReveal(Guid sheetId, CellAddress address) => !HasDraft || (_sheetId == sheetId && _cell == address);

        internal bool Reveal(CellAddress address, ExcelCommentSearchLocation location, long revision)
        {
            if (_owner.Session is not { } session || session.Snapshot.Revision != revision ||
                _owner.ActiveSheet is not { } sheet || sheet.CommentThreads.GetValueOrDefault(address)?.Id != location.ThreadId) return false;
            if (!IsOpen) OpenPanel();
            if (session.Snapshot.Revision != revision) return false;
            RevealAnchor(sheet, address);
            if (_preview is not null) SetPreview(null);
            if (_owner._commentMessages is not { } list ||
                _messages.FirstOrDefault(row => row.MessageId == location.MessageId) is not { } message) return false;
            list.SelectedItem = message;
            _ = _owner.Dispatcher.BeginInvoke(() =>
            {
                if (!list.IsVisible || !ReferenceEquals(list.SelectedItem, message) ||
                    !ReferenceEquals(_owner.Session, session) || session.Snapshot.Revision != revision) return;
                // Opening the pane reduces the grid width. Reveal the anchor in the final viewport.
                _owner.UpdateLayout();
                if (_owner.ActiveSheet?.Id == sheet.Id && _owner._grid is { } grid && grid.Anchor == address)
                    grid.ScrollSelectionCellIntoView(address);
                list.ScrollIntoView(message);
            });
            return true;
        }

        private void Load(Worksheet sheet, CellAddress cell, ImmutableDictionary<Guid, WorksheetCommentPerson> people, long revision)
        {
            _sheetId = sheet.Id;
            _sheet = sheet.Name;
            _cell = cell;
            _revision = revision;
            _thread = sheet.CommentThreads.GetValueOrDefault(cell);
            _people = people;
            _hasNote = sheet.Notes.ContainsKey(cell);
            _stale = false;
            _composing = _thread is null;
            _messages = _thread is null ? [] : ProjectMessages(_thread, people);
            SetStatus("");
            SetPreview(null);
            Notify(nameof(Address));
            Notify(nameof(SheetName));
            Notify(nameof(Messages));
            Notify(nameof(ThreadStatus));
            Notify(nameof(ResolveLabel));
            Notify(nameof(SubmitLabel));
            Notify(nameof(EmptyLabel));
        }

        private void Navigate(int direction)
        {
            if (_owner.ActiveSheet is not { } sheet) return;
            int index = _anchors.BinarySearch(_cell);
            index = index >= 0 ? index + direction : direction > 0 ? ~index : ~index - 1;
            RevealAnchor(sheet, _anchors[(index + _anchors.Length) % _anchors.Length]);
        }

        private void RevealAnchor(Worksheet sheet, CellAddress address)
        {
            if (_owner._grid is not { } grid || _owner.Session is not { } session) return;
            grid.Select(address, address, scroll: true);
            if (_sheetId == sheet.Id && _cell == address) return;
            if (session.Snapshot is { Document: WorkbookDocument book } snapshot)
            {
                var current = book.Sheets.First(item => item.Id == sheet.Id);
                Load(current, address, book.CommentPeople, snapshot.Revision);
                if (grid.Anchor != address) SetStatus("此批注的锚点所在行列已隐藏，或位于合并区域。");
                RefreshCommands();
            }
        }

        private bool TargetMatches(Worksheet sheet, long revision) =>
            sheet.Id == _sheetId && sheet.CommentThreads.GetValueOrDefault(_cell) == _thread &&
            (_thread is not null || revision == _revision && !sheet.Notes.ContainsKey(_cell));

        private void SetStatus(string value)
        {
            if (!Set(ref _status, value, nameof(Status))) return;
            Notify(nameof(StatusVisibility));
        }

        private void ClearDraft()
        {
            _mentions.Clear();
            _draftPeople.Clear();
            Draft = "";
            MentionName = "";
        }

        private void DiscardDraft()
        {
            ClearDraft();
            if (_owner.ActiveSheet is { } sheet && _owner._grid is { } grid &&
                _owner.Session?.Snapshot is { Document: WorkbookDocument book } snapshot)
            {
                Load(sheet, grid.Anchor, book.CommentPeople, snapshot.Revision);
                RefreshCommands();
            }
        }

        private void BeginReply()
        {
            _composing = true;
            RefreshCommands();
            _owner._commentDraft?.Focus();
        }

        private void AddMention()
        {
            var name = MentionName.Trim().TrimStart('@').TrimStart();
            var matches = _people.Values.Concat(_draftPeople.Values)
                .Where(person => string.Equals(person.DisplayName, name, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(person.UserId, name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (matches.Length > 1)
            {
                SetStatus("存在同名参与者，请使用参与者标识。");
                return;
            }
            var person = matches.FirstOrDefault() ?? (string.Equals(Author.Trim(), name, StringComparison.OrdinalIgnoreCase)
                ? LocalPerson(name) : new WorksheetCommentPerson(Guid.NewGuid(), name, ProviderId: "PeoplePicker"));
            if (!WorksheetCommentRules.IsValidPerson(person))
            {
                SetStatus("请输入有效的参与者名称。");
                return;
            }
            string space = Draft.Length == 0 || char.IsWhiteSpace(Draft[^1]) ? "" : " ";
            string token = "@" + person.DisplayName;
            int start = Draft.Length + space.Length;
            if (start + token.Length + 1 > WorksheetCommentRules.MaximumTextLength)
            {
                SetStatus("正文已达到批注容量。");
                return;
            }
            Draft += space + token + " ";
            if (!_people.ContainsKey(person.Id)) _draftPeople[person.Id] = person;
            _mentions.Add(new(Guid.NewGuid(), person.Id, start, token.Length));
            MentionName = "";
            if (_owner._commentDraft is { } editor)
            {
                editor.Focus();
                editor.CaretIndex = Draft.Length;
            }
        }

        private void RebaseMentions(string replacement)
        {
            if (_mentions.Count == 0) return;
            int prefix = 0, previousEnd = _draft.Length, nextEnd = replacement.Length;
            while (prefix < Math.Min(previousEnd, nextEnd) && _draft[prefix] == replacement[prefix]) prefix++;
            while (previousEnd > prefix && nextEnd > prefix && _draft[previousEnd - 1] == replacement[nextEnd - 1])
            {
                previousEnd--;
                nextEnd--;
            }
            for (int index = _mentions.Count - 1; index >= 0; index--)
            {
                var mention = _mentions[index];
                if (mention.StartIndex >= previousEnd) _mentions[index] = mention with { StartIndex = mention.StartIndex + nextEnd - previousEnd };
                else if (mention.StartIndex + mention.Length > prefix) _mentions.RemoveAt(index);
            }
            foreach (var id in _draftPeople.Keys.Where(id => !_mentions.Any(mention => mention.PersonId == id)).ToArray())
                _draftPeople.Remove(id);
        }

        private void Post()
        {
            if (!TryReadTarget(out var session, out var snapshot, out var book)) return;
            string name = Author.Trim();
            var person = book.CommentPeople.Values.Concat(_draftPeople.Values)
                .FirstOrDefault(item => (item.ProviderId is null && string.IsNullOrEmpty(item.UserId) ||
                    item.ProviderId == "None" && (item.UserId is null || item.UserId == item.DisplayName)) &&
                    string.Equals(item.DisplayName, name, StringComparison.OrdinalIgnoreCase)) ?? LocalPerson(name);
            if (!WorksheetCommentRules.IsValidPerson(person) || !WorksheetNotes.IsXmlText(Draft))
            {
                SetStatus("作者或正文包含无效字符。");
                return;
            }

            var message = new WorksheetCommentMessage(Guid.NewGuid(), person.Id, Draft, DateTimeOffset.UtcNow, _thread?.Id)
            {
                Mentions = [.. _mentions]
            };
            var thread = _thread is null ? new(message) : _thread with { Replies = _thread.Replies.Add(message) };
            var newPeople = _draftPeople.Values.Concat([person]).Where(item => !book.CommentPeople.ContainsKey(item.Id)).DistinctBy(item => item.Id);
            string feedback = _thread is null ? "已发布批注" : "已发送回复";
            if (Apply(session, snapshot, new SetWorksheetCommentThread(_sheetId, _cell, thread, [.. newPeople])))
            {
                var address = _cell;
                ClearDraft();
                _owner._grid?.Select(address, address, scroll: true);
                ReloadTarget(session, address);
                if (!_messages.IsEmpty) _owner._commentMessages?.ScrollIntoView(_messages[^1]);
                SetStatus(feedback);
            }
        }

        private void ChangeStatus()
        {
            if (_thread is not { } thread || !TryReadTarget(out var session, out var snapshot, out _)) return;
            var address = _cell;
            var updated = thread with { Root = thread.Root with { Resolved = !thread.IsResolved } };
            if (Apply(session, snapshot, new SetWorksheetCommentThread(_sheetId, address, updated)))
                ReloadTarget(session, address);
        }

        private void ShowConversion()
        {
            if (TryReadTarget(out _, out var snapshot, out _))
                SetPreview(ExcelSdk.PreviewCommentAsNote(snapshot, _sheetId, _cell));
        }

        private void SetPreview(ExcelCommentConversionPreview? preview)
        {
            _preview = preview;
            Notify(nameof(ConversionText));
            Notify(nameof(ConversionLosses));
            RefreshCommands();
        }

        private void ConvertToNote()
        {
            if (_preview is not { } preview || !TryReadTarget(out var session, out var snapshot, out _)) return;
            if (snapshot.Revision != preview.Revision)
            {
                SetPreview(null);
                SetStatus("工作簿已更新，请重新预览转换。");
                return;
            }
            if (!Apply(session, snapshot, new EditBatch(preview.Confirm(acknowledgeLoss: true)))) return;
            SetPreview(null);
            Close();
            _owner._tools.Notes.Toggle.Execute(null);
        }

        private bool TryReadTarget(out DocumentSession session, out DocumentSnapshot snapshot, out WorkbookDocument book)
        {
            session = _owner.Session!;
            snapshot = session.Snapshot;
            book = (WorkbookDocument)snapshot.Document;
            if (book.Sheets.FirstOrDefault(sheet => sheet.Id == _sheetId) is { } current && TargetMatches(current, snapshot.Revision))
                return true;
            _stale = true;
            SetStatus("原批注位置已更新，请重新选择位置。");
            RefreshCommands();
            return false;
        }

        private bool Apply(DocumentSession session, DocumentSnapshot snapshot, DocumentEdit edit)
        {
            if (!_owner.RequireSingleWorksheet()) return false;
            try { return session.Execute(EditCommand.Create(snapshot, edit, "Desktop")).Changed; }
            catch (Exception error) when (error is InvalidDataException or InvalidOperationException or ArgumentException)
            {
                SetStatus(error.Message);
                return false;
            }
        }

        private void ReloadTarget(DocumentSession session, CellAddress address)
        {
            if (session.Snapshot is { Document: WorkbookDocument book } snapshot &&
                book.Sheets.FirstOrDefault(sheet => sheet.Id == _sheetId) is { } current)
                Load(current, address, book.CommentPeople, snapshot.Revision);
        }

        private static WorksheetCommentPerson LocalPerson(string name) => new(Guid.NewGuid(), name, UserId: name, ProviderId: "None");

        private static ImmutableArray<CommentMessageRow> ProjectMessages(WorksheetCommentThread thread,
            ImmutableDictionary<Guid, WorksheetCommentPerson> people)
        {
            var authors = new Dictionary<Guid, string>();
            var rows = ImmutableArray.CreateBuilder<CommentMessageRow>(thread.Replies.Length + 1);
            foreach (var message in thread.Replies.Prepend(thread.Root))
            {
                string author = people[message.PersonId].DisplayName;
                authors[message.Id] = author;
                string? replyTo = message.ParentId is { } parent && parent != thread.Id ? authors.GetValueOrDefault(parent) : null;
                rows.Add(new(author, message, replyTo, people));
            }
            return rows.MoveToImmutable();
        }
    }

    private sealed class CommentMessageRow(string author, WorksheetCommentMessage message, string? parent,
        ImmutableDictionary<Guid, WorksheetCommentPerson> people)
    {
        internal Guid MessageId { get; } = message.Id;
        public string Author { get; } = author;
        public string Initial { get; } = StringInfo.GetNextTextElement(author);
        public string Text { get; } = message.Text;
        public string Date { get; } = message.CreatedAt?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) ?? "";
        public string ReplyTo { get; } = parent is null ? "" : "回复 " + parent;
        public Visibility ReplyVisibility { get; } = UiState.Visible(parent is not null);
        public string Mentions { get; } = string.Join(" · ", message.Mentions.Select(mention =>
            "@" + people[mention.PersonId].DisplayName).Distinct());
        public Visibility MentionsVisibility { get; } = UiState.Visible(!message.Mentions.IsEmpty);
    }
}
