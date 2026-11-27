using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Mail;

public static partial class ContactsSdk
{
    public static ResourceDictionary CreateTheme() => WorksTheme.Load(typeof(ContactsWorkspace), ThemeUri);
}

/// <summary>A lookless contact editor and organization directory viewer.</summary>
[TemplatePart(Name = "PART_EditorSurface", Type = typeof(FrameworkElement))]
public sealed class ContactsWorkspace : Control, IDisposable
{
    public static readonly DependencyProperty StoragePathProperty = DependencyProperty.Register(nameof(StoragePath), typeof(string),
        typeof(ContactsWorkspace), new PropertyMetadata(null, StorageChanged));
    private static readonly DependencyPropertyKey TemplateStateKey = DependencyProperty.RegisterReadOnly(nameof(TemplateState), typeof(object),
        typeof(ContactsWorkspace), new PropertyMetadata(null));
    public static readonly DependencyProperty TemplateStateProperty = TemplateStateKey.DependencyProperty;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly View _view;
    private FrameworkElement? _surface;
    private bool _disposed;

    static ContactsWorkspace() => DefaultStyleKeyProperty.OverrideMetadata(typeof(ContactsWorkspace), new FrameworkPropertyMetadata(typeof(ContactsWorkspace)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(View))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ContactRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ChoiceRow))]
    public ContactsWorkspace()
    {
        _view = new(this);
        SetValue(TemplateStateKey, _view);
        Loaded += Load;
    }

    public string? StoragePath { get => GetValue(StoragePathProperty) as string; set => SetValue(StoragePathProperty, value); }
    public object? TemplateState => GetValue(TemplateStateProperty);

    public override void OnApplyTemplate()
    {
        _surface?.ClearValue(DataContextProperty);
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_EditorSurface") as FrameworkElement;
        if (_surface is not null && !_disposed) _surface.DataContext = TemplateState;
    }

    public async Task ImportFileAsync(string path, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var session = await ConnectAsync(linked.Token);
        await using var input = new FileStream(Path.GetFullPath(path), FileMode.Open, FileAccess.Read, FileShare.Read, 32768, useAsync: true);
        var snapshot = await session.SnapshotAsync(linked.Token);
        var result = await session.ImportVCardAsync(input, snapshot.Revision, linked.Token);
        await _view.AfterImportAsync(result);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Loaded -= Load;
        _lifetime.Cancel();
        _surface?.ClearValue(DataContextProperty);
        _lifetime.Dispose();
    }

    private void Load(object? sender, RoutedEventArgs args) => _ = _view.ExecuteAsync(_view.RefreshAsync);

    private static void StorageChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        var owner = (ContactsWorkspace)element;
        if (!owner._disposed && owner.IsLoaded) _ = owner._view.ExecuteAsync(owner._view.ReloadAsync);
    }

    private Task<AddressBookSession> ConnectAsync(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return ContactsSdk.OpenAsync(StoragePath ?? throw new InvalidOperationException("尚未配置本地通讯录目录。"), token);
    }

    private sealed record ContactRow(string Initials, string Name, string Detail, string AccessibleName, bool IsCurrent, WorksCommand Open);
    private sealed record ChoiceRow(string Text, bool IsCurrent, WorksCommand Select);

    private sealed class View : Bindable
    {
        private readonly ContactsWorkspace _owner;
        private AddressBookSnapshot? _snapshot;
        private AddressBookContact? _personal;
        private ContactDirectoryEntry? _directory;
        private ImmutableArray<Guid> _memberships = [];
        private Guid? _group;
        private AddressBookSource _source;
        private bool _duplicates, _newContact, _busy, _confirmDelete;
        private const int PageSize = 60;
        private int _page, _resultCount;
        private string _query = "", _status = "", _groupName = "";
        private string _name = "", _given = "", _family = "", _organization = "", _title = "", _emails = "", _phones = "", _note = "", _website = "";

        internal View(ContactsWorkspace owner)
        {
            _owner = owner;
            NewContact = new(() => StartContact());
            Import = Action(PickImportAsync);
            Export = Action(() => ExportAsync(null), () => _snapshot?.Contacts.Length > 0);
            ExportPerson = Action(() => ExportAsync(_personal?.Id), () => _personal is not null);
            Refresh = Action(RefreshAsync);
            PreviousPage = new(() => { _page--; Refilter(); }, () => _page > 0);
            NextPage = new(() => { _page++; Refilter(); }, () => (_page + 1) * PageSize < _resultCount);
            Save = Action(SaveAsync, () => HasEditor);
            Cancel = new(() => ClearOrRestore());
            Delete = new(() => SetDeleteConfirmation(true), () => !_busy && _personal is not null);
            ConfirmDelete = Action(DeleteAsync, () => _personal is not null && _confirmDelete);
            CancelDelete = new(() => SetDeleteConfirmation(false));
            AddGroup = Action(AddGroupAsync);
            RenameGroup = Action(RenameGroupAsync, () => _group is not null);
            RemoveGroup = Action(RemoveGroupAsync, () => _group is not null);
            UndoMerge = Action(UndoAsync, () => UndoReceipt is not null);
        }

        public WorksCommand NewContact { get; }
        public WorksCommand Import { get; }
        public WorksCommand Export { get; }
        public WorksCommand ExportPerson { get; }
        public WorksCommand Refresh { get; }
        public WorksCommand PreviousPage { get; }
        public WorksCommand NextPage { get; }
        public WorksCommand Save { get; }
        public WorksCommand Cancel { get; }
        public WorksCommand Delete { get; }
        public WorksCommand ConfirmDelete { get; }
        public WorksCommand CancelDelete { get; }
        public WorksCommand AddGroup { get; }
        public WorksCommand RenameGroup { get; }
        public WorksCommand RemoveGroup { get; }
        public WorksCommand UndoMerge { get; }

        public string Query
        {
            get => _query;
            set { if (Set(ref _query, value ?? "")) { _page = 0; Refilter(); } }
        }

        public string Name { get => _name; set => Set(ref _name, value ?? ""); }
        public string Given { get => _given; set => Set(ref _given, value ?? ""); }
        public string Family { get => _family; set => Set(ref _family, value ?? ""); }
        public string Organization { get => _organization; set => Set(ref _organization, value ?? ""); }
        public string Title { get => _title; set => Set(ref _title, value ?? ""); }
        public string Emails { get => _emails; set => Set(ref _emails, value ?? ""); }
        public string Phones { get => _phones; set => Set(ref _phones, value ?? ""); }
        public string Website { get => _website; set => Set(ref _website, value ?? ""); }
        public string Note { get => _note; set => Set(ref _note, value ?? ""); }
        public string GroupName { get => _groupName; set => Set(ref _groupName, value ?? ""); }
        public string Status { get => _status; private set => Set(ref _status, value); }
        public string ListTitle => _snapshot?.Groups.FirstOrDefault(value => value.Id == _group)?.Name ??
            (_duplicates ? "可能重复" : _source switch { AddressBookSource.Directory => "组织目录", AddressBookSource.Personal => "个人联系人", _ => "所有联系人" });
        public string Count => $"{_resultCount} 位联系人";
        public string PageLabel => $"{_page + 1} / {(_resultCount + PageSize - 1) / PageSize}";
        public Visibility PagingVisibility => UiState.Visible(_resultCount > PageSize);
        public ContactRow[] Rows { get; private set; } = [];
        public ChoiceRow[] Sources { get; private set; } = [];
        public ChoiceRow[] Groups { get; private set; } = [];
        public ChoiceRow[] Memberships { get; private set; } = [];
        public ChoiceRow[] MergeCandidates { get; private set; } = [];
        public Visibility ListEmpty => UiState.Visible(Rows.Length == 0);
        public Visibility EditorVisible => UiState.Visible(HasEditor);
        public Visibility EmptyEditor => UiState.Visible(!HasEditor);
        public Visibility GroupActions => UiState.Visible(_group is not null);
        public Visibility PersonActions => UiState.Visible(_personal is not null);
        public Visibility MembershipVisibility => UiState.Visible(_directory is null && Memberships.Length > 0);
        public Visibility MergeVisibility => UiState.Visible(MergeCandidates.Length > 0);
        public Visibility UndoVisibility => UiState.Visible(UndoReceipt is not null);
        public Visibility DeleteVisibility => UiState.Visible(_confirmDelete && _personal is not null);
        public Visibility DirectoryVisibility => UiState.Visible(IsDirectory);
        public bool IsDirectory => _directory is not null;
        public string EditorTitle => _newContact ? "新建联系人" : _personal?.Profile.Name ?? _directory?.Profile.Name ?? "";
        public string EditorSubtitle => _directory is { } directory ? directory.Key.Directory : _personal?.Profile.Organization is { Length: > 0 } organization ? organization : "个人通讯录";
        public string EditorInitials => Initials(EditorTitle);
        public string AddressDetails => string.Join("\n", (_personal?.Profile.Addresses ?? _directory?.Profile.Addresses ?? []).Select(address =>
            string.Join(' ', new[] { address.Country, address.Region, address.City, address.Street, address.ExtendedAddress, address.PostOfficeBox, address.PostalCode }
                .Where(item => item.Length > 0))));
        public Visibility AddressVisibility => UiState.Visible(AddressDetails.Length > 0);

        private bool HasEditor => _newContact || _personal is not null || _directory is not null;
        private CancellationToken Token => _owner._lifetime.Token;
        private ContactMergeReceipt? UndoReceipt => _personal is { } contact ? _snapshot?.RecentMerges.LastOrDefault(receipt =>
            receipt.PrimaryContactId == contact.Id && receipt.ResultRevision == contact.Revision) : null;

        internal async Task ExecuteAsync(Func<Task> action)
        {
            if (_busy || _owner._disposed) return;
            _busy = true;
            Requery();
            try { await action(); }
            catch (OperationCanceledException) when (_owner._disposed || Token.IsCancellationRequested) { }
            catch (MailRevisionException) { Status = "通讯录已在另一处更新。刷新后重试。"; }
            catch (Exception error) when (error is InvalidDataException or IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException or KeyNotFoundException)
            { Status = error is InvalidDataException ? error.Message : "通讯录操作未完成，请检查文件或目录权限。"; }
            finally { _busy = false; Requery(); }
        }

        internal async Task ReloadAsync()
        {
            Select(null, null);
            _group = null;
            _source = AddressBookSource.All;
            _duplicates = false;
            await RefreshAsync();
        }

        internal async Task RefreshAsync()
        {
            var session = await _owner.ConnectAsync(Token);
            var snapshot = await session.SnapshotAsync(Token);
            UpdateSnapshot(snapshot, preserve: false);
        }

        internal async Task AfterImportAsync(ContactVCardImportResult result)
        {
            _source = AddressBookSource.All;
            _duplicates = false;
            _group = null;
            GroupName = "";
            Query = "";
            await RefreshAsync();
            if (result.Added.Length > 0) SelectById(result.Added[0], null);
            Status = $"已导入 {result.Added.Length} 位联系人，跳过 {result.Skipped} 条重复记录。 {string.Join(' ', result.Notices)}".Trim();
        }

        private async Task PickImportAsync()
        {
            if (Window.GetWindow(_owner) is not { } window) return;
            var dialog = new Microsoft.Win32.OpenFileDialog { Title = "导入联系人", Filter = "vCard 联系人|*.vcf" };
            if (dialog.ShowDialog(window) == true) await _owner.ImportFileAsync(dialog.FileName, Token);
        }

        private async Task ExportAsync(Guid? selected)
        {
            if (Window.GetWindow(_owner) is not { } window) return;
            var dialog = new Microsoft.Win32.SaveFileDialog { Title = "导出 vCard", Filter = "vCard 联系人|*.vcf", DefaultExt = ".vcf",
                FileName = selected.HasValue ? "contact.vcf" : "contacts.vcf" };
            if (dialog.ShowDialog(window) != true) return;
            var session = await _owner.ConnectAsync(Token);
            int count = 0;
            await MailLocalFiles.WriteAtomicAsync(dialog.FileName, async (file, token) =>
                { count = await session.ExportVCardAsync(file, selected is { } id ? [id] : null, token); }, Token);
            Status = $"已导出 {count} 位联系人。";
        }

        private void UpdateSnapshot(AddressBookSnapshot next, bool preserve)
        {
            _snapshot = next;
            if (_group is { } group && !next.Groups.Any(value => value.Id == group)) SetSource(AddressBookSource.Personal);
            if (!preserve && !_newContact) SelectById(_personal?.Id, _directory?.Key);
            else RebuildEditorRows();
            Refilter();
        }

        private void Refilter()
        {
            Sources = [Choice("所有联系人", AddressBookSource.All), Choice("个人联系人", AddressBookSource.Personal),
                Choice("组织目录", AddressBookSource.Directory), new("可能重复", _duplicates, new(() => SetSource(AddressBookSource.Personal, duplicates: true)))];
            Groups = _snapshot is { } book ? [.. book.Groups.OrderBy(group => group.Name, StringComparer.InvariantCultureIgnoreCase)
                .Select(group => new ChoiceRow(group.Name, group.Id == _group, new(() => SetSource(AddressBookSource.Personal, group.Id))))] : [];
            _resultCount = 0;
            Rows = [];
            if (_snapshot is { } snapshot)
            {
                var duplicateIds = _duplicates ? ContactsSdk.FindDuplicates(snapshot).SelectMany(value => value.ContactIds).ToHashSet() : null;
                string query = Query.Length > 256 ? Query[..256] : Query;
                try
                {
                    var results = ContactsSdk.Search(snapshot, new(query, _source, _group)).Where(match =>
                        duplicateIds is null || (match.ContactId is { } id && duplicateIds.Contains(id))).ToArray();
                    _resultCount = results.Length;
                    _page = Math.Min(_page, Math.Max(0, (results.Length - 1) / PageSize));
                    Rows = [.. results.Skip(_page * PageSize).Take(PageSize).Select(Row)];
                }
                catch (InvalidDataException) { _page = 0; }
            }
            NotifyMany(nameof(Sources), nameof(Groups), nameof(Rows), nameof(ListTitle), nameof(Count), nameof(ListEmpty), nameof(GroupActions),
                nameof(PagingVisibility), nameof(PageLabel));
            Requery();

            ChoiceRow Choice(string text, AddressBookSource source) => new(text, !_duplicates && _group is null && _source == source, new(() => SetSource(source)));
        }

        private ContactRow Row(AddressBookMatch match)
        {
            var profile = match.Profile;
            string details = string.Join(" · ", new[] { profile.Organization, profile.Emails.FirstOrDefault()?.Value ?? profile.Phones.FirstOrDefault()?.Value ?? "" }
                .Where(value => value.Length > 0));
            if (details.Length == 0 && match.DirectoryKey is { } directory) details = directory.Directory;
            string accessible = details.Length == 0 ? profile.Name : $"{profile.Name}，{details}";
            bool current = _personal is { } contact && match.ContactId == contact.Id || _directory is { } entry && match.DirectoryKey == entry.Key;
            return new(Initials(profile.Name), profile.Name, details, accessible, current, new(() => SelectById(match.ContactId, match.DirectoryKey)));
        }

        private void SetSource(AddressBookSource source, Guid? group = null, bool duplicates = false)
        {
            _source = source;
            _group = group;
            _duplicates = duplicates;
            _page = 0;
            GroupName = _snapshot?.Groups.FirstOrDefault(value => value.Id == group)?.Name ?? "";
            Refilter();
        }

        private void StartContact()
        {
            Select(null, null, newContact: true);
            if (_group is { } group) { _memberships = [group]; RebuildEditorRows(); }
        }

        private void ClearOrRestore() => SelectById(_personal?.Id, _directory?.Key);

        private void SelectById(Guid? id, ContactDirectoryKey? key) => Select(
            id is { } contact ? _snapshot?.Contacts.FirstOrDefault(value => value.Id == contact) : null,
            key is { } directory ? _snapshot?.Directory.FirstOrDefault(value => value.Key == directory) : null);

        private void Select(AddressBookContact? personal, ContactDirectoryEntry? directory, bool newContact = false)
        {
            _personal = personal;
            _directory = directory;
            _newContact = newContact;
            _confirmDelete = false;
            _memberships = personal?.GroupIds ?? [];
            var profile = personal?.Profile ?? directory?.Profile ?? new("");
            Name = profile.Name;
            Given = profile.GivenName;
            Family = profile.FamilyName;
            Organization = profile.Organization;
            Title = profile.JobTitle;
            Emails = FormatChannels(profile.Emails);
            Phones = FormatChannels(profile.Phones);
            Website = profile.Website;
            Note = personal?.Note ?? (directory is null ? "" : _snapshot?.DirectoryNotes.FirstOrDefault(value => value.Key == directory.Key)?.Note ?? "");
            RebuildEditorRows();
            Refilter();
        }

        private void RebuildEditorRows()
        {
            Memberships = _snapshot is { } book && HasEditor ? [.. book.Groups.OrderBy(group => group.Name, StringComparer.InvariantCultureIgnoreCase)
                .Select(group => new ChoiceRow(group.Name, _memberships.Contains(group.Id), new(() => ToggleGroup(group.Id))))] : [];
            if (_personal is { } contact && _snapshot is { } snapshot)
            {
                var candidates = ContactsSdk.FindDuplicates(snapshot).Where(duplicate => duplicate.ContactIds.Contains(contact.Id))
                    .SelectMany(duplicate => duplicate.ContactIds).Where(id => id != contact.Id).ToHashSet();
                MergeCandidates = [.. snapshot.Contacts.Where(value => candidates.Contains(value.Id)).Select(duplicate =>
                    new ChoiceRow($"合并 {duplicate.Profile.Name}", false, Action(() => MergeAsync(contact.Id, duplicate.Id))))];
            }
            else MergeCandidates = [];
            NotifyMany(nameof(EditorVisible), nameof(EmptyEditor), nameof(EditorTitle), nameof(EditorSubtitle), nameof(EditorInitials), nameof(Memberships),
                nameof(MergeCandidates), nameof(MembershipVisibility), nameof(MergeVisibility), nameof(UndoVisibility), nameof(PersonActions),
                nameof(DeleteVisibility), nameof(IsDirectory), nameof(DirectoryVisibility), nameof(AddressDetails), nameof(AddressVisibility));
            Requery();
        }

        private void ToggleGroup(Guid id)
        {
            if (IsDirectory) return;
            _memberships = _memberships.Contains(id) ? _memberships.Remove(id) : _memberships.Add(id);
            RebuildEditorRows();
        }

        private async Task SaveAsync()
        {
            if (_snapshot is not { } snapshot) return;
            var session = await _owner.ConnectAsync(Token);
            if (_directory is { } directory)
            {
                await session.SetDirectoryNoteAsync(directory.Key, Note, snapshot.Revision, Token);
                await RefreshAsync();
                Status = "个人备注已保存。";
                return;
            }
            var contact = _personal ?? new AddressBookContact(Guid.NewGuid(), 0, new(Name));
            var profile = contact.Profile with { Name = Name.Trim(), GivenName = Given.Trim(), FamilyName = Family.Trim(), Organization = Organization.Trim(),
                JobTitle = Title.Trim(), Emails = ParseChannels(Emails), Phones = ParseChannels(Phones), Website = Website.Trim() };
            var saved = await session.SaveContactAsync(contact with { Profile = profile, Note = Note, GroupIds = _memberships }, snapshot.Revision, Token);
            UpdateSnapshot(await session.SnapshotAsync(Token), preserve: true);
            SelectById(saved.Id, null);
            Status = "个人联系人已保存。";
        }

        private async Task DeleteAsync()
        {
            if (_personal is not { } contact || _snapshot is not { } snapshot) return;
            var session = await _owner.ConnectAsync(Token);
            await session.DeleteContactAsync(contact.Id, snapshot.Revision, Token);
            Select(null, null);
            await RefreshAsync();
            Status = "联系人已删除。";
        }

        private void SetDeleteConfirmation(bool visible)
        {
            _confirmDelete = visible;
            ConfirmDelete.Requery();
            Notify(nameof(DeleteVisibility));
        }

        private async Task AddGroupAsync() => await SaveGroupAsync(Guid.NewGuid());
        private async Task RenameGroupAsync() { if (_group is { } id) await SaveGroupAsync(id); }

        private async Task SaveGroupAsync(Guid id)
        {
            if (_snapshot is not { } snapshot) return;
            var session = await _owner.ConnectAsync(Token);
            var group = await session.SaveGroupAsync(new(id, GroupName), snapshot.Revision, Token);
            UpdateSnapshot(await session.SnapshotAsync(Token), preserve: true);
            SetSource(AddressBookSource.Personal, group.Id);
            Status = "分组已保存。";
        }

        private async Task RemoveGroupAsync()
        {
            if (_group is not { } id || _snapshot is not { } snapshot) return;
            var session = await _owner.ConnectAsync(Token);
            await session.DeleteGroupAsync(id, snapshot.Revision, Token);
            _memberships = _memberships.Remove(id);
            await RefreshAsync();
            Status = "分组已删除，联系人已保留。";
        }

        private async Task MergeAsync(Guid primary, Guid duplicate)
        {
            if (_snapshot is not { } snapshot) return;
            var session = await _owner.ConnectAsync(Token);
            await session.MergeAsync(primary, duplicate, snapshot.Revision, Token);
            await RefreshAsync();
            Status = "已合并联系人，可在详情中撤销。";
        }

        private async Task UndoAsync()
        {
            if (UndoReceipt is not { } receipt || _snapshot is not { } snapshot) return;
            var session = await _owner.ConnectAsync(Token);
            await session.UndoMergeAsync(receipt.Id, snapshot.Revision, Token);
            await RefreshAsync();
            Status = "已恢复合并前的两位联系人。";
        }

        private WorksCommand Action(Func<Task> action, Func<bool>? enabled = null) => new(() => _ = ExecuteAsync(action), () => !_busy && (enabled?.Invoke() ?? true));

        private void Requery()
        {
            foreach (var command in new[] { Save, Export, ExportPerson, Delete, ConfirmDelete, RenameGroup, RemoveGroup, UndoMerge, AddGroup, Refresh,
                Import, PreviousPage, NextPage }) command.Requery();
            foreach (var row in MergeCandidates) row.Select.Requery();
        }

        private void NotifyMany(params string[] propertyNames) { foreach (var propertyName in propertyNames) Notify(propertyName); }

        private static string Initials(string name)
        {
            var elements = System.Globalization.StringInfo.GetTextElementEnumerator(name);
            return elements.MoveNext() ? elements.GetTextElement().ToUpperInvariant() : "?";
        }

        private static string FormatChannels(ImmutableArray<ContactChannel> channels) => string.Join('\n', channels.Select(channel =>
            channel.Label.Length > 0 ? channel.Value + "\t" + channel.Label : channel.Value));

        private static ImmutableArray<ContactChannel> ParseChannels(string text) => [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line =>
        {
            var fields = line.Split('\t', 2, StringSplitOptions.TrimEntries);
            return new ContactChannel(fields[0], fields.ElementAtOrDefault(1) ?? "");
        }).Where(channel => channel.Value.Length > 0)];
    }
}
