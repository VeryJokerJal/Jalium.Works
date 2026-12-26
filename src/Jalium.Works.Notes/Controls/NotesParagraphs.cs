using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.Works.Sdk.UI;
using static Jalium.Works.Sdk.UI.UiState;

namespace Jalium.Works.Notes;

internal interface INotesParagraphInput
{
    void Enter();
    bool HandleKey(TextBox field, Key key, ModifierKeys modifiers);
}

public sealed partial class NotesWorkspace
{
    /// <summary>The host should present the address and ask the user before handing it to another application.</summary>
    public event EventHandler<Uri>? ExternalLinkRequested;

    private sealed class ParagraphState : Bindable, INotesParagraphInput
    {
        private readonly CardState _card;
        private NotesBlock _value;
        private int _number;
        internal int Index { get; }

        internal ParagraphState(CardState card, int index, NotesBlock value, int number)
        {
            _card = card;
            Index = index;
            _value = value;
            _number = number;
            CheckTask = new(() => _card.Toggle(this));
            Follow = new(() => _card.GoTo(this));
        }

        public string Text
        {
            get => _value.Text;
            set
            {
                if (value != _value.Text) _card.Typed(this, value ?? "");
            }
        }
        public string Name => $"第 {Index + 1} 段，" + (_value.Kind switch
        {
            NotesBlockKind.Heading => "标题", NotesBlockKind.Task => Done ? "已完成待办" : "待办事项",
            NotesBlockKind.Numbered => "编号列表", NotesBlockKind.Bullet => "项目列表",
            NotesBlockKind.Code => "代码", _ => "正文"
        });
        public string Hint => _value.Kind switch
        {
            NotesBlockKind.Heading => "标题", NotesBlockKind.Task => "待办事项", NotesBlockKind.Code => "输入代码",
            _ => Index == 0 ? "输入笔记" : ""
        };
        public bool Heading => _value.Kind == NotesBlockKind.Heading;
        public bool Code => _value.Kind == NotesBlockKind.Code;
        public bool Done => _value.Checked;
        public bool Linked => _value.Target is not null || _value.Url is not null;
        public string Marker => _number == 0 ? "•" : _number.ToString(CultureInfo.InvariantCulture) + ".";
        public Visibility ListMark => Visible(_value.Kind is NotesBlockKind.Numbered or NotesBlockKind.Bullet);
        public Visibility TaskMark => Visible(_value.Kind == NotesBlockKind.Task);
        public Visibility CheckedMark => Visible(Done);
        public Visibility LinkMark => Visible(Linked);
        public string TaskLabel => (Done ? "标记为未完成，" : "标记为完成，") + Text;
        public string LinkLabel => "前往链接，" + Text;
        public WorksCommand CheckTask { get; }
        public WorksCommand Follow { get; }

        internal void Refresh(NotesBlock value, int number)
        {
            var old = _value;
            if (old == value && _number == number) return;
            _value = value;
            _number = number;
            if (old.Text != value.Text) Notify(nameof(Text));
            Notify(nameof(TaskLabel)); Notify(nameof(LinkLabel));
            if (old.Kind == value.Kind && old.Checked == value.Checked && old.Target == value.Target && old.Url == value.Url &&
                value.Kind != NotesBlockKind.Numbered) return;
            Notify(nameof(Name)); Notify(nameof(Hint)); Notify(nameof(Heading)); Notify(nameof(Code));
            Notify(nameof(Done)); Notify(nameof(Linked)); Notify(nameof(Marker)); Notify(nameof(ListMark));
            Notify(nameof(TaskMark)); Notify(nameof(CheckedMark)); Notify(nameof(LinkMark));
        }

        public void Enter() => _card.EnterParagraph(this);
        public bool HandleKey(TextBox field, Key key, ModifierKeys modifiers) => _card.HandleKey(this, field, key, modifiers);
    }

