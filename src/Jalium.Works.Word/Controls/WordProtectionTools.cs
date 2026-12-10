using System.Collections.Immutable;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private sealed partial class ProtectionTools : Bindable
    {
        private readonly WordEditor _owner;
        private ImmutableArray<WordEditingTarget> _targets = [];
        private Guid? _selected;
        private TextEditingProtection? _settings;
        private bool _open;
        private bool _formatting;
        private int _selectedMode;
        private string _position = "";

        internal ProtectionTools(WordEditor owner)
        {
            _owner = owner;
            Toggle = new(() => { if (_open) Close(); else Open(); }, () => Document is not null);
            Apply = new(StartProtection, () => CanStartProtection);
            Stop = new(StopUnkeyedProtection, () => _owner.CanEdit && _settings is { IsActive: true, RequiresNativeUnlock: false });
            StopWithPassword = new(StopProtectionWithPassword, () => UnlockPasswordEnabled && HasSecret(_unlockPassword));
            CancelPasswordOperation = new(CancelPasswordWork, () => _passwordBusy);
            Add = new(AddRange, () => IsConfigurable);
            Remove = new(RemoveRange, () => IsConfigurable && _selected.HasValue);
            Previous = new(() => Navigate(-1), () => !_targets.IsEmpty);
            Next = new(() => Navigate(1), () => !_targets.IsEmpty);
            Fill = new(OpenField, () => _selected.HasValue && _targets.Any(target => target.Id == _selected && target.IsFormField && target.CanEdit));
        }

        public WorksCommand Toggle { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Stop { get; }
        public WorksCommand Add { get; }
        public WorksCommand Remove { get; }
        public WorksCommand Previous { get; }
        public WorksCommand Next { get; }
        public WorksCommand Fill { get; }
        public bool IsOpen => _open;
        public Visibility Visibility => UiState.Visible(_open);
        public bool IsConfigurable => _owner.CanEdit && !_passwordBusy && _settings is not { IsActive: true };
        public Visibility ConfigurationVisibility => UiState.Visible(_settings is not { IsActive: true });
        public Visibility RangeToolsVisibility => UiState.Visible(_settings is not { IsActive: true });
        public Visibility StopVisibility => UiState.Visible(_settings is { IsActive: true, RequiresNativeUnlock: false });
        public Visibility FillVisibility => UiState.Visible(_settings is { IsActive: true, Mode: TextEditingMode.FillForms });
        public string State => _settings is { IsActive: true } protection ? Name(protection.Mode) : "编辑自由";
        public string PermissionSummary => _settings switch
        {
            { IsActive: true, RequiresNativeUnlock: true, CanVerifyPassword: false } =>
                "当前文档的保护方式已保留。请在支持该方式的应用中解除。",
            { IsActive: true, RequiresNativeUnlock: true } active when _unlockPassword is not null =>
                Detail(active.Mode) + " 请输入密码以停止保护。",
            { IsActive: true, RequiresNativeUnlock: true } => "停止保护需要密码。请使用提供密码输入的编辑限制窗格。",
            { IsActive: true } active => Detail(active.Mode),
            _ => "先添加需要开放的正文区域，再选择文档的编辑方式。"
        };
        public string TargetsHeading => FillVisibility == Visibility.Visible ? $"表单字段 · {_targets.Length}" : $"可编辑区域 · {_targets.Length}";
        public string Position { get => _position; private set => Set(ref _position, value); }
        public bool Formatting { get => _formatting; set => Set(ref _formatting, value); }
        public int SelectedMode { get => _selectedMode; set => Set(ref _selectedMode, value); }

        private TextDocument? Document => _owner.Session?.Snapshot.Document as TextDocument;
        private TextEditingMode DraftMode => SelectedMode switch
        {
            1 => TextEditingMode.FillForms, 2 => TextEditingMode.Comments, 3 => TextEditingMode.TrackedChanges, _ => TextEditingMode.ReadOnly
        };

        internal void Refresh(TextDocument document)
        {
            bool settingsChanged = _settings != document.EditingProtection;
            _settings = document.EditingProtection;
            _targets = WordSdk.EditingTargets(document);
            if (settingsChanged)
            {
                ClearPasswordBoxes();
                if (!_passwordBusy)
                {
                    UseProtectionPassword = false;
                    PasswordStatus = "";
                }
                if (_settings is { } protection)
                {
                    SelectedMode = protection.Mode switch { TextEditingMode.FillForms => 1, TextEditingMode.Comments => 2, TextEditingMode.TrackedChanges => 3, _ => 0 };
                    Formatting = protection.RestrictFormatting;
                }
            }
            UpdatePosition();
            Requery();
        }

        internal void Requery()
        {
            Notify(nameof(IsConfigurable)); Notify(nameof(ConfigurationVisibility)); Notify(nameof(RangeToolsVisibility));
            Notify(nameof(StopVisibility)); Notify(nameof(FillVisibility)); Notify(nameof(State)); Notify(nameof(PermissionSummary));
            Notify(nameof(TargetsHeading));
            Toggle.Requery(); Stop.Requery(); Add.Requery(); Remove.Requery(); Previous.Requery(); Next.Requery(); Fill.Requery();
            RequeryPasswords();
        }

        internal void Close()
        {
            if (Set(ref _open, false, nameof(IsOpen))) Notify(nameof(Visibility));
            ResetPasswordInput();
        }

        private void Open()
        {
            if (!_owner.TryCommitPendingInput() || Document is not { } document) return;
            var tools = _owner._tools;
            if (!tools.PageBands.Close() || !tools.Pictures.Close()) return;
            tools.Navigation.Close(); tools.Sections.Close(); tools.Equations.Close(); tools.ContentControls.Close();
            tools.MailMerge.Close();
            tools.Mailing.Close();
            tools.TablesVisible = false;
            _owner.CloseReferences();
            Refresh(document);
            if (Set(ref _open, true, nameof(IsOpen))) Notify(nameof(Visibility));
        }

        private void StopUnkeyedProtection()
        {
            if (_owner.TryCommitPendingInput() && _settings is { IsActive: true, RequiresNativeUnlock: false })
                _owner.Execute(new SetTextEditingProtection(null));
        }

        private void AddRange()
        {
            _owner.CommitPendingInput();
            if (Document is not { } document || _owner.ReadNavigationRange(document) is not { Length: > 0 } selection)
            {
                Position = "选中一段正文后再添加区域。";
                return;
            }
            var range = new TextEditableRange(Guid.NewGuid(), new(selection.ParagraphId, selection.Start),
                new(selection.ParagraphId, selection.Start + selection.Length));
            _selected = range.Id;
            if (_owner.Execute(new SetTextEditableRanges(document.EditableRanges.Add(range)))) UpdatePosition();
        }

        private void RemoveRange()
        {
            if (Document is not { } document || _selected is not { } id) return;
            _owner.Execute(new SetTextEditableRanges(document.EditableRanges.Where(range => range.Id != id).ToImmutableArray()));
        }

        private void Navigate(int delta)
        {
            if (_targets.IsEmpty || Document is not { } document) return;
            int index = FindSelected();
            if (index < 0) index = delta < 0 ? 0 : -1;
            var target = _targets[(index + delta + _targets.Length) % _targets.Length];
            _selected = target.Id;
            var paragraph = document.Paragraphs.First(item => item.Id == target.Start.ParagraphId);
            int end = target.End.ParagraphId == paragraph.Id ? target.End.Offset : paragraph.Text.Length;
            _owner.NavigateTo(paragraph.Id, target.Start.Offset, end - target.Start.Offset);
            UpdatePosition();
            Remove.Requery(); Fill.Requery();
        }

        private void OpenField()
        {
            if (_selected is not { } id) return;
            Close();
            _owner._tools.ContentControls.Show(id);
        }

        private void UpdatePosition()
        {
            int index = FindSelected();
            Position = index < 0 ? (_targets.IsEmpty ? "本页签暂无可定位的区域。" : "使用箭头定位到文档中的区域。") :
                $"{index + 1} / {_targets.Length} · {_targets[index].Label}";
        }

        private int FindSelected() => _selected is { } id ? DocumentValidation.FindIndex(_targets, target => target.Id == id) : -1;

        private static string Name(TextEditingMode mode) => mode switch
        {
            TextEditingMode.ReadOnly => "只读及指定区域", TextEditingMode.FillForms => "仅填写表单", TextEditingMode.Comments => "仅批注",
            TextEditingMode.TrackedChanges => "强制记录修订", TextEditingMode.None => "限制格式", _ => "原生编辑限制"
        };

        private static string Detail(TextEditingMode mode) => mode switch
        {
            TextEditingMode.ReadOnly => "正文中的开放区域允许编辑，其他内容已锁定。",
            TextEditingMode.FillForms => "可在表单字段中输入，字段定义和正文已锁定。",
            TextEditingMode.Comments => "可新增和回复批注，正文已锁定。",
            TextEditingMode.TrackedChanges => "正文改动会记录为修订。接受与拒绝操作在解除保护后可用。",
            TextEditingMode.None => "普通文字编辑和批注可用，格式已锁定。",
            _ => "文档受外部规则保护。"
        };
    }
}
