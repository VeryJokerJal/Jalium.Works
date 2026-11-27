using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jalium.Works.Server;

internal sealed class ServiceBackupFailure(string code, string message) : Exception(message)
{
    internal string Code { get; } = code;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ServiceBackupManifest(string Format, int Version, string ServiceVersion, DateTimeOffset CreatedAt, BackupFile[] Files);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record BackupFile(string Path, long Bytes, string Sha256);

internal static class ServiceBackupCommand
{
    private const int FormatVersion = 1;
    private const int MaximumManifestBytes = 64 * 1024 * 1024;
    private const int MaximumFiles = 250_000;
    private const string Format = "jalium-works-service-backup";
    private const string ManifestName = "manifest.json";

    internal static async Task<int> RunAsync(string[] args)
    {
        using var interruption = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            interruption.Cancel();
        };
        Console.CancelKeyPress += cancel;
        try
        {
            var options = ReadOptions(args);
            int count = args[0] == "backup"
                ? await BackupAsync(options["--data"], options["--output"], options.GetValueOrDefault("--keys"), interruption.Token)
                : await RestoreAsync(options["--backup"], options["--data"], interruption.Token);
            Console.WriteLine($"{(args[0] == "backup" ? "SERVICE_BACKUP_CREATED" : "SERVICE_RESTORE_VERIFIED")} format={FormatVersion} files={count}");
            return 0;
        }
        catch (ServiceBackupFailure error)
        {
            Console.Error.WriteLine($"{error.Code} {error.Message}");
            return 2;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("BACKUP_CANCELLED 操作已取消。");
            return 2;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or OverflowException)
        {
            Console.Error.WriteLine("BACKUP_INVALID_DATA 备份或服务数据的校验未通过。");
            return 2;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Console.Error.WriteLine("BACKUP_IO_FAILED 无法访问文件或完成安全写入。");
            return 2;
        }
        finally { Console.CancelKeyPress -= cancel; }
    }

