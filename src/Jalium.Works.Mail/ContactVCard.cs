using System.Buffers;
using System.Collections.Immutable;
using System.Text;

namespace Jalium.Works.Mail;

public sealed partial class AddressBookSession
{
    /// <summary>Imports UTF-8 vCard 3.0 and 4.0 contacts atomically. Existing cards with the same UID are skipped.</summary>
    public async Task<ContactVCardImportResult> ImportVCardAsync(Stream input, long expectedRevision, CancellationToken cancellationToken = default)
    {
        var (cards, notices) = await ContactVCard.ReadAsync(input, cancellationToken).ConfigureAwait(false);
        return await ChangeAsync<ContactVCardImportResult>(expectedRevision, state =>
        {
            var contacts = state.Contacts.ToBuilder();
            var groups = state.Groups.ToBuilder();
            var lookup = state.Groups.ToDictionary(group => NormalizeGroup(group.Name), group => group.Id, StringComparer.OrdinalIgnoreCase);
            var uidLookup = state.Contacts.Select(value => value.SourceUid ?? CardUid(value.Id)).ToHashSet(StringComparer.Ordinal);
            var liveIds = state.Contacts.Select(value => value.Id).ToHashSet();
            foreach (var merge in state.Merges.Reverse())
                if (liveIds.Contains(merge.Primary.Id))
                {
                    liveIds.Add(merge.Duplicate.Id);
                    uidLookup.Add(merge.Duplicate.SourceUid ?? CardUid(merge.Duplicate.Id));
                }
            var added = ImmutableArray.CreateBuilder<Guid>();
            int skipped = 0;
            foreach (var source in cards)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (source.Uid is { } uid && uidLookup.Contains(uid))
                {
                    skipped++;
                    continue;
                }
                var memberships = ImmutableArray.CreateBuilder<Guid>();
                foreach (var category in source.Categories)
                {
                    var normalized = NormalizeGroup(category);
                    if (!lookup.TryGetValue(normalized, out var groupId))
                    {
                        groupId = Guid.NewGuid();
                        lookup.Add(normalized, groupId);
                        groups.Add(new(groupId, category));
                    }
                    if (!memberships.Contains(groupId)) memberships.Add(groupId);
                }
                var distinctGroups = memberships.ToImmutable();
                if (source.Uid is null && contacts.Any(existing => existing.Note == source.Note && existing.GroupIds.Length == distinctGroups.Length
                    && existing.GroupIds.All(distinctGroups.Contains) && AddressBookValidation.SameProfile(existing.Profile, source.Profile)))
                {
                    skipped++;
                    continue;
                }
                var id = Guid.NewGuid();
                var contact = new AddressBookContact(id, 1, source.Profile, source.Note, source.Uid) { GroupIds = distinctGroups };
                uidLookup.Add(source.Uid ?? CardUid(id));
                contacts.Add(contact);
                added.Add(id);
            }
            return added.Count == 0 ? (state, new(added.ToImmutable(), skipped, notices, state.Revision)) :
                (state with { Contacts = contacts.ToImmutable(), Groups = groups.ToImmutable() }, new(added.ToImmutable(), skipped, notices, checked(state.Revision + 1)));
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes portable vCard 4.0 for the selected personal contacts, or the entire personal address book.</summary>
    public async Task<int> ExportVCardAsync(Stream output, IEnumerable<Guid>? contactIds = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
        var groups = state.Groups.ToDictionary(group => group.Id, group => group.Name);
        var contacts = contactIds is null ? state.Contacts : [.. contactIds.Distinct().Select(id => Find(state, id))];
        await ContactVCard.WriteAsync(output, contacts.Select(value => new ContactCard(value.Profile, value.Note,
            value.SourceUid ?? CardUid(value.Id), [.. value.GroupIds.Select(id => groups[id])])), cancellationToken).ConfigureAwait(false);
        return contacts.Length;
    }

    private static string NormalizeGroup(string name) => name.Normalize(NormalizationForm.FormKC);
    internal static string CardUid(Guid id) => $"urn:uuid:{id:D}";
}

internal sealed record ContactCard(ContactProfile Profile, string Note, string? Uid, ImmutableArray<string> Categories);

internal static class ContactVCard
{
    private const int MaximumBytes = 4 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static async Task<(ImmutableArray<ContactCard>, ImmutableArray<string>)> ReadAsync(Stream input, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(input);
        using var content = new MemoryStream();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(32768);
        try
        {
            int count;
            while ((count = await input.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
            {
                if (content.Length + count > MaximumBytes) throw new InvalidDataException("vCard 文件超过 4 MB。");
                content.Write(buffer, 0, count);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }

        string source;
        try { source = Utf8.GetString(content.GetBuffer(), 0, checked((int)content.Length)).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException error) { throw new InvalidDataException("vCard 需使用 UTF-8 编码。", error); }
        var cards = ImmutableArray.CreateBuilder<ContactCard>();
        var notices = new HashSet<string>(StringComparer.Ordinal);
        List<string>? lines = null;
        foreach (var line in Unfold(source))
        {
            token.ThrowIfCancellationRequested();
            if (line.Length == 0) continue;
            if (line.Equals("BEGIN:VCARD", StringComparison.OrdinalIgnoreCase))
            {
                if (lines is not null || cards.Count == 4000) throw new InvalidDataException("vCard 边界或记录数无效。");
                lines = [];
            }
            else if (line.Equals("END:VCARD", StringComparison.OrdinalIgnoreCase) && lines is not null)
            {
                cards.Add(Parse(lines, notices));
                lines = null;
            }
            else if (lines is not null) lines.Add(line);
            else throw new InvalidDataException("vCard 记录边界无效。");
        }
        if (lines is not null || cards.Count == 0) throw new InvalidDataException("文件中没有完整的 vCard 记录。");
        return (cards.ToImmutable(), [.. notices.Order(StringComparer.Ordinal)]);
    }

    internal static async Task WriteAsync(Stream output, IEnumerable<ContactCard> cards, CancellationToken token)
    {
        var result = new StringBuilder();
        int size = 0;
        foreach (var card in cards)
        {
            token.ThrowIfCancellationRequested();
            int firstLine = result.Length;
            var contact = card.Profile;
            Line("BEGIN:VCARD");
            Line("VERSION:4.0");
            Line("FN:" + Escape(contact.Name));
            Line("UID;VALUE=text:" + Escape(card.Uid!));
            if (contact.GivenName.Length > 0 || contact.FamilyName.Length > 0)
                Line("N:" + Join(';', contact.FamilyName, contact.GivenName, "", "", ""));
            if (contact.Aliases.Length > 0) Line("NICKNAME:" + Join(',', contact.Aliases));
            if (contact.Organization.Length > 0) Line("ORG:" + Escape(contact.Organization));
            if (contact.JobTitle.Length > 0) Line("TITLE:" + Escape(contact.JobTitle));
            if (contact.Website.Length > 0) Line("URL:" + contact.Website);
            foreach (var email in contact.Emails) Line("EMAIL" + Parameter(email.Label) + ":" + Escape(email.Value));
            foreach (var phone in contact.Phones) Line("TEL;VALUE=text" + Parameter(phone.Label) + ":" + Escape(phone.Value));
            foreach (var address in contact.Addresses)
                Line("ADR" + Parameter(address.Label) + ":" + Join(';', address.PostOfficeBox, address.ExtendedAddress, address.Street,
                    address.City, address.Region, address.PostalCode, address.Country));
            if (card.Note.Length > 0) Line("NOTE:" + Escape(card.Note));
            if (card.Categories.Length > 0) Line("CATEGORIES:" + Join(',', card.Categories));
            Line("END:VCARD");
            size += Utf8.GetByteCount(result.ToString(firstLine, result.Length - firstLine));
            if (size > MaximumBytes) throw new InvalidDataException("导出的 vCard 超过 4 MB。可分组选取联系人。");
        }
        await output.WriteAsync(Utf8.GetBytes(result.ToString()), token).ConfigureAwait(false);

        void Line(string value)
        {
            int columns = 0;
            foreach (var rune in value.EnumerateRunes())
            {
                if (columns + rune.Utf8SequenceLength > 75)
                {
                    result.Append("\r\n ");
                    columns = 1;
                }
                result.Append(rune.ToString());
                columns += rune.Utf8SequenceLength;
            }
            result.Append("\r\n");
        }
    }

    private static ContactCard Parse(List<string> lines, HashSet<string> notices)
    {
        string version = "", name = "", given = "", family = "", organization = "", title = "", website = "", note = "";
        string? uid = null;
        var aliases = new List<string>();
        var emails = new List<ContactChannel>();
        var phones = new List<ContactChannel>();
        var addresses = new List<ContactPostalAddress>();
        var categories = new List<string>();
        var singleton = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            int colon = OutsideQuotes(line, ':');
            if (colon < 1) throw new InvalidDataException("vCard 属性缺少值分隔符。");
            string[] header = HeaderParts(line[..colon]);
            string field = header[0][(header[0].LastIndexOf('.') + 1)..].ToUpperInvariant();
            string value = line[(colon + 1)..];
            if (header.Skip(1).Any(part => part.StartsWith("ENCODING=", StringComparison.OrdinalIgnoreCase)
                || (part.StartsWith("CHARSET=", StringComparison.OrdinalIgnoreCase) && !string.Equals(part[8..].Trim('"'), "UTF-8", StringComparison.OrdinalIgnoreCase))))
            {
                notices.Add("已跳过使用旧式编码的 vCard 属性。");
                continue;
            }
            if ((field is "VERSION" or "FN" or "N" or "ORG" or "TITLE" or "URL" or "NOTE" or "UID") && !singleton.Add(field))
            {
                if (field is "VERSION" or "UID") throw new InvalidDataException("vCard 版本或标识重复。");
                notices.Add("重复的单值 vCard 字段仅保留第一项。");
                continue;
            }
            var label = Label(header);
            switch (field)
            {
                case "VERSION": version = value; break;
                case "FN": name = Unescape(value).Trim(); break;
                case "N":
                    var parts = Split(value, ';');
                    family = parts.ElementAtOrDefault(0) ?? "";
                    given = parts.ElementAtOrDefault(1) ?? "";
                    if (parts.Skip(2).Any(part => part.Length > 0)) notices.Add("姓名使用显示名、姓和名保存。");
                    break;
                case "NICKNAME": aliases.AddRange(Split(value, ',').Where(part => part.Length > 0)); break;
                case "EMAIL": emails.Add(new(Unescape(value).Trim(), label)); break;
                case "TEL":
                    string phone = Unescape(value).Trim();
                    var isText = header.Skip(1).Contains("VALUE=text", StringComparer.OrdinalIgnoreCase);
                    phones.Add(new(!isText && phone.StartsWith("tel:", StringComparison.OrdinalIgnoreCase) ? Uri.UnescapeDataString(phone[4..]) : phone, label));
                    break;
                case "ADR":
                    var fields = Split(value, ';');
                    if (fields.Length != 7) throw new InvalidDataException("vCard 邮寄地址应包含七个部分。");
                    addresses.Add(new(fields[2], fields[3], fields[4], fields[5], fields[6], label, fields[0], fields[1]));
                    break;
                case "ORG": organization = string.Join(" / ", Split(value, ';').Where(part => part.Length > 0)); break;
                case "TITLE": title = Unescape(value); break;
                case "URL": website = value; break;
                case "NOTE": note = Unescape(value); break;
                case "UID": uid = Unescape(value); break;
                case "CATEGORIES": categories.AddRange(Split(value, ',').Select(part => part.Trim()).Where(part => part.Length > 0)); break;
                case "PRODID": case "REV": break;
                default: notices.Add("已跳过当前通讯录不支持的 vCard 属性。"); break;
            }
        }
        if (version is not ("3.0" or "4.0")) throw new InvalidDataException("仅支持 vCard 3.0 和 4.0。");
        if (name.Length == 0) name = string.Join(' ', new[] { family, given }.Where(part => part.Length > 0));
        if (name.Length == 0) throw new InvalidDataException("vCard 联系人缺少显示姓名。");
        var profile = new ContactProfile(name) { GivenName = given, FamilyName = family, Organization = organization, JobTitle = title,
            Website = website, Aliases = [.. aliases], Emails = [.. emails], Phones = [.. phones], Addresses = [.. addresses] };
        return new(profile, note, uid, [.. categories]);
    }

    private static IEnumerable<string> Unfold(string source)
    {
        using var input = new StringReader(source);
        StringBuilder? line = null;
        while (input.ReadLine() is { } next)
        {
            if (next.StartsWith(' ') || next.StartsWith('\t'))
            {
                if (line is null || line.Length == 0) throw new InvalidDataException("vCard 折行无对应属性。");
                line.Append(next.AsSpan(1));
            }
            else
            {
                if (line is not null) yield return line.ToString();
                line = new StringBuilder(next);
            }
        }
        if (line is not null) yield return line.ToString();
    }

    private static int OutsideQuotes(string value, char separator)
    {
        bool quoted = false;
        for (int index = 0; index < value.Length; index++)
        {
            if (value[index] == '"') quoted = !quoted;
            else if (!quoted && value[index] == separator) return index;
        }
        return -1;
    }

    private static string[] HeaderParts(string value)
    {
        var parts = new List<string>();
        int start = 0;
        bool quoted = false;
        for (int index = 0; index < value.Length; index++)
        {
            if (value[index] == '"') quoted = !quoted;
            else if (!quoted && value[index] == ';') { parts.Add(value[start..index]); start = index + 1; }
        }
        parts.Add(value[start..]);
        return [.. parts];
    }

    private static string[] Split(string value, char separator)
    {
        var parts = new List<string>();
        int start = 0;
        for (int index = 0; index < value.Length; index++)
        {
            if (value[index] == '\\' && index + 1 < value.Length) index++;
            else if (value[index] == separator) { parts.Add(Unescape(value[start..index])); start = index + 1; }
        }
        parts.Add(Unescape(value[start..]));
        return [.. parts];
    }

    private static string Unescape(string value)
    {
        if (!value.Contains('\\')) return value;
        var result = new StringBuilder(value.Length);
        for (int index = 0; index < value.Length; index++)
        {
            char next = value[index];
            if (next != '\\' || index == value.Length - 1) result.Append(next);
            else if (value[index + 1] is 'n' or 'N') { result.Append('\n'); index++; }
            else if (value[index + 1] is '\\' or ';' or ',') result.Append(value[++index]);
            else result.Append(next);
        }
        return result.ToString();
    }

    private static string Escape(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Replace("\n", "\\n", StringComparison.Ordinal)
        .Replace(";", "\\;", StringComparison.Ordinal).Replace(",", "\\,", StringComparison.Ordinal);

    private static string Join(char separator, params string[] fields) => string.Join(separator, fields.Select(Escape));
    private static string Join(char separator, ImmutableArray<string> fields) => string.Join(separator, fields.Select(Escape));

    private static string Parameter(string label)
    {
        if (label.Length == 0) return "";
        if (label.Split(',').All(type => type.Trim().ToLowerInvariant() is "work" or "home" or "voice" or "fax" or "cell" or "text" or "video" or "pager" or "textphone"))
            return ";TYPE=" + string.Join(',', label.Split(',').Select(type => type.Trim()));
        return ";X-JALIUM-LABEL=\"" + label.Replace("^", "^^", StringComparison.Ordinal).Replace("\"", "^'", StringComparison.Ordinal) + "\"";
    }

    private static string Label(string[] header)
    {
        var custom = header.Skip(1).FirstOrDefault(part => part.StartsWith("X-JALIUM-LABEL=", StringComparison.OrdinalIgnoreCase));
        if (custom is null) return string.Join(',', header.Skip(1).Where(part => part.StartsWith("TYPE=", StringComparison.OrdinalIgnoreCase))
            .Select(part => part[5..].Trim('"')));
        var value = custom[15..].Trim('"');
        var result = new StringBuilder(value.Length);
        for (int index = 0; index < value.Length; index++)
        {
            if (value[index] == '^' && index + 1 < value.Length && value[index + 1] is '^' or '\'') result.Append(value[++index] == '\'' ? '"' : '^');
            else result.Append(value[index]);
        }
        return result.ToString();
    }
}
