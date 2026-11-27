using System.Text;
using Jalium.Works.Mail;

namespace Jalium.Works.Tests;

public sealed class AddressBookTests
{
    [Fact]
    public async Task VCardRoundTripKeepsEscapedFieldsUnicodeAndGroupMembership()
    {
        using var folder = new Sandbox();
        var book = await ContactsSdk.OpenAsync(folder.Subfolder("original"));
        string longNote = string.Concat(Enumerable.Repeat("产品、交付📎;A\\B，", 15)) + "\n第二行";
        using var fixture = Card("3.0", "UID:org-100\nFN:宋研\nN:宋;研;;;\nEMAIL;TYPE=WORK:song@example.test\nTEL;TYPE=CELL:+86 20 0000 0000\n"
            + "ADR;TYPE=WORK:;;东路\\;一号;广州;;510000;中国\nORG:设计组\nCATEGORIES:产品\\,研究,合作方\nNOTE:" +
            longNote.Replace("\\", "\\\\").Replace(";", "\\;").Replace("\n", "\\n") + "\nPHOTO;VALUE=uri:https://example.test/avatar.png");
        var added = await book.ImportVCardAsync(fixture, 0);
        Assert.Single(added.Added);
        Assert.Single(added.Notices);
        var snapshot = await book.SnapshotAsync();
        var original = Assert.Single(snapshot.Contacts);
        Assert.Equal(longNote, original.Note);
        Assert.Equal("东路;一号", Assert.Single(original.Profile.Addresses).Street);
        Assert.Equal(new[] { "产品,研究", "合作方" }, snapshot.Groups.Select(value => value.Name));
        var change = original.Profile with { Phones = [new("tel:internal-1", "接待;^\"处")] };
        await book.SaveContactAsync(original with { Profile = change }, snapshot.Revision);
        using var output = new MemoryStream();
        Assert.Equal(1, await book.ExportVCardAsync(output));
        string encoded = Encoding.UTF8.GetString(output.ToArray());
        Assert.Contains("\r\n ", encoded);
        Assert.All(encoded.Split("\r\n"), line => Assert.True(Encoding.UTF8.GetByteCount(line) <= 75));
        output.Position = 0;
        var copy = await ContactsSdk.OpenAsync(folder.Subfolder("copy"));
        var imported = await copy.ImportVCardAsync(output, 0);
        Assert.Empty(imported.Notices);
        var restored = await copy.SnapshotAsync();
        var contact = Assert.Single(restored.Contacts);
        Assert.Equal(change.Phones[0], contact.Profile.Phones[0]);
        Assert.Equal(original.Note, contact.Note);
        Assert.Equal(original.SourceUid, contact.SourceUid);
        Assert.Equal(original.Profile.Addresses[0], contact.Profile.Addresses[0]);
        output.Position = 0;
        var redundant = await copy.ImportVCardAsync(output, restored.Revision);
        Assert.Equal(1, redundant.Skipped);
        Assert.Equal(restored.Revision, redundant.Revision);
    }

    [Fact]
    public async Task MergeIsReversibleAfterReloadAndNeverOverwritesALaterEdit()
    {
        using var folder = new Sandbox();
        var book = await ContactsSdk.OpenAsync(folder.Subfolder("book"));
        var group = await book.SaveGroupAsync(new(Guid.NewGuid(), "客户"), 0);
        var first = await book.SaveContactAsync(New("李青", "a@example.test", "from-first"), 1);
        var second = await book.SaveContactAsync(New("Li Qing", "A@example.test", "from-second") with
        {
            GroupIds = [group.Id], Note = "旧备注"
        }, 2);
        var stale = await ContactsSdk.OpenAsync(book.StoragePath);
        Assert.Single(ContactsSdk.FindDuplicates(await stale.SnapshotAsync()));
        var merge = await book.MergeAsync(first.Id, second.Id, 3);
        var combined = await stale.SnapshotAsync();
        var retained = Assert.Single(combined.Contacts);
        Assert.Equal(new[] { group.Id }, retained.GroupIds);
        Assert.Contains("Li Qing", retained.Profile.Aliases);
        using var incoming = Card("4.0", "UID:from-second\nFN:Li Qing\nEMAIL:A@example.test");
        Assert.Equal(1, (await stale.ImportVCardAsync(incoming, combined.Revision)).Skipped);
        await Assert.ThrowsAsync<MailRevisionException>(() => stale.UndoMergeAsync(merge.Id, 3));
        await stale.UndoMergeAsync(merge.Id, combined.Revision);
        var restored = await stale.SnapshotAsync();
        Assert.Equal(2, restored.Contacts.Length);
        Assert.Equal("旧备注", restored.Contacts.Single(value => value.Id == second.Id).Note);
        var repeated = await stale.MergeAsync(first.Id, second.Id, restored.Revision);
        var current = await book.SnapshotAsync();
        await book.SaveContactAsync(Assert.Single(current.Contacts) with { Note = "保留后续编辑" }, current.Revision);
        await Assert.ThrowsAsync<MailRevisionException>(() => stale.UndoMergeAsync(repeated.Id, current.Revision + 1));
        Assert.Equal("保留后续编辑", Assert.Single((await book.SnapshotAsync()).Contacts).Note);
    }

