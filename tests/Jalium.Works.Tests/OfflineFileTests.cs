using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class OfflineFileTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("works-offline-").FullName;

    [Fact]
    public async Task InterruptedDownloadKeepsThePreviousFileAndResumesTheMissingSuffix()
    {
        using var service = new TransferService();
        using var http = Client(service);
        var documents = new WorksDocumentClient(http);
        string target = Path.Combine(_directory, "report.txt");
        await File.WriteAllTextAsync(target, "previous copy");
        service.InterruptNext = true;

        await Assert.ThrowsAsync<EndOfStreamException>(() => documents.DownloadFileAsync(service.Id, target, overwrite: true));
        Assert.Equal("previous copy", await File.ReadAllTextAsync(target));
        Assert.Single(Directory.GetFiles(_directory, "*.part"));

        service.BadRangeNext = true;
        var error = await Assert.ThrowsAsync<WorksSdkException>(() => new WorksDocumentClient(http)
            .DownloadFileAsync(service.Id, target, overwrite: true));
        Assert.Equal("ARTIFACT_INTEGRITY", error.Diagnostic.Code);
        Assert.Equal("previous copy", await File.ReadAllTextAsync(target));

        var outcome = await new WorksDocumentClient(http).DownloadFileAsync(service.Id, target, overwrite: true);
        Assert.Equal(TransferService.Prefix, outcome.ReusedBytes);
        Assert.Equal(new long?[] { null, TransferService.Prefix, TransferService.Prefix }, service.Starts);
        Assert.Equal(service.Payload, await File.ReadAllBytesAsync(target));
        Assert.Equal(service.Version.CreatedAt.UtcDateTime, File.GetLastWriteTimeUtc(target));
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task ANewRevisionCannotReuseAnInterruptedPrefixFromAnOlderRevision()
    {
        using var service = new TransferService { InterruptNext = true };
        using var http = Client(service);
        var documents = new WorksDocumentClient(http);
        string target = Path.Combine(_directory, "report.txt");

        await Assert.ThrowsAsync<EndOfStreamException>(() => documents.DownloadFileAsync(service.Id, target));
        service.Advance();
        var outcome = await documents.DownloadFileAsync(service.Id, target);
        Assert.Equal(1, outcome.Version.Revision);
        Assert.Equal(0, outcome.ReusedBytes);
        Assert.All(service.Starts, value => Assert.Null(value));
        Assert.Equal(service.Payload, await File.ReadAllBytesAsync(target));
    }

    [Fact]
    public async Task ACorruptedCheckpointIsReplacedWithAFullVerifiedTransfer()
    {
        using var service = new TransferService { InterruptNext = true };
        using var http = Client(service);
        var documents = new WorksDocumentClient(http);
        string target = Path.Combine(_directory, "report.txt");

        await Assert.ThrowsAsync<EndOfStreamException>(() => documents.DownloadFileAsync(service.Id, target));
        string partial = Assert.Single(Directory.GetFiles(_directory, "*.part"));
        using (var bytes = File.OpenWrite(partial)) bytes.WriteByte((byte)(service.Payload[0] ^ 255));

        var result = await documents.DownloadFileAsync(service.Id, target);
        Assert.Equal(0, result.ReusedBytes);
        Assert.Equal(new long?[] { null, TransferService.Prefix, null }, service.Starts);
        Assert.Equal(service.Payload, await File.ReadAllBytesAsync(target));
    }

    [Fact]
    public async Task OfflinePinsCanOpenTheLastVerifiedRevisionDuringAnInterruptedUpdate()
    {
        using var service = new TransferService();
        using var http = Client(service);
        var remote = new WorksFileSpaceClient(http);
        var cache = new WorksOfflineFileCache(_directory, maximumBytes: 900_000);

        var pinned = await cache.PinAsync(remote, service.Id);
        byte[] original = service.Payload;
        Assert.NotNull(pinned.Version);

        service.Advance();
        service.InterruptNext = true;
        await Assert.ThrowsAsync<EndOfStreamException>(() => cache.SynchronizeAsync(remote));

        cache = new WorksOfflineFileCache(_directory, maximumBytes: 900_000);
        var catalog = await cache.InspectAsync();
        var saved = Assert.Single(catalog.Files);
        Assert.Equal(0, saved.Version!.Revision);
        Assert.Equal(1, saved.PendingVersion!.Revision);
        int beforeOfflineRead = service.Requests;
        var copy = await cache.OpenReadAsync(pinned.Id);
        await using (copy.Content)
        {
            using var memory = new MemoryStream();
            await copy.Content.CopyToAsync(memory);
            Assert.Equal(original, memory.ToArray());
        }
        Assert.Equal(beforeOfflineRead, service.Requests);

        Assert.Equal(new WorksOfflineSyncResult(1, 0, 0), await cache.SynchronizeAsync(remote));
        Assert.Equal(TransferService.Prefix, service.Starts[^1]);
        int bodyRequests = service.Starts.Count;
        Assert.Equal(new WorksOfflineSyncResult(0, 1, 0), await cache.SynchronizeAsync(remote));
        Assert.Equal(bodyRequests, service.Starts.Count);
        Assert.Equal(service.Payload.Length, (await cache.InspectAsync()).UsedBytes);

        service.Visible = false;
        Assert.Equal(new WorksOfflineSyncResult(0, 0, 1), await cache.SynchronizeAsync(remote));
        Assert.Equal(bodyRequests, service.Starts.Count);
        await cache.RemoveAsync(pinned.Id);
        var empty = await cache.InspectAsync();
        Assert.Empty(empty.Files);
        Assert.Equal(0, empty.UsedBytes);
    }

    [Fact]
    public async Task OfflineQuotaRejectsTheTransferBeforeReceivingTheBody()
    {
        using var service = new TransferService();
        using var http = Client(service);
        var cache = new WorksOfflineFileCache(_directory, maximumBytes: 10_000);
        var error = await Assert.ThrowsAsync<WorksSdkException>(() => cache.PinAsync(new WorksFileSpaceClient(http), service.Id));
        Assert.Equal("OFFLINE_QUOTA", error.Diagnostic.Code);
        Assert.Empty(service.Starts);
        Assert.Empty((await cache.InspectAsync()).Files);
    }

    private static HttpClient Client(HttpMessageHandler service) =>
        new(service, disposeHandler: false) { BaseAddress = new Uri("http://127.0.0.1:5184/") };

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private sealed class TransferService : HttpMessageHandler
    {
        internal const int Prefix = 123_205;
        internal readonly Guid Id = Guid.NewGuid();
        private readonly Guid _subject = Guid.NewGuid();
        private readonly Guid _tenant = Guid.NewGuid();
        internal List<long?> Starts { get; } = [];
        internal byte[] Payload { get; private set; } = CreateBytes(0);
        private long _revision;
        internal bool InterruptNext { get; set; }
        internal bool BadRangeNext { get; set; }
        internal bool Visible { get; set; } = true;
        internal int Requests { get; private set; }

        internal RemoteDocumentVersion Version => new(_revision, "report.txt", Id,
            new DateTimeOffset(2025, 8, 7, 6, 5, 4, TimeSpan.Zero).AddSeconds(_revision),
            _subject, Convert.ToHexString(SHA256.HashData(Payload)), Payload.Length, Format.Text);

        internal void Advance() => Payload = CreateBytes(++_revision);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests++;
            var version = Version;
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/v1/files")
            {
                var file = new RemoteSpaceFile(Id, version.Name, DocumentKind.Text, RemoteDocumentRole.Reader, version.Revision,
                    version.Bytes, version.CreatedAt, null, null, false, null, null);
                return Ok(new RemoteFileSpaceSnapshot(_revision, _subject, [], [], Visible ? [file] : []) { TenantId = _tenant });
            }
            if (path == $"/v1/documents/{Id:D}")
                return Ok(new RemoteDocument(Id, version.Name, DocumentKind.Text, RemoteDocumentRole.Reader, version, []));
            Assert.Equal($"/v1/documents/{Id:D}/versions/{version.Revision}/artifact", path);

            long? start = request.Headers.Range?.Ranges.Single().From;
            Starts.Add(start);
            int first = checked((int)(start ?? 0));
            if (start.HasValue) Assert.Equal($"\"{version.Sha256}\"", request.Headers.IfRange?.EntityTag?.Tag);
            byte[] bytes = InterruptNext ? Payload[first..Prefix] : Payload[first..];
            InterruptNext = false;
            var response = new HttpResponseMessage(start.HasValue ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(bytes)
            };
            response.Headers.ETag = new($"\"{version.Sha256}\"");
            response.Content.Headers.ContentLength = version.Bytes - first;
            if (start.HasValue)
                response.Content.Headers.ContentRange = new(first - (BadRangeNext ? 1 : 0), version.Bytes - 1, version.Bytes);
            BadRangeNext = false;
            return Task.FromResult(response);
        }

        private static byte[] CreateBytes(long revision)
        {
            var bytes = new byte[310_279];
            new Random(checked((int)revision + 813)).NextBytes(bytes);
            return bytes;
        }

        private static Task<HttpResponseMessage> Ok<T>(T value) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(value) });
    }
}
