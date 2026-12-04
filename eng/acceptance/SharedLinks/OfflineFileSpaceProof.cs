using System.Net;
using System.Security.Cryptography;
using System.Text;
using Jalium.Works.Sdk;
using static LinkProof;

internal static class OfflineFileSpaceProof
{
    private const int Prefix = 523_411;

    internal static async Task VerifyAsync(Uri origin, HttpClient ownerHttp, HttpClient memberHttp, HttpClient anonymousHttp, string directory)
    {
        using var fixture = new MemoryStream();
        byte[] line = Encoding.UTF8.GetBytes(new string('a', 16_383) + "\n");
        for (int index = 0; index < 192; index++) fixture.Write(line);
        fixture.Position = 0;
        var owner = new WorksDocumentClient(ownerHttp);
        var file = await owner.ImportAsync(fixture, "Offline transfer.txt", Guid.NewGuid());
        var member = await new WorksFileSpaceClient(memberHttp).GetAsync();

        string target = Path.Combine(directory, "resumed-artifact.txt");
        using var ownerTransfer = new ArtifactProbe(origin, ownerHttp);
        ownerTransfer.InterruptNext = true;
        await Interrupted(() => new WorksDocumentClient(ownerTransfer.Client).DownloadFileAsync(file.Id, target));
        Require(!File.Exists(target), "The incomplete destination became visible.");
        var result = await new WorksDocumentClient(ownerTransfer.Client).DownloadFileAsync(file.Id, target);
        Require(result.ReusedBytes == Prefix && ownerTransfer.RangeStart == Prefix &&
            ownerTransfer.ResponseSize == file.CurrentVersion.Bytes - Prefix && ownerTransfer.Status == HttpStatusCode.PartialContent,
            "The service did not return only the missing suffix.");
        Require(await DigestAsync(target) == file.CurrentVersion.Sha256.ToUpperInvariant(),
            "The published bytes differ from the version record.");
        Require(File.GetLastWriteTimeUtc(target) == StoredTime(directory, file.CurrentVersion.CreatedAt.UtcDateTime),
            "The file timestamp differs from the version record at the destination filesystem's precision.");

        string cacheFolder = Path.Combine(directory, "offline-cache");
        var cache = new WorksOfflineFileCache(cacheFolder, maximumBytes: 24 * 1024 * 1024);
        ownerTransfer.InterruptNext = true;
        await Interrupted(() => cache.PinAsync(new WorksFileSpaceClient(ownerTransfer.Client), file.Id));
        cache = new WorksOfflineFileCache(cacheFolder, maximumBytes: 24 * 1024 * 1024);
        var pending = (await cache.InspectAsync()).Files.Single();
        Require(pending.Version is null && pending.PendingVersion?.Revision == 0, "The pending pin did not survive a fresh cache instance.");
        var synced = await cache.SynchronizeAsync(new WorksFileSpaceClient(ownerTransfer.Client));
        Require(synced.Updated == 1 && ownerTransfer.RangeStart == Prefix, "The pinned file did not resume.");
        int requestsBeforeRead = ownerTransfer.ArtifactRequests;
        var read = await cache.OpenReadAsync(pending.Id);
        await using (read.Content)
            Require(Convert.ToHexString(await SHA256.HashDataAsync(read.Content)) == file.CurrentVersion.Sha256.ToUpperInvariant(),
                "The offline bytes differ from the original.");
        Require(ownerTransfer.ArtifactRequests == requestsBeforeRead, "Reading an offline file contacted the service.");
        var unchanged = await cache.SynchronizeAsync(new WorksFileSpaceClient(ownerTransfer.Client));
        Require(unchanged.Current == 1 && ownerTransfer.ArtifactRequests == requestsBeforeRead, "An unchanged pin transferred its body again.");
        await cache.RemoveAsync(pending.Id);
        Require((await cache.InspectAsync()).UsedBytes == 0, "Removing the pin left a reserved artifact.");

        await owner.ShareAsync(file.Id, new(member.SubjectId, RemoteDocumentRole.Reader));
        using var memberTransfer = new ArtifactProbe(origin, memberHttp) { InterruptNext = true };
        string revoked = Path.Combine(directory, "revoked-artifact.txt");
        await Interrupted(() => new WorksDocumentClient(memberTransfer.Client).DownloadFileAsync(file.Id, revoked));
        await owner.RevokeAsync(file.Id, member.SubjectId);
        int requestsBeforeRevoke = memberTransfer.ArtifactRequests;
        try
        {
            await new WorksDocumentClient(memberTransfer.Client).DownloadFileAsync(file.Id, revoked);
            throw new InvalidOperationException("A revoked file download completed.");
        }
        catch (WorksSdkException) { }
        Require(memberTransfer.ArtifactRequests == requestsBeforeRevoke && !File.Exists(revoked),
            "A revoked user attempted a new body read or published an incomplete file.");

        var grant = await owner.CreateLinkAsync(file.Id, new(RemoteLinkAudience.Anyone, RemoteLinkAccess.View,
            DateTimeOffset.UtcNow.AddHours(1), CanDownload: true));
        using var shareTransfer = new ArtifactProbe(origin, anonymousHttp) { InterruptNext = true };
        var shared = await new WorksSharedDocumentClient(shareTransfer.Client).OpenAsync(WorksSharedDocumentClient.GetLinkAddress(origin, grant));
        string sharedPath = Path.Combine(directory, "resumed-shared.txt");
        await Interrupted(() => shared.DownloadFileAsync(sharedPath));
        var sharedResult = await shared.DownloadFileAsync(sharedPath);
        Require(sharedResult.ReusedBytes == Prefix && shareTransfer.RangeStart == Prefix &&
            shareTransfer.ResponseSize == file.CurrentVersion.Bytes - Prefix &&
            await DigestAsync(sharedPath) == file.CurrentVersion.Sha256.ToUpperInvariant(),
            "The authorized shared download did not resume its exact bytes.");
        await owner.RevokeLinkAsync(file.Id, grant.Link.Id);
        await Denied("SHARE_UNAVAILABLE", () => shared.DownloadFileAsync(sharedPath, overwrite: true));
        await VerifyFilePropertiesAsync(owner, directory);
        Console.WriteLine("Verified resumable file and link downloads, checkpoints, file attributes, offline pins, incremental checks, and revocation.");
    }

