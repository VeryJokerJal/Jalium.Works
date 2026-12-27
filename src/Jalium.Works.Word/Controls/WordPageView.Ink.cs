using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public sealed partial class WordEditor
{
    /// <summary>Optional host-provided transcription. The page tool always shows the result for review first.</summary>
    public IWordInkRecognizer? InkRecognizer { get; set; }
}

public sealed partial class WordPageView
{
    private enum InkMode { Off, Pen, Select, Erase }

    private bool RefreshInkSnapshot(DocumentSnapshot? snapshot)
    {
        if (!_tools.Ink.Open || _snapshot is null || snapshot is null || snapshot.Document.Id != _snapshot.Document.Id ||
            EditingHost?.CanEditFixedPage(snapshot) != true) return false;
        _layoutRequest.Cancel();
        _pageRequest.Cancel();
        _snapshot = snapshot;
        ReleasePreview();
        _tools.Ink.RevisionChanged();
        _ = LoadAsync(snapshot, _page, refreshEdit: true);
        return true;
    }

    private sealed partial class InkTools : Bindable
    {
        private readonly WordPageView _owner;
        private readonly LatestUiRequest _recognition = new();
        private InkMode _mode;
        private int _color, _width = 1;
        private string _message = "", _draft = "";
        private bool _recognizing, _committing, _appendOnly;
        private ImmutableArray<Guid> _selection = [];
        private DocumentSnapshot? _draftSource;
        private static readonly string[] Colors = ["#23334E", "#405ED1", "#BC354D", "#197454"];
        private static readonly double[] Widths = [1, 2.4, 5.5];

        internal InkTools(WordPageView owner)
        {
            _owner = owner;
            Toggle = new(() => SetMode(Open ? InkMode.Off : InkMode.Pen), () => Open || CanOpen);
            Tool = new(value => SetMode(value switch { "Select" => InkMode.Select, "Erase" => InkMode.Erase, _ => InkMode.Pen }));
            Color = new(value => { _color = value switch { "Blue" => 1, "Red" => 2, "Green" => 3, _ => 0 }; SetMode(InkMode.Pen); });
            Width = new(() => { _width = (_width + 1) % Widths.Length; SetMode(InkMode.Pen); });
            Undo = new(() => History(false), () => Host?.Session?.CanUndo == true);
            Redo = new(() => History(true), () => Host?.Session?.CanRedo == true);
            Delete = new(EraseSelection, () => ReadySelection);
            Adjust = new(value => Transform(0, 0, value switch { "Grow" => 1.15, "Shrink" => 1 / 1.15, _ => 1 },
                value is "Rotate" ? 15 : 0), _ => ReadySelection);
            Recognize = new(() => _ = RecognizeAsync(), () => ReadySelection && Host?.InkRecognizer is not null && !_recognizing);
            Insert = new(() => Submit(false), () => ReadySelection && !string.IsNullOrWhiteSpace(Draft));
            Comment = new(() => Submit(true), () => ReadySelection && !string.IsNullOrWhiteSpace(Draft));
            SelectAll = new(() => Select(Placed.Select(item => item.Figure.Root.Id)), () => Ready && !Placed.IsEmpty);
        }

        private WordEditor? Host => _owner.EditingHost;
        private DocumentSnapshot? Source => _owner._snapshot;
        private WordPageTextLayout? Layout => _owner._textLayout;
        private ImmutableArray<WordFigurePlacement> Placed => Layout?.Ink ?? [];
        private bool Editable => Source is { } source && Host?.CanEditFixedPage(source) == true;
        private bool Ready => Editable && Layout is { } page && page.Revision == Source?.Revision &&
            _owner._renderedPage == _owner._page && _owner._tools.PageImage is not null;
        private bool ReadySelection => Ready && Selecting && !_selection.IsEmpty;
        private bool CanOpen => Ready && _target is not null && !_owner.HasInputComposition;
        public bool Open => _mode != InkMode.Off;
        public bool Drawing => _mode == InkMode.Pen;
        public bool Selecting => _mode == InkMode.Select;
        public bool Erasing => _mode == InkMode.Erase;
        public bool Navy => _color == 0;
        public bool Blue => _color == 1;
        public bool Red => _color == 2;
        public bool Green => _color == 3;
        public string WidthLabel => _width switch { 0 => "细 · 1 pt", 1 => "中 · 2.4 pt", _ => "粗 · 5.5 pt" };
        public Visibility PanelVisibility => UiState.Visible(Open);
        public Visibility PageBarVisibility => UiState.Visible(!Open);
        public Visibility SelectVisibility => UiState.Visible(Selecting);
        public Visibility SelectionVisibility => UiState.Visible(Selecting && !_selection.IsEmpty);
        public Visibility PaletteVisibility => UiState.Visible(Drawing);
        public Visibility RecognitionVisibility => UiState.Visible(Host?.InkRecognizer is not null);
        public Visibility MessageVisibility => UiState.Visible(_message.Length != 0);
        public string RecognitionLabel => _recognizing ? "识别中…" : "识别";
        public string Message
        {
            get => _message;
            private set { if (Set(ref _message, value)) Notify(nameof(MessageVisibility)); }
        }
        public string Hint => _mode switch
        {
            InkMode.Erase => "划过笔迹整笔擦除",
            InkMode.Select when !_selection.IsEmpty => $"已选 {_selection.Length} 笔",
            InkMode.Select => "点按或框选 · Shift 多选",
            _ when Layout?.InkAnchorParagraphId is null => "本页没有可锚定的正文段落",
            _ => "用笔或鼠标书写 · 双指缩放"
        };
        public string Draft
        {
            get => _draft;
            set
            {
                if (!Set(ref _draft, value ?? "")) return;
                _draftSource = Source;
                Insert.Requery();
                Comment.Requery();
            }
        }

