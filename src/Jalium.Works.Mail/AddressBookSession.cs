using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jalium.Works.Mail;

public static partial class ContactsSdk
{
    public const string ThemeUri = "/Jalium.Works.Mail;component/Themes/Contacts.jalxaml";

    public static async Task<AddressBookSession> OpenAsync(string storagePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storagePath);
        if (!Path.IsPathFullyQualified(storagePath)) throw new ArgumentException("通讯录需要绝对目录路径。", nameof(storagePath));
        var session = new AddressBookSession(Path.GetFullPath(storagePath));
        await session.SnapshotAsync(cancellationToken).ConfigureAwait(false);
        return session;
    }

    public static ImmutableArray<AddressBookMatch> Search(AddressBookSnapshot snapshot, AddressBookQuery? query = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        query ??= new();
        if (!Enum.IsDefined(query.Source)) throw new ArgumentOutOfRangeException(nameof(query));
        AddressBookValidation.Text(query.Text ?? "", 256, multiline: true);
        string[] terms = (query.Text ?? "").Normalize(NormalizationForm.FormKC)
            .Split((char[]?)null, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        IEnumerable<AddressBookMatch> personal = query.Source == AddressBookSource.Directory ? [] : snapshot.Contacts
            .Where(value => query.GroupId is null || value.GroupIds.Contains(query.GroupId.Value))
            .Select(value => new AddressBookMatch(value.Profile, value.Note, value.Id, null));
        var notes = snapshot.DirectoryNotes.ToDictionary(value => value.Key, value => value.Note);
        IEnumerable<AddressBookMatch> directory = query.Source == AddressBookSource.Personal || query.GroupId is not null ? [] : snapshot.Directory
            .Select(value => new AddressBookMatch(value.Profile, notes.GetValueOrDefault(value.Key, ""), null, value.Key));
        return [.. personal.Concat(directory).Where(value => Matches(value, terms))
            .OrderBy(value => value.Profile.Name, StringComparer.InvariantCultureIgnoreCase)
            .ThenBy(value => value.ContactId).ThenBy(value => value.DirectoryKey?.RecordId, StringComparer.Ordinal)];
    }

    public static ImmutableArray<ContactDuplicate> FindDuplicates(AddressBookSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return [.. snapshot.Contacts.SelectMany(value => value.Profile.Emails.Select(channel => (channel.Value, value.Id)))
            .GroupBy(value => value.Value, StringComparer.OrdinalIgnoreCase)
            .Select(group => new ContactDuplicate(group.Key, [.. group.Select(value => value.Id).Distinct().Order()]))
            .Where(value => value.ContactIds.Length > 1).OrderBy(value => value.SharedAddress, StringComparer.OrdinalIgnoreCase)];
    }

    private static bool Matches(AddressBookMatch value, string[] terms)
    {
        if (terms.Length == 0) return true;
        var profile = value.Profile;
        var fields = new[] { profile.Name, profile.GivenName, profile.FamilyName, profile.Organization, profile.JobTitle, value.Note }
            .Concat(profile.Aliases).Concat(profile.Emails.Select(channel => channel.Value)).Concat(profile.Phones.Select(channel => channel.Value))
            .Select(field => field.Normalize(NormalizationForm.FormKC)).ToArray();
        return terms.All(term => fields.Any(field => field.Contains(term, StringComparison.OrdinalIgnoreCase)));
    }
}

public sealed partial class AddressBookSession
{
    private const int MaximumManifestBytes = 32 * 1024 * 1024;
    private const int MaximumHistory = 80;
    private static readonly AddressBookState Empty = new(1, 0, [], [], [], [], []);
    private readonly string _path;
    private readonly string _lock;

    internal AddressBookSession(string path)
    {
        StoragePath = path;
        Directory.CreateDirectory(path);
        _path = Path.Combine(path, "contacts.json");
        _lock = Path.Combine(path, "contacts.lock");
    }