    private sealed partial class CardState
    {
        private sealed record Revision(NotesText Content, int Row, int Offset);
        private readonly List<Revision> _undoText = [], _redoText = [];
        private NotesText? _content;
        private int _paragraph, _typingRow = -1;
        private long _typedAt;
        public ParagraphState[] Paragraphs { get; private set; } = [];
        public WorksCommand TextAction { get; }
        public WorksCommand CopyContent { get; }
        public bool IsParagraph => Current.Kind == NotesBlockKind.Paragraph;
        public bool IsHeading => Current.Kind == NotesBlockKind.Heading;
        public bool IsBullet => Current.Kind == NotesBlockKind.Bullet;
        public bool IsNumbered => Current.Kind == NotesBlockKind.Numbered;
        public bool IsTask => Current.Kind == NotesBlockKind.Task;
        public bool IsCode => Current.Kind == NotesBlockKind.Code;
        public bool HasLink => Current.Url is not null || Current.Target is not null;
        public bool CanUndoText => _undoText.Count > 0;
        public bool CanRedoText => _redoText.Count > 0;
        private NotesBlock Current => _content?.Blocks[_paragraph] ?? new("");
        private bool Active(ParagraphState row) => row.Index < Paragraphs.Length && Paragraphs[row.Index] == row;

