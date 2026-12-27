using System.Text;
using System.Text.Json;
using Jalium.Works.Mail;

internal static class MailMigrationExample
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var directory = Directory.CreateTempSubdirectory("works-archive-example-");
        try
        {
            var session = await MailSdk.OpenWorkspaceAsync(Path.Combine(directory.FullName, "mailbox"), token);
            const string header = "From archive@example.test Mon Jan  1 00:00:00 2035\r\n";
            const string message = "From: archive@example.test\r\nSubject: Review\r\n\r\nSee attached notes.\r\n";
            var raw = Encoding.ASCII.GetBytes(header + message + "\r\n" + header + "broken\r\n\r\n" +
                header + message.Replace("Review", "Follow-up") + "\r\n");
            var file = Path.Combine(directory.FullName, "letters.mbox");
            await File.WriteAllBytesAsync(file, raw, token);
            var result = await session.MigrateArchivesAsync([file], cancellationToken: token);
            var retry = await session.MigrateArchivesAsync([file], cancellationToken: token);
            using var json = new MemoryStream();
            await result.WriteJsonAsync(json, token);
            using var report = JsonDocument.Parse(json.ToArray());
            var snapshot = await session.SnapshotAsync(token);
            var original = await File.ReadAllBytesAsync(file, token);
            if (result.Imported != 2 || result.Quarantined != 1 || retry.Duplicate != 2 ||
                report.RootElement.GetProperty("Items")[1].GetProperty("Status").GetString() != "Quarantined" ||
                snapshot.Messages.Length != 2 || snapshot.Messages.Any(m => m.Folder != MailFolder.Archive) ||
                !raw.SequenceEqual(original))
                throw new InvalidDataException("Archive isolation, report or retry failed.");
            Console.WriteLine("WORKS_MAIL_MIGRATION_OK");
        }
        finally { directory.Delete(recursive: true); }
    }
}
