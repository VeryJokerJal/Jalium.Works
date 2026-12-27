using Jalium.UI;
using Jalium.UI.Input;

namespace Jalium.Works.Mail;

public sealed partial class MailWorkspace
{
    private void OnMailboxSize(object sender, SizeChangedEventArgs args) => _view.ResizeMailbox(args.NewSize.Width);

    private void MailKeys(object sender, KeyEventArgs e)
    {
        if (e.Handled || InputMethod.IsComposing || _view.Rules.IsOpen || _view.Delegating) return;
        if (_view.Protection.IsOpen)
        {
            if (e.OriginalSource is Jalium.UI.Controls.ComboBox { IsDropDownOpen: true }) return;
            if (e.Key == Key.Escape) _view.Protection.Back.Execute(null);
            if (e.Key == Key.Escape || e.Key == Key.Enter && e.IsControlDown) e.Handled = true;
            return;
        }
        WorksCommand? action = null;
        if (_view.Migration.IsOpen)
        {
            var panel = _view.Migration;
            action = e.Key switch
            {
                Key.Escape => panel.Busy ? panel.Stop : panel.Back,
                Key.O when e.IsControlDown => panel.Choose,
                Key.S when e.IsControlDown => panel.Export,
                Key.Enter when e.IsControlDown && !panel.HasReport => panel.Start,
                _ => null
            };
        }
        else if (e.Key == Key.Escape && _view.ExpandedTools) action = _view.ToggleMailboxTools;
        else if (e.Key == Key.Escape && _view.MoreReaderActions) action = _view.ToggleReaderActions;
        else if (e.Key == Key.Escape && _view.CanReturnToList) action = _view.NavigateMailbox;
        if (action is null || !action.CanExecute(null)) return;
        action.Execute(null);
        e.Handled = true;
    }

    private sealed partial class MailView
    {
        private double _width = 1200;
        private bool _navigation, _preferList;
        private bool HideRail => _width < 900;
        private bool Single => _width < 730;
        private bool Reading => !_preferList && (_selected is not null || _draft is not null);
        private bool NavOpen => HideRail && _navigation;
        internal bool CanReturnToList => NavOpen || Single && Reading && !_outboxOpen;
        public WorksCommand NavigateMailbox { get; }
        public WorksCommand ToggleReaderActions { get; }
        private double ReaderWidth => Single ? _width : _width - MessageListWidth - (HideRail ? 0 : NavigationWidth);
        public WorksCommand ToggleMailboxTools { get; }
        public bool ExpandedTools { get; private set; }
        private bool CompactDraft => _width < 620 && _draft is not null && Reading && !NavOpen && !_outboxOpen;
        public Visibility DraftToolsVisibility => UiState.Visible(CompactDraft);
        public Visibility TopActionsVisibility => UiState.Visible(!CompactDraft || ExpandedTools);
        public string MailToolLabel => ExpandedTools ? "收起工具" : "邮箱工具";

        private Task ToggleMailboxBar()
        {
            ExpandedTools = !ExpandedTools;
            RefreshMailboxLayout();
            _owner.FocusMailPart("DraftTools");
            return Task.CompletedTask;
        }

        public bool MoreReaderActions { get; private set; }
        public string MoreLabel => MoreReaderActions ? "收起" : "更多";
        public double MailSubjectSize => ReaderWidth < 460 ? 21 : 25;
        public Visibility ExtraActions => UiState.Visible(MoreReaderActions || ReaderWidth >= 895);
        public Visibility MoreVisibility => UiState.Visible(ReaderWidth < 895);
        public Visibility ArchiveVisibility => UiState.Visible(_selected?.Item.Folder != MailFolder.Archive);
        public Visibility QuickTasksVisibility => UiState.Visible(ReaderWidth >= 590);
        public Visibility OtherTasksVisibility => UiState.Visible(ReaderWidth < 590 && MoreReaderActions);

        private Task ToggleActions()
        {
            MoreReaderActions = !MoreReaderActions;
            RefreshMailboxLayout();
            _owner.FocusMailPart("MoreMail");
            return Task.CompletedTask;
        }
        public string MailNavLabel => CanReturnToList ? "返回" : "文件夹";
        public string MailNavName => NavOpen ? "返回邮件" : CanReturnToList ? "返回邮件列表" : "文件夹与邮箱账户";
        public double NavigationWidth => HideRail ? _width : 155;
        public double MessageListWidth => Single ? _width : 290;
        public Visibility MailPageVisibility => UiState.Visible(!Rules.IsOpen && !Migration.IsOpen && !Protection.IsOpen && !Delegating);
        public Visibility MailNavVisibility => UiState.Visible(HideRail);
        public Visibility FolderRailVisibility => UiState.Visible(!HideRail || NavOpen);
        public Visibility ListVisibility => UiState.Visible(!NavOpen && !_outboxOpen && (!Single || !Reading));
        public Visibility ReadingVisibility => UiState.Visible(!NavOpen && !_outboxOpen && (!Single || Reading));

        internal void ResizeMailbox(double width)
        {
            if (width <= 0 || !double.IsFinite(width)) return;
            _width = width;
            if (ReaderWidth >= 895) MoreReaderActions = false;
            if (!CompactDraft) ExpandedTools = false;
            Migration.Resize(width);
            if (!HideRail) _navigation = false;
            if (!Single) _preferList = false;
            RefreshMailboxLayout();
        }

        private Task SwitchMailboxPage()
        {
            if (NavOpen) _navigation = false;
            else if (CanReturnToList) _preferList = true;
            else _navigation = HideRail;
            RefreshMailboxLayout();
            _owner.FocusMailPart("MailboxNav");
            return Task.CompletedTask;
        }

        private void RevealMailbox()
        {
            _navigation = _preferList = MoreReaderActions = ExpandedTools = false;
            RefreshMailboxLayout();
        }

        private void RefreshMailboxLayout() => Changed(nameof(MailNavLabel), nameof(MailNavName), nameof(MailNavVisibility),
            nameof(NavigationWidth), nameof(MessageListWidth), nameof(FolderRailVisibility), nameof(ListVisibility),
            nameof(ReadingVisibility), nameof(OutboxVisibility), nameof(MailSubjectSize), nameof(ArchiveVisibility),
            nameof(MoreReaderActions), nameof(MoreLabel), nameof(ExtraActions), nameof(MoreVisibility),
            nameof(QuickTasksVisibility), nameof(OtherTasksVisibility), nameof(ExpandedTools), nameof(DraftToolsVisibility),
            nameof(TopActionsVisibility), nameof(MailToolLabel));
    }
}