        public WorksCommand Toggle { get; }
        public WorksCommand Tool { get; }
        public WorksCommand Color { get; }
        public WorksCommand Width { get; }
        public WorksCommand Undo { get; }
        public WorksCommand Redo { get; }
        public WorksCommand Adjust { get; }
        public WorksCommand SelectAll { get; }
        public WorksCommand Delete { get; }
        public WorksCommand Recognize { get; }
        public WorksCommand Comment { get; }
        public WorksCommand Insert { get; }

        private void SetMode(InkMode mode)
        {
            if (mode != InkMode.Off && !Open && !CanOpen) return;
            if (!Open && mode != InkMode.Off)
            {
                _owner.StopPageEditing();
                _owner._tools.Cache.Close(restoreFocus: false);
                _owner.CancelSelectionMode();
                _owner.ClearTextSelection();
            }
            CancelGesture();
            if (mode != InkMode.Select || !Selecting) ClearSelection();
            _mode = mode;
            Message = "";
            foreach (string name in new[] { nameof(Open), nameof(PanelVisibility), nameof(PageBarVisibility), nameof(Drawing), nameof(Selecting), nameof(Erasing),
                nameof(PaletteVisibility), nameof(SelectVisibility), nameof(WidthLabel), nameof(Navy), nameof(Blue), nameof(Red), nameof(Green) })
                Notify(name);
            _owner._tools.RefreshSelectionCommands();
            _owner._tools.ToggleEdit.Requery();
            Refresh();
            if (Open) _owner.Focus();
        }

        private void ClearSelection()
        {
            _recognition.Cancel();
            _recognizing = false;
            _selection = [];
            Draft = "";
            _draftSource = null;
            SelectionOutline = null;
        }

        private void Select(IEnumerable<Guid> ids)
        {
            var next = ids.Distinct().Take(WordInkEdits.MaximumSelection + 1).ToImmutableArray();
            if (next.Length > WordInkEdits.MaximumSelection)
            {
                Message = $"一次最多选择 {WordInkEdits.MaximumSelection} 笔，请缩小选区。";
                return;
            }
            if (!next.SequenceEqual(_selection)) ClearSelection();
            _selection = next;
            Message = "";
            if (Source?.Document is TextDocument text && next.Length == 1)
            {
                var thread = text.Figures.FirstOrDefault(item => item.Root.Id == next[0])?.Root.Ink?.CommentThreadId;
                if (text.CommentThreads.FirstOrDefault(item => item.Id == thread)?.Messages.LastOrDefault() is { } comment)
                {
                    string body = comment.Body.ReplaceLineEndings(" ");
                    Message = $"{comment.Author} · {(body.Length > 96 ? body[..(char.IsHighSurrogate(body[95]) ? 95 : 96)] + "…" : body)}";
                }
            }
            DrawSelection();
            Refresh();
        }

        internal void Refresh()
        {
            Notify(nameof(Hint)); Notify(nameof(SelectionVisibility)); Notify(nameof(RecognitionVisibility)); Notify(nameof(RecognitionLabel));
            Toggle.Requery(); Undo.Requery(); Redo.Requery(); SelectAll.Requery();
            Delete.Requery(); Adjust.Requery(); Comment.Requery(); Recognize.Requery(); Insert.Requery();
        }

