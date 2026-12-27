using System.Collections.Immutable;
using System.Collections.ObjectModel;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;

namespace Jalium.Works.Mail;

public sealed partial class MailWorkspace
{
    private FrameworkElement? _ruleSurface;

    private void AttachRules()
    {
        _ruleSurface = GetTemplateChild("PART_RuleSurface") as FrameworkElement;
        if (_ruleSurface is null) return;
        _ruleSurface.DataContext = _view.Rules;
        _ruleSurface.SizeChanged += OnRulesSize;
        _view.Rules.Resize(ActualWidth);
    }

    private void DetachRules()
    {
        if (_ruleSurface is null) return;
        _ruleSurface.SizeChanged -= OnRulesSize;
        _ruleSurface.ClearValue(DataContextProperty);
        _ruleSurface = null;
    }

    private void OnRulesSize(object sender, SizeChangedEventArgs e) => _view.Rules.Resize(e.NewSize.Width);

    private void FocusRulePart(string name) => _ = Dispatcher.BeginInvoke(() =>
    {
        if (_disposed || GetTemplateChild("PART_" + name) is not Control { IsVisible: true, IsEnabled: true } part) return;
        part.Focus();
        part.BringIntoView();
    });

    private void RulesKey(object sender, KeyEventArgs e)
    {
        if (!_view.Rules.IsOpen || e.Handled || InputMethod.IsComposing || e.OriginalSource is ComboBox { IsDropDownOpen: true }) return;
        if (e.OriginalSource is ComboBox && e.KeyboardModifiers == ModifierKeys.Alt) return;
        switch (e.Key)
        {
            case Key.S when e.IsControlDown: _view.Rules.Save.Execute(null); break;
            case Key.Escape: _view.Rules.Back.Execute(null); break;
            case Key.Up when e.KeyboardModifiers == ModifierKeys.Alt: _view.Rules.MoveUp.Execute(null); break;
            case Key.Down when e.KeyboardModifiers == ModifierKeys.Alt: _view.Rules.MoveDown.Execute(null); break;
            default: return;
        }
        e.Handled = true;
    }

    private sealed partial class MailView
    {
        public RuleTools Rules { get; }
        public WorksCommand OpenRulesCommand { get; }

        private async Task OpenRulesAsync()
        {
            await FlushAsync(Token);
            await RefreshDeliveryAsync(Token);
            await Rules.OpenAsync(Session, ActiveAccount, _delivery.Accounts, _selected, async () =>
            {
                if (_selected is { } current)
                {
                    try
                    {
                        var entry = await Session.GetMessageAsync(current.Item.Id, Token);
                        _folder = entry.Item.Folder;
                        SetMessage(entry);
                    }
                    catch (KeyNotFoundException) { SetMessage(null); }
                }
                await RefreshDeliveryAsync(Token);
                await RefreshAsync(Token);
                Report("");
                _owner.FocusRulePart("OpenRules");
            });
        }
    }

    private sealed record RuleRow(string Number, string Title, string Description, bool IsCurrent, bool Enabled, WorksCommand Choose)
    {
        public string AccessibleName => $"{Number} {Title}，{Description}，{(Enabled ? "已启用" : "已停用")}";
        public Visibility ActiveVisibility => UiState.Visible(Enabled);
        public Visibility InactiveVisibility => UiState.Visible(!Enabled);
    }

    private sealed partial class RuleTools : Bindable
    {
        private readonly MailWorkspace _owner;
        private MailWorkspaceSession? _session;
        private MailAccount? _account;
        private ImmutableArray<MailAccount> _accounts = [];
        private MailConversationItem? _sample;
        private Func<Task>? _return;
        private MailRuleBook _book = new(0, [], []);
        private MailRule? _draft, _original;
        private bool _open, _narrow, _details, _busy, _server, _refreshing;
        private string _notice = "", _preview = "", _history = "";
        private CancellationToken Token => _owner._lifetime.Token;
        private MailWorkspaceSession Session => _session ?? throw new InvalidOperationException("邮箱已关闭。");
        private MailRuleScope Scope => _server ? MailRuleScope.Server : MailRuleScope.Client;
        private bool CanEdit => !_busy && _draft is not null;
        private bool Dirty => _draft != _original;
        private int Index => _draft is null ? -1 : _book.Rules.IndexOf(_original!);
        private IEnumerable<MailRule> Visible => _book.Rules.Where(rule => rule.Scope == Scope &&
            (!_server || _account is not null && rule.AccountId == _account.Id));

