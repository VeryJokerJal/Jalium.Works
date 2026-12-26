using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.Works.Sdk.UI;
using static Jalium.Works.Sdk.UI.UiState;

namespace Jalium.Works.Notes;

public sealed partial class NotesWorkspace
{
    private sealed record LibraryRow(string Label, string Details, WorksCommand Select, bool Current = false);

    private void ClearCredentials()
    {
        if (GetTemplateChild("PART_SectionPassword") is PasswordBox password) password.Password = "";
        if (GetTemplateChild("PART_PasswordAgain") is PasswordBox again) again.Password = "";
    }

    private void FocusLibrary(string name) => Dispatcher.BeginInvoke(() =>
    {
        if (_disposed || !IsVisible || _state.Working) return;
        UpdateLayout();
        if (GetTemplateChild(name) is FrameworkElement { IsVisible: true } target)
        {
            target.Focus();
            if (target is TextBox field) field.SelectAll();
        }
    });

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled || _disposed || InputMethod.IsComposing) return;
        if (!_state.PanelOpen)
        {
            if (e.KeyboardModifiers == ModifierKeys.Control && _state.Session is not null)
            {
                switch (e.Key)
                {
                    case Key.F:
                        _state.Expand(null, refocus: false);
                        _state.Browse(true);
                        FocusLibrary("PART_SearchNotes");
                        break;
                    case Key.N: _state.OnLibraryAction("New"); break;
                    case Key.H when _state.HasPage: _state.OnLibraryAction("History"); break;
                    case Key.S: _state.Commit.Execute(null); break;
                    default: return;
                }
            }
            else if (e.KeyboardModifiers == ModifierKeys.None && e.OriginalSource is TextBox tag &&
                tag == GetTemplateChild("PART_ObjectTag") && e.Key is Key.Enter or Key.Escape)
            {
                if (e.Key == Key.Enter) _state.AddTag.Execute(null);
                else _state.Tag = "";
            }
            else if (e.Key == Key.Escape && _state.ExpandedCard is not null) _state.Expand(null);
            else if (e.Key == Key.Escape && _state.Query.Length > 0) _state.Query = "";
            else if (e.Key == Key.Escape && _state.Browsing) _state.Browse(false);
            else return;
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape)
        {
            _state.OnLibraryAction("Dismiss");
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && e.KeyboardModifiers == ModifierKeys.None &&
            e.OriginalSource is TextBox field && field == GetTemplateChild("PART_VoiceText"))
        {
            _state.OnLibraryAction("VoiceAdd");
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && (e.KeyboardModifiers == ModifierKeys.Control ||
            e.OriginalSource is PasswordBox or TextBox && e.KeyboardModifiers == ModifierKeys.None))
        {
            _state.OnLibraryAction("Submit");
            e.Handled = true;
        }
    }

    private sealed partial class WorkspaceState
    {
        private bool _working;
        private string _panel = "", _origin = "", _error = "", _input = "";
        private Guid? _target;
        private double _width = 1110;
        private bool _browse;

        internal void Fit(double width)
        {
            if (!double.IsFinite(width) || width <= 0 || Math.Abs(_width - width) < .1) return;
            _width = width;
            if (!Narrow) _browse = false;
            LayoutChanged();
        }

        private void LayoutChanged()
        {
            foreach (var name in new[] { nameof(TitleColumns), nameof(TitleRows), nameof(TitleSize), nameof(TitlePadding), nameof(AttachmentLabel),
                nameof(RailWidth), nameof(ShowRail), nameof(ShowToggle), nameof(PageVisibility),
                nameof(BlankPage), nameof(ShowIcons), nameof(ShowCaptions), nameof(PanelWidth), nameof(TimelineWidth),
                nameof(TimelineRow), nameof(DetailColumn), nameof(DetailMargin), nameof(TimelineHeight), nameof(ListHeight) }) Notify(name);
        }

        private bool Narrow => _width < 700;
        internal bool Browsing => Narrow && _browse;
        private bool Compact => _width < 830;
        public Visibility ShowRail => Visible(!Narrow || Browsing);
        public Visibility ShowToggle => Visible(Narrow);
        public Visibility ShowIcons => Visible(Compact);
        public Visibility ShowCaptions => Visible(!Compact);
        public int TitleColumns => TimelineRow == 1 ? 3 : 1;
        public int TitleRows => TimelineRow == 1 ? 1 : 2;
        public double TitleSize => TimelineRow == 1 ? 20 : 24;
        public Thickness TitlePadding => TimelineRow == 1 ? new(12, 8, 12, 7) : new(23, 12, 18, 9);
        public string AttachmentLabel => _width < 435 ? "附件" : "图片或附件";
        public int TimelineRow => _width < 562 ? 1 : 0;
        public int DetailColumn => 1 - TimelineRow;
        public Thickness DetailMargin => TimelineRow == 0 ? new(14, 0, 0, 0) : new(0, 10, 0, 0);
        public double TimelineHeight => TimelineRow == 0 ? 230 : 316;
        public double ListHeight => TimelineRow == 0 ? 230 : 110;
        public double TimelineWidth => TimelineRow == 0 ? 210 : PanelWidth - 48;

        internal void Browse(bool open)
        {
            if (!Narrow || _browse == open) return;
            _browse = open;
            LayoutChanged();
            _owner.FocusLibrary(open ? "PART_NoteTree" : HasPage ? "PART_BrowseNotes" : "PART_BlankAction");
        }

        internal NotesNode? CurrentSection => Session is { } s ?
            Ancestors(s.Snapshot, _selected?.Node.Id).FirstOrDefault(n => n.Kind == NotesNodeKind.Section)
            ?? Ancestors(s.Snapshot, _pageId).FirstOrDefault(n => n.Kind == NotesNodeKind.Section) : null;
        private bool Locked => CurrentSection is { } section && Session!.Snapshot.LockedSections.Any(s => s.SectionId == section.Id);
        private bool Opened => CurrentSection is { } section && Session!.Snapshot.UnlockedSections.Contains(section.Id);
        public bool HasSection => CurrentSection is not null;
        public bool HasPage => _pageId.HasValue;
        public string ProtectionLabel => Locked ? "解锁分区" : Opened ? "锁定分区" : "保护分区";
        public string SectionTitle => CurrentSection?.Title ?? "";
        public string TrashLabel => Session is { } session && NotesSdk.RecycleBin(session.Snapshot).Length is > 0 and var count
            ? $"回收站   {count}" : "回收站";
        public string BlankIcon => Locked ? "\uE72E" : "\uE7C3";
        public string BlankTitle => Session is null ? "笔记工作区" : Locked ? $"{SectionTitle} 已锁定" : "这里还没有页面";
        public string BlankHint => Session is null ? Status : Locked ? "输入分区密码后，才能查看正文、附件和历史版本。" : "新建一页，开始记录文字、表格或手写笔记。";
        public string BlankAction => Session is null ? "重新读取" : Locked ? "解锁分区" : "新建页面";
        public Visibility BlankPage => Visible(!HasPage && !Browsing);
        public double RailWidth => Narrow ? _width : _width < 1010 ? 218 : 250;
        public WorksCommand Library { get; }
        public string PanelError { get => _error; set { if (Set(ref _error, value)) Notify(nameof(ErrorVisibility)); } }
        public Visibility ErrorVisibility => Visible(_error.Length > 0);
        public string Entry { get => _input; set => Set(ref _input, value ?? ""); }
        public bool Working
        {
            get => _working;
            private set
            {
                if (Set(ref _working, value))
                {
                    Notify(nameof(Idle));
                    Notify(nameof(WorkHint));
                }
            }
        }
        public bool Idle => !Working;
        public Visibility WorkHint => Visible(Working);
        public bool PanelOpen => _panel.Length > 0;
        public bool CanNavigate => !PanelOpen && _expandedCard is null;
        public bool CanWriteExpanded => !PanelOpen;
        public Visibility Panel => Visible(PanelOpen);
        public Visibility NewPanel => Visible(_panel == "New");
        public Visibility ManagePanel => Visible(_panel == "Manage");
        public Visibility CanMovePage => Visible(_selected?.Node.Kind == NotesNodeKind.Page && _destinations.Length > 0);
        public Visibility CanTrashPage => Visible(_selected?.Node.Kind == NotesNodeKind.Page);
        public Visibility CopyPanel => Visible(_panel == "Copy");
        public Visibility SecurityPanel => Visible(_panel is "Protect" or "Unlock" or "Lock" or "Remove");
        public Visibility NeedsPassword => Visible(_panel is "Protect" or "Unlock" or "Remove");
        public Visibility NeedsRepeat => Visible(_panel == "Protect");
        public Visibility MayRemove => Visible(_panel == "Lock");
        public Visibility TimelinePanel => Visible(_panel is "History" or "Bin");
        public Visibility SaveVersionPanel => Visible(_panel == "History");
        public Visibility Confirmation => Visible(_panel is "Trash" or "Purge" or "DeleteVersion");
        public Visibility EmptyTimeline => Visible(Timeline.Length == 0);
        public Visibility HasTimeline => Visible(Timeline.Length != 0);
        public LibraryRow[] Timeline { get; private set; } = [];
        public LibraryRow[] NewTypes { get; private set; } = [];
        public LibraryRow[] MoveTargets { get; private set; } = [];
        public string Details { get; private set; } = "";
        public string DetailTitle { get; private set; } = "";
        public string EmptyTitle => _panel == "History" ? "还没有历史版本" : "回收站是空的";
        public string EmptyHelp => _panel == "History" ? "保存一个版本，随时回到这一刻的页面。" : "移入回收站的页面及子页可以在这里恢复。";
        public string RestoreLabel => _panel == "History" ? "恢复此版本" : "恢复页面";
        public string RemoveLabel => _panel == "History" ? "删除版本" : "永久删除";
        public string PanelTitle => _panel switch
        {
            "ParagraphLink" => "段落链接", "Voice" => VoiceHeading, "Sync" => "核对笔记版本", "New" => "新建笔记", "Copy" => "分享与导出", "Manage" => "管理所选项目", "History" => "历史版本",
            "Transfer" => _import is null ? "导出确认" : "导入报告",
            "Bin" => "回收站", "Protect" => "保护分区", "Unlock" => "解锁分区", "Remove" => "移除分区密码",
            "Lock" => "锁定分区", "Trash" => "移入回收站", "Purge" => "永久删除页面",
            "DeleteVersion" => "删除历史版本", _ => ""
        };
        public double PanelWidth => Math.Max(260, Math.Min(_width - 24,
            _panel switch { "History" or "Bin" => 614, "Voice" => 562, "Sync" => 532, "New" or "Transfer" => 490, _ => 422 }));
        public string PrimaryLabel => _panel switch
        {
            "Protect" => "设置密码并锁定", "Lock" => "保存并锁定", "Unlock" => "解锁",
            "Remove" => "确认移除密码", "Purge" => "永久删除", "DeleteVersion" => "删除版本", _ => "移入回收站"
        };
        public string SecurityMessage => _panel switch
        {
            "Protect" => "密码至少 8 个字符。页面、附件和历史版本将加密，分区名仍可见。请妥善保管密码，丢失后无法找回。",
            "Lock" => "保存后，分区页面将从导航、画布和搜索结果中隐藏。下次访问需要输入密码。",
            "Remove" => "请再次输入密码。移除后，此分区将以明文保存到本地文件。",
            _ => "解锁只对当前会话生效。编辑和自动保存时，文件中的分区内容仍会加密。"
        };
        public string ConfirmationMessage => _panel switch
        {
            "Trash" => "页面、子页、附件和历史版本将一起移入回收站，之后可以恢复。",
            "Purge" => "该页及子页的内容和历史版本将永久删除。此操作无法撤销。",
            _ => "此版本将永久删除。当前页面内容不会改变。"
        };

        private void LibraryChanged()
        {
            foreach (var name in new[] { nameof(HasPage), nameof(HasSection), nameof(ProtectionLabel), nameof(SectionTitle),
                nameof(TrashLabel), nameof(BlankPage), nameof(BlankIcon), nameof(BlankTitle), nameof(BlankHint), nameof(BlankAction),
                nameof(CanMovePage), nameof(CanTrashPage), nameof(CanImport), nameof(PrivateCopy), nameof(FileSyncEntry) }) Notify(name);
        }

        private void ShowPanel(string panel, string? origin = null)
        {
            _owner.ClearCredentials();
            if (origin is not null) _origin = origin;
            _panel = panel;
            PanelError = "";
            foreach (var name in new[] { nameof(CanNavigate), nameof(CanWriteExpanded), nameof(Panel), nameof(PanelWidth), nameof(TimelineWidth), nameof(PanelTitle), nameof(NewPanel),
                nameof(LinkPanel), nameof(RemovableLink), nameof(VoicePanel), nameof(FileSyncPanel), nameof(TransferPanel), nameof(CanTransfer), nameof(TransferInfo), nameof(TransferTitle), nameof(TransferCommand),
                nameof(TransferMessage), nameof(PrivateCopy), nameof(ManagePanel), nameof(CopyPanel), nameof(SecurityPanel), nameof(NeedsPassword), nameof(NeedsRepeat),
                nameof(MayRemove), nameof(SecurityMessage), nameof(PrimaryLabel), nameof(Confirmation), nameof(ConfirmationMessage),
                nameof(TimelinePanel), nameof(SaveVersionPanel), nameof(EmptyTitle), nameof(EmptyHelp), nameof(RestoreLabel),
                nameof(RemoveLabel), nameof(DetailTitle), nameof(MoveTargets), nameof(NewTypes) }) Notify(name);
            if (!PanelOpen) return;
            _owner.FocusLibrary(panel switch
            {
                "ParagraphLink" => "PART_LinkAddress",
                "Voice" => _voiceClip is null ? "PART_VoiceBegin" : "PART_VoiceToggle",
                "New" => "PART_NewTitle", "Manage" => "PART_Rename", "History" => "PART_VersionName",
                "Protect" or "Unlock" or "Remove" => "PART_SectionPassword", "Lock" => "PART_SectionApply",
                _ => "PART_CloseLibrary"
            });
        }

        private void ResetLibrary()
        {
            _target = null;
            ClearTransfer();
            ResetSync();
            if (_panel == "Voice") ResetVoice();
            if (_panel == "ParagraphLink") ResetParagraphLink();
            DetailTitle = Details = Entry = "";
            Timeline = MoveTargets = NewTypes = [];
            Notify(nameof(Timeline));
            Notify(nameof(Details));
            ShowPanel("");
        }

        internal void Dismiss()
        {
            if (!PanelOpen || Working || !CloseVoice()) return;
            var target = _origin;
            var paragraph = _linkCard;
            bool resumeSave = _panel == "Sync" && !NeedsReview && Session is { HasPendingChanges: true };
            ResetLibrary();
            if (resumeSave) _owner.QueueSave();
            if (paragraph is not null) paragraph.FocusText(0);
            else if (target.Length > 0) _owner.FocusLibrary(target);
        }

        internal void OnLibraryAction(string action)
        {
            if (action == "Dismiss" && _recognitionRequest is not null) _recognitionRequest.Cancel();
            if (Working || _owner._disposed) return;
            if (action == "CollapseText") { Expand(null); return; }
            if (action == "Browse") { Browse(!Browsing); return; }
            if (Session is null) { if (action == "Blank") _ = _owner.LoadAsync(); return; }
            try
            {
                if (action == "Dismiss") { Dismiss(); return; }
                PanelError = "";
                if (!PanelOpen && !CommitPending()) return;
                if (action == "Blank") action = Locked ? "Protect" : "New";
                if (action == "Submit")
                    action = _panel switch { "New" => "Create", "Manage" => "Rename", "History" => "SaveVersion",
                        "Protect" or "Unlock" or "Lock" or "Remove" => "Secure",
                        "ParagraphLink" => "ApplyLink", "Voice" when NewClip && !_discard => "VoiceInsert", _ => "" };
                switch (action)
                {
                    case "New":
                        NewKind = HasSection && !Locked ? 3 : 2;
                        Entry = "";
                        ReadKinds();
                        ShowPanel("New", "PART_NewNote");
                        break;
                    case "Create" when _panel == "New":
                        long before = Session.Snapshot.Revision;
                        CreateNode(Entry);
                        if (Session.Snapshot.Revision != before) { Dismiss(); Browse(false); }
                        else PanelError = Status;
                        break;
                    case "Manage" when _selected is not null:
                        if (Locked) { OnLibraryAction("Protect"); break; }
                        Entry = _selected.Title;
                        MoveTargets = _destinations.Select((n, i) => new LibraryRow(n.Title, "", new(() => MoveTo(i)))).ToArray();
                        ShowPanel("Manage", "PART_ManageNote");
                        break;
                    case "Rename" when _panel == "Manage" && _selected is { } selected:
                        if (string.IsNullOrWhiteSpace(Entry)) { PanelError = "名称不能为空。"; return; }
                        if (!CollectAndCommit([new SetNotesNode(selected.Node with { Title = Entry.Trim() })]))
                            PanelError = Status;
                        else Dismiss();
                        break;
                    case "Trash" when _selected?.Node.Kind == NotesNodeKind.Page:
                        DetailTitle = _selected.Title;
                        ShowPanel("Trash");
                        break;
                    case "Confirm": ConfirmRemoval(); break;
                    case "Copy" when HasPage: ShowPanel("Copy", "PART_CopyNote"); break;
                    case "Sync": _ = ReviewFileAsync(); break;
                    case "AcceptSync" when _panel == "Sync": _ = AcceptFileAsync(); break;
                    case "SaveRecovery" when _panel == "Sync": _ = SaveSideFileAsync(true); break;
                    case "OpenChanges" when _panel == "Sync": _ = ChooseSourceAsync(false); break;
                    case "CreateChanges" when _panel == "Sync": _ = ChooseSourceAsync(true); break;
                    case "PrevChanges" when _panel == "Sync": ShowRows(-6); break;
                    case "NextChanges" when _panel == "Sync": ShowRows(6); break;
                    case "ApplyLink": ApplyLink(false); break;
                    case "Unlink": ApplyLink(true); break;
                    case "Voice": OpenVoicePanel(); break;
                    case string voice when voice.StartsWith("Voice", StringComparison.Ordinal): VoiceCommand(voice); break;
                    case "Import": _ = PickImportAsync(); break;
                    case "Transfer": _ = TransferAsync(); break;
                    case "Html": ReviewExport(NotesFormat.Html); break;
                    case "Pdf": ReviewExport(NotesFormat.Pdf); break;
                    case "Png": ReviewExport(NotesFormat.Png); break;
                    case "Package": ReviewExport(NotesFormat.PagePackage); break;
                    case "Link" when HasPage: CopyCurrentLink(); Dismiss(); break;
                    case "Text" when HasPage: CopyText(); Dismiss(); break;
                    case "Protect" when HasSection:
                        ShowPanel(Locked ? "Unlock" : Opened ? "Lock" : "Protect", "PART_ProtectSection");
                        break;
                    case "Remove" when Opened: ShowPanel("Remove"); break;
                    case "Secure": _ = SecureAsync(); break;
                    case "History" when HasPage:
                        Entry = "";
                        ShowPanel("History", "PART_History");
                        ReadTimeline();
                        break;
                    case "Bin":
                        ShowPanel("Bin", "PART_RecycleBin");
                        ReadTimeline();
                        break;
                    case "SaveVersion" when _panel == "History" && _pageId.HasValue:
                        var label = string.IsNullOrWhiteSpace(Entry) ? "手动保存" : Entry.Trim();
                        if (!CollectAndCommit([new SaveNotesPageVersion(_pageId.Value, label)])) PanelError = Status;
                        else { Entry = ""; ReadTimeline(); }
                        break;
                    case "Restore": Restore(); break;
                    case "RemoveEntry" when _target.HasValue && _panel is "Bin" or "History":
                        ShowPanel(_panel == "Bin" ? "Purge" : "DeleteVersion");
                        break;
                }
            }
            catch (Exception error) when (Expected(error))
            {
                if (PanelOpen) PanelError = error.Message;
                else Status = error.Message;
            }
        }

        private void ReadKinds()
        {
            string[] kinds = ["笔记本", "分区组", "分区", "页面", "子页"];
            NewTypes = new[] { 3, 4, 2, 1, 0 }.Select(index => new LibraryRow(kinds[index], "",
                new(() => { NewKind = index; ReadKinds(); }), index == NewKind)).ToArray();
            Notify(nameof(NewTypes));
        }

        private void MoveTo(int index)
        {
            if (_panel != "Manage" || _pageId is not { } page || index >= _destinations.Length) return;
            if (CollectAndCommit([new MoveNotesNode(page, _destinations[index].Id)])) Dismiss();
            else PanelError = Status;
        }

        private static bool Expected(Exception e) => e is InvalidDataException or IOException or InvalidOperationException or
            UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Text.Json.JsonException or
            System.Security.Cryptography.CryptographicException or OverflowException;
    }
}
