using System.Collections.Immutable;

namespace Jalium.Works.Mail;

public sealed record ContactChannel(string Value, string Label = "");

public sealed record ContactPostalAddress(string Street, string City = "", string Region = "", string PostalCode = "", string Country = "",
    string Label = "", string PostOfficeBox = "", string ExtendedAddress = "");

public sealed record ContactProfile(string Name)
{
    public string GivenName { get; init; } = "";
    public string FamilyName { get; init; } = "";
    public string Organization { get; init; } = "";
    public string JobTitle { get; init; } = "";
    public string Website { get; init; } = "";
    public ImmutableArray<string> Aliases { get; init; } = [];
    public ImmutableArray<ContactChannel> Emails { get; init; } = [];
    public ImmutableArray<ContactChannel> Phones { get; init; } = [];
    public ImmutableArray<ContactPostalAddress> Addresses { get; init; } = [];
}

public sealed record AddressBookContact(Guid Id, long Revision, ContactProfile Profile, string Note = "", string? SourceUid = null)
{
    public ImmutableArray<Guid> GroupIds { get; init; } = [];
}

public sealed record ContactGroup(Guid Id, string Name);

/// <summary>A stable organization-supplied identity. Notes belong to the local address book.</summary>
public readonly record struct ContactDirectoryKey(string Directory, string RecordId);

public sealed record ContactDirectoryEntry(ContactDirectoryKey Key, ContactProfile Profile);
public sealed record ContactDirectoryNote(ContactDirectoryKey Key, string Note);

public sealed record ContactMergeReceipt(Guid Id, Guid PrimaryContactId, Guid MergedContactId, long ResultRevision, DateTimeOffset MergedAt);

public sealed record AddressBookSnapshot(long Revision, ImmutableArray<AddressBookContact> Contacts, ImmutableArray<ContactGroup> Groups,
    ImmutableArray<ContactDirectoryEntry> Directory, ImmutableArray<ContactDirectoryNote> DirectoryNotes, ImmutableArray<ContactMergeReceipt> RecentMerges);

public enum AddressBookSource { All, Personal, Directory }
public sealed record AddressBookQuery(string? Text = null, AddressBookSource Source = AddressBookSource.All, Guid? GroupId = null);
public sealed record AddressBookMatch(ContactProfile Profile, string Note, Guid? ContactId, ContactDirectoryKey? DirectoryKey);
public sealed record ContactDuplicate(string SharedAddress, ImmutableArray<Guid> ContactIds);

public sealed record ContactVCardImportResult(ImmutableArray<Guid> Added, int Skipped, ImmutableArray<string> Notices, long Revision);