    [Fact]
    public async Task DirectorySnapshotAndPrivateNotesHaveIndependentLifetimes()
    {
        using var folder = new Sandbox();
        var book = await ContactsSdk.OpenAsync(folder.Subfolder("book"));
        var key = new ContactDirectoryKey("组织", "stable-100");
        var person = new ContactDirectoryEntry(key, new("Ａｎａ Silva") { Organization = "产品组", Emails = [new("ana@example.test")] });
        await book.ReplaceDirectoryAsync(key.Directory, [person], 0);
        await book.SetDirectoryNoteAsync(key, "仅自己可见", 1);
        await book.ReplaceDirectoryAsync(key.Directory, [], 2);
        var removed = await book.SnapshotAsync();
        Assert.Empty(removed.Directory);
        Assert.Single(removed.DirectoryNotes);
        await book.ReplaceDirectoryAsync(key.Directory, [person with { Profile = person.Profile with { JobTitle = "负责人" } }], 3);
        var reopened = await ContactsSdk.OpenAsync(book.StoragePath);
        var current = await reopened.SnapshotAsync();
        var result = Assert.Single(ContactsSdk.Search(current, new("ana 产品", AddressBookSource.Directory)));
        Assert.Equal("负责人", result.Profile.JobTitle);
        Assert.Equal("仅自己可见", result.Note);
        Assert.Null(result.ContactId);
        await reopened.SaveContactAsync(New("个人测试", "personal@example.test"), current.Revision);
        using var export = new MemoryStream();
        Assert.Equal(1, await reopened.ExportVCardAsync(export));
        string text = Encoding.UTF8.GetString(export.ToArray());
        Assert.DoesNotContain("ana@example.test", text);
        Assert.DoesNotContain("仅自己可见", text);
    }

    [Fact]
    public async Task MalformedBatchAndConflictingWritersLeaveOnlyACommittedRevision()
    {
        using var folder = new Sandbox();
        string path = folder.Subfolder("book");
        var book = await ContactsSdk.OpenAsync(path);
        var other = await ContactsSdk.OpenAsync(path);
        using var malformed = Card("4.0", "FN:正常\nCATEGORIES:待写入\nEND:VCARD\nBEGIN:VCARD\nVERSION:4.0\nFN:无效\nEMAIL:broken");
        await Assert.ThrowsAsync<InvalidDataException>(() => book.ImportVCardAsync(malformed, 0));
        Assert.Empty((await book.SnapshotAsync()).Groups);
        var results = await Task.WhenAll(TrySaveAsync(book, "事务一"), TrySaveAsync(other, "事务二"));
        Assert.Equal(1, results.Count(value => value));
        var snapshot = await book.SnapshotAsync();
        Assert.Single(snapshot.Contacts);
        Assert.Equal(1, snapshot.Revision);
    }

    private static async Task<bool> TrySaveAsync(AddressBookSession book, string name)
    {
        try { await book.SaveContactAsync(New(name, "local@example.test"), 0); return true; }
        catch (MailRevisionException) { return false; }
    }

    private static AddressBookContact New(string name, string email, string? uid = null) =>
        new(Guid.NewGuid(), 0, new(name) { Emails = [new(email)] }, SourceUid: uid);

    private static MemoryStream Card(string version, string properties) => new(Encoding.UTF8.GetBytes($"BEGIN:VCARD\nVERSION:{version}\n{properties}\nEND:VCARD\n"));

    private sealed class Sandbox : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), "jalium-contact-tests-" + Guid.NewGuid().ToString("N"));
        internal string Subfolder(string name) => Path.Combine(_path, name);
        public void Dispose() { if (Directory.Exists(_path)) Directory.Delete(_path, recursive: true); }
    }
}
