using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using Jalium.UI;
using Jalium.UI.Automation;
using Jalium.UI.Documents;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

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

    private sealed class ContentControlTools : Bindable, IDisposable
    {
        private readonly WordEditor _owner;
        private readonly LatestUiRequest _valueChecks = new();
        private long _valueDraft;
        private bool _checkingValue;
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
            Apply = new(Commit, () => IsOpen && !_checkingValue && (IsEditable || IsValueEditable) && _paragraph is not null);
            Remove = new(Delete, () => _active is { Control.AllowsRemoval: true } && _owner.CanEdit && !Tracking && !Protected);
            ChoosePicture = new(() => _ = SelectPicture(), () => !_checkingValue && IsValueEditable && Kind == (int)TextControlKind.Picture);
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
        public string ApplyLabel => _checkingValue ? "正在检查…" : Protected ? "应用字段值" : "应用控件";
        public string Title { get => _title; set => Set(ref _title, value ?? ""); }
        public string Tag { get => _tag; set => Set(ref _tag, value ?? ""); }
        public string Placeholder { get => _placeholder; set => Set(ref _placeholder, value ?? ""); }
        public string Value { get => _value; set => SetValueDraft(ref _value, value ?? ""); }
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
        public int SelectedChoice { get => _selectedChoice; set => SetValueDraft(ref _selectedChoice, value); }
        public string Store { get => _store; set => Set(ref _store, value ?? ""); }
        public string XPath { get => _xpath; set => Set(ref _xpath, value ?? ""); }
        public string Prefix { get => _prefix; set => Set(ref _prefix, value ?? ""); }
        public bool Required { get => _required; set => Set(ref _required, value); }
        public bool Checked { get => _checked; set => SetValueDraft(ref _checked, value); }
        public bool Bold { get => _bold; set => SetValueDraft(ref _bold, value); }
        public bool Italic { get => _italic; set => SetValueDraft(ref _italic, value); }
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
                if (current.Control is null)
                {
                    bool checking = _checkingValue;
                    Configure(null, old.Paragraph, old.Offset);
                    if (checking) SetMessage("此内容控件已移除，字段值未提交。");
                }
                else if (current.Control != old.Control)
                {
                    bool checking = _checkingValue;
                    Configure(current, current.Paragraph, current.Offset);
                    if (checking) SetMessage("此内容控件已更新，请检查字段值后重新应用。");
                }
                else { _active = current; _paragraph = current.Paragraph; _offset = current.Offset; }
            }
            Requery();
        }

        internal void Requery()
        {
            Notify(nameof(IsEditable)); Notify(nameof(IsReadOnly)); Notify(nameof(IsValueEditable)); Notify(nameof(IsValueReadOnly));
            Notify(nameof(DefinitionVisibility)); Notify(nameof(RemovalVisibility)); Notify(nameof(ApplyLabel));
            Toggle.Requery(); New.Requery(); Apply.Requery(); Remove.Requery(); ChoosePicture.Requery();
        }

        internal void Close()
        {
            CancelValueCheck();
            if (Set(ref _open, false, nameof(IsOpen))) Notify(nameof(Visibility));
            Apply.Requery();
        }

        public void Dispose()
        {
            Close();
            _valueChecks.Dispose();
        }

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
            CancelValueCheck();
            _valueDraft++;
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
            Set(ref _choices, control is null ? "" : string.Join('\n', control.Choices.Select(choice => $"{choice.DisplayName}={choice.Value}")), nameof(Choices));
            UpdateChoices();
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
            _resolvedChoices = Protected && _active is { } field ? field.Control.Choices.ToArray()
                : Choices.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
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
            if (!IsOpen || _checkingValue || _paragraph is not { } paragraph || !(IsEditable || IsValueEditable)) return;
            if (Protected)
            {
                CommitProtectedValue();
                return;
            }

            var old = _active?.Control;
            var control = old ?? new TextContentControl(Guid.NewGuid(), (TextControlKind)Kind);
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
                if (ReadValue(control, old, editChoices: true) is not { } edited) return;
                control = edited;
            }
            if (_owner.Execute(new SetParagraphContentControl(paragraph, control, old is null ? _offset : null, _asset)))
                FinishEdit(paragraph, _offset, control.Id);
        }

        private void CommitProtectedValue()
        {
            if (_owner.Session is not { IsReadOnly: false } session || _active is not { } active || !IsValueEditable) return;
            long draft = _valueDraft;
            if (!_owner.TryCommitPendingInput())
            {
                if (IsCurrentDraft(session, active.Control.Id, draft)) SetMessage("请先完成当前输入，再应用此字段值。");
                return;
            }
            if (!IsCurrentDraft(session, active.Control.Id, draft) || !Protected || !IsValueEditable)
            {
                if (IsOpen && ReferenceEquals(_owner.Session, session) && _active?.Control.Id == active.Control.Id)
                    SetMessage("此内容控件已更新，请检查字段值后重新应用。");
                return;
            }

            var snapshot = session.Snapshot;
            if (snapshot.Document is not TextDocument document) return;
            var field = Locations(document).FirstOrDefault(item => item.Control.Id == active.Control.Id);
            if (field.Control != active.Control)
            {
                SetMessage("此内容控件已更新，请检查字段值后重新应用。");
                return;
            }
            if (ReadValue(field.Control, field.Control, editChoices: false) is not { } edited) return;
            TextContentControlValue value = edited.Kind switch
            {
                TextControlKind.Date => new(Date: edited.Date),
                TextControlKind.CheckBox => new(Checked: edited.Checked),
                TextControlKind.Picture => new(Picture: edited.Picture),
                TextControlKind.RichText => new(Text: edited.Text, RichRuns: edited.RichRuns),
                _ => new(Text: edited.Text)
            };
            var edit = new FillTextContentControl(field.Paragraph, edited.Id, value, edited.Kind == TextControlKind.Picture ? _asset : null);
            _ = CheckAndCommitValueAsync(session, snapshot, field, draft, edit);
        }

        private async Task CheckAndCommitValueAsync(DocumentSession session, DocumentSnapshot snapshot, ControlLocation field,
            long draft, FillTextContentControl edit)
        {
            using var request = _valueChecks.Begin();
            if (request is null) return;
            SetCheckingValue(true);
            SetMessage("正在检查字段值…");

            WordEditPreflight? preflight = null;
            string? failure = null;
            try { preflight = await WordSdk.PreflightEditAsync(session, snapshot, edit, request.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { return; }
            catch (Exception error) when (error is not OutOfMemoryException) { failure = error.Message; }

            await UiState.PublishAsync(_owner.Dispatcher, request, () =>
            {
                SetCheckingValue(false);
                if (!IsCurrentDraft(session, field.Control.Id, draft)) return;
                if (session.Snapshot.Revision != snapshot.Revision || !Protected || !IsValueEditable)
                {
                    SetMessage("文档已更新，字段值未提交。请检查后重试。");
                    return;
                }
                if (_owner.HasPendingInput)
                {
                    SetMessage("请先完成当前输入，再应用此字段值。");
                    return;
                }
                if (preflight is not { IsReady: true } approved)
                {
                    var message = failure ?? preflight?.Diagnostic?.Message ?? "当前字段值无法提交。";
                    if (preflight?.ConflictTargetId is { } conflict && snapshot.Document is TextDocument document &&
                        TextContentControls.Controls(document.Paragraphs, document.Tables)
                            .FirstOrDefault(control => control.Id == conflict) is { Title.Length: > 0 } linked)
                        message = $"该值会修改受保护的关联字段「{linked.Title}」。";
                    SetMessage(message);
                    return;
                }

                try
                {
                    var result = WordSdk.ApplyEditWithPreflight(session, approved);
                    if (!IsOpen || !ReferenceEquals(_owner.Session, session)) return;
                    if (result.Changed)
                    {
                        FinishEdit(field.Paragraph, field.Offset, field.Control.Id);
                        if (Message.Length == 0) SetMessage("已应用字段值。");
                    }
                    else SetMessage("字段值保持不变。");
                }
                catch (EditConflictException) { SetMessage("文档已更新，字段值未提交。请检查后重试。"); }
                catch (Exception error) when (error is not OutOfMemoryException) { SetMessage(error.Message); }
            }).ConfigureAwait(false);
        }

        private TextContentControl? ReadValue(TextContentControl control, TextContentControl? old, bool editChoices)
        {
            switch (control.Kind)
            {
                case TextControlKind.Date:
                    if (Value.Length == 0) return control with { Date = null };
                    if (DateOnly.TryParseExact(Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                        return control with { Date = date };
                    SetMessage("请输入 YYYY-MM-DD 格式的日期。");
                    return null;
                case TextControlKind.CheckBox:
                    return control with { Checked = Checked };
                case TextControlKind.Picture:
                    return control with { Picture = _picture };
                case TextControlKind.DropDown:
                case TextControlKind.ComboBox:
                    var choices = editChoices ? _resolvedChoices.ToImmutableArray() : control.Choices;
                    if (editChoices && (choices.Any(choice => choice.Value.Length == 0 || choice.DisplayName.Length == 0) ||
                        choices.Select(choice => choice.Value).Distinct(StringComparer.Ordinal).Count() != choices.Length))
                    {
                        SetMessage("选项的显示名称和项值需要填写，且项值不能重复。");
                        return null;
                    }
                    string? selected = SelectedChoice >= 0 && SelectedChoice < _resolvedChoices.Length ? _resolvedChoices[SelectedChoice].Value : null;
                    return control with { Choices = choices, Text = control.Kind == TextControlKind.ComboBox ? Blank(Value) ?? selected : selected };
                case TextControlKind.RichText:
                    if (old is not null && old.DisplayText() == Value && old.RichRuns.FirstOrDefault()?.Format.Bold == Bold &&
                        old.RichRuns.FirstOrDefault()?.Format.Italic == Italic) return control;
                    return control with { Text = null, RichRuns = Value.Length == 0 ? [] : [new TextRun(Value, new TextFormat(Bold: Bold, Italic: Italic))] };
                default:
                    return control with { Text = Blank(Value), Multiline = old?.Multiline == true || Value.Contains('\n') };
            }
        }

        private void FinishEdit(Guid paragraph, int offset, Guid control)
        {
            _owner.NavigateTo(paragraph, offset, 1);
            if (Document is { } updated && Locations(updated).FirstOrDefault(item => item.Control.Id == control) is { Control: not null } location)
                Configure(location, location.Paragraph, location.Offset);
        }

        private static string? Blank(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

        private bool IsCurrentDraft(DocumentSession session, Guid field, long draft) =>
            IsOpen && ReferenceEquals(_owner.Session, session) && _active?.Control.Id == field && _valueDraft == draft;

        private void SetValueDraft<T>(ref T field, T value, [CallerMemberName] string? property = null)
        {
            if (Set(ref field, value, property)) ValueDraftChanged();
        }

        private void ValueDraftChanged()
        {
            _valueDraft++;
            if (!_checkingValue) return;
            CancelValueCheck();
            SetMessage("字段值已更改，请重新应用。");
        }

        private void CancelValueCheck()
        {
            _valueChecks.Cancel();
            SetCheckingValue(false);
        }

        private void SetCheckingValue(bool checking)
        {
            if (!Set(ref _checkingValue, checking, nameof(ApplyLabel))) return;
            Apply.Requery();
            ChoosePicture.Requery();
        }

        private void Delete()
        {
            if (_active is { } current && _owner.Execute(new DeleteParagraphContentControl(current.Paragraph, current.Control.Id)))
                Configure(null, current.Paragraph, current.Offset);
        }

        private async Task SelectPicture()
        {
            if (Window.GetWindow(_owner) is not { } window || _owner.Session is not { } session) return;
            long draft = _valueDraft;
            var dialog = new Microsoft.Win32.OpenFileDialog { Title = "选择内容控件图片", Filter = "PNG 或 JPEG 图片|*.png;*.jpeg;*.jpg" };
            if (dialog.ShowDialog(window) != true) return;
            try
            {
                var asset = await RasterAsset.OpenAsync(dialog.FileName);
                if (!CanUsePicture()) return;
                double width = Math.Min(160, asset.PixelWidth * .75);
                double height = width * asset.PixelHeight / asset.PixelWidth;
                if (height > 160) { width *= 160 / height; height = 160; }
                _asset = asset;
                _picture = new(_picture?.Id ?? Guid.NewGuid(), asset.Id, width, height, AlternateText: System.IO.Path.GetFileNameWithoutExtension(dialog.FileName));
                ValueDraftChanged();
                Notify(nameof(PictureLabel));
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (CanUsePicture()) SetMessage(error.Message);
            }

            bool CanUsePicture() => IsOpen && ReferenceEquals(_owner.Session, session) && _valueDraft == draft && IsValueEditable;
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