    public string StoragePath { get; }

    public async Task<AddressBookSnapshot> SnapshotAsync(CancellationToken cancellationToken = default) =>
        Snapshot(await ReadAsync(cancellationToken).ConfigureAwait(false));

    public Task<AddressBookContact> SaveContactAsync(AddressBookContact contact, long expectedRevision, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contact);
        AddressBookValidation.Profile(contact.Profile);
        return ChangeAsync(expectedRevision, state =>
        {
            var previous = state.Contacts.FirstOrDefault(item => item.Id == contact.Id);
            if (contact.Revision != (previous?.Revision ?? 0)) throw new MailRevisionException(contact.Revision, previous?.Revision ?? 0);
            if (previous is not null && previous.Note == contact.Note && previous.SourceUid == contact.SourceUid
                && !contact.GroupIds.IsDefault && previous.GroupIds.SequenceEqual(contact.GroupIds)
                && AddressBookValidation.SameProfile(previous.Profile, contact.Profile)) return (state, previous);
            var next = contact with { Revision = checked(contact.Revision + 1) };
            return (state with { Contacts = previous is null ? state.Contacts.Add(next) : state.Contacts.Replace(previous, next) }, next);
        }, cancellationToken);
    }

    public Task<bool> DeleteContactAsync(Guid contactId, long expectedRevision, CancellationToken cancellationToken = default) =>
        ChangeAsync(expectedRevision, state =>
        {
            var existing = state.Contacts.FirstOrDefault(item => item.Id == contactId);
            return existing is null ? (state, false) : (state with { Contacts = state.Contacts.Remove(existing) }, true);
        }, cancellationToken);

    public Task<ContactGroup> SaveGroupAsync(ContactGroup group, long expectedRevision, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(group);
        var saved = group with { Name = group.Name?.Trim() ?? "" };
        return ChangeAsync(expectedRevision, state =>
        {
            var old = state.Groups.FirstOrDefault(value => value.Id == saved.Id);
            return old == saved ? (state, saved) : (state with { Groups = old is null ? state.Groups.Add(saved) : state.Groups.Replace(old, saved) }, saved);
        }, cancellationToken);
    }

    public Task<bool> DeleteGroupAsync(Guid id, long expectedRevision, CancellationToken cancellationToken = default) =>
        ChangeAsync(expectedRevision, state =>
        {
            var group = state.Groups.FirstOrDefault(value => value.Id == id);
            if (group is null) return (state, false);
            return (state with { Groups = state.Groups.Remove(group), Contacts = [.. state.Contacts.Select(item =>
                item.GroupIds.Contains(id) ? item with { GroupIds = item.GroupIds.Remove(id), Revision = checked(item.Revision + 1) } : item)] }, true);
        }, cancellationToken);

    /// <summary>Replaces one organization-supplied directory snapshot. Local notes remain scoped to their stable directory keys.</summary>
    public Task<int> ReplaceDirectoryAsync(string directory, ImmutableArray<ContactDirectoryEntry> entries, long expectedRevision,
        CancellationToken cancellationToken = default)
    {
        AddressBookValidation.Text(directory, 128, required: true);
        if (entries.IsDefault || entries.Length > 10_000 || entries.Any(entry => entry is null || entry.Key.Directory != directory))
            throw new ArgumentException("目录记录必须属于同一目录。", nameof(entries));
        foreach (var entry in entries) AddressBookValidation.Profile(entry.Profile);
        return ChangeAsync(expectedRevision, state =>
        {
            var selected = state.Directory.Where(entry => entry.Key.Directory == directory);
            if (selected.SequenceEqual(entries, DirectoryEntryComparer.Instance)) return (state, entries.Length);
            return (state with { Directory = state.Directory.RemoveAll(entry => entry.Key.Directory == directory).AddRange(entries) }, entries.Length);
        }, cancellationToken);
    }

    public Task<bool> SetDirectoryNoteAsync(ContactDirectoryKey key, string note, long expectedRevision, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(note);
        return ChangeAsync(expectedRevision, state =>
        {
            if (!state.Directory.Any(entry => entry.Key == key)) throw new KeyNotFoundException("组织目录记录已移除。");
            var current = state.Notes.FirstOrDefault(value => value.Key == key);
            if (note == (current?.Note ?? "")) return (state, false);
            var notes = current is null ? state.Notes : state.Notes.Remove(current);
            return (state with { Notes = note.Length == 0 ? notes : notes.Add(new(key, note)) }, true);
        }, cancellationToken);
    }

    public Task<ContactMergeReceipt> MergeAsync(Guid primaryId, Guid duplicateId, long expectedRevision, CancellationToken cancellationToken = default)
    {
        if (primaryId == duplicateId) throw new ArgumentException("请选择两个不同的联系人。", nameof(duplicateId));
        return ChangeAsync(expectedRevision, state =>
        {
            var primary = Find(state, primaryId);
            var duplicate = Find(state, duplicateId);
            var merged = primary with
            {
                Revision = checked(primary.Revision + 1),
                Profile = MergeProfiles(primary.Profile, duplicate.Profile),
                GroupIds = [.. primary.GroupIds.Concat(duplicate.GroupIds).Distinct()],
                Note = primary.Note.Length == 0 || primary.Note == duplicate.Note ? duplicate.Note :
                    duplicate.Note.Length == 0 ? primary.Note : primary.Note + "\n\n" + duplicate.Note
            };
            var receipt = new ContactMergeReceipt(Guid.NewGuid(), primaryId, duplicateId, merged.Revision, DateTimeOffset.UtcNow);
            var history = state.Merges.Add(new(receipt, primary, duplicate));
            if (history.Length > MaximumHistory) history = history.RemoveAt(0);
            return (state with { Contacts = state.Contacts.Replace(primary, merged).Remove(duplicate), Merges = history }, receipt);
        }, cancellationToken);
    }

    /// <summary>Restores both original contacts when the merged record has not been edited since the merge.</summary>
    public Task<AddressBookContact> UndoMergeAsync(Guid receiptId, long expectedRevision, CancellationToken cancellationToken = default) =>
        ChangeAsync(expectedRevision, state =>
        {
            var entry = state.Merges.FirstOrDefault(value => value.Receipt.Id == receiptId) ?? throw new KeyNotFoundException("找不到可撤销的合并。");
            var current = Find(state, entry.Primary.Id);
            if (current.Revision != entry.Receipt.ResultRevision) throw new MailRevisionException(entry.Receipt.ResultRevision, current.Revision);
            if (state.Contacts.Any(value => value.Id == entry.Duplicate.Id)) throw new InvalidOperationException("原联系人标识已在使用。");
            var groups = state.Groups.Select(value => value.Id).ToHashSet();
            var restored = entry.Primary with { Revision = checked(current.Revision + 1), GroupIds = [.. entry.Primary.GroupIds.Where(groups.Contains)] };
            var duplicate = entry.Duplicate with { Revision = checked(entry.Duplicate.Revision + 1), GroupIds = [.. entry.Duplicate.GroupIds.Where(groups.Contains)] };
            return (state with { Contacts = state.Contacts.Replace(current, restored).Add(duplicate), Merges = state.Merges.Remove(entry) }, restored);
        }, cancellationToken);

    private static ContactProfile MergeProfiles(ContactProfile primary, ContactProfile duplicate) => primary with
    {
        GivenName = Prefer(primary.GivenName, duplicate.GivenName), FamilyName = Prefer(primary.FamilyName, duplicate.FamilyName),
        Organization = Prefer(primary.Organization, duplicate.Organization), JobTitle = Prefer(primary.JobTitle, duplicate.JobTitle),
        Website = Prefer(primary.Website, duplicate.Website),
        Aliases = [.. primary.Aliases.Concat(duplicate.Aliases).Append(duplicate.Name)
            .Where(value => !value.Equals(primary.Name, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase)],
        Emails = [.. primary.Emails.Concat(duplicate.Emails).DistinctBy(value => value.Value, StringComparer.OrdinalIgnoreCase)],
        Phones = [.. primary.Phones.Concat(duplicate.Phones).DistinctBy(value => value.Value, StringComparer.OrdinalIgnoreCase)],
        Addresses = [.. primary.Addresses.Concat(duplicate.Addresses).Distinct()]
    };

    private static string Prefer(string first, string fallback) => first.Length == 0 ? fallback : first;

    private async Task<T> ChangeAsync<T>(long expectedRevision, Func<AddressBookState, (AddressBookState State, T Value)> edit, CancellationToken token)
    {
        await using var handle = await MailLocalFiles.AcquireAsync(_lock, token).ConfigureAwait(false);
        var state = await ReadAsync(token).ConfigureAwait(false);
        if (expectedRevision != state.Revision) throw new MailRevisionException(expectedRevision, state.Revision);
        var (next, value) = edit(state);
        if (ReferenceEquals(next, state)) return value;
        next = next with { Revision = checked(state.Revision + 1) };
        AddressBookValidation.State(next);
        await MailLocalFiles.WriteAtomicAsync(_path, async (output, ct) =>
        {
            await JsonSerializer.SerializeAsync(output, next, AddressBookJson.Default.AddressBookState, ct).ConfigureAwait(false);
            if (output.Length > MaximumManifestBytes) throw new InvalidDataException("本地通讯录超出 32 MB 容量。");
        }, token).ConfigureAwait(false);
        return value;
    }

    private async Task<AddressBookState> ReadAsync(CancellationToken token)
    {
        if (!File.Exists(_path)) return Empty;
        await using var input = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 32768, true);
        if (input.Length is <= 0 or > MaximumManifestBytes) throw new InvalidDataException("本地通讯录索引大小无效。");
        try
        {
            var state = await JsonSerializer.DeserializeAsync(input, AddressBookJson.Default.AddressBookState, token).ConfigureAwait(false)
                ?? throw new InvalidDataException("本地通讯录为空。");
            AddressBookValidation.State(state);
            return state;
        }
        catch (JsonException error) { throw new InvalidDataException("本地通讯录无法读取。", error); }
    }

    private static AddressBookContact Find(AddressBookState state, Guid id) => state.Contacts.FirstOrDefault(value => value.Id == id)
        ?? throw new KeyNotFoundException("找不到个人联系人。");

    private static AddressBookSnapshot Snapshot(AddressBookState state) => new(state.Revision, state.Contacts, state.Groups,
        state.Directory, state.Notes, [.. state.Merges.Select(item => item.Receipt)]);

    private sealed class DirectoryEntryComparer : IEqualityComparer<ContactDirectoryEntry>
    {
        internal static readonly DirectoryEntryComparer Instance = new();
        public bool Equals(ContactDirectoryEntry? first, ContactDirectoryEntry? second) => first is not null && second is not null
            && first.Key == second.Key && first.Profile is not null && second.Profile is not null
            && AddressBookValidation.SameProfile(first.Profile, second.Profile);
        public int GetHashCode(ContactDirectoryEntry value) => value.Key.GetHashCode();
    }
}

internal sealed record AddressBookMerge(ContactMergeReceipt Receipt, AddressBookContact Primary, AddressBookContact Duplicate);
internal sealed record AddressBookState(int Schema, long Revision, ImmutableArray<AddressBookContact> Contacts, ImmutableArray<ContactGroup> Groups,
    ImmutableArray<ContactDirectoryEntry> Directory, ImmutableArray<ContactDirectoryNote> Notes, ImmutableArray<AddressBookMerge> Merges);

[JsonSerializable(typeof(AddressBookState))]
internal partial class AddressBookJson : JsonSerializerContext;