        private void SetParagraphs()
        {
            if (Model.Content is not NotesText value) return;
            if (_content is not null && _content.Blocks.SequenceEqual(value.Blocks)) return;
            _undoText.Clear();
            _redoText.Clear();
            _typingRow = -1;
            SyncParagraphs(value, _paragraph);
        }

        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ParagraphState))]
        private void SyncParagraphs(NotesText value, int row)
        {
            _content = value;
            _paragraph = Math.Clamp(row, 0, value.Blocks.Length - 1);
            int number = 0;
            bool rebuild = value.Blocks.Length != Paragraphs.Length;
            var rows = rebuild ? new ParagraphState[value.Blocks.Length] : Paragraphs;
            for (int i = 0; i < rows.Length; i++)
            {
                var block = value.Blocks[i];
                number = block.Kind == NotesBlockKind.Numbered ? number + 1 : 0;
                if (rebuild) rows[i] = new(this, i, block, number);
                else rows[i].Refresh(block, number);
            }
            if (rebuild) { Paragraphs = rows; Notify(nameof(Paragraphs)); }
            FormatChanged();
        }

        private void FormatChanged()
        {
            Notify(nameof(IsParagraph)); Notify(nameof(IsHeading)); Notify(nameof(IsBullet)); Notify(nameof(IsNumbered));
            Notify(nameof(IsTask)); Notify(nameof(IsCode)); Notify(nameof(HasLink));
            Notify(nameof(CanUndoText)); Notify(nameof(CanRedoText));
        }

        internal void EnterParagraph(ParagraphState row)
        {
            if (!Active(row)) return;
            _workspace.SetSelection(this);
            if (_paragraph == row.Index) return;
            _typingRow = -1;
            _paragraph = row.Index;
            FormatChanged();
        }

        private void Checkpoint(int offset)
        {
            if (_undoText.Count >= 64) _undoText.RemoveAt(0);
            _undoText.Add(new(_content!, _paragraph, offset));
            _redoText.Clear();
        }

        internal void Typed(ParagraphState row, string value)
        {
            if (!Active(row) || _content is null || _content.Blocks[row.Index].Text == value) return;
            EnterParagraph(row);
            long now = Environment.TickCount64;
            if (_typingRow != _paragraph || now - _typedAt > 800)
            {
                int start = 0;
                while (start < value.Length && start < Current.Text.Length && value[start] == Current.Text[start]) start++;
                Checkpoint(start);
                Notify(nameof(CanUndoText)); Notify(nameof(CanRedoText));
            }
            _typingRow = _paragraph;
            _typedAt = now;
            var updated = Current with { Text = value };
            _content = new(_content.Blocks.SetItem(_paragraph, updated));
            row.Refresh(updated, NumberAt(_paragraph));
            _workspace.DraftChanged();
        }

        private int NumberAt(int row)
        {
            int number = 0;
            for (; row >= 0 && _content!.Blocks[row].Kind == NotesBlockKind.Numbered; row--) number++;
            return number;
        }

        private void Modify(NotesText value, int row, int offset, int previousOffset, bool focus = true)
        {
            if (_content is null || value.Blocks.SequenceEqual(_content.Blocks)) return;
            Checkpoint(previousOffset);
            _typingRow = -1;
            SyncParagraphs(value, row);
            _workspace.DraftChanged();
            if (focus) FocusText(offset);
        }

        private void Travel(bool redo, int offset)
        {
            var from = redo ? _redoText : _undoText;
            var to = redo ? _undoText : _redoText;
            if (from.Count == 0 || _content is null) return;
            to.Add(new(_content, _paragraph, offset));
            var next = from[^1];
            from.RemoveAt(from.Count - 1);
            _typingRow = -1;
            SyncParagraphs(next.Content, next.Row);
            _workspace.DraftChanged();
            FocusText(next.Offset);
        }

        internal void Toggle(ParagraphState row)
        {
            if (!Active(row) || _content is null) return;
            EnterParagraph(row);
            if (IsTask) Modify(_content.ToggleTask(_paragraph), _paragraph, 0, 0, focus: false);
        }

        internal void GoTo(ParagraphState row)
        {
            if (!Active(row)) return;
            EnterParagraph(row);
            if (!_workspace.CommitPending() || _workspace.Session?.Snapshot is not { } snapshot) return;
            if (Current.Target is { } link)
            {
                if (NotesSdk.ResolveTarget(snapshot, link) is { } target) _workspace.NavigateTo(target);
                else _workspace.Status = "链接指向的笔记已移入回收站或当前不可用";
            }
            else if (Current.Url is { } url) _workspace.Visit(url);
        }

        internal int CurrentOffset() => _workspace.Caret(Paragraphs[_paragraph]) ?? Current.Text.Length;

        internal void FocusText(int offset, int count = 0)
        {
            if (_content is not null) _workspace.FocusParagraph(this, Paragraphs[_paragraph], offset, count);
        }

        internal void FocusHit(int index, int offset, int count)
        {
            if ((uint)index >= (uint)Paragraphs.Length) return;
            EnterParagraph(Paragraphs[index]);
            _workspace.ExpandIfNeeded(this);
            FocusText(offset, count);
        }

        private void RunTextAction(string action)
        {
            if (_content is null) return;
            if (action == "Expand") { _workspace.Expand(this); return; }
            if (!IsSelected) return;
            int offset = _workspace.Caret(Paragraphs[_paragraph]) ?? Current.Text.Length;
            switch (action)
            {
                case "Undo": Travel(false, offset); return;
                case "Redo": Travel(true, offset); return;
                case "Link": _workspace.EditLink(this, _paragraph, Current); return;
            }
            var kind = action switch
            {
                "Heading" => NotesBlockKind.Heading, "Bullet" => NotesBlockKind.Bullet, "Numbered" => NotesBlockKind.Numbered,
                "Task" => NotesBlockKind.Task, "Code" => NotesBlockKind.Code, _ => NotesBlockKind.Paragraph
            };
            if (kind == Current.Kind) kind = NotesBlockKind.Paragraph;
            Modify(_content.FormatBlock(_paragraph, kind), _paragraph, offset, offset);
        }

        internal void Link(int index, NotesSnapshot snapshot, string? address, string label)
        {
            if (_content is null || _paragraph != index) throw new InvalidOperationException("当前段落已变更，请重新选择。");
            var updated = _content.SetBlockLink(index, snapshot, address);
            if (label != Current.Text && address is not null)
                updated = new(updated.Blocks.SetItem(index, updated.Blocks[index] with { Text = label }));
            Modify(updated, index, 0, 0, focus: false);
        }

        private void CopyRichContent()
        {
            if (!_workspace.CommitPending() || _workspace.Session?.Snapshot is not { } snapshot) return;
            var fragment = NotesSdk.ExportTextFragment(snapshot, Model.Id);
            var data = new DataObject();
            data.SetData(DataFormats.UnicodeText, fragment.Text);
            data.SetData(DataFormats.Html, fragment.Html);
            try
            {
                try
                {
                    Clipboard.SetDataObject(data, copy: true);
                    _workspace.Status = "已复制，可粘贴到文档或表格";
                }
                catch (NotSupportedException)
                {
                    Clipboard.SetText(fragment.Text);
                    _workspace.Status = "已复制为纯文本";
                }
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or NotSupportedException
                or UnauthorizedAccessException or System.Runtime.InteropServices.ExternalException)
            { _workspace.Status = "无法写入剪贴板，请稍后重试"; }
        }

        internal bool HandleKey(ParagraphState row, TextBox field, Key key, ModifierKeys modifiers)
        {
            if (!Active(row) || _content is null) return false;
            EnterParagraph(row);
            int index = row.Index, offset = field.SelectionStart, count = field.SelectionLength;
            int length = Current.Text.Length;
            try
            {
                if (modifiers == (ModifierKeys.Control | ModifierKeys.Alt) && key is >= Key.D0 and <= Key.D5)
                {
                    RunTextAction((key - Key.D0) switch
                    { 1 => "Heading", 2 => "Bullet", 3 => "Numbered", 4 => "Task", 5 => "Code", _ => "Paragraph" });
                    return true;
                }
                if (modifiers == ModifierKeys.Control)
                {
                    switch (key)
                    {
                        case Key.K: RunTextAction("Link"); return true;
                        case Key.Z: Travel(false, offset); return true;
                        case Key.Y: Travel(true, offset); return true;
                        case Key.Enter when IsTask: Toggle(row); return true;
                        case Key.Enter when IsCode: break;
                        case Key.V when !IsCode && Clipboard.GetText() is { } text &&
                            (text.Contains('\n') || text.Contains('\r') || count == length):
                            return PasteText(text, offset, count);
                        default: return false;
                    }
                }
                else if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && key == Key.E)
                { _workspace.Expand(_workspace.ExpandedCard == this ? null : this); return true; }
                else if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && key == Key.C)
                { CopyRichContent(); return true; }
                else if (modifiers != ModifierKeys.None) return false;
                if (key == Key.Enter)
                {
                    if (IsCode && modifiers == ModifierKeys.None) return false;
                    var split = _content.SplitBlock(index, offset, count);
                    Modify(split, split.Blocks.Length == _content.Blocks.Length ? index : index + 1, 0, offset);
                    return true;
                }
                if (count != 0) return false;
                if (key == Key.Space && IsParagraph && !HasLink && offset == length && length is > 0 and < 7)
                {
                    var (role, skip, done) = NotesSdk.Prefix(Current.Text + " ");
                    if (Current.Text is "~~~" or "```") { role = NotesBlockKind.Code; skip = length + 1; }
                    if (skip != length + 1) return false;
                    Modify(new(_content.Blocks.SetItem(index, new("", role, done))), index, 0, offset);
                    return true;
                }
                if (key == Key.Back && offset == 0 && !IsParagraph)
                {
                    Modify(_content.FormatBlock(index, NotesBlockKind.Paragraph), index, 0, offset);
                    return true;
                }
                if (key == Key.Back && offset == 0 && index > 0)
                {
                    int end = _content.Blocks[index - 1].Text.Length;
                    Modify(_content.JoinBlocks(index - 1), index - 1, end, offset);
                    return true;
                }
                if (key == Key.Delete && offset == length && index + 1 < Paragraphs.Length)
                {
                    Modify(_content.JoinBlocks(index), index, offset, offset);
                    return true;
                }
                int previous = index - 1, next = index + 1;
                if (previous >= 0 && (key == Key.Left && offset == 0 ||
                    key == Key.Up && (offset == 0 || field.GetLineIndexFromCharacterIndex(offset) == 0)))
                {
                    int end = Paragraphs[previous].Text.Length;
                    _workspace.FocusParagraph(this, Paragraphs[previous], key == Key.Left ? end : Math.Min(offset, end));
                    return true;
                }
                if (next < Paragraphs.Length && (key == Key.Right && offset == length ||
                    key == Key.Down && (offset == length || field.GetLineIndexFromCharacterIndex(offset) >= field.LineCount - 1)))
                {
                    _workspace.FocusParagraph(this, Paragraphs[next], key == Key.Right ? 0 : Math.Min(offset, Paragraphs[next].Text.Length));
                    return true;
                }
            }
            catch (Exception error) when (error is InvalidDataException or InvalidOperationException or ArgumentException)
            { _workspace.Status = error.Message; return true; }
            return false;
        }

        private bool PasteText(string text, int offset, int count)
        {
            if (_workspace.Session is not { } session || _content is null) return false;
            var fragment = NotesSdk.ParseTextFragment(session.Snapshot, text);
            if (fragment.Blocks.Length == 1 && fragment.Blocks[0] == new NotesBlock(text)) return false;
            int tail = Current.Text.Length - offset - count;
            var value = _content.PasteBlocks(_paragraph, offset, count, fragment);
            int last = _paragraph + value.Blocks.Length - _content.Blocks.Length;
            Modify(value, last, Math.Max(0, value.Blocks[last].Text.Length - tail), offset);
            return true;
        }
    }
}
