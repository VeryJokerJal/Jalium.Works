using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public sealed partial class WordPageView
{
    private sealed class PhoneticTools : Bindable
    {
        private readonly WordPageView _owner;
        private DocumentSnapshot? _snapshot;
        private WordTextRange? _range;
        private TextPhoneticGuide? _original;
        private string _reading = "", _size = "", _message = "", _basis = "";
        private int _alignment, _language;
        private string[] _languages = ["中文拼音", "日语假名"];

        internal PhoneticTools(WordPageView owner)
        {
            _owner = owner;
            Open = new(Show);
            Apply = new(() => Commit(clear: false), () => _snapshot is not null && !string.IsNullOrWhiteSpace(_reading));
            Clear = new(() => Commit(clear: true), () => _original is not null);
            Cancel = new(() => Close(focus: true));
        }

        public WorksCommand Open { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Clear { get; }
        public WorksCommand Cancel { get; }
        public Visibility EditorVisibility => UiState.Visible(_snapshot is not null);
        public Visibility ToolbarVisibility => UiState.Visible(_snapshot is null);
        public Visibility ClearVisibility => UiState.Visible(_original is not null);
        public Visibility HintVisibility => UiState.Visible(_message.Length != 0);
        public string Basis => _basis;
        public string Preview => string.IsNullOrWhiteSpace(_reading) ? "读音" : _reading.Trim();
        public string Reading
        {
            get => _reading;
            set
            {
                if (!Set(ref _reading, value ?? "")) return;
                Notify(nameof(Preview));
                Hint("");
                Apply.Requery();
            }
        }
        public string Size
        {
            get => _size;
            set { if (Set(ref _size, value ?? "")) Hint(""); }
        }
        public string Message => _message;
        public string[] Alignments { get; } = ["居中", "左对齐", "右对齐", "分散对齐", "两端留白"];
        public string[] Languages => _languages;
        public int Alignment { get => _alignment; set { if ((uint)value < Alignments.Length) Set(ref _alignment, value); } }
        public int Language { get => _language; set { if ((uint)value < Languages.Length) Set(ref _language, value); } }

        internal bool HandleKey(KeyEventArgs args)
        {
            if (_snapshot is null || _owner._characterPanel?.IsKeyboardFocusWithin != true) return false;
            if (InputMethod.IsComposing || _owner.GetTemplateChild("PART_GuideAlignment") is ComboBox { IsDropDownOpen: true } ||
                _owner.GetTemplateChild("PART_GuideLanguage") is ComboBox { IsDropDownOpen: true }) return true;
            if (args.Key == Key.Escape)
            {
                Close(focus: true);
                args.Handled = true;
            }
            else if (args.Key == Key.Enter && args.KeyboardModifiers == ModifierKeys.None &&
                (Focused("PART_GuideReading") || Focused("PART_GuideSize")))
            {
                if (Apply.CanExecute(null)) Apply.Execute(null);
                else Hint("请输入所选文字的读音。");
                args.Handled = true;
            }
            return true;

            bool Focused(string name) => _owner.GetTemplateChild(name) is TextBox { IsKeyboardFocusWithin: true };
        }

        private void Show()
        {
            if (!_owner._editing || _owner.HasInputComposition ||
                _owner._snapshot is not { Document: TextDocument document } snapshot) return;
            try
            {
                if (document.TrackTextRevisions) throw new InvalidOperationException("设置拼音指南前请先关闭修订。");
                if (document.EditingProtection is { IsActive: true }) throw new InvalidOperationException("当前文档限制注音修改。");
                var range = Target(snapshot, document);
                var paragraph = TextProofing.Find(document, range.Start.ParagraphId);
                int start = range.Start.Offset, length = range.End.Offset - start;
                if (length is < 1 or > TextPhoneticGuides.MaximumBaseLength)
                    throw new InvalidOperationException("请在同一段落内选择一段较短的文字。");
                var existing = paragraph.PhoneticGuides.FirstOrDefault(item => item.Start == start && item.Length == length);
                var basis = paragraph.Text.Substring(start, length);
                double points = _owner.CurrentCharacterFormat()?.PointSize ?? 12;
                double size = existing?.PointSize ?? Math.Clamp(Math.Round(points) / 2, 5, 200);
                // Validate the target before switching toolbars, including partial overlaps and field boundaries.
                WordPhoneticGuides.Prepare(snapshot, paragraph.Id, start, length, existing ?? new(start, length, "a", PointSize: size));
                _snapshot = snapshot;
                _range = range;
                _original = existing;
                _basis = basis;
                _reading = existing?.Reading ?? "";
                _size = size.ToString("0.#", CultureInfo.CurrentCulture);
                _alignment = (int)(existing?.Alignment ?? TextPhoneticAlignment.Center);
                string language = existing?.Language ?? (basis.Any(ch => ch is >= '\u3040' and <= '\u30FF') ? "ja-JP" : "zh-CN");
                _language = language switch { "zh-CN" => 0, "ja-JP" => 1, _ => 2 };
                _languages = _language == 2 ? ["中文拼音", "日语假名", language] : ["中文拼音", "日语假名"];
                _owner._tools.Message = "";
                Hint("");
                Notify(nameof(Basis)); Notify(nameof(Reading)); Notify(nameof(Preview)); Notify(nameof(Size));
                Notify(nameof(Alignment)); Notify(nameof(Languages)); Notify(nameof(Language));
                Refresh();
                _owner.Dispatcher.BeginInvoke(() =>
                {
                    if (ReferenceEquals(_snapshot, snapshot) && _owner.GetTemplateChild("PART_GuideReading") is TextBox field)
                    {
                        field.Focus();
                        field.SelectAll();
                    }
                });
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                _owner._tools.Message = error.Message;
                _owner.FocusPageInput();
            }
        }

        private WordTextRange Target(DocumentSnapshot snapshot, TextDocument document)
        {
            if (_owner.CurrentTextSelection(snapshot) is { IsEmpty: false } selection)
            {
                if (selection.Ranges is [var range] && range.Start.ParagraphId == range.End.ParagraphId) return range;
                throw new InvalidOperationException("拼音指南需要同一段落内的一处连续选区。");
            }
            if (_owner._editPoint is { } point)
            {
                var guides = TextProofing.Find(document, point.ParagraphId).PhoneticGuides;
                var current = guides.FirstOrDefault(g => g.Start <= point.Offset && point.Offset < g.Start + g.Length)
                    ?? guides.LastOrDefault(g => point.Offset == g.Start + g.Length);
                if (current is not null)
                    return new(new(point.ParagraphId, current.Start), new(point.ParagraphId, current.Start + current.Length));
            }
            throw new InvalidOperationException("请先选中要注音的文字，或将光标放在已有注音的文字中。");
        }

        private void Commit(bool clear)
        {
            if (_snapshot is not { Document: TextDocument document } snapshot || _range is not { } range ||
                _owner.EditingHost is not { } host || InputMethod.IsComposing) return;
            try
            {
                if (!ReferenceEquals(snapshot, _owner._snapshot) || range != Target(snapshot, document))
                    throw new EditConflictException("选区已变化，请取消后重新选择需要注音的文字。");
                TextPhoneticGuide? replacement = null;
                int start = range.Start.Offset, length = range.End.Offset - start;
                if (!clear)
                {
                    if ((!double.TryParse(_size, NumberStyles.Float, CultureInfo.CurrentCulture, out var points) &&
                         !double.TryParse(_size, NumberStyles.Float, CultureInfo.InvariantCulture, out points)) ||
                        !double.IsFinite(points) || points < 1 || points > 200 || points * 2 != Math.Truncate(points * 2))
                    {
                        Hint("请输入 1 至 200 磅的字号，可使用半磅，例如 12.5。");
                        if (_owner.GetTemplateChild("PART_GuideSize") is TextBox field)
                        {
                            field.Focus();
                            field.SelectAll();
                        }
                        return;
                    }
                    var language = _language switch { 0 => "zh-CN", 1 => "ja-JP", _ => _original!.Language };
                    replacement = (_original ?? new TextPhoneticGuide(start, length, _reading)) with
                    {
                        Reading = _reading.Trim(), Language = language, PointSize = points, Alignment = (TextPhoneticAlignment)_alignment
                    };
                }
                var edit = WordPhoneticGuides.Prepare(snapshot, range.Start.ParagraphId, start, length, replacement);
                _owner.EndTyping();
                _owner._formattingSelection = _owner.CurrentTextSelection(snapshot);
                try { host.ApplyFixedPageEdit(snapshot, edit, null); }
                finally { _owner._formattingSelection = null; }
                Close(focus: true);
            }
            catch (Exception error) when (error is not OutOfMemoryException) { Hint(error.Message); }
        }

        private void Hint(string message)
        {
            if (Set(ref _message, message, nameof(Message))) Notify(nameof(HintVisibility));
        }

        private void Refresh()
        {
            Notify(nameof(EditorVisibility)); Notify(nameof(ToolbarVisibility)); Notify(nameof(ClearVisibility));
            Apply.Requery();
            Clear.Requery();
        }

        internal void Close(bool focus)
        {
            if (_snapshot is not null)
            {
                _snapshot = null;
                _range = null;
                _original = null;
                _reading = _basis = "";
                Refresh();
            }
            if (focus) _owner.FocusPageInput();
        }
    }
}
