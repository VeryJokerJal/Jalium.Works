using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Automation;
using Jalium.UI.Documents;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private static readonly DependencyProperty ProjectedContentControlProperty = DependencyProperty.RegisterAttached(
        "ProjectedContentControl", typeof(TextContentControl), typeof(WordEditor), new PropertyMetadata(null));

    internal static TextContentControl? ProjectedContentControl(Inline inline) => inline.GetValue(ProjectedContentControlProperty) as TextContentControl;

    private Inline PresentContentControl(TextContentControl control, WordTextCanvas? canvas, double width)
    {
        var marker = control.Picture is { } picture ? PresentInline(TextRun.FromPicture(picture), canvas, width) : new Run(TextContentControl.Anchor.ToString())
        {
            FontFamily = new FontFamily(canvas?.ObjectFontFamily ?? WordTextCanvas.DefaultObjectFont), Foreground = UiState.Brush("#226349")
        };
        if (marker is Run run && control.Picture is null && canvas is not null)
        {
            run.FontSize = canvas.ControlSlotSize(control, Math.Max(1, width));
            run.FontStretch = FontStretches.UltraExpanded;
            run.Foreground = Brushes.Transparent;
        }
        marker.SetValue(ProjectedContentControlProperty, control);
        AutomationProperties.SetName(marker, control.Title + " · " + control.DisplayText());
        return marker;
    }

    private sealed class ContentControlTools : Bindable
    {
        private readonly WordEditor _owner;
        private ControlLocation? _active;
        private Guid? _paragraph;
        private int _offset;
        private Guid _documentId;
        private bool _open, _required, _checked, _bold, _italic;
        private int _kind, _lock, _selectedChoice = -1;
        private string _title = "", _tag = "", _placeholder = "", _value = "", _choices = "", _store = "", _xpath = "", _prefix = "", _message = "";
        private RasterAsset? _asset;
        private TextPicture? _picture;
        private TextControlChoice[] _resolvedChoices = [];

        internal ContentControlTools(WordEditor owner)
        {
            _owner = owner;
            Toggle = new(() => { if (IsOpen) Close(); else SelectAtCaret(); }, () => _owner.Session is not null);
            New = new(() => SelectAtCaret(forceNew: true), () => _owner.CanEdit && !Tracking && !Protected);
            Previous = new(() => Navigate(-1));
            Next = new(() => Navigate(1));
            Apply = new(Commit, () => (IsEditable || IsValueEditable) && _paragraph is not null);
            Remove = new(Delete, () => _active is { Control.AllowsRemoval: true } && _owner.CanEdit && !Tracking && !Protected);
            ChoosePicture = new(() => _ = SelectPicture(), () => IsValueEditable && Kind == (int)TextControlKind.Picture);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand New { get; }
        public WorksCommand Previous { get; }
        public WorksCommand Next { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Remove { get; }
        public WorksCommand ChoosePicture { get; }
        public bool IsOpen => _open;
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility EditVisibility => UiState.Visible(_active?.Control.PreservedMarkup is null);
        public Visibility ExistingVisibility => UiState.Visible(_active is not null);
        public Visibility TypeVisibility => UiState.Visible(_active is null);
        public Visibility ValueVisibility => UiState.Visible(Kind is 0 or 1 or 2 or 4);
        public Visibility ChoicesVisibility => UiState.Visible(Kind is 3 or 4);
        public Visibility CheckVisibility => UiState.Visible(Kind == (int)TextControlKind.CheckBox);
        public Visibility PictureVisibility => UiState.Visible(Kind == (int)TextControlKind.Picture);
        public Visibility RichVisibility => UiState.Visible(Kind == (int)TextControlKind.RichText);
        public Visibility MessageVisibility => UiState.Visible(Message.Length != 0);
        public bool IsEditable => _owner.CanEdit && !Tracking && !Protected && _active?.Control.PreservedMarkup is null;
        public bool IsValueEditable => IsEditable && _active?.Control.AllowsValueEdit != false ||
            _owner.CanEdit && !Tracking && _active is { Control.AllowsValueEdit: true } selected && Document is
            { EditingProtection: { IsActive: true, Mode: TextEditingMode.FillForms } protection } &&
            (!protection.RestrictFormatting || selected.Control.Kind is not (TextControlKind.RichText or TextControlKind.Picture));
        public Visibility DefinitionVisibility => UiState.Visible(!Protected);
        public Visibility RemovalVisibility => UiState.Visible(!Protected && _active is not null);
        public bool IsReadOnly => !IsEditable;
        public bool IsValueReadOnly => !IsValueEditable;
        public string Heading => _active is null ? "插入内容控件" : TypeName(_active.Value.Control.Kind);
        public string ValueLabel => Kind == 2 ? "日期（YYYY-MM-DD）" : "当前值";
        public string PictureLabel => _picture?.AlternateText is { Length: > 0 } name ? name : "尚未选择图片";
        public string Summary => _active is { } active ? active.Control.DisplayText() : Value.Length == 0 ? Placeholder : Value;
        public string Message => _message;
        public string Title { get => _title; set => Set(ref _title, value ?? ""); }
        public string Tag { get => _tag; set => Set(ref _tag, value ?? ""); }
        public string Placeholder { get => _placeholder; set => Set(ref _placeholder, value ?? ""); }
        public string Value { get => _value; set => Set(ref _value, value ?? ""); }
        public string Choices
        {
            get => _choices;
            set
            {
                if (!Set(ref _choices, value ?? "")) return;
                UpdateChoices();
            }
        }
        public IReadOnlyList<string> ChoiceNames => _resolvedChoices.Select(choice => choice.DisplayName).ToArray();
        public int SelectedChoice { get => _selectedChoice; set => Set(ref _selectedChoice, value); }
        public string Store { get => _store; set => Set(ref _store, value ?? ""); }
        public string XPath { get => _xpath; set => Set(ref _xpath, value ?? ""); }
        public string Prefix { get => _prefix; set => Set(ref _prefix, value ?? ""); }
        public bool Required { get => _required; set => Set(ref _required, value); }
        public bool Checked { get => _checked; set => Set(ref _checked, value); }
        public bool Bold { get => _bold; set => Set(ref _bold, value); }
        public bool Italic { get => _italic; set => Set(ref _italic, value); }
        public int Lock { get => _lock; set => Set(ref _lock, value); }
        public int Kind
        {
            get => _kind;
            set
            {
                if (!Set(ref _kind, value)) return;
                Notify(nameof(ValueVisibility)); Notify(nameof(ValueLabel)); Notify(nameof(ChoicesVisibility)); Notify(nameof(CheckVisibility));
                Notify(nameof(PictureVisibility)); Notify(nameof(RichVisibility));
                ChoosePicture.Requery();
            }
        }

        private TextDocument? Document => _owner.Session?.Snapshot.Document as TextDocument;
        private bool Tracking => Document?.TrackTextRevisions == true;
        private bool Protected => Document?.EditingProtection?.IsActive == true;

        internal void Refresh(TextDocument document)
        {
            if (_documentId != document.Id)
            {
                _documentId = document.Id;
                Close();
                _active = null;
            }
            if (IsOpen && _active is { } old)
            {
                var current = Locations(document).FirstOrDefault(item => item.Control.Id == old.Control.Id);
                if (current.Control is null) Configure(null, old.Paragraph, old.Offset);
                else if (current.Control != old.Control) Configure(current, current.Paragraph, current.Offset);
                else { _active = current; _paragraph = current.Paragraph; _offset = current.Offset; }
            }
            Requery();
        }

        internal void Requery()
        {
            Notify(nameof(IsEditable)); Notify(nameof(IsReadOnly)); Notify(nameof(IsValueEditable)); Notify(nameof(IsValueReadOnly));
            Notify(nameof(DefinitionVisibility)); Notify(nameof(RemovalVisibility));
            Toggle.Requery(); New.Requery(); Apply.Requery(); Remove.Requery(); ChoosePicture.Requery();
        }

        internal void Close() { if (Set(ref _open, false, nameof(IsOpen))) Notify(nameof(Visibility)); }

        internal void Show(Guid id)
        {
            if (Document is not { } document || Locations(document).FirstOrDefault(item => item.Control.Id == id) is not { Control: not null } where || !Open())
                return;
            Configure(where, where.Paragraph, where.Offset);
        }

        private void SelectAtCaret(bool forceNew = false)
        {
            _owner.CommitPendingInput();
            if (Document is not { } document || !Open()) return;
            var range = _owner.ReadNavigationRange(document);
            ControlLocation? existing = null;
            if (!forceNew && range is { } at)
            {
                var found = Locations(document).FirstOrDefault(item => item.Paragraph == at.ParagraphId &&
                    (item.Offset == at.Start || at.Length == 0 && item.Offset + 1 == at.Start));
                if (found.Control is not null) existing = found;
            }
            Configure(existing, range?.ParagraphId ?? document.Paragraphs[0].Id, range?.Start ?? 0);
        }

        private bool Open()
        {
            var tools = _owner._tools;
            if (!tools.PageBands.Close() || !tools.Pictures.Close()) return false;
            tools.Navigation.Close(); tools.Sections.Close(); tools.Equations.Close();
            tools.Protection.Close();
            tools.MailMerge.Close();
            tools.Mailing.Close();
            tools.TablesVisible = false;
            _owner.CloseReferences();
            if (Set(ref _open, true, nameof(IsOpen))) Notify(nameof(Visibility));
            return true;
        }

        private void Configure(ControlLocation? active, Guid paragraph, int offset)
        {
            _active = active;
            _paragraph = paragraph;
            _offset = offset;
            var control = active?.Control;
            Kind = (int)(control?.Kind ?? TextControlKind.PlainText);
            Title = control?.Title ?? "";
            Tag = control?.Tag ?? "";
            Placeholder = control?.Placeholder ?? "";
            Required = control?.Required == true;
            Checked = control?.Checked == true;
            Lock = (int)(control?.Lock ?? TextControlLock.None);
            Store = control?.Binding?.StoreItemId.ToString("B") ?? "";
            XPath = control?.Binding?.XPath ?? "";
            Prefix = control?.Binding?.PrefixMappings ?? "";
            Choices = control is null ? "" : string.Join('\n', control.Choices.Select(choice => $"{choice.DisplayName}={choice.Value}"));
            SelectedChoice = Array.FindIndex(_resolvedChoices, choice => choice.Value == control?.Text);
            Value = control?.Kind switch
            {
                TextControlKind.Date => control.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "",
                TextControlKind.RichText => control.HasValue ? control.DisplayText() : "",
                _ => control?.Text ?? ""
            };
            Bold = control?.RichRuns.FirstOrDefault()?.Format.Bold == true;
            Italic = control?.RichRuns.FirstOrDefault()?.Format.Italic == true;
            _picture = control?.Picture;
            _asset = null;
            Notify(nameof(Heading)); Notify(nameof(TypeVisibility)); Notify(nameof(EditVisibility)); Notify(nameof(ExistingVisibility));
            Notify(nameof(PictureLabel)); Notify(nameof(Summary));
            SetMessage(control?.PreservedMarkup is not null ? "原生结构和缓存值随文档保留。" : control is { Required: true, HasValue: false } ? "此项尚待填写。" : "");
            Requery();
        }

        private void UpdateChoices()
        {
            string? selected = SelectedChoice >= 0 && SelectedChoice < _resolvedChoices.Length ? _resolvedChoices[SelectedChoice].Value : null;
            _resolvedChoices = Choices.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line =>
                {
                    var pair = line.Split('=', 2, StringSplitOptions.TrimEntries);
                    return new TextControlChoice(pair[0], pair[^1]);
                }).ToArray();
            Notify(nameof(ChoiceNames));
            SelectedChoice = Array.FindIndex(_resolvedChoices, choice => choice.Value == selected);
        }

        private void Commit()
        {
            if (_paragraph is not { } paragraph || !(IsEditable || IsValueEditable)) return;
            var old = _active?.Control;
            var kind = old?.Kind ?? (TextControlKind)Kind;
            var control = old ?? new TextContentControl(Guid.NewGuid(), kind);
            TextControlBinding? binding = null;
            if (Store.Length != 0 || XPath.Length != 0 || Prefix.Length != 0)
            {
                if (!Guid.TryParse(Store, out Guid id) || id == Guid.Empty || string.IsNullOrWhiteSpace(XPath))
                { SetMessage("请输入 XML 存储项的 GUID 和 XPath。"); return; }
                binding = new(id, XPath, Prefix.Length == 0 ? null : Prefix);
            }
            control = control with
            {
                Title = Title, Tag = Tag, Placeholder = Blank(Placeholder), PlaceholderPart = old?.Placeholder == Blank(Placeholder) ? old?.PlaceholderPart : null,
                Required = Required, Lock = (TextControlLock)Lock, Binding = binding
            };
            if (IsValueEditable)
            {
                switch (kind)
                {
                    case TextControlKind.Date:
                        if (Value.Length != 0 && !DateOnly.TryParseExact(Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                        { SetMessage("请输入 YYYY-MM-DD 格式的日期。"); return; }
                        control = control with { Date = Value.Length == 0 ? null : DateOnly.ParseExact(Value, "yyyy-MM-dd", CultureInfo.InvariantCulture) };
                        break;
                    case TextControlKind.CheckBox: control = control with { Checked = Checked }; break;
                    case TextControlKind.Picture: control = control with { Picture = _picture }; break;
                    case TextControlKind.DropDown:
                    case TextControlKind.ComboBox:
                        if (_resolvedChoices.Any(choice => choice.Value.Length == 0 || choice.DisplayName.Length == 0) ||
                            _resolvedChoices.Select(choice => choice.Value).Distinct(StringComparer.Ordinal).Count() != _resolvedChoices.Length)
                        { SetMessage("选项的显示名称和项值需要填写，且项值不能重复。"); return; }
                        string? selected = SelectedChoice >= 0 && SelectedChoice < _resolvedChoices.Length ? _resolvedChoices[SelectedChoice].Value : null;
                        control = control with { Choices = _resolvedChoices.ToImmutableArray(), Text = kind == TextControlKind.ComboBox ? Blank(Value) ?? selected : selected };
                        break;
                    case TextControlKind.RichText:
                        if (old is null || old.DisplayText() != Value || old.RichRuns.FirstOrDefault()?.Format.Bold != Bold ||
                            old.RichRuns.FirstOrDefault()?.Format.Italic != Italic)
                            control = control with { Text = null, RichRuns = Value.Length == 0 ? [] : [new TextRun(Value, new TextFormat(Bold: Bold, Italic: Italic))] };
                        break;
                    default: control = control with { Text = Blank(Value), Multiline = old?.Multiline == true || Value.Contains('\n') }; break;
                }
            }
            DocumentEdit edit = Protected && old is not null
                ? new FillTextContentControl(paragraph, old.Id,
                    new(control.Text, control.Date, control.Checked, control.RichRuns, control.Picture), _asset)
                : new SetParagraphContentControl(paragraph, control, old is null ? _offset : null, _asset);
            if (!_owner.Execute(edit)) return;
            _owner.NavigateTo(paragraph, _offset, 1);
            if (Document is { } updated && Locations(updated).FirstOrDefault(item => item.Control.Id == control.Id) is { Control: not null } location)
                Configure(location, location.Paragraph, location.Offset);

            static string? Blank(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
        }

        private void Delete()
        {
            if (_active is { } current && _owner.Execute(new DeleteParagraphContentControl(current.Paragraph, current.Control.Id)))
                Configure(null, current.Paragraph, current.Offset);
        }

        private async Task SelectPicture()
        {
            if (Window.GetWindow(_owner) is not { } window) return;
            var dialog = new Microsoft.Win32.OpenFileDialog { Title = "选择内容控件图片", Filter = "PNG 或 JPEG 图片|*.png;*.jpeg;*.jpg" };
            if (dialog.ShowDialog(window) != true) return;
            Guid? paragraph = _paragraph;
            try
            {
                var asset = await RasterAsset.OpenAsync(dialog.FileName);
                if (paragraph != _paragraph || !IsValueEditable) return;
                double width = Math.Min(160, asset.PixelWidth * .75);
                double height = width * asset.PixelHeight / asset.PixelWidth;
                if (height > 160) { width *= 160 / height; height = 160; }
                _asset = asset;
                _picture = new(_picture?.Id ?? Guid.NewGuid(), asset.Id, width, height, AlternateText: System.IO.Path.GetFileNameWithoutExtension(dialog.FileName));
                Notify(nameof(PictureLabel));
            }
            catch (Exception error) when (error is not OutOfMemoryException) { SetMessage(error.Message); }
        }

        private void Navigate(int delta)
        {
            if (Document is not { } document) return;
            var locations = Locations(document).ToArray();
            if (locations.Length == 0) return;
            int offset = _active is { } current ? Array.FindIndex(locations, candidate => candidate.Control.Id == current.Control.Id) : delta < 0 ? 0 : -1;
            var next = locations[(offset + delta + locations.Length) % locations.Length];
            _owner.NavigateTo(next.Paragraph, next.Offset, 1);
            Configure(next, next.Paragraph, next.Offset);
        }

        private void SetMessage(string message) { if (Set(ref _message, message, nameof(Message))) Notify(nameof(MessageVisibility)); }

        private static IEnumerable<ControlLocation> Locations(TextDocument document)
        {
            foreach (var paragraph in document.Paragraphs)
            {
                int offset = 0;
                foreach (var run in paragraph.Runs)
                {
                    if (run.ContentControl is { } control) yield return new(paragraph.Id, offset, control);
                    offset += run.Text.Length;
                }
            }
        }

        private static string TypeName(TextControlKind kind) => kind switch
        {
            TextControlKind.RichText => "富文本", TextControlKind.Date => "日期", TextControlKind.DropDown => "下拉列表",
            TextControlKind.ComboBox => "可输入下拉列表", TextControlKind.CheckBox => "复选框", TextControlKind.Picture => "图片",
            TextControlKind.RepeatingSection => "重复节", TextControlKind.Native => "原生内容控件", _ => "纯文本"
        };

        private readonly record struct ControlLocation(Guid Paragraph, int Offset, TextContentControl Control);
    }
}
