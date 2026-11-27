using System.Collections.Immutable;
using System.Text;
using MimeKit;

namespace Jalium.Works.Mail;

internal static class AddressBookValidation
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static void State(AddressBookState state)
    {
        if (state.Schema != 1 || state.Revision < 0) throw Error("通讯录索引版本无效。");
        Items(state.Contacts, 4000);
        Items(state.Groups, 256);
        Items(state.Directory, 10_000);
        Items(state.Notes, 10_000);
        Items(state.Merges, 80);
        var groups = new HashSet<Guid>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in state.Groups)
        {
            Text(group.Name, 80, required: true);
            if (group.Id == Guid.Empty || !groups.Add(group.Id) || !names.Add(group.Name.Normalize(NormalizationForm.FormKC)))
                throw Error("通讯录分组名称或标识重复。");
        }

        var ids = new HashSet<Guid>();
        var uids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var contact in state.Contacts)
        {
            Contact(contact);
            if (!ids.Add(contact.Id) || !uids.Add(contact.SourceUid ?? AddressBookSession.CardUid(contact.Id)) || contact.GroupIds.Any(id => !groups.Contains(id)))
                throw Error("联系人标识重复或其分组不存在。");
        }

        var keys = new HashSet<ContactDirectoryKey>();
        foreach (var entry in state.Directory)
        {
            Key(entry.Key);
            if (!keys.Add(entry.Key)) throw Error("组织目录记录重复。");
            Profile(entry.Profile);
        }
        keys.Clear();
        foreach (var entry in state.Notes)
        {
            Key(entry.Key);
            if (!keys.Add(entry.Key)) throw Error("组织目录备注重复。");
            Text(entry.Note, 16_384, required: true, multiline: true);
        }

        ids.Clear();
        foreach (var entry in state.Merges)
        {
            Contact(entry.Primary);
            Contact(entry.Duplicate);
            var receipt = entry.Receipt ?? throw Error("合并记录缺少凭据。");
            if (receipt.Id == Guid.Empty || !ids.Add(receipt.Id) || receipt.PrimaryContactId != entry.Primary.Id
                || receipt.MergedContactId != entry.Duplicate.Id || entry.Primary.Id == entry.Duplicate.Id
                || receipt.ResultRevision <= entry.Primary.Revision)
                throw Error("合并记录无效。");
        }
    }

    internal static bool SameProfile(ContactProfile first, ContactProfile second) => first.Name == second.Name
        && first.GivenName == second.GivenName && first.FamilyName == second.FamilyName
        && first.Organization == second.Organization && first.JobTitle == second.JobTitle && first.Website == second.Website
        && first.Aliases.SequenceEqual(second.Aliases) && first.Emails.SequenceEqual(second.Emails)
        && first.Phones.SequenceEqual(second.Phones) && first.Addresses.SequenceEqual(second.Addresses);

    internal static void Text(string? value, int maximum, bool required = false, bool multiline = false)
    {
        if (value is null || value.Length > maximum || (required && string.IsNullOrWhiteSpace(value))
            || value.Any(character => char.IsControl(character) && !(multiline && character is '\n' or '\r' or '\t')))
            throw Error("通讯录字段为空、过长或包含控制字符。");
        try { _ = Utf8.GetByteCount(value); }
        catch (EncoderFallbackException error) { throw new InvalidDataException("通讯录字段包含无效的 Unicode 字符。", error); }
    }

    private static void Contact(AddressBookContact? contact)
    {
        if (contact is null || contact.Id == Guid.Empty || contact.Revision <= 0) throw Error("联系人标识或修订无效。");
        Items(contact.GroupIds, 256);
        if (contact.GroupIds.Any(id => id == Guid.Empty) || contact.GroupIds.Distinct().Count() != contact.GroupIds.Length)
            throw Error("联系人所属的分组重复或无效。");
        Text(contact.Note, 16_384, multiline: true);
        if (contact.SourceUid is { } uid) Text(uid, 512, required: true);
        Profile(contact.Profile);
    }

    internal static void Profile(ContactProfile? profile)
    {
        if (profile is null) throw Error("缺少联系人资料。");
        Text(profile.Name, 256, required: true);
        Text(profile.GivenName, 128);
        Text(profile.FamilyName, 128);
        Text(profile.Organization, 256);
        Text(profile.JobTitle, 256);
        Text(profile.Website, 1024);
        if (profile.Website.Length > 0 && (!Uri.TryCreate(profile.Website, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString()))
            throw Error("网站地址必须是有效的绝对 URI。");
        Items(profile.Aliases, 64);
        Items(profile.Emails, 32);
        Items(profile.Phones, 32);
        Items(profile.Addresses, 24);
        foreach (var alias in profile.Aliases) Text(alias, 256, required: true);
        foreach (var email in profile.Emails)
        {
            Text(email.Value, 320, required: true);
            Text(email.Label, 80);
            if (!email.Value.Contains('@') || !MailboxAddress.TryParse(email.Value, out var address)
                || address.Address != email.Value || !string.IsNullOrEmpty(address.Name))
                throw Error("请输入完整的电子邮件地址。");
        }
        foreach (var phone in profile.Phones)
        {
            Text(phone.Value, 160, required: true);
            Text(phone.Label, 80);
        }
        foreach (var address in profile.Addresses)
        {
            Text(address.Street, 512, multiline: true);
            Text(address.ExtendedAddress, 512, multiline: true);
            Text(address.PostOfficeBox, 128);
            Text(address.City, 128);
            Text(address.Region, 128);
            Text(address.PostalCode, 64);
            Text(address.Country, 128);
            Text(address.Label, 80);
        }
    }

    private static void Key(ContactDirectoryKey key)
    {
        Text(key.Directory, 128, required: true);
        Text(key.RecordId, 256, required: true);
    }

    private static void Items<T>(ImmutableArray<T> items, int limit)
    {
        if (items.IsDefault || items.Length > limit || items.Any(item => item is null)) throw Error("通讯录记录缺失或超过容量。");
    }

    private static InvalidDataException Error(string message) => new(message);
}