        internal void RevisionChanged()
        {
            _recognition.Cancel();
            _recognizing = false;
            if (!_committing)
            {
                CancelGesture();
                ClearSelection();
                Message = "";
            }
            if (!_appendOnly)
            {
                _allowAppend = false;
                _owner._textLayout = null;
            }
            Refresh();
        }

        internal void FrameReady()
        {
            _allowAppend = false;
            _pending.Clear();
            DrawLive();
            if (!_selection.IsEmpty)
                _selection = [.. _selection.Where(id => Placed.Any(item => item.Figure.Root.Id == id))];
            DrawSelection();
            Refresh();
        }

        internal void Reset(bool close)
        {
            CancelGesture();
            _touches.Clear();
            _pending.Clear();
            LiveGeometry = null;
            _allowAppend = false;
            ClearSelection();
            Message = "";
            if (close && Open) SetMode(InkMode.Off);
            else Refresh();
        }

        private void Commit(Func<DocumentSnapshot, ImmutableArray<DocumentEdit>> prepare, string message = "", bool append = false)
        {
            if (Source is not { } source || Host is not { } host || !Editable) return;
            try
            {
                var edits = prepare(source);
                _committing = true;
                _appendOnly = append;
                if (host.ApplyFixedPageEdit(source, edits.Length == 1 ? edits[0] : new EditBatch(edits), null))
                {
                    if (ReferenceEquals(source, Source)) _owner.SetSnapshot(host.Session?.Snapshot);
                    if (append) _allowAppend = true;
                    Message = message;
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException) { Message = error.Message; }
            finally { _committing = _appendOnly = false; Refresh(); }
        }

        private void History(bool redo)
        {
            CancelGesture();
            Host?.MoveFixedPageHistory(redo);
            _owner.SetSnapshot(Host?.Session?.Snapshot);
            Refresh();
        }

        private void Transform(double dx, double dy, double scale = 1, double rotation = 0)
        {
            if (!ReadySelection) return;
            Commit(snapshot => WordInkEdits.Transform(snapshot, _selection, dx, dy, scale, rotation));
        }

        private void EraseSelection()
        {
            if (!ReadySelection) return;
            int count = _selection.Length;
            Commit(snapshot => WordInkEdits.Erase(snapshot, _selection), $"已擦除 {count} 笔");
            if (Source?.Document is TextDocument doc && !_selection.Any(id => doc.Figures.Any(item => item.Root.Id == id))) ClearSelection();
            Refresh();
        }

        private async Task RecognizeAsync()
        {
            if (Source is not { } source || Host?.InkRecognizer is not { } recognizer || !ReadySelection) return;
            using var request = _recognition.Begin();
            if (request is null) return;
            string draft = Draft;
            _recognizing = true;
            Message = "";
            Refresh();
            try
            {
                var result = await WordInkEdits.RecognizeAsync(source, _selection, recognizer, request.Token).ConfigureAwait(false);
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    if (ReferenceEquals(Source, source) && draft == Draft && result.Value is { } value)
                    {
                        Draft = value;
                        Message = "请校对文字，确认后插入正文。";
                    }
                    else Message = result.Value is null ? "未识别到文字，可手动转写。" : "已保留手工输入。";
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                await UiState.PublishAsync(_owner.Dispatcher, request, () => Message = error.Message).ConfigureAwait(false);
            }
            finally
            {
                await UiState.PublishAsync(_owner.Dispatcher, request, () => { _recognizing = false; Refresh(); }).ConfigureAwait(false);
            }
        }

        private void Submit(bool comment)
        {
            if (!ReadySelection || Host is not { } host || Source is not { } source) return;
            if (!ReferenceEquals(_draftSource, source))
            {
                Message = "文档已更新，请重新校对文字。";
                return;
            }
            Commit(snapshot =>
            {
                if (comment) return WordInkEdits.Annotate(snapshot, _selection,
                    WordSdk.CreateCommentMessage(host.PageRevisionAuthor, Draft), out _);
                Guid anchor = WordInkEdits.Selection(snapshot, _selection)[0].AnchorParagraphId;
                var document = (TextDocument)snapshot.Document;
                var paragraph = document.Paragraphs.First(p => p.Id == anchor);
                var caret = new TextRangePoint(anchor, paragraph.Text.Length);
                return [WordTextEditing.Prepare(document, caret, caret, WordInkEdits.ValidateText(Draft), host.PageRevisionAuthor).Edit!];
            }, comment ? "已添加批注，原笔迹保留。" : "已插入锚点段落末尾，原笔迹保留。");
            if (!ReferenceEquals(source, Source)) Draft = "";
        }
    }
}
