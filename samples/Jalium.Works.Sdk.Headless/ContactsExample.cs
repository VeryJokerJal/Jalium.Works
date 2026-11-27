using System.Text;
using Jalium.Works.Mail;

internal static class ContactsExample
{
    internal static async Task<int> RunAsync(string directory, CancellationToken token)
    {
        string output = Path.GetFullPath(directory);
        Directory.CreateDirectory(output);
        var session = await ContactsSdk.OpenAsync(Path.Combine(output, "profile", "Mail"), token);
        string source = Path.Combine(output, "contacts-input.vcf");
        const string cards = "BEGIN:VCARD\r\nVERSION:3.0\r\nUID:seed-lin\r\nFN:林舟\r\nORG:产品研究\r\nEMAIL;TYPE=WORK:lin@example.test\r\n"
            + "CATEGORIES:项目合作\r\nNOTE:希望按邮件联系\\,工作日。\r\nEND:VCARD\r\n"
            + "BEGIN:VCARD\r\nVERSION:4.0\r\nUID:seed-lin-old\r\nFN:Lin Zhou\r\nEMAIL:lin@example.test\r\nTEL;TYPE=cell:tel:+8601000000000\r\nEND:VCARD\r\n";
        await File.WriteAllTextAsync(source, cards, Encoding.UTF8, token);
        ContactVCardImportResult imported;
        await using (var input = File.OpenRead(source)) imported = await session.ImportVCardAsync(input, 0, token);
        if (imported.Added.Length != 2 || imported.Notices.Length != 0) throw new InvalidDataException("vCard import changed the source records.");
        var key = new ContactDirectoryKey("研发组织目录", "employee-42");
        var directoryEntry = new ContactDirectoryEntry(key, new("苏苇") { Organization = "研发组", Emails = [new("su@example.test")] });
        await session.ReplaceDirectoryAsync(key.Directory, [directoryEntry], imported.Revision, token);
        await session.SetDirectoryNoteAsync(key, "本机私有备注", imported.Revision + 1, token);
        var book = await session.SnapshotAsync(token);
        var duplicate = ContactsSdk.FindDuplicates(book).Single();
        if (duplicate.ContactIds.Length != 2 || book.Groups.Single().Name != "项目合作") throw new InvalidDataException("Missing groups or duplicate detection.");
        var merged = await session.MergeAsync(imported.Added[0], imported.Added[1], book.Revision, token);
        session = await ContactsSdk.OpenAsync(session.StoragePath, token);
        book = await session.SnapshotAsync(token);
        if (book.Contacts.Single().Profile.Phones.Single().Value != "+8601000000000") throw new InvalidDataException("Missing merged telephone.");
        await session.UndoMergeAsync(merged.Id, book.Revision, token);
        book = await session.SnapshotAsync(token);
        var directoryMatch = ContactsSdk.Search(book, new("苏 研发", AddressBookSource.Directory)).Single();
        if (directoryMatch.Note != "本机私有备注" || ContactsSdk.Search(book, new(GroupId: book.Groups.Single().Id)).Length != 1)
            throw new InvalidDataException("The private directory note or group membership did not survive reopening.");
        string exportedFile = Path.Combine(output, "contacts.vcf");
        await using (var stream = new FileStream(exportedFile, FileMode.CreateNew))
        {
            if (await session.ExportVCardAsync(stream, cancellationToken: token) != 2) throw new InvalidDataException("Export omitted personal contacts.");
        }
        string exported = await File.ReadAllTextAsync(exportedFile, token);
        if (exported.Contains("su@example.test", StringComparison.Ordinal) || exported.Contains("本机私有备注", StringComparison.Ordinal))
            throw new InvalidDataException("An organization entry or a private note leaked into the personal export.");
        var copy = await ContactsSdk.OpenAsync(Path.Combine(output, "roundtrip"), token);
        await using (var stream = File.OpenRead(exportedFile)) imported = await copy.ImportVCardAsync(stream, 0, token);
        if (imported.Added.Length != 2 || (await copy.SnapshotAsync(token)).Contacts.All(value => value.Note != "希望按邮件联系,工作日。"))
            throw new InvalidDataException("An exported contact failed to reimport.");
        Console.WriteLine("CONTACTS_WORKSPACE_OK");
        return 0;
    }
}
