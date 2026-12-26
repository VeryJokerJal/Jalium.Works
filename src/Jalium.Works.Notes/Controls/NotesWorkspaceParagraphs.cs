using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Media;
using static Jalium.Works.Sdk.UI.UiState;

namespace Jalium.Works.Notes;

public sealed partial class NotesWorkspace
{
    private bool NotifyExternalLink(Uri address)
    {
        if (ExternalLinkRequested is not { } handler) return false;
        handler(this, address);
        return true;
    }

    private sealed partial class WorkspaceState
    {
        private CardState? _expandedCard;
        public CardState? ExpandedCard => _expandedCard;
        public Visibility ExpandedView => Visible(_expandedCard is not null);

        internal void Expand(CardState? card, bool refocus = true)
        {
            if (_expandedCard == card || (card is not null && !IsEditingCards)) return;
            var original = card ?? _expandedCard!;
            int offset = original.CurrentOffset();
            if (card is not null) SetSelection(card);
            _expandedCard = card;
            Notify(nameof(ExpandedCard)); Notify(nameof(ExpandedView));
            Notify(nameof(CanNavigate));
            if (refocus) original.FocusText(offset);
        }

        internal void ExpandIfNeeded(CardState card)
        {
            if (_width < 540 && card.Model.Content is NotesText && card.Width + card.Left + 16 > _width)
                Expand(card, refocus: false);
        }

        public CardState? SelectedText => _currentCard is { Model.Content: NotesText } card ? card : null;
        public Visibility SelectedTextVisibility => Visible(SelectedText is not null && IsEditingCards);
        public Visibility LinkPanel => Visible(_panel == "ParagraphLink");
        public Visibility RemovableLink => Visible(_linkHadTarget);
        public string LinkAddress { get => _linkAddress; set => Set(ref _linkAddress, value ?? ""); }
        public string LinkTitle { get => _linkTitle; set => Set(ref _linkTitle, value ?? ""); }
        private string _linkAddress = "", _linkTitle = "";
        private CardState? _linkCard;
        private bool _linkHadTarget;
        private int _linkIndex;
        private long _linkRevision;

        internal void EditLink(CardState card, int index, NotesBlock block)
        {
            if (PanelOpen || !CommitPending() || Session is not { } session || card != _currentCard) return;
            _linkCard = card;
            _linkIndex = index;
            _linkRevision = session.Snapshot.Revision;
            _linkHadTarget = card.HasLink;
            LinkTitle = block.Text;
            LinkAddress = block.Target is { } target && NotesSdk.ResolveTarget(session.Snapshot, target) is not null
                ? NotesSdk.CreateLink(session.Snapshot, target) : block.Url ?? "";
            ShowPanel("ParagraphLink", "");
        }

        private void ApplyLink(bool remove)
        {
            if (_panel != "ParagraphLink" || _linkCard is not { } card || Session is not { } session) return;
            if (card != _currentCard || _linkRevision != session.Snapshot.Revision)
            { PanelError = "笔记已更改，请返回正文重新选择段落。"; return; }
            if (!remove && string.IsNullOrWhiteSpace(LinkAddress)) { PanelError = "请输入链接地址。"; return; }
            string name = string.IsNullOrWhiteSpace(LinkTitle) ? LinkAddress.Trim() : LinkTitle;
            try { card.Link(_linkIndex, session.Snapshot, remove ? null : LinkAddress, name); }
            catch (ArgumentException)
            { PanelError = "请使用本工作区的有效笔记链接、网址或邮件地址。"; return; }
            if (!CommitPending()) { PanelError = Status; return; }
            Dismiss();
        }

        private void ResetParagraphLink()
        {
            _linkCard = null;
            LinkAddress = LinkTitle = "";
            _linkHadTarget = false;
        }

        internal void Visit(string url)
        {
            if (!NotesValidation.Link(url)) { Status = "无法打开此链接"; return; }
            if (!_owner.NotifyExternalLink(new Uri(url))) Status = "请在宿主应用中配置链接处理程序";
        }

        internal int? Caret(ParagraphState row) => FindInput(row)?.CaretIndex;

        internal void FocusParagraph(CardState card, ParagraphState row, int offset, int count = 0)
        {
            _owner.Dispatcher.BeginInvoke(() =>
            {
                if (_owner._disposed || PanelOpen || card != _currentCard || !IsEditingCards) return;
                _owner.UpdateLayout();
                if (FindInput(row) is not { IsVisible: true } field) return;
                int start = Math.Clamp(offset, 0, field.Text.Length);
                if (start > 0 && start < field.Text.Length && char.IsLowSurrogate(field.Text[start])) start--;
                field.Focus();
                field.Select(start, Math.Clamp(count, 0, field.Text.Length - start));
                field.BringIntoView();
            });
        }

        private TextBox? FindInput(ParagraphState row)
        {
            var name = _expandedCard is null ? "PART_CardLayer" : "PART_ExpandedEditor";
            if (_owner.GetTemplateChild(name) is not FrameworkElement layer) return null;
            return Find(layer);

            TextBox? Find(DependencyObject node)
            {
                if (node is TextBox field && ReferenceEquals(field.DataContext, row)) return field;
                if (node is NotesCard card && card.DataContext != _currentCard) return null;
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                    if (VisualTreeHelper.GetChild(node, i) is { } child && Find(child) is { } match) return match;
                return null;
            }
        }
    }
}