    private static async Task VerifyFilePropertiesAsync(WorksDocumentClient owner, string directory)
    {
        string original = Path.Combine(directory, "source-properties.txt");
        string copy = Path.Combine(directory, "saved-properties.txt");
        var time = new DateTime(2022, 5, 16, 9, 31, 54, DateTimeKind.Utc);
        await File.WriteAllTextAsync(original, "A file with an original modification time and read-only attribute.");
        File.SetLastWriteTimeUtc(original, time);
        File.SetAttributes(original, File.GetAttributes(original) | FileAttributes.ReadOnly);
        try
        {
            var originalProperties = new RemoteSourceFileProperties(File.GetLastWriteTimeUtc(original),
                (File.GetAttributes(original) & FileAttributes.ReadOnly) != 0);
            var document = await owner.ImportFileAsync(original, Guid.NewGuid());
            Require(document.CurrentVersion.SourceFile == originalProperties, "The original file properties were not captured.");
            await owner.DownloadFileAsync(document.Id, copy);
            Require(File.GetLastWriteTimeUtc(copy) == originalProperties.LastModifiedAt.UtcDateTime &&
                ((File.GetAttributes(copy) & FileAttributes.ReadOnly) != 0) == originalProperties.IsReadOnly,
                "The verified download did not restore both file properties.");
        }
        finally
        {
            foreach (string path in new[] { original, copy })
                if (File.Exists(path)) File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
        }
    }

    private static async Task<string> DigestAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream));
    }

    private static DateTime StoredTime(string directory, DateTime requested)
    {
        string reference = Path.Combine(directory, "timestamp-reference.txt");
        File.WriteAllText(reference, "");
        try
        {
            File.SetLastWriteTimeUtc(reference, requested);
            return File.GetLastWriteTimeUtc(reference);
        }
        finally { File.Delete(reference); }
    }

    private static async Task Interrupted(Func<Task> download)
    {
        try { await download(); }
        catch (IOException) { return; }
        throw new InvalidOperationException("The fixture did not interrupt the body stream.");
    }

    private sealed class ArtifactProbe : DelegatingHandler
    {
        internal ArtifactProbe(Uri origin, HttpClient identity)
        {
            InnerHandler = new HttpClientHandler { AllowAutoRedirect = false };
            Client = new(this, disposeHandler: false) { BaseAddress = origin };
            Client.DefaultRequestHeaders.Authorization = identity.DefaultRequestHeaders.Authorization;
        }

        internal HttpClient Client { get; }
        internal bool InterruptNext { get; set; }
        internal int ArtifactRequests { get; private set; }
        internal long? RangeStart { get; private set; }
        internal long? ResponseSize { get; private set; }
        internal HttpStatusCode Status { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (!request.RequestUri!.AbsolutePath.EndsWith("/artifact", StringComparison.Ordinal)) return response;

            ArtifactRequests++;
            RangeStart = response.Content.Headers.ContentRange?.From;
            ResponseSize = response.Content.Headers.ContentLength;
            Status = response.StatusCode;
            if (InterruptNext && response.IsSuccessStatusCode)
            {
                InterruptNext = false;
                var source = response.Content;
                var truncated = new StreamContent(new InterruptedStream(await source.ReadAsStreamAsync(cancellationToken)));
                foreach (var header in source.Headers)
                    truncated.Headers.TryAddWithoutValidation(header.Key, header.Value);
                response.Content = truncated;
            }
            return response;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Client.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class InterruptedStream(Stream input) : Stream
    {
        private int _remaining = Prefix;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            if (_remaining == 0) throw new IOException("Synthetic interruption after a valid prefix.");
            int count = await input.ReadAsync(destination[..Math.Min(destination.Length, _remaining)], cancellationToken);
            _remaining -= count;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) input.Dispose();
            base.Dispose(disposing);
        }
    }
}