        internal RuleTools(MailWorkspace owner)
        {
            _owner = owner;
            Back = Command(GoBackAsync);
            Client = Command(() => SwitchAsync(false));
            Server = Command(() => SwitchAsync(true));
            Add = Command(() => CreateAsync(false), () => !_server || _account is not null);
            Away = Command(() => CreateAsync(true), () => _server && _account is not null);
            Save = Command(SaveAsync, () => CanEdit && Dirty);
            Discard = Command(DiscardAsync, () => CanEdit);
            Delete = Command(DeleteAsync, () => Index >= 0);
            MoveUp = Command(() => MoveAsync(-1), () => !Dirty && Adjacent(-1) >= 0);
            MoveDown = Command(() => MoveAsync(1), () => !Dirty && Adjacent(1) >= 0);
            Test = Command(TestAsync, () => _sample is not null && (!_server || _account is not null));
            Apply = Command(ApplyAsync, () => !Dirty && !_server && _sample is not null && Visible.Any(rule => rule.Enabled));
            Publish = Command(PublishAsync, () => CanPublish);
            Export = Command(ExportAsync, () => _server && _account is not null && !Dirty && Visible.Any(rule => rule.Enabled));
            Reload = Command(ReloadAsync);
        }

        public ObservableCollection<RuleRow> Rows { get; } = [];
        public WorksCommand Back { get; }
        public WorksCommand Client { get; }
        public WorksCommand Server { get; }
        public WorksCommand Add { get; }
        public WorksCommand Away { get; }
        public WorksCommand Save { get; }
        public WorksCommand Discard { get; }
        public WorksCommand Delete { get; }
        public WorksCommand MoveUp { get; }
        public WorksCommand MoveDown { get; }
        public WorksCommand Test { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Publish { get; }
        public WorksCommand Export { get; }
        public WorksCommand Reload { get; }

        public bool IsOpen => _open;
        public bool ServerCurrent => _server;
        public bool ClientCurrent => !_server;
        public bool Interactive => !_busy;
        public Visibility PanelVisibility => UiState.Visible(_open);
        public Visibility MailVisibility => UiState.Visible(!_open);
        public Visibility ClientVisibility => UiState.Visible(!_server);
        public Visibility ServerVisibility => UiState.Visible(_server);
        public Visibility ListVisibility => UiState.Visible(!_narrow || !_details);
        public Visibility DetailVisibility => UiState.Visible(!_narrow || _details);
        public Visibility FormVisibility => UiState.Visible(_draft is not null);
        public Visibility EmptyVisibility => UiState.Visible(_draft is null);
        public Visibility NoRulesVisibility => UiState.Visible(Rows.Count == 0);
        public Visibility ExistingVisibility => UiState.Visible(Index >= 0);
        public Visibility ServerToolsVisibility => UiState.Visible(_server && _account is not null);
        public Visibility SampleVisibility => UiState.Visible(_sample is not null);
        public Visibility ApplyVisibility => UiState.Visible(!_server && _sample is not null);
        public Visibility PreviewVisibility => UiState.Visible(Preview.Length != 0);
        public Visibility NoticeVisibility => UiState.Visible(Notice.Length != 0 || _busy);
        public string BackLabel => _narrow && _details ? "规则列表" : "返回邮箱";
        public string ListLabel => $"执行顺序   {Rows.Count:00}";
        public string EditorTitle => _draft is null ? "收件规则" : Index < 0 ? "新建规则" : "编辑规则";
        public string SaveLabel => _server ? "保存草案" : "保存规则";
        public string EmptyHint => _server && _account is null ? "请先在邮箱中添加或选择一个账户。" :
            _server ? "新建一条规则，保存后可检查并发布到邮箱服务器。" : "新规则可以按主题和发件人整理邮件。保存后，下次收件自动执行。";
        public string Stage => _server ? _account is { } current ? current.Address : "尚未选择邮箱" : "所有本地收件箱";
        public string Subtitle => _server ? "发布后由邮箱服务器执行，关闭应用后仍有效。" : "导入或同步新邮件时，按以下顺序执行。";
        public string SampleName => _sample is null ? "" : "测试邮件  ·  " + (_sample.Message.Subject.Length == 0 ? "无主题" : _sample.Message.Subject);
        public string Preview { get => _preview; private set { if (Set(ref _preview, value)) Notify(nameof(PreviewVisibility)); } }
        public string Notice => _busy ? "正在处理…" : _notice;
        public double ListWidth { get; private set; } = 306;
        public double FieldWidth { get; private set; } = 260;

        private MailRuleDeployment? Deployed => _book.Deployments.FirstOrDefault(d => d.AccountId == _account?.Id);
        private bool CanPublish => _server && _account is not null && !Dirty && (Visible.Any(r => r.Enabled) || Deployed?.ActiveScript is not null);
        public string PublishLabel => Visible.Any(rule => rule.Enabled) ? "检查并发布" : "停用服务器规则";
        public string DeliveryState
        {
            get
            {
                if (!_server || _account is null) return "";
                if (Dirty) return "有未保存的编辑";
                if (Deployed is not { } last) return "尚未发布";
                if (last.ActiveScript is null) return Visible.Any(r => r.Enabled) ? "有待发布的规则" : "已确认停用";
                try
                {
                    return MailSieve.Compile(_account, _book.Rules, _book.Revision).Digest == last.Digest
                        ? $"上次确认  {last.ConfirmedAt.LocalDateTime:MM-dd HH:mm}" : "本地草案有待发布的变更";
                }
                catch (InvalidDataException error) { return error.Message; }
            }
        }

        internal async Task OpenAsync(MailWorkspaceSession session, MailAccount? account, ImmutableArray<MailAccount> accounts,
            MailConversationItem? sample, Func<Task> close)
        {
            _session = session;
            _account = account;
            _accounts = accounts;
            _sample = sample;
            _return = close;
            _book = await Session.GetRulesAsync(Token);
            _server = false;
            _notice = "";
            _history = sample is not null && await Session.GetRuleReceiptAsync(sample.Item.Id, Token) is { } receipt
                ? $"上次实际命中 · {receipt.AppliedAt.LocalDateTime:MM-dd HH:mm}\n" +
                    string.Join("\n", receipt.Matches.Select(m => $"{m.Name}   {m.Explanation}")) : "";
            _open = true;
            Resize(_owner.ActualWidth);
            Load(Visible.FirstOrDefault(), detail: false);
            Preview = _history;
            _owner.FocusRulePart("NewRule");
        }

        internal void Resize(double width)
        {
            if (width <= 0 || !double.IsFinite(width)) return;
            _narrow = width < 800;
            ListWidth = _narrow ? width : Math.Clamp(Math.Round(width * .26), 258, 332);
            double available = width - (_narrow ? 0 : ListWidth) - 54;
            FieldWidth = Math.Clamp(available < 440 ? available : (Math.Min(available, 820) - 16) / 2, 150, 402);
            foreach (string name in new[] { nameof(ListWidth), nameof(FieldWidth), nameof(ListVisibility), nameof(DetailVisibility), nameof(BackLabel) })
                Notify(name);
        }

        private WorksCommand Command(Func<Task> run, Func<bool>? enabled = null) =>
            new(() => _ = ExecuteAsync(run), () => _open && !_busy && (enabled?.Invoke() ?? true));

        private async Task ExecuteAsync(Func<Task> action)
        {
            if (_busy || !_open) return;
            _busy = true;
            _notice = "";
            RefreshState();
            try { await action(); }
            catch (OperationCanceledException) when (_owner._disposed) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                _notice = error is MailRevisionException ? "规则或邮件已在别处修改。请重新加载后再试。" : error.Message;
            }
            finally
            {
                _busy = false;
                if (!_owner._disposed) RefreshState();
            }
        }

        private void RefreshState()
        {
            foreach (string property in new[] { nameof(PanelVisibility), nameof(MailVisibility), nameof(Interactive), nameof(ServerCurrent),
                nameof(ClientCurrent), nameof(ClientVisibility), nameof(ServerVisibility), nameof(ServerToolsVisibility), nameof(ListVisibility),
                nameof(DetailVisibility), nameof(FormVisibility), nameof(EmptyVisibility), nameof(NoRulesVisibility), nameof(ExistingVisibility),
                nameof(BackLabel), nameof(ListLabel), nameof(EditorTitle), nameof(SaveLabel), nameof(EmptyHint), nameof(Stage), nameof(Subtitle),
                nameof(SampleName), nameof(SampleVisibility), nameof(ApplyVisibility), nameof(NoticeVisibility), nameof(Notice),
                nameof(DeliveryState), nameof(PublishLabel), nameof(PreviewVisibility) }) Notify(property);
            foreach (var command in new[] { Back, Client, Server, Add, Away, Save, Discard, Delete, MoveUp, MoveDown, Test, Apply, Publish,
                Export, Reload }) command.Requery();
            foreach (var row in Rows) row.Choose.Requery();
        }
    }
}
