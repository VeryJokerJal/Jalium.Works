using System.Collections.Immutable;

namespace Jalium.Works.Mail;

public sealed partial class MailWorkspaceSession
{
    private const int MaximumArchiveFiles = 256, MaximumMigrationItems = 2000;
    private const long MaximumArchiveBytes = 512L * 1024 * 1024;

    /// <summary>Imports isolated local copies into Archive without sending, applying inbox rules or modifying sources.
    /// Cancellation yields a partial report. Completed messages are durable and retries skip duplicates.</summary>
    public Task<MailMigrationReport> MigrateArchivesAsync(IEnumerable<string> sourcePaths,
        IProgress<MailMigrationItem>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourcePaths);
        string[] paths = sourcePaths.Take(MaximumArchiveFiles + 1).ToArray();
        if (paths.Length is 0 or > MaximumArchiveFiles || paths.Any(path => string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)))
            throw new ArgumentException("请选择 1 至 256 个本地邮件文件，使用绝对路径。", nameof(sourcePaths));
        return Task.Run(() => MigrateCoreAsync(paths, progress, cancellationToken), CancellationToken.None);
    }

    private async Task<MailMigrationReport> MigrateCoreAsync(string[] paths, IProgress<MailMigrationItem>? progress,
        CancellationToken token)
    {
        var results = ImmutableArray.CreateBuilder<MailMigrationItem>();
        int index = 0, number = 0;
        string name = "", locator = "";
        long total = 0;
        bool stopped = false, limit = false;
        try
        {
            foreach (string path in paths)
            {
                token.ThrowIfCancellationRequested();
                if (Full()) break;
                index++;
                number = 0;
                name = MailMime.SafeAttachmentName(Path.GetFileName(path), index - 1);
                locator = "";
                try
                {
                    string extension = Path.GetExtension(path).ToLowerInvariant();
                    if (extension is not (".eml" or ".msg" or ".mbox" or ".mbx" or ".pst"))
                        throw new NotSupportedException("支持 EML、MSG、MBOX 和受限的 PST 文件。");
                    using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
                        extension == ".pst" ? FileOptions.RandomAccess : FileOptions.SequentialScan);
                    if (file.Length > (extension is ".eml" or ".msg" ? MailMime.MaximumMessageBytes : MaximumArchiveBytes))
                        throw new NotSupportedException("单封邮件上限为 32 MB，邮箱文件上限为 512 MB。");
                    if (file.Length > 2 * MaximumArchiveBytes - total)
                        throw new NotSupportedException("单批读取上限为 1 GB，请将此文件单独迁移。");
                    total += file.Length;
                    if (extension is ".mbox" or ".mbx")
                    {
                        foreach (var record in MailMbox.Read(file, token))
                        {
                            if (Full()) break;
                            locator = $"offset={record.Offset}";
                            if (record.Error is not null) Add(MailMigrationStatus.Quarantined, record.Error);
                            else await ImportAsync(record.Message!, "").ConfigureAwait(false);
                        }
                    }
                    else if (extension == ".pst")
                    {
                        var archive = new MailPst(file, token);
                        foreach (uint node in archive.MessageIds)
                        {
                            if (Full()) break;
                            token.ThrowIfCancellationRequested();
                            locator = $"nid=0x{node:X8}";
                            try { await ConvertAsync(archive.ReadMessage(node)).ConfigureAwait(false); }
                            catch (Exception error) when (Reportable(error)) { Reject(error); }
                        }
                        if (number == 0 && !limit) throw new NotSupportedException("未找到受支持的 PST 普通邮件节点。");
                    }
                    else
                    {
                        var bytes = await MailMime.ReadEmlAsync(file, token).ConfigureAwait(false);
                        if (extension == ".msg") await ConvertAsync(MailMessageStorage.Read(bytes, token)).ConfigureAwait(false);
                        else await ImportAsync(bytes, "").ConfigureAwait(false);
                    }
                }
                catch (Exception error) when (Reportable(error)) { Reject(error); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { stopped = true; }
        return new(results.ToImmutable(), stopped, limit);

        bool Full()
        {
            if (results.Count < MaximumMigrationItems) return false;
            return limit = true;
        }

        async Task ConvertAsync(MailMapiMessage source)
        {
            var (data, notice) = source.Convert(token);
            await ImportAsync(data, notice.Length == 0 ? "已转换为 EML" : "已转换为 EML，" + notice).ConfigureAwait(false);
        }

        async Task ImportAsync(byte[] data, string notice)
        {
            try
            {
                var (item, added) = await ImportMessageAsync(data, MailFolder.Archive, true, token).ConfigureAwait(false);
                Add(added ? MailMigrationStatus.Imported : MailMigrationStatus.Duplicate,
                    !added ? "已存在，保留原有状态" : notice.Length == 0 ? "已存入本地归档" : notice, item.Item.Id);
            }
            catch (Exception error) when (Reportable(error)) { Reject(error); }
        }

        void Add(MailMigrationStatus status, string detail, string? id = null)
        {
            var item = new MailMigrationItem(index, name, ++number, locator, status, MailMime.SafeText(detail, 220, true), id);
            results.Add(item);
            progress?.Report(item);
        }

        void Reject(Exception error)
        {
            switch (error)
            {
                case NotSupportedException unsupported:
                    Add(MailMigrationStatus.Unsupported, unsupported.Message);
                    break;
                case InvalidDataException invalid:
                    Add(MailMigrationStatus.Quarantined, invalid.Message);
                    break;
                case MailboxFullException full:
                    Add(MailMigrationStatus.Failed, full.Message);
                    break;
                case UnauthorizedAccessException or IOException:
                    Add(MailMigrationStatus.Failed, "无法读取源文件或写入本地邮箱，请检查权限、容量和文件占用。");
                    break;
                default:
                    Add(MailMigrationStatus.Quarantined, "邮件结构、属性或字符编码无效。");
                    break;
            }
        }
    }

    private sealed class MailboxFullException(string message) : IOException(message);

    private static bool Reportable(Exception error) => error is InvalidDataException or NotSupportedException or
        ArgumentException or IOException or UnauthorizedAccessException or FormatException or OverflowException or
        InvalidOperationException or MimeKit.ParseException;
}
