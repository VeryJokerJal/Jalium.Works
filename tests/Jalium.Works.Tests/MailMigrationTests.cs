using System.Text;
using System.Text.Json;
using Jalium.Works.Mail;

namespace Jalium.Works.Tests;

public sealed class MailMigrationTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("works-archive-");
    private const string Letter = "From: a@example.test\r\nTo: b@example.test\r\nSubject: Project\r\n\r\nhello\r\n";
    private const string Envelope = "From a@example.test Mon Jan  1 00:00:00 2035\r\n";

    public void Dispose() => _directory.Delete(true);
    private Task<MailWorkspaceSession> OpenAsync() => MailSdk.OpenWorkspaceAsync(Path.Combine(_directory.FullName, "mailbox"));

    private string Write(string name, byte[] data)
    {
        string file = Path.Combine(_directory.FullName, name);
        File.WriteAllBytes(file, data);
        return file;
    }

    [Fact]
    public async Task MsgReadsUnicodeRecipientsBodyAndByValueAttachmentWithoutChangingSource()
    {
        var data = MailArchiveFixture.Msg();
        var file = Write("评审.MSG", data);
        var session = await OpenAsync();
        var report = await session.MigrateArchivesAsync([file]);
        var item = Assert.Single(report.Items);
        Assert.True(item.Status == MailMigrationStatus.Imported, item.Detail);
        var copy = await (await OpenAsync()).GetMessageAsync(item.MessageId!);
        Assert.Equal(MailFolder.Archive, copy.Item.Folder);
        var msg = copy.Message;
        Assert.Equal("年度评审", msg.Subject);
        Assert.Equal("唐老师", Assert.Single(msg.From).Name);
        Assert.Equal("a@example.test", Assert.Single(msg.To).Address);
        Assert.Equal("cc@example.test", Assert.Single(msg.Cc).Address);
        Assert.Equal("附件是会议材料。", msg.Body.Trim());
        Assert.Equal(MailArchiveFixture.Sent, msg.Date);
        Assert.Equal("annual@example.test", msg.MessageId);
        Assert.Equal("会议材料.bin", Assert.Single(msg.Attachments).Name);
        await VerifyAttachment(session, msg);
        Assert.Equal(data, await File.ReadAllBytesAsync(file));
        var retry = await session.MigrateArchivesAsync([file, file]);
        Assert.Equal(2, retry.Duplicate);
        Assert.All(retry.Items, duplicate => Assert.Equal(item.MessageId, duplicate.MessageId));
        Assert.Single((await session.SnapshotAsync()).Messages);
    }

    [Fact]
    public async Task PstSkipsOneDamagedBlockAndPreservesAdjacentMessagesAndAttachments()
    {
        var session = await OpenAsync();
        string path = Write("source.pst", MailArchiveFixture.Pst());
        var report = await session.MigrateArchivesAsync([path]);
        Assert.True(report.Imported == 2, string.Join(" / ", report.Items.Select(i => i.Detail)));
        Assert.Equal(1, report.Quarantined);
        Assert.Equal("nid=0x00200044", report.Items[1].Locator);
        var first = (await session.GetMessageAsync(report.Items[0].MessageId!)).Message;
        Assert.Equal("第一项", first.Subject);
        Assert.Equal("第一项正文" + new string('壬', 5000), first.Body.Trim());
        Assert.Equal("pst@example.test", Assert.Single(first.From).Address);
        Assert.Equal("team@example.test", Assert.Single(first.To).Address);
        Assert.Equal("林一", Assert.Single(first.To).Name);
        Assert.Equal(MailArchiveFixture.Sent, first.Date);
        Assert.Equal("数据.bin", Assert.Single(first.Attachments).Name);
        await VerifyAttachment(session, first);
        Assert.Equal("第三项", (await session.GetMessageAsync(report.Items[2].MessageId!)).Message.Subject);
        var repaired = Write("another.pst", MailArchiveFixture.Pst(damaged: false));
        var next = await (await OpenAsync()).MigrateArchivesAsync([repaired]);
        Assert.Equal(1, next.Imported);
        Assert.Equal(2, next.Duplicate);
        Assert.Equal(3, (await session.SnapshotAsync()).Messages.Length);
    }

    [Fact]
    public async Task UnsupportedStoreVariantsDamagedIndexesAndUnusableAttachmentsStayOutsideMailbox()
    {
        var session = await OpenAsync();
        var protectedStore = MailArchiveFixture.Pst(protectedStore: true);
        var encoded = MailArchiveFixture.Pst();
        encoded[513] = 1;
        var broken = MailArchiveFixture.Pst();
        broken[0x4200 + 11] ^= 8;
        var report = await session.MigrateArchivesAsync([
            Write("locked.pst", protectedStore), Write("encoded.pst", encoded), Write("index.pst", broken),
            Write("missing.msg", MailArchiveFixture.Msg(broken: true)), Write("link.msg", MailArchiveFixture.Msg(attachmentMethod: 2)),
            Write("invalid.eml", "bad data"u8.ToArray()), Path.Combine(_directory.FullName, "absent.msg"),
            Write("ok.eml", Encoding.ASCII.GetBytes(Letter))]);
        Assert.Equal(1, report.Imported);
        Assert.Equal(3, report.Unsupported);
        Assert.Equal(3, report.Quarantined);
        Assert.Equal(1, report.Failed);
        Assert.Single((await session.SnapshotAsync()).Messages);
        using var stream = new MemoryStream();
        await report.WriteJsonAsync(stream);
        var json = Encoding.UTF8.GetString(stream.ToArray());
        Assert.DoesNotContain(_directory.Name, json);
        Assert.DoesNotContain("a@example.test", json);
        using var parsed = JsonDocument.Parse(json);
        var rows = parsed.RootElement.GetProperty("Items");
        Assert.Equal(8, rows.GetArrayLength());
        Assert.Equal("Unsupported", rows[0].GetProperty("Status").GetString());
        Assert.Equal("Quarantined", rows[3].GetProperty("Status").GetString());
        Assert.Equal("ok.eml", rows[7].GetProperty("FileName").GetString());
    }

    [Fact]
    public async Task MboxRecoversAfterAnOversizedLineUnquotesOneLevelAndKeepsAnExistingInboxItem()
    {
        var session = await OpenAsync();
        var original = await session.ImportEmlAsync(new MemoryStream(Encoding.ASCII.GetBytes(Letter)));
        await session.UpdateMessagesAsync([original.Item.Id], isRead: true, isFlagged: true);
        const string second = "Subject: Update\r\nFrom: news@example.test\r\n\r\n>From boundary\r\n>>From quoted\r\n";
        string mbox = Envelope + Letter + "\r\n" + Envelope + new string('x', 1024 * 1024 + 1) + "\n" +
            Envelope + second + "\r\n";
        var report = await session.MigrateArchivesAsync([Write("batch.mbox", Encoding.ASCII.GetBytes(mbox))]);
        Assert.Equal(1, report.Imported);
        Assert.Equal(1, report.Duplicate);
        Assert.Equal(1, report.Quarantined);
        Assert.Equal("offset=0", report.Items.First().Locator);
        var next = (await session.GetMessageAsync(report.Items.Last().MessageId!)).Message;
        Assert.Equal("From boundary\n>From quoted", next.Body.Trim());
        var item = (await session.GetMessageAsync(original.Item.Id)).Item;
        Assert.True(item.IsRead && item.IsFlagged);
        Assert.Equal(MailFolder.Inbox, item.Folder);
        Assert.Equal(2, (await session.SnapshotAsync()).Messages.Length);
    }

    [Fact]
    public async Task CancellationReturnsOnlyCommittedItemsAndReopeningIsIdempotent()
    {
        var session = await OpenAsync();
        var source = Write("first.msg", MailArchiveFixture.Msg(missingDate: true));
        var more = Write("next.eml", Encoding.ASCII.GetBytes(Letter));
        using var cts = new CancellationTokenSource();
        var result = await session.MigrateArchivesAsync([source, more], new StopAfterFirst(cts), cts.Token);
        Assert.True(result.Cancelled);
        Assert.Equal(1, result.Imported);
        Assert.Null((await session.GetMessageAsync(Assert.Single(result.Items).MessageId!)).Message.Date);
        Assert.Single((await session.SnapshotAsync()).Messages);
        var retry = await (await OpenAsync()).MigrateArchivesAsync([source, more]);
        Assert.Equal(1, retry.Imported);
        Assert.Equal(1, retry.Duplicate);
        Assert.Equal(2, (await session.SnapshotAsync()).Messages.Length);
    }

    [Fact]
    public async Task NonMailObjectsAndInvalidCharsetsDoNotBlockOtherMessages()
    {
        var session = await OpenAsync();
        var report = await session.MigrateArchivesAsync([
            Write("secure.msg", MailArchiveFixture.Msg(kind: "IPM.Note.SMIME.MultipartSigned")),
            Write("appointment.msg", MailArchiveFixture.Msg(kind: "IPM.Appointment")),
            Write("invalid.msg", MailArchiveFixture.Msg(narrowBody: [0xff, 0xff], codePage: 65001)),
            Write("ansi.msg", MailArchiveFixture.Msg(narrowBody: [0x63, 0x61, 0x66, 0xe9, 0x20, 0x80])),
            Write("unicode.msg", MailArchiveFixture.Msg(narrowBody: "中文正文"u8.ToArray(), codePage: 65001))]);
        Assert.Equal(2, report.Unsupported);
        Assert.Equal(1, report.Quarantined);
        Assert.Equal(2, report.Imported);
        Assert.Equal("café €", (await session.GetMessageAsync(report.Items[3].MessageId!)).Message.Body.Trim());
        Assert.Equal("中文正文", (await session.GetMessageAsync(report.Items[4].MessageId!)).Message.Body.Trim());
    }

    [Fact]
    public async Task SimultaneousMigrationRetriesKeepOneCopyAndLocateBadPstReference()
    {
        var first = await OpenAsync();
        var other = await OpenAsync();
        string path = Write("bad-reference.pst", MailArchiveFixture.Pst(badOffset: true));
        var reports = await Task.WhenAll(first.MigrateArchivesAsync([path]), other.MigrateArchivesAsync([path]));
        Assert.Equal(2, reports.Sum(report => report.Imported));
        Assert.Equal(2, reports.Sum(report => report.Duplicate));
        Assert.All(reports, report =>
        {
            Assert.Equal(1, report.Quarantined);
            Assert.Equal("nid=0x00200044", report.Items[1].Locator);
            Assert.Null(report.Items[1].MessageId);
        });
        Assert.Equal(2, (await first.SnapshotAsync()).Messages.Length);
    }

    [Fact]
    public async Task ReportAndFileCountsAreBoundedAndPrecancelledBatchesWriteNothing()
    {
        var session = await OpenAsync();
        var path = Write("many.mbx", Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat(Envelope, 2001))));
        await Assert.ThrowsAsync<ArgumentException>(async () => await session.MigrateArchivesAsync(Enumerable.Repeat(path, 257)));
        var stopped = await session.MigrateArchivesAsync([path], cancellationToken: new CancellationToken(true));
        Assert.True(stopped.Cancelled);
        Assert.Empty(stopped.Items);
        var report = await session.MigrateArchivesAsync([path]);
        Assert.True(report.LimitReached);
        Assert.Equal(2000, report.Quarantined);
        Assert.Equal(2000, report.Items.Last().ItemNumber);
        Assert.Empty((await session.SnapshotAsync()).Messages);
    }

    private sealed class StopAfterFirst(CancellationTokenSource source) : IProgress<MailMigrationItem>
    {
        public void Report(MailMigrationItem item) => source.Cancel();
    }

    private static async Task VerifyAttachment(MailWorkspaceSession session, MailMessage msg)
    {
        using var bytes = new MemoryStream();
        await session.ExportAttachmentAsync(msg.Id, 0, bytes);
        Assert.Equal(MailArchiveFixture.Payload, bytes.ToArray());
    }
}