    private static Dictionary<string, string> ReadOptions(string[] args)
    {
        var accepted = args[0] == "backup" ? new[] { "--data", "--output", "--keys" } : ["--data", "--backup"];
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int index = 1; index < args.Length; index += 2)
        {
            if (index + 1 == args.Length || !accepted.Contains(args[index]) || string.IsNullOrWhiteSpace(args[index + 1]) ||
                !options.TryAdd(args[index], Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[index + 1]))))
                throw Usage();
        }
        if (!options.ContainsKey(accepted[0]) || !options.ContainsKey(accepted[1])) throw Usage();
        return options;
    }

    private static ServiceBackupFailure Usage() => new("BACKUP_USAGE",
        "backup --data <root> --output <new.zip> [--keys <principals.json>] | restore --backup <snapshot.zip> --data <new-root>");

    private static async Task<int> BackupAsync(string root, string output, string? keys, CancellationToken token)
    {
        if (!Directory.Exists(root)) throw new ServiceBackupFailure("BACKUP_SOURCE_MISSING", "找不到服务数据目录。");
        ServiceBackupInventory.RejectLinks(root);
        if (IsWithin(root, output)) throw new ServiceBackupFailure("BACKUP_PATH_OVERLAP", "备份文件必须位于服务数据目录之外。");
        string parent = PrepareDestination(output);
        using var lease = AcquireOffline(root);
        var files = await new ServiceBackupInventory(root).ReadAsync(keys, token);
        string temporary = Path.Combine(parent, $".works-backup-{Guid.NewGuid():N}.tmp");
        try
        {
            var entries = new List<BackupFile>(files.Count);
            await using (var storage = CreatePrivateFile(temporary))
            {
                using (var archive = new ZipArchive(storage, ZipArchiveMode.Create, leaveOpen: true))
                {
                    foreach (var (path, file) in files.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                    {
                        await using var destination = archive.CreateEntry(path, CompressionLevel.Fastest).Open();
                        await using var source = OpenRead(file.FilePath);
                        string digest = await CopyDigestAsync(source, destination, file.Bytes, token);
                        if (file.Digest is { } known && digest != known) throw ServiceBackupInventory.InvalidData();
                        entries.Add(new(path, file.Bytes, digest));
                    }
                    var manifest = new ServiceBackupManifest(Format, FormatVersion,
                        typeof(ServiceBackupCommand).Assembly.GetName().Version?.ToString(3) ?? "unknown",
                        DateTimeOffset.UtcNow, [.. entries]);
                    await using var index = archive.CreateEntry(ManifestName, CompressionLevel.Fastest).Open();
                    await JsonSerializer.SerializeAsync(index, manifest, ServiceJson.Default.ServiceBackupManifest, token);
                }
                await storage.FlushAsync(token);
                storage.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, output, overwrite: false);
            return entries.Count;
        }
        finally { ConversionQueue.Clean(temporary); }
    }

    private static async Task<int> RestoreAsync(string input, string root, CancellationToken token)
    {
        string parent = PrepareDestination(root);
        ServiceBackupInventory.RejectLinks(input);
        await using var source = OpenRead(input);
        using var archive = new ZipArchive(source, ZipArchiveMode.Read);
        var actual = archive.Entries;
        if (actual.Count is < 1 or > MaximumFiles + 1) throw ServiceBackupInventory.InvalidData();
        var byName = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in actual)
        {
            if ((!ServiceBackupInventory.IsPayloadPath(entry.FullName) && entry.FullName != ManifestName) ||
                !byName.TryAdd(entry.FullName, entry) || HasNonFileAttributes(entry))
                throw ServiceBackupInventory.InvalidData();
        }
        var manifest = await ReadManifestAsync(byName, token);
        if (manifest.Files.Length != byName.Count - 1) throw ServiceBackupInventory.InvalidData();
        var expected = new Dictionary<string, BackupFile>(StringComparer.Ordinal);
        foreach (var file in manifest.Files)
        {
            if (file is null || !ServiceBackupInventory.IsPayloadPath(file.Path) ||
                file.Bytes < 0 || file.Bytes > ServiceBackupInventory.MaximumPayloadSize(file.Path) ||
                !ServiceBackupInventory.IsDigest(file.Sha256) || !expected.TryAdd(file.Path, file) ||
                !byName.TryGetValue(file.Path, out var entry) || entry.FullName != file.Path || entry.Length != file.Bytes)
                throw ServiceBackupInventory.InvalidData();
        }

        string staging = Path.Combine(parent, $".works-restore-{Guid.NewGuid():N}");
        CreatePrivateDirectory(staging);
        try
        {
            foreach (var file in manifest.Files)
            {
                string path = ServiceBackupInventory.FullPath(staging, file.Path);
                CreatePrivateDirectory(Path.GetDirectoryName(path)!);
                await using var destination = CreatePrivateFile(path);
                await using var payload = byName[file.Path].Open();
                string digest = await CopyDigestAsync(payload, destination, file.Bytes, token);
                if (!string.Equals(digest, file.Sha256, StringComparison.OrdinalIgnoreCase)) throw ServiceBackupInventory.InvalidData();
                await destination.FlushAsync(token);
                destination.Flush(flushToDisk: true);
            }
            var keys = expected.ContainsKey(ServiceBackupInventory.PrincipalsPath)
                ? ServiceBackupInventory.FullPath(staging, ServiceBackupInventory.PrincipalsPath) : null;
            var verified = await new ServiceBackupInventory(staging).ReadAsync(keys, token);
            if (verified.Count != expected.Count || verified.Any(pair => !expected.TryGetValue(pair.Key, out var file) ||
                pair.Value.Digest is { } digest && !string.Equals(digest, file.Sha256, StringComparison.OrdinalIgnoreCase)))
                throw ServiceBackupInventory.InvalidData();
            token.ThrowIfCancellationRequested();
            PrepareDestination(root);
            Directory.Move(staging, root);
            return expected.Count;
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<ServiceBackupManifest> ReadManifestAsync(Dictionary<string, ZipArchiveEntry> entries, CancellationToken token)
    {
        if (!entries.TryGetValue(ManifestName, out var index) || index.Length is <= 0 or > MaximumManifestBytes)
            throw ServiceBackupInventory.InvalidData();
        await using var contents = index.Open();
        // Bound the decoded content independently of the ZIP's advertised size.
        using var buffer = new MemoryStream();
        await CopyDigestAsync(contents, buffer, index.Length, token);
        var manifest = JsonSerializer.Deserialize(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length)),
            ServiceJson.Default.ServiceBackupManifest);
        if (manifest is null || manifest.Format != Format || manifest.Version != FormatVersion || manifest.Files is null)
            throw new ServiceBackupFailure("BACKUP_FORMAT_UNSUPPORTED", "不支持此备份格式或版本。");
        return manifest;
    }

    private static bool HasNonFileAttributes(ZipArchiveEntry entry)
    {
        var unixKind = (entry.ExternalAttributes >> 16) & 0xf000;
        return unixKind is not (0 or 0x8000) ||
            (entry.ExternalAttributes & (int)(FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0;
    }

    private static async Task<string> CopyDigestAsync(Stream source, Stream destination, long length, CancellationToken token)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(65_536);
        try
        {
            long written = 0;
            int count;
            while ((count = await source.ReadAsync(buffer.AsMemory(0, 65_536), token)) > 0)
            {
                written = checked(written + count);
                if (written > length) throw ServiceBackupInventory.InvalidData();
                digest.AppendData(buffer, 0, count);
                await destination.WriteAsync(buffer.AsMemory(0, count), token);
            }
            if (written != length) throw ServiceBackupInventory.InvalidData();
            return Convert.ToHexString(digest.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private static bool IsWithin(string parent, string option)
    {
        string relative = Path.GetRelativePath(parent, option);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }

    private static string PrepareDestination(string path)
    {
        string parent = Path.GetDirectoryName(path) ?? throw Usage();
        ServiceBackupInventory.RejectLinks(parent);
        try { _ = File.GetAttributes(path); }
        catch (FileNotFoundException) { return parent; }
        catch (DirectoryNotFoundException) { return parent; }
        throw new ServiceBackupFailure("BACKUP_DESTINATION_EXISTS", "目标已存在。请选择一个新目标。");
    }

    private static FileStream AcquireOffline(string path)
    {
        string lease = Path.Combine(path, ServiceStorageLease.FileName);
        if (File.Exists(lease)) ServiceBackupInventory.RejectLink(lease);
        try { return ServiceStorageLease.Acquire(path); }
        catch (IOException) { throw new ServiceBackupFailure("BACKUP_STORE_BUSY", "无法独占服务数据。请先停止服务。"); }
    }

    private static FileStream OpenRead(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65_536, FileOptions.Asynchronous);

    private static FileStream CreatePrivateFile(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    private static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
